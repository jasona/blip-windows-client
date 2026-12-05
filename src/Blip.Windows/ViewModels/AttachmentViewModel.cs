using Avalonia.Media.Imaging;
using Blip.Core;
using Blip.Core.Cache;
using Blip.Core.Protocol;
using Blip.Windows.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Blip.Windows.ViewModels;

public sealed partial class AttachmentViewModel : ObservableObject
{
    public const int PreviewDim = ImagePreviews.Dimension;
    /// <summary>Long edge the in-app viewer asks for: sharp on a 4K screen, a fraction of a full HEIC.</summary>
    public const int ViewerDim = ImagePreviews.ViewerDimension;
    private Task? _preview;
    private CancellationTokenSource? _visiblePhoto;
    private readonly ImagePreviews _previews;
    private readonly ImagePreviews _viewerPhotos;
    private readonly AttachmentMeta _meta;
    private readonly BlipClient _client;
    private readonly AttachmentCache _cache;
    private readonly bool _localImage;

    [ObservableProperty] private Bitmap? _image;
    [ObservableProperty] private string _status = "";
    /// <summary>The viewer's copy; until it arrives the viewer shows the inline preview.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Shown))] private Bitmap? _fullImage;
    [ObservableProperty] private bool _loadingFull;
    [ObservableProperty] private bool _isPending;

    public Bitmap? Shown => FullImage ?? Image;
    public bool IsLoadingPreview => IsImage && Image is null && !PreviewFailed;
    partial void OnImageChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(Shown));
        OnPropertyChanged(nameof(IsLoadingPreview));
    }

    public AttachmentViewModel(AttachmentMeta meta, BlipSession session)
        : this(meta, session, localImage: false, pending: false) { }

    private AttachmentViewModel(AttachmentMeta meta, BlipSession session, bool localImage, bool pending)
    {
        _meta = meta; _client = session.Client; _cache = session.Cache;
        _previews = session.Previews;
        _viewerPhotos = session.ViewerPhotos;
        _localImage = localImage;
        _isPending = pending;
        if (meta.Id is not null && ImagePreviews.Supports(meta)) _image = _previews.Cached(meta.Id);
    }

    internal static AttachmentViewModel ForLocalFile(string path, BlipSession session)
    {
        var name = Path.GetFileName(path);
        var ext = Path.GetExtension(name).ToLowerInvariant();
        long? bytes = null;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists) bytes = info.Length;
        }
        catch { /* leave size blank if unavailable */ }

        var mime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".tif" or ".tiff" => "image/tiff",
            ".heic" or ".heif" => "image/heic",
            ".mp3" or ".m4a" or ".wav" or ".aac" or ".ogg" or ".caf" => "audio/mp4",
            _ => null,
        };
        var localImage = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".tif" or ".tiff";
        var meta = new AttachmentMeta { Id = null, Name = name, Mime = mime, Bytes = bytes };
        var vm = new AttachmentViewModel(meta, session, localImage, pending: true);
        if (localImage) _ = vm.LoadLocalPreviewAsync(path);
        return vm;
    }

    internal void SeedImage(Bitmap image)
    {
        if (IsImage && Image is null) Image = image;
    }

    private async Task LoadLocalPreviewAsync(string path)
    {
        Bitmap? image = null;
        try
        {
            image = await Task.Run(() => ImageDecode.ToWidth(File.ReadAllBytes(path), 640));
        }
        catch { /* fall through to preview unavailable */ }
        await Services.Ui.InvokeAsync(() =>
        {
            if (image is null) Unavailable();
            else Image = image;
        });
    }

    public string Name => _meta.Name;
    internal AttachmentMeta Metadata => _meta;
    public string Detail => Formatting.Size(_meta.Bytes);
    public bool IsImage => _localImage || ImagePreviews.Supports(_meta);
    public bool IsChip => !IsImage;
    public string Glyph => _meta.IsAudio ? "🎵" : _meta.IsImage ? "🖼️" : "📄";

    public void RequestPreview()
    {
        if (_meta.Id is not null && IsImage && Image is null) _preview ??= LoadPreviewAsync();
    }

    internal void SetPhotoVisible(bool visible)
    {
        if (_meta.Id is null) return;
        if (!visible)
        {
            _visiblePhoto?.Cancel();
            _visiblePhoto?.Dispose();
            _visiblePhoto = null;
        }
        else if (IsImage && _visiblePhoto is null)
        {
            RequestPreview();
            _visiblePhoto = new CancellationTokenSource();
            _ = _viewerPhotos.WarmAsync([_meta], _visiblePhoto.Token);
        }
    }

    private async Task LoadPreviewAsync()
    {
        var image = await _previews.GetAsync(_meta);
        await Services.Ui.InvokeAsync(() =>
        {
            if (image is null) Unavailable();
            else Image = image;
        });
    }

    /// <summary>No inline preview: a click opens the file in its default app instead of the viewer.</summary>
    public bool PreviewFailed { get; private set; }

    private void Unavailable()
    {
        PreviewFailed = true;
        OnPropertyChanged(nameof(IsLoadingPreview));
        Status = "preview unavailable";
    }

    /// <summary>A large copy for the in-app viewer. Once per attachment; failures leave the preview showing.</summary>
    public async Task LoadFullAsync()
    {
        if (_meta.Id is null || !IsImage || FullImage is not null) return;
        LoadingFull = true;
        try
        {
            var image = await _viewerPhotos.GetAsync(_meta);
            if (image is not null) await Services.Ui.InvokeAsync(() => FullImage = image);
        }
        finally { await Services.Ui.InvokeAsync(() => LoadingFull = false); }
    }

    /// <summary>The name a saved copy gets: HEIC comes over as JPEG.</summary>
    public string SaveName => IsHeic ? Path.ChangeExtension(_meta.Name, ".jpg") : _meta.Name;
    private bool IsHeic => _meta.Mime?.Contains("hei", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The full file in the attachment cache, fetched once. HEIC comes over as JPEG.</summary>
    public async Task<string?> OriginalAsync()
    {
        if (_meta.Id is null) return null;
        var heic = IsHeic;
        return await _cache.GetAsync(_meta.Id, SaveName, 0,
            async (s, ct) => (await _client.FetchAttachmentAsync(_meta.Id, s, 0, convertJpeg: heic, ct: ct)).Ok);
    }

    /// <summary>Fetch the full file and open it with its default app.</summary>
    [RelayCommand]
    private async Task OpenAsync()
    {
        if (_meta.Id is null) return;
        Status = "Downloading…";
        try
        {
            var path = await OriginalAsync();
            if (path is null) { Status = "could not download"; return; }
            Status = Services.SafeOpen.Open(path) ?? "";
        }
        catch (Exception e)
        {
            Status = e.Message;
        }
    }
}
