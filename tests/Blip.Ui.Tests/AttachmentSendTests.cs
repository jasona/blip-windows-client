using System.Text.Json;
using Avalonia.Headless.XUnit;
using Blip.Core.Config;
using Blip.Core.Protocol;
using Blip.Core.Tests;
using Blip.Core.Transport;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;
using SkiaSharp;

namespace Blip.Ui.Tests;

public class AttachmentSendTests
{
    private static byte[] TinyPng()
    {
        using var bmp = new SKBitmap(8, 8);
        bmp.Erase(SKColors.DodgerBlue);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static BridgeResult RespondSidebar(string[] chats, string last, int count, IReadOnlyList<string> args)
    {
        var json = args.Contains("chats")
            ? JsonSerializer.SerializeToUtf8Bytes(chats.Select(c => new ChatInfo
            {
                Id = c, LastName = "Pat", Messages = count, Last = last, LastText = "hi",
            }).ToList(), BlipJson.Default.ListChatInfo)
            : args.Contains("read-state")
                ? JsonSerializer.SerializeToUtf8Bytes(new ReadStateSnapshot(), BlipJson.Default.ReadStateSnapshot)
                : args.Contains("groups") ? "[]"u8.ToArray()
                : """{"gui":true}"""u8.ToArray();
        return new(0, json, "");
    }

    [AvaloniaFact]
    public async Task Sending_image_shows_local_preview_progress_and_hands_off_without_flicker()
    {
        const string chat = "+12025550301";
        var dir = Directory.CreateTempSubdirectory("blip-send-img-");
        var pngPath = Path.Combine(dir.FullName, "photo.png");
        File.WriteAllBytes(pngPath, TinyPng());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var landed = false;
        var attachmentFetches = 0;
        var initialMsg = new Message { Id = 1, Chat = chat, Ts = "2026-01-01T00:00:00Z", Text = "hi" };
        var transport = new FakeTransport
        {
            RespondToQueryAsync = (call, _) =>
            {
                if (call.Args.Contains("thread"))
                {
                    var rows = new List<Message> { initialMsg };
                    if (landed)
                    {
                        rows.Add(new Message
                        {
                            Id = 10,
                            Guid = "g-10",
                            Chat = chat,
                            Ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                            FromMe = true,
                            Text = "￼look at this",
                            Attachments = [new AttachmentMeta { Id = "99", Name = "photo.png", Mime = "image/png", Bytes = 128 }],
                        });
                    }
                    return Task.FromResult(new BridgeResult(0, JsonSerializer.SerializeToUtf8Bytes(rows, BlipJson.Default.ListMessage), ""));
                }
                return Task.FromResult(RespondSidebar([chat], "2026-01-01T00:00:00Z", landed ? 2 : 1, call.Args));
            },
            RespondToRunAsync = async (call, ct) =>
            {
                if (call.Tool == BridgeTool.ImsgSend)
                {
                    await gate.Task.WaitAsync(ct);
                    return new(0, [], "");
                }
                return new(0, [], "");
            },
            RespondToStreamAsync = (_, _) =>
            {
                Interlocked.Increment(ref attachmentFetches);
                return Task.FromResult(new BridgeResult(1, [], ""));
            },
        };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost", PushRead = false }, transport);
        var vm = new MainViewModel(session);
        try
        {
            await vm.ReloadAsync();
            vm.Selected = vm.Conversations.Single(c => c.Id == chat);
            await Shots.Settle(() => vm.Messages.Count == 1 && !vm.IsLoadingThread);

            vm.AddFiles([pngPath]);
            vm.ComposerText = "look at this";
            var sendTask = vm.SendCommand.ExecuteAsync(null);

            await Shots.Settle(() => vm.IsSendingAttachments
                && vm.Messages.Any(m => m.Pending && m.Attachments.FirstOrDefault()?.Image is not null));

            Assert.True(vm.IsSendingAttachments);
            Assert.True(vm.ShowThreadProgress);
            var pending = Assert.Single(vm.Messages, m => m.Pending);
            Assert.Equal("Sending photo…", pending.SendStatus);
            Assert.Equal("look at this", pending.Text);
            var att = Assert.Single(pending.Attachments);
            Assert.True(att.IsImage);
            Assert.True(att.IsPending);
            Assert.NotNull(att.Image);

            vm.ViewImageCommand.Execute(att);
            Assert.False(vm.IsViewing);

            await vm.ReloadAsync();
            Assert.Contains(vm.Messages, m => m.Pending);

            landed = true;
            gate.SetResult();
            await sendTask;
            await Shots.Settle(() => !vm.IsSendingAttachments && vm.Messages.Any(m => !m.Pending && m.Model.Id == 10));

            Assert.False(vm.IsSendingAttachments);
            Assert.False(vm.ShowThreadProgress);
            Assert.DoesNotContain(vm.Messages, m => m.Pending);
            var msg = Assert.Single(vm.Messages, m => m.Model.Id == 10);
            Assert.NotNull(Assert.Single(msg.Attachments).Image);
            Assert.Equal(0, attachmentFetches);
        }
        finally
        {
            gate.TrySetResult();
            await vm.StopAsync();
            dir.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task Sending_multiple_files_shows_all_immediately_and_updates_status_as_each_uploads()
    {
        const string chat = "+12025550302";
        var dir = Directory.CreateTempSubdirectory("blip-send-multi-");
        var pdfPath = Path.Combine(dir.FullName, "doc.pdf");
        var pngPath = Path.Combine(dir.FullName, "pic.png");
        File.WriteAllBytes(pdfPath, [1, 2, 3, 4]);
        File.WriteAllBytes(pngPath, TinyPng());

        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;
        var transport = new FakeTransport
        {
            RespondToQueryAsync = (call, _) =>
            {
                if (call.Args.Contains("thread"))
                    return Task.FromResult(new BridgeResult(0, "[]"u8.ToArray(), ""));
                return Task.FromResult(RespondSidebar([chat], "2026-01-01T00:00:00Z", 1, call.Args));
            },
            RespondToRunAsync = async (call, ct) =>
            {
                if (call.Tool == BridgeTool.ImsgSend)
                {
                    var n = Interlocked.Increment(ref sendCount);
                    if (n == 1)
                    {
                        await gate1.Task.WaitAsync(ct);
                        return new(0, [], "");
                    }
                    await gate2.Task.WaitAsync(ct);
                    return new(BridgeExit.TempFail, [], "Messages busy");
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

            vm.AddFiles([pdfPath, pngPath]);
            var sendTask = vm.SendCommand.ExecuteAsync(null);

            await Shots.Settle(() => vm.Messages.Count(m => m.Pending) == 2 && vm.IsSendingAttachments);
            var first = vm.Messages[0];
            var second = vm.Messages[1];
            Assert.Equal("Sending file…", first.SendStatus);
            Assert.Equal("Waiting to send…", second.SendStatus);
            Assert.True(first.Attachments[0].IsChip);
            Assert.True(first.Attachments[0].IsPending);
            Assert.True(second.Attachments[0].IsImage);
            Assert.True(second.Attachments[0].IsPending);

            gate1.SetResult();
            await Shots.Settle(() => !first.Pending && second.SendStatus == "Sending photo…");
            Assert.Equal("", first.SendStatus);
            Assert.False(first.Attachments[0].IsPending);
            Assert.True(vm.IsSendingAttachments);

            gate2.SetResult();
            await sendTask;
            await Shots.Settle(() => !second.Pending && !vm.IsSendingAttachments);
            Assert.Equal("", second.SendStatus);
            Assert.False(second.Attachments[0].IsPending);
            Assert.True(second.HasFailure);
            Assert.Contains("Messages busy", second.Failure);
        }
        finally
        {
            gate1.TrySetResult();
            gate2.TrySetResult();
            await vm.StopAsync();
            dir.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task Pending_attachment_survives_switching_conversations_while_uploading()
    {
        const string chat1 = "+12025550303", chat2 = "+12025550304";
        var dir = Directory.CreateTempSubdirectory("blip-send-switch-");
        var pdfPath = Path.Combine(dir.FullName, "notes.pdf");
        File.WriteAllBytes(pdfPath, [1, 2, 3, 4]);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var transport = new FakeTransport
        {
            RespondToQueryAsync = (call, _) =>
            {
                if (call.Args.Contains("thread"))
                    return Task.FromResult(new BridgeResult(0, "[]"u8.ToArray(), ""));
                return Task.FromResult(RespondSidebar([chat1, chat2], "2026-01-01T00:00:00Z", 1, call.Args));
            },
            RespondToRunAsync = async (call, ct) =>
            {
                if (call.Tool == BridgeTool.ImsgSend)
                {
                    await gate.Task.WaitAsync(ct);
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

            vm.AddFiles([pdfPath]);
            var sendTask = vm.SendCommand.ExecuteAsync(null);
            await Shots.Settle(() => vm.IsSendingAttachments && vm.Messages.Count == 1);

            vm.Selected = vm.Conversations.Single(c => c.Id == chat2);
            await Shots.Settle(() => !vm.IsLoadingThread);
            Assert.Empty(vm.Messages);

            vm.Selected = vm.Conversations.Single(c => c.Id == chat1);
            await Shots.Settle(() => !vm.IsLoadingThread && vm.Messages.Count == 1);
            var restored = Assert.Single(vm.Messages);
            Assert.True(restored.Pending);
            Assert.Equal("Sending file…", restored.SendStatus);
            Assert.Equal("notes.pdf", restored.Attachments[0].Name);

            gate.SetResult();
            await sendTask;
        }
        finally
        {
            gate.TrySetResult();
            await vm.StopAsync();
            dir.Delete(true);
        }
    }
}
