using System.Diagnostics;
using System.IO.Compression;
using StickerPocket.Core;
using StickerPocket.Core.Telegram;
using StickerPocket.Core.WeChat;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
    /// <summary>当前分组筛选：null = 全部，空串 = 未分组，其余为分组 Id。</summary>
    private string? _groupFilter;
    private bool _groupsExpanded = true;
    private readonly Dictionary<string, NavigationViewItem> _groupNavItems = new();
    private string _groupNavSignature = "";
    private bool _loaded;
    private bool _syncing;
    private bool _deviceRefreshing;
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
        _memecub.ApiKey = app.Settings.MemecubApiKey;
        UpdateMemecubUi();
        if (!string.IsNullOrWhiteSpace(app.Settings.MemecubApiKey))
        {
            // 后台拉一次额度，别拖慢启动。
            _ = RefreshMemecubQuotaAsync();
        }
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
                SetAdbChip("本机 ADB 可用", Microsoft.UI.Colors.LimeGreen, $"{adb.Version}{Environment.NewLine}{adb.Path}");
            }
            catch (InvalidOperationException error)
            {
                _phoneDeviceReady = false;
                SetAdbChip("本机 ADB 不可用", Microsoft.UI.Colors.Tomato, error.Message);
                SetDeviceChip("设备未检测", Microsoft.UI.Colors.Goldenrod, "请检查数据线连接与手机 USB 调试");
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

    /* ------------------------------------------------------------------ */
    /* 表情来源：QQ / 微信的目录与账号                                      */
    /* ------------------------------------------------------------------ */

    private List<PcQqSource> _qqSources = new();
    private List<WeChatAccount> _wechatAccounts = new();
    private List<TelegramAccount> _telegramAccounts = new();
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
        var accounts = new List<TelegramAccount>();
        try
        {
            var directory = settings.TelegramDirectory;
            probe = await Task.Run(() => _telegramService.Find(directory));
            if (probe != null)
            {
                accounts = await Task.Run(() => TelegramTdata.FindAccounts(directory));
            }
        }
        catch
        {
            // 探测失败按未找到处理，导入时再给出具体原因。
        }

        _telegramProbe = probe;
        _telegramAccounts = accounts;
        var configured = string.IsNullOrWhiteSpace(settings.TelegramDirectory) ? "自动探测" : "手动指定";
        TelegramSettingsDot.Fill = new SolidColorBrush(
            probe == null ? Microsoft.UI.Colors.Tomato : Microsoft.UI.Colors.LimeGreen);
        TelegramSettingsStatus.Text = probe == null
            ? "未找到"
            : accounts.Count > 1
                ? $"已找到 {accounts.Count} 个账号"
                : "已找到";
        TelegramSourcePath.Text = probe == null
            ? "未找到 Telegram 桌面版数据。请先在本机登录桌面版，或点「手动选择目录…」指定 tdata 目录。"
            : $"{configured}：{probe.TdataPath}";

        FillTelegramAccounts(settings.TelegramAccount);
    }

    /// <summary>填充 Telegram 账号下拉，并同步导入卡片上的账号提示。</summary>
    private void FillTelegramAccounts(string? selectedId)
    {
        var options = _telegramAccounts
            .Select((account) => new AccountOption(account.Id, TelegramAccountLabel(account), account.Directory))
            .ToList();

        _sourceUiUpdating = true;
        try
        {
            // 没存过选择时，默认落在第一个账号上：导入侧的兜底也是它，界面上不能显示成别的账号
            var defaultId = _telegramAccounts.FirstOrDefault((account) => account.Index == 0)?.Id
                            ?? options.FirstOrDefault()?.Id;
            TelegramAccountBox.ItemsSource = options;
            TelegramAccountBox.SelectedItem =
                options.FirstOrDefault((option) =>
                    string.Equals(option.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault((option) =>
                    string.Equals(option.Id, defaultId, StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault();
        }
        finally
        {
            _sourceUiUpdating = false;
        }

        UpdateTelegramAccountHint();
    }

    private void UpdateTelegramAccountHint()
    {
        if (TelegramAccountBox.SelectedItem is AccountOption selected)
        {
            // 与 QQ / 微信卡片保持一致：只报账号，不带时间，避免和下面的说明挤在一起
            TelegramAccountHint.Text = _telegramAccounts.Count > 1
                ? $"Telegram 账号：{selected.Id}，可在「设置 → 表情来源」中切换"
                : $"Telegram 账号：{selected.Id}";
            TelegramAccountHint.Visibility = Visibility.Visible;
        }
        else
        {
            TelegramAccountHint.Text = string.Empty;
            TelegramAccountHint.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>与微信账号一致：直接显示账号目录名 + 最近更新时间，便于和微信的 wxid 对照。</summary>
    private static string TelegramAccountLabel(TelegramAccount account)
    {
        var time = account.ModifiedUtc == DateTime.MinValue
            ? "时间未知"
            : $"{account.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm} 更新";
        return $"{account.Id}（{time}）";
    }

    private void OnTelegramAccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_sourceUiUpdating) return;
        if (!ReferenceEquals(sender, TelegramAccountBox)) return;
        if (TelegramAccountBox.SelectedItem is not AccountOption option) return;

        var app = (App)Application.Current;
        app.Settings.TelegramAccount = option.Id;
        try
        {
            app.Settings.Save(app.DataDirectory);
        }
        catch (Exception error)
        {
            ShowNotice($"保存 Telegram 账号失败：{error.Message}", InfoBarSeverity.Error);
        }

        UpdateTelegramAccountHint();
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
                    converter,
                    ((App)Application.Current).Settings.TelegramAccount);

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
            // 添加动作在对话框里完成，这里只拿到一共加了多少张。
            var added = await PickImportItemsAsync(source, cache, details, groupItems);
            if (added == 0) return;

            ClearSelection();
            _items = _store.Data.Items;
            IndexItems();
            SelectSection("library");
            RefreshAll(preserveScroll: true);
            ShowNotice($"已从{source}添加 {added} 张表情。", InfoBarSeverity.Success, true);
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

    /// <summary>
    /// 导入候选选择器。主按钮不关闭对话框：先弹分组菜单，添加成功后把已入库的候选移出列表，
    /// 用户可以接着挑剩下的继续添加。返回本次一共添加了多少张。
    /// </summary>
    private async Task<int> PickImportItemsAsync(string source, LibraryStore cache, List<string> details, bool groupItems)
    {
        var items = cache.Data.Items;
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visible = items;
        var updating = false;
        var totalAdded = 0;
        var adding = false;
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
        // 分组名缓存：刷新数量时只改 Header，不重建 tab，避免丢失当前分类的选中状态。
        var packNames = new Dictionary<string, string>(StringComparer.Ordinal);
        TabView? groups = null;

        void RefreshTabHeaders()
        {
            if (groups == null || groups.TabItems.Count == 0) return;
            ((TabViewItem)groups.TabItems[0]).Header = $"全部 ({items.Count})";
            if (groups.TabItems.Count > 1)
            {
                ((TabViewItem)groups.TabItems[1]).Header =
                    $"我的收藏 ({items.Count(item => item.PhoneImportGroups.ContainsKey(""))})";
            }
            for (var i = 2; i < groups.TabItems.Count; i++)
            {
                var tab = (TabViewItem)groups.TabItems[i];
                var key = tab.Tag as string ?? "";
                var name = packNames.TryGetValue(key, out var cached) ? cached : key;
                tab.Header = $"{name} ({items.Count(item => item.PhoneImportGroups.ContainsKey(key))})";
            }
        }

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
                var name = pack.First().Value;
                var label = $"{name} ({pack.Count()})";
                packNames[pack.Key] = name;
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

        // 「添加到」做成 SplitButton：点主体直接用当前目标分组添加，点右侧箭头才展开分组列表。
        string? targetGroupId = null;
        var targetLabel = new TextBlock
        {
            Text = "未分组",
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.75,
        };
        var addLabel = new TextBlock { Text = "添加到", VerticalAlignment = VerticalAlignment.Center };
        var addContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addContent.Children.Add(addLabel);
        addContent.Children.Add(targetLabel);
        var addButton = new SplitButton
        {
            Content = addContent,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 220,
            IsEnabled = false,
        };

        // 「完成」也放进内容区，和「添加到」同一行靠底 —— ContentDialog 自带的按钮区
        // 只能放标准按钮，且底部内边距会把内容顶上去，留出一条空白。
        var doneButton = new Button
        {
            Content = "完成",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 120,
        };
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentStyle)
            && accentStyle is Style accentButtonStyle)
        {
            doneButton.Style = accentButtonStyle;
        }

        var actionBar = new Grid { Margin = new Thickness(0, 12, 0, 0), ColumnSpacing = 12 };
        actionBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(addButton, 0);
        Grid.SetColumn(doneButton, 1);
        actionBar.Children.Add(addButton);
        actionBar.Children.Add(doneButton);

        MenuFlyoutItem MakeGroupItem(string? id, string name)
        {
            var entry = new MenuFlyoutItem { Text = name };
            if (string.Equals(id ?? "", targetGroupId ?? "", StringComparison.Ordinal))
            {
                entry.Icon = new FontIcon { Glyph = "\uE73E" };
            }
            entry.Click += async (_, _) =>
            {
                targetGroupId = id;
                targetLabel.Text = name;
                await AddSelectedAsync(id, name);
            };
            return entry;
        }

        void RebuildGroupMenu()
        {
            var menu = new MenuFlyout();
            menu.Items.Add(MakeGroupItem(null, "未分组"));
            foreach (var group in _store.Data.Groups)
            {
                menu.Items.Add(MakeGroupItem(group.Id, group.Name));
            }
            addButton.Flyout = menu;
        }

        // 只保留一处滚动：列表自己滚。
        // 之前是「ContentDialog 模板里的 ContentScrollViewer + 外层 ScrollViewer + 固定高度的 GridView」
        // 三层叠在一起，右侧出现的滚动条对应的其实是外层（可滚动范围只有几十像素），
        // 拖动它几乎没有反应，而列表内容再长也拖不动。
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(content, 0);
        Grid.SetRow(preview, 1);
        Grid.SetRow(actionBar, 2);
        body.Children.Add(content);
        body.Children.Add(preview);
        body.Children.Add(actionBar);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"添加表情 · {source}",
            Content = body,
            DefaultButton = ContentDialogButton.None,
        };
        doneButton.Click += (_, _) => dialog.Hide();
        var root = XamlRoot;
        dialog.Resources["ContentDialogMinWidth"] = 0d;
        // 默认上限是 548，这里放宽到接近窗口宽：右侧那条空隙就是被这个上限截出来的。
        dialog.Resources["ContentDialogMaxWidth"] = 1440d;
        dialog.Resources["ContentDialogMaxHeight"] = 820d;

        void UpdateDialogSize()
        {
            var size = root.Size;
            var width = Math.Clamp(size.Width - 32, 1, 1440);
            body.Width = Math.Max(1, width - 52);
            // 底部按钮区已经挪进内容区，这里不再为它预留高度，让操作栏真正贴底。
            body.Height = Math.Clamp(size.Height - 132, 320, 700);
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
            addButton.IsEnabled = selected.Count > 0;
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

        async Task AddSelectedAsync(string? groupId, string groupLabel)
        {
            if (adding || selected.Count == 0) return;
            adding = true;
            addButton.IsEnabled = false;
            try
            {
                var picked = selected.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var added = await _store.AddFromCacheAsync(cache, picked, groupId);
                if (added == 0)
                {
                    ShowNotice("选中的表情已经在库里了", InfoBarSeverity.Informational, true);
                    return;
                }

                totalAdded += added;
                // 已入库的从候选池移走，列表里只剩还没添加的，方便继续挑。
                var known = _store.Data.Items.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                items.RemoveAll(item => known.Contains(item.Id));
                selected.Clear();
                _items = _store.Data.Items;
                IndexItems();

                RefreshTabHeaders();
                RefreshCandidates();
                ShowNotice(
                    items.Count == 0
                        ? $"已把 {added} 张添加到「{groupLabel}」，候选已全部处理完"
                        : $"已把 {added} 张添加到「{groupLabel}」，可以继续选择",
                    InfoBarSeverity.Success, true);
            }
            finally
            {
                adding = false;
                addButton.IsEnabled = selected.Count > 0;
                RebuildGroupMenu();
            }
        }

        // 点主体：直接用当前目标分组添加；点右侧箭头：展开分组列表换目标（选中即添加）。
        addButton.Click += async (_, _) => await AddSelectedAsync(targetGroupId, targetLabel.Text);
        RebuildGroupMenu();

        UpdateDialogSize();
        RefreshCandidates();
        root.Changed += OnDialogRootChanged;
        try
        {
            await dialog.ShowAsync();
            return totalAdded;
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
    {        _byId.Clear();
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

    /// <summary>按侧边栏选中的分组收窄范围；未选分组时保持全部。</summary>
    private List<LibraryItem> GroupScope()
    {
        var items = StarScope();
        if (_groupFilter == null) return items;
        var groupId = _groupFilter;
        return items.Where((item) => string.Equals(item.GroupId ?? "", groupId, StringComparison.Ordinal)).ToList();
    }

    private List<LibraryItem> SourceScope()
    {
        var items = GroupScope();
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
        UpdateGroupNavItems();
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

    /// <summary>
    /// 重建侧边栏的分组项：始终有「未分组」打底，自建分组按创建顺序排在后面。
    /// 分组和数量都没变时只同步展开状态，避免每次筛选都重建导航项。
    /// </summary>
    private void UpdateGroupNavItems()
    {
        var entries = new List<(string Tag, string Text)>
        {
            ("group:", $"未分组（{_store.CountInGroup("")}）"),
        };
        entries.AddRange(_store.Data.Groups.Select((group) =>
            ($"group:{group.Id}", $"{group.Name}（{_store.CountInGroup(group.Id)}）")));

        var signature = string.Join("\u001f", entries.Select((entry) => entry.Tag + "\u001e" + entry.Text));
        if (string.Equals(signature, _groupNavSignature, StringComparison.Ordinal))
        {
            ApplyGroupExpanded();
            return;
        }
        _groupNavSignature = signature;

        var selectedTag = (NavView.SelectedItem as NavigationViewItem)?.Tag as string;

        foreach (var old in _groupNavItems.Values)
        {
            NavView.MenuItems.Remove(old);
        }
        _groupNavItems.Clear();

        var anchor = NavView.MenuItems.IndexOf(LibraryNavItem);
        var index = anchor < 0 ? NavView.MenuItems.Count : anchor + 1;
        foreach (var (tag, text) in entries)
        {
            // 不带图标：分组靠缩进表达层级，左缘与「表情库」的文字对齐。
            var item = new NavigationViewItem
            {
                Tag = tag,
                Content = text,
                Margin = new Thickness(32, 0, 0, 0),
            };

            var groupId = tag["group:".Length..];
            var deleteItem = new MenuFlyoutItem
            {
                Text = "删除分组",
                Tag = groupId,
                // 「未分组」是内置兜底分组，不提供删除。
                IsEnabled = groupId.Length > 0,
            };
            // 与表情卡片的「删除」保持同一套危险色。
            if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var critical)
                && critical is Brush criticalBrush)
            {
                deleteItem.Foreground = criticalBrush;
            }
            deleteItem.Click += OnDeleteGroupClick;
            var menu = new MenuFlyout();
            menu.Items.Add(deleteItem);
            item.ContextFlyout = menu;

            NavView.MenuItems.Insert(index++, item);
            _groupNavItems[tag] = item;
        }

        ApplyGroupExpanded();

        if (selectedTag != null && _groupNavItems.TryGetValue(selectedTag, out var selected))
        {
            NavView.SelectedItem = selected;
        }
        else if (selectedTag != null && selectedTag.StartsWith("group:", StringComparison.Ordinal))
        {
            // 选中的分组已经不在了，退回全部表情。
            SelectSection("library");
        }
    }

    private void ApplyGroupExpanded()
    {
        foreach (var item in _groupNavItems.Values)
        {
            item.Visibility = _groupsExpanded ? Visibility.Visible : Visibility.Collapsed;
        }

        GroupExpandGlyph.Glyph = _groupsExpanded ? "\uE70E" : "\uE70D";
        ToolTipService.SetToolTip(GroupExpandButton, _groupsExpanded ? "收起分组" : "展开分组");
    }

    private void OnToggleGroupsClick(object sender, RoutedEventArgs e)
    {
        _groupsExpanded = !_groupsExpanded;
        ApplyGroupExpanded();

        // 收起时看不到分组项，先把视图退回全部表情，免得停在一个不可见的选中项上。
        if (!_groupsExpanded && _groupFilter != null)
        {
            SelectSection("library");
        }
    }

    private async void OnCreateGroupClick(object sender, RoutedEventArgs e)
    {
        var input = new TextBox
        {
            PlaceholderText = "例如：猫猫、工作用、沙雕图",
            MaxLength = 24,
        };
        var hint = new TextBlock
        {
            FontSize = 12,
            Visibility = Visibility.Collapsed,
        };
        if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var critical) && critical is Brush brush)
        {
            hint.Foreground = brush;
        }
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = "分组名称", FontSize = 12 });
        body.Children.Add(input);
        body.Children.Add(hint);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "新建分组",
            Content = body,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        // 名称不合法时不关对话框，就地提示。
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var name = (input.Text ?? "").Trim();
            if (name.Length == 0)
            {
                args.Cancel = true;
                hint.Text = "请输入分组名称";
                hint.Visibility = Visibility.Visible;
                return;
            }

            if (_store.Data.Groups.Any((group) => string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                args.Cancel = true;
                hint.Text = "已有同名分组";
                hint.Visibility = Visibility.Visible;
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var created = await _store.CreateGroupAsync(input.Text ?? "");
        if (created == null)
        {
            ShowNotice("新建分组失败，请换一个名称重试", InfoBarSeverity.Warning, true);
            return;
        }

        _groupsExpanded = true;
        UpdateGroupNavItems();
        ShowNotice($"已创建分组「{created.Name}」", InfoBarSeverity.Success, true);
    }

    private async void OnDeleteGroupClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string groupId || groupId.Length == 0) return;

        var group = _store.Data.Groups.FirstOrDefault((candidate) => candidate.Id == groupId);
        if (group == null) return;

        // 分组里还有表情就不允许删，避免表情变成找不到归属的孤儿数据。
        var count = _store.CountInGroup(groupId);
        if (count > 0)
        {
            var blocked = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "无法删除分组",
                Content = new TextBlock
                {
                    Text = $"「{group.Name}」里还有 {count} 张表情。先把它们移动到其他分组或「未分组」，再删除这个分组。",
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "知道了",
            };
            await blocked.ShowAsync();
            return;
        }

        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"删除分组「{group.Name}」？",
            Content = new TextBlock
            {
                Text = "只删除分组本身，不影响任何表情。",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        if (!await _store.DeleteGroupAsync(groupId))
        {
            ShowNotice("删除分组失败，该分组里可能还有表情", InfoBarSeverity.Warning, true);
            return;
        }

        if (_groupFilter == groupId)
        {
            // 正在看这个分组，先退回全部，再刷新（SelectSection 内部会重建）。
            _groupFilter = null;
            SelectSection("library");
        }
        else
        {
            RefreshAll();
        }

        ShowNotice($"已删除分组「{group.Name}」", InfoBarSeverity.Success, true);
    }

    private void UpdateFilterButtons()
    {
        var scope = GroupScope();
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
        var groupName = GroupDisplayName();
        LibraryTitleText.Text = groupName == null ? "表情库" : $"表情库 · {groupName}";

        ExportAllButton.IsEnabled = BaseItems().Count > 0;
        ExportAllButton.Content = groupName != null && !_starredOnly && _sourceFilter == "all"
            ? "导出分组"
            : _starredOnly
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

    /// <summary>当前分组名；未按分组筛选时返回 null。</summary>
    private string? GroupDisplayName()
    {
        if (_groupFilter == null) return null;
        if (_groupFilter.Length == 0) return "未分组";
        return _store.Data.Groups.FirstOrDefault((group) => group.Id == _groupFilter)?.Name;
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
        EmptyText.Visibility = Visibility.Visible;
        if (_items.Count == 0)
        {
            EmptyTitle.Text = "表情库还是空的";
            EmptyText.Text = "先到「导入」标签同步手机 QQ、读取电脑 QQ、微信或抖音表情。";
            EmptyActionButton.Content = "去导入";
            _emptyAction = "import";
            return;
        }

        if (_groupFilter != null && GroupScope().Count == 0)
        {
            var groupName = GroupDisplayName() ?? "这个分组";
            EmptyTitle.Text = _groupFilter.Length == 0
                ? "未分组里还没有表情"
                : $"「{groupName}」里还没有表情";
            var hint = _starredOnly ? "这个分组里没有标记过的表情，可以取消「只看标记」再看。" : "";
            EmptyText.Text = hint;
            EmptyText.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyActionButton.Content = "查看全部";
            _emptyAction = "group";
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
        MoveSelectedButton.IsEnabled = _selected.Count > 0;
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
            case "group":
                SelectSection("library");
                return;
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
            // 搜索响应里带了剩余额度，顺手把按钮上的数字刷新一下。
            UpdateMemecubUi();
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

    /// <summary>在线搜索有下载/写入动作时互斥，也避开导入与模型任务。</summary>
    private bool OnlineBusy => _onlineSaving || _syncing || _ocrRunning || _ocrLoading || _tagRunning || _tagLoading;

    private static string OnlineTitle(MemecubResult item) =>
        !string.IsNullOrWhiteSpace(item.TitleZh) ? item.TitleZh
        : !string.IsNullOrWhiteSpace(item.Title) ? item.Title
        : "在线表情";

    private async void OnOnlineResultClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not MemecubResult item || OnlineBusy) return;
        _onlineSaving = true;
        try
        {
            var title = OnlineTitle(item);
            var license = item.License.ValueKind == System.Text.Json.JsonValueKind.Object && item.License.TryGetProperty("name", out var name)
                ? name.GetString() : null;
            var content = new StackPanel { Spacing = 10 };
            if (Uri.TryCreate(item.Url, UriKind.Absolute, out var imageUri) && imageUri.Scheme == Uri.UriSchemeHttps)
                content.Children.Add(new Image { Source = new BitmapImage(imageUri), MaxHeight = 360, Stretch = Stretch.Uniform });
            content.Children.Add(new TextBlock { Text = $"来源：MemeCub · 授权：{license ?? "未知"}。使用前请核实图片授权。", TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = content,
                PrimaryButtonText = "保存到…", SecondaryButtonText = "复制", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            EnableLightDismiss(dialog);
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            if (choice == ContentDialogResult.Secondary)
            {
                await CopyOnlineAsync(item);
                return;
            }
            // 与右键「保存到…」同一逻辑：选完分组再保存。
            var target = await PickOnlineGroupAsync(item);
            if (target == null) return;
            await SaveOnlineAsync(item, target.Tag, target.Display);
        }
        finally
        {
            _onlineSaving = false;
        }
    }

    /// <summary>右键「复制」：下载原图后写入剪贴板。</summary>
    private async void OnOnlineCopyMenuClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemecubResult item || OnlineBusy) return;
        _onlineSaving = true;
        try { await CopyOnlineAsync(item); }
        finally { _onlineSaving = false; }
    }

    /// <summary>右键「保存到…」：先弹窗选择分组，再保存入库。</summary>
    private async void OnOnlineSaveToMenuClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemecubResult item || OnlineBusy) return;
        _onlineSaving = true;
        try
        {
            var target = await PickOnlineGroupAsync(item);
            if (target == null) return;
            await SaveOnlineAsync(item, target.Tag, target.Display);
        }
        finally
        {
            _onlineSaving = false;
        }
    }

    private async Task CopyOnlineAsync(MemecubResult item)
    {
        OnlineStatusText.Text = "正在下载并复制表情…";
        try
        {
            var copy = await _memecub.DownloadForCopyAsync(item);
            OnlineStatusText.Text = await CopyItemAsync(copy) ? "已复制表情。" : "复制失败，请查看提示。";
        }
        catch (Exception error)
        {
            OnlineStatusText.Text = $"复制失败：{error.Message}";
        }
    }

    /// <summary>保存到表情库；groupId 为空归入「未分组」，groupLabel 为空时沿用通用成功文案。</summary>
    private async Task SaveOnlineAsync(MemecubResult item, string? groupId, string? groupLabel)
    {
        OnlineStatusText.Text = "正在下载并保存表情…";
        _syncing = true;
        UpdateAiUi();
        try
        {
            var added = await _memecub.SaveAsync(_store, item, string.IsNullOrEmpty(groupId) ? null : groupId);
            _items = _store.Data.Items;
            IndexItems();
            RefreshAll(preserveScroll: true);
            OnlineStatusText.Text = !added
                ? "该表情已在表情库中。"
                : groupLabel == null
                    ? "已保存到表情库。"
                    : $"已保存到「{groupLabel}」。";
        }
        catch (Exception error)
        {
            OnlineStatusText.Text = $"保存失败：{error.Message}";
        }
        finally
        {
            _syncing = false;
            UpdateAiUi();
        }
    }

    /// <summary>选择保存目标的弹窗：返回 null 表示取消，Tag 为空串表示「未分组」。</summary>
    private async Task<TagOption?> PickOnlineGroupAsync(MemecubResult item)
    {
        var options = new List<TagOption> { new("", "未分组") };
        options.AddRange(_store.Data.Groups.Select((group) => new TagOption(group.Id, group.Name)));

        var picker = new ComboBox
        {
            ItemsSource = options,
            DisplayMemberPath = "Display",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        picker.SelectedItem = options[0];

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = $"把「{OnlineTitle(item)}」保存到：",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(picker);
        if (_store.Data.Groups.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                FontSize = 12,
                Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush,
                Text = "还没有自建分组，可先保存到「未分组」，之后在表情库里再移动到分组。",
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "保存到表情库",
            Content = body,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        EnableLightDismiss(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return picker.SelectedItem as TagOption;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, object> LightDismissHooked = new();

    /// <summary>
    /// ContentDialog 没有原生的点击空白关闭。它的遮罩层不在对话框自己的可视树里，而是 XamlRoot 下
    /// 单独打开的 Popup，Child 是铺满窗口、名为 SmokeLayerBackground 的 Rectangle。
    /// Opened 时这个矩形刚创建（尺寸 0），首次布局后还会换成另一个铺满的新实例，
    /// 所以打开后短暂轮询 open popups，谁先成为铺满的遮罩矩形就给谁挂 Tapped。
    /// </summary>
    private static void EnableLightDismiss(ContentDialog dialog)
    {
        dialog.Opened += (_, _) =>
        {
            var attempts = 0;
            var timer = dialog.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(50);
            timer.IsRepeating = true;
            timer.Tick += (_, _) =>
            {
                // 2 秒内没有出现就放弃；出现后继续巡检到窗口期结束，防止实例被再次替换。
                if (++attempts > 40) timer.Stop();
                else HookSmokeLayer(dialog);
            };
            dialog.Closed += (_, _) => timer.Stop();
            timer.Start();
            HookSmokeLayer(dialog);
        };
    }

    /// <summary>找到当前真正铺满窗口的遮罩矩形并挂 Tapped；返回本次是否找到。</summary>
    private static bool HookSmokeLayer(ContentDialog dialog)
    {
        if (dialog.XamlRoot is not { } root) return false;
        var found = false;

        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (popup.Child is Microsoft.UI.Xaml.Shapes.Rectangle rect)
            {
                // 只认布局完成的遮罩矩形：Opened 时那个 0×0 的实例之后会被替换掉，挂它没用。
                if (rect.ActualWidth > 0 && rect.ActualHeight > 0 &&
                    (rect.Name == "SmokeLayerBackground" ||
                     (rect.ActualWidth >= root.Size.Width * 0.9 && rect.ActualHeight >= root.Size.Height * 0.9)))
                {
                    HookLightDismiss(rect, dialog);
                    found = true;
                }
            }
            else if (popup.Child is DependencyObject host &&
                     FindVisualChild(host, "SmokeLayerBackground") is FrameworkElement smoke)
            {
                HookLightDismiss(smoke, dialog);
                found = true;
            }
        }

        // 兜底：部分样式下遮罩层可能直接长在对话框模板里。
        if (FindVisualChild(dialog, "SmokeLayerBackground") is FrameworkElement inTemplate)
        {
            HookLightDismiss(inTemplate, dialog);
            found = true;
        }
        return found;
    }

    private static void HookLightDismiss(UIElement target, ContentDialog dialog)
    {
        if (!LightDismissHooked.TryAdd(target, new object())) return;
        target.Tapped += (_, args) =>
        {
            args.Handled = true;
            dialog.Hide();
        };
    }

    private static FrameworkElement? FindVisualChild(DependencyObject root, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (FindVisualChild(child, name) is { } found) return found;
        }
        return null;
    }

    /// <summary>导入页右上角入口：跳到设置页的「表情来源」分区。</summary>
    private void OnOpenSourceSettingsClick(object sender, RoutedEventArgs e)
    {
        SelectSection("settings");
        // 设置页刚从折叠切到可见时布局尚未完成，先强制布局再滚动到目标卡片。
        SettingsView.UpdateLayout();
        SourcesCard.StartBringIntoView(new BringIntoViewOptions
        {
            VerticalAlignmentRatio = 0.05,
            AnimationDesired = true,
        });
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
        // 分组项挂的是 "group:<id>"，视图仍然是表情库，只是范围收窄到该分组。
        if (tag.StartsWith("group:", StringComparison.Ordinal))
        {
            _groupFilter = tag["group:".Length..];
            tag = "library";
        }
        else if (tag == "library")
        {
            _groupFilter = null;
        }

        CurrentSection = tag == "library" && _groupFilter != null
            ? $"group:{_groupFilter}"
            : tag;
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

        // 切换分组只是收窄范围，视图共用，需要重算列表与各类计数。
        if (tag == "library" && _loaded)
        {
            RefreshAll();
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

    private async void OnMoveToGroupMenuClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        if (!_byId.TryGetValue(id, out var item)) return;
        await MoveToGroupAsync(new List<LibraryItem> { item });
    }

    private async void OnMoveSelectedClick(object sender, RoutedEventArgs e)
    {
        var items = _selected
            .Select((id) => _byId.TryGetValue(id, out var item) ? item : null)
            .Where((item) => item != null)
            .Cast<LibraryItem>()
            .ToList();
        await MoveToGroupAsync(items);
    }

    /// <summary>弹出分组选择框，把表情移过去；选「未分组」等于从当前分组移出。</summary>
    private async Task MoveToGroupAsync(IReadOnlyList<LibraryItem> items)
    {
        if (items.Count == 0) return;

        if (_store.Data.Groups.Count == 0)
        {
            ShowNotice("还没有自建分组，先点侧边栏「表情库」右侧的按钮新建一个", InfoBarSeverity.Informational, true);
            return;
        }

        var options = new List<TagOption> { new("", "未分组") };
        options.AddRange(_store.Data.Groups.Select((group) => new TagOption(group.Id, group.Name)));

        var picker = new ComboBox
        {
            ItemsSource = options,
            DisplayMemberPath = "Display",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var current = options.FirstOrDefault((option) => option.Tag == (items[0].GroupId ?? ""));
        picker.SelectedItem = current ?? options[0];

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = items.Count == 1
                ? $"把「{items[0].Name}」移动到："
                : $"把选中的 {items.Count} 张表情移动到：",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(picker);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "移动到分组",
            Content = body,
            PrimaryButtonText = "移动",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (picker.SelectedItem is not TagOption target) return;

        var moved = await _store.MoveToGroupAsync(items.Select((item) => item.Id), target.Tag);
        if (moved == 0)
        {
            ShowNotice("这些表情已经在该分组里了", InfoBarSeverity.Informational, true);
            return;
        }

        _selected.Clear();
        RefreshAll();
        ShowNotice($"已把 {moved} 张表情移到「{target.Display}」", InfoBarSeverity.Success, true);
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

    private async void OnAboutStarClick(object sender, RoutedEventArgs e)
    {
        await OpenInBrowserAsync(UpdateService.RepositoryUrl);
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;

        var original = button.Content;
        button.IsEnabled = false;
        button.Content = "检查中…";
        try
        {
            var latest = await UpdateService.GetLatestAsync(CancellationToken.None);
            var current = UpdateService.CurrentVersion;
            if (latest == null)
            {
                ShowNotice("没有取到发布信息：仓库可能还没发布正式版本，或网络不通。",
                    InfoBarSeverity.Informational, true);
                return;
            }

            if (latest.Version <= current)
            {
                await new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "已是最新版本",
                    Content = new TextBlock
                    {
                        Text = $"当前版本 {current.ToString(3)}，已经是最新的了。",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    CloseButtonText = "知道了",
                }.ShowAsync();
                return;
            }

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock
            {
                Text = $"当前版本 {current.ToString(3)}，最新版本 {latest.Version.ToString(3)}。",
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrWhiteSpace(latest.Notes))
            {
                var notes = latest.Notes.Trim();
                body.Children.Add(new ScrollViewer
                {
                    MaxHeight = 240,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock
                    {
                        Text = notes.Length > 1200 ? notes[..1200] + "…" : notes,
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    },
                });
            }

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"发现新版本 {latest.Version.ToString(3)}",
                Content = body,
                PrimaryButtonText = "前往下载",
                CloseButtonText = "以后再说",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                await OpenInBrowserAsync(latest.PageUrl);
            }
        }
        catch (Exception error)
        {
            ShowNotice($"检查更新失败：{error.Message}", InfoBarSeverity.Warning, true);
        }
        finally
        {
            button.Content = original;
            button.IsEnabled = true;
        }
    }

    private static async Task OpenInBrowserAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        await Windows.System.Launcher.LaunchUriAsync(uri);
    }

    private void OnOpenMemecubClick(object sender, RoutedEventArgs e)
    {
        _ = OpenInBrowserAsync("https://memecub.com");
    }

    private async void OnMemecubLoginClick(object sender, RoutedEventArgs e)
    {
        var app = (App)Application.Current;
        if (string.IsNullOrWhiteSpace(app.Settings.MemecubApiKey))
        {
            await ShowMemecubLoginAsync();
            return;
        }

        MemecubLoginButton.IsEnabled = false;
        try
        {
            var body = new StackPanel { Spacing = 16 };
            var loading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            loading.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20 });
            loading.Children.Add(new TextBlock
            {
                Text = "正在读取账号信息…",
                VerticalAlignment = VerticalAlignment.Center,
            });
            body.Children.Add(loading);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "MemeCub 账号",
                Content = body,
                PrimaryButtonText = "退出登录",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Close,
            };

            // 关键：先让弹窗显示出来，数据回来再填内容。
            // 之前是先 await 网络再 ShowAsync，点击后要空等一个完整往返（1~3 秒）才有反应。
            var closeTask = dialog.ShowAsync();
            try
            {
                var info = await _memecub.GetAccountAsync(CancellationToken.None);
                body.Children.Clear();
                if (info == null)
                {
                    body.Children.Add(new TextBlock
                    {
                        Text = "没能读到账号信息：API Key 可能已失效，或网络不通。",
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
                else
                {
                    FillAccountBody(body, info);
                }
            }
            catch (Exception error)
            {
                body.Children.Clear();
                body.Children.Add(new TextBlock
                {
                    Text = $"读取失败：{error.Message}",
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            if (await closeTask != ContentDialogResult.Primary) return;

            app.Settings.MemecubApiKey = null;
            app.Settings.Save(_store.DataDirectory);
            _memecub.SignOut();
            UpdateMemecubUi();
            ShowNotice("已退出 MemeCub 账号，搜索回到匿名配额", InfoBarSeverity.Informational, true);
        }
        finally
        {
            MemecubLoginButton.IsEnabled = true;
        }
    }

    /// <summary>把账号信息填进弹窗内容区：昵称、邮箱、额度、套餐。</summary>
    private static void FillAccountBody(StackPanel body, MemecubAccountInfo info)
    {
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        var identity = new StackPanel { Spacing = 2 };
        if (info.Name.Length > 0)
        {
            identity.Children.Add(new TextBlock
            {
                Text = info.Name,
                FontSize = 20,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (info.Email.Length > 0)
        {
            identity.Children.Add(new TextBlock
            {
                Text = info.Email,
                FontSize = 12.5,
                Foreground = secondary,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (identity.Children.Count > 0)
        {
            body.Children.Add(identity);
        }

        // 额度在左、套餐在右，同一行底部对齐。
        if (info.Credits is int remaining || info.Plan.Length > 0)
        {
            var summary = new Grid { ColumnSpacing = 24 };
            summary.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            summary.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (info.Credits is int credits)
            {
                var quota = new StackPanel { Spacing = 2 };
                quota.Children.Add(new TextBlock
                {
                    Text = credits.ToString(),
                    FontSize = 32,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                });
                quota.Children.Add(new TextBlock
                {
                    Text = "本月剩余搜索额度",
                    FontSize = 12,
                    Foreground = secondary,
                });
                summary.Children.Add(quota);
            }

            if (info.Plan.Length > 0)
            {
                // 和左侧额度同一套结构：大字在上、小标签在下。
                var plan = new StackPanel
                {
                    Spacing = 2,
                    VerticalAlignment = VerticalAlignment.Bottom,
                };
                plan.Children.Add(new TextBlock
                {
                    Text = info.Plan,
                    FontSize = 32,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                });
                plan.Children.Add(new TextBlock
                {
                    Text = "套餐",
                    FontSize = 12,
                    Foreground = secondary,
                });
                Grid.SetColumn(plan, 1);
                summary.Children.Add(plan);
            }

            body.Children.Add(summary);
        }
    }

    private async Task ShowMemecubLoginAsync()
    {
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock
        {
            Text = "在 memecub.com 登录后，到开发者页面复制以 mb_ 开头的 API Key 粘贴到这里。"
                 + "带上账号后搜索按每月 1000 次额度计算，匿名只有每天 20 次。",
            TextWrapping = TextWrapping.Wrap,
        });

        var openButton = new Button { Content = "打开 memecub.com 登录页" };
        openButton.Click += async (_, _) => await OpenInBrowserAsync("https://memecub.com/login");
        body.Children.Add(openButton);

        var input = new TextBox
        {
            Header = "API Key",
            PlaceholderText = "mb_...",
        };
        body.Children.Add(input);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "登录 MemeCub",
            Content = body,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        input.TextChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = input.Text.Trim().Length >= 8;
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var key = input.Text.Trim();
        if (key.Length == 0) return;

        // 先用这个 key 探一次账号接口：无效就别存下来，顺便把额度带回来显示。
        var previous = _memecub.ApiKey;
        _memecub.ApiKey = key;
        var valid = await _memecub.ValidateKeyAsync(CancellationToken.None);
        if (valid == false)
        {
            _memecub.ApiKey = previous;
            ShowNotice("这个 API Key 无效，请回 memecub.com 重新复制一个", InfoBarSeverity.Error, true);
            return;
        }

        var app = (App)Application.Current;
        app.Settings.MemecubApiKey = key;
        app.Settings.Save(_store.DataDirectory);
        UpdateMemecubUi();
        ShowNotice(
            valid == null
                ? "已保存 MemeCub API Key，但暂时没能校验额度"
                : "已登录 MemeCub，之后的搜索会带上账号额度",
            InfoBarSeverity.Success, true);
    }

    private async Task RefreshMemecubQuotaAsync()
    {
        await _memecub.ValidateKeyAsync(CancellationToken.None);
        UpdateMemecubUi();
    }

    private void UpdateMemecubUi()
    {
        var key = ((App)Application.Current).Settings.MemecubApiKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            MemecubLoginButton.Content = "登录";
            ToolTipService.SetToolTip(MemecubLoginButton, "登录 MemeCub 账号，把每天 20 次提升到每月 1000 次");
            return;
        }

        var quota = _memecub.RemainingQuota;
        MemecubLoginButton.Content = "已登录";
        ToolTipService.SetToolTip(MemecubLoginButton,
            quota is int value ? $"点击查看账号信息（本月剩余 {value} 次）" : "点击查看账号信息与剩余额度");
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
