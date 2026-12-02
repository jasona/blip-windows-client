using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Blip.Core;
using Blip.Core.Cache;
using Blip.Core.Config;
using Blip.Core.Protocol;

namespace Blip.Windows.Services;

/// <summary>One size of photo shared by background and foreground requests in a bridge session.</summary>
internal sealed class ImagePreviews(BlipClient client, AttachmentCache disk, int dimension = ImagePreviews.Dimension)
{
    internal const int Dimension = 800;
    internal const int ViewerDimension = 2560;
    private const long MemoryLimit = 64L * 1024 * 1024;
    private const int EntryLimit = 100;
    // Attachment row IDs are local to the Mac's Messages database.
    private volatile string _bridgeKey = BridgeKey(client.Config, client.Config.HostKey);
    private readonly SemaphoreSlim _background = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Task<Bitmap?>> _loading = [];
    private readonly List<(string Id, Bitmap Image)> _recent = [];
    // Avoid downloading the same recent windows on each watch event if bitmap memory is full.
    private readonly Queue<string> _warmed = new();
    private long _bytes;

    private static string BridgeKey(BridgeConfig config, string hostKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{config.Host}:{config.Port}|{hostKey}")))[..24];

    internal void OnHostKeyPinned(string hostKey) => _bridgeKey = BridgeKey(client.Config, hostKey);

    internal static bool Supports(AttachmentMeta a) =>
        a.IsImage && a.Sticker is null && a.Id is { Length: > 0 and <= 18 } id && id.All(char.IsAsciiDigit);

    internal Bitmap? Cached(string id)
    {
        lock (_gate)
        {
            int index = _recent.FindIndex(entry => entry.Id == id);
            if (index < 0) return null;
            var hit = _recent[index];
            _recent.RemoveAt(index);
            _recent.Insert(0, hit);
            return hit.Image;
        }
    }

    internal async Task WarmAsync(IEnumerable<AttachmentMeta> photos, CancellationToken ct)
    {
        try
        {
            await _background.WaitAsync(ct);
            try
            {
                foreach (var photo in photos.DistinctBy(a => a.Id))
                {
                    if (ct.IsCancellationRequested || _stop.IsCancellationRequested) return;
                    // Inline preload runs across every filter on watch updates. A deliberately
                    // opened thread should warm its viewer copies again after memory eviction.
                    if (dimension == Dimension && _warmed.Contains(photo.Id!)) continue;
                    if (await GetAsync(photo) is not null && dimension == Dimension)
                    {
                        _warmed.Enqueue(photo.Id!);
                        if (_warmed.Count > EntryLimit * 2) _warmed.Dequeue();
                    }
                }
            }
            finally { _background.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _stop.IsCancellationRequested) { }
    }

    internal Task<Bitmap?> GetAsync(AttachmentMeta photo)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || !Supports(photo)) return Task.FromResult<Bitmap?>(null);
            var id = photo.Id!;
            if (Cached(id) is { } hit) return Task.FromResult<Bitmap?>(hit);
            if (_loading.TryGetValue(id, out var pending)) return pending;
            // File access and decoding can both be synchronous on a cache hit.
            var task = Task.Run(() => LoadAsync(photo, _stop.Token));
            _loading.Add(id, task);
            return task;
        }
    }

    private async Task<Bitmap?> LoadAsync(AttachmentMeta photo, CancellationToken ct)
    {
        var id = photo.Id!;
        try
        {
            async Task<bool> Fetch(Stream output, CancellationToken token) =>
                (await client.FetchAttachmentAsync(id, output, dimension, ct: token).ConfigureAwait(false)).Ok;
            var cacheId = $"{_bridgeKey}-{id}";
            var path = await disk.GetAsync(cacheId, photo.Name, dimension, Fetch, ct).ConfigureAwait(false);
            if (path is null) return null;
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var image = ImageDecode.ToWidth(bytes, dimension == Dimension ? 640 : dimension);
            lock (_gate)
            {
                if (ct.IsCancellationRequested) { image.Dispose(); return null; }
                _recent.Insert(0, (id, image));
                _bytes += Size(image);
                while (_recent.Count > EntryLimit || _bytes > MemoryLimit)
                {
                    // A visible bubble may still own the bitmap after eviction.
                    _bytes -= Size(_recent[^1].Image);
                    _recent.RemoveAt(_recent.Count - 1);
                }
            }
            return image;
        }
        catch { return null; } // An unavailable thumbnail can be retried on the next request.
        finally { lock (_gate) _loading.Remove(id); }
    }

    private static long Size(Bitmap image) => (long)image.PixelSize.Width * image.PixelSize.Height * 4;

    internal Task StopAsync()
    {
        _stop.Cancel();
        lock (_gate)
        {
            _recent.Clear();
            _bytes = 0;
            return Task.WhenAll(_loading.Values);
        }
    }
}
