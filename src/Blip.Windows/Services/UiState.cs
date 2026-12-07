using System.Text.Json;

namespace Blip.Windows.Services;

/// <summary>Local interface preferences shared by the window and its emoji pickers.</summary>
public sealed class UiState
{
    public const double DefaultSidebar = 320, MinSidebar = 270, MaxSidebar = 560;
    public const double DefaultZoom = 1.0, MinZoom = 0.8, MaxZoom = 2.0, ZoomStep = 0.1;
    internal const int RecentEmojiLimit = 21;

    public double SidebarWidth { get; set; } = DefaultSidebar;
    public double Zoom { get; set; } = DefaultZoom;
    [System.Text.Json.Serialization.JsonInclude]
    public string[] RecentEmoji { get; private set; } = [];

    public static double ClampZoom(double value) =>
        double.IsFinite(value) && value > 0
            ? Math.Round(Math.Clamp(value, MinZoom, MaxZoom), 2)
            : DefaultZoom;

    private string _path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blip", "ui.json");

    public static UiState Load(string? path = null)
    {
        var defaults = new UiState();
        path ??= defaults._path;
        defaults._path = path;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<UiState>(File.ReadAllText(path)) is { } s)
            {
                s._path = path;
                s.SidebarWidth = Math.Clamp(s.SidebarWidth, MinSidebar, MaxSidebar);
                s.Zoom = ClampZoom(s.Zoom);
                s.RecentEmoji = (s.RecentEmoji ?? []).Where(g => !string.IsNullOrWhiteSpace(g))
                    .Distinct(StringComparer.Ordinal).Take(RecentEmojiLimit).ToArray();
                return s;
            }
        }
        catch { /* a broken file just means defaults */ }
        return defaults;
    }

    internal void RememberEmoji(string glyph)
    {
        if (RecentEmoji.FirstOrDefault() == glyph) return;
        RecentEmoji = RecentEmoji.Prepend(glyph).Distinct(StringComparer.Ordinal).Take(RecentEmojiLimit).ToArray();
        Save();
    }

    public void Save()
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
