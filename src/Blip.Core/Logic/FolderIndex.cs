using Blip.Core.Protocol;

namespace Blip.Core.Logic;

using FolderLists = IReadOnlyDictionary<ConversationFolder, IReadOnlyList<Conversation>>;

/// <summary>On-demand folder lists for one live sidebar. A watch refresh starts a new index.</summary>
public sealed class FolderIndex
{
    private readonly SidebarData _inbox;
    private readonly SharedRead<List<ChatInfo>> _withoutSpam;
    private readonly SharedRead<List<ChatInfo>> _all;
    private readonly SharedRead<ReadStateSnapshot> _read;
    private readonly SharedRead<FolderLists> _otherFolders;
    private readonly SharedRead<FolderLists> _spam;

    internal FolderIndex(SidebarData inbox, Func<Task<List<ChatInfo>>> withoutSpam,
        Func<Task<List<ChatInfo>>> all, Func<Task<ReadStateSnapshot>> read)
    {
        _inbox = inbox;
        _withoutSpam = new(withoutSpam);
        _all = new(all);
        _read = new(read);
        _otherFolders = new(BuildNonSpamAsync);
        _spam = new(BuildSpamAsync);
    }

    /// <summary>Load the requested filter and any siblings that use exactly the same bridge reads.</summary>
    public Task<FolderLists> LoadAsync(ConversationFolder folder) => folder switch
    {
        ConversationFolder.Spam => _spam.GetAsync(),
        ConversationFolder.UnknownSenders or ConversationFolder.Transactions or ConversationFolder.Promotions => _otherFolders.GetAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(folder)),
    };

    private async Task<FolderLists> BuildNonSpamAsync()
    {
        var chats = _withoutSpam.GetAsync();
        var read = _read.GetAsync();
        await Task.WhenAll(chats, read).ConfigureAwait(false);
        var visible = Handles(_inbox.Chats);
        var saved = _inbox.Chats.Where(c => c.SavedContactName is not null).ToDictionary(c => c.Id, c => c.SavedContactName);
        var rows = chats.Result.Select(c => saved.TryGetValue(c.Id, out var name) ? c with { SavedContactName = name } : c).ToList();
        bool Filtered(ChatInfo c) => !visible.Contains(c.Id) && !c.Aliases.Any(visible.Contains);
        var conversations = ConversationList.Build(rows, read.Result, _inbox.Groups);
        var unknown = conversations.Where(c => !c.IsKnownContact || (!visible.Contains(c.Id) && !c.Aliases.Any(visible.Contains))).ToList();
        var business = rows.Where(c => Filtered(c) || (c.SavedContactName is null && string.IsNullOrWhiteSpace(c.LastName)
            && string.IsNullOrWhiteSpace(c.Name) && string.IsNullOrWhiteSpace(c.PinName) && !c.Pinned)).ToList();
        IReadOnlyList<Conversation> Category(ConversationFolder folder) => ConversationList.Build(
            business.Where(c => ConversationFolders.MatchesBusinessFolder(c, folder)).ToList(), read.Result, _inbox.Groups);
        return new Dictionary<ConversationFolder, IReadOnlyList<Conversation>>()
        {
            [ConversationFolder.UnknownSenders] = unknown,
            [ConversationFolder.Transactions] = Category(ConversationFolder.Transactions),
            [ConversationFolder.Promotions] = Category(ConversationFolder.Promotions),
        };
    }

    private async Task<FolderLists> BuildSpamAsync()
    {
        var nonSpam = _withoutSpam.GetAsync();
        var all = _all.GetAsync();
        var read = _read.GetAsync();
        await Task.WhenAll(nonSpam, all, read).ConfigureAwait(false);
        var visible = Handles(nonSpam.Result);
        var rows = all.Result.Where(c => !visible.Contains(c.Id) && !c.Aliases.Any(visible.Contains)).ToList();
        return new Dictionary<ConversationFolder, IReadOnlyList<Conversation>>
        {
            [ConversationFolder.Spam] = ConversationList.Build(rows, read.Result, _inbox.Groups),
        };
    }

    private static HashSet<string> Handles(IReadOnlyList<ChatInfo> rows) =>
        rows.SelectMany(c => c.Aliases.Prepend(c.Id)).ToHashSet(StringComparer.Ordinal);

    // Folder switches can overlap. Share the in-flight request, and allow a failed read to be retried.
    private sealed class SharedRead<T>(Func<Task<T>> load)
    {
        private readonly object _gate = new();
        private Task<T>? _task;
        public Task<T> GetAsync()
        {
            lock (_gate)
            {
                if (_task is null || _task.IsFaulted || _task.IsCanceled) _task = load();
                return _task;
            }
        }
    }
}
