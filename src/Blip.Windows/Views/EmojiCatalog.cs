using Avalonia.Platform;

namespace Blip.Windows.Views;

internal sealed record EmojiChoice(string Glyph, string Name);

internal static class EmojiCatalog
{
    private static readonly (string Glyph, string Keywords)[] Common =
    [
        ("😀", "smile happy"), ("😂", "lol laugh funny tears"), ("❤️", "love"), ("👍", "like yes thumbs up +1"),
        ("🥰", "love"), ("🎉", "party celebrate tada"), ("🙏", "please thanks pray high five"),
        ("😊", "happy blush"), ("😍", "love"), ("🤣", "rofl lol funny"), ("🔥", "lit hot"),
        ("🙌", "hooray celebrate"), ("👋", "hi hello goodbye wave"), ("🚀", "launch"),
        ("😁", "grin"), ("😭", "cry sad"), ("🤔", "think"), ("🎂", "birthday cake"),
        ("✨", "sparkle"), ("👎", "dislike no thumbs down -1"), ("✅", "check done")
    ];
    private static readonly Dictionary<string, string> Keywords = Common.ToDictionary(e => e.Glyph, e => e.Keywords);
    private static readonly EmojiChoice[] All = Load();
    private static readonly Dictionary<string, EmojiChoice> ByGlyph = All.ToDictionary(e => e.Glyph);

    private static EmojiChoice[] Load()
    {
        using var reader = new StreamReader(AssetLoader.Open(new Uri("avares://Blip/Assets/Emoji/emoji.tsv")));
        var entries = new List<EmojiChoice>();
        while (reader.ReadLine() is { } line)
        {
            int tab = line.IndexOf('\t');
            if (tab > 0) entries.Add(new(line[..tab], line[(tab + 1)..]));
        }
        var byGlyph = entries.ToDictionary(e => e.Glyph);
        return [.. Common.Select(e => byGlyph[e.Glyph]), .. entries.Where(e => !Keywords.ContainsKey(e.Glyph))];
    }

    internal static IEnumerable<EmojiChoice> Search(string? text, IReadOnlyList<string>? recent = null)
    {
        IEnumerable<EmojiChoice> ordered = All;
        if (recent is { Count: > 0 })
        {
            var used = recent.ToHashSet(StringComparer.Ordinal);
            ordered = recent.Where(ByGlyph.ContainsKey).Select(g => ByGlyph[g])
                .Concat(All.Where(e => !used.Contains(e.Glyph)));
        }
        var query = (text ?? "").Trim().Trim(':').Replace('_', ' ');
        if (query.Length == 0) return ordered;
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return ordered.Where(e => e.Glyph == query || words.All(w => e.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
                || (Keywords.TryGetValue(e.Glyph, out var keys) && keys.Contains(w, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(e => e.Glyph == query || e.Name.Equals(query, StringComparison.OrdinalIgnoreCase));
    }
}
