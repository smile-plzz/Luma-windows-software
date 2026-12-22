using System.ComponentModel;
using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

/// <summary>What is known about the selected files, with tags edited as chips.</summary>
public sealed partial class DetailsPanel : UserControl
{
    private MediaCard? shown;

    public event RoutedEventHandler? CloseRequested, OpenRequested, RevealRequested, MapRequested, PinRequested, AlbumRequested;
    public event EventHandler<string>? TagsAdded, TagRemoved;

    /// <summary>Every tag in the library, used for suggestions.</summary>
    public IReadOnlyList<string> KnownTags { get; set; } = Array.Empty<string>();

    public DetailsPanel() => InitializeComponent();

    public void Show(IReadOnlyList<MediaCard> selected, MediaCard? primary)
    {
        if (shown is not null) shown.PropertyChanged -= CardChanged;
        shown = primary;
        EmptyHint.Visibility = primary is null ? Visibility.Visible : Visibility.Collapsed;
        Contents.Visibility = primary is null ? Visibility.Collapsed : Visibility.Visible;
        if (primary is null) { Preview.Source = null; return; }
        primary.PropertyChanged += CardChanged;

        var single = selected.Count <= 1;
        PreviewHost.Visibility = FileActions.Visibility = Facts.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        MapButton.Visibility = single && primary.Item.Metadata?.Latitude is not null ? Visibility.Visible : Visibility.Collapsed;
        Preview.Source = primary.Thumbnail;
        FileName.Text = single ? primary.Name : $"{selected.Count:N0} items selected";
        TagsHeader.Text = single ? "Tags" : "Tags on these items";
        if (single) ShowFacts(primary);

        var counts = (single ? [primary] : selected)
            .SelectMany(c => TagText.Split(c.Item.Tags))
            .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);
        Chips.Children.Clear();
        foreach (var tag in counts)
            Chips.Children.Add(Chip(tag.Key, single || tag.Count() == selected.Count ? tag.Key : $"{tag.Key} ({tag.Count()})"));
        Chips.Visibility = Chips.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void FocusTags() => TagInput.Focus(FocusState.Programmatic);

    private Button Chip(string tag, string label)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new TextBlock { Text = label, FontSize = LumaType.Caption, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180 });
        content.Children.Add(new FontIcon { Glyph = "\uE711", FontSize = 8, Opacity = 0.7 });
        var chip = new Button { Style = (Style)Application.Current.Resources["LumaButton"], Content = content, Padding = new Thickness(10, 4, 10, 4), CornerRadius = new CornerRadius(12) };
        AutomationProperties.SetName(chip, "Remove tag " + tag);
        ToolTipService.SetToolTip(chip, "Remove this tag");
        chip.Click += (_, _) => TagRemoved?.Invoke(this, tag);
        return chip;
    }

    private void ShowFacts(MediaCard card)
    {
        Facts.Children.Clear();
        var media = card.Item.Media;
        var meta = card.Item.Metadata;
        var date = new DateTime(meta?.TakenTicks ?? media.ModifiedTicks, DateTimeKind.Utc).ToLocalTime();
        Fact("\uE787", date.ToString("D"), $"{date:t} · {(meta?.TakenTicks is null ? "date modified" : "date taken")}", meta?.DateOrigin);

        var size = media.Length >= 1024 * 1024 ? $"{media.Length / 1048576d:N1} MB" : $"{media.Length / 1024d:N0} KB";
        var type = Path.GetExtension(media.RelativePath).TrimStart('.').ToUpperInvariant();
        var length = meta?.DurationSeconds > 0 ? TimeSpan.FromSeconds(meta.DurationSeconds).ToString(@"hh\:mm\:ss") + " · " : "";
        if (meta is { Width: > 0, Height: > 0 }) Fact("\uEB9F", $"{meta.Width} × {meta.Height}", $"{length}{size} · {type}");
        else Fact("\uEB9F", size, length + type);

        var exposure = new List<string>();
        if (meta?.FocalLength is double focal) exposure.Add($"{focal:0.#}mm");
        if (meta?.FNumber is double aperture) exposure.Add($"f/{aperture:0.#}");
        if (meta?.ExposureSeconds is double seconds and > 0) exposure.Add(seconds < 1 ? $"1/{Math.Round(1 / seconds)}s" : $"{seconds:0.##}s");
        if (meta?.Iso is int iso) exposure.Add($"ISO {iso}");
        var camera = string.IsNullOrWhiteSpace(meta?.CameraModel) ? null : meta.CameraModel;
        if (camera is not null || exposure.Count > 0) Fact("\uE722", camera ?? "Camera", string.Join(" · ", exposure));

        if (meta?.Latitude is double lat && meta.Longitude is double lon)
        {
            var point = $"{lat:0.00000}, {lon:0.00000}" + (meta.LocationOrigin == "manual" ? " · pinned by you" : "");
            Fact("\uE707", string.IsNullOrWhiteSpace(meta.LocationName) ? "Location" : meta.LocationName, point);
        }
        else if (!string.IsNullOrWhiteSpace(meta?.LocationName)) Fact("\uE707", meta.LocationName, "");

        Fact("\uE8B7", Path.GetDirectoryName(media.RelativePath) is { Length: > 0 } folder ? folder : "Top folder",
            media.IsAvailable ? "Drive connected" : "Offline. Reconnect the drive to open the original.");
    }

    private void Fact(string glyph, string text, string detail, string? tooltip = null)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
        var lines = new StackPanel();
        lines.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        if (detail.Length > 0) lines.Children.Add(new TextBlock { Text = detail, FontSize = LumaType.Caption, Opacity = 0.65, TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(lines, 1);
        row.Children.Add(lines);
        if (!string.IsNullOrEmpty(tooltip)) ToolTipService.SetToolTip(row, tooltip);
        Facts.Children.Add(row);
    }

    // Thumbnails load after selection when a card scrolls into view.
    private void CardChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaCard.Thumbnail) && shown?.Thumbnail is not null) Preview.Source = shown.Thumbnail;
    }

    private void TagTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        var typed = sender.Text.Trim();
        sender.ItemsSource = typed.Length == 0 ? null : KnownTags.Where(t => t.Contains(typed, StringComparison.CurrentCultureIgnoreCase)).Take(8).ToList();
    }

    private void TagSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var text = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        sender.Text = "";
        sender.ItemsSource = null;
        if (text.Length > 0) TagsAdded?.Invoke(this, text);
    }

    private void CloseClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(sender, e);
    private void OpenClicked(object sender, RoutedEventArgs e) => OpenRequested?.Invoke(sender, e);
    private void RevealClicked(object sender, RoutedEventArgs e) => RevealRequested?.Invoke(sender, e);
    private void MapClicked(object sender, RoutedEventArgs e) => MapRequested?.Invoke(sender, e);
    private void PinClicked(object sender, RoutedEventArgs e) => PinRequested?.Invoke(sender, e);
    private void AlbumClicked(object sender, RoutedEventArgs e) => AlbumRequested?.Invoke(sender, e);
}
