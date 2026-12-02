using System.Text.Json;
using Blip.Core.Config;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Transport;

namespace Blip.Core.Tests;

public class SavedContactTests
{
    // Fictional handles. Keep the contact-card cases independent of the user's address book.
    private const string Number = "+12025550123";
    private static readonly ChatInfo Chat = new() { Id = Number, Service = "SMS", LastText = "Save 25% off your order" };

    [Theory]
    [InlineData("River H.|River Hall", "River Hall")]
    [InlineData("River Hall|River H", "River Hall")]
    [InlineData("River Hall|River Holt|River H", "(202) 555-0123")]
    [InlineData("River Hall|Robin Hall", "(202) 555-0123")]
    [InlineData("River Hall", "River Hall")]
    public async Task Saved_numbers_get_consistent_titles_and_folder_membership(string names, string title)
    {
        var auditCalls = 0;
        var transport = new FakeTransport { Respond = call =>
        {
            if (call.Tool != BridgeTool.Contacts) return SidebarReply(call);
            var query = JsonDocument.Parse(call.Stdin).RootElement;
            if (query.GetProperty("operation").GetString() == "fingerprint") return Json(new { ok = true, fingerprint = "contacts1" });
            auditCalls++;
            Assert.Equal(Number, Assert.Single(query.GetProperty("handles").EnumerateArray()).GetString());
            return Audit("contacts1", names.Split('|'));
        }};
        var client = new BlipClient(transport, new BridgeConfig());
        var row = Assert.Single(await client.FolderAsync(ConversationFolder.Messages));
        Assert.True(row.IsKnownContact);
        Assert.Equal(Number, row.Id);
        Assert.Equal(title, row.Title);
        Assert.Empty(await client.FolderAsync(ConversationFolder.UnknownSenders));
        Assert.Empty(await client.FolderAsync(ConversationFolder.Promotions));
        Assert.Equal(1, auditCalls);
        var data = await client.SidebarAsync(inbox: true);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data.Chats.ToList(), BlipJson.Default.ListChatInfo);
        var restored = JsonSerializer.Deserialize(bytes, BlipJson.Default.ListChatInfo)!;
        var warm = Assert.Single(ConversationList.Build(restored, null, null));
        Assert.True(warm.IsKnownContact);
        Assert.Equal(title, warm.Title);
    }

    [Fact]
    public async Task No_match_is_cached_until_contacts_change()
    {
        var fingerprint = "first";
        int audits = 0;
        var transport = new FakeTransport { Respond = call =>
        {
            if (call.Tool != BridgeTool.Contacts) return SidebarReply(call);
            if (JsonDocument.Parse(call.Stdin).RootElement.GetProperty("operation").GetString() == "fingerprint")
                return Json(new { ok = true, fingerprint });
            audits++;
            return Audit(fingerprint, fingerprint == "first" ? [] : ["River H", "River Hall"]);
        }};
        var client = new BlipClient(transport, new BridgeConfig());
        Assert.Empty(await client.FolderAsync(ConversationFolder.Messages));
        Assert.Single(await client.FolderAsync(ConversationFolder.UnknownSenders));
        Assert.Equal(1, audits);
        fingerprint = "second";
        Assert.Equal("River Hall", Assert.Single(await client.FolderAsync(ConversationFolder.Messages)).Title);
        Assert.Equal(2, audits);
    }

    private static BridgeResult SidebarReply(FakeTransport.Call call) => call.Args.Contains("chats")
        ? new(0, JsonSerializer.SerializeToUtf8Bytes(new List<ChatInfo> { Chat }, BlipJson.Default.ListChatInfo), "")
        : new(0, call.Args.Contains("groups") ? "[]"u8.ToArray() : """{"chats":[]}"""u8.ToArray(), "");

    private static BridgeResult Audit(string fingerprint, string[] names)
    {
        var entries = names.Length == 0 ? Array.Empty<object>() :
            [new { handle = Number, candidates = names.Select(name => new { name }) }];
        return Json(new { ok = true, fingerprint, handleCount = 1, noMatchCount = names.Length == 0 ? 1 : 0,
            singleCards = names.Length == 1 ? entries : [], conflicts = names.Length > 1 ? entries : [], duplicates = Array.Empty<object>() });
    }

    private static BridgeResult Json<T>(T value) => new(0, JsonSerializer.SerializeToUtf8Bytes(value), "");
}
