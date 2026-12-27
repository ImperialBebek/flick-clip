using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace Flick.App.Helpers;

public static class ThemeHelper
{
    public static ElementTheme ParseTheme(string? preference) => preference switch
    {
        "Dark" => ElementTheme.Dark,
        "Light" => ElementTheme.Light,
        _ => ElementTheme.Default
    };

    public static void ApplyTheme(FrameworkElement root, AppWindow? appWindow, string preference)
    {
        var theme = ParseTheme(preference);
        root.RequestedTheme = theme;

        if (appWindow?.TitleBar is not AppWindowTitleBar titleBar)
            return;

        bool isDark = root.ActualTheme == ElementTheme.Dark;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = isDark
            ? Color.FromArgb(255, 237, 236, 232)
            : Color.FromArgb(255, 28, 28, 32);
        titleBar.ButtonInactiveForegroundColor = isDark
            ? Color.FromArgb(255, 141, 144, 152)
            : Color.FromArgb(255, 110, 110, 118);
        titleBar.ButtonHoverBackgroundColor = isDark
            ? Color.FromArgb(32, 255, 255, 255)
            : Color.FromArgb(24, 0, 0, 0);
        titleBar.ButtonHoverForegroundColor = isDark ? Colors.White : Colors.Black;
        titleBar.ButtonPressedBackgroundColor = isDark
            ? Color.FromArgb(48, 255, 255, 255)
            : Color.FromArgb(40, 0, 0, 0);
    }
}
