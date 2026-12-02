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
}
