using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Blip.Core.Config;
using Blip.Core.Protocol;
using Blip.Core.Tests;
using Blip.Core.Transport;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;

namespace Blip.Ui.Tests;

public class SendQueueTests
{
    private static BridgeResult Sidebar(string[] chats, IReadOnlyList<string> args)
    {
        var json = args.Contains("chats")
            ? JsonSerializer.SerializeToUtf8Bytes(chats.Select(c => new ChatInfo
            {
                Id = c, LastName = "Pat", Messages = 1, Last = "2026-01-01T00:00:00Z", LastText = "hi",
            }).ToList(), BlipJson.Default.ListChatInfo)
            : args.Contains("read-state")
                ? JsonSerializer.SerializeToUtf8Bytes(new ReadStateSnapshot(), BlipJson.Default.ReadStateSnapshot)
                : args.Contains("groups") ? "[]"u8.ToArray()
                : """{"gui":true}"""u8.ToArray();
        return new(0, json, "");
    }

    [AvaloniaFact]
    public async Task Multiple_texts_queue_up_immediately_and_send_strictly_in_order()
    {
        const string chat = "+12025550401";
        TaskCompletionSource[] gates =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
        ];
        var sentTexts = new List<string>();
        var inFlight = 0;
        var maxInFlight = 0;
        int SentCount() { lock (sentTexts) return sentTexts.Count; }
        var transport = new FakeTransport
        {
            RespondToQueryAsync = (call, _) =>
            {
                if (call.Args.Contains("thread"))
                    return Task.FromResult(new BridgeResult(0, "[]"u8.ToArray(), ""));
                return Task.FromResult(Sidebar([chat], call.Args));
            },
            RespondToRunAsync = async (call, ct) =>
            {
                if (call.Tool == BridgeTool.ImsgSend)
                {
                    var current = Interlocked.Increment(ref inFlight);
                    maxInFlight = Math.Max(maxInFlight, current);
                    int idx;
                    lock (sentTexts)
                    {
                        idx = sentTexts.Count;
                        sentTexts.Add(Encoding.UTF8.GetString(call.Stdin));
                    }
                    try { await gates[idx].Task.WaitAsync(ct); }
                    finally { Interlocked.Decrement(ref inFlight); }
                    return new(0, [], "");
                }
                return new(0, [], "");
            },
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = false }, transport);
        var vm = new MainViewModel(session);
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => !vm.IsLoadingThread);

            vm.ComposerText = "first";
            var t1 = vm.SendCommand.ExecuteAsync(null);
            Assert.Equal("", vm.ComposerText);
            Assert.True(vm.SendCommand.CanExecute(null));
            Assert.True(vm.IsSending);
            Assert.True(vm.ShowThreadProgress);

            vm.ComposerText = "second";
            var t2 = vm.SendCommand.ExecuteAsync(null);
            Assert.Equal("", vm.ComposerText);

            vm.ComposerText = "third";
            var t3 = vm.SendCommand.ExecuteAsync(null);
            Assert.Equal("", vm.ComposerText);

            await Shots.Settle(() => SentCount() == 1);
            Assert.Equal(3, vm.Messages.Count);
            Assert.Equal("Sending…", vm.Messages[0].SendStatus);
            Assert.Equal("Waiting to send…", vm.Messages[1].SendStatus);
            Assert.Equal("Waiting to send…", vm.Messages[2].SendStatus);
            Assert.Equal(1, inFlight);

            gates[0].SetResult();
            await t1;
            await Shots.Settle(() => SentCount() == 2 && vm.Messages[1].SendStatus == "Sending…");
            Assert.False(vm.Messages[0].Pending);
            Assert.Equal("", vm.Messages[0].SendStatus);
            Assert.Equal("Waiting to send…", vm.Messages[2].SendStatus);
            Assert.Equal(1, maxInFlight);

            gates[1].SetResult();
            await t2;
            await Shots.Settle(() => SentCount() == 3 && vm.Messages[2].SendStatus == "Sending…");

            gates[2].SetResult();
            await t3;
            await Shots.Settle(() => !vm.IsSending && !vm.ShowThreadProgress);

            Assert.Equal(["first", "second", "third"], sentTexts);
            Assert.Equal(1, maxInFlight);
            Assert.All(vm.Messages, m =>
            {
                Assert.False(m.Pending);
                Assert.Equal("", m.SendStatus);
            });
        }
        finally
        {
            foreach (var g in gates) g.TrySetResult();
            await vm.StopAsync();
        }
    }

    [AvaloniaFact]
    public async Task Failure_in_earlier_queued_message_does_not_block_later_messages()
    {
        const string chat = "+12025550402";
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentTexts = new List<string>();
        var transport = new FakeTransport
        {
            RespondToQueryAsync = (call, _) =>
            {
                if (call.Args.Contains("thread"))
                    return Task.FromResult(new BridgeResult(0, "[]"u8.ToArray(), ""));
                return Task.FromResult(Sidebar([chat], call.Args));
            },
            RespondToRunAsync = async (call, ct) =>
            {
                if (call.Tool == BridgeTool.ImsgSend)
                {
                    int idx;
                    lock (sentTexts)
                    {
                        idx = sentTexts.Count;
                        sentTexts.Add(Encoding.UTF8.GetString(call.Stdin));
                    }
                    if (idx == 0)
                    {
                        await gate1.Task.WaitAsync(ct);
                        return new(BridgeExit.TempFail, [], "Messages busy");
                    }
                    await gate2.Task.WaitAsync(ct);
                    return new(0, [], "");
                }
                return new(0, [], "");
            },
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = false }, transport);
        var vm = new MainViewModel(session);
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => !vm.IsLoadingThread);

            vm.ComposerText = "first";
            var t1 = vm.SendCommand.ExecuteAsync(null);
            vm.ComposerText = "second";
            var t2 = vm.SendCommand.ExecuteAsync(null);

            await Shots.Settle(() => { lock (sentTexts) return sentTexts.Count == 1; });
            gate1.SetResult();
            await t1;

            await Shots.Settle(() => { lock (sentTexts) return sentTexts.Count == 2; });
            Assert.True(vm.Messages[0].HasFailure);
            Assert.Contains("Messages busy", vm.Messages[0].Failure);
            Assert.True(vm.IsSending);

            gate2.SetResult();
            await t2;
            await Shots.Settle(() => !vm.IsSending);
            Assert.False(vm.Messages[1].Pending);
            Assert.False(vm.Messages[1].HasFailure);
            Assert.Equal(["first", "second"], sentTexts);
        }
        finally
        {
            gate1.TrySetResult();
            gate2.TrySetResult();
            await vm.StopAsync();
        }
    }

    [AvaloniaFact]
    public async Task Duplicate_queued_texts_do_not_disappear_when_first_lands()
    {
        const string chat = "+12025550403";
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var landedCount = 0;
        var transport = new FakeTransport
        {
            RespondToQueryAsync = (call, _) =>
            {
                if (call.Args.Contains("thread"))
                {
                    var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
                    var rows = Enumerable.Range(0, landedCount).Select(i => new Message
                    {
                        Id = 10 + i,
                        Guid = $"g-{10 + i}",
                        Chat = chat,
                        Ts = now,
                        FromMe = true,
                        Text = "ok",
                    }).ToList();
                    return Task.FromResult(new BridgeResult(0, JsonSerializer.SerializeToUtf8Bytes(rows, BlipJson.Default.ListMessage), ""));
                }
                return Task.FromResult(Sidebar([chat], call.Args));
            },
            RespondToRunAsync = async (call, ct) =>
            {
                if (call.Tool == BridgeTool.ImsgSend)
                {
                    var n = Interlocked.Increment(ref sendCount);
                    if (n == 1) await gate1.Task.WaitAsync(ct);
                    else await gate2.Task.WaitAsync(ct);
                    return new(0, [], "");
                }
                return new(0, [], "");
            },
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = false }, transport);
        var vm = new MainViewModel(session);
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => !vm.IsLoadingThread);

            vm.ComposerText = "ok";
            var t1 = vm.SendCommand.ExecuteAsync(null);
            vm.ComposerText = "ok";
            var t2 = vm.SendCommand.ExecuteAsync(null);

            await Shots.Settle(() => sendCount == 1);
            landedCount = 1;
            gate1.SetResult();
            await t1;

            await Shots.Settle(() => sendCount == 2);
            await vm.ReloadAsync();
            await vm.ReloadAsync();

            Assert.Equal(2, vm.Messages.Count);
            Assert.Single(vm.Messages, m => !m.Pending && m.Model.Id == 10);
            var secondPending = Assert.Single(vm.Messages, m => m.Pending);
            Assert.Equal("Sending…", secondPending.SendStatus);

            landedCount = 2;
            gate2.SetResult();
            await t2;
            await Shots.Settle(() => vm.Messages.Count == 2 && vm.Messages.All(m => !m.Pending));
            Assert.Equal([10L, 11L], vm.Messages.Select(m => m.Model.Id).ToArray());
        }
        finally
        {
            gate1.TrySetResult();
            gate2.TrySetResult();
            await vm.StopAsync();
        }
    }

    [AvaloniaFact]
    public async Task Queued_sends_preserve_conversation_when_switching_chats()
    {
        const string chat1 = "+12025550404", chat2 = "+12025550405";
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<(string To, string Text)>();
        var transport = new FakeTransport
        {
            RespondToQueryAsync = (call, _) =>
            {
                if (call.Args.Contains("thread"))
                    return Task.FromResult(new BridgeResult(0, "[]"u8.ToArray(), ""));
                return Task.FromResult(Sidebar([chat1, chat2], call.Args));
            },
            RespondToRunAsync = async (call, ct) =>
            {
                if (call.Tool == BridgeTool.ImsgSend)
                {
                    var to = call.Args[call.Args.ToList().IndexOf("--to") + 1];
                    var body = Encoding.UTF8.GetString(call.Stdin);
                    int idx;
                    lock (sent)
                    {
                        idx = sent.Count;
                        sent.Add((to, body));
                    }
                    if (idx == 0) await gate1.Task.WaitAsync(ct);
                    else await gate2.Task.WaitAsync(ct);
                    return new(0, [], "");
                }
                return new(0, [], "");
            },
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = false }, transport);
        var vm = new MainViewModel(session);
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat1);
            await Shots.Settle(() => !vm.IsLoadingThread);

            vm.ComposerText = "for chat 1";
            var t1 = vm.SendCommand.ExecuteAsync(null);
            await Shots.Settle(() => { lock (sent) return sent.Count == 1; });

            vm.Selected = vm.Conversations.Single(c => c.Id == chat2);
            await Shots.Settle(() => !vm.IsLoadingThread);

            vm.ComposerText = "for chat 2";
            var t2 = vm.SendCommand.ExecuteAsync(null);

            gate1.SetResult();
            await t1;
            await Shots.Settle(() => { lock (sent) return sent.Count == 2; });
            gate2.SetResult();
            await t2;
            await Shots.Settle(() => !vm.IsSending);

            Assert.Equal([(chat1, "for chat 1"), (chat2, "for chat 2")], sent);
        }
        finally
        {
            gate1.TrySetResult();
            gate2.TrySetResult();
            await vm.StopAsync();
        }
    }
}
