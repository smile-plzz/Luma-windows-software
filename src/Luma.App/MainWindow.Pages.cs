using System.Diagnostics;
using Luma.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

/// <summary>Full pages shown in place of the gallery: Settings, exclusions, tags and duplicates.</summary>
public sealed partial class MainWindow
{
    private const string PageGeneral = "General", PageLibrary = "Library", PageStorage = "Storage", PagePrivacy = "Privacy", PageAbout = "About";
    private const string PageExclusions = "Library exclusions", PageTags = "Tags", PageDuplicates = "Duplicates";
    private static readonly string[] SettingsTabs = [PageGeneral, PageLibrary, PageStorage, PagePrivacy, PageAbout];

    private readonly List<string> pages = new();
    private int pageVersion;
    private IReadOnlyList<DuplicateGroup> duplicates = Array.Empty<DuplicateGroup>();

    private bool PageOpen => pages.Count > 0;

    private void InitializePages()
    {
        Pages.BackRequested += async (_, _) => await ClosePage();
        Pages.TabRequested += async (_, tab) => { if (PageOpen) { pages[^1] = tab; await Guard(() => RenderPage(false)); } };
    }

    private async Task OpenPage(string page)
    {
        if (PageOpen && pages[^1] == page) { await RenderPage(true); return; }
        // A page can arrive while the map is up (a duplicate scan finishing, for one).
        LeaveMap();
        pages.Add(page);
        await RenderPage(false);
        MainCanvas.Visibility = Visibility.Collapsed;
        Pages.Visibility = Visibility.Visible;
        Pages.FocusBack();
    }

    private async Task ClosePage()
    {
        if (!PageOpen) return;
        pages.RemoveAt(pages.Count - 1);
        if (PageOpen) await Guard(() => RenderPage(false));
        else ClosePages();
    }

    private void ClosePages()
    {
        pages.Clear();
        pageVersion++;
        Pages.Visibility = Visibility.Collapsed;
        MainCanvas.Visibility = Visibility.Visible;
    }

    private async Task RenderPage(bool keepPosition)
    {
        var page = pages[^1];
        var version = ++pageVersion;
        var body = new StackPanel { Spacing = 8 };
        await (page switch
        {
            PageLibrary => BuildLibraryPage(body),
            PageStorage => BuildStoragePage(body),
            PagePrivacy => BuildPrivacyPage(body),
            PageAbout => BuildAboutPage(body),
            PageExclusions => BuildExclusionsPage(body),
            PageTags => BuildTagsPage(body),
            PageDuplicates => BuildDuplicatesPage(body),
            _ => BuildGeneralPage(body)
        });
        if (version != pageVersion || !PageOpen) return;
        var isSettings = SettingsTabs.Contains(page);
        Pages.SetHeader(isSettings ? "Settings" : page, isSettings ? SettingsTabs : null, page);
        Pages.SetBody(body, keepPosition);
    }

    /// <summary>Runs a page action, then redraws the page so it shows the result.</summary>
    private async Task PageAction(Func<Task> action)
    {
        await Guard(action, true);
        if (PageOpen) await Guard(() => RenderPage(true));
    }

    // ---- Building blocks -----------------------------------------------------------------

    private static TextBlock PageHeading(string text)
    {
        var heading = new TextBlock { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 0) };
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        return heading;
    }

    private static TextBlock PageText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.72 };

    private static Border Card(UIElement content) => new() { Style = (Style)Application.Current.Resources["LumaCard"], Child = content };

    private static StackPanel TitleAndDetail(string title, string detail)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (detail.Length > 0) text.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = LumaType.Caption, Opacity = 0.65 });
        return text;
    }

    private static Border SettingRow(string glyph, string title, string detail, FrameworkElement? control)
    {
        var row = new Grid { ColumnSpacing = 16, MinHeight = 40 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
        var text = TitleAndDetail(title, detail);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        if (control is not null)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            if (string.IsNullOrEmpty(AutomationProperties.GetName(control)) && control is not Button) AutomationProperties.SetName(control, title);
            Grid.SetColumn(control, 2);
            row.Children.Add(control);
        }
        return Card(row);
    }

    private Border ActionRow(string glyph, string title, string detail, string button, Func<Task> action) =>
        SettingRow(glyph, title, detail, ActionButton(button, async () => await PageAction(action)));

    private static void OpenLink(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (System.ComponentModel.Win32Exception) { }
    }

    // ---- Settings ------------------------------------------------------------------------

    private async void Settings(object sender, RoutedEventArgs e) => await Guard(() => OpenPage(PageGeneral));
    private async void ManageSources(object sender, RoutedEventArgs e) => await Guard(() => OpenPage(PageLibrary));
    private async void ManageExclusions(object sender, RoutedEventArgs e) => await Guard(() => OpenPage(PageExclusions));

    private Task BuildGeneralPage(StackPanel body)
    {
        string[] themes = ["Default", "Light", "Dark"];
        var theme = new ComboBox { ItemsSource = new[] { "Use Windows setting", "Light", "Dark" }, SelectedIndex = Math.Max(0, Array.IndexOf(themes, settings.Theme)), MinWidth = 180 };
        AutomationProperties.SetAutomationId(theme, "ThemeSelector");
        theme.SelectionChanged += (_, _) => { settings.Theme = themes[Math.Max(0, theme.SelectedIndex)]; settings.Save(); ApplyTheme(); };
        body.Children.Add(SettingRow("\uE790", "Theme", "", theme));

        var remember = new ToggleSwitch { IsOn = settings.RememberPlace, MinWidth = 0 };
        AutomationProperties.SetAutomationId(remember, "RememberPlace");
        remember.Toggled += (_, _) => { settings.RememberPlace = remember.IsOn; if (!remember.IsOn) settings.Place = null; settings.Save(); };
        body.Children.Add(SettingRow("\uE81C", "Remember where I left off", "Reopen your last view, filters and position.", remember));

        body.Children.Add(ActionRow("\uE765", "Keyboard shortcuts", "You can also press F1 at any time.", "Keyboard shortcuts & tips (F1)", ShowKeyboardShortcutsDialog));
        return Task.CompletedTask;
    }

    private async Task BuildLibraryPage(StackPanel body)
    {
        var sources = await Task.Run(() => catalog.SourcesAsync());
        var counts = await catalog.SourceCountsAsync();
        var labels = await catalog.SourceLabelsAsync();
        var checkpoints = await catalog.IndexingCheckpointsAsync();

        body.Children.Add(PageHeading("Folders and drives"));
        body.Children.Add(PageText("Your files stay where they are. Removing a folder here only removes it from Luma."));
        if (sources.Count == 0) body.Children.Add(PageText("Nothing added yet."));
        foreach (var source in sources)
            body.Children.Add(SourceCard(source, SourceName(source, labels), counts.GetValueOrDefault(source.Id), checkpoints.FirstOrDefault(c => c.SourceId == source.Id)?.MediaCount));
        body.Children.Add(ActionButton("Add folder…", async () => await PageAction(AddFolderFromPage)));

        var watch = new ToggleSwitch { IsOn = settings.WatchFolders, MinWidth = 0, Margin = new Thickness(0) };
        AutomationProperties.SetAutomationId(watch, "WatchFolders");
        watch.Toggled += async (_, _) => { settings.WatchFolders = watch.IsOn; settings.Save(); await Guard(async () => SyncFolderWatcher(await Task.Run(() => catalog.SourcesAsync()))); };
        body.Children.Add(SettingRow("\uE895", "Add new photos automatically", "For folders on this PC's internal drives. External drives update when you choose Refresh.", watch));

        body.Children.Add(PageHeading("Organize"));
        body.Children.Add(SettingRow("\uED1A", "Exclusions", "Folders, drives and file types to hide.", ActionButton("Manage exclusions…", async () => await Guard(() => OpenPage(PageExclusions)))));
        body.Children.Add(SettingRow("\uE8EC", "Tags", "Rename, merge or delete tags.", ActionButton("Manage tags…", async () => await Guard(() => OpenPage(PageTags)))));
        body.Children.Add(SettingRow("\uE8C8", "Duplicates", "Compare files by content. Nothing is deleted.", ActionButton("Find duplicates…", async () => await Guard(OpenDuplicatesFinder, true))));

        body.Children.Add(PageHeading("Catalog"));
        body.Children.Add(PageText("The catalog holds your favorites, tags and albums. It never contains your photos."));
        body.Children.Add(ActionRow("\uE74E", "Back up", "Save a copy on this PC.", "Back up catalog…", BackupCatalogAction));
        body.Children.Add(ActionRow("\uE777", "Restore", "Replace the catalog with a backup. The current one is saved first.", "Restore catalog from backup…", RestoreCatalogAction));
        body.Children.Add(ActionRow("\uE72C", "Start over", "Clear folders, tags, favorites and albums from Luma.", "Reset catalog (keep originals)…", ResetCatalogAction));
    }

    private async Task AddFolderFromPage()
    {
        var folder = await PickFolder();
        if (folder is null) return;
        var source = await Task.Run(() => resolver.Register(folder));
        await Scan([new(source.Id, source.RootPath, DateTime.UtcNow, true)], reuseExisting: true);
    }

    private Border SourceCard(SourceInfo source, string label, long count, long? pausedAt)
    {
        var detail = $"{source.RootPath}\n{(source.IsOnline ? "Connected" : "Offline")} · {count:N0} {(count == 1 ? "item" : "items")} · updated {source.LastSeenUtc.ToLocalTime():g}"
            + (pausedAt is null ? "" : $"\nPaused after {pausedAt:N0} files");
        var buttons = new FlowPanel { Spacing = 8 };
        buttons.Children.Add(ActionButton("Browse", async () => { ClosePages(); await Guard(() => BrowseSource(source.Id), true); }));
        var refresh = ActionButton(pausedAt is null ? "Refresh" : "Resume", async () => await PageAction(() => RefreshSources(source.Id)));
        refresh.IsEnabled = source.IsOnline;
        buttons.Children.Add(refresh);
        buttons.Children.Add(ActionButton("Rename", async () => await PageAction(async () =>
        {
            var name = await Prompt("Name this source", "A label in Luma. The folder itself is not renamed.", label);
            if (name is null) return;
            await catalog.LabelSourceAsync(source.Id, name);
            await LoadSources();
        })));
        buttons.Children.Add(ActionButton("Remove from Luma", async () => await PageAction(() => RemoveManagedSource(source.Id))));

        var menu = new MenuFlyout();
        void Add(string text, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = source.IsOnline };
            item.Click += async (_, _) => await PageAction(action);
            menu.Items.Add(item);
        }
        Add("Refresh metadata", () => RefreshMetadataFor(source.Id));
        Add("Restart indexing", async () =>
        {
            if (!await Confirm("Restart indexing?", $"Discard the saved indexing checkpoint for {source.RootPath} and start a fresh scan? The published gallery and originals stay intact.", "Restart")) return;
            await catalog.DiscardIndexingAsync(source.Id);
            await RefreshSources(source.Id);
        });
        Add("Reconcile moved files", () => ReconcileMovedFiles(source));
        buttons.Children.Add(new Button { Style = (Style)Application.Current.Resources["LumaButton"], Content = "More", Flyout = menu });

        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(TitleAndDetail(label, detail));
        content.Children.Add(buttons);
        return Card(content);
    }

    private async Task BrowseSource(string id, string folder = "")
    {
        ready = false;
        LeaveScopes();
        ClearFilterControls();
        SetKind(null);
        Sources.SelectedItem = ((IEnumerable<SourceChoice>)Sources.ItemsSource).FirstOrDefault(s => s.Id == id);
        FolderFilter.Text = folder;
        Navigation.SelectedIndex = -1;
        MemoryDate.Visibility = Visibility.Collapsed;
        ready = true;
        await Refresh();
    }

    private async Task ReconcileMovedFiles(SourceInfo source)
    {
        ReconciliationReport? report = null;
        try
        {
            await RunLockedAsync(
                "Reconciling moved files",
                $"Scanning {source.RootPath} and matching moved items in catalog…",
                async (_, ct) =>
                {
                    report = await Task.Run(() => catalog.ReconcileExternalMovesAsync(source.Id, ct), ct);
                    if (report.Count > 0) { await LoadAlbums(); await Refresh(); }
                },
                cancellable: true);
        }
        catch (OperationCanceledException) { Notify("Stopped looking for moved files."); return; }
        Notify(report?.Count > 0
            ? $"{Files(report.Count)} found in a new place. Favorites, tags and albums are kept."
            : "No moved files found.");
    }

    private async Task BuildStoragePage(StackPanel body)
    {
        if (cache is null) return;
        var sources = await Task.Run(() => catalog.SourcesAsync());
        var labels = await catalog.SourceLabelsAsync();
        var choices = new List<SourceChoice> { new(null, "All folders and drives") };
        choices.AddRange(sources.Select(s => new SourceChoice(s.Id, SourceName(s, labels), s.IsOnline, s.RootPath)));

        body.Children.Add(PageText("Luma saves small previews on this PC so you can browse while a drive is unplugged. It creates missing ones, and removes ones nothing uses any more, while you are not using it."));
        var limit = new NumberBox { Minimum = 1, Maximum = 32, Value = settings.CacheGiB, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        limit.ValueChanged += (_, _) =>
        {
            if (double.IsNaN(limit.Value)) { limit.Value = settings.CacheGiB; return; }
            settings.CacheGiB = (int)Math.Clamp(limit.Value, 1, 32);
            settings.Save();
            limitTimer.Stop(); limitTimer.Start();
        };
        body.Children.Add(SettingRow("\uEDA2", "Preview space limit (GiB)", "When full, the previews you have not looked at for longest are removed first.", limit));

        body.Children.Add(PageHeading("Previews"));
        var scope = new ComboBox { ItemsSource = choices, SelectedIndex = Math.Max(0, choices.FindIndex(c => c.Id == storageScope)), MinWidth = 180 };
        AutomationProperties.SetAutomationId(scope, "StorageScope");
        body.Children.Add(SettingRow("\uE8B7", "Applies to", "", scope));
        var stats = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(stats, "StorageCoverage");
        async Task UpdateStats()
        {
            var id = storageScope;
            var coverage = await UseCache(() => Preparation.InspectAsync(id));
            if (storageScope == id) stats.Text = $"{coverage.Cached:N0} / {coverage.Total:N0} current previews saved\nSpace used: {coverage.CacheBytes / 1048576d:N1} of {coverage.CacheLimitBytes / 1048576d:N0} MiB" + (upkeepStatus.Length > 0 ? "\n" + upkeepStatus : "");
        }
        scope.SelectionChanged += async (_, _) => { storageScope = (scope.SelectedItem as SourceChoice)?.Id; await Guard(UpdateStats); };
        body.Children.Add(Card(stats));
        body.Children.Add(ActionRow("\uE90F", "Repair", "Create missing previews now, and try files that failed before.", "Repair missing previews", () => RunPreviewMaintenance(storageScope, false)));
        body.Children.Add(ActionRow("\uE72C", "Rebuild", "Make them again. Offline previews are kept.", "Rebuild previews", () => RunPreviewMaintenance(storageScope, true)));
        body.Children.Add(ActionRow("\uE74D", "Clear", "They come back as you browse, or after Luma restarts. Drives must be connected.", "Clear selected previews", () => ClearScopedPreviews(storageScope)));
        await UpdateStats();
    }
    private string? storageScope;

    private Task BuildPrivacyPage(StackPanel body)
    {
        body.Children.Add(SettingRow("\uE72E", "Everything stays on this PC", "Luma has no account, no uploads and no usage tracking.", null));
        body.Children.Add(SettingRow("\uE707", "Map", "Works offline. Online map tiles load only after you allow them, and only until Luma closes.", null));
        body.Children.Add(ActionRow("\uE81C", "Recent searches", settings.RecentSearches.Count == 0 ? "None saved." : $"{settings.RecentSearches.Count} saved on this PC.", "Clear recent searches", () =>
        {
            settings.RecentSearches.Clear();
            settings.Save();
            return Task.CompletedTask;
        }));
        body.Children.Add(ActionRow("\uE8B7", "Luma's data", AppSettings.LocalRoot, "Open data folder", () => { OpenLink(AppSettings.LocalRoot); return Task.CompletedTask; }));
        body.Children.Add(ActionRow("\uE8C8", "Diagnostic info", "Copies version and counts, with personal paths removed. Nothing is sent.", "Copy diagnostic info (paths redacted)", CopyDiagnosticInfo));
        return Task.CompletedTask;
    }

    private Task BuildAboutPage(StackPanel body)
    {
        body.Children.Add(SettingRow("\uE946", $"Luma {AppSettings.Version}", "Your memories, calmly organized. Windows portable app, unsigned.", null));
        body.Children.Add(ActionRow("\uE896", "Updates", "Opens the releases page in your browser.", "Check for updates on GitHub", () => { OpenLink("https://github.com/smile-plzz/Luma-windows-software/releases/latest"); return Task.CompletedTask; }));
        body.Children.Add(ActionRow("\uED15", "Feedback", "Opens a GitHub issue for you to review before sending.", "Send feedback / Report a problem…", OpenFeedbackIssue));
        body.Children.Add(SettingRow("\uE707", "Town names", "From GeoNames (geonames.org), CC BY 4.0. Stored inside Luma and looked up on this PC.", null));
        return Task.CompletedTask;
    }

    // ---- Exclusions ----------------------------------------------------------------------

    private async Task BuildExclusionsPage(StackPanel body)
    {
        var rules = await catalog.ExclusionsAsync();
        var sources = await Task.Run(() => catalog.SourcesAsync());
        body.Children.Add(PageText("Excluded files are hidden and skipped when scanning. Your originals, tags and albums are not changed."));
        if (rules.Count == 0) body.Children.Add(PageText("No exclusions. Everything supported is included."));
        foreach (var rule in rules)
        {
            var root = sources.FirstOrDefault(s => s.Id == rule.SourceId)?.RootPath ?? "Saved source";
            var (glyph, kind, value) = rule.Kind switch
            {
                "type" => ("\uE7C3", "File type", $"{rule.Value} · all sources"),
                "source" => ("\uEDA2", "Source", root),
                _ => ("\uE8B7", "Folder", Path.Combine(root, rule.Value))
            };
            var restore = ActionButton("Restore", async () => await PageAction(async () =>
            {
                await Task.Run(() => catalog.SetExclusionAsync(rule, false));
                InvalidateMapCache(resetBackfillCheck: true);
                await LoadAlbums(); await Refresh();
                Notify("Visible again. A refresh also finds files that were skipped.", action: new("Refresh", () => Guard(() => RefreshSources(rule.Kind == "type" ? null : rule.SourceId), true)));
            }));
            AutomationProperties.SetName(restore, $"Restore {kind}: {value}");
            body.Children.Add(SettingRow(glyph, value, kind, restore));
        }

        body.Children.Add(PageHeading("Add an exclusion"));
        var type = new TextBox { PlaceholderText = ".jpg or .mp4", MaxLength = 20, MinWidth = 140 };
        AutomationProperties.SetAutomationId(type, "ExcludedExtension");
        AutomationProperties.SetName(type, "File type to exclude");
        body.Children.Add(SettingRow("\uE7C3", "File type", "Hidden across every folder and drive.", Pair(type, ActionButton("Exclude file type", async () => await PageAction(async () =>
        {
            var extension = type.Text.Trim().ToLowerInvariant();
            if (!extension.StartsWith('.')) extension = "." + extension;
            if (extension.Length < 2 || !extension[1..].All(char.IsAsciiLetterOrDigit)) { Notify("Enter a file type such as .jpg or .mp4.", true); return; }
            await ConfirmExclusion(new("type", "", extension));
        })))));
        if (sources.Count == 0) return;

        body.Children.Add(ActionRow("\uE8B7", "Folder", "A folder inside something you already added, with its subfolders.", "Exclude a folder…", async () =>
        {
            var folder = await PickFolder();
            if (folder is null) return;
            var source = sources.OrderByDescending(s => s.RootPath.Length).FirstOrDefault(s =>
                folder.Equals(Path.TrimEndingDirectorySeparator(s.RootPath), StringComparison.OrdinalIgnoreCase)
                || folder.StartsWith(Path.TrimEndingDirectorySeparator(s.RootPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (source is null) { Notify("Choose a folder inside one you added to Luma.", true); return; }
            var relative = Path.GetRelativePath(source.RootPath, folder);
            await ConfirmExclusion(new(relative == "." ? "source" : "folder", source.Id, relative == "." ? "" : relative));
        }));
        var labels = await catalog.SourceLabelsAsync();
        var picker = new ComboBox { ItemsSource = sources.Select(s => new SourceChoice(s.Id, SourceName(s, labels), s.IsOnline, s.RootPath)).ToList(), SelectedIndex = 0, MaxWidth = 200 };
        AutomationProperties.SetName(picker, "Source to exclude");
        body.Children.Add(SettingRow("\uEDA2", "Whole folder or drive", "Hidden, and skipped when scanning.", Pair(picker, ActionButton("Exclude selected source",
            async () => await PageAction(() => ConfirmExclusion(new("source", ((SourceChoice)picker.SelectedItem).Id!, "")))))));
    }

    private static StackPanel Pair(FrameworkElement first, FrameworkElement second)
    {
        var pair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pair.Children.Add(first);
        pair.Children.Add(second);
        return pair;
    }

    // ---- Tags ----------------------------------------------------------------------------

    private Task OpenTagManager() => OpenPage(PageTags);

    private async Task BuildTagsPage(StackPanel body)
    {
        var tags = await catalog.GetTagsWithCountsAsync();
        body.Children.Add(PageText(tags.Count == 0
            ? "No tags yet. Select photos, open Details and add a tag."
            : "Changes apply everywhere the tag is used. To merge two tags, rename one to match the other."));
        foreach (var tag in tags)
        {
            var rename = ActionButton("Rename", async () => await PageAction(async () =>
            {
                var name = await Prompt("Rename tag", $"New name for '{tag.Tag}'. An existing name merges the two tags.", tag.Tag);
                if (string.IsNullOrWhiteSpace(name) || name == tag.Tag) return;
                await catalog.RenameTagAsync(tag.Tag, name);
                await Refresh();
            }));
            AutomationProperties.SetName(rename, "Rename tag " + tag.Tag);
            var delete = ActionButton("Delete", async () => await PageAction(async () =>
            {
                if (!await Confirm("Delete tag?", $"Remove tag '{tag.Tag}' from {tag.Count} items?", "Delete")) return;
                await catalog.DeleteTagAsync(tag.Tag);
                await Refresh();
            }));
            AutomationProperties.SetName(delete, "Delete tag " + tag.Tag);
            body.Children.Add(SettingRow("\uE8EC", tag.Tag, $"{tag.Count:N0} {(tag.Count == 1 ? "item" : "items")}", Pair(rename, delete)));
        }
    }

    // ---- Duplicates ----------------------------------------------------------------------

    private async Task OpenDuplicatesFinder()
    {
        var source = SelectedSource;
        try
        {
            await RunLockedAsync(
                "Scanning for duplicates",
                "Comparing file sizes and computing content hashes for matching candidates…",
                async (_, ct) => duplicates = await Task.Run(() => catalog.FindDuplicatesAsync(source, ct), ct),
                cancellable: true);
        }
        catch (OperationCanceledException) { Notify("Stopped looking for duplicates."); return; }
        if (duplicates.Count == 0) { Notify("No duplicates found."); return; }
        await OpenPage(PageDuplicates);
    }

    private Task BuildDuplicatesPage(StackPanel body)
    {
        const int most = 50;
        var reclaim = duplicates.Sum(d => d.FileLength * (d.Items.Count - 1)) / 1048576d;
        body.Children.Add(PageText($"{duplicates.Count:N0} sets of identical files, using {reclaim:N1} MB more than needed. Luma does not delete any of them. Use Reveal to review a copy in Explorer."
            + (duplicates.Count > most ? $" Showing the first {most}." : "")));
        foreach (var group in duplicates.Take(most))
        {
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(new TextBlock { Text = $"{group.Items.Count} copies · {group.FormattedSize} each", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            foreach (var item in group.Items)
            {
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var path = new TextBlock { Text = item.RelativePath, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                ToolTipService.SetToolTip(path, item.RelativePath);
                row.Children.Add(path);
                var reveal = ActionButton("Reveal", () =>
                {
                    try { ShellFiles.RevealInExplorer(Resolve(item)); } catch (Exception ex) { Notify(ex.Message, true); }
                });
                AutomationProperties.SetName(reveal, "Reveal " + item.RelativePath);
                Grid.SetColumn(reveal, 1);
                row.Children.Add(reveal);
                content.Children.Add(row);
            }
            body.Children.Add(Card(content));
        }
        return Task.CompletedTask;
    }
}
