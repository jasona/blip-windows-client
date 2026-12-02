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

public class FolderLoadingTests
{
    [AvaloniaFact]
    public async Task First_click_joins_background_reads_and_hidden_results_preserve_the_open_thread()
    {
        var regular = new TaskCompletionSource<BridgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var all = new TaskCompletionSource<BridgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        static BridgeResult Chats(params ChatInfo[] rows) => new(0,
            JsonSerializer.SerializeToUtf8Bytes(rows.ToList(), BlipJson.Default.ListChatInfo), "");
        var saved = new ChatInfo { Id = "111", LastName = "Pat" };
        var unknown = new ChatInfo { Id = "222", Service = "SMS", LastText = "Your order has shipped" };
        var spam = new ChatInfo { Id = "333", Service = "SMS" };
        var transport = new FakeTransport { RespondToQueryAsync = (call, ct) =>
        {
            if (!call.Args.Contains("chats"))
                return Task.FromResult(new BridgeResult(0, call.Args.Contains("groups") ? "[]"u8.ToArray() : """{"chats":[]}"""u8.ToArray(), ""));
            if (call.Args.Contains("--hide-unknown")) return Task.FromResult(Chats(saved));
            return (call.Args.Contains("--hide-spam") ? regular.Task : all.Task).WaitAsync(ct);
        }};
        var dir = Directory.CreateTempSubdirectory("blip-prefetch-test-");
        var store = new SnapshotStore(Path.Combine(dir.FullName, "test.bin"), bytes => bytes, bytes => bytes);
        var cfg = new BridgeConfig { Host = "test@localhost" };
        await using var session = new BlipSession(cfg, transport, store);
        var vm = new MainViewModel(session);
        void Open(ConversationFolder folder) => vm.ActiveFolder = vm.FolderOptions.Single(o => o.Folder == folder);
        try
        {
            await vm.ReloadAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(saved.Id, Assert.Single(vm.VisibleConversations).Id);
            Assert.Equal(2, transport.Calls.Count(c => c.Args.Contains("chats")));
            Open(ConversationFolder.Spam);
            Open(ConversationFolder.Transactions);
            Assert.Equal("Loading…", vm.FolderStatus);
            regular.SetResult(Chats(saved, unknown));
            await Shots.Settle(() => vm.VisibleConversations.Count == 1);
            vm.Selected = Assert.Single(vm.VisibleConversations);
            Assert.Equal(unknown.Id, vm.Selected.Id);
            vm.ComposerText = "draft";
            all.SetResult(Chats(saved, unknown, spam));
            await Shots.Settle(() =>
            {
                vm.SaveSnapshot();
                return store.Load(SnapshotStore.KeyFor(cfg))?.Folders?.ContainsKey(ConversationFolder.Spam) == true;
            });
            Assert.Equal(4, store.Load(SnapshotStore.KeyFor(cfg))!.Folders!.Count);
            Assert.Equal(unknown.Id, vm.Selected.Id);
            Assert.Equal("draft", vm.ComposerText);
            Open(ConversationFolder.Spam);
            await Shots.Settle(() => vm.VisibleConversations.Count == 1);
            Assert.Equal(spam.Id, Assert.Single(vm.VisibleConversations).Id);
            Assert.Equal(3, transport.Calls.Count(c => c.Args.Contains("chats")));
        }
        finally
        {
            await vm.StopAsync();
            dir.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task Switching_reuses_sibling_lists_refresh_reclassifies_and_restart_restores_even_offline()
    {
        var dir = Directory.CreateTempSubdirectory("blip-filter-test-");
        var store = new SnapshotStore(Path.Combine(dir.FullName, "test.bin"), bytes => bytes, bytes => bytes);
        var cfg = new BridgeConfig { Host = "test@localhost" };
        string preview = "Your order has shipped";
        var transport = new FakeTransport { Respond = call =>
        {
            if (!call.Args.Contains("chats"))
                return new(0, call.Args.Contains("groups") ? "[]"u8.ToArray() : """{"chats":[]}"""u8.ToArray(), "");
            var rows = new List<ChatInfo>();
            if (!call.Args.Contains("--hide-unknown")) rows.Add(new() { Id = "123", Service = "SMS", LastText = preview });
            if (!call.Args.Contains("--hide-spam")) rows.Add(new() { Id = "456", Service = "SMS" });
            return new(0, JsonSerializer.SerializeToUtf8Bytes(rows, BlipJson.Default.ListChatInfo), "");
        }};
        try
        {
            await using var session = new BlipSession(cfg, transport, store);
            var vm = new MainViewModel(session);
            void Open(ConversationFolder folder) => vm.ActiveFolder = vm.FolderOptions.Single(o => o.Folder == folder);
            await vm.ReloadAsync();
            vm.SaveSnapshot();
            Assert.Equal(4, store.Load(SnapshotStore.KeyFor(cfg))!.Folders!.Count);
            Open(ConversationFolder.Transactions);
            Assert.Equal("123", Assert.Single(vm.VisibleConversations).Id);
            int reads = transport.Calls.Count;
            Open(ConversationFolder.Promotions);
            Assert.Empty(vm.VisibleConversations);
            Open(ConversationFolder.UnknownSenders);
            Assert.Equal("123", Assert.Single(vm.VisibleConversations).Id);
            Assert.Equal(reads, transport.Calls.Count);

            preview = "Save 20% off";
            await vm.ReloadAsync();
            Open(ConversationFolder.Transactions);
            Assert.Empty(vm.VisibleConversations);
            Open(ConversationFolder.Promotions);
            Assert.Equal("123", Assert.Single(vm.VisibleConversations).Id);
            Open(ConversationFolder.Spam);
            Assert.Equal("456", Assert.Single(vm.VisibleConversations).Id);
            await vm.StopAsync();
            Assert.Equal(4, store.Load(SnapshotStore.KeyFor(cfg))!.Folders!.Count);

            var offline = new FakeTransport { Respond = _ => throw new BridgeOfflineException("offline") };
            await using var next = new BlipSession(cfg, offline, store);
            var restarted = new MainViewModel(next);
            restarted.ActiveFolder = restarted.FolderOptions.Single(o => o.Folder == ConversationFolder.Spam);
            restarted.Start();
            try
            {
                await Shots.Settle(() => restarted.VisibleConversations.Count == 1);
                Assert.Equal("456", Assert.Single(restarted.VisibleConversations).Id);
                restarted.ActiveFolder = restarted.FolderOptions.Single(o => o.Folder == ConversationFolder.Promotions);
                Assert.Equal("123", Assert.Single(restarted.VisibleConversations).Id);
                restarted.ActiveFolder = restarted.FolderOptions.Single(o => o.Folder == ConversationFolder.Transactions);
                Assert.Empty(restarted.VisibleConversations);
                Assert.Contains("No conversations", restarted.FolderStatus);
            }
            finally { await restarted.StopAsync(); }
        }
        finally { dir.Delete(true); }
    }
}
