using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

/// <summary>A full page shown in place of the gallery: title, optional sections, scrolling content.</summary>
public sealed partial class PageView : UserControl
{
    private bool settingTabs;

    public event EventHandler? BackRequested;
    public event EventHandler<string>? TabRequested;

    public PageView() => InitializeComponent();

    public void SetHeader(string title, IReadOnlyList<string>? tabs = null, string? selected = null)
    {
        settingTabs = true;
        TitleText.Text = title;
        Tabs.Visibility = tabs is null ? Visibility.Collapsed : Visibility.Visible;
        if (tabs is not null)
        {
            if (Tabs.Items.Count == 0) foreach (var tab in tabs) Tabs.Items.Add(new SelectorBarItem { Text = tab });
            Tabs.SelectedItem = Tabs.Items.FirstOrDefault(i => i.Text == selected);
        }
        settingTabs = false;
    }

    public void SetBody(UIElement content, bool keepPosition)
    {
        var offset = keepPosition ? Scroll.VerticalOffset : 0;
        Body.Content = content;
        Scroll.UpdateLayout();
        Scroll.ChangeView(null, offset, null, true);
    }

    public void FocusBack() => BackButton.Focus(FocusState.Programmatic);

    private void BackClicked(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void TabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!settingTabs && sender.SelectedItem?.Text is string tab) TabRequested?.Invoke(this, tab);
    }
}
