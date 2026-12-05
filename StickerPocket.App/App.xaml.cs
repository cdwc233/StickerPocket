using StickerPocket.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace StickerPocket;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        Library = new LibraryStore(DataDirectory);
        Settings = AppSettings.Load(DataDirectory);
    }

    public string DataDirectory { get; } = AppPaths.ResolveDataDirectory();

    public LibraryStore Library { get; }

    public AppSettings Settings { get; }

    public MainWindow? MainWindow { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        ApplyAccent();
        MainWindow = new MainWindow();
        MainWindow.Activate();
    }

    /// <summary>运行时切换主题色：覆盖资源、换新框架样式字典并重建页面，无需重启。</summary>
    public void ApplyAccentLive()
    {
        ApplyAccent();
        ResetControlsResources();
        MainWindow?.ReloadContent();
    }

    /// <summary>
    /// 框架默认样式来自合并进来的 XamlControlsResources，它在首次使用时会把强调色画刷定下来；
    /// 换一个全新实例，避免框架层继续用旧画刷。
    /// </summary>
    private void ResetControlsResources()
    {
        var merged = Resources.MergedDictionaries;
        for (var index = 0; index < merged.Count; index++)
        {
            if (merged[index] is not Microsoft.UI.Xaml.Controls.XamlControlsResources) continue;
            merged[index] = new Microsoft.UI.Xaml.Controls.XamlControlsResources();
            return;
        }
    }

    /// <summary>
    /// WinUI 3 的 XamlControlsResources 没有主题色属性，只能在应用级资源里覆盖主题色相关的键；
    /// 设为「跟随 Windows」时移除覆盖，交回框架默认值。
    /// 键必须写成 Color（写成 SolidColorBrush 不生效），且框架的默认填充色在深色主题下取
    /// SystemAccentColorLight2、浅色主题下取 SystemAccentColorDark1，所以这两个键直接用原色，
    /// 其余档位再向白/向黑混合，供悬停、按下等状态使用。
    /// </summary>
    public void ApplyAccent()
    {
        if (!AccentPalette.TryParse(Settings.AccentColor, out var accent))
        {
            foreach (var key in AccentKeys) Resources.Remove(key);
            return;
        }

        Resources["SystemAccentColor"] = accent;
        Resources["SystemAccentColorLight1"] = AccentPalette.Mix(accent, 0.12, lighten: true);
        Resources["SystemAccentColorLight2"] = accent;
        Resources["SystemAccentColorLight3"] = AccentPalette.Mix(accent, 0.24, lighten: true);
        Resources["SystemAccentColorDark1"] = accent;
        Resources["SystemAccentColorDark2"] = AccentPalette.Mix(accent, 0.12, lighten: false);
        Resources["SystemAccentColorDark3"] = AccentPalette.Mix(accent, 0.24, lighten: false);

        // 按钮等填充：常态 / 悬停 / 按下
        Resources["AccentFillColorDefaultBrush"] = new SolidColorBrush(accent);
        Resources["AccentFillColorSecondaryBrush"] =
            new SolidColorBrush(AccentPalette.Mix(accent, 0.12, lighten: true));
        Resources["AccentFillColorTertiaryBrush"] =
            new SolidColorBrush(AccentPalette.Mix(accent, 0.12, lighten: false));

        // 文字与描边：靠透明度表达层级，浅色深色主题下都成立
        Resources["AccentTextFillColorPrimaryBrush"] = new SolidColorBrush(accent);
        Resources["AccentTextFillColorSecondaryBrush"] =
            new SolidColorBrush(AccentPalette.WithAlpha(accent, 217));
        Resources["AccentTextFillColorTertiaryBrush"] =
            new SolidColorBrush(AccentPalette.WithAlpha(accent, 166));
        Resources["AccentControlElevationBorderBrush"] =
            new SolidColorBrush(AccentPalette.WithAlpha(accent, 89));
    }

    private static readonly string[] AccentKeys =
    {
        "SystemAccentColor",
        "SystemAccentColorLight1",
        "SystemAccentColorLight2",
        "SystemAccentColorLight3",
        "SystemAccentColorDark1",
        "SystemAccentColorDark2",
        "SystemAccentColorDark3",
        "AccentFillColorDefaultBrush",
        "AccentFillColorSecondaryBrush",
        "AccentFillColorTertiaryBrush",
        "AccentTextFillColorPrimaryBrush",
        "AccentTextFillColorSecondaryBrush",
        "AccentTextFillColorTertiaryBrush",
        "AccentControlElevationBorderBrush",
    };
}
