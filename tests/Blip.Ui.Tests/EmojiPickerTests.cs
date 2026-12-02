using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Blip.Core.Config;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using Blip.Core.Tests;
using Blip.Core.Transport;
using Blip.Windows.Services;
using Blip.Windows.ViewModels;
using Blip.Windows.Views;

namespace Blip.Ui.Tests;

public class EmojiPickerTests
{
    [AvaloniaFact]
    public async Task Composer_and_reaction_picker_keep_the_draft_and_target_separate()
    {
        var transport = new FakeTransport { Respond = _ => new(0, "--emoji-stdin"u8.ToArray(), "") };
        await using var session = new BlipSession(new BridgeConfig { Tapbacks = true }, transport);
        var vm = new MainViewModel(session);
        var dir = Directory.CreateTempSubdirectory("blip-emoji-");
        var path = Path.Combine(dir.FullName, "ui.json");
        var w = new MainWindow(vm, UiState.Load(path)) { Width = 800, Height = 540, SidebarWidth = UiState.MinSidebar };
        w.Show();
        try
        {
            vm.Selected = new ConversationViewModel(new Conversation { Id = "+15550100011", Title = "Pat", IsKnownContact = true });
            var m = new MessageViewModel(new Message { Guid = "target", Text = "Launch day", Tapbacks = [new Tapback { Emoji = "🚀", FromMe = true }] }, session, false) { Owner = vm };
            vm.Messages.Add(m);
            vm.ComposerText = "On my way!";
            var composer = w.FindControl<TextBox>("Composer")!;
            composer.Focus();
            composer.SelectionStart = 3;
            composer.SelectionEnd = 5;
            var opener = w.FindControl<Button>("EmojiButton")!;
            Shots.Pump();
            var pos = opener.TranslatePoint(new(opener.Bounds.Width / 2, opener.Bounds.Height / 2), w)!.Value;
            w.MouseDown(pos, MouseButton.Left);
            w.MouseUp(pos, MouseButton.Left);
            Shots.Pump();
            EmojiPicker CurrentPicker() => Assert.IsType<TextBox>(w.FocusManager!.GetFocusedElement()).GetVisualAncestors().OfType<EmojiPicker>().Single();
            var picker = CurrentPicker();
            var search = picker.FindControl<TextBox>("Search")!;
            Shots.Capture(w, "emoji-picker-browse");
            w.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Assert.Equal("😀", Assert.IsType<EmojiChoice>(Assert.IsType<Button>(w.FocusManager!.GetFocusedElement()).DataContext).Glyph);
            w.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
            Assert.Equal("😂", Assert.IsType<EmojiChoice>(Assert.IsType<Button>(w.FocusManager!.GetFocusedElement()).DataContext).Glyph);
            w.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Assert.True(search.IsFocused);
            search.Text = "not-a-real-emoji";
            Shots.Pump();
            Assert.True(picker.FindControl<TextBlock>("Empty")!.IsVisible);
            search.Text = "rocket";
            Shots.Pump();
            Shots.Capture(w, "emoji-picker");
            search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Shots.Pump();
            Assert.Equal("On 🚀 way!", vm.ComposerText);
            Assert.Equal(5, composer.CaretIndex);
            Assert.DoesNotContain(transport.Calls, c => c.Tool == BridgeTool.ImsgSend);
            Assert.Equal("😂", EmojiCatalog.Search(":lol:").First().Glyph);
            Assert.Contains(EmojiCatalog.Search("woman technologist medium skin tone"), e => e.Glyph == "👩🏽‍💻");

            var column = w.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Classes.Contains("column") && p.DataContext == m);
            var point = column.TranslatePoint(new(column.Bounds.Width / 2, column.Bounds.Height / 2), w)!.Value;
            w.MouseDown(point, MouseButton.Right);
            w.MouseUp(point, MouseButton.Right);
            Shots.Pump();
            var menu = column.ContextMenu!;
            Assert.True(menu.IsOpen);
            var react = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "React with emoji"));
            Assert.True(react.IsVisible);
            var more = react.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Choose emoji…"));
            more.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
            Shots.Pump();
            picker = CurrentPicker();
            static IEnumerable<string> Choices(EmojiPicker p) =>
                p.FindControl<ListBox>("Results")!.Items.Cast<EmojiChoice[]>().SelectMany(row => row).Select(e => e.Glyph);
            Assert.Equal("🚀", Choices(picker).First());
            Assert.Single(Choices(picker), glyph => glyph == "🚀");
            search = picker.FindControl<TextBox>("Search")!;
            search.Text = "rocket";
            Shots.Pump();
            var rocket = picker.GetVisualDescendants().OfType<Button>().First(b => b.DataContext is EmojiChoice { Glyph: "🚀" });
            rocket.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var reaction = Assert.Single(transport.Calls, c => c.Args.Contains("--yes"));
            Assert.Equal(new[] { "--guid", "target", "--emoji-stdin", "--remove", "--yes" }, reaction.Args);
            Assert.Equal("On 🚀 way!", vm.ComposerText);

            await vm.ReactWithEmojiAsync(m, "👩🏽‍💻", "woman technologist: medium skin tone");
            await vm.ReactToAsync(m, "like");
            await vm.ReactWithEmojiAsync(m, "🚀", "rocket"); // removing a reaction leaves its position alone
            transport.Respond = _ => new(75, [], "unavailable");
            await vm.ReactWithEmojiAsync(m, "🍕", "pizza");
            composer.Focus();
            w.KeyPress(Key.E, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.E, null);
            Shots.Pump();
            Assert.Equal(new[] { "👍", "👩🏽‍💻", "🚀" }, Choices(CurrentPicker()).Take(3));
            Assert.Equal(new[] { "👍", "👩🏽‍💻", "🚀" }, UiState.Load(path).RecentEmoji);
        }
        finally { await vm.StopAsync(); w.Close(); dir.Delete(true); }
    }

    [AvaloniaFact]
    public void Recent_choices_preserve_layout_and_rank_only_matching_search_results()
    {
        var dir = Directory.CreateTempSubdirectory("blip-emoji-restart-");
        try
        {
            var path = Path.Combine(dir.FullName, "ui.json");
            File.WriteAllText(path, """{"SidebarWidth":410}""");
            var preferences = UiState.Load(path);
            Assert.Empty(preferences.RecentEmoji);
            var glyphs = EmojiCatalog.Search(null).Take(UiState.RecentEmojiLimit + 2).Select(e => e.Glyph).ToArray();
            foreach (var glyph in glyphs) preferences.RememberEmoji(glyph);
            preferences.RememberEmoji(glyphs[2]);
            var restored = UiState.Load(path);
            Assert.Equal(410, restored.SidebarWidth);
            Assert.Equal(UiState.RecentEmojiLimit, restored.RecentEmoji.Length);
            Assert.Equal(glyphs[2], restored.RecentEmoji[0]);
            Assert.Equal(glyphs[^1], restored.RecentEmoji[1]);
            Assert.DoesNotContain(glyphs[0], restored.RecentEmoji);
            Assert.Single(restored.RecentEmoji, g => g == glyphs[2]);
            var hearts = EmojiCatalog.Search("heart", ["🚀", "💜"]).ToArray();
            Assert.Equal("💜", hearts[0].Glyph);
            Assert.DoesNotContain(hearts, e => e.Glyph == "🚀");
            Assert.Equal("❤️", EmojiCatalog.Search("red heart", ["❤️‍🔥"]).First().Glyph);
        }
        finally { dir.Delete(true); }
    }
}
