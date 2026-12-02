using System.Text.RegularExpressions;
using Blip.Core.Protocol;

namespace Blip.Core.Logic;

public enum ConversationFolder { Messages, UnknownSenders, Transactions, Promotions, Spam }

public static partial class ConversationFolders
{
    public static string Title(this ConversationFolder folder) => folder switch
    {
        ConversationFolder.UnknownSenders => "Unknown Senders",
        _ => folder.ToString(),
    };

    // The existing bridge exposes Apple's spam and unknown flags through its hide switches.
    // SMS filtering extensions' transaction and promotion labels are absent from its JSON.
    // Classify only incoming carrier messages from unknown senders, in memory.
    public static bool MatchesBusinessFolder(ChatInfo chat, ConversationFolder folder)
    {
        if (chat.LastFromMe || ChatIds.IsGroupChat(chat.Id)
            || chat.Service.ToUpperInvariant() is not ("SMS" or "MMS" or "RCS")) return false;
        if (Promotion().IsMatch(chat.LastText)) return folder == ConversationFolder.Promotions;
        return folder == ConversationFolder.Transactions && Transaction().IsMatch(chat.LastText);
    }

    [GeneratedRegex(@"\b(sale|coupon|promo(?:tion|tional)?(?: code)?|discount|special offer|shop now|buy one get one|limited.time offer)\b|\b\d+\s*%\s*off\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Promotion();

    [GeneratedRegex(@"\b(verification code|security code|one.time (?:passcode|password|code)|your code|receipt|invoice|payment|purchase|charged|debited|credited|balance|order|shipment|delivery|tracking|appointment|reservation|booking)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Transaction();
}
