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

public class FilterThreadPreloadTests
{
    [AvaloniaFact]
    public async Task Recent_threads_are_shared_across_filters_and_spam_stays_read_only()
    {
        var now = DateTimeOffset.UtcNow;
        List<ChatInfo> Chats(int start, string preview, int age, bool known = false) =>
            Enumerable.Range(0, 6).Select(i => new ChatInfo
            {
                Id = $"+1202555{start + i:D4}", LastName = known ? "Pat" : null, Service = "SMS",
                LastText = preview, Messages = 1, Last = now.AddMinutes(-age - i).ToString("o"),
            }).ToList();
        var known = Chats(1000, "hi", 0, known: true);
        var unknown = Chats(1100, "hi", 10);
        var transactions = Chats(1200, "Your order has shipped", 20);
        var promos = Chats(1300, "Save 20% off", 30);
        promos[0] = promos[0] with { Last = now.ToString("o") };
        var spam = Chats(1400, "offer", 40);
        var nonSpam = known.Concat(unknown).Concat(transactions).Concat(promos).ToList();
        var all = nonSpam.Concat(spam).ToList();
        var expected = new Dictionary<ConversationFolder, List<ChatInfo>>
        {
            [ConversationFolder.Messages] = known.Take(5).ToList(),
            [ConversationFolder.UnknownSenders] = [promos[0], ..unknown.Take(4)],
            [ConversationFolder.Transactions] = transactions.Take(5).ToList(),
            [ConversationFolder.Promotions] = promos.Take(5).ToList(),
            [ConversationFolder.Spam] = spam.Take(5).ToList(),
        };
        var ids = expected.Values.SelectMany(rows => rows).Select(c => c.Id).ToHashSet();
        var read = new ReadStateSnapshot { Chats = all.Select(c => new ChatReadState { Chat = c.Id, Unread = 1 }).ToList() };
        var fetched = new List<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport { RespondToQueryAsync = async (call, ct) =>
        {
            if (call.Args.Contains("thread"))
            {
                string id = call.Args[call.Args.ToList().IndexOf("--chat") + 1];
                fetched.Add(id);
                if (id == spam[0].Id) await gate.Task.WaitAsync(ct);
                return new(0, JsonSerializer.SerializeToUtf8Bytes(new List<Message> { new() { Id = 1, Chat = id, Text = id } }, BlipJson.Default.ListMessage), "");
            }
            var json = call.Args.Contains("chats") ? JsonSerializer.SerializeToUtf8Bytes(
                call.Args.Contains("--hide-unknown") ? known : call.Args.Contains("--hide-spam") ? nonSpam : all, BlipJson.Default.ListChatInfo)
                : call.Args.Contains("groups") ? "[]"u8.ToArray()
                : call.Args.Contains("read-state") ? JsonSerializer.SerializeToUtf8Bytes(read, BlipJson.Default.ReadStateSnapshot)
                : """{"gui":true}"""u8.ToArray();
            return new(0, json, "");
        }};
        var directory = Directory.CreateTempSubdirectory("blip-folder-thread-test-");
        var store = new SnapshotStore(Path.Combine(directory.FullName, "snapshot.bin"), bytes => bytes, bytes => bytes);
        var cfg = new BridgeConfig { Host = "test@localhost", PushRead = true };
        await using var session = new BlipSession(cfg, transport, store);
        var vm = new MainViewModel(session);
        void Open(ConversationFolder folder) => vm.ActiveFolder = vm.FolderOptions.Single(o => o.Folder == folder);
        try
        {
            await vm.ReloadAsync();
            await Shots.Settle(() => fetched.Contains(spam[0].Id));
            Assert.Null(vm.Selected);
            Assert.Empty(vm.Messages);
            Open(ConversationFolder.Spam);
            vm.Selected = vm.VisibleConversations.Single(c => c.Id == spam[0].Id);
            Assert.True(vm.IsLoadingThread);
            Assert.False(vm.CanCompose);
            gate.SetResult();
            await Shots.Settle(() => fetched.Count >= ids.Count && !vm.IsLoadingThread);
            Assert.Equal(spam[0].Id, Assert.Single(vm.Messages).Text);
            Assert.Equal(ids.Order(), fetched.Order());
            Assert.True(vm.Selected.IsUnread);
            Assert.DoesNotContain(transport.Calls, c => c.Tool == BridgeTool.ImsgRead);
            foreach (var (folder, rows) in expected)
            {
                Open(folder);
                foreach (var row in rows)
                {
                    vm.Selected = vm.VisibleConversations.Single(c => c.Id == row.Id);
                    Assert.Equal(row.Id, Assert.Single(vm.Messages).Text);
                    if (folder == ConversationFolder.Spam) Assert.True(vm.Selected.IsUnread);
                }
            }
            Assert.Equal(ids.Count, fetched.Count);
            vm.SaveSnapshot();
            var persisted = store.Load(SnapshotStore.KeyFor(cfg))!.Threads.Keys;
            Assert.Equal(ids.Except(spam.Select(c => c.Id)).Order(), persisted.Order());
        }
        finally { await vm.StopAsync(); directory.Delete(true); }
    }
}
