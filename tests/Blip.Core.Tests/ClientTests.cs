using System.Text;
using Blip.Core.Config;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Transport;

namespace Blip.Core.Tests;

public class ClientTests
{
    private static readonly Conversation Dm = new() { Id = "+15551234567", Title = "Pat" };
    private static readonly Conversation Group = new() { Id = "chat1", Title = "Crew", IsGroup = true, GroupGuid = "iMessage;+;chat1" };

    private static (BlipClient, FakeTransport) Make(BridgeConfig? cfg = null)
    {
        var t = new FakeTransport();
        return (new BlipClient(t, cfg ?? new BridgeConfig { Host = "you@your-mac" }), t);
    }

    [Theory]
    [InlineData(ConversationFolder.Messages, "+10000")]
    [InlineData(ConversationFolder.UnknownSenders, "+10001,+10002,+10004")]
    [InlineData(ConversationFolder.Transactions, "+10001")]
    [InlineData(ConversationFolder.Promotions, "+10002")]
    [InlineData(ConversationFolder.Spam, "+10003")]
    public async Task Folder_membership_uses_the_Mac_filters_independently_of_inbox_settings(ConversationFolder folder, string ids)
    {
        var (client, transport) = Make(new BridgeConfig { Host = "user@mac", HideSpam = false, HideUnknown = false });
        var regular = new ChatInfo { Id = "+10000", Service = "SMS", LastName = "Pat", LastText = "See you at the sale" };
        var order = new ChatInfo { Id = "+10001", Service = "RCS", LastText = "Your order has shipped" };
        var promo = new ChatInfo { Id = "+10002", Service = "SMS", LastText = "Save 25% off your next order" };
        var junk = new ChatInfo { Id = "+10003", Service = "SMS", LastText = "Special offer" };
        transport.Respond = call =>
        {
            if (!call.Args.Contains("chats")) return new BridgeResult(0,
                Encoding.UTF8.GetBytes(call.Args.Contains("groups") ? "[]" : """{"chats":[]}"""), "");
            List<ChatInfo> chats = [regular, new ChatInfo { Id = "+10004", Name = "Displayed business name", Pinned = true }];
            if (!call.Args.Contains("--hide-unknown")) chats.AddRange([order, promo]);
            if (!call.Args.Contains("--hide-spam")) chats.Add(junk);
            return new BridgeResult(0, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(chats, BlipJson.Default.ListChatInfo), "");
        };
        Assert.Equal(ids.Split(','), (await client.FolderAsync(folder)).Select(row => row.Id).Order());
    }

    [Fact]
    public async Task Text_rides_stdin_never_argv()
    {
        var (c, t) = Make();
        const string body = "secret 'quoted' -- --yes; $(rm -rf)";
        var r = await c.SendTextAsync(Dm, body);
        Assert.True(r.Ok);
        var call = Assert.Single(t.Calls);
        Assert.Equal(BridgeTool.ImsgSend, call.Tool);
        Assert.Equal(["--to", "+15551234567", "--yes", "--text-stdin", "--keep-dashes"], call.Args);
        Assert.Equal(body, Encoding.UTF8.GetString(call.Stdin));
        Assert.DoesNotContain(call.Args, a => a.Contains("secret"));
    }

    [Fact]
    public async Task Group_sends_by_guid_and_ignores_service()
    {
        var (c, t) = Make();
        await c.SendTextAsync(Group, "hi", SendService.SMS);
        Assert.Equal(["--chat-id", "iMessage;+;chat1", "--yes", "--text-stdin", "--keep-dashes"], t.Calls[0].Args);
    }

    [Fact]
    public async Task Green_dm_names_its_service()
    {
        var (c, t) = Make();
        await c.SendTextAsync(Dm, "hi", SendService.SMS);
        Assert.Equal(["--to", "+15551234567", "--service", "SMS", "--yes", "--text-stdin", "--keep-dashes"], t.Calls[0].Args);
    }

    [Fact]
    public async Task Group_without_guid_refuses_before_reaching_the_mac()
    {
        var (c, t) = Make();
        var r = await c.SendTextAsync(Group with { GroupGuid = "" }, "hi");
        Assert.False(r.Ok);
        Assert.Empty(t.Calls);
    }

    [Fact]
    public async Task Empty_and_oversized_text_never_send()
    {
        var (c, t) = Make();
        Assert.False((await c.SendTextAsync(Dm, "   ")).Ok);
        Assert.False((await c.SendTextAsync(Dm, new string('a', 4001))).Ok);
        Assert.Empty(t.Calls);
    }

    [Fact]
    public async Task File_send_puts_caption_ahead_of_bytes_on_stdin()
    {
        var (c, t) = Make();
        var path = Path.Combine(Path.GetTempPath(), $"blip-test-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        try
        {
            var r = await c.SendFileAsync(Dm, path, "look");
            Assert.True(r.Ok);
            var call = t.Calls.Single();
            Assert.Equal(["--to", "+15551234567", "--file-stdin", "--name", Path.GetFileName(path), "--yes",
                "--file-bytes", "4", "--keep-dashes", "--text-stdin-bytes", "4"], call.Args);
            Assert.Equal([.. "look"u8.ToArray(), 1, 2, 3, 4], call.Stdin);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Reads_go_through_the_serve_path_with_shim_flags()
    {
        var (c, t) = Make(new BridgeConfig { Host = "you@your-mac", HideSpam = true });
        t.Respond = call => call.Args.Contains("thread") ? FakeTransport.Json("thread-dm.json") : FakeTransport.Json("chats.json");
        var msgs = await c.ThreadAsync("+15550100011");
        Assert.Equal(3, msgs.Count);
        var call = t.Calls.Single();
        Assert.True(call.ViaServe);
        Assert.Equal(["--json", "--rich", "thread", "--chat", "+15550100011", "80", "--hide-spam"], call.Args);
    }

    [Fact]
    public async Task Search_query_rides_stdin()
    {
        var (c, t) = Make();
        t.Respond = _ => new BridgeResult(0, "[]"u8.ToArray(), "");
        await c.SearchAsync("dinner plans");
        var call = t.Calls.Single();
        Assert.Equal(["--json", "search", "--stdin", "50"], call.Args);
        Assert.Equal("dinner plans", Encoding.UTF8.GetString(call.Stdin));
    }

    [Fact]
    public async Task Disabled_reactions_and_replies_are_refused_locally()
    {
        var (c, t) = Make(new BridgeConfig { Tapbacks = false, Replies = false });
        var m = new Message { Guid = "g1" };
        Assert.False((await c.ReactAsync(m, TapbackKind.Love, false)).Ok);
        Assert.False((await c.ReactWithEmojiAsync(m, "🚀", "rocket", false)).Ok);
        Assert.False((await c.ReplyAsync(m, "hi")).Ok);
        Assert.Empty(t.Calls);
    }

    [Fact]
    public async Task Locked_screen_explains_the_bridge_requirement_without_changing_lock_settings_or_retrying()
    {
        var (client, transport) = Make();
        transport.Respond = _ => new(BridgeExit.NoPerm, [],
            "imsg-react: the Mac's screen is locked, so System Events can reach no window; unlock it, or set the screen saver to Never");
        var result = await client.ReactAsync(new Message { Guid = "target" }, TapbackKind.Like, false);
        Assert.False(result.Ok);
        Assert.True(result.Online);
        Assert.True(result.MacLocked);
        Assert.Equal("The bridge Mac is locked. Sending a Tapback requires an unlocked Messages window on that Mac.", result.Error);
        Assert.Single(transport.Calls);
    }

    [Theory]
    [InlineData(BridgeExit.TempFail)]
    [InlineData(BridgeExit.NoPerm)]
    public async Task Locked_screen_is_normalized_for_read_mark_all_and_reply(int exitCode)
    {
        var (client, transport) = Make(new BridgeConfig { Replies = true });
        transport.Respond = _ => new(exitCode, [],
            "imsg-read: the Mac's screen is locked, so System Events can reach no window; unlock it, or set System Settings → Lock Screen → Start Screen Saver when inactive to Never (README, Keeping the Mac awake)");

        var read = await client.MarkReadAsync("+15550100011", "2026-01-01T00:00:00Z");
        Assert.False(read.Ok);
        Assert.True(read.Online);
        Assert.True(read.MacLocked);
        Assert.Equal("The bridge Mac is locked. Reads are saved here until the Mac is unlocked.", read.Error);

        var all = await client.MarkAllReadAsync();
        Assert.False(all.Ok);
        Assert.True(all.Online);
        Assert.True(all.MacLocked);
        Assert.Equal("The bridge Mac is locked. Reads are saved here until the Mac is unlocked.", all.Error);

        var reply = await client.ReplyAsync(new Message { Guid = "guid-1" }, "hi");
        Assert.False(reply.Ok);
        Assert.True(reply.Online);
        Assert.True(reply.MacLocked);
        Assert.Equal("The bridge Mac is locked. Sending a threaded reply requires an unlocked Messages window on that Mac.", reply.Error);
    }

    [Fact]
    public async Task Reactions_distinguish_a_picker_failure_from_a_connection_failure()
    {
        var (client, transport) = Make();
        var target = new Message { Guid = "target" };
        const string reason = "Messages did not open its tapback picker";
        transport.Respond = _ => new(BridgeExit.Unavailable, """{"ok":false,"code":"no-picker"}"""u8.ToArray(), reason);
        var refused = await client.ReactAsync(target, TapbackKind.Like, false);
        Assert.False(refused.Ok);
        Assert.True(refused.Online);
        Assert.Equal(reason, refused.Error);

        transport.Respond = _ => throw new BridgeOfflineException("connection lost");
        var offline = await client.ReactAsync(target, TapbackKind.Like, false);
        Assert.False(offline.Ok);
        Assert.False(offline.Online);
        Assert.Equal("connection lost", offline.Error);
        Assert.Equal(2, transport.Calls.Count);
    }

    [Fact]
    public async Task Custom_reactions_probe_once_and_send_the_cluster_and_name_on_stdin()
    {
        var (client, transport) = Make(new BridgeConfig { Tapbacks = true });
        transport.Respond = _ => new(0, "--emoji-stdin"u8.ToArray(), "");
        var target = new Message { Guid = "guid-1" };
        foreach (var remove in new[] { false, true })
        {
            Assert.True((await client.ReactWithEmojiAsync(target, "👩🏽‍💻", "woman technologist: medium skin tone", remove)).Ok);
            var call = transport.Calls.Last();
            Assert.Equal(BridgeTool.ImsgReact, call.Tool);
            Assert.Equal(remove ? ["--guid", "guid-1", "--emoji-stdin", "--remove", "--yes"]
                : new[] { "--guid", "guid-1", "--emoji-stdin", "--yes" }, call.Args);
            using var json = System.Text.Json.JsonDocument.Parse(call.Stdin);
            Assert.Equal("👩🏽‍💻", json.RootElement.GetProperty("emoji").GetString());
            Assert.Equal("woman technologist: medium skin tone", json.RootElement.GetProperty("name").GetString());
        }
        Assert.Equal(3, transport.Calls.Count);
        Assert.Equal(["--help"], transport.Calls[0].Args);
    }

    [Fact]
    public async Task Older_bridges_offer_classic_reactions_after_custom_emoji_is_declined()
    {
        var (client, transport) = Make(new BridgeConfig { Tapbacks = true });
        transport.Respond = _ => new(0, "love like dislike laugh emphasize question"u8.ToArray(), "");
        var target = new Message { Guid = "guid-1" };
        Assert.False((await client.ReactWithEmojiAsync(target, "🚀", "rocket", false)).Ok);
        Assert.Single(transport.Calls);
        Assert.True((await client.ReactAsync(target, TapbackKind.Love, false)).Ok);
        Assert.Contains("love", transport.Calls[1].Args);
    }

    [Fact]
    public async Task Send_timeout_is_reported_without_retrying()
    {
        var (c, t) = Make();
        t.Respond = _ => throw new BridgeException(BridgeExit.TempFail, "imsg-send timed out");
        var result = await c.SendTextAsync(Dm, "hello");
        Assert.False(result.Ok);
        Assert.True(result.Online);
        Assert.Equal("imsg-send timed out", result.Error);
        Assert.Single(t.Calls);
    }

    [Theory]
    [InlineData("Messages got an error: AppleEvent timed out. (-1712)", "Open Messages")]
    [InlineData("Not authorized to send Apple events to Messages. (-1743)", "Automation")]
    public async Task Send_explains_the_Mac_automation_error(string error, string guidance)
    {
        var (c, t) = Make();
        t.Respond = _ => new BridgeResult(1, [], error);
        var result = await c.SendTextAsync(Dm, "hello");
        Assert.False(result.Ok);
        Assert.Contains(guidance, result.Error);
        Assert.Single(t.Calls);
    }

    [Theory]
    [InlineData(0, "  iMessage  id=example", "", true)]
    [InlineData(0, "", "", false)]
    [InlineData(1, "", "Automation denied", false)]
    public async Task Messages_access_check_only_lists_services(int status, string stdout, string stderr, bool expected)
    {
        var (c, t) = Make();
        t.Respond = _ => new BridgeResult(status, Encoding.UTF8.GetBytes(stdout), stderr);
        var result = await c.CheckMessagesAccessAsync();
        Assert.Equal(expected, result.Ok);
        if (status != 0) Assert.Equal(stderr, result.Error);
        var call = Assert.Single(t.Calls);
        Assert.Equal(BridgeTool.ImsgSend, call.Tool);
        Assert.Equal(["--list-services"], call.Args);
        Assert.Empty(call.Stdin);
    }

    [Fact]
    public async Task Offline_maps_to_not_online()
    {
        var (c, t) = Make();
        t.Respond = _ => new BridgeResult(BridgeExit.Unavailable, [], "unreachable");
        var r = await c.SendTextAsync(Dm, "hi");
        Assert.False(r.Ok);
        Assert.False(r.Online);
    }

    [Fact]
    public async Task Bad_chat_ids_never_reach_the_bridge()
    {
        var (c, t) = Make();
        await Assert.ThrowsAsync<ArgumentException>(() => c.ThreadAsync("--help"));
        Assert.Empty(t.Calls);
    }

    [Fact]
    public async Task Attachment_ids_must_be_digits()
    {
        var (c, t) = Make();
        var r = await c.FetchAttachmentAsync("../../etc", Stream.Null);
        Assert.False(r.Ok);
        Assert.Empty(t.Calls);
        await c.FetchAttachmentAsync("30", Stream.Null, previewMaxDim: 800);
        Assert.Equal(["attachment", "30", "--jpeg", "--max-dim", "800"], t.Calls.Single().Args);
    }
}
