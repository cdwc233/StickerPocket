using System.Diagnostics;
using System.IO.Compression;
using StickerPocket.Core;
using StickerPocket.Core.Telegram;
using StickerPocket.Core.WeChat;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace StickerPocket.Views;

public sealed partial class LibraryPage : Page
{
    private readonly LibraryStore _store;
    private readonly AdbService _adb = new();
    private readonly QqSyncService _qqService;
    private readonly PcQqImportService _pcQqService = new();
    private readonly WeChatImportService _wechatService = new();
    private readonly DouyinEmojiService _douyinService = new();
    private readonly TelegramImportService _telegramService = new();
    private readonly OcrService _ocr = new();
    private readonly OcrIndexService _ocrIndexer;
    private readonly ImageTagService _tagger = new();
    private readonly TagIndexService _tagIndexer;
    private readonly DispatcherTimer _deviceTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Dictionary<string, LibraryItem> _byId = new();
    private List<LibraryItem> _items = new();
    private readonly HashSet<string> _selected = new();
    private string _sourceFilter = "all";
    private bool _filterSync;
    private string _query = "";
    private string _emptyAction = "search";
    private bool _starredOnly;
    private bool _selectMode;
    private bool _loaded;
    private bool _syncing;
    private bool _deviceRefreshing;
    private bool _adbAvailable;
    private string? _detectedAdbPath;
    private bool _phoneDeviceReady;
    private bool _phoneDialogOpen;
    private bool _phoneAccountUpdating;
    private bool _ocrRunning;
    private bool _ocrLoading;
    private bool _tagRunning;
    private bool _tagLoading;
    private bool _themeSyncing;
    private string? _ocrLoadError;
    private string? _tagLoadError;
    private bool _updatingTagFilter;
    private string _tagFilter = "";
    private CancellationTokenSource? _ocrCts;
    private CancellationTokenSource? _tagCts;
    private int _noticeVersion;
    private LibraryItem? _lightboxItem;
    private bool _tagEditorOpen;
    private bool _ocrEditorOpen;
    private readonly string? _initialSection;
    private const string CustomAccentKey = "custom";

    public LibraryPage()
    {
        InitializeComponent();
        _store = ((App)Application.Current).Library;
        _adb.SelectedPath = ((App)Application.Current).Settings.AdbPath;
        _qqService = new QqSyncService(_adb);
        _ocrIndexer = new OcrIndexService(_store, _ocr);
        _tagIndexer = new TagIndexService(_store, _tagger);
        Loaded += OnLoaded;
    }

    /// <summary>重建页面时沿用原来的导航分区，避免被弹回表情库。</summary>
    public LibraryPage(string? initialSection)
    {
        InitializeComponent();
        _store = ((App)Application.Current).Library;
        _adb.SelectedPath = ((App)Application.Current).Settings.AdbPath;
        _qqService = new QqSyncService(_adb);
        _ocrIndexer = new OcrIndexService(_store, _ocr);
        _tagIndexer = new TagIndexService(_store, _tagger);
        _initialSection = initialSection;
        Loaded += OnLoaded;
    }

    public string? CurrentSection { get; private set; }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;

        await _store.LoadAsync();
        _items = _store.Data.Items;
        IndexItems();

        if (!string.IsNullOrEmpty(_store.LoadWarning))
        {
            ShowNotice(_store.LoadWarning, InfoBarSeverity.Warning);
        }

        var version = typeof(App).Assembly.GetName().Version;
        AboutVersionText.Text = $"版本 {version?.ToString(3) ?? "1.0.0"}";
        AboutDataPathText.Text = _store.DataDirectory;

        var app = (App)Application.Current;
        _themeSyncing = true;
        ThemeRadio.SelectedIndex = app.Settings.Theme switch
        {
            "light" => 1,
            "dark" => 2,
            _ => 0,
        };
        OcrEnabledSwitch.IsOn = app.Settings.OcrEnabled;
        TagEnabledSwitch.IsOn = app.Settings.TaggingEnabled;
        _themeSyncing = false;
        UpdateAdbUi();
        BuildAccentSwatches();

        RefreshAll();
        SelectSection(_initialSection ?? (_items.Count == 0 ? "import" : "library"));
        _deviceTimer.Tick += OnDeviceTimerTick;
        _deviceTimer.Start();
        _ = RefreshDeviceAsync();
        await RefreshSourcesAsync();
    }

    private async void OnDeviceTimerTick(object? sender, object e)
    {
        await RefreshDeviceAsync();
    }

    private async Task RefreshDeviceAsync()
    {
        if (_deviceRefreshing || _syncing) return;
        _deviceRefreshing = true;
        UpdatePhoneDeviceUi();
        try
        {
            AdbInfo adb;
            try
            {
                adb = await _adb.DetectAsync();
                _adbAvailable = true;
                _detectedAdbPath = adb.Path;
                SettingsAdbStatus.Text = "ADB 可用";
                SettingsAdbDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                SettingsAdbDetail.Text = $"{adb.Version}{Environment.NewLine}{adb.Path}";
                SetAdbChip("本机 ADB 可用", Microsoft.UI.Colors.LimeGreen, $"{adb.Version}{Environment.NewLine}{adb.Path}");
            }
            catch (InvalidOperationException error)
            {
                _adbAvailable = _phoneDeviceReady = false;
                SettingsAdbStatus.Text = "ADB 不可用";
                SettingsAdbDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Tomato);
                SettingsAdbDetail.Text = error.Message;
                SetAdbChip("本机 ADB 不可用", Microsoft.UI.Colors.Tomato, error.Message);
                SetDeviceChip("设备未检测", Microsoft.UI.Colors.Goldenrod, "请在设置中配置 ADB");
                return;
            }

            var (_, devices) = await _adb.ListDevicesAsync();
            var device = AdbService.PickDevice(devices);
            _phoneDeviceReady = device.State == "device";
            if (!_phoneDeviceReady)
                throw new InvalidOperationException(device.State == "unauthorized" ? "手机未授权 USB 调试" : "设备 offline");
            SetDeviceChip($"{device.Model ?? "Android"} 已连接", Microsoft.UI.Colors.LimeGreen, device.Serial);
        }
        catch (Exception error)
        {
            _phoneDeviceReady = false;
            var title = error switch
            {
                AdbException => "检测设备失败",
                _ when error.Message.Contains("未授权") => "手机未授权",
                _ when error.Message.Contains("offline", StringComparison.OrdinalIgnoreCase) => "设备离线",
                _ => "设备未连接",
            };
            SetDeviceChip(title, Microsoft.UI.Colors.Goldenrod, error.Message);
        }
        finally
        {
            _deviceRefreshing = false;
            UpdatePhoneDeviceUi();
        }
    }

    private void UpdatePhoneDeviceUi()
    {
        var busy = _syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading || _deviceRefreshing;
        PhoneImportDialog.IsPrimaryButtonEnabled = _phoneDeviceReady && !busy;
        OpenDeveloperSettingsButton.IsEnabled = _phoneDeviceReady && !busy;
        RefreshDeviceButton.IsEnabled = !busy;
        ChooseAdbButton.IsEnabled = !busy;
        ClearAdbButton.IsEnabled = !busy;
        SettingsAdbRefreshButton.IsEnabled = !busy;
    }

    private void SetAdbChip(string text, Windows.UI.Color color, string? tooltip = null)
    {
        LocalAdbText.Text = text;
        LocalAdbDot.Fill = new SolidColorBrush(color);
        ToolTipService.SetToolTip(LocalAdbChip, tooltip);
    }

    private void SetPhoneHint(string? text)
    {
        PhoneConnectionHint.Text = text ?? "";
        PhoneConnectionHint.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetDeviceChip(string text, Windows.UI.Color color, string? tooltip)
    {
        DeviceText.Text = text;
        DeviceDot.Fill = new SolidColorBrush(color);
        ToolTipService.SetToolTip(DeviceChip, tooltip ?? "");
    }

    private async void OnPhoneImportClick(object sender, RoutedEventArgs e)
    {
        if (_syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading || _phoneDialogOpen) return;

        _phoneDialogOpen = true;
        PhoneImportDialog.IsPrimaryButtonEnabled = false;
        OpenDeveloperSettingsButton.IsEnabled = false;
        SetPhoneHint(null);
        try
        {
            PhoneImportDialog.XamlRoot = XamlRoot;
            var showTask = PhoneImportDialog.ShowAsync();
            await RefreshDeviceAsync();
            if (_phoneDeviceReady) await RefreshPhoneAccountsAsync();
            if (await showTask == ContentDialogResult.Primary) await ReadPhoneStickersAsync();
        }
        catch (Exception error)
        {
            ShowNotice($"无法打开手机 QQ 导入弹窗：{error.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _phoneDialogOpen = false;
        }
    }

    private async void OnRefreshDeviceClick(object sender, RoutedEventArgs e)
    {
        if (_deviceRefreshing) return;
        SetPhoneHint(null);
        _adb.ResetDetection();
        await RefreshDeviceAsync();
    }

    private async void OnRefreshAdbClick(object sender, RoutedEventArgs e)
    {
        SettingsAdbMessage.Text = "";
        _adb.ResetDetection();
        await RefreshDeviceAsync();
    }

    private async void OnChooseAdbClick(object sender, RoutedEventArgs e)
    {
        SettingsAdbMessage.Text = "";
        var path = await PickAdbFileAsync();
        if (path == null) return;

        try
        {
            await _adb.ValidateAsync(path);
            SaveAdbPath(path);
            SettingsAdbMessage.Text = "已选择本地 ADB。";
            UpdateAdbUi();
            await RefreshDeviceAsync();
        }
        catch (Exception error) { SettingsAdbMessage.Text = $"选择失败：{error.Message}"; }
    }

    private async void OnClearAdbClick(object sender, RoutedEventArgs e)
    {
        SettingsAdbMessage.Text = "";
        try
        {
            SaveAdbPath(null);
            SettingsAdbMessage.Text = "已清除手动选择，恢复自动检测。";
            UpdateAdbUi();
            await RefreshDeviceAsync();
        }
        catch (Exception error) { SettingsAdbMessage.Text = $"清除失败：{error.Message}"; }
    }

    /// <summary>没有手动指定过 ADB 时，「清除手动选择」无事可做，直接隐藏。</summary>
    private void UpdateAdbUi()
    {
        var configured = ((App)Application.Current).Settings.AdbPath;
        ClearAdbButton.Visibility = string.IsNullOrWhiteSpace(configured)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    /// <summary>
    /// 文件选择框的起始目录：已手动指定的 → 已检测到的 adb 所在目录 → 常见的 platform-tools 目录。
    /// </summary>
    private string? SuggestAdbFolder()
    {
        var configured = ((App)Application.Current).Settings.AdbPath;
        var configuredDirectory = string.IsNullOrWhiteSpace(configured) ? null : Path.GetDirectoryName(configured);
        if (!string.IsNullOrWhiteSpace(configuredDirectory) && Directory.Exists(configuredDirectory))
        {
            return configuredDirectory;
        }

        if (!string.IsNullOrWhiteSpace(_detectedAdbPath))
        {
            var detectedDirectory = Path.GetDirectoryName(_detectedAdbPath);
            if (!string.IsNullOrWhiteSpace(detectedDirectory) && Directory.Exists(detectedDirectory))
            {
                return detectedDirectory;
            }
        }

        return AdbService.CandidateDirectories().FirstOrDefault(Directory.Exists);
    }

    private async Task<string?> PickAdbFileAsync()
    {
        var window = ((App)Application.Current).MainWindow;
        if (window == null) return null;

        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id)
        {
            Title = "选择 adb.exe（Android SDK Platform-Tools 目录下）",
            CommitButtonText = "使用此文件",
            SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
        };
        picker.FileTypeChoices.Add("ADB 可执行文件", new List<string> { ".exe" });

        var suggested = SuggestAdbFolder();
        if (!string.IsNullOrWhiteSpace(suggested)) picker.SuggestedFolder = suggested;

        var result = await picker.PickSingleFileAsync();
        return result?.Path;
    }

    private void SaveAdbPath(string? path)
    {
        var app = (App)Application.Current;
        var previous = app.Settings.AdbPath;
        app.Settings.AdbPath = path;
        try { app.Settings.Save(app.DataDirectory); }
        catch { app.Settings.AdbPath = previous; throw; }
        _adb.SelectedPath = path;
        _adb.ResetDetection();
    }

    /* ------------------------------------------------------------------ */
    /* 表情来源：QQ / 微信的目录与账号                                      */
    /* ------------------------------------------------------------------ */

    private List<PcQqSource> _qqSources = new();
    private List<WeChatAccount> _wechatAccounts = new();
    private TelegramSourceProbe? _telegramProbe;
    private bool _sourceUiUpdating;

    private async Task RefreshSourcesAsync()
    {
        var settings = ((App)Application.Current).Settings;
        var (qq, wechat) = await Task.Run(() => (
            _pcQqService.FindSources(settings.PcQqDirectory),
            WeChatPaths.FindAccounts(settings.WeChatDirectory)));

        _qqSources = qq;
        _wechatAccounts = wechat;
        UpdateSourceUi();
        await RefreshTelegramSourceAsync();
    }

    /// <summary>探测 Telegram 本地数据，更新设置页里的状态；不阻断导入。</summary>
    private async Task RefreshTelegramSourceAsync()
    {
        var settings = ((App)Application.Current).Settings;
        TelegramSourceProbe? probe = null;
        try
        {
            probe = await Task.Run(() => _telegramService.Find(settings.TelegramDirectory));
        }
        catch
        {
            // 探测失败按未找到处理，导入时再给出具体原因。
        }

        _telegramProbe = probe;
        var configured = string.IsNullOrWhiteSpace(settings.TelegramDirectory) ? "自动探测" : "手动指定";
        TelegramSettingsDot.Fill = new SolidColorBrush(
            probe == null ? Microsoft.UI.Colors.Tomato : Microsoft.UI.Colors.LimeGreen);
        TelegramSettingsStatus.Text = probe == null ? "未找到" : "已找到";
        TelegramSourcePath.Text = probe == null
            ? "未找到 Telegram 桌面版数据。请先在本机登录桌面版，或点「手动选择目录…」指定 tdata 目录。"
            : $"{configured}：{probe.TdataPath}";
    }

    private async Task<PcQqSource?> ResolveQqSourceAsync()
    {
        var settings = ((App)Application.Current).Settings;
        _qqSources = await Task.Run(() => _pcQqService.FindSources(settings.PcQqDirectory));
        UpdateSourceUi();

        return _qqSources.FirstOrDefault((source) =>
                   string.Equals(source.QqNumber, settings.PcQqAccount, StringComparison.OrdinalIgnoreCase))
               ?? OrderedQqSources(_qqSources).FirstOrDefault();
    }

    private async Task<WeChatAccount?> ResolveWeChatAccountAsync()
    {
        var settings = ((App)Application.Current).Settings;
        _wechatAccounts = await Task.Run(() => WeChatPaths.FindAccounts(settings.WeChatDirectory));
        UpdateSourceUi();

        return _wechatAccounts.FirstOrDefault((account) =>
                   string.Equals(account.Id, settings.WeChatAccount, StringComparison.OrdinalIgnoreCase))
               ?? _wechatAccounts.OrderByDescending(WeChatLastWriteUtc).FirstOrDefault();
    }

    private void UpdateSourceUi()
    {
        var settings = ((App)Application.Current).Settings;
        _sourceUiUpdating = true;
        try
        {
            // 没有手动目录时「清除手动目录」无事可做，直接隐藏，避免和「重新扫描」混淆
            QqResetButton.Visibility = string.IsNullOrWhiteSpace(settings.PcQqDirectory)
                ? Visibility.Collapsed
                : Visibility.Visible;
            WechatResetButton.Visibility = string.IsNullOrWhiteSpace(settings.WeChatDirectory)
                ? Visibility.Collapsed
                : Visibility.Visible;
            TelegramResetButton.Visibility = string.IsNullOrWhiteSpace(settings.TelegramDirectory)
                ? Visibility.Collapsed
                : Visibility.Visible;

            var qqOptions = OrderedQqSources(_qqSources)
                .Select((source) => new AccountOption(
                    source.QqNumber,
                    $"{source.QqNumber}（收藏 {source.FavoriteFileCount} 张）",
                    source.UserDirectory))
                .ToList();
            QqAccountBox.ItemsSource = qqOptions;
            QqAccountBox.SelectedItem =
                qqOptions.FirstOrDefault((option) =>
                    string.Equals(option.Id, settings.PcQqAccount, StringComparison.OrdinalIgnoreCase))
                ?? qqOptions.FirstOrDefault();

            SetSourceStatus(
                QqSourceDot,
                QqSourceStatus,
                qqOptions.Count,
                QqAccountBox.SelectedItem as AccountOption,
                QqSourcePath,
                settings.PcQqDirectory,
                "QQ 表情目录");
            PcQqAccountHint.Text = QqAccountBox.SelectedItem is AccountOption qq
                ? $"电脑 QQ 账号：{qq.Id}"
                : "电脑 QQ 账号：未找到，请在设置里指定目录";

            var wechatOptions = _wechatAccounts
                .OrderByDescending(WeChatLastWriteUtc)
                .Select((account) => new AccountOption(
                    account.Id,
                    $"{account.Id}（{ModifiedText(account.DbPath)}）",
                    account.Directory))
                .ToList();
            WechatAccountBox.ItemsSource = wechatOptions;
            WechatAccountBox.SelectedItem =
                wechatOptions.FirstOrDefault((option) =>
                    string.Equals(option.Id, settings.WeChatAccount, StringComparison.OrdinalIgnoreCase))
                ?? wechatOptions.FirstOrDefault();

            SetSourceStatus(
                WechatSourceDot,
                WechatSourceStatus,
                wechatOptions.Count,
                WechatAccountBox.SelectedItem as AccountOption,
                WechatSourcePath,
                settings.WeChatDirectory,
                "微信数据目录");
            WechatAccountHint.Text = WechatAccountBox.SelectedItem is AccountOption wechat
                ? $"微信账号：{wechat.Id}"
                : "微信账号：未找到，请在设置里指定目录";
        }
        finally
        {
            _sourceUiUpdating = false;
        }
    }

    private static void SetSourceStatus(
        Microsoft.UI.Xaml.Shapes.Ellipse dot,
        TextBlock status,
        int count,
        AccountOption? selected,
        TextBlock path,
        string? configured,
        string label)
    {
        dot.Fill = new SolidColorBrush(count > 0 ? Microsoft.UI.Colors.LimeGreen : Microsoft.UI.Colors.Tomato);
        status.Text = count > 0 ? $"已找到 {count} 个账号" : "未找到账号";

        if (selected != null)
        {
            path.Text = $"{(string.IsNullOrWhiteSpace(configured) ? "自动扫描" : "手动指定")}：{selected.Directory}";
        }
        else if (!string.IsNullOrWhiteSpace(configured))
        {
            path.Text = $"手动指定的目录里没有找到{label}：{configured}";
        }
        else
        {
            path.Text = $"自动扫描未找到{label}，请点击「手动选择目录…」。";
        }
    }

    /// <summary>电脑 QQ 账号排序：收藏多的排前面，数量相同时取最近活跃的。</summary>
    private static IEnumerable<PcQqSource> OrderedQqSources(IEnumerable<PcQqSource> sources) =>
        sources
            .OrderByDescending((source) => source.FavoriteFileCount)
            .ThenByDescending((source) => source.ModifiedAt);

    private static DateTime WeChatLastWriteUtc(WeChatAccount account)
    {
        try
        {
            return File.GetLastWriteTimeUtc(account.DbPath);
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static string ModifiedText(string path)
    {
        try
        {
            return $"{File.GetLastWriteTime(path):yyyy-MM-dd HH:mm} 更新";
        }
        catch
        {
            return "时间未知";
        }
    }

    private async void OnQqRescanClick(object sender, RoutedEventArgs e) => await RefreshSourcesAsync();

    private async void OnWechatRescanClick(object sender, RoutedEventArgs e) => await RefreshSourcesAsync();

    private async void OnQqChooseDirectoryClick(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync(
            "选择电脑 QQ 数据目录：QQ 号文件夹，或它的上级目录",
            SuggestSourceDirectory(true));
        if (folder != null) await SaveSourceDirectoryAsync(true, folder);
    }

    private async void OnWechatChooseDirectoryClick(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync(
            "选择微信数据目录：账号文件夹、xwechat_files，或它的上级目录",
            SuggestSourceDirectory(false));
        if (folder != null) await SaveSourceDirectoryAsync(false, folder);
    }

    private async void OnQqResetDirectoryClick(object sender, RoutedEventArgs e) =>
        await SaveSourceDirectoryAsync(true, null);

    private async void OnWechatResetDirectoryClick(object sender, RoutedEventArgs e) =>
        await SaveSourceDirectoryAsync(false, null);

    private async void OnTelegramRescanClick(object sender, RoutedEventArgs e) =>
        await RefreshTelegramSourceAsync();

    private async void OnTelegramChooseDirectoryClick(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync(
            "选择 Telegram 数据目录：tdata 或它的上级目录",
            SuggestTelegramDirectory());
        if (folder == null) return;

        await SaveTelegramDirectoryAsync(folder);
        if (_telegramProbe == null)
        {
            ShowNotice(
                $"在「{folder}」里没有找到 Telegram 的 tdata 数据，请选择包含 key_datas 的目录。",
                InfoBarSeverity.Warning);
        }
    }

    private async void OnTelegramResetDirectoryClick(object sender, RoutedEventArgs e)
    {
        await SaveTelegramDirectoryAsync(null);
        ShowNotice("已清除手动目录，恢复自动探测。", InfoBarSeverity.Informational);
    }

    private void OnQqAccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_sourceUiUpdating) return;
        if (QqAccountBox.SelectedItem is AccountOption option) SaveAccountChoice(true, option.Id);
    }

    private void OnWechatAccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_sourceUiUpdating) return;
        if (WechatAccountBox.SelectedItem is AccountOption option) SaveAccountChoice(false, option.Id);
    }

    private void SaveAccountChoice(bool isQq, string id)
    {
        var app = (App)Application.Current;
        if (isQq) app.Settings.PcQqAccount = id;
        else app.Settings.WeChatAccount = id;

        try
        {
            app.Settings.Save(app.DataDirectory);
        }
        catch (Exception error)
        {
            ShowNotice($"保存账号选择失败：{error.Message}", InfoBarSeverity.Error);
        }

        UpdateSourceUi();
    }

    /// <summary>保存手动指定的目录；换目录后原账号选择作废，重新扫描后默认取最近活跃的账号。</summary>
    private async Task SaveSourceDirectoryAsync(bool isQq, string? directory)
    {
        var app = (App)Application.Current;
        var previousDirectory = isQq ? app.Settings.PcQqDirectory : app.Settings.WeChatDirectory;
        var previousAccount = isQq ? app.Settings.PcQqAccount : app.Settings.WeChatAccount;

        if (isQq)
        {
            app.Settings.PcQqDirectory = directory;
            app.Settings.PcQqAccount = null;
        }
        else
        {
            app.Settings.WeChatDirectory = directory;
            app.Settings.WeChatAccount = null;
        }

        try
        {
            app.Settings.Save(app.DataDirectory);
        }
        catch (Exception error)
        {
            if (isQq)
            {
                app.Settings.PcQqDirectory = previousDirectory;
                app.Settings.PcQqAccount = previousAccount;
            }
            else
            {
                app.Settings.WeChatDirectory = previousDirectory;
                app.Settings.WeChatAccount = previousAccount;
            }

            ShowNotice($"保存路径失败：{error.Message}", InfoBarSeverity.Error);
            return;
        }

        await RefreshSourcesAsync();

        if (directory != null && (isQq ? _qqSources.Count : _wechatAccounts.Count) == 0)
        {
            ShowNotice(
                $"在「{directory}」里没有找到{(isQq ? "QQ 表情数据" : "微信数据")}。" +
                $"请确认选的是{(isQq ? "QQ 号文件夹或它的上级目录" : "账号文件夹、xwechat_files 或它的上级目录")}。",
                InfoBarSeverity.Warning);
        }
        else if (directory == null)
        {
            ShowNotice("已清除手动目录，恢复自动扫描。", InfoBarSeverity.Informational);
        }
    }

    /// <summary>
    /// 目录选择框的起始位置：优先已手动指定的目录，否则定位到扫描到的账号所在那一层，
    /// 这样打开就能直接看到全部账号，不必从「此电脑」一层层翻。
    /// </summary>
    private string? SuggestSourceDirectory(bool isQq)
    {
        var settings = ((App)Application.Current).Settings;
        var configured = isQq ? settings.PcQqDirectory : settings.WeChatDirectory;
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)) return configured;

        var accountDirectory = isQq
            ? _qqSources.FirstOrDefault()?.UserDirectory
            : _wechatAccounts.FirstOrDefault()?.Directory;
        if (string.IsNullOrWhiteSpace(accountDirectory)) return null;

        return Directory.GetParent(accountDirectory)?.FullName ?? accountDirectory;
    }

    private async Task<string?> PickFolderAsync(string title, string? suggestedFolder)
    {
        var window = ((App)Application.Current).MainWindow;
        if (window == null) return null;

        var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(window.AppWindow.Id)
        {
            Title = title,
            CommitButtonText = "使用此目录",
            SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
        };

        // SuggestedFolder 不会被"上次选中的目录"覆盖，每次打开都按我们的建议定位
        if (!string.IsNullOrWhiteSpace(suggestedFolder) && Directory.Exists(suggestedFolder))
        {
            picker.SuggestedFolder = suggestedFolder;
        }

        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }

    private async void OnOpenDeveloperSettingsClick(object sender, RoutedEventArgs e)
    {
        OpenDeveloperSettingsButton.IsEnabled = false;
        try
        {
            await _adb.OpenDeveloperSettingsAsync();
            SetPhoneHint("已在手机上打开开发者选项。请打开 USB 调试，然后重新检测。");
        }
        catch (Exception error)
        {
            SetPhoneHint($"无法打开开发者选项：{error.Message}");
        }
        finally
        {
            UpdatePhoneDeviceUi();
        }
    }

    private async Task ReadPhoneStickersAsync()
    {
        var suffix = SelectedPhoneAccountSuffix();
        await RunImportAsync("手机 QQ", async (cache, progress) =>
        {
            var result = await _qqService.SyncAsync(cache, progress, CancellationToken.None, suffix);
            _phoneDeviceReady = true;
            SetDeviceChip($"{result.DeviceModel ?? result.DeviceSerial ?? "Android"} 已连接",
                Microsoft.UI.Colors.LimeGreen, result.DeviceSerial);
            return (result.Duplicates, result.Skipped, result.Warnings);
        }, groupItems: true);
    }

    /// <summary>读取手机上的 QQ 账号列表，填充弹窗里的账号下拉框。</summary>
    private async Task RefreshPhoneAccountsAsync()
    {
        PhoneAccountBox.IsEnabled = false;
        PhoneAccountHint.Text = "正在读取手机 QQ 账号…";
        try
        {
            var selection = await _adb.RequireDeviceAsync();
            var accounts = await _qqService.DiscoverAccountsAsync(selection.Device.Serial);
            var total = accounts.Sum((account) => account.FavoriteCount);

            var options = new List<PhoneAccountOption>
            {
                new("", $"全部账号（收藏 {total} 张）", total),
            };
            options.AddRange(accounts.Select((account) => new PhoneAccountOption(
                account.Uin,
                $"{account.Uin}（收藏 {account.FavoriteCount} 张）",
                account.FavoriteCount)));

            var settings = ((App)Application.Current).Settings;
            _phoneAccountUpdating = true;
            try
            {
                PhoneAccountBox.ItemsSource = options;
                PhoneAccountBox.SelectedItem =
                    options.FirstOrDefault((option) =>
                        string.Equals(option.Uin, settings.PhoneQqAccount, StringComparison.Ordinal))
                    ?? options[0];
            }
            finally
            {
                _phoneAccountUpdating = false;
            }

            PhoneAccountBox.IsEnabled = true;
            PhoneAccountHint.Text = accounts.Count switch
            {
                0 => "没有读到手机 QQ 账号，导入时将读取全部收藏。",
                1 => "手机上只有 1 个 QQ 账号的收藏。表情包缓存为应用共用数据，不区分账号。",
                _ => $"检测到 {accounts.Count} 个 QQ 账号。收藏按账号区分；表情包缓存是应用共用数据，不区分账号。",
            };
        }
        catch (Exception error)
        {
            PhoneAccountHint.Text = $"读取账号失败：{error.Message}。导入时将读取全部收藏。";
        }
    }

    private void OnPhoneAccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_phoneAccountUpdating) return;
        if (PhoneAccountBox.SelectedItem is not PhoneAccountOption option) return;

        var app = (App)Application.Current;
        app.Settings.PhoneQqAccount = string.IsNullOrEmpty(option.Uin) ? null : option.Uin;
        try { app.Settings.Save(app.DataDirectory); }
        catch (Exception error)
        {
            ShowNotice($"保存账号选择失败：{error.Message}", InfoBarSeverity.Error);
        }
    }

    /// <summary>选中的账号对应的收藏文件名前缀；选「全部账号」时返回 null。</summary>
    private string? SelectedPhoneAccountSuffix()
    {
        if (PhoneAccountBox.SelectedItem is not PhoneAccountOption option) return null;
        if (string.IsNullOrEmpty(option.Uin)) return null;
        return option.Uin.Length >= 6 ? option.Uin[^6..] : option.Uin;
    }

    private async void OnWechatClick(object sender, RoutedEventArgs e)
    {
        await RunImportAsync("微信", async (cache, progress) =>
        {
            var account = await ResolveWeChatAccountAsync();
            if (account == null)
            {
                throw new InvalidOperationException(
                    "未找到微信 4.x 数据目录，请确认已在此电脑登录微信；" +
                    "若数据目录不在默认位置，请在「设置 → 表情来源」里手动指定。");
            }

            var result = await _wechatService.ImportAsync(cache, progress, CancellationToken.None, account);
            return (result.Duplicates, result.Skipped, result.Warnings);
        }, groupItems: true);
    }

    private async void OnPcQqClick(object sender, RoutedEventArgs e)
    {
        await RunImportAsync("电脑 QQ", async (cache, progress) =>
        {
            var source = await ResolveQqSourceAsync();
            if (source == null)
            {
                throw new InvalidOperationException(
                    "未找到电脑 QQ 的收藏表情目录。请先登录 QQNT 并收藏表情；" +
                    "若数据目录不在默认位置，请在「设置 → 表情来源」里手动指定。");
            }

            var result = await _pcQqService.ImportAsync(cache, progress, CancellationToken.None, source);
            return (result.Duplicates, result.Skipped, result.Warnings);
        });
    }

    private async void OnDouyinClick(object sender, RoutedEventArgs e)
    {
        await RunImportAsync("抖音", async (cache, progress) =>
        {
            var window = new DouyinImportWindow(cache);
            var result = await window.RunAsync();
            if (result == null) throw new OperationCanceledException();

            progress.Report(new SyncProgress(
                "douyin-save",
                $"已读取 {result.Added} 张抖音表情，正在准备候选列表…",
                result.Added,
                result.Added,
                result.Added,
                result.Duplicates,
                result.Skipped));

            return (result.Duplicates, result.Skipped, result.Warnings);
        });
    }

    private async void OnTelegramClick(object sender, RoutedEventArgs e)
    {
        var settings = ((App)Application.Current).Settings;
        var probe = await Task.Run(() => _telegramService.Find(settings.TelegramDirectory));
        if (probe == null)
        {
            var picked = await PickFolderAsync(
                "选择 Telegram 的 tdata 目录",
                SuggestTelegramDirectory());
            if (picked == null) return;

            await SaveTelegramDirectoryAsync(picked);
            var saved = ((App)Application.Current).Settings.TelegramDirectory;
            probe = await Task.Run(() => _telegramService.Find(saved));
            if (probe == null)
            {
                ShowNotice(
                    "所选目录里没有 Telegram 的 tdata 数据，请选择包含 key_datas 的目录。",
                    InfoBarSeverity.Warning);
                return;
            }
        }

        await RunImportAsync("Telegram", async (cache, progress) =>
        {
            // 动画贴纸交给应用内多路 WebView2 并行转码：窗口全部在屏幕外，用户只看顶部进度。
            // 池按需初始化：没有动画贴纸时不会创建任何窗口。
            var converter = new StickerTranscoderPool();
            try
            {
                var result = await _telegramService.ImportAsync(
                    cache,
                    progress,
                    CancellationToken.None,
                    ((App)Application.Current).Settings.TelegramDirectory,
                    converter);

                var failed = result.Missing + result.Unsupported + result.Invalid;
                return (result.Duplicates, failed, result.Warnings);
            }
            finally
            {
                converter.Shutdown();
            }
        }, groupItems: true);
    }

    private string? SuggestTelegramDirectory()
    {
        var settings = ((App)Application.Current).Settings;
        if (!string.IsNullOrWhiteSpace(settings.TelegramDirectory)
            && Directory.Exists(settings.TelegramDirectory))
        {
            return settings.TelegramDirectory;
        }

        return _telegramService.Find(null)?.TdataPath;
    }

    private async Task SaveTelegramDirectoryAsync(string? directory)
    {
        var app = (App)Application.Current;
        var previous = app.Settings.TelegramDirectory;
        app.Settings.TelegramDirectory = directory;
        try
        {
            app.Settings.Save(app.DataDirectory);
        }
        catch (Exception error)
        {
            app.Settings.TelegramDirectory = previous;
            ShowNotice($"保存路径失败：{error.Message}", InfoBarSeverity.Error);
            return;
        }

        await RefreshTelegramSourceAsync();
        UpdateSourceUi();
    }

    private async Task RunImportAsync(string source, Func<LibraryStore, IProgress<SyncProgress>,
        Task<(int Duplicates, int Skipped, List<string> Warnings)>> scan, bool groupItems = false)
    {
        if (!_loaded || _syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading) return;

        _syncing = true;
        WechatButton.IsEnabled = PcQqButton.IsEnabled = DouyinButton.IsEnabled = TelegramButton.IsEnabled = false;
        UpdateAiUi();
        ShowSyncBanner($"正在读取{source}并缓存候选表情…");
        var cache = new LibraryStore(Path.Combine(_store.DataDirectory, "import-cache", Guid.NewGuid().ToString("N")));
        try
        {
            await cache.LoadAsync();
            var (duplicates, skipped, warnings) = await scan(cache, new Progress<SyncProgress>(UpdateSyncProgress));
            var known = _store.Data.Items.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            duplicates += cache.Data.Items.RemoveAll(item => known.Contains(item.Id));
            var details = new List<string>();
            if (duplicates > 0) details.Add($"已跳过重复 {duplicates} 张");
            if (skipped > 0) details.Add($"未能读取 {skipped} 张");
            details.AddRange(warnings.Take(2));
            if (warnings.Count > 2) details.Add($"另有 {warnings.Count - 2} 条读取提示");

            if (cache.Data.Items.Count == 0)
            {
                ShowNotice(string.Join("\n", new[] { $"{source}没有新的可添加表情。" }.Concat(details)),
                    warnings.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
                return;
            }

            if (((App)Application.Current).Settings.TaggingEnabled)
            {
                UpdateSyncProgress(new SyncProgress("tag", "正在加载本地标签模型…"));
                try
                {
                    await _tagger.LoadAsync();
                    var progress = new Progress<TagProgress>(value => UpdateSyncProgress(new SyncProgress(
                        "tag", $"正在自动打标签… {value.Processed}/{value.Total}", value.Processed, value.Total)));
                    var result = await new TagIndexService(cache, _tagger).RunAsync(false, progress, CancellationToken.None);
                    if (result.Failed > 0) details.Add($"{result.Failed} 张未能自动打标签，仍可手动选择。");
                }
                catch (Exception)
                {
                    details.Add("自动打标签未完成，仍可预览和手动选择。");
                }
            }

            if (((App)Application.Current).Settings.OcrEnabled)
            {
                UpdateSyncProgress(new SyncProgress("ocr", "正在加载本地 OCR 模型…"));
                try
                {
                    await _ocr.LoadAsync();
                    var progress = new Progress<OcrProgress>(value => UpdateSyncProgress(new SyncProgress(
                        "ocr", $"正在识别表情文字… {value.Processed}/{value.Total}", value.Processed, value.Total)));
                    var result = await new OcrIndexService(cache, _ocr).RunAsync(false, progress, CancellationToken.None);
                    if (result.Failed > 0) details.Add($"{result.Failed} 张文字识别失败，仍可预览和选择。");
                }
                catch (Exception)
                {
                    details.Add("自动文字识别未完成，仍可预览和选择。");
                }
            }

            HideSyncBanner();
            var selected = await PickImportItemsAsync(source, cache.Data.Items, details, groupItems);
            if (selected.Count == 0) return;

            ShowSyncBanner("正在将选中的表情添加到表情库…");
            var added = await _store.AddFromCacheAsync(cache, selected);
            ClearSelection();
            _items = _store.Data.Items;
            IndexItems();
            if (added > 0) SelectSection("library");
            RefreshAll(preserveScroll: true);
            ShowNotice(added > 0 ? $"已从{source}添加 {added} 张表情。" : "没有新的表情需要添加。",
                added > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational, true);
        }
        catch (OperationCanceledException)
        {
            // 用户主动取消导入，不提示错误
        }
        catch (Exception error)
        {
            ShowNotice($"从{source}添加表情失败：{error.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            try { Directory.Delete(cache.DataDirectory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            _syncing = false;
            HideSyncBanner();
            WechatButton.IsEnabled = PcQqButton.IsEnabled = DouyinButton.IsEnabled = TelegramButton.IsEnabled = true;
            UpdateAiUi();
        }
    }

    private async Task<HashSet<string>> PickImportItemsAsync(string source, List<LibraryItem> items, List<string> details, bool groupItems)
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visible = items;
        var updating = false;
        var search = new AutoSuggestBox { PlaceholderText = "搜索识别文字、标签或名称…", QueryIcon = new SymbolIcon(Symbol.Find) };
        var tags = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, DisplayMemberPath = nameof(TagOption.Display) };
        var tagOptions = items.SelectMany(item => item.Tags).Distinct().OrderBy(tag => tag, StringComparer.CurrentCulture)
            .Select(tag => new TagOption(tag, tag));
        tags.ItemsSource = new[] { new TagOption("", "全部标签"), new TagOption("__untagged", "无标签") }.Concat(tagOptions).ToList();
        tags.SelectedIndex = 0;
        var grid = new GridView { SelectionMode = ListViewSelectionMode.Multiple,
            ItemTemplate = (DataTemplate)Resources["ImportCandidateTemplate"], IsSwipeEnabled = false };
        // 让滚动条常驻：默认是悬停才展开的细条，抓取困难。
        ScrollViewer.SetVerticalScrollBarVisibility(grid, ScrollBarVisibility.Visible);
        var count = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var selectVisible = new Button { Content = "全选当前结果" };
        var clear = new Button { Content = "清空选择" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(selectVisible);
        actions.Children.Add(clear);
        var content = new StackPanel { Spacing = 8 };
        if (details.Count > 0)
        {
            var summary = new TextBlock { Text = string.Join("；", details), TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(summary, summary.Text);
            content.Children.Add(summary);
        }
        var filters = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        filters.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        filters.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filters.Children.Add(search);
        filters.Children.Add(tags);
        filters.Children.Add(actions);
        TabView? groups = null;
        if (groupItems)
        {
            groups = new TabView
            {
                Height = 44,
                IsAddTabButtonVisible = false,
                CanDragTabs = false,
                CanReorderTabs = false,
                TabWidthMode = TabViewWidthMode.SizeToContent,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(groups, $"{source}表情分类");
            groups.TabItems.Add(new TabViewItem { Header = $"全部 ({items.Count})", IsClosable = false });
            groups.TabItems.Add(new TabViewItem
            {
                Header = $"我的收藏 ({items.Count(item => item.PhoneImportGroups.ContainsKey(""))})",
                Tag = "", IsClosable = false,
            });
            var packs = items.SelectMany(item => item.PhoneImportGroups).Where(group => group.Key.Length > 0)
                .GroupBy(group => group.Key).OrderBy(group => group.First().Value, StringComparer.CurrentCulture);
            foreach (var pack in packs)
            {
                var label = $"{pack.First().Value} ({pack.Count()})";
                var tab = new TabViewItem { Header = label, Tag = pack.Key, IsClosable = false };
                ToolTipService.SetToolTip(tab, $"{label} · 套装 {pack.Key}");
                groups.TabItems.Add(tab);
            }
            groups.SelectedIndex = 0;
            content.Children.Add(groups);
        }
        content.Children.Add(filters);
        content.Children.Add(count);
        var empty = new TextBlock { Text = "没有符合筛选条件的表情", HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        var preview = new Grid();
        preview.Children.Add(grid);
        preview.Children.Add(empty);

        // 只保留一处滚动：列表自己滚。
        // 之前是「ContentDialog 模板里的 ContentScrollViewer + 外层 ScrollViewer + 固定高度的 GridView」
        // 三层叠在一起，右侧出现的滚动条对应的其实是外层（可滚动范围只有几十像素），
        // 拖动它几乎没有反应，而列表内容再长也拖不动。
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(content, 0);
        Grid.SetRow(preview, 1);
        body.Children.Add(content);
        body.Children.Add(preview);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"添加表情 · {source}",
            Content = body,
            PrimaryButtonText = "添加到表情库",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        var root = XamlRoot;
        dialog.Resources["ContentDialogMinWidth"] = 0d;
        dialog.Resources["ContentDialogMaxWidth"] = 1120d;
        dialog.Resources["ContentDialogMaxHeight"] = 760d;

        void UpdateDialogSize()
        {
            var size = root.Size;
            var width = Math.Clamp(size.Width - 48, 1, 1120);
            body.Width = Math.Max(1, width - 52);
            // 高度留足标题与按钮的空间，避免 ContentDialog 自身的 ContentScrollViewer 也出现滚动条
            // （否则又变回两条滚动条，右侧那条会盖住列表的滚动条）。
            body.Height = Math.Clamp(size.Height - 176, 320, 600);
            var compact = width < 700;
            filters.ColumnDefinitions[1].Width = new GridLength(compact ? 1 : 180, compact ? GridUnitType.Star : GridUnitType.Pixel);
            Grid.SetColumnSpan(search, compact ? 3 : 1);
            Grid.SetColumn(tags, compact ? 0 : 1);
            Grid.SetRow(tags, compact ? 1 : 0);
            Grid.SetColumn(actions, compact ? 1 : 2);
            Grid.SetColumnSpan(actions, compact ? 2 : 1);
            Grid.SetRow(actions, compact ? 1 : 0);
        }

        void OnDialogRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateDialogSize();

        void UpdateCount()
        {
            var hidden = selected.Count - visible.Count(item => selected.Contains(item.Id));
            count.Text = $"显示 {visible.Count} / {items.Count} 张 · 已选 {selected.Count} 张" + (hidden > 0 ? $"（{hidden} 张不在当前筛选结果）" : "");
            dialog.IsPrimaryButtonEnabled = selected.Count > 0;
            selectVisible.IsEnabled = visible.Any(item => !selected.Contains(item.Id));
            clear.IsEnabled = selected.Count > 0;
        }

        void RefreshCandidates()
        {
            var tag = (tags.SelectedItem as TagOption)?.Tag ?? "";
            var query = search.Text.Trim();
            var group = (groups?.SelectedItem as TabViewItem)?.Tag as string;
            visible = items.Where(item => (group == null || item.PhoneImportGroups.ContainsKey(group))
                && (tag.Length == 0 || (tag == "__untagged" ? item.Tags.Count == 0 : item.Tags.Contains(tag)))
                && (query.Length == 0 || $"{item.Name} {item.TypeLabel} {item.Width}x{item.Height} {item.OcrText} {string.Join(' ', item.Tags)}"
                    .Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
            updating = true;
            grid.SelectedItems.Clear();
            grid.ItemsSource = visible;
            foreach (var item in visible.Where(item => selected.Contains(item.Id))) grid.SelectedItems.Add(item);
            updating = false;
            empty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateCount();
        }

        grid.SelectionChanged += (_, args) =>
        {
            if (updating) return;
            foreach (var item in args.RemovedItems.OfType<LibraryItem>()) selected.Remove(item.Id);
            foreach (var item in args.AddedItems.OfType<LibraryItem>()) selected.Add(item.Id);
            UpdateCount();
        };
        if (groups != null) groups.SelectionChanged += (_, _) => RefreshCandidates();
        search.TextChanged += (_, _) => RefreshCandidates();
        tags.SelectionChanged += (_, _) => RefreshCandidates();
        selectVisible.Click += (_, _) =>
        {
            foreach (var item in visible) selected.Add(item.Id);
            RefreshCandidates();
        };
        clear.Click += (_, _) =>
        {
            selected.Clear();
            RefreshCandidates();
        };
        UpdateDialogSize();
        RefreshCandidates();
        root.Changed += OnDialogRootChanged;
        try
        {
            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary ? selected : new HashSet<string>();
        }
        finally
        {
            root.Changed -= OnDialogRootChanged;
            updating = true;
            grid.ItemsSource = null;
        }
    }

    private void ShowSyncBanner(string title)
    {
        SyncBanner.Visibility = Visibility.Visible;
        SyncTitle.Text = title;
        SyncDetail.Text = "";
        SyncProgressBar.IsIndeterminate = true;
        SyncProgressBar.Value = 0;
    }

    private void HideSyncBanner()
    {
        SyncBanner.Visibility = Visibility.Collapsed;
    }

    private void UpdateSyncProgress(SyncProgress progress)
    {
        if (!_syncing) return;

        SyncBanner.Visibility = Visibility.Visible;
        SyncTitle.Text = progress.Message;

        if (progress.Stage == "finish")
        {
            SyncProgressBar.IsIndeterminate = false;
            SyncProgressBar.Value = 100;
            SyncDetail.Text = "正在整理本地候选缓存…";
        }
        else if (progress.Total > 0 && progress.Stage is "scan" or "pcqq-scan" or "wechat-scan" or "wechat-decode" or "douyin-download" or "douyin-convert" or "douyin-save" or "tag" or "ocr" or "telegram-read" or "telegram-convert")
        {
            SyncProgressBar.IsIndeterminate = false;
            SyncProgressBar.Value = Math.Min(100, progress.Processed * 100.0 / progress.Total);
            SyncDetail.Text = progress.Stage is "scan" or "pcqq-scan" or "douyin-save"
                ? $"{progress.Processed}/{progress.Total} · 新增 {progress.Added} · 重复 {progress.Duplicates} · 跳过 {progress.Skipped}"
                : $"{progress.Processed}/{progress.Total}";
        }
        else
        {
            SyncProgressBar.IsIndeterminate = true;
            SyncDetail.Text = "";
        }
    }

    private void IndexItems()
    {
        _byId.Clear();
        foreach (var item in _items)
        {
            if (!string.IsNullOrEmpty(item.Id))
            {
                _byId[item.Id] = item;
            }
        }
    }

    private List<LibraryItem> StarScope()
    {
        return _starredOnly ? _items.Where((item) => item.Starred).ToList() : _items;
    }

    private List<LibraryItem> SourceScope()
    {
        var items = StarScope();
        if (_sourceFilter == "all") return items;
        return _sourceFilter switch
        {
            "wechat" => items.Where(item => item.IsWechat).ToList(),
            "douyin" => items.Where(item => item.Source == "douyin").ToList(),
            "telegram" => items.Where(item => item.Source == "telegram").ToList(),
            _ => items.Where(item => item.Source == "favorite").ToList(),
        };
    }

    private List<LibraryItem> BaseItems()
    {
        var items = SourceScope();
        if (string.IsNullOrEmpty(_tagFilter)) return items;
        return items.Where((item) => item.Tags.Contains(_tagFilter)).ToList();
    }

    private List<LibraryItem> FilteredItems()
    {
        var items = BaseItems();
        var query = _query.Trim();
        if (query.Length == 0) return items;
        return items.Where((item) =>
        {
            var source = SourceLabel(item);
            var haystack = $"{source} {item.TypeLabel} {item.Width}x{item.Height} {item.Name} {item.Id} {item.OcrText} {string.Join(' ', item.Tags)}";
            return haystack.Contains(query, StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    private void RefreshAll(bool preserveScroll = false)
    {
        UpdateSummary();
        UpdateFilterButtons();
        UpdateLibraryHeader();
        UpdateTagOptions();
        UpdateGrid(preserveScroll);
        UpdateSelectionBar();
        UpdateAiUi();
    }

    private void UpdateSummary()
    {
        var updatedText = _store.Data.UpdatedAt is { } updated
            ? $"更新于 {updated.ToLocalTime():MM-dd HH:mm}"
            : "";
        StatUpdatedText.Text = updatedText;
    }

    private void UpdateFilterButtons()
    {
        var scope = StarScope();
        var wechat = scope.Count((item) => item.IsWechat);
        var qq = scope.Count(item => item.Source == "favorite");
        var douyin = scope.Count(item => item.Source == "douyin");
        var telegram = scope.Count(item => item.Source == "telegram");

        // 下拉项文字带上各类数量，切换时一眼能看到哪一类有内容。
        _filterSync = true;
        try
        {
            SetFilterItemText("all", $"全部（{scope.Count}）");
            SetFilterItemText("qq", $"QQ（{qq}）");
            SetFilterItemText("wechat", $"微信（{wechat}）");
            SetFilterItemText("douyin", $"抖音（{douyin}）");
            SetFilterItemText("telegram", $"Telegram（{telegram}）");

            var selected = SourceFilterBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, _sourceFilter, StringComparison.OrdinalIgnoreCase));
            if (selected != null) SourceFilterBox.SelectedItem = selected;
        }
        finally
        {
            _filterSync = false;
        }

        StarredFilterButton.IsChecked = _starredOnly;
        StarredFilterButton.Content = _starredOnly ? $"★ 只看标记（{scope.Count}）" : "★ 只看标记";
    }

    private void SetFilterItemText(string tag, string text)
    {
        var item = SourceFilterBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(candidate => string.Equals(candidate.Tag as string, tag, StringComparison.OrdinalIgnoreCase));
        if (item != null) item.Content = text;
    }

    private void UpdateLibraryHeader()
    {
        ExportAllButton.IsEnabled = BaseItems().Count > 0;
        ExportAllButton.Content = _starredOnly
            ? "导出标记"
            : _sourceFilter switch
            {
                "wechat" => "导出微信",
                "qq" => "导出 QQ",
                "douyin" => "导出抖音",
                _ => "导出全部",
            };
        SelectButton.Content = _selectMode ? "取消选择" : "选择";
    }

    private void UpdateGrid(bool preserveScroll = false)
    {
        var scroll = preserveScroll ? FindScrollViewer(LibraryGrid) : null;
        var offset = scroll?.VerticalOffset ?? 0;
        var items = FilteredItems();
        // List<T> 不会通知增删；始终换新实例，避免删除后网格保留旧卡片
        LibraryGrid.ItemsSource = items.ToList();
        LibraryGrid.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (items.Count == 0)
        {
            UpdateEmptyState();
        }
        else if (scroll != null && offset > 0)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                LibraryGrid.UpdateLayout();
                scroll.ChangeView(null, offset, null, true);
            });
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            if (child is ScrollViewer viewer) return viewer;
            var nested = FindScrollViewer(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private void UpdateEmptyState()
    {
        if (_items.Count == 0)
        {
            EmptyTitle.Text = "表情库还是空的";
            EmptyText.Text = "先到「导入」标签同步手机 QQ、读取电脑 QQ、微信或抖音表情。";
            EmptyActionButton.Content = "去导入";
            _emptyAction = "import";
            return;
        }

        if (_starredOnly && StarScope().Count == 0)
        {
            EmptyTitle.Text = "还没有标记的表情";
            EmptyText.Text = "给喜欢的表情点星标，就能在这里快速找到。";
            EmptyActionButton.Content = "查看全部收藏";
            _emptyAction = "filter";
            return;
        }

        if (!string.IsNullOrEmpty(_tagFilter) && SourceScope().Count > 0 && BaseItems().Count == 0)
        {
            EmptyTitle.Text = "这个标签下没有表情";
            EmptyText.Text = "换一个标签，或清除标签筛选。";
            EmptyActionButton.Content = "清除标签";
            _emptyAction = "tag";
            return;
        }

        if (_sourceFilter != "all" && SourceScope().Count == 0)
        {
            if (_starredOnly)
            {
                EmptyTitle.Text = "这个分类下还没有标记的表情";
                EmptyText.Text = "换个来源看看，或取消「只看标记」。";
            }
            else if (_sourceFilter == "wechat")
            {
                EmptyTitle.Text = "还没有微信表情";
                EmptyText.Text = "读取电脑微信表情后，会显示在这里。";
            }
            else if (_sourceFilter == "douyin")
            {
                EmptyTitle.Text = "还没有抖音收藏";
                EmptyText.Text = "在「导入」里登录抖音并读取收藏表情后，会显示在这里。";
            }
            else
            {
                EmptyTitle.Text = "还没有 QQ 收藏";
                EmptyText.Text = "连接手机同步 QQ 收藏后，会显示在这里。";
            }

            EmptyActionButton.Content = "查看全部";
            _emptyAction = "source";
            return;
        }

        EmptyTitle.Text = "没有匹配的收藏表情";
        EmptyText.Text = "换个关键词试试。";
        EmptyActionButton.Content = "清除搜索";
        _emptyAction = "search";
    }

    private void UpdateSelectionBar()
    {
        SelectionBar.Visibility = _selectMode ? Visibility.Visible : Visibility.Collapsed;
        if (!_selectMode) return;

        SelectionText.Text = $"已选择 {_selected.Count} 张";
        ExportSelectedButton.IsEnabled = _selected.Count > 0;
        DeleteSelectedButton.IsEnabled = _selected.Count > 0;
        var items = FilteredItems();
        var allSelected = items.Count > 0 && items.All((item) => _selected.Contains(item.Id));
        SelectAllButton.Content = allSelected ? "取消全选" : "全选";
    }

    private void OnSourceFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        // UpdateFilterButtons 回写选中项时会触发本事件，用标志位屏蔽。
        if (_filterSync) return;
        if (SourceFilterBox.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is not string source) return;
        if (_sourceFilter == source) return;

        _sourceFilter = source;
        SetSelectMode(false);
        RefreshAll();
    }

    private void OnStarredFilterClick(object sender, RoutedEventArgs e)
    {
        _starredOnly = StarredFilterButton.IsChecked == true;
        _query = "";
        SearchBox.Text = "";
        SetSelectMode(false);
        RefreshAll();
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _query = sender.Text ?? "";
        UpdateGrid();
        UpdateSelectionBar();
    }

    private void UpdateTagOptions()
    {
        var options = new List<TagOption> { new("", "全部标签") };
        options.AddRange(_items
            .SelectMany((item) => item.Tags)
            .Where((tag) => !string.IsNullOrWhiteSpace(tag))
            .GroupBy((tag) => tag)
            .OrderByDescending((group) => group.Count())
            .ThenBy((group) => group.Key, StringComparer.CurrentCulture)
            .Select((group) => new TagOption(group.Key, $"{group.Key} ({group.Count()})")));

        _updatingTagFilter = true;
        TagFilterBox.ItemsSource = options;
        var selected = options.FirstOrDefault((option) => option.Tag == _tagFilter) ?? options[0];
        TagFilterBox.SelectedItem = selected;
        _updatingTagFilter = false;
        _tagFilter = selected.Tag;
    }

    private void OnTagFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingTagFilter) return;

        var tag = (TagFilterBox.SelectedItem as TagOption)?.Tag ?? "";
        if (_tagFilter == tag) return;

        _tagFilter = tag;
        SetSelectMode(false);
        RefreshAll();
    }

    private void OnCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id || !_byId.TryGetValue(id, out var item))
        {
            return;
        }

        if (_selectMode)
        {
            ToggleSelected(item);
        }
        else
        {
            OpenLightbox(item);
        }
    }

    private void OnCardActionTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id || !_byId.TryGetValue(id, out var item))
        {
            return;
        }

        await CopyItemAsync(item);
    }

    private async Task<bool> CopyItemAsync(LibraryItem item)
    {
        if (string.IsNullOrEmpty(item.FilePath) || !File.Exists(item.FilePath))
        {
            ShowNotice("表情文件不存在", InfoBarSeverity.Warning, true);
            return false;
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(item.FilePath);
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            if (item.Mime == "image/gif")
            {
                package.SetStorageItems(new IStorageItem[] { file });
            }
            else
            {
                package.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
                package.SetStorageItems(new IStorageItem[] { file });
            }

            Clipboard.SetContent(package);
            try
            {
                Clipboard.Flush();
            }
            catch
            {
                // 部分环境不支持 Flush，但剪贴板内容已在本次运行期间可用
            }

            ShowNotice("已复制，可以粘贴到聊天窗口", InfoBarSeverity.Success, true);
            return true;
        }
        catch (Exception error)
        {
            ShowNotice($"复制失败：{error.Message}", InfoBarSeverity.Error, true);
            return false;
        }
    }

    private async void OnStarClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id || !_byId.TryGetValue(id, out var item))
        {
            return;
        }

        await ToggleStarAsync(item);
    }

    private void ToggleSelected(LibraryItem item)
    {
        item.IsSelected = !item.IsSelected;
        if (item.IsSelected)
        {
            _selected.Add(item.Id);
        }
        else
        {
            _selected.Remove(item.Id);
        }
        UpdateSelectionBar();
    }

    private void ClearSelection()
    {
        foreach (var id in _selected)
        {
            if (_byId.TryGetValue(id, out var item))
            {
                item.IsSelected = false;
            }
        }
        _selected.Clear();
        UpdateSelectionBar();
    }

    private void SetSelectMode(bool enabled)
    {
        if (_selectMode == enabled)
        {
            UpdateSelectionBar();
            return;
        }

        _selectMode = enabled;
        if (!enabled)
        {
            ClearSelection();
        }
        SelectButton.Content = enabled ? "取消选择" : "选择";
        UpdateSelectionBar();
    }

    private void OnSelectModeClick(object sender, RoutedEventArgs e)
    {
        SetSelectMode(!_selectMode);
    }

    private void OnExitSelectModeClick(object sender, RoutedEventArgs e)
    {
        SetSelectMode(false);
    }

    private void OnClearSelectionClick(object sender, RoutedEventArgs e)
    {
        ClearSelection();
    }

    private async void OnDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        var items = _selected
            .Select((id) => _byId.TryGetValue(id, out var item) ? item : null)
            .Where((item) => item != null)
            .Cast<LibraryItem>()
            .ToList();
        await DeleteItemsAsync(items);
    }

    private async Task DeleteItemsAsync(IReadOnlyList<LibraryItem> items)
    {
        if (items.Count == 0) return;
        if (_syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading)
        {
            ShowNotice("正在同步或处理表情，请结束后再删除。", InfoBarSeverity.Warning, true);
            return;
        }

        if (_tagEditorOpen || _ocrEditorOpen)
        {
            ShowNotice("请先关闭当前的编辑弹窗。", InfoBarSeverity.Warning, true);
            return;
        }

        var detail = items.Count == 1
            ? $"将从本机表情库和磁盘删除「{(string.IsNullOrWhiteSpace(items[0].Name) ? items[0].TypeLabel : items[0].Name)}」，无法恢复。"
            : $"将从本机表情库和磁盘删除选中的 {items.Count} 张表情，无法恢复。";
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = items.Count == 1 ? "删除表情？" : $"删除 {items.Count} 张表情？",
            Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var ids = items.Select((item) => item.Id).ToList();
        var warnings = new List<string>();
        int removed;
        try
        {
            removed = await _store.DeleteAsync(ids, warnings);
        }
        catch (Exception error)
        {
            ShowNotice($"删除失败：{error.Message}", InfoBarSeverity.Error, true);
            return;
        }

        ClearSelection();
        _items = _store.Data.Items;
        IndexItems();
        if (_lightboxItem != null && ids.Contains(_lightboxItem.Id))
        {
            CloseLightbox();
        }

        RefreshAll();

        var message = $"已删除 {removed} 张表情";
        if (warnings.Count > 0)
        {
            ShowNotice($"{message}\n{string.Join("\n", warnings)}", InfoBarSeverity.Warning);
        }
        else
        {
            ShowNotice(message, InfoBarSeverity.Success, true);
        }
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        var items = FilteredItems();
        var allSelected = items.Count > 0 && items.All((item) => _selected.Contains(item.Id));
        foreach (var item in items)
        {
            item.IsSelected = !allSelected;
            if (allSelected)
            {
                _selected.Remove(item.Id);
            }
            else
            {
                _selected.Add(item.Id);
            }
        }
        UpdateSelectionBar();
    }

    private void OnEmptyActionClick(object sender, RoutedEventArgs e)
    {
        switch (_emptyAction)
        {
            case "import":
                SelectSection("import");
                return;
            case "source":
                _sourceFilter = "all";
                break;
            case "filter":
                _starredOnly = false;
                break;
            case "tag":
                _tagFilter = "";
                break;
            default:
                _query = "";
                SearchBox.Text = "";
                break;
        }

        RefreshAll();
    }

    private readonly MemecubService _memecub = new();
    private bool _onlineSearching;
    private bool _onlineSaving;
    private string _onlineQuery = "";
    private int _onlineTotal;
    private int _onlineOffset;
    private readonly List<MemecubResult> _onlineItems = new();

    private void OnOnlineImageEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Image { DataContext: MemecubResult { IsGif: true } item } image &&
            Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            image.Source = new BitmapImage(uri);
    }

    private void OnOnlineImageExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Image { DataContext: MemecubResult { IsGif: true } } image)
            image.SetBinding(Image.SourceProperty, new Microsoft.UI.Xaml.Data.Binding { Path = new PropertyPath("ThumbUrl") });
    }

    private async void OnOnlineSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = args.QueryText.Trim();
        if (query.Length == 0 || _onlineSearching) return;
        _onlineQuery = query;
        _onlineItems.Clear();
        _onlineTotal = 0;
        _onlineOffset = 0;
        OnlineResults.ItemsSource = null;
        OnlineMoreButton.Visibility = Visibility.Collapsed;
        await LoadOnlinePageAsync();
    }

    private async void OnOnlineMoreClick(object sender, RoutedEventArgs e) => await LoadOnlinePageAsync();

    private async Task LoadOnlinePageAsync()
    {
        if (_onlineSearching) return;
        _onlineSearching = true;
        OnlineSearchBox.IsEnabled = false;
        OnlineMoreButton.IsEnabled = false;
        OnlineStatusText.Text = "正在搜索 MemeCub…";
        try
        {
            var result = await _memecub.SearchAsync(_onlineQuery, _onlineOffset);
            _onlineOffset += result.Data.Count;
            var known = _onlineItems.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            _onlineItems.AddRange(result.Data.Where(item => known.Add(item.Id)));
            _onlineTotal = result.Total;
            OnlineResults.ItemsSource = _onlineItems.ToList();
            OnlineMoreButton.Visibility = result.Data.Count > 0 && _onlineOffset < _onlineTotal ? Visibility.Visible : Visibility.Collapsed;
            OnlineStatusText.Text = _onlineItems.Count == 0
                ? "没有找到结果，请尝试其他关键词。"
                : $"找到 {_onlineTotal} 个结果，已显示 {_onlineItems.Count} 个。加载更多会消耗一次搜索额度。";
        }
        catch (Exception error)
        {
            OnlineStatusText.Text = $"搜索失败：{error.Message}。请检查网络或稍后再试；匿名搜索有每日额度限制。";
        }
        finally
        {
            _onlineSearching = false;
            OnlineSearchBox.IsEnabled = true;
            OnlineMoreButton.IsEnabled = true;
        }
    }

    private async void OnOnlineResultClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not MemecubResult item || _onlineSaving || _syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading) return;
        _onlineSaving = true;
        try
        {
            var title = item.TitleZh ?? item.Title ?? "在线表情";
            var license = item.License.ValueKind == System.Text.Json.JsonValueKind.Object && item.License.TryGetProperty("name", out var name)
                ? name.GetString() : null;
            var content = new StackPanel { Spacing = 10 };
            if (Uri.TryCreate(item.Url, UriKind.Absolute, out var imageUri) && imageUri.Scheme == Uri.UriSchemeHttps)
                content.Children.Add(new Image { Source = new BitmapImage(imageUri), MaxHeight = 360, Stretch = Stretch.Uniform });
            content.Children.Add(new TextBlock { Text = $"来源：MemeCub · 授权：{license ?? "未知"}。使用前请核实图片授权。", TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = content,
                PrimaryButtonText = "保存到表情库", SecondaryButtonText = "复制", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            if (choice == ContentDialogResult.Secondary)
            {
                OnlineStatusText.Text = "正在下载并复制表情…";
                var copy = await _memecub.DownloadForCopyAsync(item);
                OnlineStatusText.Text = await CopyItemAsync(copy) ? "已复制表情。" : "复制失败，请查看提示。";
                return;
            }
            OnlineStatusText.Text = "正在下载并保存表情…";
            _syncing = true;
            UpdateAiUi();
            var added = await _memecub.SaveAsync(_store, item);
            _items = _store.Data.Items;
            IndexItems();
            RefreshAll(preserveScroll: true);
            OnlineStatusText.Text = added ? "已保存到表情库。" : "该表情已在表情库中。";
        }
        catch (Exception error)
        {
            OnlineStatusText.Text = $"保存失败：{error.Message}";
        }
        finally
        {
            _syncing = false;
            _onlineSaving = false;
            UpdateAiUi();
        }
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if ((args.SelectedItemContainer as NavigationViewItem)?.Tag is string tag)
        {
            ShowSection(tag);
        }
    }

    private void SelectSection(string tag)
    {
        foreach (var entry in NavView.MenuItems)
        {
            if (entry is NavigationViewItem item && (item.Tag as string) == tag)
            {
                NavView.SelectedItem = item;
                break;
            }
        }

        ShowSection(tag);
    }

    private void ShowSection(string tag)
    {
        CurrentSection = tag;
        ImportView.Visibility = tag == "import" ? Visibility.Visible : Visibility.Collapsed;
        LibraryView.Visibility = tag == "library" ? Visibility.Visible : Visibility.Collapsed;
        OnlineView.Visibility = tag == "online" ? Visibility.Visible : Visibility.Collapsed;
        var enteringSettings = tag == "settings" && SettingsView.Visibility != Visibility.Visible;
        SettingsView.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        AboutView.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
        if (enteringSettings && _loaded)
        {
            _ = CheckEnabledModelsAsync();
            _ = RefreshSourcesAsync();
        }

        if (tag == "about" && _loaded)
        {
            // 每次进入关于页都重算，缓存被导入或清除后数字才准确。
            _ = RefreshCacheSizeAsync();
        }
    }

    private async void OnExportAllClick(object sender, RoutedEventArgs e)
    {
        var label = _starredOnly
            ? "标记表情"
            : _sourceFilter switch
            {
                "wechat" => "微信表情",
                "qq" => "QQ 收藏",
                "douyin" => "抖音收藏",
                _ => "收藏表情",
            };
        await ExportAsync(BaseItems(), label);
    }

    private async void OnExportSelectedClick(object sender, RoutedEventArgs e)
    {
        var items = _selected
            .Select((id) => _byId.TryGetValue(id, out var item) ? item : null)
            .Where((item) => item != null)
            .Cast<LibraryItem>()
            .ToList();
        await ExportAsync(items, "表情");
    }

    private async Task ExportAsync(List<LibraryItem> items, string label)
    {
        var entries = items.Where((item) => File.Exists(item.FilePath)).ToList();
        if (entries.Count == 0)
        {
            ShowNotice("没有可导出的表情文件", InfoBarSeverity.Warning, true);
            return;
        }

        var picker = new FileSavePicker
        {
            SuggestedFileName = $"memesync-{DateTime.Now:yyyyMMdd-HHmm}",
        };
        picker.FileTypeChoices.Add("ZIP 压缩包", new List<string> { ".zip" });
        if (!TryInitializePicker(picker)) return;

        var target = await picker.PickSaveFileAsync();
        if (target == null) return;

        try
        {
            await Task.Run(() =>
            {
                using var stream = new FileStream(target.Path, FileMode.Create, FileAccess.Write, FileShare.None);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
                foreach (var item in entries)
                {
                    var ext = Path.GetExtension(item.File).TrimStart('.').ToLowerInvariant();
                    if (ext.Length == 0) ext = "bin";
                    var folder = item.Source switch
                    {
                        "memecub" => "MemeCub",
                        "douyin" => "抖音收藏",
                        _ => item.IsWechat ? "微信收藏" : "QQ收藏",
                    };
                    var prefix = item.Id.Length > 12 ? item.Id[..12] : item.Id;
                    var entry = archive.CreateEntry($"{folder}/{prefix}.{ext}", CompressionLevel.Fastest);
                    using var entryStream = entry.Open();
                    using var source = File.OpenRead(item.FilePath);
                    source.CopyTo(entryStream);
                }
            });

            ShowNotice($"已导出 {entries.Count} 张{label}：{target.Path}", InfoBarSeverity.Success, true);
        }
        catch (Exception error)
        {
            ShowNotice($"导出失败：{error.Message}", InfoBarSeverity.Error, true);
        }
    }

    private void OpenLightbox(LibraryItem item)
    {
        _lightboxItem = item;
        LightboxImage.Source = string.IsNullOrEmpty(item.FilePath) || !File.Exists(item.FilePath)
            ? null
            : new BitmapImage { UriSource = new Uri(item.FilePath) };
        LightboxTitle.Text = $"{item.TypeLabel} · {SourceLabel(item)}";
        LightboxSub.Text = $"{item.Dimensions} · {FormatBytes(item.Bytes)}";
        LightboxOcrText.Text = string.IsNullOrWhiteSpace(item.OcrText) ? "暂无备注" : item.OcrText;
        LightboxTagsText.Text = $"标签：{item.FullTagSummary}";
        LightboxStarButton.Content = item.Starred ? "取消标记" : "加入我的标记";
        LightboxOverlay.Visibility = Visibility.Visible;
    }

    private void CloseLightbox()
    {
        LightboxOverlay.Visibility = Visibility.Collapsed;
        LightboxImage.Source = null;
        _lightboxItem = null;
    }

    private void OnLightboxBackdropTapped(object sender, TappedRoutedEventArgs e)
    {
        CloseLightbox();
    }

    private void OnLightboxCloseClick(object sender, RoutedEventArgs e)
    {
        CloseLightbox();
    }

    private async void OnLightboxStarClick(object sender, RoutedEventArgs e)
    {
        if (_lightboxItem == null) return;
        await ToggleStarAsync(_lightboxItem);
    }

    private void OnLightboxEditTagsClick(object sender, RoutedEventArgs e)
    {
        if (_lightboxItem is { } item)
        {
            _ = ShowTagEditorAsync(item);
        }
    }

    private async void OnEditTagsMenuClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id || !_byId.TryGetValue(id, out var item))
        {
            return;
        }

        await ShowTagEditorAsync(item);
    }

    private async void OnDeleteMenuClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id || !_byId.TryGetValue(id, out var item))
        {
            return;
        }

        await DeleteItemsAsync(new[] { item });
    }

    private async Task ShowTagEditorAsync(LibraryItem item)
    {
        if (_tagEditorOpen || _ocrEditorOpen) return;
        if (_tagRunning || _tagLoading)
        {
            ShowNotice("正在批量标注标签，请结束或停止后再手动编辑", InfoBarSeverity.Warning, true);
            return;
        }

        _tagEditorOpen = true;
        try
        {
            var workingTags = item.Tags.ToList();
            var originalTags = item.Tags.ToList();

            var chips = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var chipsScroller = new ScrollViewer
            {
                MaxHeight = 44,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Enabled,
                VerticalScrollMode = ScrollMode.Disabled,
                Content = chips,
            };

            var statusText = new TextBlock
            {
                FontSize = 12,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
                TextWrapping = TextWrapping.Wrap,
            };
            var countText = new TextBlock
            {
                FontSize = 12,
                Opacity = 0.65,
            };
            var input = new TextBox
            {
                PlaceholderText = "输入自定义标签，按回车添加",
                MaxLength = 16,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            void UpdateCount()
            {
                countText.Text = $"{workingTags.Count} / 12 个标签";
            }

            void RebuildChips()
            {
                chips.Children.Clear();
                if (workingTags.Count == 0)
                {
                    chips.Children.Add(new TextBlock
                    {
                        Text = "暂无标签，可在下方添加。",
                        FontSize = 12,
                        Opacity = 0.65,
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                    UpdateCount();
                    return;
                }

                foreach (var tag in workingTags.ToList())
                {
                    var value = tag;
                    var chip = new Button
                    {
                        Content = $"{value}  ✕",
                        FontSize = 12,
                        Padding = new Thickness(10, 4, 10, 4),
                        CornerRadius = new CornerRadius(999),
                    };
                    ToolTipService.SetToolTip(chip, "点击删除这个标签");
                    chip.Click += (_, _) =>
                    {
                        workingTags.Remove(value);
                        statusText.Text = "";
                        RebuildChips();
                    };
                    chips.Children.Add(chip);
                }

                UpdateCount();
            }

            bool AddFromInput()
            {
                var raw = input.Text;
                if (string.IsNullOrWhiteSpace(raw)) return true;

                var parts = raw.Split(
                    new[] { ',', '，', '、', ';', '；' },
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var added = 0;
                string? error = null;
                foreach (var part in parts)
                {
                    var tag = part.Trim();
                    if (tag.Length == 0) continue;
                    if (tag.Length > 16)
                    {
                        error = "单个标签最多 16 个字符";
                        continue;
                    }

                    if (workingTags.Any((existing) => string.Equals(existing, tag, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = $"「{tag}」已经在标签里了";
                        continue;
                    }

                    if (workingTags.Count >= 12)
                    {
                        error = "最多 12 个标签，请先删除一个";
                        break;
                    }

                    workingTags.Add(tag);
                    added++;
                }

                input.Text = "";
                if (added > 0)
                {
                    statusText.Text = "";
                    RebuildChips();
                    input.Focus(FocusState.Programmatic);
                    return true;
                }

                statusText.Text = error ?? "没有可添加的标签";
                return false;
            }

            var addButton = new Button { Content = "添加" };
            addButton.Click += (_, _) => AddFromInput();

            input.KeyDown += (_, args) =>
            {
                if (args.Key != Windows.System.VirtualKey.Enter) return;
                AddFromInput();
                args.Handled = true;
            };

            var inputRow = new Grid { ColumnSpacing = 8 };
            inputRow.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star),
            });
            inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            inputRow.Children.Add(input);
            Grid.SetColumn(addButton, 1);
            inputRow.Children.Add(addButton);

            var content = new StackPanel { Spacing = 12, MinWidth = 400 };
            content.Children.Add(chipsScroller);
            content.Children.Add(inputRow);
            content.Children.Add(statusText);
            content.Children.Add(countText);
            RebuildChips();

            var dialog = new ContentDialog
            {
                XamlRoot = this.XamlRoot,
                Title = "编辑标签",
                Content = content,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
            };
            dialog.Opened += (_, _) => input.Focus(FocusState.Programmatic);
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!AddFromInput())
                {
                    args.Cancel = true;
                }
            };

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;
            if (workingTags.SequenceEqual(originalTags, StringComparer.Ordinal)) return;

            var previousTags = item.Tags.ToList();
            var previousTagged = item.Tagged;
            var previousEdited = item.TagsEdited;
            item.Tags = workingTags.ToList();
            item.Tagged = true;
            item.TagsEdited = true;
            item.NotifyTagsChanged();

            try
            {
                await _store.SaveAsync();
            }
            catch (Exception error)
            {
                item.Tags = previousTags;
                item.Tagged = previousTagged;
                item.TagsEdited = previousEdited;
                item.NotifyTagsChanged();
                ShowNotice($"保存标签失败：{error.Message}", InfoBarSeverity.Error, true);
                return;
            }

            UpdateTagOptions();
            UpdateTagUi();
            UpdateGrid();
            if (_lightboxItem == item)
            {
                LightboxTagsText.Text = $"标签：{item.FullTagSummary}";
            }

            ShowNotice("标签已保存", InfoBarSeverity.Success, true);
        }
        finally
        {
            _tagEditorOpen = false;
        }
    }

    private void OnLightboxEditOcrClick(object sender, RoutedEventArgs e)
    {
        if (_lightboxItem is { } item)
        {
            _ = ShowOcrEditorAsync(item);
        }
    }

    private async void OnEditOcrMenuClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id || !_byId.TryGetValue(id, out var item))
        {
            return;
        }

        await ShowOcrEditorAsync(item);
    }

    private async Task ShowOcrEditorAsync(LibraryItem item)
    {
        if (_ocrEditorOpen || _tagEditorOpen) return;
        if (_ocrRunning || _ocrLoading)
        {
            ShowNotice("正在批量识别文字，请结束或停止后再手动编辑", InfoBarSeverity.Warning, true);
            return;
        }

        _ocrEditorOpen = true;
        try
        {
            var input = new TextBox
            {
                Text = item.OcrText ?? "",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                PlaceholderText = "输入备注；留空可清除备注",
                MinHeight = 140,
                MaxHeight = 260,
                MaxLength = 8000,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };

            var content = new StackPanel { Spacing = 10, MinWidth = 440 };
            content.Children.Add(input);

            var dialog = new ContentDialog
            {
                XamlRoot = this.XamlRoot,
                Title = "编辑备注",
                Content = content,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.None,
            };
            dialog.Opened += (_, _) =>
            {
                input.Focus(FocusState.Programmatic);
                input.Select(input.Text.Length, 0);
            };

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;

            var text = input.Text.Trim();
            if (string.Equals(text, item.OcrText ?? "", StringComparison.Ordinal)) return;

            var previousText = item.OcrText ?? "";
            var previousIndexed = item.OcrIndexed;
            var previousEdited = item.OcrEdited;
            item.OcrText = text;
            item.OcrIndexed = true;
            item.OcrEdited = true;

            try
            {
                await _store.SaveAsync();
            }
            catch (Exception error)
            {
                item.OcrText = previousText;
                item.OcrIndexed = previousIndexed;
                item.OcrEdited = previousEdited;
                ShowNotice($"保存备注失败：{error.Message}", InfoBarSeverity.Error, true);
                return;
            }

            if (_lightboxItem == item)
            {
                LightboxOcrText.Text = string.IsNullOrWhiteSpace(item.OcrText) ? "暂无备注" : item.OcrText;
            }

            UpdateOcrUi();
            UpdateGrid(preserveScroll: true);
            ShowNotice("备注已保存", InfoBarSeverity.Success, true);
        }
        finally
        {
            _ocrEditorOpen = false;
        }
    }

    private async Task ToggleStarAsync(LibraryItem item)
    {
        var previous = item.Starred;
        try
        {
            var starred = await _store.ToggleStarAsync(item.Id);
            if (starred == null) return;

            UpdateSummary();
            UpdateFilterButtons();
            UpdateLibraryHeader();
            if (_starredOnly)
            {
                UpdateGrid();
            }
            LightboxStarButton.Content = item.Starred ? "取消标记" : "加入我的标记";
            ShowNotice(item.Starred ? "已加入我的标记" : "已取消标记", InfoBarSeverity.Success, true);
        }
        catch (Exception error)
        {
            item.Starred = previous;
            ShowNotice($"保存标记失败：{error.Message}", InfoBarSeverity.Error, true);
        }
    }

    private async void OnLightboxCopyClick(object sender, RoutedEventArgs e)
    {
        if (_lightboxItem is { } item) await CopyItemAsync(item);
    }

    private async void OnLightboxSaveClick(object sender, RoutedEventArgs e)
    {
        var item = _lightboxItem;
        if (item == null || !File.Exists(item.FilePath))
        {
            ShowNotice("表情文件不存在", InfoBarSeverity.Warning, true);
            return;
        }

        var ext = Path.GetExtension(item.File).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext)) ext = ".png";

        var picker = new FileSavePicker
        {
            SuggestedFileName = item.Id.Length > 12 ? item.Id[..12] : item.Id,
        };
        picker.FileTypeChoices.Add("图片", new List<string> { ext });
        if (!TryInitializePicker(picker)) return;

        var target = await picker.PickSaveFileAsync();
        if (target == null) return;

        try
        {
            File.Copy(item.FilePath, target.Path, true);
            ShowNotice($"已保存到 {target.Path}", InfoBarSeverity.Success, true);
        }
        catch (Exception error)
        {
            ShowNotice($"保存失败：{error.Message}", InfoBarSeverity.Error, true);
        }
    }

    private bool TryInitializePicker(object picker)
    {
        var window = ((App)Application.Current).MainWindow;
        if (window == null) return false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        return true;
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        OpenDataFolder();
    }

    private void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        _ = ClearCacheAsync();
    }

    private async Task ClearCacheAsync()
    {
        if (!_loaded) return;
        if (_syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading)
        {
            ShowNotice("导入或索引进行中，请完成后再清除缓存。", InfoBarSeverity.Warning, true);
            return;
        }

        var targets = CollectCacheDirectories();
        if (targets.Count == 0)
        {
            ShowNotice("当前没有可清除的缓存。", InfoBarSeverity.Informational, true);
            return;
        }

        var bytes = 0L;
        foreach (var dir in targets)
        {
            try
            {
                bytes += Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .Sum(file => new FileInfo(file).Length);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var sizeText = FormatCacheSize(bytes);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "清除缓存？",
            Content = new TextBlock
            {
                Text = $"将删除导入暂存和下载缓存，共约 {sizeText}。表情库中的表情、标签、备注和索引不受影响。",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "清除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var failed = 0;
        foreach (var dir in targets)
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException) { failed++; }
            catch (UnauthorizedAccessException) { failed++; }
        }

        ShowNotice(failed == 0
            ? $"已清除缓存，释放约 {sizeText}。"
            : $"已清除缓存，{failed} 个目录因被占用跳过，其余已释放约 {sizeText}。",
            failed == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning, true);

        await RefreshCacheSizeAsync();
    }

    private List<string> CollectCacheDirectories()
    {
        var dirs = new List<string>();
        try
        {
            var importCache = Path.Combine(_store.DataDirectory, "import-cache");
            if (Directory.Exists(importCache)) dirs.AddRange(Directory.GetDirectories(importCache));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        try
        {
            var temp = Path.GetTempPath();
            var tempApp = Path.Combine(temp, "StickerPocket");
            if (Directory.Exists(tempApp)) dirs.Add(tempApp);
            dirs.AddRange(Directory.GetDirectories(temp, "StickerPocket-sync-*"));
            dirs.AddRange(Directory.GetDirectories(temp, "StickerPocket-wechat-*"));
            dirs.AddRange(Directory.GetDirectories(temp, "memesync-sync-*"));
            dirs.AddRange(Directory.GetDirectories(temp, "memesync-wechat-*"));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return dirs;
    }

    private static string FormatCacheSize(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024.0 * 1024):F1} MB"
        : $"{Math.Max(1, bytes / 1024)} KB";

    /// <summary>统计可清除的缓存占用（导入候选缓存 + 临时工作目录）。</summary>
    private async Task RefreshCacheSizeAsync()
    {
        AboutCacheText.Text = "缓存占用：统计中…";

        long bytes;
        try
        {
            bytes = await Task.Run(() =>
            {
                long total = 0;
                foreach (var dir in CollectCacheDirectories())
                {
                    try
                    {
                        total += Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                            .Sum(file => new FileInfo(file).Length);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                return total;
            });
        }
        catch (Exception error)
        {
            AboutCacheText.Text = $"缓存占用：统计失败（{error.Message}）";
            return;
        }

        AboutCacheText.Text = bytes <= 0
            ? "缓存占用：0 KB，当前没有可清除的缓存"
            : $"缓存占用：{FormatCacheSize(bytes)}";
    }

    private void OpenDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_store.DataDirectory}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception error)
        {
            ShowNotice($"打开文件夹失败：{error.Message}", InfoBarSeverity.Error, true);
        }
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || _tagEditorOpen || _ocrEditorOpen) return;

        if (LightboxOverlay.Visibility == Visibility.Visible)
        {
            CloseLightbox();
            e.Handled = true;
        }
        else if (_selectMode)
        {
            SetSelectMode(false);
            e.Handled = true;
        }
    }

    private void OnModelSwitchToggled(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _themeSyncing) return;
        var app = (App)Application.Current;
        var oldOcr = app.Settings.OcrEnabled;
        var oldTag = app.Settings.TaggingEnabled;
        app.Settings.OcrEnabled = OcrEnabledSwitch.IsOn;
        app.Settings.TaggingEnabled = TagEnabledSwitch.IsOn;
        try
        {
            app.Settings.Save(app.DataDirectory);
            if (SettingsView.Visibility == Visibility.Visible) _ = CheckEnabledModelsAsync();
        }
        catch (Exception error)
        {
            app.Settings.OcrEnabled = oldOcr;
            app.Settings.TaggingEnabled = oldTag;
            _themeSyncing = true;
            OcrEnabledSwitch.IsOn = oldOcr;
            TagEnabledSwitch.IsOn = oldTag;
            _themeSyncing = false;
            ShowNotice($"保存设置失败：{error.Message}", InfoBarSeverity.Error, true);
        }
    }

    /* ------------------------------------------------------------------ */
    /* 主题色                                                               */
    /* ------------------------------------------------------------------ */

    private void BuildAccentSwatches()
    {
        AccentPanel.Children.Clear();
        foreach (var preset in AccentPalette.Presets)
        {
            AccentPanel.Children.Add(CreateAccentItem(preset.Hex, preset.Name, preset.Hex));
        }

        UpdateAccentSelection();
    }

    private Button CreateAccentItem(string key, string name, string hex)
    {
        var transparent = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        var ring = new Border
        {
            Height = 32,
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(2),
            BorderBrush = transparent,
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (AccentPalette.TryParse(hex, out var color))
        {
            ring.Child = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(color),
            };
        }

        var button = new Button
        {
            Content = ring,
            Tag = key,
            Padding = new Thickness(0),
            MinWidth = 0,
            Background = transparent,
            BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(button, name);
        button.Click += OnAccentItemClick;
        return button;
    }

    private void UpdateAccentSelection()
    {
        var settings = ((App)Application.Current).Settings;
        var isColor = AccentPalette.TryParse(settings.AccentColor, out var parsed);
        var isPreset = isColor && AccentPalette.Presets.Any((preset) =>
            string.Equals(preset.Hex, settings.AccentColor, StringComparison.OrdinalIgnoreCase));
        var current = !isColor ? AccentPalette.System : isPreset ? settings.AccentColor : CustomAccentKey;

        var transparent = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        var highlight = Application.Current.Resources["TextFillColorPrimaryBrush"] as Brush ?? transparent;

        AccentSystemRing.BorderBrush = current == AccentPalette.System ? highlight : transparent;
        AccentCustomRing.BorderBrush = current == CustomAccentKey ? highlight : transparent;
        AccentCustomDot.Fill = new SolidColorBrush(isColor && !isPreset
            ? parsed
            : Windows.UI.Color.FromArgb(255, 160, 160, 160));

        foreach (var button in AccentPanel.Children.OfType<Button>())
        {
            if (button.Content is not Border ring) continue;
            ring.BorderBrush = string.Equals(button.Tag as string, current, StringComparison.OrdinalIgnoreCase)
                ? highlight
                : transparent;
        }
    }

    private void OnAccentSystemClick(object sender, RoutedEventArgs e) =>
        ApplyAccentChoice(AccentPalette.System);

    private async void OnAccentCustomClick(object sender, RoutedEventArgs e) => await ShowAccentPickerAsync();

    private void OnAccentItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;
        ApplyAccentChoice(key);
    }

    private async Task ShowAccentPickerAsync()
    {
        var settings = ((App)Application.Current).Settings;
        AccentColorPicker.Color = AccentPalette.TryParse(settings.AccentColor, out var current)
            ? current
            : Windows.UI.Color.FromArgb(255, 0, 120, 212);

        AccentDialog.XamlRoot = XamlRoot;
        if (await AccentDialog.ShowAsync() != ContentDialogResult.Primary) return;

        var color = AccentColorPicker.Color;
        ApplyAccentChoice($"#{color.R:X2}{color.G:X2}{color.B:X2}");
    }

    private void ApplyAccentChoice(string key)
    {
        var app = (App)Application.Current;
        if (string.Equals(app.Settings.AccentColor, key, StringComparison.OrdinalIgnoreCase)) return;

        app.Settings.AccentColor = key;
        try
        {
            app.Settings.Save(app.DataDirectory);
        }
        catch (Exception error)
        {
            ShowNotice($"保存设置失败：{error.Message}", InfoBarSeverity.Error, true);
        }

        // 页面会被重建，当前实例即将失效，不需要再刷新色板选中态
        app.ApplyAccentLive();
    }

    private void OnThemeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_themeSyncing) return;

        var app = (App)Application.Current;
        var theme = ThemeRadio.SelectedIndex switch
        {
            1 => "light",
            2 => "dark",
            _ => "system",
        };
        if (app.Settings.Theme == theme) return;

        app.Settings.Theme = theme;
        try
        {
            app.Settings.Save(app.DataDirectory);
        }
        catch (Exception error)
        {
            ShowNotice($"保存设置失败：{error.Message}", InfoBarSeverity.Error, true);
        }
        app.MainWindow?.ApplyTheme(app.Settings.ToElementTheme());
    }

    private void UpdateOcrUi()
    {
        var total = _items.Count;
        var indexed = _items.Count((item) => item.OcrIndexed);
        var withText = _items.Count((item) => item.OcrIndexed && !string.IsNullOrWhiteSpace(item.OcrText));
        var pending = _items.Count((item) => !item.OcrIndexed && !string.IsNullOrEmpty(item.FilePath) && File.Exists(item.FilePath));

        OcrIndexStatusText.Text = total == 0
            ? "表情库为空，导入后即可识别。"
            : $"已识别 {indexed} / {total} 张 · {withText} 张含文字";

        if (_ocrLoading)
        {
            OcrModelStatusText.Text = "正在加载模型…";
            OcrModelDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Goldenrod);
        }
        else if (_ocrLoadError != null)
        {
            OcrModelStatusText.Text = "模型加载失败";
            OcrModelDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Tomato);
            ToolTipService.SetToolTip(OcrModelStatusText, _ocrLoadError);
        }
        else if (_ocr.IsLoaded)
        {
            OcrModelStatusText.Text = "已就绪 · PP-OCRv6 Tiny";
            OcrModelDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
        }
        else
        {
            OcrModelStatusText.Text = "内置模型 · 未加载";
            OcrModelDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 199, 212));
        }

        var busy = _ocrRunning || _ocrLoading || _tagRunning || _tagLoading || _syncing;
        OcrCheckButton.IsEnabled = !busy;
        OcrIndexButton.IsEnabled = !busy && pending > 0;
        OcrRebuildButton.IsEnabled = !busy && total > 0;
        OcrStopButton.Visibility = _ocrRunning ? Visibility.Visible : Visibility.Collapsed;
        OcrStopButton.IsEnabled = _ocrRunning;
    }

    private void UpdateTagUi()
    {
        var total = _items.Count;
        var tagged = _items.Count((item) => item.Tagged);
        var withTags = _items.Count((item) => item.Tags.Count > 0);
        var pending = _items.Count((item) => !item.Tagged && !string.IsNullOrEmpty(item.FilePath) && File.Exists(item.FilePath));

        TagIndexStatusText.Text = total == 0
            ? "表情库为空，导入后即可标注。"
            : $"已标注 {tagged} / {total} 张 · {withTags} 张有标签";

        if (_tagLoading)
        {
            TagModelStatusText.Text = "正在加载模型…";
            TagModelDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Goldenrod);
        }
        else if (_tagLoadError != null)
        {
            TagModelStatusText.Text = "模型加载失败";
            TagModelDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.Tomato);
            ToolTipService.SetToolTip(TagModelStatusText, _tagLoadError);
        }
        else if (_tagger.IsLoaded)
        {
            TagModelStatusText.Text = "已就绪 · MobileCLIP";
            TagModelDot.Fill = new SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
        }
        else
        {
            TagModelStatusText.Text = "内置模型 · 未加载";
            TagModelDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 199, 212));
        }

        var busy = _ocrRunning || _ocrLoading || _tagRunning || _tagLoading || _syncing;
        TagCheckButton.IsEnabled = !busy;
        TagIndexButton.IsEnabled = !busy && pending > 0;
        TagRebuildButton.IsEnabled = !busy && total > 0;
        TagStopButton.Visibility = _tagRunning ? Visibility.Visible : Visibility.Collapsed;
        TagStopButton.IsEnabled = _tagRunning;
    }

    private void UpdateAiUi()
    {
        var busy = _ocrRunning || _ocrLoading || _tagRunning || _tagLoading || _syncing;
        PhoneImportButton.IsEnabled = !busy;
        UpdatePhoneDeviceUi();
        UpdateOcrUi();
        UpdateTagUi();
    }

    private async Task CheckEnabledModelsAsync()
    {
        var settings = ((App)Application.Current).Settings;
        if (settings.OcrEnabled && !_ocr.IsLoaded) await CheckOcrAsync();
        if (settings.TaggingEnabled && !_tagger.IsLoaded) await CheckTagAsync();
    }

    private async void OnOcrCheckClick(object sender, RoutedEventArgs e) => await CheckOcrAsync();

    private async Task CheckOcrAsync()
    {
        if (_syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading) return;
        _ocrLoading = true;
        _ocrLoadError = null;
        ToolTipService.SetToolTip(OcrModelStatusText, null);
        UpdateAiUi();
        try { await _ocr.LoadAsync(); }
        catch (Exception error) { _ocrLoadError = error.Message; }
        finally
        {
            _ocrLoading = false;
            UpdateAiUi();
        }
    }

    private void OnOcrIndexClick(object sender, RoutedEventArgs e)
    {
        _ = RunOcrAsync(false);
    }

    private void OnOcrRebuildClick(object sender, RoutedEventArgs e)
    {
        _ = RunOcrAsync(true);
    }

    private void OnOcrStopClick(object sender, RoutedEventArgs e)
    {
        if (!_ocrRunning) return;
        OcrStopButton.IsEnabled = false;
        OcrProgressText.Text = "正在停止…";
        _ocrCts?.Cancel();
    }

    private async Task RunOcrAsync(bool force)
    {
        if (_syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading) return;

        _ocrRunning = true;
        _ocrCts = new CancellationTokenSource();
        OcrProgressPanel.Visibility = Visibility.Visible;
        OcrProgressPanel.StartBringIntoView();
        OcrProgressBar.IsIndeterminate = true;
        OcrProgressBar.Value = 0;
        OcrProgressText.Text = "正在加载 OCR 模型…";
        PhoneImportDialog.IsPrimaryButtonEnabled = false;
        WechatButton.IsEnabled = false;
        PcQqButton.IsEnabled = false;
        UpdateAiUi();

        var cancellationToken = _ocrCts.Token;
        try
        {
            await _ocr.LoadAsync(cancellationToken);
            OcrProgressBar.IsIndeterminate = false;
            OcrProgressText.Text = force ? "正在重新识别全部表情…" : "正在识别未索引的表情…";
            UpdateAiUi();

            var progress = new Progress<OcrProgress>((value) =>
            {
                OcrProgressBar.IsIndeterminate = false;
                OcrProgressBar.Value = value.Total > 0 ? value.Processed * 100.0 / value.Total : 0;
                OcrProgressText.Text =
                    $"正在识别 {value.Processed}/{value.Total} · 含文字 {value.WithText} · 失败 {value.Failed}";
            });

            var result = await _ocrIndexer.RunAsync(force, progress, cancellationToken);
            OcrProgressBar.Value = 100;
            OcrProgressText.Text =
                $"识别完成：处理 {result.Processed} 张 · 含文字 {result.WithText} 张 · 失败 {result.Failed} 张";
            UpdateSummary();

            if (_query.Trim().Length > 0)
            {
                UpdateGrid();
            }
            ShowNotice($"文字识别完成：{result.WithText} 张表情含文字", InfoBarSeverity.Success, true);
        }
        catch (OperationCanceledException)
        {
            OcrProgressText.Text = "识别已停止，已完成的结果已保存。";
            UpdateSummary();
            if (_query.Trim().Length > 0)
            {
                UpdateGrid();
            }
            ShowNotice("文字识别已停止", InfoBarSeverity.Warning, true);
        }
        catch (Exception error)
        {
            OcrProgressBar.IsIndeterminate = false;
            OcrProgressText.Text = $"识别失败：{error.Message}";
            ShowNotice($"文字识别失败：{error.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _ocrRunning = false;
            _ocrCts?.Dispose();
            _ocrCts = null;
            WechatButton.IsEnabled = true;
            PcQqButton.IsEnabled = true;
            OcrProgressBar.IsIndeterminate = false;
            UpdateAiUi();
        }
    }

    private async void OnTagCheckClick(object sender, RoutedEventArgs e) => await CheckTagAsync();

    private async Task CheckTagAsync()
    {
        if (_syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading) return;
        _tagLoading = true;
        _tagLoadError = null;
        ToolTipService.SetToolTip(TagModelStatusText, null);
        UpdateAiUi();
        try { await _tagger.LoadAsync(); }
        catch (Exception error) { _tagLoadError = error.Message; }
        finally
        {
            _tagLoading = false;
            UpdateAiUi();
        }
    }

    private void OnTagIndexClick(object sender, RoutedEventArgs e)
    {
        _ = RunTagAsync(false);
    }

    private void OnTagRebuildClick(object sender, RoutedEventArgs e)
    {
        _ = RunTagAsync(true);
    }

    private void OnTagStopClick(object sender, RoutedEventArgs e)
    {
        if (!_tagRunning) return;
        TagStopButton.IsEnabled = false;
        TagProgressText.Text = "正在停止…";
        _tagCts?.Cancel();
    }

    private async Task RunTagAsync(bool force)
    {
        if (_syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading) return;

        _tagRunning = true;
        _tagCts = new CancellationTokenSource();
        TagProgressPanel.Visibility = Visibility.Visible;
        TagProgressPanel.StartBringIntoView();
        TagProgressBar.IsIndeterminate = true;
        TagProgressBar.Value = 0;
        TagProgressText.Text = "正在加载标签模型…";
        PhoneImportDialog.IsPrimaryButtonEnabled = false;
        WechatButton.IsEnabled = false;
        PcQqButton.IsEnabled = false;
        UpdateAiUi();

        var cancellationToken = _tagCts.Token;
        try
        {
            await _tagger.LoadAsync(cancellationToken);
            TagProgressBar.IsIndeterminate = false;
            TagProgressText.Text = force ? "正在重新标注全部表情…" : "正在标注未标记的表情…";
            UpdateAiUi();

            var progress = new Progress<TagProgress>((value) =>
            {
                TagProgressBar.IsIndeterminate = false;
                TagProgressBar.Value = value.Total > 0 ? value.Processed * 100.0 / value.Total : 0;
                TagProgressText.Text =
                    $"正在标注 {value.Processed}/{value.Total} · 有标签 {value.WithTags} · 失败 {value.Failed}";
            });

            var result = await _tagIndexer.RunAsync(force, progress, cancellationToken);
            TagProgressBar.Value = 100;
            TagProgressText.Text =
                $"标注完成：处理 {result.Processed} 张 · 有标签 {result.WithTags} 张 · 失败 {result.Failed} 张";

            UpdateSummary();
            UpdateTagOptions();
            UpdateGrid();
            ShowNotice($"图片标注完成：{result.WithTags} 张表情有标签", InfoBarSeverity.Success, true);
        }
        catch (OperationCanceledException)
        {
            TagProgressText.Text = "标注已停止，已完成的结果已保存。";
            UpdateSummary();
            UpdateTagOptions();
            UpdateGrid();
            ShowNotice("图片标注已停止", InfoBarSeverity.Warning, true);
        }
        catch (Exception error)
        {
            TagProgressBar.IsIndeterminate = false;
            TagProgressText.Text = $"标注失败：{error.Message}";
            ShowNotice($"图片标注失败：{error.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _tagRunning = false;
            _tagCts?.Dispose();
            _tagCts = null;
            WechatButton.IsEnabled = true;
            PcQqButton.IsEnabled = true;
            TagProgressBar.IsIndeterminate = false;
            UpdateAiUi();
        }
    }

    private async void ShowNotice(string message, InfoBarSeverity severity, bool autoClose = false)
    {
        var version = ++_noticeVersion;
        NoticeBar.Severity = severity;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;

        if (!autoClose) return;
        await Task.Delay(3200);
        if (version == _noticeVersion)
        {
            NoticeBar.IsOpen = false;
        }
    }

    private static string SourceLabel(LibraryItem item) => item.Source switch
    {
        "wechat" => "微信",
        "douyin" => "抖音",
        "telegram" => "Telegram",
        "memecub" => "MemeCub",
        _ => "QQ",
    };

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{Math.Round(bytes / 1024.0)} KB";
        return $"{bytes / 1024.0 / 1024.0:0.0} MB";
    }

    private sealed record TagOption(string Tag, string Display);

    private sealed record AccountOption(string Id, string Display, string Directory);

    private sealed record PhoneAccountOption(string Uin, string Display, int Favorites);
}
