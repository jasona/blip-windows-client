using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Blip.Windows.Services;

/// <summary>
/// Propagates Hyprland/Omarchy display scaling and desktop text scaling to Avalonia's X11 backend
/// before Avalonia initializes, without affecting Windows or explicit environment overrides.
/// </summary>
internal static class LinuxDisplayScale
{
    private static readonly string[] ExplicitScaleVars =
    [
        "AVALONIA_GLOBAL_SCALE_FACTOR",
        "AVALONIA_SCREEN_SCALE_FACTORS",
        "QT_SCALE_FACTOR",
        "QT_SCREEN_SCALE_FACTORS",
    ];

    public static void Apply()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return;
        }

        var factor = ResolveGlobalScaleFactor(
            Environment.GetEnvironmentVariable,
            ReadHyprlandMonitors,
            ReadGSettingsTextScale);
        if (factor is not null)
            Environment.SetEnvironmentVariable("AVALONIA_GLOBAL_SCALE_FACTOR", factor);
    }

    internal static string? ResolveGlobalScaleFactor(
        Func<string, string?> getEnv,
        Func<string?> readHyprlandMonitors,
        Func<string?> readGSettingsTextScale)
    {
        foreach (var name in ExplicitScaleVars)
            if (!string.IsNullOrWhiteSpace(getEnv(name))) return null;

        var monitorScale = 1.0;
        if (!string.IsNullOrWhiteSpace(getEnv("HYPRLAND_INSTANCE_SIGNATURE")))
        {
            monitorScale = ParseHyprlandMonitorScale(readHyprlandMonitors()) ?? 1.0;
        }
        else if (double.TryParse(getEnv("GDK_SCALE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var gdk)
                 && double.IsFinite(gdk) && gdk > 1.0 && gdk <= 4.0)
        {
            monitorScale = gdk;
        }

        var textScale = ParseTextScalingFactor(readGSettingsTextScale()) ?? 1.0;
        var combined = Math.Clamp(Math.Round(monitorScale * textScale, 2), 0.75, 4.0);
        if (Math.Abs(combined - 1.0) < 0.01) return null;
        return combined.ToString("0.##", CultureInfo.InvariantCulture);
    }

    internal static double? ParseHyprlandMonitorScale(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            double? first = null;
            foreach (var monitor in doc.RootElement.EnumerateArray())
            {
                if (monitor.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True)
                    continue;
                if (!monitor.TryGetProperty("scale", out var scaleProp)
                    || scaleProp.ValueKind != JsonValueKind.Number
                    || !scaleProp.TryGetDouble(out var scale)
                    || !double.IsFinite(scale)
                    || scale is < 0.5 or > 4.0)
                {
                    continue;
                }
                first ??= scale;
                if (monitor.TryGetProperty("focused", out var focused) && focused.ValueKind == JsonValueKind.True)
                    return scale;
            }
            return first;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static double? ParseTextScalingFactor(string? output)
    {
        var trimmed = output?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale))
            return null;
        return double.IsFinite(scale) && scale is >= 0.5 and <= 3.0 ? scale : null;
    }

    private static string? ReadHyprlandMonitors() => ReadCommandStdout("hyprctl", "monitors", "-j");

    private static string? ReadGSettingsTextScale() =>
        ReadCommandStdout("gsettings", "get", "org.gnome.desktop.interface", "text-scaling-factor");

    private static string? ReadCommandStdout(string fileName, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process is null) return null;
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(500))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return process.ExitCode == 0 ? stdoutTask.GetAwaiter().GetResult() : null;
        }
        catch
        {
            return null;
        }
    }
}
