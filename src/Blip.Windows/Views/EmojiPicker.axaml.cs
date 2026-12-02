using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Blip.Windows.Views;

public partial class EmojiPicker : UserControl
{
    private readonly IReadOnlyList<string> _recent;
    private EmojiChoice[][] _rows = [];
    internal event Action<EmojiChoice>? Picked;

    public EmojiPicker() : this([]) { }

    internal EmojiPicker(IReadOnlyList<string> recent)
    {
        _recent = recent;
        InitializeComponent();
        UpdateResults();
    }

    internal void Open(string title)
    {
        Heading.Text = title;
        Search.Focus();
    }

    private void OnSearch(object? sender, TextChangedEventArgs e) => UpdateResults();

    private void UpdateResults()
    {
        _rows = EmojiCatalog.Search(Search.Text, _recent).Chunk(7).ToArray();
        Results.ItemsSource = _rows;
        if (_rows.Length > 0) Results.ScrollIntoView(0);
        Empty.IsVisible = _rows.Length == 0;
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && _rows.Length > 0)
        {
            FocusResult(0, 0);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (_rows.Length > 0) Picked?.Invoke(_rows[0][0]);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Source is not Button { DataContext: EmojiChoice choice }
            || e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right)) return;
        var row = Array.FindIndex(_rows, r => Array.IndexOf(r, choice) >= 0);
        if (row < 0) return;
        var col = Array.IndexOf(_rows[row], choice);
        e.Handled = true;
        if (e.Key == Key.Up && row == 0) { Search.Focus(); return; }
        if (e.Key == Key.Up) row--;
        if (e.Key == Key.Down) row = Math.Min(row + 1, _rows.Length - 1);
        if (e.Key == Key.Left) col--;
        if (e.Key == Key.Right) col++;
        FocusResult(row, Math.Clamp(col, 0, _rows[row].Length - 1));
    }

    private void FocusResult(int row, int col)
    {
        Results.ScrollIntoView(row);
        Results.UpdateLayout();
        Results.ContainerFromIndex(row)?.GetVisualDescendants().OfType<Button>().ElementAtOrDefault(col)?.Focus(NavigationMethod.Directional);
    }

    private void OnPick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EmojiChoice emoji }) Picked?.Invoke(emoji);
    }
}
