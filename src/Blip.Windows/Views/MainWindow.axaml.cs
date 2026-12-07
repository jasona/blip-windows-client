using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;

namespace Blip.Windows.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private Flyout? _emojiFlyout;
    private bool _stickToBottom = true;
    private bool _syncingList;
    private bool _selectionQueued;
    private readonly UiState _ui;

    /// <summary>Tiles per row in the pinned grid: grows as the sidebar widens.</summary>
    public static readonly StyledProperty<int> PinnedColumnsProperty =
        AvaloniaProperty.Register<MainWindow, int>(nameof(PinnedColumns), 3);
    /// <summary>Pinned avatar diameter: the tiles grow with the sidebar until a new column fits.</summary>
    public static readonly StyledProperty<double> PinnedAvatarSizeProperty =
        AvaloniaProperty.Register<MainWindow, double>(nameof(PinnedAvatarSize), 56);
    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<MainWindow, double>(nameof(Zoom), UiState.DefaultZoom,
            coerce: (_, value) => UiState.ClampZoom(value));

    public int PinnedColumns { get => GetValue(PinnedColumnsProperty); set => SetValue(PinnedColumnsProperty, value); }
    public double PinnedAvatarSize { get => GetValue(PinnedAvatarSizeProperty); set => SetValue(PinnedAvatarSizeProperty, value); }
    public double Zoom { get => GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }

    /// <summary>Narrowest tile before the grid drops a column.</summary>
    private const double MinTile = 84;

    public event Func<Task>? SettingsRequested;

    /// <summary>Ctrl+N: the new-message field. Ctrl+F: search.</summary>
    public IRelayCommand NewMessageCommand { get; }
    public IRelayCommand FocusSearchCommand { get; }
    public IRelayCommand ZoomInCommand { get; }
    public IRelayCommand ZoomOutCommand { get; }
    public IRelayCommand ResetZoomCommand { get; }

    // For the XAML previewer only.
    public MainWindow() : this(null!) { }

    public MainWindow(MainViewModel vm) : this(vm, UiState.Load()) { }

    internal MainWindow(MainViewModel vm, UiState ui)
    {
        _ui = ui;
        NewMessageCommand = new RelayCommand(() => ShowNewMessage(true));
        FocusSearchCommand = new RelayCommand(() => { SearchBox.Focus(); SearchBox.SelectAll(); });
        ZoomInCommand = new RelayCommand(() => SetZoom(Zoom + UiState.ZoomStep));
        ZoomOutCommand = new RelayCommand(() => SetZoom(Zoom - UiState.ZoomStep));
        ResetZoomCommand = new RelayCommand(() => SetZoom(UiState.DefaultZoom));
        InitializeComponent();
        _vm = vm;
        // Mica where Windows offers it; a solid backdrop everywhere else.
        void Backdrop() => Root.Classes.Set("mica", ActualTransparencyLevel == WindowTransparencyLevel.Mica
                                                     || ActualTransparencyLevel == WindowTransparencyLevel.AcrylicBlur);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ActualTransparencyLevelProperty) Backdrop();
            // The system caption buttons sit over the thread header's right end.
            if (e.Property == IsExtendedIntoWindowDecorationsProperty || e.Property == WindowStateProperty)
                UpdateDecorationPadding();
            if (e.Property == ZoomProperty)
                ApplyZoom();
        };
        Backdrop();
        var side = Columns.ColumnDefinitions[0];
        side.MinWidth = UiState.MinSidebar;
        side.MaxWidth = UiState.MaxSidebar;
        SidebarWidth = _ui.SidebarWidth;
        Zoom = _ui.Zoom;
        ApplyZoom();
        Sidebar.SizeChanged += (_, _) => LayoutPins();
        Closing += (_, _) => SaveLayout();
        DataContext = vm;
        if (vm is null) return;
        vm.ReactionAdded += _ui.RememberEmoji;
        Closed += (_, _) => vm.ReactionAdded -= _ui.RememberEmoji;
        vm.PinnedConversations.CollectionChanged += (_, _) => LayoutPins();
        vm.VisibleConversations.CollectionChanged += (_, _) =>
        {
            if (_selectionQueued) return;
            _selectionQueued = true;
            Dispatcher.UIThread.Post(() => { _selectionQueued = false; SyncListSelection(); });
        };
        vm.IsWindowActive = () => Dispatcher.UIThread.CheckAccess()
            ? IsActive && IsVisible
            : Dispatcher.UIThread.Invoke(() => IsActive && IsVisible);
        bool AtThreadEnd() => ThreadScroll.Viewport.Height > 0
            && ThreadScroll.Offset.Y >= ThreadScroll.Extent.Height - ThreadScroll.Viewport.Height - 24;
        vm.IsThreadEndVisible = () => _stickToBottom && ThreadScroll.IsEffectivelyVisible && AtThreadEnd();
        Activated += (_, _) => Dispatcher.UIThread.Post(vm.ObserveVisibleThread, DispatcherPriority.Background);
        vm.SetClipboard = text => Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
        vm.ThreadUpdated += () => Dispatcher.UIThread.Post(() =>
        {
            if (_stickToBottom) ThreadScroll.ScrollToEnd();
            vm.ObserveVisibleThread();
        }, DispatcherPriority.Background);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Selected)) { _emojiFlyout?.Hide(); _stickToBottom = true; SyncListSelection(); Composer.Focus(); }
            // The viewer takes the keyboard while it is up, and hands it back to the composer.
            if (e.PropertyName == nameof(MainViewModel.IsViewing))
                Dispatcher.UIThread.Post(() =>
                {
                    if (vm.IsViewing) Viewer.Focus();
                    else { Composer.Focus(); vm.ObserveVisibleThread(); }
                });
        };
        ThreadScroll.ScrollChanged += (_, e) =>
        {
            // Follow the bottom while the person is there. Content that grows after the scroll
            // (images, receipts, a tapback badge) or a viewport that shrinks (window, a taller
            // composer, a reply chip) must not leave the newest bubble half under the composer.
            if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0)
            {
                if (_stickToBottom) Dispatcher.UIThread.Post(() => ThreadScroll.ScrollToEnd(), DispatcherPriority.Background);
            }
            else
                _stickToBottom = AtThreadEnd();
            if (_stickToBottom) vm.ObserveVisibleThread();
        };
        Composer.AddHandler(KeyDownEvent, OnComposerKey, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnViewerKey, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) && _vm.CanCompose ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (_vm.CanCompose && e.DataTransfer.TryGetFiles() is { } items) _vm.AddFiles(LocalPaths(items));
        });
    }

    /// <summary>The sidebar's width in pixels; the splitter changes it and it is remembered.</summary>
    public double SidebarWidth
    {
        get => Columns.ColumnDefinitions[0].ActualWidth is > 0 and var w ? w : Columns.ColumnDefinitions[0].Width.Value;
        set => Columns.ColumnDefinitions[0].Width = new GridLength(Math.Clamp(value, UiState.MinSidebar, UiState.MaxSidebar));
    }

    /// <summary>
    /// Fit as many tiles across as keep each at least <see cref="MinTile"/> wide (never fewer than
    /// three, never more than there are pins, so two pins don't huddle at one side), then let the
    /// avatars fill the tile.
    /// </summary>
    private void LayoutPins()
    {
        var width = Sidebar.Bounds.Width - 20 - 4;   // ItemsControl margin, tile margins
        if (width <= 0) return;
        var fit = Math.Max(3, (int)(width / MinTile));
        var count = _vm?.PinnedConversations.Count ?? 0;
        PinnedColumns = count > 0 ? Math.Min(fit, Math.Max(count, 3)) : fit;
        var tile = width / Math.Max(fit, 1);
        PinnedAvatarSize = Math.Round(Math.Clamp(tile - 30, 44, 68));
    }

    private void OnSidebarResized(object? sender, Avalonia.Input.VectorEventArgs e) => SaveLayout();

    private void SetZoom(double value)
    {
        var next = UiState.ClampZoom(value);
        if (Math.Abs(next - Zoom) < 0.001) return;
        Zoom = next;
        SaveLayout();
    }

    private void ApplyZoom()
    {
        ZoomRoot.LayoutTransform = new Avalonia.Media.ScaleTransform(Zoom, Zoom);
        ResetZoomItem.Header = $"Reset Zoom ({Math.Round(Zoom * 100):0}%)";
        UpdateDecorationPadding();
    }

    private void UpdateDecorationPadding()
    {
        ThreadHeader.Padding = new Thickness(20, 0, IsExtendedIntoWindowDecorations ? Math.Ceiling(150 / Zoom) : 20, 0);
        ViewerBar.Margin = new Thickness(20, 0, IsExtendedIntoWindowDecorations ? 150 : 20, 0);
    }

    private void SaveLayout()
    {
        _ui.SidebarWidth = SidebarWidth;
        _ui.Zoom = Zoom;
        _ui.Save();
    }

    /// <summary>The list mirrors <see cref="MainViewModel.Selected"/>: highlighted when it is in the list, cleared when a pin is open.</summary>
    private void SyncListSelection()
    {
        _syncingList = true;
        try
        {
            var sel = _vm.Selected;
            ConversationList.SelectedItem = sel is not null && _vm.VisibleConversations.Contains(sel) ? sel : null;
        }
        finally { _syncingList = false; }
    }

    private void OnAvatarLoaded(object? sender, RoutedEventArgs e) => RequestAvatar(sender);
    private void OnAvatarContextChanged(object? sender, EventArgs e) => RequestAvatar(sender);

    private void RequestAvatar(object? sender)
    {
        if (sender is Control { IsLoaded: true, DataContext: ConversationViewModel row }) _vm?.RequestAvatar(row);
    }

    private void OnPreviewViewport(object? sender, Avalonia.Layout.EffectiveViewportChangedEventArgs e)
    {
        if (sender is Control { DataContext: AttachmentViewModel image } control)
            image.SetPhotoVisible(e.EffectiveViewport.Intersects(new Rect(control.Bounds.Size)));
    }

    private void OnPreviewUnloaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AttachmentViewModel image }) image.SetPhotoVisible(false);
    }

    private async void OnLoadEarlier(object? sender, RoutedEventArgs e)
    {
        var selection = _vm.Selected;
        var anchor = ThreadList.GetRealizedContainers().FirstOrDefault(row =>
            row.TranslatePoint(default, ThreadScroll) is { } p && p.Y + row.Bounds.Height > 0);
        var before = anchor?.TranslatePoint(default, ThreadScroll);
        _stickToBottom = false;
        await _vm.LoadEarlierAsync();
        if (_vm.Selected != selection) return;
        ThreadScroll.UpdateLayout();
        if (before is { } old && anchor?.TranslatePoint(default, ThreadScroll) is { } current)
            ThreadScroll.Offset = ThreadScroll.Offset.WithY(ThreadScroll.Offset.Y + current.Y - old.Y);
    }

    private void OnListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingList || _vm is null) return;
        if (ConversationList.SelectedItem is ConversationViewModel c) _vm.Selected = c;
    }

    private void OnViewerKey(object? sender, KeyEventArgs e)
    {
        if (_vm is not { IsViewing: true }) return;
        switch (e.Key)
        {
            case Key.Escape: _vm.CloseViewerCommand.Execute(null); break;
            case Key.Left: _vm.PreviousImageCommand.Execute(null); break;
            case Key.Right: _vm.NextImageCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>A click on the dark surround closes the viewer; the photo and the buttons do not.</summary>
    private void OnViewerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual v && (v is Image || v.FindAncestorOfType<Button>(true) is not null)) return;
        if (e.Source is Visual bar && bar.FindAncestorOfType<Grid>(true) == ViewerBar)
        {
            OnDragArea(sender, e);   // the bar still moves the window
            return;
        }
        _vm.CloseViewerCommand.Execute(null);
        e.Handled = true;
    }

    private async void OnViewerOpen(object? sender, RoutedEventArgs e)
    {
        if (_vm.Viewing is { } a) await a.OpenCommand.ExecuteAsync(null);
    }

    private async void OnViewerSave(object? sender, RoutedEventArgs e)
    {
        if (_vm.Viewing is not { } a) return;
        var ext = Path.GetExtension(a.SaveName);
        var target = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save photo",
            SuggestedFileName = a.SaveName,
            DefaultExtension = ext.TrimStart('.'),
            FileTypeChoices = ext.Length > 0 ? [new FilePickerFileType(ext.TrimStart('.').ToUpperInvariant()) { Patterns = ["*" + ext] }] : null,
        });
        if (target is null) return;
        a.Status = "Saving…";
        try
        {
            var path = await a.OriginalAsync();
            if (path is null) { a.Status = "could not download"; return; }
            await using (var src = File.OpenRead(path))
            await using (var dst = await target.OpenWriteAsync())
                await src.CopyToAsync(dst);
            a.Status = "Saved";
        }
        catch (Exception ex) { a.Status = ex.Message; }
    }

    public Task RequestSettings() => SettingsRequested?.Invoke() ?? Task.CompletedTask;

    public void OpenConversation(string chat)
    {
        var c = _vm.Conversations.FirstOrDefault(x => x.Id == chat);
        if (c is not null) { _vm.ShowInbox(); _vm.Selected = c; }
    }

    private async void OnSettings(object? sender, RoutedEventArgs e) => await RequestSettings();

    private void OnZoomIn(object? sender, RoutedEventArgs e) => ZoomInCommand.Execute(null);
    private void OnZoomOut(object? sender, RoutedEventArgs e) => ZoomOutCommand.Execute(null);
    private void OnResetZoom(object? sender, RoutedEventArgs e) => ResetZoomCommand.Execute(null);

    private void OnNewMessage(object? sender, RoutedEventArgs e) => ShowNewMessage(!NewMessagePanel.IsVisible);

    private void ShowNewMessage(bool show)
    {
        NewMessagePanel.IsVisible = show;
        if (show) NewRecipientBox.Focus();
    }

    /// <summary>The sidebar top and the thread header are the title bar: drag to move, double-click to maximise.</summary>
    private void OnDragArea(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount == 1 && !OnControl(e.Source))
            BeginMoveDrag(e);
    }

    private void OnDragAreaDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (OnControl(e.Source)) return;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private static bool OnControl(object? source) =>
        source is Visual v && (v.FindAncestorOfType<Button>(true) is not null || v.FindAncestorOfType<TextBox>(true) is not null || v.FindAncestorOfType<ComboBox>(true) is not null);

    private void OnNewMessageGo(object? sender, RoutedEventArgs e)
    {
        _vm.StartNewConversationCommand.Execute(null);
        NewMessagePanel.IsVisible = false;
    }

    private void OnNewRecipientKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { ShowNewMessage(false); e.Handled = true; return; }
        if (e.Key != Key.Enter) return;
        OnNewMessageGo(sender, e);
        e.Handled = true;
    }

    private void OnComposerKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.E && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            OpenComposerEmoji();
            return;
        }
        if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            e.Handled = true;
            _stickToBottom = true;
            if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
            return;
        }
        if (e.Key == Key.V && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            // Decide asynchronously: files and images attach, anything else pastes as text.
            e.Handled = true;
            _ = PasteAsync();
        }
    }

    private void OnInsertEmoji(object? sender, RoutedEventArgs e) => OpenComposerEmoji();

    private void OpenComposerEmoji()
    {
        if (!_vm.CanCompose) return;
        var conversation = _vm.Selected;
        ShowEmojiPicker(EmojiButton, "Insert emoji", emoji =>
        {
            if (_vm.Selected != conversation || !_vm.CanCompose) return;
            Composer.Focus();
            Composer.SelectedText = emoji.Glyph;
            _ui.RememberEmoji(emoji.Glyph);
        });
    }

    private async void OnReactWithEmoji(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: MessageViewModel { TapbacksEnabled: true } message }) return;
        var conversation = _vm.Selected;
        var support = await _vm.CheckCustomReactionsAsync();
        if (_vm.Selected != conversation || !IsVisible) return;
        if (!support.Ok) { _vm.Banner = support.Error; return; }
        // Open after the native context menu has closed and returned focus.
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm.Selected != conversation || !IsVisible) return;
            var anchor = ThreadList.GetVisualDescendants().OfType<StackPanel>().FirstOrDefault(p =>
                p.Classes.Contains("column") && p.DataContext is MessageViewModel row && row.Model.Guid == message.Model.Guid);
            if (anchor is not null) ShowEmojiPicker(anchor, "React with emoji",
                emoji => { _ = _vm.ReactWithEmojiAsync(message, emoji.Glyph, emoji.Name); });
        });
    }

    private void ShowEmojiPicker(Control anchor, string title, Action<EmojiChoice> choose)
    {
        _emojiFlyout?.Hide();
        var picker = new EmojiPicker(_ui.RecentEmoji);
        var flyout = new Flyout { Content = picker, Placement = PlacementMode.Top };
        _emojiFlyout = flyout;
        flyout.Opened += (_, _) => picker.Open(title);
        flyout.Closed += (_, _) => { if (_emojiFlyout == flyout) _emojiFlyout = null; };
        picker.Picked += emoji => { flyout.Hide(); choose(emoji); };
        flyout.ShowAt(anchor);
    }

    /// <summary>
    /// Ctrl+V: copied files attach; text pastes as text (Office puts a picture next to copied
    /// text, which must not win); an image alone, such as a screenshot, attaches as a PNG.
    /// </summary>
    private async Task PasteAsync()
    {
        try
        {
            if (Clipboard is { } cb)
            {
                if (await cb.TryGetFilesAsync() is { } items && LocalPaths(items).ToList() is { Count: > 0 } paths)
                {
                    _vm.AddFiles(paths);
                    return;
                }
                if (string.IsNullOrEmpty(await cb.TryGetTextAsync()) && await cb.TryGetBitmapAsync() is { } bmp)
                {
                    var dir = Path.Combine(Path.GetTempPath(), "Blip");
                    Directory.CreateDirectory(dir);
                    var path = Path.Combine(dir, $"Pasted image {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
                    bmp.Save(path);
                    _vm.AddFiles([path]);
                    return;
                }
            }
        }
        catch { /* clipboard busy: fall through to a text paste */ }
        Composer.Paste();
    }

    private async void OnAttach(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = true, Title = "Attach files" });
        _vm.AddFiles(LocalPaths(files));
    }

    private static IEnumerable<string> LocalPaths(IEnumerable<IStorageItem> items) =>
        items.Select(i => i.TryGetLocalPath()).OfType<string>();
}
