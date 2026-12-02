using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Blip.Core.Cache;
using Blip.Core.Config;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Tests;
using Blip.Core.Transport;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;

namespace Blip.Ui.Tests;

public class PreviewPreloadTests
{
    private static AttachmentMeta Photo(string id) => new() { Id = id, Mime = "image/jpeg", Name = id + ".jpg" };
    private static byte[] Jpeg() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "orient-6.jpg"));

    [AvaloniaFact]
    public async Task Cold_threads_open_with_decoded_photos_and_share_inflight_previews()
    {
        var inbox = new ChatInfo { Id = "111", LastName = "Pat", Last = "2026-11-30T00:00:00Z", Messages = 40 };
        var order = inbox with { Id = "222", LastName = null, Service = "SMS", LastText = "Your order has shipped" };
        var promo = order with { Id = "333", LastText = "Save 20% off" };
        var spam = order with { Id = "444" };
        var fetched = new ConcurrentQueue<string>();
        var viewerFetches = new ConcurrentQueue<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switchedThread = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jpeg = Jpeg();
        var transport = new FakeTransport { Respond = call =>
        {
            if (call.Args.Contains("thread"))
            {
                var id = call.Args[call.Args.ToList().IndexOf("--chat") + 1];
                var messages = Enumerable.Range(0, 40).Select(i => new Message { Id = i + 1, Chat = id }).ToList();
                messages[0] = messages[0] with { Attachments = [Photo("990")] }; // outside the first screenful of 32 messages
                for (int i = 0; i < 5; i++)
                    messages[35+i] = messages[35+i] with { Attachments = [Photo(id + i)] };
                messages[^1] = messages[^1] with { Attachments = [Photo(id + "4"), Photo(id + "4"),
                    Photo("991") with { Mime = "audio/mp4" }, Photo("992") with { Sticker = JsonSerializer.SerializeToElement(true) }] };
                return new(0, JsonSerializer.SerializeToUtf8Bytes(messages, BlipJson.Default.ListMessage), "");
            }
            if (call.Args.Contains("chats"))
            {
                List<ChatInfo> chats = [inbox];
                if (!call.Args.Contains("--hide-unknown")) chats.AddRange([order, promo]);
                if (!call.Args.Contains("--hide-spam")) chats.Add(spam);
                return new(0, JsonSerializer.SerializeToUtf8Bytes(chats, BlipJson.Default.ListChatInfo), "");
            }
            return new(0, call.Args.Contains("groups") ? "[]"u8.ToArray() : """{"chats":[]}"""u8.ToArray(), "");
        }, RespondToStreamAsync = async (call, ct) =>
        {
            if (call.Args[^1] == "2560")
            {
                viewerFetches.Enqueue(call.Args[1]);
                if (call.Args[1] == "2224") await switchedThread.Task.WaitAsync(ct);
                await gate.Task.WaitAsync(ct);
                return new(0, jpeg, "");
            }
            Assert.Equal(new[] { "attachment", call.Args[1], "--jpeg", "--max-dim", "800" }, call.Args);
            fetched.Enqueue(call.Args[1]);
            await gate.Task.WaitAsync(ct);
            return new(0, jpeg, "");
        }};
        var dir = Directory.CreateTempSubdirectory("blip-photo-");
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost" }, transport,
            cache: new AttachmentCache(dir.FullName));
        var vm = new MainViewModel(session);
        try
        {
            await vm.ReloadAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await Shots.Settle(() => !fetched.IsEmpty);
            Assert.Equal("1114", Assert.Single(fetched));
            Assert.Null(vm.Selected);
            Assert.Empty(viewerFetches);
            vm.Selected = Assert.Single(vm.VisibleConversations);
            var waiting = vm.Messages[^1].Attachments[0];
            waiting.RequestPreview();
            await Shots.Settle(() => !viewerFetches.IsEmpty);
            Assert.Equal("1114", Assert.Single(viewerFetches));
            Assert.False(vm.IsViewing);
            vm.ViewImageCommand.Execute(waiting);
            Assert.True(waiting.LoadingFull);
            var scrolledPast = vm.Messages[^4].Attachments[0];
            scrolledPast.SetPhotoVisible(true);
            scrolledPast.SetPhotoVisible(false);
            gate.SetResult();
            await Shots.Settle(() => session.Previews.Cached("4441") is not null && waiting.Image is not null
                && session.ViewerPhotos.Cached("1113") is not null);
            Assert.NotNull(waiting.FullImage);
            var ready = vm.Messages[^2].Attachments[0];
            vm.ViewImageCommand.Execute(ready);
            Assert.Same(session.ViewerPhotos.Cached("1113"), ready.FullImage);
            Assert.NotNull(ready.FullImage);
            await Shots.Settle(() => session.ViewerPhotos.Cached("1112") is not null);
            Assert.Equal(new[] { "1114", "1113", "1112" }, viewerFetches.ToArray());
            var eligible = new[]{ inbox.Id, order.Id, promo.Id, spam.Id }.SelectMany(id =>
                Enumerable.Range(1,4).Select(i => id + i)).Order();
            Assert.Equal(eligible, fetched.Order());
            Assert.NotNull(waiting.Image);
            foreach (var (folder, id) in new[] { (ConversationFolder.UnknownSenders, order.Id),
                (ConversationFolder.Transactions, order.Id), (ConversationFolder.Promotions, promo.Id), (ConversationFolder.Spam, spam.Id) })
            {
                vm.ActiveFolder = vm.FolderOptions.Single(o => o.Folder == folder);
                vm.Selected = vm.VisibleConversations.Single(c => c.Id == id);
                Assert.All(vm.Messages.TakeLast(4), msg => Assert.NotNull(msg.Attachments[0].Image));
                Assert.Null(vm.Messages[^5].Attachments[0].Image);
                vm.Messages[^1].Attachments[0].RequestPreview();
                if (folder == ConversationFolder.UnknownSenders)
                    await Shots.Settle(() => viewerFetches.Contains("2224"));
            }
            switchedThread.SetResult();
            await Shots.Settle(() => session.ViewerPhotos.Cached("4443") is not null);
            Assert.Equal(new[] { "1114", "1113", "1112", "2224", "4444", "4443" }, viewerFetches.ToArray());
            Assert.Equal(16, fetched.Count);
            Assert.Equal(16, dir.GetFiles("*-p800.jpg").Length);
            Assert.Equal(6, dir.GetFiles("*-p2560.jpg").Length);
            var older = vm.Messages[^4].Attachments[0];
            older.SetPhotoVisible(true);
            await Shots.Settle(() => session.ViewerPhotos.Cached("4441") is not null);
            vm.ViewImageCommand.Execute(older);
            Assert.NotNull(older.FullImage);
            older.SetPhotoVisible(false);
        }
        finally { gate.TrySetResult(); switchedThread.TrySetResult(); await vm.StopAsync(); dir.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Viewer_preloads_both_neighbors_and_moves_the_window_as_you_step()
    {
        var dir = Directory.CreateTempSubdirectory("blip-viewer-neighbors-");
        var fetched = new ConcurrentQueue<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jpeg = Jpeg();
        var transport = new FakeTransport { RespondToStreamAsync = async (call, ct) =>
        {
            if (call.Args[^1] == "800") return new(75, [], "unavailable");
            fetched.Enqueue(call.Args[1]);
            if (call.Args[1] == "14") await gate.Task.WaitAsync(ct);
            return new(0, jpeg, "");
        }};
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost" }, transport,
            cache: new AttachmentCache(dir.FullName));
        var vm = new MainViewModel(session);
        try
        {
            vm.Messages.Add(new MessageViewModel(new Message { Id = 1, Attachments = [Photo("10"), Photo("11")] }, session, false));
            vm.Messages.Add(new MessageViewModel(new Message { Id = 2, Attachments = [Photo("12"), Photo("90") with { Mime = "audio/mp4" },
                Photo("91"), Photo("13"), Photo("14"), Photo("15")] }, session, false));
            var broken = vm.Messages[1].Attachments[2];
            broken.RequestPreview();
            await Shots.Settle(() => broken.PreviewFailed);
            vm.ViewImageCommand.Execute(vm.Messages[1].Attachments[0]);
            await Shots.Settle(() => vm.Viewing?.FullImage is not null && session.ViewerPhotos.Cached("11") is not null);
            Assert.Equal(new[] { "11", "12", "13" }, fetched.Order());

            vm.PreviousImageCommand.Execute(null);
            Assert.Same(vm.Messages[0].Attachments[1], vm.Viewing);
            Assert.NotNull(vm.Viewing!.FullImage);
            await Shots.Settle(() => session.ViewerPhotos.Cached("10") is not null);
            vm.PreviousImageCommand.Execute(null);
            Assert.False(vm.HasPreviousImage);
            Assert.NotNull(vm.Viewing!.FullImage);

            for (int i = 0; i < 3; i++)
            {
                vm.NextImageCommand.Execute(null);
                Assert.NotNull(vm.Viewing!.FullImage);
            }
            Assert.Equal("13.jpg", vm.Viewing!.Name);
            await Shots.Settle(() => fetched.Contains("14"));
            vm.NextImageCommand.Execute(null);
            Assert.Equal("14.jpg", vm.Viewing!.Name);
            Assert.True(vm.Viewing.LoadingFull);
            vm.CloseViewerCommand.Execute(null);
            gate.SetResult();
            await session.ViewerPhotos.WarmAsync([], CancellationToken.None);
            Assert.Null(vm.Viewing);
            Assert.Equal(new[] { "10", "11", "12", "13", "14" }, fetched.Order());
        }
        finally { gate.TrySetResult(); await vm.StopAsync(); dir.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Unopened_previews_survive_restart_without_an_attachment_request()
    {
        var dir = Directory.CreateTempSubdirectory("blip-photo-restart-");
        var cfg = new BridgeConfig { Host = "test@localhost" };
        var pinned = cfg with { HostKey = "SHA256:test-fingerprint" };
        var photos = new[] { Photo("10"), Photo("11") };
        try
        {
            var first = new FakeTransport { Respond = _ => new(0, Jpeg(), "") };
            await using (var session = new BlipSession(cfg, first, cache: new AttachmentCache(dir.FullName)))
            {
                session.Previews.OnHostKeyPinned(pinned.HostKey);
                await session.Previews.WarmAsync(photos, CancellationToken.None);
                Assert.Equal(photos.Length, first.Calls.Count);
            }

            var offline = new FakeTransport { Respond = _ => new(75, [], "offline") };
            await using var restarted = new BlipSession(pinned, offline, cache: new AttachmentCache(dir.FullName));
            var openedEarly = new AttachmentViewModel(photos[0], restarted);
            openedEarly.RequestPreview();
            await Shots.Settle(() => openedEarly.Image is not null);
            await restarted.Previews.WarmAsync(photos, CancellationToken.None);
            Assert.NotNull(new AttachmentViewModel(photos[1], restarted).Image);
            Assert.Empty(offline.Calls);
        }
        finally { dir.Delete(true); }
    }

    [AvaloniaFact]
    public async Task A_failed_viewer_preload_retries_on_click_and_its_large_copy_survives_restart()
    {
        var dir = Directory.CreateTempSubdirectory("blip-viewer-retry-");
        var cfg = new BridgeConfig { Host = "test@localhost" };
        var photo = Photo("71");
        try
        {
            var first = new FakeTransport { Respond = _ => new(75, [], "offline") };
            await using (var session = new BlipSession(cfg, first, cache: new AttachmentCache(dir.FullName)))
            {
                await session.ViewerPhotos.WarmAsync([photo], CancellationToken.None);
                Assert.Null(session.ViewerPhotos.Cached(photo.Id!));
                first.Respond = _ => new(0, Jpeg(), "");
                var bubble = new AttachmentViewModel(photo, session);
                await bubble.LoadFullAsync();
                Assert.NotNull(bubble.FullImage);
                Assert.Equal(2, first.Calls.Count);
            }
            var offline = new FakeTransport { Respond = _ => new(75, [], "offline") };
            await using var restarted = new BlipSession(cfg, offline, cache: new AttachmentCache(dir.FullName));
            await restarted.ViewerPhotos.WarmAsync([photo], CancellationToken.None);
            var ready = new AttachmentViewModel(photo, restarted);
            Assert.True(ready.LoadFullAsync().IsCompletedSuccessfully);
            Assert.NotNull(ready.FullImage);
            Assert.Empty(offline.Calls);
        }
        finally { dir.Delete(true); }
    }

    [AvaloniaFact]
    public async Task A_failed_warmup_can_retry_on_view_and_cached_files_do_not_need_a_bridge_read()
    {
        var transport = new FakeTransport();
        var dir = Directory.CreateTempSubdirectory("blip-photo-retry-");
        var cache = new AttachmentCache(dir.FullName);
        var cfg = new BridgeConfig { Host = "test@localhost" };
        try
        {
            await using (var session = new BlipSession(cfg, transport, cache: cache))
            {
                transport.Respond = _ => new(75, [], "offline");
                await session.Previews.WarmAsync([Photo("10")], CancellationToken.None);
                Assert.Null(session.Previews.Cached("10"));
                transport.Respond = _ => new(0, Jpeg(), "");
                var attachment = new AttachmentViewModel(Photo("10"), session);
                attachment.RequestPreview();
                await Shots.Settle(() => attachment.Image is not null);
                Assert.NotNull(attachment.Image);
                Assert.False(attachment.PreviewFailed);
            }
            Assert.Equal(2, transport.Calls.Count);
            var sameBridge = new FakeTransport();
            await using var next = new BlipSession(cfg, sameBridge, cache: cache);
            await next.Previews.WarmAsync([Photo("10")], CancellationToken.None);
            Assert.NotNull(new AttachmentViewModel(Photo("10"), next).Image);
            Assert.Empty(sameBridge.Calls);

            var otherBridge = new FakeTransport { Respond = _ => new(75, [], "offline") };
            await using var other = new BlipSession(cfg with { Port = cfg.Port + 1 }, otherBridge, cache: cache);
            await other.Previews.WarmAsync([Photo("10")], CancellationToken.None);
            Assert.Null(other.Previews.Cached("10"));
            Assert.Single(otherBridge.Calls);
        }
        finally { dir.Delete(true); }
    }

    [AvaloniaFact]
    public async Task A_visible_photo_can_pass_a_blocked_preload_and_shutdown_cancels_the_queue()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jpeg = Jpeg();
        var transport = new FakeTransport { RespondToStreamAsync = async (call, ct) =>
        {
            if (call.Args[1] == "1")
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new(0, jpeg, "");
        }};
        var dir = Directory.CreateTempSubdirectory("blip-photo-stop-");
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost" }, transport,
            cache: new AttachmentCache(dir.FullName));
        try
        {
            var preloads = session.Previews.WarmAsync([Photo("1"), Photo("2")], CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(await session.Previews.GetAsync(Photo("3")).WaitAsync(TimeSpan.FromSeconds(3)));
            await session.Previews.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await preloads.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { "1", "3" }, transport.Calls.Select(c => c.Args[1]));
            Assert.Null(session.Previews.Cached("1"));
            Assert.Null(session.Previews.Cached("3"));
            Assert.EndsWith("-3-p800.jpg", Assert.Single(dir.GetFiles()).Name);
        }
        finally { dir.Delete(true); }
    }
}
