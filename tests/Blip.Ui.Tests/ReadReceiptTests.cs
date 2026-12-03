using System.Text.Json;
using Avalonia.Headless.XUnit;
using Blip.Core.Config;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Tests;
using Blip.Core.Transport;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;

namespace Blip.Ui.Tests;

public class ReadReceiptTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_visible_inbound_message_syncs_and_duplicate_refreshes_coalesce(bool enabled)
    {
        const string chat = "+12025550244";
        const string first = "2026-01-01T01:00:00Z", second = "2026-01-01T02:00:00Z";
        var incoming = new Message { Chat = chat, Id = 1, Ts = first, Read = false };
        var outgoing = new Message { Chat = chat, Id = 3, Ts = "2026-01-01T03:00:00Z", FromMe = true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            Respond = c => c.Args.Contains("thread")
                ? new(0, JsonSerializer.SerializeToUtf8Bytes(new List<Message> { incoming, outgoing }, BlipJson.Default.ListMessage), "")
                : new(0, "[]"u8.ToArray(), ""),
            RespondToRunAsync = async (c, ct) =>
            {
                await release.Task.WaitAsync(ct);
                return c.Args.Contains(second) ? new(77, [], "Accessibility required") : new(0, [], "");
            }
        };
        await using var session = new BlipSession(new BridgeConfig { PushRead = enabled }, transport);
        var vm = new MainViewModel(session);
        var active = false;
        var atEnd = true;
        vm.IsWindowActive = () => active;
        vm.IsThreadEndVisible = () => atEnd;
        static ConversationViewModel Chat(string id) => new(new Conversation { Id = id, Title = "Pat", LastTime = DateTimeOffset.UtcNow, Unread = 1 });
        var reads = () => transport.Calls.Where(c => c.Tool == BridgeTool.ImsgRead).ToArray();
        try
        {
            vm.Selected = Chat(chat);
            Assert.Equal(2, vm.Messages.Count);
            Assert.Empty(reads());
            active = true;
            atEnd = false;
            vm.ObserveVisibleThread();
            Assert.Empty(reads());
            atEnd = true;
            vm.ObserveVisibleThread();
            vm.ObserveVisibleThread();
            Assert.True(vm.Selected.LocallySeen);
            if (!enabled) { Assert.Empty(reads()); return; }
            Assert.Equal(new[] { "--chat", chat, "--through", first }, Assert.Single(reads()).Args);
            // Simulate a later read while the first Mac selection is still running.
            vm.Selected = null;
            vm.Selected = Chat("+12025550245");
            Assert.Single(reads());
            vm.Selected = null;
            incoming = incoming with { Ts = second, Id = 2 };
            // A different chat avoids reopening the previously cached first thread.
            const string lastChat = "+12025550246";
            incoming = incoming with { Chat = lastChat };
            outgoing = outgoing with { Chat = lastChat };
            vm.Selected = Chat(lastChat);
            release.SetResult();
            await Shots.Settle(() => vm.HasBanner);
            Assert.Contains("Accessibility", vm.Banner);
            Assert.Equal(new[] { "--chat", lastChat, "--through", second }, reads()[1].Args);
            vm.ObserveVisibleThread();
            Assert.Equal(2, reads().Length);
        }
        finally { release.TrySetResult(); await vm.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task Stale_cached_thread_waits_for_live_reload_before_marking_read()
    {
        const string chat = "+12025550291";
        const string first = "2026-01-01T01:00:00Z", second = "2026-01-01T02:00:00Z";
        var firstMsg = new Message { Chat = chat, Id = 1, Ts = first, Read = true, Text = "one" };
        var secondMsg = new Message { Chat = chat, Id = 2, Ts = second, Read = false, Text = "two" };
        var unread = 0;
        var last = first;
        var count = 1;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            RespondToQueryAsync = async (c, ct) =>
            {
                if (c.Args.Contains("thread"))
                {
                    if (unread == 0)
                        return new(0, JsonSerializer.SerializeToUtf8Bytes(new List<Message> { firstMsg }, BlipJson.Default.ListMessage), "");
                    await gate.Task.WaitAsync(ct);
                    return new(0, JsonSerializer.SerializeToUtf8Bytes(new List<Message> { firstMsg, secondMsg }, BlipJson.Default.ListMessage), "");
                }
                return SidebarResponse(chat, last, count, unread, c.Args);
            },
            Respond = _ => new(0, [], ""),
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = true }, transport);
        var vm = new MainViewModel(session);
        vm.IsWindowActive = () => true;
        vm.IsThreadEndVisible = () => true;
        var reads = () => transport.Calls.Where(c => c.Tool == BridgeTool.ImsgRead).ToArray();
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => vm.Messages.Count == 1 && !vm.IsLoadingThread);
            Assert.Empty(reads());
            vm.Selected = null;

            unread = 1;
            last = second;
            count = 2;
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);

            Assert.Single(vm.Messages);
            vm.ObserveVisibleThread();
            Assert.False(vm.Selected.LocallySeen);
            Assert.Empty(reads());

            gate.SetResult();
            await Shots.Settle(() => reads().Length == 1 && vm.Messages.Count == 2 && !vm.IsLoadingThread);
            Assert.True(vm.Selected.LocallySeen);
            Assert.False(vm.HasBanner);
            Assert.Equal(new[] { "--chat", chat, "--through", second }, Assert.Single(reads()).Args);
        }
        finally { gate.TrySetResult(); await vm.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task Newer_inbound_rejection_refreshes_and_retries_without_banner()
    {
        const string chat = "+12025550292";
        const string first = "2026-01-01T01:00:00Z", second = "2026-01-01T02:00:00Z";
        var firstMsg = new Message { Chat = chat, Id = 1, Ts = first, Read = false, Text = "one" };
        var secondMsg = new Message { Chat = chat, Id = 2, Ts = second, Read = false, Text = "two" };
        var hasSecond = false;
        var transport = new FakeTransport
        {
            Respond = c =>
            {
                if (c.Tool == BridgeTool.ImsgRead)
                {
                    if (c.Args.Contains(first))
                    {
                        hasSecond = true;
                        return new(BridgeExit.TempFail, [], "imsg-read: newer inbound arrived; leaving it unread");
                    }
                    return new(0, [], "");
                }
                if (c.Args.Contains("thread"))
                {
                    var rows = hasSecond ? new List<Message> { firstMsg, secondMsg } : new List<Message> { firstMsg };
                    return new(0, JsonSerializer.SerializeToUtf8Bytes(rows, BlipJson.Default.ListMessage), "");
                }
                return SidebarResponse(chat, hasSecond ? second : first, hasSecond ? 2 : 1, 1, c.Args);
            }
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = true }, transport);
        var vm = new MainViewModel(session);
        vm.IsWindowActive = () => true;
        vm.IsThreadEndVisible = () => true;
        var reads = () => transport.Calls.Where(c => c.Tool == BridgeTool.ImsgRead).ToArray();
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => reads().Length == 2 && vm.Messages.Count == 2);
            Assert.False(vm.HasBanner);
            Assert.Equal(new[] { "--chat", chat, "--through", first }, reads()[0].Args);
            Assert.Equal(new[] { "--chat", chat, "--through", second }, reads()[1].Args);
        }
        finally { await vm.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task Newer_inbound_rejection_does_not_loop_when_thread_unchanged()
    {
        const string chat = "+12025550293";
        const string first = "2026-01-01T01:00:00Z";
        var firstMsg = new Message { Chat = chat, Id = 1, Ts = first, Read = false, Text = "one" };
        var chatQueries = 0;
        var transport = new FakeTransport
        {
            Respond = c =>
            {
                if (c.Tool == BridgeTool.ImsgRead)
                    return new(BridgeExit.TempFail, [], "imsg-read: newer inbound arrived; leaving it unread");
                if (c.Args.Contains("thread"))
                    return new(0, JsonSerializer.SerializeToUtf8Bytes(new List<Message> { firstMsg }, BlipJson.Default.ListMessage), "");
                if (c.Args.Contains("chats")) chatQueries++;
                return SidebarResponse(chat, first, 1, 1, c.Args);
            }
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = true }, transport);
        var vm = new MainViewModel(session);
        vm.IsWindowActive = () => true;
        vm.IsThreadEndVisible = () => true;
        var reads = () => transport.Calls.Where(c => c.Tool == BridgeTool.ImsgRead).ToArray();
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => reads().Length == 1 && chatQueries >= 2);
            await Task.Delay(50);
            Shots.Pump();
            Assert.False(vm.HasBanner);
            Assert.Single(reads());
        }
        finally { await vm.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task Successful_read_sync_clears_previous_read_sync_banner()
    {
        const string chat = "+12025550294";
        const string first = "2026-01-01T01:00:00Z", second = "2026-01-01T02:00:00Z";
        var firstMsg = new Message { Chat = chat, Id = 1, Ts = first, Read = false, Text = "one" };
        var secondMsg = new Message { Chat = chat, Id = 2, Ts = second, Read = false, Text = "two" };
        var hasSecond = false;
        var transport = new FakeTransport
        {
            Respond = c =>
            {
                if (c.Tool == BridgeTool.ImsgRead)
                    return c.Args.Contains(first)
                        ? new(BridgeExit.TempFail, [], "Messages busy")
                        : new(0, [], "");
                if (c.Args.Contains("thread"))
                {
                    var rows = hasSecond ? new List<Message> { firstMsg, secondMsg } : new List<Message> { firstMsg };
                    return new(0, JsonSerializer.SerializeToUtf8Bytes(rows, BlipJson.Default.ListMessage), "");
                }
                return SidebarResponse(chat, hasSecond ? second : first, hasSecond ? 2 : 1, 1, c.Args);
            }
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = true }, transport);
        var vm = new MainViewModel(session);
        vm.IsWindowActive = () => true;
        vm.IsThreadEndVisible = () => true;
        var reads = () => transport.Calls.Where(c => c.Tool == BridgeTool.ImsgRead).ToArray();
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => vm.HasBanner);
            Assert.Equal("Couldn't mark this conversation read on the Mac. Messages busy", vm.Banner);

            hasSecond = true;
            await vm.ReloadAsync();
            await Shots.Settle(() => reads().Length == 2 && !vm.HasBanner);
            Assert.Equal("", vm.Banner);
        }
        finally { await vm.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task Locked_mac_pauses_read_sync_shows_banner_once_and_resumes_after_cooldown()
    {
        string[] chats = ["+12025550295", "+12025550296", "+12025550297"];
        const string ts = "2026-01-01T01:00:00Z";
        const string lockStderr = "imsg-read: the Mac's screen is locked, so System Events can reach no window; unlock it, or set System Settings → Lock Screen → Start Screen Saver when inactive to Never (README, Keeping the Mac awake)";
        var locked = true;
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var transport = new FakeTransport
        {
            Respond = c =>
            {
                if (c.Tool == BridgeTool.ImsgRead)
                    return locked ? new(BridgeExit.TempFail, [], lockStderr) : new(0, [], "");
                if (c.Args.Contains("thread"))
                {
                    var chat = c.Args[c.Args.ToList().IndexOf("--chat") + 1];
                    return new(0, JsonSerializer.SerializeToUtf8Bytes(new List<Message>
                    {
                        new() { Chat = chat, Id = 1, Ts = ts, Read = false, Text = "hello" },
                    }, BlipJson.Default.ListMessage), "");
                }
                return MultiSidebarResponse(chats, ts, unread: 1, c.Args);
            }
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = true }, transport);
        var vm = new MainViewModel(session)
        {
            IsWindowActive = () => true,
            IsThreadEndVisible = () => true,
            UtcNow = () => now,
        };
        var reads = () => transport.Calls.Where(c => c.Tool == BridgeTool.ImsgRead).ToArray();
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chats[0]);
            await Shots.Settle(() => vm.HasBanner && reads().Length == 1);
            Assert.True(vm.Selected.LocallySeen);
            Assert.Equal("Your Mac is locked, so reads are saved here only. Read syncing will resume once your Mac is unlocked.", vm.Banner);
            Assert.DoesNotContain("imsg-read:", vm.Banner);
            Assert.DoesNotContain("README", vm.Banner);
            Assert.DoesNotContain("→", vm.Banner);

            vm.DismissBannerCommand.Execute(null);
            Assert.False(vm.HasBanner);

            vm.Selected = vm.Conversations.Single(c => c.Id == chats[1]);
            await Shots.Settle(() => vm.Messages.Count == 1 && !vm.IsLoadingThread && vm.Selected.LocallySeen);
            Assert.Single(reads());
            Assert.False(vm.HasBanner);

            now = now.AddSeconds(91);
            vm.Selected = vm.Conversations.Single(c => c.Id == chats[2]);
            await Shots.Settle(() => reads().Length == 2 && vm.Messages.Count == 1 && !vm.IsLoadingThread);
            Assert.True(vm.Selected.LocallySeen);
            Assert.False(vm.HasBanner);

            locked = false;
            now = now.AddSeconds(91);
            vm.ObserveVisibleThread();
            await Shots.Settle(() => reads().Length == 3);
            Assert.False(vm.HasBanner);
            Assert.Equal(new[] { "--chat", chats[2], "--through", ts }, reads()[2].Args);
        }
        finally { await vm.StopAsync(); }
    }

    [AvaloniaFact]
    public async Task Refresh_probes_locked_mac_and_clears_banner_when_unlocked()
    {
        const string chat = "+12025550298";
        const string ts = "2026-01-01T01:00:00Z";
        const string lockStderr = "imsg-read: the Mac's screen is locked, so System Events can reach no window; unlock it, or set System Settings → Lock Screen → Start Screen Saver when inactive to Never (README, Keeping the Mac awake)";
        var locked = true;
        var transport = new FakeTransport
        {
            Respond = c =>
            {
                if (c.Tool == BridgeTool.ImsgRead)
                    return locked ? new(BridgeExit.TempFail, [], lockStderr) : new(0, [], "");
                if (c.Args.Contains("thread"))
                {
                    return new(0, JsonSerializer.SerializeToUtf8Bytes(new List<Message>
                    {
                        new() { Chat = chat, Id = 1, Ts = ts, Read = false, Text = "hello" },
                    }, BlipJson.Default.ListMessage), "");
                }
                return SidebarResponse(chat, ts, 1, 1, c.Args);
            }
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = true }, transport);
        var vm = new MainViewModel(session)
        {
            IsWindowActive = () => true,
            IsThreadEndVisible = () => true,
        };
        var reads = () => transport.Calls.Where(c => c.Tool == BridgeTool.ImsgRead).ToArray();
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => vm.HasBanner && reads().Length == 1);
            Assert.Equal("Your Mac is locked, so reads are saved here only. Read syncing will resume once your Mac is unlocked.", vm.Banner);

            locked = false;
            await vm.RefreshCommand.ExecuteAsync(null);
            await Shots.Settle(() => reads().Length == 2 && !vm.HasBanner);
            Assert.Equal("", vm.Banner);
        }
        finally { await vm.StopAsync(); }
    }

    private static BridgeResult SidebarResponse(string chat, string last, int messages, int unread, IReadOnlyList<string> args) =>
        MultiSidebarResponse([chat], last, unread, args, messages);

    private static BridgeResult MultiSidebarResponse(string[] chats, string last, int unread, IReadOnlyList<string> args, int messages = 1)
    {
        var json = args.Contains("chats")
            ? JsonSerializer.SerializeToUtf8Bytes(chats.Select(chat => new ChatInfo
            {
                Id = chat, LastName = "Pat", Messages = messages, Last = last, LastText = "hi",
            }).ToList(), BlipJson.Default.ListChatInfo)
            : args.Contains("read-state")
                ? JsonSerializer.SerializeToUtf8Bytes(new ReadStateSnapshot
                {
                    Chats = chats.Select(chat => new ChatReadState { Chat = chat, Unread = unread }).ToList(),
                }, BlipJson.Default.ReadStateSnapshot)
                : args.Contains("groups") ? "[]"u8.ToArray()
                : """{"gui":true}"""u8.ToArray();
        return new(0, json, "");
    }
}
