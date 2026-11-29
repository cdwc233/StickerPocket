using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Windows.UI;

namespace StickerPocket;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Title = "表情口袋 · StickerPocket";
        RootLayout.RequestedTheme = ((App)Application.Current).Settings.ToElementTheme();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;
        }

        RootLayout.Loaded += (_, _) => ApplyTitleBarColors();
        RootLayout.ActualThemeChanged += (_, _) => ApplyTitleBarColors();
        ApplyTitleBarColors();

        AppWindow.Resize(new SizeInt32(1280, 860));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var x = Math.Max(0, (area.WorkArea.Width - 1280) / 2);
        var y = Math.Max(0, (area.WorkArea.Height - 860) / 2);
        AppWindow.Move(new PointInt32(x, y));
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootLayout.RequestedTheme = theme;
    }

    private void ApplyTitleBarColors()
    {
        var titleBar = AppWindow.TitleBar;
        var isDark = RootLayout.ActualTheme switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
        };

        var transparent = Color.FromArgb(0, 0, 0, 0);
        var foreground = isDark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 24, 24, 24);
        var inactive = isDark ? Color.FromArgb(255, 150, 150, 150) : Color.FromArgb(255, 120, 120, 120);
        var hover = isDark ? Color.FromArgb(38, 255, 255, 255) : Color.FromArgb(18, 0, 0, 0);
        var pressed = isDark ? Color.FromArgb(56, 255, 255, 255) : Color.FromArgb(28, 0, 0, 0);

        titleBar.ButtonBackgroundColor = transparent;
        titleBar.ButtonInactiveBackgroundColor = transparent;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonPressedBackgroundColor = pressed;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = inactive;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
    }
}
