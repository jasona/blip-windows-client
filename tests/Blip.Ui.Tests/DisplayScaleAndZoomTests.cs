using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Blip.Core.Config;
using Blip.Core.Tests;
using Blip.Core.Transport;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;
using Blip.Windows.Views;

namespace Blip.Ui.Tests;

public class DisplayScaleAndZoomTests
{
    [Fact]
    public void Hyprland_scale_applies_even_when_gdk_scale_is_one()
    {
        var env = new Dictionary<string, string?>
        {
            ["HYPRLAND_INSTANCE_SIGNATURE"] = "sig-1",
            ["GDK_SCALE"] = "1",
        };
        const string monitors = """[{"id":0,"name":"eDP-1","scale":1.25,"focused":true,"disabled":false}]""";

        var result = LinuxDisplayScale.ResolveGlobalScaleFactor(
            name => env.GetValueOrDefault(name),
            () => monitors,
            () => "1.0");

        Assert.Equal("1.25", result);
    }

    [Fact]
    public void Hyprland_scale_prefers_focused_active_monitor_and_combines_text_scaling()
    {
        var env = new Dictionary<string, string?>
        {
            ["HYPRLAND_INSTANCE_SIGNATURE"] = "sig-1",
        };
        const string monitors = """
            [
              {"id":0,"name":"DP-1","scale":2.0,"focused":false,"disabled":true},
              {"id":1,"name":"HDMI-A-1","scale":1.0,"focused":false,"disabled":false},
              {"id":2,"name":"eDP-1","scale":1.25,"focused":true,"disabled":false}
            ]
            """;

        var result = LinuxDisplayScale.ResolveGlobalScaleFactor(
            name => env.GetValueOrDefault(name),
            () => monitors,
            () => "1.2\n");

        Assert.Equal("1.5", result);
    }

    [Theory]
    [InlineData("AVALONIA_GLOBAL_SCALE_FACTOR", "1.5")]
    [InlineData("AVALONIA_SCREEN_SCALE_FACTORS", "eDP-1=1.25")]
    [InlineData("QT_SCALE_FACTOR", "1.25")]
    [InlineData("QT_SCREEN_SCALE_FACTORS", "eDP-1=1.25")]
    public void Explicit_avalonia_or_qt_scale_env_vars_are_not_overridden(string varName, string value)
    {
        var env = new Dictionary<string, string?>
        {
            ["HYPRLAND_INSTANCE_SIGNATURE"] = "sig-1",
            [varName] = value,
        };

        var result = LinuxDisplayScale.ResolveGlobalScaleFactor(
            name => env.GetValueOrDefault(name),
            () => """[{"name":"eDP-1","scale":1.25,"focused":true}]""",
            () => "1.2");

        Assert.Null(result);
    }

    [Fact]
    public void Unit_scale_and_malformed_outputs_return_null()
    {
        var env = new Dictionary<string, string?>
        {
            ["HYPRLAND_INSTANCE_SIGNATURE"] = "sig-1",
        };

        Assert.Null(LinuxDisplayScale.ResolveGlobalScaleFactor(
            name => env.GetValueOrDefault(name),
            () => """[{"name":"eDP-1","scale":1.0,"focused":true}]""",
            () => "1.0"));

        Assert.Null(LinuxDisplayScale.ResolveGlobalScaleFactor(
            name => env.GetValueOrDefault(name),
            () => "not json",
            () => "garbage"));
    }

    [AvaloniaFact]
    public async Task Live_zoom_scales_window_clamps_range_and_persists_in_ui_state()
    {
        var dir = Directory.CreateTempSubdirectory("blip-zoom-test-");
        var uiPath = Path.Combine(dir.FullName, "ui.json");
        var transport = new FakeTransport { Respond = _ => new BridgeResult(0, "[]"u8.ToArray(), "") };
        await using var session = new BlipSession(new BridgeConfig { Host = "test@localhost" }, transport);
        var vm = new MainViewModel(session);
        MainWindow? window = null;
        MainWindow? reopened = null;
        try
        {
            File.WriteAllText(uiPath, """{"SidebarWidth":340}""");
            var legacy = UiState.Load(uiPath);
            Assert.Equal(UiState.DefaultZoom, legacy.Zoom);
            Assert.Equal(340, legacy.SidebarWidth);

            window = new MainWindow(vm, legacy) { Width = 900, Height = 600 };
            window.Show();
            Assert.Equal(1.0, window.Zoom);
            Assert.Equal(1.0, ((ScaleTransform)window.ZoomRoot.LayoutTransform!).ScaleX);
            Assert.Equal(1.0, ((ScaleTransform)window.ZoomRoot.LayoutTransform!).ScaleY);
            Assert.Equal("Reset Zoom (100%)", window.ResetZoomItem.Header);

            window.ZoomInCommand.Execute(null);
            Assert.Equal(1.1, window.Zoom);
            Assert.Equal(1.1, ((ScaleTransform)window.ZoomRoot.LayoutTransform!).ScaleX);
            Assert.Equal(1.1, ((ScaleTransform)window.ZoomRoot.LayoutTransform!).ScaleY);
            Assert.Equal("Reset Zoom (110%)", window.ResetZoomItem.Header);

            window.ZoomOutCommand.Execute(null);
            window.ZoomOutCommand.Execute(null);
            Assert.Equal(0.9, window.Zoom);
            Assert.Equal("Reset Zoom (90%)", window.ResetZoomItem.Header);

            for (var i = 0; i < 5; i++) window.ZoomOutCommand.Execute(null);
            Assert.Equal(UiState.MinZoom, window.Zoom);

            for (var i = 0; i < 20; i++) window.ZoomInCommand.Execute(null);
            Assert.Equal(UiState.MaxZoom, window.Zoom);
            Assert.Equal(UiState.MaxZoom, ((ScaleTransform)window.ZoomRoot.LayoutTransform!).ScaleX);

            window.ResetZoomCommand.Execute(null);
            Assert.Equal(1.0, window.Zoom);

            window.ZoomInCommand.Execute(null);
            window.ZoomInCommand.Execute(null);
            Assert.Equal(1.2, window.Zoom);
            Assert.Equal(1.2, UiState.Load(uiPath).Zoom);

            reopened = new MainWindow(vm, UiState.Load(uiPath)) { Width = 900, Height = 600 };
            Assert.Equal(1.2, reopened.Zoom);
            Assert.Equal(1.2, ((ScaleTransform)reopened.ZoomRoot.LayoutTransform!).ScaleX);
            Assert.Equal(1.2, ((ScaleTransform)reopened.ZoomRoot.LayoutTransform!).ScaleY);
            Assert.Equal("Reset Zoom (120%)", reopened.ResetZoomItem.Header);
        }
        finally
        {
            reopened?.Close();
            window?.Close();
            await vm.StopAsync();
            dir.Delete(true);
        }
    }
}
