using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

/// <summary>
/// Actions on photos. Right-click and the selection bar are built from the same list, so names and
/// order always match. Less common actions sit under More.
/// </summary>
public sealed partial class MainWindow
{
    private static MenuFlyoutItem Action(string text, RoutedEventHandler click, string glyph = "", string keys = "", string help = "", bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled, KeyboardAcceleratorTextOverride = keys };
        if (glyph.Length > 0) item.Icon = new FontIcon { Glyph = glyph };
        if (help.Length > 0) { ToolTipService.SetToolTip(item, help); AutomationProperties.SetHelpText(item, help); }
        item.Click += click;
        return item;
    }

    private static MenuFlyoutSubItem Group(string text, IEnumerable<MenuFlyoutItemBase> items, string glyph = "")
    {
        var group = new MenuFlyoutSubItem { Text = text };
        if (glyph.Length > 0) group.Icon = new FontIcon { Glyph = glyph };
        foreach (var item in items) group.Items.Add(item);
        return group;
    }

    private void PhotoMenuOpening(object? sender, object e)
    {
        if (sender is not MenuFlyout menu) return;
        menu.Items.Clear();
        if (contextCard is null && PrimarySelectedCard() is null) return;
        var favorite = selection.Count > 0 && selection.All(c => c.Item.Favorite);
        menu.Items.Add(Action("Open", OpenSelected, "\uE8E5", "Enter"));
        menu.Items.Add(Action("Show in Explorer", RevealSelected, "\uEC50"));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Action(favorite ? "Unfavorite" : "Favorite", ToggleFavorite, favorite ? "\uE735" : "\uE734"));
        menu.Items.Add(Action("Add to album", AddToAlbum, "\uE93C", help: "Files are not moved."));
        menu.Items.Add(Action("Tags", EditTags, "\uE8EC"));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Action("Copy", CopySelected, "\uE8C8", "Ctrl+C"));
        menu.Items.Add(Group("Move", MoveItems(), "\uE8DE"));
        menu.Items.Add(Action("Rename", RenameSelected, "\uE8AC", "F2"));
        menu.Items.Add(Action("Delete", DeleteSelected, "\uE74D", "Del", "Sends the files to the Recycle Bin."));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Group("More", MoreItems(), "\uE712"));
    }

    private void SelectionMoreOpening(object? sender, object e)
    {
        if (sender is not MenuFlyout menu) return;
        menu.Items.Clear();
        menu.Items.Add(Action("Open", OpenSelected, "\uE8E5", "Enter"));
        menu.Items.Add(Action("Show in Explorer", RevealSelected, "\uEC50"));
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var item in MoreItems()) menu.Items.Add(item);
    }

    private void QuickMoveMenu_Opening(object? sender, object e)
    {
        QuickMoveMenu.Items.Clear();
        foreach (var item in MoveItems()) QuickMoveMenu.Items.Add(item);
    }

    private List<MenuFlyoutItemBase> MoreItems()
    {
        var card = contextCard ?? PrimarySelectedCard();
        var items = new List<MenuFlyoutItemBase>
        {
            Action("Copy to folder…", CopyToFolder),
            Action("Cut", CutSelected, keys: "Ctrl+X", help: "Files move only when pasted."),
            Action("Paste into folder…", PasteSelected, keys: "Ctrl+V", help: "Files that already exist there are skipped."),
            Action("Copy path", CopyPath),
            new MenuFlyoutSeparator()
        };
        if (card?.IsStack == true) items.Add(Action(card.IsExpandedStack ? "Close stack" : "Open stack", ToggleSelectedStack));
        if (card?.Item.Metadata?.Latitude is not null) items.Add(Action("Show on map", ShowSelectedOnMap));
        items.Add(Action("Pin location on map…", PinSelectedOnMap));
        if (SelectedAlbum is not null) items.Add(Action("Remove from this album", RemoveFromAlbum, help: "The files, tags and favorites stay."));
        items.Add(new MenuFlyoutSeparator());
        items.Add(Action("Select everything loaded", SelectLoaded, keys: "Ctrl+A"));
        items.Add(Action("Select all matching results", SelectAllMatching, help: "Includes photos that have not loaded yet."));
        items.Add(new MenuFlyoutSeparator());
        items.Add(Group("Exclude", ExcludeItems(card)));
        return items;
    }

    private List<MenuFlyoutItemBase> ExcludeItems(MediaCard? card)
    {
        var items = new List<MenuFlyoutItemBase>();
        if (card is not null)
        {
            var media = card.Item.Media;
            const string help = "Hides matching files here and skips them when scanning. Your files stay where they are.";
            if (Path.GetFileName(Path.GetDirectoryName(media.RelativePath)) is { Length: > 0 } folder)
                items.Add(Action($"Folder {folder}…", ExcludeFolder, help: help));
            items.Add(Action($"All {Path.GetExtension(media.RelativePath).ToLowerInvariant()} files…", ExcludeType, help: help));
            var source = Sources.Items.OfType<SourceChoice>().FirstOrDefault(s => s.Id == media.SourceId)?.Label ?? "this folder or drive";
            items.Add(Action($"Everything in {source}…", ExcludeSource, help: help));
            items.Add(new MenuFlyoutSeparator());
        }
        items.Add(Action("Manage exclusions…", ManageExclusions));
        return items;
    }

    private List<MenuFlyoutItemBase> MoveItems()
    {
        var items = new List<MenuFlyoutItemBase>();
        foreach (var destination in settings.RecentDestinations.Where(Directory.Exists))
        {
            var label = Path.GetFileName(Path.TrimEndingDirectorySeparator(destination));
            items.Add(Action(label.Length == 0 ? destination : label, async (_, _) => await Guard(async () =>
            {
                var media = GetSelectedCards().Select(c => c.Item.Media).ToArray();
                var paths = await Task.Run(() => media.Select(Resolve).ToArray());
                await TransferPaths(paths, media, destination, true);
            }, true), help: destination));
        }
        if (items.Count > 0) items.Add(new MenuFlyoutSeparator());
        items.Add(Action("Choose folder…", MoveToFolder));
        return items;
    }
}
