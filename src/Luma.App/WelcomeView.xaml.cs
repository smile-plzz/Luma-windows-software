using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Luma.App;

/// <summary>First run in three steps: add a folder, choose a look, browse while Luma scans.</summary>
public sealed partial class WelcomeView : UserControl
{
    private static readonly string[] Layouts = ["Adaptive", "Uniform", "Moments"];
    private static readonly string[] Themes = ["Default", "Light", "Dark"];
    private bool preparing = true;

    /// <summary>Asks for a folder to add. The argument is a path, or null to show the folder picker.</summary>
    public event EventHandler<string?>? FolderRequested;
    public event EventHandler<string>? LayoutChosen, ThemeChosen;
    public event EventHandler? Finished;

    public WelcomeView() => InitializeComponent();

    public void Start(string layout, string theme)
    {
        preparing = true;
        LayoutChoice.SelectedIndex = Math.Max(0, Array.IndexOf(Layouts, layout));
        ThemeChoice.SelectedIndex = Math.Max(0, Array.IndexOf(Themes, theme));
        preparing = false;
        PicturesButton.Visibility = Directory.Exists(Pictures) ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(PicturesButton, Pictures);
        Show(1, "Welcome to Luma", "Choose where your photos and videos are. Luma only reads them. Nothing is moved, copied or uploaded.");
    }

    public void ShowLook() => Show(2, "Choose a look", "Luma is already scanning. You can change this any time.");

    public void SetProgress(string text, bool working)
    {
        ProgressText.Text = text;
        Ring.IsActive = working;
        Ring.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string Pictures => AppSettings.IsSmokeTest ? Path.Combine(AppSettings.LocalRoot, "Fixture originals") : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);

    private void Show(int step, string title, string body)
    {
        StepText.Text = $"Step {step} of 3";
        TitleText.Text = title;
        BodyText.Text = body;
        FolderStep.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        LookStep.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        ScanStep.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayout();
        var focus = step == 1 ? FolderStep : step == 2 ? LookStep : ScanStep;
        (Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(focus) as Control)?.Focus(FocusState.Programmatic);
    }

    private void PicturesClicked(object sender, RoutedEventArgs e) => FolderRequested?.Invoke(this, Pictures);
    private void ChooseClicked(object sender, RoutedEventArgs e) => FolderRequested?.Invoke(this, null);
    private void ContinueClicked(object sender, RoutedEventArgs e) => Show(3, "You can start now", "Photos appear as they are found. Progress stays in the bottom left corner.");
    private void FinishClicked(object sender, RoutedEventArgs e) => Finished?.Invoke(this, EventArgs.Empty);
    private void LayoutPicked(object sender, SelectionChangedEventArgs e) { if (!preparing && LayoutChoice.SelectedIndex >= 0) LayoutChosen?.Invoke(this, Layouts[LayoutChoice.SelectedIndex]); }
    private void ThemePicked(object sender, SelectionChangedEventArgs e) { if (!preparing && ThemeChoice.SelectedIndex >= 0) ThemeChosen?.Invoke(this, Themes[ThemeChoice.SelectedIndex]); }
}
