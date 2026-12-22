using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Luma.App;

/// <summary>Selecting photos with the mouse, keyboard and assistive tools, in every layout.</summary>
public sealed partial class MainWindow
{
    private readonly HashSet<MediaCard> selection = new();
    /// <summary>The photo that Shift extends from, and the one that Tab returns to.</summary>
    private MediaCard? selectionAnchor, focusedCard;

    private MediaCard[] GetSelectedCards() => selection.ToArray();
    private MediaCard? PrimarySelectedCard() => focusedCard is not null && selection.Contains(focusedCard) ? focusedCard : selection.FirstOrDefault();

    private void InitializeSelection() => GalleryTile.Requested = async (card, action) =>
    {
        switch (action)
        {
            case TileAction.Select: SelectSingleCard(card); break;
            case TileAction.Add: SelectCards(selection.Append(card)); break;
            case TileAction.Remove: SelectCards(selection.Where(c => c != card)); break;
            case TileAction.Open: SelectSingleCard(card); await Guard(Open); break;
        }
    };

    private void SelectCards(IEnumerable<MediaCard> wanted)
    {
        var next = wanted.ToHashSet();
        foreach (var card in selection) if (!next.Contains(card)) card.IsSelected = false;
        foreach (var card in next) card.IsSelected = true;
        selection.Clear();
        selection.UnionWith(next);
        UpdateSelectionChrome(GetSelectedCards());
    }

    private void SelectSingleCard(MediaCard card)
    {
        selectionAnchor = focusedCard = card;
        SelectCards([card]);
    }

    private void ToggleCard(MediaCard card)
    {
        selectionAnchor = focusedCard = card;
        SelectCards(selection.Contains(card) ? selection.Where(c => c != card) : selection.Append(card));
    }

    private void SelectThrough(MediaCard card)
    {
        focusedCard = card;
        int from = selectionAnchor is null ? -1 : cards.IndexOf(selectionAnchor), to = cards.IndexOf(card);
        if (from < 0 || to < 0) { SelectSingleCard(card); return; }
        SelectCards(cards.Skip(Math.Min(from, to)).Take(Math.Abs(from - to) + 1));
    }

    private void ClearAllSelections() => SelectCards([]);

    private static bool KeyDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void TileTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not GalleryTile { DataContext: MediaCard card } tile) return;
        tile.Focus(FocusState.Pointer);
        if (KeyDown(VirtualKey.Shift)) SelectThrough(card);
        else if (SelectMode.IsChecked || KeyDown(VirtualKey.Control)) ToggleCard(card);
        else SelectSingleCard(card);
    }

    private async void TileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not GalleryTile { DataContext: MediaCard card } || SelectMode.IsChecked) return;
        SelectSingleCard(card);
        await Guard(Open);
    }

    /// <summary>Right-click, Shift+F10 and the menu key all arrive here before the menu opens.</summary>
    private void GalleryContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        contextCard = ItemUnder<MediaCard>(e.OriginalSource);
        if (contextCard is null) { e.Handled = true; return; }
        if (!selection.Contains(contextCard)) SelectSingleCard(contextCard);
    }

    private async void TileKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not GalleryTile { DataContext: MediaCard card }) return;
        switch (e.Key)
        {
            case VirtualKey.Enter:
                e.Handled = true;
                SelectSingleCard(card);
                await Guard(Open);
                return;
            case VirtualKey.Space:
                e.Handled = true;
                if (SelectMode.IsChecked || KeyDown(VirtualKey.Control)) ToggleCard(card); else SelectSingleCard(card);
                return;
        }
        if (Neighbor(card, e.Key) is not { } next) return;
        e.Handled = true;
        FocusCard(next);
        if (KeyDown(VirtualKey.Shift)) SelectThrough(next);
        else if (!SelectMode.IsChecked && !KeyDown(VirtualKey.Control)) SelectSingleCard(next);
    }

    private MediaCard? Neighbor(MediaCard card, VirtualKey key)
    {
        if (key is VirtualKey.Left or VirtualKey.Right)
        {
            var index = cards.IndexOf(card) + (key == VirtualKey.Left ? -1 : 1);
            return index >= 0 && index < cards.Count ? cards[index] : null;
        }
        var page = GalleryScroll is { } sv ? Math.Max(1, (int)(sv.ViewportHeight / (card.AdaptiveHeight + settings.TileGap)) - 1) : 3;
        var step = key switch { VirtualKey.Up => -1, VirtualKey.Down => 1, VirtualKey.PageUp => -page, VirtualKey.PageDown => page, _ => 0 };
        if (step == 0) return null;
        var row = galleryRows.IndexOf(galleryRows.FirstOrDefault(r => r.Items.Contains(card))!);
        var target = Math.Clamp(row + step, 0, galleryRows.Count - 1);
        if (row < 0 || target == row) return null;
        // Move straight up or down: choose the photo under the middle of this one.
        var middle = galleryRows[row].Items.TakeWhile(c => c != card).Sum(c => c.AdaptiveWidth + settings.TileGap) + card.AdaptiveWidth / 2;
        double edge = 0;
        foreach (var candidate in galleryRows[target].Items)
        {
            edge += candidate.AdaptiveWidth + settings.TileGap;
            if (edge >= middle) return candidate;
        }
        return galleryRows[target].Items[^1];
    }

    private GalleryTile? TileOf(MediaCard card) =>
        galleryRows.FirstOrDefault(r => r.Items.Contains(card)) is { } row && GalleryList.ContainerFromItem(row) is DependencyObject container ? FindTile(container, card) : null;

    private static GalleryTile? FindTile(DependencyObject root, MediaCard card)
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is GalleryTile tile) { if (ReferenceEquals(tile.DataContext, card)) return tile; }
            else if (FindTile(child, card) is { } nested) return nested;
        }
        return null;
    }

    private void FocusCard(MediaCard card)
    {
        focusedCard = card;
        if (TileOf(card) is null && galleryRows.FirstOrDefault(r => r.Items.Contains(card)) is { } row)
        {
            GalleryList.ScrollIntoView(row);
            GalleryList.UpdateLayout();
        }
        if (TileOf(card) is not { } tile) return;
        tile.Focus(FocusState.Keyboard);
        tile.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }

    /// <summary>Tab stops once in the gallery: at the last photo used, or the first one on screen.</summary>
    private void GalleryGettingFocus(UIElement sender, GettingFocusEventArgs e)
    {
        if (e.FocusState != FocusState.Keyboard || e.Direction is not (FocusNavigationDirection.Next or FocusNavigationDirection.Previous)) return;
        for (var from = e.OldFocusedElement as DependencyObject; from is not null; from = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(from))
            if (ReferenceEquals(from, GalleryList)) return;
        var card = focusedCard is { Realized: true } && cards.Contains(focusedCard) ? focusedCard : VisibleAnchor().Card;
        if (card is not null && TileOf(card) is { } tile && !ReferenceEquals(tile, e.NewFocusedElement)) e.TrySetNewFocusedElement(tile);
    }

    private void SelectModeChanged(object sender, RoutedEventArgs e)
    {
        if (ready) SelectionHint.Visibility = SelectMode.IsChecked ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectLoaded(object sender, RoutedEventArgs e) => SelectCards(cards);
    private void ClearSelection(object sender, RoutedEventArgs e) => ClearAllSelections();
}
