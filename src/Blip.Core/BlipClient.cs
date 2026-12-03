using System.Text;
using System.Text.Json;
using Blip.Core.Config;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Transport;

namespace Blip.Core;

public sealed record ActionResult(bool Ok, bool Online, string Error, bool MacLocked = false)
{
    public static readonly ActionResult Success = new(true, true, "");
    public static ActionResult Fail(string error, bool online = true, bool macLocked = false) => new(false, online, error, macLocked);
}

public enum TapbackKind { Love, Like, Dislike, Laugh, Emphasize, Question }

/// <summary>
/// The typed face of the Mac bridge. Every call maps to one bridge tool invocation
/// with the same argv the Linux client uses, so the Mac sees nothing new.
/// </summary>
/// <remarks>
/// Invariants carried over from Blip (AGENTS.md, docs/SECURITY.md):
/// message text, captions, search queries and reply bodies travel on stdin, never argv;
/// nothing here writes message text to disk; every send passes <c>--yes</c> only
/// because the person pressed Send on that one message.
/// </remarks>
public sealed class BlipClient(IBridgeTransport transport, BridgeConfig config)
{
    private readonly SavedContactResolver _contacts = new(transport);
    private ActionResult? _customReactionSupport;
    public const int MaxTextChars = 4000;               // imsg-send refuses longer
    public const long MaxFileBytes = 100L * 1024 * 1024; // the Mac's ceiling both ways
    // imsg-send allows 150 seconds for Messages to answer its Automation request.
    private static readonly TimeSpan SendTimeout = TimeSpan.FromMinutes(3);

    public BridgeConfig Config { get; } = config;

    /// <summary>The shim injects these on every imsg call; so does blip-bridged on the serve channel.</summary>
    private List<string> ImsgArgs(params string[] args)
    {
        var a = new List<string>(args.Length + 2);
        a.AddRange(args);
        if (Config.HideSpam) a.Add("--hide-spam");
        if (Config.HideUnknown) a.Add("--hide-unknown");
        return a;
    }

    private async Task<T> QueryJsonAsync<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        IReadOnlyList<string> args, string? stdin, CancellationToken ct)
    {
        var r = await transport.QueryAsync(args, stdin, ct).ConfigureAwait(false);
        if (r.Offline) throw new BridgeOfflineException(r.Reason);
        if (!r.Ok) throw new BridgeException(r.Status, $"imsg {args.FirstOrDefault(a => !a.StartsWith('-'))}: {r.Reason}");
        return JsonSerializer.Deserialize(r.Stdout, type)
               ?? throw new BridgeException(BridgeExit.TempFail, "empty reply from the bridge");
    }

    // ------------------------------------------------------------ reads

    public async Task<IReadOnlyList<ChatInfo>> ChatsAsync(int n = ConversationList.ChatListLimit, CancellationToken ct = default, bool inbox = false) =>
        await QueryJsonAsync(BlipJson.Default.ListChatInfo,
            inbox ? ["--json", "chats", n.ToString(), "--hide-spam", "--hide-unknown"] : ImsgArgs("--json", "chats", n.ToString()),
            null, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<GroupInfo>> GroupsAsync(CancellationToken ct = default) =>
        await QueryJsonAsync(BlipJson.Default.ListGroupInfo, ImsgArgs("--json", "groups"), null, ct).ConfigureAwait(false);

    public Task<ReadStateSnapshot> ReadStateAsync(CancellationToken ct = default) =>
        QueryJsonAsync(BlipJson.Default.ReadStateSnapshot, ImsgArgs("--json", "read-state"), null, ct);

    /// <summary>Folder membership comes from explicit queries, independent of inbox hide settings.</summary>
    public async Task<IReadOnlyList<Conversation>> FolderAsync(ConversationFolder folder, CancellationToken ct = default)
    {
        var inbox = await SidebarAsync(ct, inbox: true).ConfigureAwait(false);
        if (folder == ConversationFolder.Messages) return inbox.Build().Where(c => c.IsKnownContact).ToList();
        return (await CreateFolderIndex(inbox, ct).LoadAsync(folder).ConfigureAwait(false))[folder];
    }

    /// <summary>Share only reads taken for the same live inbox refresh.</summary>
    public FolderIndex CreateFolderIndex(SidebarData inbox, CancellationToken ct = default)
    {
        Task<List<ChatInfo>> Chats(bool hideSpam)
        {
            List<string> args = ["--json", "chats", ConversationList.ChatListLimit.ToString()];
            if (hideSpam) args.Add("--hide-spam");
            return QueryJsonAsync(BlipJson.Default.ListChatInfo, args, null, ct);
        }

        return new FolderIndex(inbox, () => Chats(true), () => Chats(false),
            () => Config.HideSpam || Config.HideUnknown
                ? QueryJsonAsync(BlipJson.Default.ReadStateSnapshot, ["--json", "read-state"], null, ct)
                : Task.FromResult(inbox.ReadState));
    }

    /// <summary>Whether someone is logged in at the Mac's screen. Reads work either way; sends do not.</summary>
    public Task<SessionInfo> SessionAsync(CancellationToken ct = default) =>
        QueryJsonAsync(BlipJson.Default.SessionInfo, ["--json", "session"], null, ct);

    /// <summary>Ask Messages to list its services over the same SSH connection used for a send.</summary>
    public async Task<ActionResult> CheckMessagesAccessAsync(CancellationToken ct = default)
    {
        var r = await RunAsync(BridgeTool.ImsgSend, ["--list-services"], default, SendTimeout, ct).ConfigureAwait(false);
        if (!r.Ok) return SendToolOutcome(r);
        return string.IsNullOrWhiteSpace(r.Text)
            ? ActionResult.Fail("Messages returned no services. Check the signed-in account in Messages on the Mac.")
            : ActionResult.Success;
    }

    /// <summary>The sidebar's raw inputs: chats + read-state + groups, fetched in parallel (the serve pool has two channels).</summary>
    public async Task<SidebarData> SidebarAsync(CancellationToken ct = default, bool inbox = false,
        Func<SidebarData, Task>? showBeforeContactLookup = null)
    {
        var chats = ChatsAsync(ct: ct, inbox: inbox);
        var read = ReadStateAsync(ct);
        var groups = GroupsAsync(ct);
        await Task.WhenAll(chats, read, groups).ConfigureAwait(false);
        var data = new SidebarData(chats.Result, read.Result, groups.Result);
        if (!chats.Result.Any(SavedContactResolver.NeedsLookup)) return data;
        if (showBeforeContactLookup is not null) await showBeforeContactLookup(data).ConfigureAwait(false);
        return data with { Chats = await _contacts.ResolveAsync(chats.Result, ct).ConfigureAwait(false) };
    }

    /// <summary>The sidebar, built.</summary>
    public async Task<IReadOnlyList<Conversation>> ConversationsAsync(CancellationToken ct = default) =>
        (await SidebarAsync(ct).ConfigureAwait(false)).Build();

    /// <summary>One conversation, oldest → newest, with tapbacks, replies, attachments and receipts folded in.</summary>
    public async Task<IReadOnlyList<Message>> ThreadAsync(string chat, int limit = 80, CancellationToken ct = default)
    {
        RequireValidChat(chat);
        var msgs = await QueryJsonAsync(BlipJson.Default.ListMessage,
            ImsgArgs("--json", "--rich", "thread", "--chat", chat, limit.ToString()), null, ct).ConfigureAwait(false);
        return msgs.Where(m => m.Tapback != true).OrderBy(m => m.Ts, StringComparer.Ordinal).ThenBy(m => m.Id).ToList();
    }

    /// <summary>Full-text search. The query is message text, so it rides stdin.</summary>
    public async Task<IReadOnlyList<Message>> SearchAsync(string query, int n = 50, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        return await QueryJsonAsync(BlipJson.Default.ListMessage,
            ImsgArgs("--json", "search", "--stdin", n.ToString()), query, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------ sends

    /// <summary>Send one text message. The caller must only call this for a message the person sent.</summary>
    public async Task<ActionResult> SendTextAsync(Conversation conv, string text, SendService service = SendService.IMessage,
        CancellationToken ct = default)
    {
        text = text.Trim();
        if (text.Length == 0) return ActionResult.Fail("message is empty");
        if (text.Length > MaxTextChars) return ActionResult.Fail($"message is longer than {MaxTextChars} characters");
        var target = Target(conv, service);
        if (target.Error is { } err) return ActionResult.Fail(err);
        // --keep-dashes: the person's punctuation is theirs (upstream scrubs em dashes by default).
        var args = target.Args.Concat(["--yes", "--text-stdin", "--keep-dashes"]).ToList();
        return SendToolOutcome(await RunAsync(BridgeTool.ImsgSend, args, Encoding.UTF8.GetBytes(text), SendTimeout, ct).ConfigureAwait(false));
    }

    /// <summary>Send a file (≤100 MB) with an optional caption. Bytes cross on stdin, never as a Mac path.</summary>
    public async Task<ActionResult> SendFileAsync(Conversation conv, string path, string caption = "",
        SendService service = SendService.IMessage, CancellationToken ct = default)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return ActionResult.Fail($"no such file: {info.Name}");
        if (info.Length == 0) return ActionResult.Fail("file is empty");
        if (info.Length > MaxFileBytes) return ActionResult.Fail("file is larger than 100 MB");
        var target = Target(conv, service);
        if (target.Error is { } err) return ActionResult.Fail(err);

        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (bytes.LongLength != info.Length) return ActionResult.Fail("file changed while it was being read");
        var cap = Encoding.UTF8.GetBytes(caption.Trim());
        var args = target.Args.Concat([
            "--file-stdin", "--name", info.Name, "--yes",
            "--file-bytes", bytes.Length.ToString(),   // the Mac refuses a short stream instead of sending a truncated file
            "--keep-dashes",
        ]).ToList();
        byte[] stdin = bytes;
        if (cap.Length > 0)
        {
            args.AddRange(["--text-stdin-bytes", cap.Length.ToString()]);
            stdin = [.. cap, .. bytes];
        }
        return SendToolOutcome(await RunAsync(BridgeTool.ImsgSend, args, stdin, SendTimeout, ct).ConfigureAwait(false));
    }

    private bool _replyToolAvailable;

    public async Task<ActionResult> CheckThreadedRepliesAsync(CancellationToken ct = default)
    {
        if (!Config.Replies) return ActionResult.Fail("Enable threaded replies in Settings.");
        if (_replyToolAvailable) return ActionResult.Success;
        var help = await RunAsync(BridgeTool.ImsgReply, ["--help"], default, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (!help.Ok)
            return help.Status == BridgeExit.Usage && help.Reason.Contains("not a Blip tool", StringComparison.OrdinalIgnoreCase)
                ? ActionResult.Fail("Threaded replies require a Mac bridge that provides imsg-reply.")
                : Outcome(help);
        _replyToolAvailable = true;
        return ActionResult.Success;
    }

    /// <summary>Send a native threaded reply through Messages on the Mac.</summary>
    public async Task<ActionResult> ReplyAsync(Message to, string text, CancellationToken ct = default)
    {
        if (!Config.Replies) return ActionResult.Fail("replies are off: set replies=on");
        if (string.IsNullOrEmpty(to.Guid)) return ActionResult.Fail("this message has no GUID");
        text = text.Trim();
        if (text.Length == 0) return ActionResult.Fail("reply is empty");
        var r = await RunAsync(BridgeTool.ImsgReply, ["--guid", to.Guid, "--yes", "--text-stdin"],
            Encoding.UTF8.GetBytes(text), TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
        if (!r.Ok && IsScreenLocked(r.Reason))
            return ActionResult.Fail("The bridge Mac is locked. Sending a threaded reply requires an unlocked Messages window on that Mac.", macLocked: true);
        return Outcome(r);
    }

    /// <summary>Add or remove a classic tapback when reactions are enabled.</summary>
    public async Task<ActionResult> ReactAsync(Message to, TapbackKind kind, bool remove, CancellationToken ct = default)
    {
        if (!Config.Tapbacks) return ActionResult.Fail("tapbacks are off: set tapbacks=on");
        if (string.IsNullOrEmpty(to.Guid)) return ActionResult.Fail("this message has no GUID");
        var args = new List<string> { "--guid", to.Guid, kind.ToString().ToLowerInvariant() };
        if (remove) args.Add("--remove");
        args.Add("--yes");
        return await RunReactionAsync(args, default, ct).ConfigureAwait(false);
    }

    public async Task<ActionResult> CheckCustomReactionsAsync(CancellationToken ct = default)
    {
        if (!Config.Tapbacks) return ActionResult.Fail("Enable Tapbacks in Settings.");
        if (_customReactionSupport is { } cached) return cached;
        var help = await RunAsync(BridgeTool.ImsgReact, ["--help"], default, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (!help.Ok) return Outcome(help);
        return _customReactionSupport = help.Text.Contains("--emoji-stdin", StringComparison.Ordinal)
            ? ActionResult.Success : ActionResult.Fail("This Mac bridge supports the six classic Tapbacks. Update the bridge to use more emoji.");
    }

    public async Task<ActionResult> ReactWithEmojiAsync(Message to, string emoji, string name, bool remove, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(to.Guid)) return ActionResult.Fail("this message has no GUID");
        var support = await CheckCustomReactionsAsync(ct).ConfigureAwait(false);
        if (!support.Ok) return support;
        var args = new List<string> { "--guid", to.Guid, "--emoji-stdin" };
        if (remove) args.Add("--remove");
        args.Add("--yes");
        var json = JsonSerializer.SerializeToUtf8Bytes(new ReactEmoji(emoji, name), ServeJson.Default.ReactEmoji);
        return await RunReactionAsync(args, json, ct).ConfigureAwait(false);
    }

    private async Task<ActionResult> RunReactionAsync(List<string> args, ReadOnlyMemory<byte> stdin, CancellationToken ct)
    {
        try
        {
            // The bridge may wait for Messages' UI lock, find the bubble, then wait for its database confirmation.
            var result = await transport.RunAsync(BridgeTool.ImsgReact, args, stdin, TimeSpan.FromMinutes(4), ct).ConfigureAwait(false);
            if (result.Ok) return ActionResult.Success;
            // imsg-react also uses exit 69 when Messages cannot open its picker on a reachable Mac.
            var reason = result.Reason;
            if (IsScreenLocked(reason))
                return ActionResult.Fail("The bridge Mac is locked. Sending a Tapback requires an unlocked Messages window on that Mac.", macLocked: true);
            return ActionResult.Fail(reason);
        }
        catch (BridgeException e)
        {
            return ActionResult.Fail(e.Message, online: e is not BridgeOfflineException);
        }
    }

    /// <summary>
    /// Mark one conversation read on the Mac (syncs to the iPhone like any read).
    /// <paramref name="through"/> rejects a stale read when a newer inbound has arrived.
    /// This brings Messages to the front on the Mac, so the UI only calls it when push_read=on.
    /// </summary>
    public async Task<ActionResult> MarkReadAsync(string chat, string? through = null, CancellationToken ct = default)
    {
        RequireValidChat(chat);
        var args = new List<string> { "--chat", chat };
        if (!string.IsNullOrEmpty(through)) args.AddRange(["--through", through]);
        return ReadOutcome(await RunAsync(BridgeTool.ImsgRead, args, default, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false));
    }

    /// <summary>Mark everything read. Leaves the Mac alone: no window raised, no selection change.</summary>
    public async Task<ActionResult> MarkAllReadAsync(CancellationToken ct = default) =>
        ReadOutcome(await RunAsync(BridgeTool.ImsgRead, ["--all"], default, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false));

    // ------------------------------------------------------------ binary fetches

    /// <summary>Stream one attachment. <paramref name="previewMaxDim"/> &gt; 0 asks the Mac for a JPEG
    /// (HEIC converted by sips) resampled to that long edge, as the Linux client does for inline images.</summary>
    /// <param name="convertJpeg">Full-size JPEG of an image (HEIC needs a codec Windows lacks by default).</param>
    public async Task<ActionResult> FetchAttachmentAsync(string id, Stream destination, int previewMaxDim = 0,
        bool png = false, bool convertJpeg = false, CancellationToken ct = default)
    {
        if (!id.All(char.IsAsciiDigit) || id.Length is 0 or > 18) return ActionResult.Fail("bad attachment id");
        var args = new List<string> { "attachment", id };
        if (previewMaxDim > 0 || convertJpeg || png) args.Add(png ? "--png" : "--jpeg");
        if (previewMaxDim > 0) args.AddRange(["--max-dim", previewMaxDim.ToString()]);
        var r = await transport.StreamAsync(BridgeTool.Imsg, args, destination, MaxFileBytes, ct).ConfigureAwait(false);
        return Outcome(r);
    }

    /// <summary>A contact photo (DM) or a group's own photo, as JPEG; null when there is none.</summary>
    public async Task<byte[]?> AvatarAsync(string chatOrHandle, CancellationToken ct = default) =>
        (await AvatarLookupAsync(chatOrHandle, ct).ConfigureAwait(false)).Bytes;

    /// <summary>
    /// A contact or group photo, telling "the Mac has none" (<c>imsg avatar</c> exits 1:
    /// <see cref="AvatarLookup.Known"/> with null bytes, safe to cache) apart from "could not ask"
    /// (any other status: not known, do not cache).
    /// </summary>
    public async Task<AvatarLookup> AvatarLookupAsync(string chatOrHandle, CancellationToken ct = default)
    {
        RequireValidChat(chatOrHandle);
        string[] args = ChatIds.IsGroupChat(chatOrHandle) ? ["avatar", "--chat", chatOrHandle] : ["avatar", "--", chatOrHandle];
        using var ms = new MemoryStream();
        var r = await transport.StreamAsync(BridgeTool.Imsg, args, ms, 8 << 20, ct).ConfigureAwait(false);
        if (r.Ok && ms.Length > 0) return new AvatarLookup(true, ms.ToArray());
        return new AvatarLookup(r.Status is 0 or 1, null);
    }

    // ------------------------------------------------------------ helpers

    private sealed record SendTarget(IReadOnlyList<string> Args, string? Error);

    /// <summary>collector.ts resolveTarget: --chat-id GUID for a group, --to id (+service) for a DM.</summary>
    private static SendTarget Target(Conversation conv, SendService service)
    {
        if (conv.IsGroup)
            return conv.GroupGuid.Length == 0
                ? new SendTarget([], "group id unknown: refusing to send")
                : new SendTarget(["--chat-id", conv.GroupGuid], null);
        if (!ChatIds.IsValid(conv.Id)) return new SendTarget([], "not a sendable address");
        // Green threads go out on their own service, never silently as iMessage.
        return service == SendService.IMessage
            ? new SendTarget(["--to", conv.Id], null)
            : new SendTarget(["--to", conv.Id, "--service", service.Wire()], null);
    }

    private async Task<BridgeResult> RunAsync(BridgeTool tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin,
        TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await transport.RunAsync(tool, args, stdin, timeout, ct).ConfigureAwait(false);
        }
        catch (BridgeException e)
        {
            return new BridgeResult(e.Status, [], e.Message);
        }
    }

    private static ActionResult SendToolOutcome(BridgeResult r)
    {
        if (r.Ok) return ActionResult.Success;
        var reason = r.Reason;
        if (reason.Contains("(-1712)", StringComparison.Ordinal))
            return ActionResult.Fail("Messages on the Mac timed out (-1712). Open Messages there, dismiss any prompts, and quit and reopen it if unresponsive.");
        if (reason.Contains("(-1743)", StringComparison.Ordinal))
            return ActionResult.Fail("The Mac denied Automation access (-1743). Enable Messages under System Settings → Privacy & Security → Automation → sshd-keygen-wrapper.");
        return r.Status == BridgeExit.NoPerm ? ActionResult.Fail(reason) : Outcome(r);
    }

    private static bool IsScreenLocked(string reason) =>
        reason.Contains("the Mac's screen is locked", StringComparison.OrdinalIgnoreCase);

    private static ActionResult ReadOutcome(BridgeResult r) =>
        !r.Ok && IsScreenLocked(r.Reason)
            ? ActionResult.Fail("The bridge Mac is locked. Reads are saved here until the Mac is unlocked.", macLocked: true)
            : Outcome(r);

    private static ActionResult Outcome(BridgeResult r) => r.Status switch
    {
        BridgeExit.Ok => ActionResult.Success,
        BridgeExit.Unavailable => ActionResult.Fail("Mac unreachable", online: false),
        BridgeExit.NoPerm => ActionResult.Fail("the Mac needs Accessibility for sshd-keygen-wrapper (run blip-check on the Mac)"),
        _ => ActionResult.Fail(r.Reason.Length > 240 ? r.Reason[..240] : r.Reason),
    };

    private static void RequireValidChat(string chat)
    {
        if (!ChatIds.IsValid(chat)) throw new ArgumentException("not a chat id the bridge accepts", nameof(chat));
    }
}

/// <summary>The three reads behind the sidebar, kept raw so they can be snapshotted and rebuilt.</summary>
public sealed record SidebarData(IReadOnlyList<ChatInfo> Chats, ReadStateSnapshot ReadState, IReadOnlyList<GroupInfo> Groups)
{
    public IReadOnlyList<Conversation> Build() => ConversationList.Build(Chats, ReadState, Groups);
}

/// <param name="Known">The Mac answered: <paramref name="Bytes"/> is the photo, or null for none.</param>
public readonly record struct AvatarLookup(bool Known, byte[]? Bytes);
