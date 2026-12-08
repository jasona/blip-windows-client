using System.Collections.ObjectModel;
using System.Threading.Channels;
using Avalonia.Media.Imaging;
using Blip.Core;
using Blip.Core.Cache;
using Blip.Core.Live;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Transport;
using Blip.Windows.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Blip.Windows.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private const int ThreadLimit = 80;
    private const int AvatarWorkers = 2;      // photos queue behind thread loads and image previews
    private const int RecentThreadCount = 5;
    private const int PreviewsPerThread = 4;
    private const int ViewerPhotosPerThread = 2;
    private const int DisplayPage = 32;
    private const string ReadSyncBannerPrefix = "Couldn't mark this conversation read on the Mac. ";
    private const string MacLockedReadBanner =
        "Your Mac is locked, so reads are saved here only. Read syncing will resume once your Mac is unlocked.";
    private const string MarkAllLockedBanner =
        "Marked read here. Your Mac is locked, so reads won't sync to your Mac or iPhone until it's unlocked.";
    private static readonly TimeSpan LockedReadProbeCooldown = TimeSpan.FromSeconds(90);
    private long _generation;
    private long? _threadGeneration;
    private DateTimeOffset? _macLockedRetryAfter;
    private bool _macLockedNoticeShown;
    private int _displayCount = DisplayPage;
    private int _readLimit = ThreadLimit;
    private CancellationTokenSource? _threadRequest;
    private readonly CancellationTokenSource _readLifetime = new();
    private Task _readSync = Task.CompletedTask;
    private (string Chat, long Id, string Through)? _lastReadAttempt;
    private CancellationTokenSource? _viewerPreload;
    private AttachmentMeta[] _viewerCandidates = [];
    private (long Generation, int Limit) _requested;
    private volatile bool _stopped;
    private readonly object _snapshotWrite = new();
    private readonly BlipSession _session;
    private readonly ReadMarks _marks = new();
    private readonly Dictionary<string, (string Text, string[] Files, MessageViewModel? Reply)> _drafts = new();
    private readonly Dictionary<string, DateTimeOffset> _notified = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly Dictionary<string, Bitmap?> _avatars = new(StringComparer.Ordinal);
    private bool _firstLoad = true;
    private int _reloadQueued;
    private IReadOnlyList<Message> _threadModels = [];
    private readonly Dictionary<string, string> _pendingReactions = new(StringComparer.Ordinal);
    private sealed record QueuedSend(
        string ChatId,
        MessageViewModel Bubble,
        string ActiveStatus,
        bool IsAttachment,
        Func<Task<ActionResult>> Execute,
        Action<ActionResult>? OnResult,
        TaskCompletionSource Done);
    private readonly List<(string ChatId, MessageViewModel Bubble)> _pendingSends = [];
    private readonly Queue<QueuedSend> _sendQueue = new();
    private Task _sendDrain = Task.CompletedTask;
    private int _activeSends;
    private int _sendingAttachments;
    private readonly HashSet<long> _claimedSendIds = [];

    // Last data the Mac returned, kept so a conversation opens instantly and so it can be snapshotted.
    private readonly object _dataLock = new();
    // Most recently used first. Only the active thread may hold more than ThreadLimit rows.
    private sealed record CachedThread(string Chat, IReadOnlyList<Message> Rows, long Generation,
        DateTimeOffset LastActivity = default, int MessageCount = 0);
    private sealed record Preload(string Chat, long Generation, Task<IReadOnlyList<Message>> Read);
    private Preload? _preload;
    private readonly SemaphoreSlim _preloadGate = new(1, 1);
    private readonly List<CachedThread> _threadCache = [];
    private SidebarData? _sidebar;
    private int _saveQueued;
    private bool _updatingSidebar;
    private readonly Channel<ConversationViewModel> _avatarQueue = Channel.CreateUnbounded<ConversationViewModel>();

    public ObservableCollection<ConversationViewModel> Conversations { get; } = [];
    /// <summary>What the sidebar shows: <see cref="Conversations"/> through the search filter.</summary>
    public ObservableCollection<ConversationViewModel> VisibleConversations => _visibleRows;
    private readonly SidebarRows _visibleRows = [];
    /// <summary>Messages' pins, in pin order: the grid above the list. Empty while searching (the list shows every match).</summary>
    public ObservableCollection<ConversationViewModel> PinnedConversations { get; } = [];
    public bool HasPinned => PinnedConversations.Count > 0;
    public ObservableCollection<MessageViewModel> Messages { get; } = [];
    public ObservableCollection<string> PendingFiles { get; } = [];

    [ObservableProperty] private ConversationViewModel? _selected;
    [ObservableProperty] private string _composerText = "";
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private BridgeStatus _status = BridgeStatus.Connecting;
    [ObservableProperty] private string _statusText = "Connecting to your Mac…";
    [ObservableProperty] private string _banner = "";
    [ObservableProperty] private string _sendService = "iMessage";
    [ObservableProperty] private MessageViewModel? _replyTarget;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowThreadProgress))]
    private bool _isLoadingThread;
    [ObservableProperty] private bool _hasEarlier;
    [ObservableProperty] private string _newRecipient = "";

    /// <summary>The window tells us whether a toast is needed (not focused, or another conversation open).</summary>
    public Func<bool> IsWindowActive { get; set; } = () => true;
    internal Func<bool> IsThreadEndVisible { get; set; } = () => true;
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>Set by the window: the clipboard belongs to the top-level.</summary>
    public Func<string, Task>? SetClipboard { get; set; }
    /// <summary>Raised after the open thread changed, so the view can keep the scroll at the bottom.</summary>
    public event Action? ThreadUpdated;
    internal event Action<string>? ReactionAdded;

    public bool TapbacksEnabled => !IsReadOnlyFolder && _session.Config.Tapbacks;
    public bool RepliesEnabled => !IsReadOnlyFolder && _session.Config.Replies;
    public int UnreadTotal => Conversations.Count(c => c.IsUnread);
    public bool IsSending => _activeSends > 0;
    public bool IsSendingAttachments => _sendingAttachments > 0;
    public bool ShowThreadProgress => IsLoadingThread || IsSending;
    public bool HasBanner => Banner.Length > 0;
    public bool HasReplyTarget => ReplyTarget is not null;
    public bool CanCompose => !IsReadOnlyFolder && Selected?.Model.CanSend == true;
    public bool IsOnline => Status == BridgeStatus.Online;
    /// <summary>Something to send: the send button only shows then, as in Messages.</summary>
    public bool HasDraft => ComposerText.Trim().Length > 0 || PendingFiles.Count > 0;
    public bool HasPendingFiles => PendingFiles.Count > 0;
    public string ComposerHint => SendService switch
    {
        "" => "Message",
        "iMessage" => "iMessage",
        var other => "Text Message · " + other,
    };
    partial void OnSendServiceChanged(string value)
    {
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(SendsGreen));
    }

    public string StatusShort => Status switch
    {
        BridgeStatus.Online => "Connected",
        BridgeStatus.Connecting => "Connecting",
        BridgeStatus.Offline => "Offline",
        _ => "Needs attention",
    };
    /// <summary>SMS and RCS drafts get Messages' green send button.</summary>
    public bool SendsGreen => SendService is not ("" or "iMessage");

    partial void OnStatusChanged(BridgeStatus value)
    {
        OnPropertyChanged(nameof(IsOnline));
        OnPropertyChanged(nameof(StatusShort));
    }
    partial void OnComposerTextChanged(string value) => OnPropertyChanged(nameof(HasDraft));

    public MainViewModel(BlipSession session)
    {
        _session = session;
        Conversations.CollectionChanged += (_, _) => { if (!_updatingSidebar) RefreshVisible(); };
        PendingFiles.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(HasDraft)); OnPropertyChanged(nameof(HasPendingFiles)); };
        session.Monitor.Changed += () => _ = ReloadAsync();
        session.Monitor.StatusChanged += (s, d) => Ui.InvokeAsync(() => OnStatus(s, d));
    }

    public void Start()
    {
        _ = LoadSnapshotAsync();
        for (var i = 0; i < AvatarWorkers; i++) _ = Task.Run(AvatarWorkerAsync);
        _session.Monitor.Start();
        _ = LoadWithoutWatchAsync();
    }

    private async Task LoadWithoutWatchAsync()
    {
        // A connected watch requests the initial sidebar on "ready". Fall back to a
        // direct read if watch is unavailable or still connecting.
        await Task.Delay(TimeSpan.FromMilliseconds(600));
        if (Interlocked.Read(ref _generation) == 0) await ReloadAsync();
    }

    // ------------------------------------------------------------ snapshot (local_cache)

    /// <summary>Paint last session's sidebar before the Mac answers. Live data replaces it moments later.</summary>
    private async Task LoadSnapshotAsync()
    {
        if (_session.Snapshots is not { } store) return;
        var snap = await Task.Run(() => store.Load(SnapshotStore.KeyFor(_session.Config)));
        if (snap is null || _stopped) return;
        lock (_dataLock)
            if (snap.Folders is { } folders)
                foreach (var (folder, rows) in folders)
                    _folderModels.TryAdd(folder, (-1, rows));
        if (ActiveFolder.Folder != ConversationFolder.Messages && !_folders.ContainsKey(ActiveFolder.Folder)
            && _folderModels.ContainsKey(ActiveFolder.Folder))
        {
            ShowCachedFolder();
            RefreshVisible();
        }
        if (!_firstLoad) return;
        var data = new SidebarData(snap.Chats, snap.ReadState ?? new ReadStateSnapshot(), snap.Groups);
        lock (_dataLock)
        {
            if (_sidebar is not null) return;
            _sidebar = data;
            foreach (var (chat, msgs) in snap.Threads.Take(SnapshotStore.MaxThreads))
                _threadCache.Add(new CachedThread(chat, msgs.TakeLast(ThreadLimit).ToArray(), -1));
        }
        ApplyConversations(data.Build(), live: false);
        StatusText = "Showing your last session while connecting to your Mac…";
    }

    private void ScheduleSave()
    {
        if (_session.Snapshots is null || Interlocked.Exchange(ref _saveQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            Interlocked.Exchange(ref _saveQueued, 0);
            lock (_snapshotWrite) if (!_stopped) SaveSnapshot();
        });
    }

    /// <summary>Write the snapshot now (also called on quit). Only data the Mac returned; never a pending bubble.</summary>
    public void SaveSnapshot()
    {
        if (_session.Snapshots is not { } store) return;
        Snapshot snap;
        lock (_dataLock)
        {
            if (_sidebar is null) return;
            var cacheableIds = _sidebar.Chats.Select(chat => chat.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var (folder, list) in _folderModels)
                if (folder != ConversationFolder.Spam) cacheableIds.UnionWith(list.Rows.Select(chat => chat.Id));
            if (_folderModels.TryGetValue(ConversationFolder.Spam, out var spam))
                cacheableIds.ExceptWith(spam.Rows.Select(chat => chat.Id));
            snap = new Snapshot
            {
                Key = SnapshotStore.KeyFor(_session.Config),
                SavedAt = DateTimeOffset.UtcNow,
                Chats = _sidebar.Chats.ToList(),
                ReadState = _sidebar.ReadState,
                Groups = _sidebar.Groups.ToList(),
                Folders = _folderModels.ToDictionary(entry => entry.Key, entry => entry.Value.Rows),
                Threads = _threadCache.Where(t => cacheableIds.Contains(t.Chat)).ToDictionary(t => t.Chat, t => t.Rows.ToList(), StringComparer.Ordinal),
            };
        }
        try { store.Save(snap); } catch { /* a snapshot is a convenience; the Mac is the source */ }
    }

    public async Task StopAsync()
    {
        _stopped = true;
        _readLifetime.Cancel();
        SetViewerPreload([]);
        _threadRequest?.Cancel();
        _indexLifetime?.Cancel();
        _indexLifetime?.Dispose();
        _indexLifetime = null;
        _avatarQueue.Writer.TryComplete();
        await Task.WhenAll(_readSync, _session.StopPhotosAsync(), Task.Run(() => { lock (_snapshotWrite) SaveSnapshot(); }));
    }

    private void RememberThread(Conversation chat, IReadOnlyList<Message> rows, long generation)
    {
        lock (_dataLock)
        {
            _threadCache.RemoveAll(t => t.Chat == chat.Id);
            _threadCache.Insert(0, new CachedThread(chat.Id, rows.TakeLast(ThreadLimit).ToArray(), generation, chat.LastTime, chat.MessageCount));
            if (_threadCache.Count > SnapshotStore.MaxThreads) _threadCache.RemoveAt(_threadCache.Count - 1);
        }
        ScheduleSave();
    }

    private CachedThread? TouchCachedThread(string id)
    {
        lock (_dataLock)
        {
            var index = _threadCache.FindIndex(t => t.Chat == id);
            if (index < 0) return null;
            var cached = _threadCache[index];
            _threadCache.RemoveAt(index);
            _threadCache.Insert(0, cached);
            return cached;
        }
    }

    // Visit the newest row from each list first, including pins in activity order.
    private async Task WarmRecentThreadsAsync(IEnumerable<IReadOnlyList<Conversation>> folders, long generation, CancellationToken ct)
    {
        var recent = folders.SelectMany(rows => rows.Where(c => c.LastTime != DateTimeOffset.MinValue && ChatIds.IsValid(c.Id))
                .OrderByDescending(c => c.LastTime).Take(RecentThreadCount).Select((chat, rank) => (chat, rank)))
            .OrderBy(entry => entry.rank).Select(entry => entry.chat).DistinctBy(chat => chat.Id).ToArray();
        if (recent.Length == 0) return;
        var photos = new List<AttachmentMeta>();
        try { await _preloadGate.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        try
        {
            foreach (var chat in recent)
            {
                if (ct.IsCancellationRequested || generation != Interlocked.Read(ref _generation)) return;
                var cached = TouchCachedThread(chat.Id);
                if (Selected?.Id == chat.Id || (cached?.LastActivity == chat.LastTime && cached.MessageCount == chat.MessageCount))
                {
                    if (cached is not null) photos.AddRange(RecentPhotos(cached.Rows));
                    continue;
                }

                var preload = new Preload(chat.Id, generation, _session.Client.ThreadAsync(chat.Id, ThreadLimit, ct));
                _preload = preload;
                try
                {
                    var rows = await preload.Read;
                    if (ct.IsCancellationRequested || generation != Interlocked.Read(ref _generation)) return;
                    if (ReferenceEquals(_preload, preload)) RememberThread(chat, rows, generation);
                    photos.AddRange(RecentPhotos(rows));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (BridgeOfflineException) { return; }
                catch (Exception e) when (e is BridgeException or System.Text.Json.JsonException or IOException)
                {
                    // The next open can retry this conversation. Other recent threads can still load.
                }
                finally
                {
                    if (ReferenceEquals(_preload, preload)) _preload = null;
                }
            }
        }
        finally { _preloadGate.Release(); }
        if (photos.Count > 0) await _session.Previews.WarmAsync(photos, ct);
    }

    private static IEnumerable<AttachmentMeta> RecentPhotos(IReadOnlyList<Message> rows) =>
        rows.TakeLast(DisplayPage).Reverse().SelectMany(m => m.Attachments ?? [])
            .Where(ImagePreviews.Supports).DistinctBy(a => a.Id).Take(PreviewsPerThread);

    // Called for realized list rows, pins and the selected conversation header.
    public void RequestAvatar(ConversationViewModel row)
    {
        if (_stopped) return;
        if (_avatars.TryGetValue(row.Id, out var photo)) row.Avatar = photo;
        else
        {
            _avatars[row.Id] = null;
            _avatarQueue.Writer.TryWrite(row);
        }
    }

    private async Task AvatarWorkerAsync()
    {
        await foreach (var vm in _avatarQueue.Reader.ReadAllAsync())
        {
            try
            {
                if (_stopped) return;
                var before = _session.Avatars.TryGet(vm.Id);
                if (before?.Bytes is { } cached) ShowAvatar(vm, cached);
                if (before is { Fresh: true }) continue;
                var r = await _session.Client.AvatarLookupAsync(vm.Id);
                if (!r.Known) { await Ui.InvokeAsync(() => _avatars.Remove(vm.Id)); continue; }
                _session.Avatars.Store(vm.Id, r.Bytes);
                if (r.Bytes is { } b && (before?.Bytes is not { } old || !old.AsSpan().SequenceEqual(b))) ShowAvatar(vm, b);
                if (r.Bytes is null && before?.Bytes is not null) SetAvatar(vm, null);
            }
            catch (BridgeOfflineException)
            {
                // Try again on the next sidebar load once the Mac is back.
                await Ui.InvokeAsync(() => { if (_avatars.TryGetValue(vm.Id, out var f) && f is null) _avatars.Remove(vm.Id); });
            }
            catch { /* initials stay */ }
        }
    }

    private void ShowAvatar(ConversationViewModel vm, byte[] bytes)
    {
        Bitmap bmp;
        try { bmp = ImageDecode.ToWidth(bytes, 96); }
        catch { return; }   // a photo we cannot decode: initials stay
        SetAvatar(vm, bmp);
    }

    private void SetAvatar(ConversationViewModel vm, Bitmap? bmp) =>
        Ui.Post(() =>
        {
            _avatars[vm.Id] = bmp;
            vm.Avatar = bmp;
            var inboxRow = Conversations.FirstOrDefault(row => row.Id == vm.Id);
            if (inboxRow is not null) inboxRow.Avatar = bmp;
            var folderRow = _folderRows.FirstOrDefault(row => row.Id == vm.Id);
            if (folderRow is not null) folderRow.Avatar = bmp;
        });

    partial void OnFilterChanged(string value) => RefreshVisible();

    private bool Matches(ConversationViewModel c) => Filter.Length == 0
        || c.Title.Contains(Filter, StringComparison.CurrentCultureIgnoreCase)
        || c.Id.Contains(Filter, StringComparison.OrdinalIgnoreCase);

    private void RefreshVisible(bool switchingFolder = false)
    {
        var searching = Filter.Length > 0;
        IEnumerable<ConversationViewModel> rows = ActiveFolder.Folder == ConversationFolder.Messages ? Conversations.Where(c => c.Model.IsKnownContact) : _folderRows;
        Sync(PinnedConversations, searching ? [] : rows.Where(c => c.Pinned).ToList());
        var visible = rows.Where(c => searching ? Matches(c) : !c.Pinned).ToList();
        if (switchingFolder || _visibleRows.Count == 0) _visibleRows.ReplaceAll(visible);
        else Sync(_visibleRows, visible);
        OnPropertyChanged(nameof(HasPinned));
    }

    private sealed class SidebarRows : ObservableCollection<ConversationViewModel>
    {
        public void ReplaceAll(List<ConversationViewModel> rows)
        {
            if (Count == 0 && rows.Count == 0) return;
            CheckReentrancy();
            Items.Clear();
            foreach (var row in rows) Items.Add(row);
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    /// <summary>A tap on a pinned tile, or a row in the list.</summary>
    [RelayCommand]
    private void Open(ConversationViewModel? c)
    {
        if (c is not null) Selected = c;
    }
    partial void OnBannerChanged(string value) => OnPropertyChanged(nameof(HasBanner));
    partial void OnReplyTargetChanged(MessageViewModel? value) => OnPropertyChanged(nameof(HasReplyTarget));

    private void OnStatus(BridgeStatus s, string detail)
    {
        if (s == BridgeStatus.Online && Status != s)
        {
            _macLockedRetryAfter = null;
            if (_readSync.IsCompleted) _lastReadAttempt = null;
        }
        Status = s;
        StatusText = s switch
        {
            BridgeStatus.Online => "Connected",
            BridgeStatus.Connecting => "Connecting to your Mac…",
            BridgeStatus.Offline => "Mac unreachable" + (detail.Length > 0 ? $": {detail}" : ""),
            _ => detail,
        };
        if (_folderIndex is null && ActiveFolder.Folder != ConversationFolder.Messages && !_folders.ContainsKey(ActiveFolder.Folder))
            FolderStatus = s is BridgeStatus.Offline or BridgeStatus.NeedsAttention ? StatusText : "Loading…";
    }

    // ------------------------------------------------------------ loading

    /// <summary>Reload the list and the open thread. A burst of pushes collapses into at most one extra pass.</summary>
    public async Task ReloadAsync()
    {
        if (_stopped) return;
        Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _reloadQueued, 1);
        if (!await _reloadGate.WaitAsync(0)) return;   // the running pass will see the flag
        try
        {
            while (Interlocked.Exchange(ref _reloadQueued, 0) == 1)
                await ReloadOnceAsync();
        }
        finally
        {
            _reloadGate.Release();
        }
        // A push that landed between the last pass and Release would otherwise be lost.
        if (Volatile.Read(ref _reloadQueued) == 1) _ = ReloadAsync();
    }

    private async Task ReloadOnceAsync()
    {
        try
        {
            var generation = Interlocked.Read(ref _generation);
            var data = await _session.Client.SidebarAsync(inbox: true, showBeforeContactLookup: raw =>
                Ui.InvokeAsync(() =>
                {
                    lock (_dataLock)
                    {
                        if (_sidebar is not null || _stopped) return;
                        _sidebar = raw;
                    }
                    ApplyConversations(raw.Build(), live: false);
                }));
            if (_stopped) return;
            var convs = data.Build();
            lock (_dataLock) _sidebar = data;
            await Ui.InvokeAsync(() => ApplyConversations(convs, live: true));
            ScheduleSave();
            await Ui.InvokeAsync(() => { if (!_stopped) UpdateFolderIndex(data); });
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (Selected is { } sel && !_stopped) await LoadThreadAsync(sel, quiet: true);
            });
            await Ui.InvokeAsync(() =>
            {
                if (_stopped || _indexLifetime is null) return;
                _ = WarmRecentThreadsAsync([convs.Where(c => c.IsKnownContact).ToList()], generation, _indexLifetime.Token);
                _ = WarmMissingFoldersAsync();
            });
            await CheckSessionAsync();
        }
        catch (BridgeOfflineException) { /* the monitor reports status */ }
        catch (BridgeException e)
        {
            await Ui.InvokeAsync(() => Banner = e.Message);
        }
    }

    private async Task CheckSessionAsync()
    {
        if (_stopped) return;
        try
        {
            var s = await _session.Client.SessionAsync();
            const string signedOut = "Nobody is logged in at the Mac's screen: reading works, sending will fail until someone logs in.";
            await Ui.InvokeAsync(() =>
            {
                if (Banner.Length == 0 || Banner == signedOut) Banner = s.Gui == false ? signedOut : "";
            });
        }
        catch { /* advisory only */ }
    }

    private void ApplyConversations(IReadOnlyList<Conversation> convs, bool live)
    {
        if (_stopped) return;
        var selectedWasKnown = Selected?.Model.IsKnownContact == true;
        var byId = Conversations.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var next = new List<ConversationViewModel>(convs.Count);
        foreach (var c in convs)
        {
            if (byId.TryGetValue(c.Id, out var vm)) vm.Model = c;
            else vm = new ConversationViewModel(c);
            vm.LocallySeen = _marks.IsSeen(c.Id, c.LastTime);
            next.Add(vm);
            vm.Avatar = _avatars.GetValueOrDefault(c.Id);
        }
        // Keep a conversation started from "New message" until the Mac lists it.
        if (ActiveFolder.Folder == ConversationFolder.Messages && Selected is { } sel)
        {
            if (sel.Model.LastTime == DateTimeOffset.MinValue && !next.Contains(sel)) next.Insert(0, sel);
            else if (selectedWasKnown && (!next.Contains(sel) || !sel.Model.IsKnownContact))
                Selected = null;
        }
        _updatingSidebar = true;
        try { Sync(Conversations, next); }
        finally { _updatingSidebar = false; }
        RefreshVisible();   // a pin or unpin on the Mac changes no list membership, only Model
        OnPropertyChanged(nameof(UnreadTotal));
        if (!live) return;   // a snapshot never raises toasts, and the first live load stays quiet too
        Notify(convs);
        _firstLoad = false;
    }

    /// <summary>Move/insert/remove in place so selection and scroll survive a reload.</summary>
    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> source) where T : class
    {
        for (var i = 0; i < source.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], source[i])) continue;
            var at = target.IndexOf(source[i]);
            if (at == i) continue;
            if (at >= 0) target.Move(at, i);
            else target.Insert(i, source[i]);
        }
        while (target.Count > source.Count) target.RemoveAt(target.Count - 1);
    }

    private void Notify(IReadOnlyList<Conversation> convs)
    {
        foreach (var c in convs)
        {
            var seen = _notified.GetValueOrDefault(c.Id);
            _notified[c.Id] = c.LastTime;
            if (_firstLoad || c.Unread == 0 || c.LastFromMe || c.Muted || c.LastTime <= seen) continue;
            if (IsWindowActive() && Selected?.Id == c.Id) continue;
            Notifier.Show(c.Id, c.Title, c.LastPreview);
        }
    }

    partial void OnSelectedChanged(ConversationViewModel? oldValue, ConversationViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    // ---------- image viewer ----------

    /// <summary>The photo open in the in-app viewer, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewing), nameof(ViewerPosition), nameof(HasPreviousImage), nameof(HasNextImage))]
    private AttachmentViewModel? _viewing;

    public bool IsViewing => Viewing is not null;
    private List<AttachmentViewModel> ThreadImages() =>
        Messages.SelectMany(m => m.Attachments).Where(a => a.IsImage && (!a.PreviewFailed || a == Viewing)).ToList();
    private int ViewingIndex => Viewing is null ? -1 : ThreadImages().IndexOf(Viewing);
    public bool HasPreviousImage => ViewingIndex > 0;
    public bool HasNextImage => ViewingIndex is var i && i >= 0 && i < ThreadImages().Count - 1;
    /// <summary>"3 of 7": where this photo sits among the conversation's photos.</summary>
    public string ViewerPosition => ThreadImages() is { Count: > 1 } all && ViewingIndex >= 0 ? $"{ViewingIndex + 1} of {all.Count}" : "";

    [RelayCommand]
    private void ViewImage(AttachmentViewModel? a)
    {
        if (a is not { IsImage: true } || a.IsPending) return;
        if (a.PreviewFailed) { a.OpenCommand.Execute(null); return; }
        Viewing = a;
        _ = a.LoadFullAsync();
        RefreshViewerPreload();
    }

    [RelayCommand]
    private void CloseViewer()
    {
        Viewing = null;
        RefreshViewerPreload();
    }
    [RelayCommand] private void PreviousImage() => Step(-1);
    [RelayCommand] private void NextImage() => Step(1);

    private void Step(int delta)
    {
        var all = ThreadImages();
        var index = Viewing is null ? -1 : all.IndexOf(Viewing);
        var target = index + delta;
        if (index >= 0 && target >= 0 && target < all.Count) ViewImage(all[target]);
    }

    partial void OnSelectedChanging(ConversationViewModel? oldValue, ConversationViewModel? newValue)
    {
        if (oldValue is not null)
        {
            if (HasDraft || ReplyTarget is not null)
                _drafts[oldValue.Id] = (ComposerText, PendingFiles.ToArray(), ReplyTarget);
            _pendingSends.RemoveAll(entry => entry.ChatId == oldValue.Id && !entry.Bubble.Pending && entry.Bubble.HasFailure);
        }
    }

    partial void OnSelectedChanged(ConversationViewModel? value)
    {
        _threadModels = [];
        _threadGeneration = null;
        _lastReadAttempt = null;
        ClearPerChatReadBanner();
        SetViewerPreload([]);
        _threadRequest?.Cancel();
        _threadRequest = null;
        _displayCount = DisplayPage;
        _readLimit = ThreadLimit;
        HasEarlier = false;
        Viewing = null;
        Messages.Clear();
        ComposerText = "";
        PendingFiles.Clear();
        ReplyTarget = null;
        OnPropertyChanged(nameof(CanCompose));
        OnPropertyChanged(nameof(ShowComposer));
        IsLoadingThread = false;
        if (value is null) return;
        if (!IsReadOnlyFolder && _drafts.Remove(value.Id, out var draft))
        {
            ComposerText = draft.Text;
            foreach (var file in draft.Files) PendingFiles.Add(file);
            ReplyTarget = draft.Reply;
        }
        Notifier.Clear(value.Id);
        var cached = TouchCachedThread(value.Id);
        if (cached is not null)
        {
            _threadGeneration = cached.Generation;
            ApplyThread(value, cached.Rows);
            if (cached.Generation == Interlocked.Read(ref _generation))
            {
                ObserveVisibleThread();
                return;
            }
        }
        _ = LoadThreadAsync(value, quiet: Messages.Count > 0);
    }

    public async Task LoadEarlierAsync()
    {
        if (!HasEarlier || Selected is not { } conv || IsLoadingThread) return;
        _displayCount += DisplayPage;
        if (_threadModels.Count >= _displayCount || !CanReadMore(conv))
        {
            ApplyThread(conv, _threadModels);
            return;
        }
        await LoadThreadAsync(conv, quiet: false, limit: _readLimit + ThreadLimit);
    }

    private bool CanReadMore(ConversationViewModel conv) =>
        conv.Model.MessageCount > _readLimit || (conv.Model.MessageCount == 0 && _threadModels.Count >= _readLimit);

    private async Task LoadThreadAsync(ConversationViewModel conv, bool quiet, int? limit = null, bool force = false)
    {
        if (_stopped) return;
        int requestedLimit = limit ?? (_threadRequest is null ? _readLimit : _requested.Limit);
        var request = (Generation: Interlocked.Read(ref _generation), Limit: requestedLimit);
        if (!force && _threadRequest is not null && _requested == request) return;
        _threadRequest?.Cancel();
        using var cts = new CancellationTokenSource();
        _threadRequest = cts;
        _requested = request;
        IsLoadingThread = !quiet;
        var model = conv.Model;
        try
        {
            IReadOnlyList<Message> msgs = [];
            if (ChatIds.IsValid(model.Id) && model.LastTime != DateTimeOffset.MinValue)
            {
                var preload = _preload;
                if (request.Limit == ThreadLimit && preload?.Chat == model.Id && preload.Generation == request.Generation)
                {
                    try { msgs = await preload.Read.WaitAsync(cts.Token); }
                    catch (OperationCanceledException) when (!cts.IsCancellationRequested && !_stopped)
                    {
                        // A refreshed sidebar canceled the shared request while this thread was opening.
                        msgs = await _session.Client.ThreadAsync(model.Id, request.Limit, cts.Token);
                    }
                }
                else msgs = await _session.Client.ThreadAsync(model.Id, request.Limit, cts.Token);
            }
            if (cts.IsCancellationRequested || Selected != conv) return;
            _readLimit = request.Limit;
            RememberThread(model, msgs, request.Generation);
            _threadGeneration = request.Generation;
            ApplyThread(conv, msgs);
            ObserveVisibleThread();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception e) when (e is BridgeException or ArgumentException or IOException or System.Text.Json.JsonException)
        {
            if (!quiet && !cts.IsCancellationRequested) Banner = e.Message;
        }
        finally
        {
            if (ReferenceEquals(_threadRequest, cts))
            {
                _threadRequest = null;
                IsLoadingThread = false;
            }
        }
    }

    private void ApplyThread(ConversationViewModel conv, IReadOnlyList<Message> msgs)
    {
        _threadModels = msgs;
        HasEarlier = msgs.Count > _displayCount || CanReadMore(conv);
        var existing = new Dictionary<string, MessageViewModel>(StringComparer.Ordinal);
        foreach (var m in Messages.Where(m => !m.Key.StartsWith("pending:"))) existing.TryAdd(m.Key, m);
        var pending = _pendingSends.Where(entry => entry.ChatId == conv.Id).Select(entry => entry.Bubble).ToList();
        var next = new List<MessageViewModel>(Math.Min(msgs.Count, _displayCount) + pending.Count);
        foreach (var m in msgs.TakeLast(_displayCount))
        {
            var key = m.Guid is { Length: > 0 } g ? g : m.Id.ToString();
            var row = existing.TryGetValue(key, out var vm) && vm.SameAs(m)
                ? vm
                : new MessageViewModel(m, _session, conv.Model.IsGroup) { Owner = this };
            row.ReactionStatus = _pendingReactions.GetValueOrDefault(key, "");
            next.Add(row);
        }
        // Optimistic bubbles stay visible until a matching sent message lands from the Mac.
        var landedCount = next.Count;
        var matchedIndices = new HashSet<int>();
        foreach (var p in pending)
        {
            var matchIndex = FindLandedIndex(p, next, landedCount, matchedIndices);
            if (matchIndex >= 0)
            {
                matchedIndices.Add(matchIndex);
                if (next[matchIndex].Model.Id > 0) _claimedSendIds.Add(next[matchIndex].Model.Id);
                _pendingSends.RemoveAll(entry => entry.ChatId == conv.Id && ReferenceEquals(entry.Bubble, p));
                if (p.Attachments.FirstOrDefault()?.Image is { } localPreview
                    && next[matchIndex].Attachments.FirstOrDefault(a => a.IsImage) is { Image: null } landedPhoto)
                {
                    landedPhoto.SeedImage(localPreview);
                }
            }
            else
                next.Add(p);
        }
        if (_pendingSends.Count == 0) _claimedSendIds.Clear();
        Decorate(next);
        Sync(Messages, next);
        SendService = conv.Model.IsGroup ? "iMessage" : SendServiceSelector.For(msgs.Count > ThreadLimit ? msgs.TakeLast(ThreadLimit).ToList() : msgs, _session.Config.PreferIMessage).Wire();
        ThreadUpdated?.Invoke();
        if (Selected == conv) RefreshViewerPreload();
    }

    private int FindLandedIndex(MessageViewModel p, List<MessageViewModel> rows, int landedCount, HashSet<int> used)
    {
        if (p.Pending && !p.SendStarted) return -1;
        for (var i = 0; i < landedCount; i++)
        {
            if (used.Contains(i) || (rows[i].Model.Id > 0 && _claimedSendIds.Contains(rows[i].Model.Id))) continue;
            if (MatchesPending(p, rows[i].Model, allowFallback: false)) return i;
        }
        if (p.PendingAttachmentName is not null && !p.Pending && !p.HasFailure)
        {
            for (var i = 0; i < landedCount; i++)
            {
                if (used.Contains(i) || (rows[i].Model.Id > 0 && _claimedSendIds.Contains(rows[i].Model.Id))) continue;
                if (MatchesPending(p, rows[i].Model, allowFallback: true)) return i;
            }
        }
        return -1;
    }

    private static bool MatchesPending(MessageViewModel p, Message m, bool allowFallback)
    {
        if (!m.FromMe || m.Time < p.Model.Time.AddMinutes(-1)) return false;
        if (p.PendingAfterId > 0 && m.Id <= p.PendingAfterId) return false;
        if (p.PendingAttachmentName is { } name)
        {
            if (m.Attachments is not { Count: > 0 } atts) return false;
            if (allowFallback) return true;
            var stem = Path.GetFileNameWithoutExtension(name);
            return atts.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)
                || (stem.Length > 0 && string.Equals(Path.GetFileNameWithoutExtension(a.Name), stem, StringComparison.OrdinalIgnoreCase)));
        }
        return m.Text.Replace("￼", "").Trim() == p.Text;
    }

    private void RefreshViewerPreload()
    {
        if (_stopped) return;
        if (Viewing is { } current)
        {
            var images = ThreadImages();
            var index = images.IndexOf(current);
            if (index < 0)
            {
                // A live thread refresh can replace the bubble while its photo is open.
                index = images.FindIndex(a => a.Metadata.Id == current.Metadata.Id);
                Viewing = index >= 0 ? images[index] : null;
                if (Viewing is { } replacement) _ = replacement.LoadFullAsync();
            }
            if (index >= 0)
            {
                var neighbors = new List<AttachmentMeta>(2);
                if (index + 1 < images.Count) neighbors.Add(images[index + 1].Metadata);
                if (index > 0) neighbors.Add(images[index - 1].Metadata);
                SetViewerPreload(neighbors.ToArray());
                return;
            }
        }
        SetViewerPreload(RecentPhotos(_threadModels).Take(ViewerPhotosPerThread).ToArray());
    }

    private void SetViewerPreload(AttachmentMeta[] photos)
    {
        if (_viewerCandidates.Select(a => a.Id).SequenceEqual(photos.Select(a => a.Id))) return;
        _viewerPreload?.Cancel();
        _viewerPreload?.Dispose();
        _viewerCandidates = photos;
        _viewerPreload = photos.Length == 0 ? null : new CancellationTokenSource();
        if (_viewerPreload is not null) _ = _session.ViewerPhotos.WarmAsync(photos, _viewerPreload.Token);
    }

    /// <summary>
    /// Time headers after a 30-minute gap, runs of bubbles from one sender (grouped when under
    /// three minutes apart), sender names at the start of a run in groups, and the single
    /// "Read/Delivered" line under the newest own message.
    /// </summary>
    private static void Decorate(List<MessageViewModel> list)
    {
        MessageViewModel? prev = null;
        foreach (var m in list)
        {
            var t = m.Model.Time;
            m.DayHeader = prev is null || (t - prev.Model.Time).TotalMinutes > 30 ? Formatting.DayHeader(t) : "";
            var sameRun = prev is not null && m.DayHeader.Length == 0 && SenderKey(prev) == SenderKey(m)
                          && (t - prev.Model.Time).TotalMinutes < 3;
            m.GroupStart = !sameRun;
            if (prev is not null) prev.GroupEnd = !sameRun;
            m.ShowSender = m.IsGroup && !m.IsMine && m.GroupStart;
            m.Receipt = "";
            prev = m;
        }
        if (prev is not null) prev.GroupEnd = true;
        var last = list.LastOrDefault(m => m.IsMine && !m.Pending && !m.HasFailure && m.Model.Scheduled != true && !m.IsRetracted);
        if (last is not null)
            last.Receipt = last.Model.ReadAt is { Length: > 0 } r ? "Read " + Formatting.BubbleTime(BlipTime.Parse(r))
                : last.Model.Delivered == true ? "Delivered" : "";
    }

    private static string SenderKey(MessageViewModel m) => m.IsMine ? "\u0001me" : m.Model.Handle ?? m.Sender;

    private bool ReadingThread => !_stopped && !IsReadOnlyFolder && !IsViewing && _threadModels.Count != 0
        && _threadGeneration == Interlocked.Read(ref _generation)
        && IsWindowActive() && IsThreadEndVisible();

    internal void ObserveVisibleThread()
    {
        if (Selected is not { } conv || !ReadingThread) return;
        _marks.MarkSeen(conv.Id, conv.Model.LastTime);
        if (!conv.LocallySeen)
        {
            conv.LocallySeen = true;
            OnPropertyChanged(nameof(UnreadTotal));
        }
        if (_session.Config.PushRead && !IsReadSyncPaused && _readSync.IsCompleted) _readSync = SyncVisibleReadsAsync();
    }

    private Message? LatestVisibleInbound() => _threadModels.TakeLast(_displayCount).LastOrDefault(m => !m.FromMe);

    private static bool IsNewerInbound(string? error) =>
        error?.Contains("newer inbound arrived", StringComparison.OrdinalIgnoreCase) == true;

    private bool IsReadSyncPaused => _macLockedRetryAfter is { } until && UtcNow() < until;

    private void ClearPerChatReadBanner()
    {
        if (Banner.StartsWith(ReadSyncBannerPrefix, StringComparison.Ordinal)) Banner = "";
    }

    private void ClearMacLocked()
    {
        _macLockedRetryAfter = null;
        _macLockedNoticeShown = false;
        if (Banner is MacLockedReadBanner or MarkAllLockedBanner) Banner = "";
    }

    private void NoteMacLocked(string? explicitBanner = null)
    {
        _macLockedRetryAfter = UtcNow() + LockedReadProbeCooldown;
        if (_stopped) return;
        if (explicitBanner is not null)
        {
            _macLockedNoticeShown = true;
            Banner = explicitBanner;
        }
        else if (!_macLockedNoticeShown)
        {
            _macLockedNoticeShown = true;
            Banner = MacLockedReadBanner;
        }
    }

    private async Task SyncVisibleReadsAsync()
    {
        // The bridge selects a conversation in Messages. Serialize selections and recheck what
        // is on screen before following up if another message arrives during a slow Mac read.
        try
        {
            while (Selected is { } conv && ReadingThread && !IsReadSyncPaused)
            {
                var inbound = LatestVisibleInbound();
                if (inbound is null || inbound.Time == DateTimeOffset.MinValue) return;
                if (conv.Model.Unread == 0 && inbound.Read != false) { _lastReadAttempt = null; return; }
                var stamp = (conv.Id, inbound.Id, inbound.Ts);
                if (_lastReadAttempt == stamp) return;
                _lastReadAttempt = stamp;
                var result = await _session.Client.MarkReadAsync(conv.Id, inbound.Ts, _readLifetime.Token);
                if (result.Ok)
                {
                    ClearMacLocked();
                    if (!_stopped && Selected == conv) ClearPerChatReadBanner();
                    continue;
                }
                if (result.MacLocked)
                {
                    _lastReadAttempt = null;
                    NoteMacLocked();
                    return;
                }
                if (IsNewerInbound(result.Error))
                {
                    if (!_stopped && Selected == conv)
                    {
                        var current = LatestVisibleInbound();
                        if (current is null || (conv.Id, current.Id, current.Ts) == stamp)
                            await ReloadAsync().WaitAsync(_readLifetime.Token);
                    }
                    continue;
                }
                ClearMacLocked();
                if (!_stopped && Selected == conv)
                    Banner = ReadSyncBannerPrefix + result.Error;
            }
        }
        catch (OperationCanceledException) when (_readLifetime.IsCancellationRequested) { }
    }

    // ------------------------------------------------------------ actions

    [RelayCommand]
    private Task RefreshAsync()
    {
        _macLockedRetryAfter = null;
        if (_readSync.IsCompleted) _lastReadAttempt = null;
        return ReloadAsync();
    }

    [RelayCommand]
    private async Task MarkAllReadAsync()
    {
        foreach (var c in Conversations) { _marks.MarkSeen(c.Id, c.Model.LastTime); c.LocallySeen = true; }
        OnPropertyChanged(nameof(UnreadTotal));
        var r = await _session.Client.MarkAllReadAsync();
        if (r.Ok)
        {
            ClearMacLocked();
            ClearPerChatReadBanner();
        }
        else if (r.MacLocked) NoteMacLocked(MarkAllLockedBanner);
        else Banner = MarkAllBanner(r.Error);
    }

    /// <summary>imsg-read exits 75 unless chat.db verifies zero unread. The common partial case reads
    /// "Mark All as Read was clicked but N still unread"; say that plainly instead of echoing stderr.</summary>
    internal static string MarkAllBanner(string? error)
    {
        var m = System.Text.RegularExpressions.Regex.Match(error ?? "", @"clicked but (\d+) still unread");
        return m.Success
            ? $"Marked read here. On the Mac, Mark All as Read ran but {m.Groups[1].Value} conversations are still unread there."
            : "Marked read here; the Mac said: " + error;
    }

    [RelayCommand]
    private void StartNewConversation()
    {
        var to = NewRecipient.Trim();
        if (ChatIds.IsPhone(to.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "")))
            to = new string(to.Where(ch => char.IsAsciiDigit(ch) || ch == '+').ToArray());
        if (!to.StartsWith('+') && to.Length == 10 && to.All(char.IsAsciiDigit)) to = "+1" + to;
        if (!ChatIds.IsValid(to) || ChatIds.IsGroupChat(to)) { Banner = "Enter a phone number (+15551234567) or an email address"; return; }
        ShowInbox();
        var existing = Conversations.FirstOrDefault(c => c.Id == to);
        if (existing is null)
        {
            existing = new ConversationViewModel(new Conversation { Id = to, Title = ChatIds.Pretty(to) });
            Conversations.Insert(0, existing);
        }
        NewRecipient = "";
        Selected = existing;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SendAsync()
    {
        if (Selected is not { } conv || !CanCompose) return Task.CompletedTask;
        var text = ComposerText.Trim();
        var files = PendingFiles.ToList();
        if (text.Length == 0 && files.Count == 0) return Task.CompletedTask;
        var model = conv.Model;
        var service = model.IsGroup ? Core.Logic.SendService.IMessage : SendServiceSelector.Normalize(SendService);
        var reply = ReplyTarget;
        if (reply is not null && files.Count > 0)
        {
            Banner = "Threaded replies support text. Remove the attachments or cancel the reply to send them separately.";
            return Task.CompletedTask;
        }
        ComposerText = "";
        PendingFiles.Clear();
        ReplyTarget = null;
        var afterId = _threadModels.Count > 0 ? _threadModels.Max(m => m.Id) : 0;
        var busy = _activeSends > 0;
        var queuedTasks = new List<Task>(Math.Max(1, files.Count));

        if (files.Count > 0)
        {
            // Show every attachment immediately with a local preview/chip, then upload sequentially.
            for (var i = 0; i < files.Count; i++)
            {
                var path = files[i];
                var caption = i == files.Count - 1 ? text : "";
                var attachment = AttachmentViewModel.ForLocalFile(path, _session);
                var activeStatus = SendingLabel(attachment);
                var status = !busy && i == 0 ? activeStatus : "Waiting to send…";
                var bubble = AddPending(conv, caption, service, afterId, attachment, status);
                var item = new QueuedSend(conv.Id, bubble, activeStatus, IsAttachment: true,
                    () => _session.Client.SendFileAsync(model, path, caption, service),
                    null,
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                _sendQueue.Enqueue(item);
                queuedTasks.Add(item.Done.Task);
            }
            UpdateActiveSends(queuedTasks.Count, attachment: true);
        }
        else
        {
            var useReply = reply is not null && RepliesEnabled;
            const string activeStatus = "Sending…";
            var status = !busy ? activeStatus : "Waiting to send…";
            var bubble = AddPending(conv, text, service, afterId, sendStatus: status);
            var item = new QueuedSend(conv.Id, bubble, activeStatus, IsAttachment: false,
                () => useReply
                    ? _session.Client.ReplyAsync(reply!.Model, text)
                    : _session.Client.SendTextAsync(model, text, service),
                useReply ? r => { if (r.Ok) ClearMacLocked(); } : null,
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _sendQueue.Enqueue(item);
            queuedTasks.Add(item.Done.Task);
            UpdateActiveSends(1, attachment: false);
        }

        if (_sendDrain.IsCompleted) _sendDrain = DrainSendQueueAsync();
        return Task.WhenAll(queuedTasks);
    }

    private async Task DrainSendQueueAsync()
    {
        while (_sendQueue.TryDequeue(out var item))
        {
            item.Bubble.SendStarted = true;
            item.Bubble.SendStatus = item.ActiveStatus;
            try
            {
                if (_stopped)
                {
                    item.Bubble.Pending = false;
                    item.Bubble.SendStatus = "";
                    continue;
                }
                var result = await item.Execute();
                if (!_stopped) item.OnResult?.Invoke(result);
                Settle(item.Bubble, result);
            }
            catch (Exception e)
            {
                Settle(item.Bubble, ActionResult.Fail(e.Message));
            }
            finally
            {
                UpdateActiveSends(-1, item.IsAttachment);
                item.Done.TrySetResult();
            }
            if (!_stopped && _sendQueue.Count == 0)
                _ = ReloadAsync();
        }
    }

    private static string SendingLabel(AttachmentViewModel a) => a.IsImage ? "Sending photo…" : "Sending file…";

    private void UpdateActiveSends(int delta, bool attachment)
    {
        _activeSends = Math.Max(0, _activeSends + delta);
        OnPropertyChanged(nameof(IsSending));
        if (attachment)
        {
            _sendingAttachments = Math.Max(0, _sendingAttachments + delta);
            OnPropertyChanged(nameof(IsSendingAttachments));
        }
        OnPropertyChanged(nameof(ShowThreadProgress));
    }

    private MessageViewModel AddPending(ConversationViewModel conv, string text, Core.Logic.SendService service,
        long afterId, AttachmentViewModel? attachment = null, string sendStatus = "")
    {
        var m = new Message { Ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), FromMe = true, Text = text,
            Chat = conv.Id, Service = service.Wire() };
        var vm = new MessageViewModel(m, _session, conv.Model.IsGroup, "pending:" + Guid.NewGuid().ToString("N"),
            attachment is null ? null : [attachment])
        {
            Pending = true,
            SendStatus = sendStatus,
            PendingAfterId = afterId,
            PendingAttachmentName = attachment?.Name,
            Owner = this,
        };
        _pendingSends.Add((conv.Id, vm));
        if (Selected == conv)
        {
            Messages.Add(vm);
            Decorate(Messages.ToList());
            ThreadUpdated?.Invoke();
        }
        return vm;
    }

    private static void Settle(MessageViewModel bubble, ActionResult r)
    {
        bubble.Pending = false;
        bubble.SendStatus = "";
        if (!r.Ok) bubble.Failure = r.Online ? $"Send unconfirmed. {r.Error}" : "Send unconfirmed. The Mac is unreachable.";
    }

    [RelayCommand]
    private void RemovePendingFile(string path) => PendingFiles.Remove(path);

    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths)
            if (File.Exists(p) && !PendingFiles.Contains(p)) PendingFiles.Add(p);
    }

    [RelayCommand]
    private void CancelReply() => ReplyTarget = null;

    [RelayCommand]
    private async Task ReplyToAsync(MessageViewModel m)
    {
        if (!m.RepliesEnabled || !Messages.Contains(m)) return;
        var conversation = Selected;
        var support = await _session.Client.CheckThreadedRepliesAsync();
        if (_stopped || Selected != conversation) return;
        if (!support.Ok) { Banner = support.Error; return; }
        ReplyTarget = Messages.FirstOrDefault(row => row.Model.Guid == m.Model.Guid && row.RepliesEnabled);
    }

    [RelayCommand]
    private void CopyText(MessageViewModel m)
    {
        if (SetClipboard is { } set) _ = set(m.Text).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    public Task ReactToAsync(MessageViewModel target, string kind)
    {
        return Enum.TryParse<TapbackKind>(kind, true, out var classic) && ClassicReactions.TryGetValue(classic, out var glyph)
            ? ChangeReactionAsync(target, glyph, (m, remove) => _session.Client.ReactAsync(m, classic, remove))
            : Task.CompletedTask;
    }

    internal Task<ActionResult> CheckCustomReactionsAsync() => _session.Client.CheckCustomReactionsAsync();

    internal Task ReactWithEmojiAsync(MessageViewModel target, string glyph, string name)
    {
        foreach (var (kind, classic) in ClassicReactions)
            if (classic == glyph) return ReactToAsync(target, kind.ToString());
        return ChangeReactionAsync(target, glyph, (m, remove) => _session.Client.ReactWithEmojiAsync(m, glyph, name, remove));
    }

    private async Task ChangeReactionAsync(MessageViewModel target, string glyph, Func<Message, bool, Task<ActionResult>> send)
    {
        if (_stopped || Selected is not { } chat || target.Model.Guid is not { Length: > 0 } guid) return;
        // The menu can outlive the bubble that opened it during a watch refresh.
        var row = Messages.FirstOrDefault(m => m.Model.Guid == guid);
        if (row?.TapbacksEnabled != true)
        {
            Banner = "This message is no longer available for reactions.";
            return;
        }
        var remove = HasOwnReaction(row, glyph);
        var status = remove ? "Removing reaction…" : "Sending reaction…";
        if (!_pendingReactions.TryAdd(guid, status)) return;
        row.ReactionStatus = status;
        try
        {
            var result = await send(row.Model, remove);
            if (_stopped) return;
            if (!result.Ok) { Banner = "Tapback failed: " + result.Error; return; }
            ClearMacLocked();

            if (!remove) ReactionAdded?.Invoke(glyph);
            if (_preload?.Chat == chat.Id) _preload = null;
            lock (_dataLock) _threadCache.RemoveAll(c => c.Chat == chat.Id);
            if (Selected?.Id != chat.Id) return;
            if (Messages.FirstOrDefault(m => m.Model.Guid == guid) is { } current)
            {
                current.SetOwnReaction(remove ? null : glyph);
                _threadModels = _threadModels.Select(m => m.Guid == guid ? current.Model : m).ToArray();
                RememberThread(Selected.Model, _threadModels, Interlocked.Read(ref _generation));
            }
            if (Selected.Model.LastTime != DateTimeOffset.MinValue)
                await LoadThreadAsync(Selected, quiet: true, force: true);
        }
        finally
        {
            _pendingReactions.Remove(guid);
            row.ReactionStatus = "";
            if (Messages.FirstOrDefault(m => m.Model.Guid == guid) is { } current) current.ReactionStatus = "";
        }
    }

    private static bool HasOwnReaction(MessageViewModel message, string glyph) =>
        message.Model.Tapbacks?.Any(t => t.FromMe && t.Emoji.Replace("\uFE0F", "") == glyph.Replace("\uFE0F", "")) == true;

    private static readonly Dictionary<TapbackKind, string> ClassicReactions = new()
    {
        [TapbackKind.Love] = "❤️", [TapbackKind.Like] = "👍", [TapbackKind.Dislike] = "👎",
        [TapbackKind.Laugh] = "😂", [TapbackKind.Emphasize] = "‼️", [TapbackKind.Question] = "❓",
    };

    [RelayCommand]
    private void DismissBanner() => Banner = "";
}
