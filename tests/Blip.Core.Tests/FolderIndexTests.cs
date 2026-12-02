using Blip.Core.Config;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Transport;

namespace Blip.Core.Tests;

public class FolderIndexTests
{
    private static readonly SidebarData Inbox = new([], new ReadStateSnapshot(), []);

    [Fact]
    public async Task Overlapping_filter_opens_share_inflight_reads()
    {
        var slow = new TaskCompletionSource<List<ChatInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int regular = 0, all = 0, read = 0;
        var index = new FolderIndex(Inbox, () => { regular++; return slow.Task; },
            () => { all++; return Task.FromResult(new List<ChatInfo>()); },
            () => { read++; return Task.FromResult(Inbox.ReadState); });

        var first = index.LoadAsync(ConversationFolder.Promotions);
        var second = index.LoadAsync(ConversationFolder.UnknownSenders);
        Assert.Equal(0, all);
        var spam = index.LoadAsync(ConversationFolder.Spam);
        Assert.Equal((1, 1, 1), (regular, all, read));
        slow.SetResult([]);
        await Task.WhenAll(first, second, spam);
        Assert.Same(first.Result, await index.LoadAsync(ConversationFolder.Transactions));
        Assert.Equal((1, 1, 1), (regular, all, read));
    }

    [Fact]
    public async Task A_failed_scope_retries_without_refetching_successful_scopes()
    {
        int attempts = 0, reads = 0;
        var index = new FolderIndex(Inbox, () => ++attempts == 1
                ? Task.FromException<List<ChatInfo>>(new BridgeOfflineException("offline"))
                : Task.FromResult(new List<ChatInfo>()),
            () => throw new InvalidOperationException("Unexpected spam read"),
            () => { reads++; return Task.FromResult(Inbox.ReadState); });
        await Assert.ThrowsAsync<BridgeOfflineException>(() => index.LoadAsync(ConversationFolder.Promotions));
        Assert.Empty((await index.LoadAsync(ConversationFolder.Transactions))[ConversationFolder.Transactions]);
        Assert.Equal((2, 1), (attempts, reads));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Folder_reads_preserve_unfiltered_unread_counts(bool hideUnknown, int extraReads)
    {
        var transport = new FakeTransport { Respond = call => new BridgeResult(0, call.Args.Contains("read-state")
            ? """{"chats":[{"chat":"123","unread":3,"aliases":[]}]}"""u8.ToArray()
            : """[{"id":"123","aliases":[],"last_text":"Your order","service":"SMS"}]"""u8.ToArray(), "") };
        var cfg = new BridgeConfig { HideUnknown = hideUnknown };
        var unread = new ReadStateSnapshot { Chats = [new ChatReadState { Chat = "123", Unread = 3 }] };
        var index = new BlipClient(transport, cfg).CreateFolderIndex(hideUnknown ? Inbox : Inbox with { ReadState = unread });
        var lists = await index.LoadAsync(ConversationFolder.UnknownSenders);
        Assert.Equal(3, Assert.Single(lists[ConversationFolder.UnknownSenders]).Unread);
        Assert.Equal(extraReads, transport.Calls.Count(c => c.Args.SequenceEqual(new[] { "--json", "read-state" })));
    }
}
