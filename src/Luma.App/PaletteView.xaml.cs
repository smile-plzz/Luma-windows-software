using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Luma.App;

public sealed record PaletteItem(string Glyph, string Title, string Kind, Func<Task> Run)
{
    public override string ToString() => $"{Title}, {Kind}";
}

/// <summary>Ctrl+K: find any action, album, folder or tag by typing.</summary>
public sealed partial class PaletteView : UserControl
{
    private IReadOnlyList<PaletteItem> items = Array.Empty<PaletteItem>();
    private Func<string, PaletteItem>? fallback;

    public event EventHandler<PaletteItem?>? Closed;

    public PaletteView() => InitializeComponent();

    public void Open(IReadOnlyList<PaletteItem> all, Func<string, PaletteItem> searchInstead)
    {
        items = all;
        fallback = searchInstead;
        Input.Text = "";
        Filter();
        Visibility = Visibility.Visible;
        UpdateLayout();
        Input.Focus(FocusState.Programmatic);
    }

    public void Close(PaletteItem? chosen = null)
    {
        if (Visibility == Visibility.Collapsed) return;
        Visibility = Visibility.Collapsed;
        Closed?.Invoke(this, chosen);
    }

    private void Filter()
    {
        var text = Input.Text.Trim();
        var matches = items
            .Select((item, order) => (item, order, score: PaletteSearch.Score(item.Title, text)))
            .Where(m => m.score is not null)
            .OrderBy(m => m.score).ThenBy(m => m.order)
            .Take(50).Select(m => m.item).ToList();
        if (text.Length > 0 && fallback is not null) matches.Add(fallback(text));
        Results.ItemsSource = matches;
        Results.SelectedIndex = matches.Count > 0 ? 0 : -1;
    }

    private void InputChanged(object sender, TextChangedEventArgs e) => Filter();

    private void InputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var count = Results.Items.Count;
        switch (e.Key)
        {
            case VirtualKey.Down when count > 0: Results.SelectedIndex = (Results.SelectedIndex + 1) % count; break;
            case VirtualKey.Up when count > 0: Results.SelectedIndex = (Results.SelectedIndex + count - 1) % count; break;
            case VirtualKey.Enter: Close(Results.SelectedItem as PaletteItem); break;
            case VirtualKey.Escape: Close(); break;
            case VirtualKey.Tab: break; // Keep focus here; the arrow keys reach every result.
            default: return;
        }
        if (Results.SelectedItem is not null) Results.ScrollIntoView(Results.SelectedItem);
        e.Handled = true;
    }

    private void ResultClicked(object sender, ItemClickEventArgs e) => Close(e.ClickedItem as PaletteItem);
    private void ScrimTapped(object sender, TappedRoutedEventArgs e) => Close();
    private void ResultChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (!e.InRecycleQueue) AutomationProperties.SetName(e.ItemContainer, e.Item?.ToString() ?? "");
    }
}
