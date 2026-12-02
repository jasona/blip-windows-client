using Blip.Core;
using Blip.Core.Cache;
using Blip.Core.Config;
using Blip.Core.Live;
using Blip.Core.Transport;

namespace Blip.Windows.Services;

/// <summary>Everything that lives as long as one bridge configuration: transport, client, push monitor, cache.</summary>
public sealed class BlipSession : IAsyncDisposable
{
    public BridgeConfig Config { get; }
    public IBridgeTransport Transport { get; }
    public BlipClient Client { get; }
    public BridgeMonitor Monitor { get; }
    public AttachmentCache Cache { get; }
    internal ImagePreviews Previews { get; }
    internal ImagePreviews ViewerPhotos { get; }
    public AvatarCache Avatars { get; } = new();
    /// <summary>The account-protected startup snapshot, when enabled on a supported desktop.</summary>
    public SnapshotStore? Snapshots { get; }

    public BlipSession(BridgeConfig config, Func<string, bool> trustNewHostKey)
        : this(config, CreateTransport(config, trustNewHostKey))
    {
        var path = SnapshotStore.DefaultPath;
        if (!config.LocalCache)
            new SnapshotStore(path, Dpapi.Protect, Dpapi.Unprotect).Delete();
        else if (Dpapi.Available)
            Snapshots = new SnapshotStore(path, Dpapi.Protect, Dpapi.Unprotect);
        else if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/secret-tool"))
        {
            var key = new LinuxSnapshotKey();
            Snapshots = new SnapshotStore(path, key.Protect, key.Unprotect);
        }
    }

    private static SshBridgeTransport CreateTransport(BridgeConfig config, Func<string, bool> trustNewHostKey)
    {
        var transport = new SshBridgeTransport(config, trustNewHostKey);
        // Persist the pinned host key the first time it is trusted.
        transport.HostKeyPinned += fp =>
        {
            var latest = BridgeConfig.Load();
            (latest with { HostKey = fp }).Save();
        };
        return transport;
    }

    internal BlipSession(BridgeConfig config, IBridgeTransport transport, SnapshotStore? snapshots = null, AttachmentCache? cache = null)
    {
        Config = config;
        Transport = transport;
        Client = new BlipClient(Transport, config);
        Cache = cache ?? new AttachmentCache();
        Previews = new ImagePreviews(Client, Cache);
        ViewerPhotos = new ImagePreviews(Client, Cache, ImagePreviews.ViewerDimension);
        if (transport is SshBridgeTransport ssh)
        {
            ssh.HostKeyPinned += Previews.OnHostKeyPinned;
            ssh.HostKeyPinned += ViewerPhotos.OnHostKeyPinned;
        }
        Monitor = new BridgeMonitor(Transport);
        Snapshots = snapshots;
    }

    public async ValueTask DisposeAsync()
    {
        await StopPhotosAsync();
        await Monitor.DisposeAsync();
        await Transport.DisposeAsync();
    }

    internal Task StopPhotosAsync() => Task.WhenAll(Previews.StopAsync(), ViewerPhotos.StopAsync());
}
