using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace Luma.App;

/// <summary>Text sizes for controls built in code. Keep in step with the scale in App.xaml.</summary>
public static class LumaType
{
    public const double Caption = 12;
    public const double Body = 14;
    public const double Title = 20;
    public const double Display = 28;
}

public static class LumaTitleBar
{
    /// <summary>
    /// Colors the standard Windows title bar to match the app theme. The system caption buttons stay
    /// (decision D-14), and high contrast keeps the user's own colors.
    /// </summary>
    public static void Apply(AppWindow window, ElementTheme theme)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var bar = window.TitleBar;
        if (new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
        {
            bar.ResetToDefault();
            return;
        }
        var dark = theme == ElementTheme.Dark;
        var surface = dark ? Color.FromArgb(255, 31, 31, 31) : Color.FromArgb(255, 243, 243, 243);
        var text = dark ? Colors.White : Colors.Black;
        var muted = dark ? Color.FromArgb(255, 160, 160, 160) : Color.FromArgb(255, 110, 110, 110);
        var hover = dark ? Color.FromArgb(255, 51, 51, 51) : Color.FromArgb(255, 229, 229, 229);
        var pressed = dark ? Color.FromArgb(255, 64, 64, 64) : Color.FromArgb(255, 216, 216, 216);
        bar.BackgroundColor = bar.InactiveBackgroundColor = surface;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = surface;
        bar.ForegroundColor = bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = text;
        bar.InactiveForegroundColor = bar.ButtonInactiveForegroundColor = muted;
        bar.ButtonHoverBackgroundColor = hover;
        bar.ButtonPressedBackgroundColor = pressed;
    }
}
