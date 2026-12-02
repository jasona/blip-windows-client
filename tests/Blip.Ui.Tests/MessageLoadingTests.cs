using System.Text.Json;
using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Blip.Core.Config;
using Blip.Core.Protocol;
using Blip.Core.Tests;
using Blip.Core.Transport;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;
using Blip.Windows.Views;

namespace Blip.Ui.Tests;

public class MessageLoadingTests
{
    [AvaloniaFact]
    public async Task Recent_preload_respects_activity_order_unread_status_and_an_early_click()
    {
        var gate = new TaskCompletionSource<BridgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chats = Enumerable.Range(0, 8).Select(i => new ChatInfo
        {
            Id = $"+1202555010{i}", LastName = i == 7 ? null : "Pat", Pinned = i == 0,
            Messages = 1, Last = DateTimeOffset.UtcNow.AddHours(i).ToString("O"),
        }).ToList();
        var recent = chats.Skip(2).Take(5).Reverse().ToList();
        var read = new ReadStateSnapshot { Chats = chats.Select(c => new ChatReadState { Chat = c.Id, Unread = 1 }).ToList() };
        var fetched = new List<string>();
        static BridgeResult Thread(string id) => new(0, JsonSerializer.SerializeToUtf8Bytes(new List<Message>
        {
            new() { Id = 1, Chat = id, Text = "fixture", Ts = "2026-12-01T00:00:00Z" },
        }, BlipJson.Default.ListMessage), "");
        var transport = new FakeTransport { RespondToQueryAsync = (call, ct) =>
        {
            if (call.Args.Contains("thread"))
            {
                var chat = call.Args[call.Args.ToList().IndexOf("--chat") + 1];
                fetched.Add(chat);
                return fetched.Count == 1 ? gate.Task.WaitAsync(ct) : Task.FromResult(Thread(chat));
            }
            var json = call.Args.Contains("chats") ? JsonSerializer.SerializeToUtf8Bytes(chats, BlipJson.Default.ListChatInfo)
                : call.Args.Contains("read-state") ? JsonSerializer.SerializeToUtf8Bytes(read, BlipJson.Default.ReadStateSnapshot)
                : call.Args.Contains("groups") ? "[]"u8.ToArray() : """{"gui":true}"""u8.ToArray();
            return Task.FromResult(new BridgeResult(0, json, ""));
        }};
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = true }, transport);
        var vm = new MainViewModel(session);
        try
        {
            await vm.ReloadAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(recent[0].Id, Assert.Single(fetched));
            Assert.Null(vm.Selected);
            Assert.Empty(vm.Messages);
            vm.Selected = vm.Conversations.Single(c => c.Id == recent[0].Id);
            Assert.Single(fetched);
            Assert.True(vm.IsLoadingThread);
            vm.Selected = null;
            gate.SetResult(Thread(recent[0].Id));
            await Shots.Settle(() => fetched.Count == recent.Count + 1);
            Assert.Equal(recent.Select(c => c.Id).Append(chats[7].Id), fetched);
            Assert.Empty(vm.Messages);
            Assert.All(vm.Conversations, row => Assert.True(row.IsUnread));
            Assert.DoesNotContain(transport.Calls, c => c.Tool == BridgeTool.ImsgRead);
            vm.Selected = vm.Conversations.Single(c => c.Id == recent[^1].Id);
            Assert.Equal("fixture", Assert.Single(vm.Messages).Text);
            Assert.Equal(6, fetched.Count);
            Assert.Single(transport.Calls, c => c.Tool == BridgeTool.ImsgRead);
            await vm.ReloadAsync();
            Assert.Equal(7, fetched.Count);  // Only the open thread is revalidated on an unrelated push.
        }
        finally { await vm.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task Sidebar_fetches_photos_for_realized_rows_and_loads_more_on_scroll()
    {
        var photos = new ConcurrentDictionary<string, int>();
        var rows = Enumerable.Range(0, 120).Select(i => new ChatInfo
        {
            Id = $"+1555980{i:D4}", LastName = $"Contact {i}", Last = "2026-12-01T00:00:00Z",
        }).ToList();
        var chats = JsonSerializer.SerializeToUtf8Bytes(rows, BlipJson.Default.ListChatInfo);
        var transport = new FakeTransport { Respond = call =>
        {
            if (call.Args.Contains("avatar"))
            {
                photos.TryAdd(call.Args[^1], 0);
                return new BridgeResult(2, [], "");
            }
            byte[] json = call.Args.Contains("chats") ? chats : (call.Args.Contains("groups") || call.Args.Contains("thread"))
                ? "[]"u8.ToArray() : """{"chats":[]}"""u8.ToArray();
            return new BridgeResult(0, json, "");
        }};
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost" }, transport);
        var vm = new MainViewModel(session);
        var window = new MainWindow(vm) { Width = 800, Height = 540 };
        try
        {
            window.Show();
            vm.Start();
            await vm.ReloadAsync();
            Assert.Equal(rows.Count, vm.VisibleConversations.Count);
            window.UpdateLayout();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Shots.Pump();
            var list = window.FindControl<ListBox>("ConversationList")!;
            Assert.NotEmpty(list.GetRealizedContainers());
            await Shots.Settle(() => !photos.IsEmpty);
            Assert.InRange(photos.Count, 1, rows.Count / 2);
            var last = vm.VisibleConversations[^1];
            Assert.False(photos.ContainsKey(last.Id));
            list.ScrollIntoView(last);
            window.UpdateLayout();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Shots.Settle(() => photos.ContainsKey(last.Id));
            Assert.True(photos.ContainsKey(last.Id));
            Assert.InRange(photos.Count, 2, rows.Count - 1);
        }
        finally
        {
            await vm.StopAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Recent_history_is_preloaded_paged_on_demand_and_revalidated_after_a_change()
    {
        const string chat = "+15550100001";
        var transport = new FakeTransport();
        var calls = new List<int>();
        var body = "before";
        var reaction = "👍";
        int sidebarReads = 0;
        transport.Respond = call =>
        {
            byte[] json;
            if (call.Args.Contains("thread"))
            {
                int count = int.Parse(call.Args[call.Args.ToList().IndexOf(chat) + 1]);
                calls.Add(count);
                var messages = Enumerable.Range(1, 150).TakeLast(count).Select(id => new Message
                {
                    Id = id, Chat = chat, Text = body, Ts = DateTimeOffset.UnixEpoch.AddMinutes(id).ToString("o"),
                    Tapbacks = id == 149 ? [new Tapback { Emoji = reaction }] : null,
                }).ToList();
                json = JsonSerializer.SerializeToUtf8Bytes(messages, BlipJson.Default.ListMessage);
            }
            else if (call.Args.Contains("chats"))
            {
                if (call.Args.Contains("--hide-unknown")) Interlocked.Increment(ref sidebarReads);
                json = JsonSerializer.SerializeToUtf8Bytes(new List<ChatInfo> { new() { Id = chat, LastName = "Pat", Last = "2026-12-01T00:00:00Z", Messages = 150 } }, BlipJson.Default.ListChatInfo);
            }
            else if (call.Args.Contains("groups")) json = "[]"u8.ToArray();
            else if (call.Args.Contains("read-state")) json = """{"chats":[]}"""u8.ToArray();
            else json = """{"gui":true}"""u8.ToArray();
            return new BridgeResult(0, json, "");
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", LocalCache = false }, transport);
        var vm = new MainViewModel(session);
        transport.WatchLines.Writer.TryWrite("ready");
        vm.Start();
        await Shots.Settle(() => vm.VisibleConversations.Count == 1);
        await Shots.Settle(() => sidebarReads > 1, timeoutMs: 700);
        Assert.Equal(1, sidebarReads);
        Assert.Equal(new[] { 80 }, calls);
        var row = Assert.Single(vm.VisibleConversations);
        vm.Selected = row;
        Assert.Equal(32, vm.Messages.Count);
        await vm.LoadEarlierAsync();
        Assert.Equal(64, vm.Messages.Count);
        Assert.Equal(new[] { 80 }, calls);
        await vm.LoadEarlierAsync();
        Assert.Equal(96, vm.Messages.Count);
        Assert.Equal(new[] { 80, 160 }, calls);
        vm.Selected = null;
        vm.Selected = row;
        Assert.Equal(32, vm.Messages.Count);
        Assert.Equal(2, calls.Count);
        reaction = "❤️";
        await vm.ReloadAsync();
        Assert.Equal(reaction, vm.Messages[^2].Tapbacks);
        body = "after";
        await vm.ReloadAsync();
        Assert.Equal("after", vm.Messages[^1].Text);
        Assert.Equal(4, calls.Count);
        await vm.StopAsync();
    }
}
