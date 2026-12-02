using System.Text.Json;
using Blip.Core;
using Blip.Core.Live;
using Blip.Core.Logic;
using Blip.Core.Transport;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Blip.Windows.ViewModels;

public sealed record FolderOption(ConversationFolder Folder)
{
    public override string ToString() => Folder.Title();
}

public sealed partial class MainViewModel
{
    public IReadOnlyList<FolderOption> FolderOptions { get; } = Enum.GetValues<ConversationFolder>()
        .Select(folder => new FolderOption(folder)).ToList();
    [ObservableProperty] private FolderOption _activeFolder = new(ConversationFolder.Messages);
    [ObservableProperty] private string _folderStatus = "";
    private List<ConversationViewModel> _folderRows = [];
    private readonly HashSet<ConversationFolder> _loadingScopes = [];
    private CancellationTokenSource? _indexLifetime;
    private FolderIndex? _folderIndex;
    private long _folderVersion;
    private readonly Dictionary<ConversationFolder, (long Version, IReadOnlyList<Conversation> Rows)> _folderModels = [];
    private readonly Dictionary<ConversationFolder, (long Generation, List<ConversationViewModel> Rows)> _folders = [];

    public bool IsReadOnlyFolder => ActiveFolder.Folder == ConversationFolder.Spam;
    public bool ShowComposer => Selected is not null && !IsReadOnlyFolder;
    partial void OnActiveFolderChanged(FolderOption value)
    {
        Selected = null;
        ShowCachedFolder();
        OnPropertyChanged(nameof(IsReadOnlyFolder));
        OnPropertyChanged(nameof(ShowComposer));
        RefreshVisible(switchingFolder: true);
        _ = LoadFolderAsync(ActiveFolder.Folder);
    }

    private void ShowCachedFolder()
    {
        var folder = ActiveFolder.Folder;
        bool found = _folders.TryGetValue(folder, out var cached);
        if (_folderModels.TryGetValue(folder, out var stored) && (!found || cached.Generation != stored.Version))
        {
            cached = (stored.Version, FolderRows(stored.Rows, found ? cached.Rows : []));
            _folders[folder] = cached;
            found = true;
        }
        _folderRows = found ? cached.Rows : [];
        FolderStatus = found && _folderRows.Count == 0 ? $"No conversations in {ActiveFolder}." : "";
    }

    private List<ConversationViewModel> FolderRows(IReadOnlyList<Conversation> models, List<ConversationViewModel> previous)
    {
        var existing = previous.ToDictionary(row => row.Id, StringComparer.Ordinal);
        return models.Select(model =>
        {
            if (!existing.TryGetValue(model.Id, out var row)) row = new ConversationViewModel(model);
            else row.Model = model;
            row.LocallySeen = _marks.IsSeen(row.Id, model.LastTime);
            row.Avatar = _avatars.GetValueOrDefault(row.Id);
            return row;
        }).ToList();
    }

    private void UpdateFolderIndex(SidebarData inbox)
    {
        _indexLifetime?.Cancel();
        _indexLifetime?.Dispose();
        _indexLifetime = new();
        _folderIndex = _session.Client.CreateFolderIndex(inbox, _indexLifetime.Token);
        _folderVersion++;
        _loadingScopes.Clear();
        _ = LoadFolderAsync(ActiveFolder.Folder);
    }

    // Once both lists have arrived, later watch events refresh only the visible folder.
    // Hidden folders can open from memory and catch up when selected.
    private async Task WarmMissingFoldersAsync()
    {
        var index = _folderIndex;
        foreach (var folder in new[] { ConversationFolder.UnknownSenders, ConversationFolder.Spam })
        {
            if (_stopped || _folderIndex != index) return;
            if (!_folderModels.TryGetValue(folder, out var stored) || stored.Version < 0)
                await LoadFolderAsync(folder);
            else if (stored.Version != _folderVersion && !_loadingScopes.Contains(folder) && _indexLifetime is not null)
            {
                var lists = _folderModels.Where(entry => Scope(entry.Key) == folder).Select(entry => entry.Value.Rows);
                _ = WarmRecentThreadsAsync(lists, Interlocked.Read(ref _generation), _indexLifetime.Token);
            }
        }
    }

    // Unknown Senders, Transactions and Promotions are delivered by the same index request.
    private static ConversationFolder Scope(ConversationFolder folder) => folder switch
    {
        ConversationFolder.Transactions or ConversationFolder.Promotions => ConversationFolder.UnknownSenders,
        _ => folder,
    };

    private async Task LoadFolderAsync(ConversationFolder folder)
    {
        if (_stopped || folder == ConversationFolder.Messages) return;
        var generation = _folderVersion;
        if (_folderModels.TryGetValue(folder, out var stored) && stored.Version == generation) return;
        if (folder == ActiveFolder.Folder && !_folders.ContainsKey(folder))
            FolderStatus = Status is BridgeStatus.Offline or BridgeStatus.NeedsAttention ? StatusText : "Loading…";

        var scope = Scope(folder);
        if (_folderIndex is null || !_loadingScopes.Add(scope)) return;
        var token = _indexLifetime!.Token;
        var threadGeneration = Interlocked.Read(ref _generation);
        try
        {
            var results = await _folderIndex.LoadAsync(folder);
            if (token.IsCancellationRequested) return;
            lock (_dataLock)
                foreach (var (key, models) in results)
                    _folderModels[key] = (generation, models);
            ScheduleSave();
            if (results.ContainsKey(ActiveFolder.Folder))
            {
                ShowCachedFolder();
                if (Selected is not null && !_folderRows.Contains(Selected)) Selected = null;
                RefreshVisible();
            }
            _ = WarmRecentThreadsAsync(results.Values, threadGeneration, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is BridgeException or IOException or JsonException or InvalidDataException)
        {
            if (!token.IsCancellationRequested && Scope(ActiveFolder.Folder) == scope) FolderStatus = e.Message;
        }
        finally
        {
            if (!token.IsCancellationRequested) _loadingScopes.Remove(scope);
        }
    }

    public void ShowInbox()
    {
        ActiveFolder = FolderOptions[0];
    }
}
