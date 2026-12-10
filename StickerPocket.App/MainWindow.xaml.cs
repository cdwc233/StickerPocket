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
        PageHost.Content = new Views.LibraryPage();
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

        // 默认 1500×1000，屏幕不够大时收缩到工作区并居中。
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var width = Math.Min(1500, area.WorkArea.Width);
        var height = Math.Min(1000, area.WorkArea.Height);
        AppWindow.Resize(new SizeInt32(width, height));
        var x = Math.Max(0, (area.WorkArea.Width - width) / 2);
        var y = Math.Max(0, (area.WorkArea.Height - height) / 2);
        AppWindow.Move(new PointInt32(x, y));
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootLayout.RequestedTheme = theme;
    }

    /// <summary>
    /// 重建页面：控件样式里的强调色画刷在创建时就固定了，改资源不会让已存在的控件变色，
    /// 只能让它们重新创建。重建时保留当前所在的导航分区。
    /// </summary>
    public void ReloadContent()
    {
        var section = (PageHost.Content as Views.LibraryPage)?.CurrentSection;
        PageHost.Content = new Views.LibraryPage(section);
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
