using System.Text;
using Avalonia.Headless.XUnit;
using Blip.Core.Config;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Tests;
using Blip.Core.Transport;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;

namespace Blip.Ui.Tests;

public class ThreadedReplyTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reply_command_targets_the_chosen_message_or_explains_missing_bridge_support(bool supported)
    {
        var transport = new FakeTransport { Respond = call => call.Tool == BridgeTool.ImsgReply
            ? (supported ? new(0, [], "") : new(64, [], "blip-dispatch: 'imsg-reply' is not a Blip tool"))
            : new(0, "[]"u8.ToArray(), "") };
        await using var session = new BlipSession(new BridgeConfig(), transport);
        var vm = new MainViewModel(session);
        try
        {
            vm.Selected = new ConversationViewModel(new Conversation { Id = "+15550100011", Title = "Pat" });
            var target = new MessageViewModel(new Message { Guid = "original-guid", Text = "Lunch?" }, session, false) { Owner = vm };
            vm.Messages.Add(target);
            vm.ComposerText = "Sounds good";
            Assert.True(target.RepliesEnabled);
            await target.ReplyCommand.ExecuteAsync(null);
            Assert.Equal("Sounds good", vm.ComposerText);
            if (supported)
            {
                Assert.Same(target, vm.ReplyTarget);
                await vm.SendCommand.ExecuteAsync(null);
                var sent = Assert.Single(transport.Calls, c => c.Args.Contains("--yes"));
                Assert.Equal(BridgeTool.ImsgReply, sent.Tool);
                Assert.Equal(new[] { "--guid", "original-guid", "--yes", "--text-stdin" }, sent.Args);
                Assert.Equal("Sounds good", Encoding.UTF8.GetString(sent.Stdin));
            }
            else
            {
                Assert.Null(vm.ReplyTarget);
                Assert.Contains("Mac bridge", vm.Banner);
                Assert.DoesNotContain(transport.Calls, c => c.Args.Contains("--yes"));
            }
        }
        finally { await vm.StopAsync(); }
    }
}
