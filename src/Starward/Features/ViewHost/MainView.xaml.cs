using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Path = System.IO.Path;
using Starward.Features.Background;
using Starward.Features.DboZero;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Linq;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace Starward.Features.ViewHost;

/// <summary>
/// 第三階段改造：主畫面接真實更新邏輯。
/// 服務層（Features/DboZero）自 DBOZero-Updater NoLaunch 版 v1.6.48 搬入：
/// 版本檢查／補丁下載套用／修復／伺服器狀態／依賴檢查／工具。
/// 只做更新，不啟動遊戲、不登入帳號。UI 文字走 DboStrings 三語（stage8 即時切換）。
/// </summary>
[INotifyPropertyChanged]
public sealed partial class MainView : UserControl
{

    public static MainView Current { get; private set; }


    private readonly DboPathService _pathService = new();

    // 第八階段：線上圖庫 + 影片背景
    private readonly DboBackgroundService _backgroundService = new();
    private bool _backgroundVideoWanted;   // 目前背景是影片且視窗可見時應播放（托盤暫停/恢復用）
    private string _backgroundVideoPath = ""; // 已載入播放器的影片路徑，避免重複 LoadBackground 時重啟影片
    private bool _backgroundVideoFailedHooked;

    // 第八階段：多語言。XAML 原文（繁中）首次翻譯時存這裡，之後依原文反查 key。
    // 不用 Tag 存：NavigationViewItem/ComboBoxItem/ListViewItem 的 Tag 已有用途，覆蓋會壞功能。
    private readonly Dictionary<DependencyObject, Dictionary<string, string>> _i18nOriginals = new();

    private GameUpdatesIndex? _index;
    private bool _updateInProgress;
    private bool _checking;
    private bool _serverChecking;
    private bool _depsInstalling;
    private bool _toolBusy;
    private bool _aboutLoaded;
    private GameUpdateService.Phase _lastPhase;

    // 第九階段：公告橫幅（關閉只影響本次執行，下次啟動重新顯示最新公告）
    private AnnouncementService.Banner? _announcement;
    private bool _announcementDismissed;

    // 第九階段：自更新下載取消來源（null = 目前沒有下載在跑）
    private System.Threading.CancellationTokenSource? _selfUpdateCts;

    // 下載進度彙總（多補丁並行時用 bytes 總和換算，抄原 HomePage）
    private readonly Dictionary<string, (long Done, long Total)> _dlProgress = new();
    private int _dlMaxCurrent;
    private double _lastProgressPct = -1;
    private DateTime _lastProgressAt = DateTime.MinValue;
    private long _speedLastBytes;
    private DateTime _speedLastAt = DateTime.MinValue;
    private double _speedBytesPerSec;

    /// <summary>stage12 遊戲登入伺服器解析順序：
    /// 1) 遊戲目錄 ConfigOptions.xml 的 ip/port（官方啟動器寫入，換服/換 IP 自動跟上）；
    /// 2) ServerHostname（DNS 名，程式碼內目前無既有 hostname 可用，留空待官方公布後填，
    ///    不編造域名）；
    /// 3) 下方寫死 IP 僅作 fallback（原 ConfigOptions.xml 實測值）。
    /// 解析結果快取 60 秒，伺服器狀態每 30 秒重測不會反覆讀檔。</summary>
    private const string ServerHostname = "";
    private const string ServerHostFallback = "15.235.105.187";
    private const int ServerPortFallback = 40200;
    private static (string Host, int Port) _serverEndpointCache = (ServerHostFallback, ServerPortFallback);
    private static DateTime _serverEndpointCacheAt = DateTime.MinValue;

    private static (string Host, int Port) ResolveServerEndpoint()
    {
        if (DateTime.UtcNow - _serverEndpointCacheAt < TimeSpan.FromSeconds(60))
            return _serverEndpointCache;
        string host = ServerHostname.Trim();
        int port = ServerPortFallback;
        try
        {
            string root = GameService.RootDir;
            if (!string.IsNullOrWhiteSpace(root))
            {
                string cfg = Path.Combine(root, "ConfigOptions.xml");
                if (File.Exists(cfg))
                {
                    string text = File.ReadAllText(cfg);
                    var ipMatch = Regex.Match(text, "ip\\s*=\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
                    var portMatch = Regex.Match(text, "port\\s*=\\s*\"(\\d{1,5})\"", RegexOptions.IgnoreCase);
                    if (ipMatch.Success)
                    {
                        string candidate = ipMatch.Groups[1].Value.Trim();
                        // 只接受 IP 或合法 hostname 字元，避免設定檔被塞奇怪內容。
                        if (Regex.IsMatch(candidate, "^[A-Za-z0-9._-]+$"))
                            host = candidate;
                    }
                    if (portMatch.Success
                        && int.TryParse(portMatch.Groups[1].Value, out int parsedPort)
                        && parsedPort is >= 1 and <= 65535)
                        port = parsedPort;
                }
            }
        }
        catch { }
        if (string.IsNullOrWhiteSpace(host)) host = ServerHostFallback;
        _serverEndpointCache = (host, port);
        _serverEndpointCacheAt = DateTime.UtcNow;
        return _serverEndpointCache;
    }

    private readonly SwfBackgroundService _swfService = new();
    private DispatcherTimer? _swfFrameTimer;
    private bool _swfAnimationWanted;   // 目前背景是 SWF 動畫（托盤暫停/恢復用，比照影片背景）
    private List<string> _swfFrames = new();
    private int _swfFrameIndex;
    private DispatcherTimer? _serverTimer;
    private DispatcherTimer? _playTimeTimer;
    private bool _loadingSettings;


    /// <summary>stage12：async void handler 例外出口——寫 log 檔 + 狀態列顯示，
    /// 不吞掉無聲、也不讓例外逸出 UI 執行緒崩潰。log 寫入失敗不二次拋。</summary>
    private void ReportAsyncVoidError(string handlerName, Exception ex)
    {
        try
        {
            string dir = LogDirPath();
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"Starward_{DateTime.Now:yyMMdd}.log");
            File.AppendAllText(file,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {handlerName}: {ex}{Environment.NewLine}");
        }
        catch { }
        try
        {
            StatusText.Text = DboStrings.Format(DboStrings.Keys.FailedDetailFormat, ex.Message);
        }
        catch { }
    }


    public MainView()
    {
        Current = this;
        this.InitializeComponent();
        // stage12 主題單一來源：讀 settings.json 權威值並同步 DB 鏡像
        // （MainWindow 隨後 ThemeFromConfig 讀鏡像，兩邊一致）。
        try { ApplyTheme(SyncThemeMirror()); } catch { }
        // 第八階段：多語言即時切換。先依設定解析語言、訂閱變更事件，再翻譯 XAML 原文
        // 與刷新動態狀態；之後設定頁切語言會經 LanguageChanged 即時重刷，不用重啟。
        DboStrings.ReloadFromSettings();
        DboStrings.LanguageChanged += OnLanguageChanged;
        ApplyLanguage();
        DboShellService.CommandReceived += HandleShellCommand;
        LoadBackground();
        LoadAboutLogo();
        RefreshLocalInfo();
        RefreshDeps();
        // 第九階段：預下載狀態事件（背景執行緒觸發，切回 UI 執行緒）+ 公告橫幅載入
        PreDownloadService.StatusChanged += st => DispatcherQueue.TryEnqueue(() => OnPreDownloadStatus(st));
        _ = LoadAnnouncementAsync();
        // 第十階段：路線選定事件（背景執行緒）→ 主畫面路線+ms；漢化進度；啟動自動檢查漢化
        RouteOptimizationService.SelectionChanged += sel => DispatcherQueue.TryEnqueue(() => RefreshRouteStatus(sel));
        HanhuaOnlineService.ProgressChanged += info => DispatcherQueue.TryEnqueue(() => OnHanhuaProgress(info));
        _ = AutoCheckHanhuaAsync();
        _ = RefreshAsync();
        try { GameService.TryFixFakeX32(); } catch { }

        // 伺服器狀態每 30 秒重測遊戲登入埠
        _serverTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _serverTimer.Tick += (_, _) => _ = CheckGamePortAsync();
        _serverTimer.Start();

        // 遊戲時間每 5 秒更新（同時推給桌面小工具）
        UpdatePlayTime();
        _playTimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _playTimeTimer.Tick += (_, _) => UpdatePlayTime();
        _playTimeTimer.Start();
    }



    #region 多語言（第八階段：即時切換）

    private void OnLanguageChanged(DboLanguage language)
    {
        // 事件可能來自非 UI 執行緒（理論上設定頁在 UI 執行緒觸發，仍保險切回）。
        try { DispatcherQueue.TryEnqueue(ApplyLanguage); }
        catch { ApplyLanguage(); }
    }


    /// <summary>
    /// 套用目前語言：先遞迴翻譯 XAML 原文（繁中），再重刷動態狀態文字
    /// （版本膠囊／伺服器燈／工具狀態／設定狀態等走既有 refresh 方法，
    /// 它們內部的字串已全部改走 DboStrings）。
    /// </summary>
    private void ApplyLanguage()
    {
        try { TranslateTree(this); } catch { }
        try { RefreshLocalInfo(); } catch { }
        try { UpdatePlayTime(); } catch { }
        try { RefreshDeps(); } catch { }
        try { RefreshToolStatus(); } catch { }
        try { RefreshBackgroundSettings(); } catch { }
        try { RefreshProtocolStatus(); } catch { }
        try { RefreshFilesCategory(); } catch { }
        try { LoadAboutLogo(); } catch { }
        try { _ = CheckGamePortAsync(); } catch { }
        // 第九階段：動態文字（預下載列/圖形偵測）依新語言重刷；公告內容本身不翻譯
        try { UpdatePreDownloadPanel(); } catch { }
        try
        {
            if (SettingsCatGraphics.Visibility == Visibility.Visible)
            {
                RefreshGraphicsCategory();
            }
        }
        catch { }
    }


    /// <summary>
    /// 遞迴走 visual tree 翻譯靜態文字。首次見到某控制項的某屬性時把原文
    /// （繁中）存入 _i18nOriginals，之後依原文反查 key 取目前語言。
    /// 若目前值既不是原文、也不是任一語言版本，代表已被程式動態改寫
    /// （狀態文字），不覆蓋，交給 ApplyLanguage 的 refresh 方法重刷。
    /// </summary>
    private void TranslateTree(DependencyObject node)
    {
        switch (node)
        {
            case TextBlock tb:
                tb.Text = TranslateValue(tb, "Text", tb.Text);
                break;
            case ToggleSwitch ts:
                if (ts.Header is string tsHeader)
                {
                    ts.Header = TranslateValue(ts, "Header", tsHeader);
                }
                if (ts.OnContent is string onContent)
                {
                    ts.OnContent = TranslateValue(ts, "OnContent", onContent);
                }
                if (ts.OffContent is string offContent)
                {
                    ts.OffContent = TranslateValue(ts, "OffContent", offContent);
                }
                break;
            case TextBox textBox:
                textBox.PlaceholderText = TranslateValue(textBox, "PlaceholderText", textBox.PlaceholderText);
                if (textBox.Header is string tbHeader)
                {
                    textBox.Header = TranslateValue(textBox, "Header", tbHeader);
                }
                break;
            case ComboBox comboBox:
                comboBox.PlaceholderText = TranslateValue(comboBox, "PlaceholderText", comboBox.PlaceholderText);
                if (comboBox.Header is string cbHeader)
                {
                    comboBox.Header = TranslateValue(comboBox, "Header", cbHeader);
                }
                break;
            case ContentControl cc when cc.Content is string content:
                // Button / CheckBox / RadioButton / HyperlinkButton /
                // ComboBoxItem / NavigationViewItem / ListViewItem 等
                cc.Content = TranslateValue(cc, "Content", content);
                break;
        }

        if (node is FrameworkElement fe
            && ToolTipService.GetToolTip(fe) is string toolTip)
        {
            ToolTipService.SetToolTip(fe, TranslateValue(fe, "ToolTip", toolTip));
        }

        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            TranslateTree(VisualTreeHelper.GetChild(node, i));
        }
    }


    private string TranslateValue(DependencyObject owner, string property, string? current)
    {
        if (string.IsNullOrEmpty(current))
        {
            return current ?? "";
        }
        if (!_i18nOriginals.TryGetValue(owner, out var props))
        {
            props = new Dictionary<string, string>();
            _i18nOriginals[owner] = props;
        }
        if (!props.TryGetValue(property, out string? original))
        {
            // 首次：目前值即 XAML 原文（繁中）。查不到 key 的（檔名、路徑等）不登記、不動。
            if (!DboStrings.TryGetKeyForZhTw(current, out _))
            {
                return current;
            }
            original = current;
            props[property] = original;
        }
        if (!DboStrings.TryGetKeyForZhTw(original, out string key))
        {
            return current;
        }
        // 已被動態改寫（不是原文、也不是任一語言版本）就不覆蓋。
        if (current != original && !DboStrings.IsAnyLanguageVersion(key, current))
        {
            return current;
        }
        return DboStrings.Get(key);
    }

    #endregion



    #region 導航

    private void NavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not NavigationViewItem item)
        {
            return;
        }
        ShowPage(item.Tag as string ?? "DboUpdate");
    }


    /// <summary>切頁共用邏輯：左導航與 Shell 指令（托盤／協定／熱鍵）都走這裡，並同步導航選取。</summary>
    public void ShowPage(string tag)
    {
        tag = tag switch
        {
            "DboTools" or "DboSettings" or "DboAbout" => tag,
            _ => "DboUpdate",
        };
        ShowPanel(UpdatePanel, tag == "DboUpdate");
        ShowPanel(ToolsPanel, tag == "DboTools");
        // 第七階段：關於併入設定頁「關於」分類，左導航關於直接開該分類（內容一致、不重複）
        ShowPanel(SettingsPanel, tag == "DboSettings" || tag == "DboAbout");
        MainView_NavigationView.SelectedItem = tag switch
        {
            "DboTools" => NavigationViewItem_Tools,
            "DboSettings" => NavigationViewItem_Settings,
            "DboAbout" => NavigationViewItem_About,
            _ => NavigationViewItem_Update,
        };
        if (tag == "DboTools")
        {
            RefreshToolStatus();
        }
        else if (tag == "DboSettings")
        {
            LoadSettingsValues();
            if (SettingsCategoryList.SelectedIndex < 0)
            {
                SelectSettingsCategory("General");
            }
        }
        else if (tag == "DboAbout")
        {
            LoadSettingsValues();
            SelectSettingsCategory("About");
        }
    }


    /// <summary>Shell 指令入口（DboShellService.CommandReceived；可能來自非 UI 執行緒，一律切回 UI 執行緒）。
    /// "exit" 由 Shell／主視窗層處理，本頁不重複退出。</summary>
    public void HandleShellCommand(string cmd)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch ((cmd ?? "").Trim().ToLowerInvariant())
            {
                case "check":
                    ShowPage("DboUpdate");
                    _ = RefreshAsync();
                    break;
                case "tools":
                    ShowPage("DboTools");
                    break;
                case "settings":
                    ShowPage("DboSettings");
                    break;
                case "widget":
                    try { DboWidgetWindow.Toggle(); } catch { }
                    break;
                case "show":
                    ShowPage("DboUpdate");
                    break;
                case "exit":
                    break;
            }
        });
    }


    private void UpdatePlayTime()
    {
        try
        {
            var (running, session, total) = PlayTimeService.Tick();
            PlayTimeText.Text = running
                ? DboStrings.Format(DboStrings.Keys.PlayTimeSessionTotal, FormatDuration(session), FormatDuration(total))
                : total > TimeSpan.Zero
                    ? DboStrings.Format(DboStrings.Keys.PlayTimeTotal, FormatDuration(total))
                    : DboStrings.Get(DboStrings.Keys.PlayTimeNone);
            string local = GameService.LocalVersion;
            string version = string.IsNullOrEmpty(local) ? "DBOZero" : $"DBOZero v{local}";
            string play = running ? DboStrings.Format(DboStrings.Keys.PlayingFor, FormatDuration(session)) : DboStrings.Get(DboStrings.Keys.GameNotRunning);
            DboWidgetWindow.UpdateText($"{version} · {ServerGameValue.Text} · {play}");
        }
        catch { }
    }


    private static string FormatDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}";
    }


    /// <summary>頁面切換淡入（OpacityTransition 0.25s）。</summary>
    private static void ShowPanel(Grid panel, bool show)
    {
        if (show)
        {
            panel.Opacity = 0;
            panel.Visibility = Visibility.Visible;
            panel.Opacity = 1;
        }
        else
        {
            panel.Visibility = Visibility.Collapsed;
        }
    }

    #endregion



    #region 背景（自訂圖片 + Starward 主題色擷取）

    private void LoadBackground()
    {
        try
        {
            var (kind, path, _) = _backgroundService.ResolveCurrent();
            switch (kind)
            {
                case DboBackgroundKind.Video when File.Exists(path):
                    ShowVideoBackground(path);
                    break;
                case DboBackgroundKind.SwfAnimation when Directory.Exists(AppSettings.Current.SwfAnimationFrameDir):
                    ShowSwfAnimationBackground(AppSettings.Current.SwfAnimationFrameDir, AppSettings.Current.SwfAnimationFps);
                    break;
                case DboBackgroundKind.CustomImage:
                case DboBackgroundKind.OnlineImage:
                    ShowImageBackground(path);
                    break;
                default:
                    ShowDefaultBackground();
                    break;
            }
        }
        catch
        {
            ShowDefaultBackground();
        }
    }


    private void ShowDefaultBackground()
    {
        StopSwfAnimation();
        StopBackgroundVideo();
        BackgroundImage.Opacity = 0;
        DefaultBackgroundImage.Opacity = 1;
        string def = Path.Combine(AppContext.BaseDirectory, "Assets", "DboZero", "background-default.jpg");
        if (File.Exists(def))
        {
            _ = ExtractAccentColorAsync(def);
        }
    }


    private void ShowImageBackground(string path)
    {
        StopSwfAnimation();
        StopBackgroundVideo();
        BackgroundImage.Source = new BitmapImage(new Uri(path));
        BackgroundImage.Opacity = 1;
        DefaultBackgroundImage.Opacity = 0;
        _ = ExtractAccentColorAsync(path);
    }


    private void ShowVideoBackground(string path)
    {
        StopSwfAnimation();
        // 影片不擷取主題色（維持目前主題色）；圖片層淡出、影片層淡入，壓暗遮罩不動。
        // 注意：MediaPlayerElement.MediaPlayer 的 getter 可能自動建立預設播放器，
        // 所以先確保存在、再逐項設定，不要只在 ??= 的初始化式裡設定。
        if (BackgroundVideo.MediaPlayer == null)
        {
            BackgroundVideo.SetMediaPlayer(new MediaPlayer());
        }
        var player = BackgroundVideo.MediaPlayer;
        player.IsLoopingEnabled = true;
        player.IsMuted = true;
        player.AutoPlay = false;
        if (!_backgroundVideoFailedHooked)
        {
            _backgroundVideoFailedHooked = true;
            // 解碼失敗誠實顯示原因（事件不在 UI 執行緒，經 DispatcherQueue 回 UI）。
            player.MediaFailed += (_, args) =>
            {
                try
                {
                    DispatcherQueue.TryEnqueue(() =>
                        StatusText.Text = DboStrings.Format(DboStrings.Keys.VideoBackgroundFailed, args.ErrorMessage));
                }
                catch { }
            };
        }
        if (!string.Equals(_backgroundVideoPath, path, StringComparison.OrdinalIgnoreCase))
        {
            player.Source = MediaSource.CreateFromUri(new Uri(path));
            _backgroundVideoPath = path;
        }
        _backgroundVideoWanted = true;
        BackgroundVideo.Opacity = 1;
        BackgroundImage.Opacity = 0;
        DefaultBackgroundImage.Opacity = 0;
        player.Play();
    }


    /// <summary>切離影片背景：暫停並淡出（保留 Source，再切回同一支影片不用重新載入）。</summary>
    private void StopBackgroundVideo()
    {
        _backgroundVideoWanted = false;
        try { BackgroundVideo.MediaPlayer?.Pause(); } catch { }
        BackgroundVideo.Opacity = 0;
    }


    /// <summary>視窗隱藏到托盤時呼叫：暫停影片與 SWF 幀計時器，
    /// 不改 Wanted 旗標，顯示時才能恢復（stage12：SWF timer 不在托盤空轉耗電）。</summary>
    public void PauseBackgroundVideoForTray()
    {
        try { BackgroundVideo.MediaPlayer?.Pause(); } catch { }
        try { _swfFrameTimer?.Stop(); } catch { }
    }


    /// <summary>視窗從托盤顯示時呼叫：目前背景是影片/SWF 才恢復。</summary>
    public void ResumeBackgroundVideoFromTray()
    {
        if (_swfAnimationWanted && _swfFrames.Count > 1)
        {
            try { _swfFrameTimer?.Start(); } catch { }
        }
        if (!_backgroundVideoWanted)
        {
            return;
        }
        try { BackgroundVideo.MediaPlayer?.Play(); } catch { }
    }


    private async Task ExtractAccentColorAsync(string file)
    {
        // 設定頁「主題色跟隨背景」關閉時不擷取（維持目前主題色）
        try { if (!AppConfig.DboAccentFollow) return; } catch { }
        try
        {
            using var fs = File.OpenRead(file);
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(fs.AsRandomAccessStream());
            var pixelData = await decoder.GetPixelDataAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                new Windows.Graphics.Imaging.BitmapTransform(),
                Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
            var color = AccentColorHelper.GetAccentColor(pixelData.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight);
            AccentColorHelper.ChangeAppAccentColor(color);
        }
        catch { }
    }


    private async void BackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try { await PickBackgroundAsync(); }
        catch (Exception ex) { ReportAsyncVoidError(nameof(BackgroundButton_Click), ex); }
    }


    /// <summary>選自訂背景圖（更新頁「背景」與設定頁共用）。回傳是否已套用新圖。</summary>
    private async Task<bool> PickBackgroundAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".webp");
        picker.FileTypeFilter.Add(".swf");
        picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
        InitializeWithWindow.Initialize(picker, MainWindow.Current.WindowHandle);

        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return false;
        }
        try
        {
            if (string.Equals(Path.GetExtension(file.Name), ".swf", StringComparison.OrdinalIgnoreCase))
            {
                return await ApplySwfBackgroundAsync(file.Path);
            }
            Directory.CreateDirectory(_pathService.BackgroundDirectory);
            string dest = Path.Combine(_pathService.BackgroundDirectory, "custom_bg" + Path.GetExtension(file.Name));
            using (var src = await file.OpenStreamForReadAsync())
            using (var dst = File.Create(dest))
            {
                await src.CopyToAsync(dst);
            }
            _pathService.SetBackgroundPath(dest);
            _backgroundService.RegisterCustomImage(dest);
            _backgroundService.ApplySelection(DboBackgroundKind.CustomImage, dest, null);
            LoadBackground();
            StatusText.Text = DboStrings.Get(DboStrings.Keys.BackgroundUpdated);
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = DboStrings.Format(DboStrings.Keys.SetBackgroundFailed, ex.Message);
            return false;
        }
    }

    #endregion



    #region 本地資訊／遊戲目錄

    private void RefreshLocalInfo()
    {
        bool installed = GameService.IsInstalled;
        string local = GameService.LocalVersion;
        string indexLatest = _index is { Versions.Count: > 0 } ? _index.Versions[^1].Version : "";
        string latest = EffectiveLatest(local, indexLatest);

        bool staleMark = GameService.IsLocalVersionStale
                         && !string.IsNullOrEmpty(latest) && latest != local;
        VersionText.Text = string.IsNullOrEmpty(local)
            ? DboStrings.Get(DboStrings.Keys.LocalVersionNoDir)
            : DboStrings.Format(DboStrings.Keys.LocalVersionFormat, local, (staleMark ? " *" : ""));
        LatestVersionText.Text = string.IsNullOrEmpty(latest) ? DboStrings.Get(DboStrings.Keys.LatestVersionChecking) : DboStrings.Format(DboStrings.Keys.LatestVersionFormat, latest);

        string arch = GameService.ReadLauncherArch();
        ArchText.Text = string.IsNullOrEmpty(arch) ? DboStrings.Get(DboStrings.Keys.ClientArchNone) : DboStrings.Format(DboStrings.Keys.ClientArchFormat, arch);

        PathText.Text = installed ? GameService.RootDir : DboStrings.Get(DboStrings.Keys.NoGameDirSelected);
        RepairButton.IsEnabled = installed && !_updateInProgress;
        UpdateCta();
        RefreshClientCards();
    }


    /// <summary>伺服器 index 滯後保護：本地版本比索引最新還新時以本地為「目前最新」。</summary>
    private static string EffectiveLatest(string local, string indexLatest)
    {
        if (!string.IsNullOrEmpty(local) && Version.TryParse(local, out var lv))
        {
            if (string.IsNullOrEmpty(indexLatest) || !Version.TryParse(indexLatest, out var iv) || lv > iv)
                return local;
        }
        return indexLatest;
    }


    private bool HasUpdate()
    {
        if (_index is not { Versions.Count: > 0 })
        {
            return false;
        }
        string local = GameService.LocalVersion;
        if (string.IsNullOrEmpty(local))
        {
            return false;
        }
        if (Version.TryParse(local, out var lv) && Version.TryParse(_index.Versions[^1].Version, out var iv))
        {
            return lv < iv;
        }
        return UpdateService.PatchesAfter(_index, local).Count > 0;
    }


    private void UpdateCta()
    {
        CheckUpdateButton.IsEnabled = !_updateInProgress && !_checking;
        if (_updateInProgress)
        {
            UpdateButtonText.Text = DboStrings.Get(DboStrings.Keys.CancelUpdate);
            UpdateButton.IsEnabled = true;
            return;
        }
        UpdateButtonText.Text = DboStrings.Get(DboStrings.Keys.StartUpdate);
        UpdateButton.IsEnabled = GameService.IsInstalled && HasUpdate() && !GameService.IsGameRunning;
    }


    private async void SelectDirButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try { await SelectGameDirectoryAsync(); }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SelectDirButton_Click), ex); }
    }


    /// <summary>選遊戲目錄（更新頁與設定頁共用）：第七階段改開「尋找已安裝遊戲」彈窗
    /// （快速搜尋／選擇資料夾／掃描所有磁碟機）。回傳是否已選定有效目錄。</summary>
    private async Task<bool> SelectGameDirectoryAsync()
        => await ShowFindGameDialogAsync();


    /// <summary>原 FolderPicker 手動選目錄（尋找已安裝遊戲彈窗的「選擇資料夾」卡）。</summary>
    private async Task<bool> PickGameDirectoryAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, MainWindow.Current.WindowHandle);

        var folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return false;
        }
        string path = folder.Path;
        if (!_pathService.IsValidGameDirectory(path))
        {
            StatusText.Text = DboStrings.Get(DboStrings.Keys.InvalidGameFolder);
            return false;
        }
        AppSettings.Current.GameDir = path;
        AppSettings.Current.Save();
        RefreshLocalInfo();
        StatusText.Text = DboStrings.Get(DboStrings.Keys.GameFolderChosenChecking);
        await RefreshAsync();
        return true;
    }

    #endregion



    #region 伺服器狀態／版本檢查

    private void ServerRecheckButton_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        StatusText.Text = DboStrings.Get(DboStrings.Keys.CheckingVersion);
        await RefreshAsync();
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(CheckUpdateButton_Click), ex); }
    }


    /// <summary>抓遊戲索引 + 官方啟動器版本 + 遊戲埠，並刷新三燈與版本。</summary>
    private async Task RefreshAsync()
    {
        if (_checking)
        {
            return;
        }
        _checking = true;
        UpdateCta();
        try
        {
            var launcherTask = FetchLauncherSafeAsync();
            var indexTask = FetchIndexSafeAsync();
            var portTask = CheckGamePortAsync();
            await Task.WhenAll(launcherTask, indexTask, portTask);

            var launcher = launcherTask.Result;
            var index = indexTask.Result;

            if (index is { Versions.Count: > 0 })
            {
                ServerUpdatesValue.Text = DboStrings.Format(DboStrings.Keys.OnlineVersionFormat, index.Versions[^1].Version);
                SetDot(ServerUpdatesDot, true);
                _index = index;
            }
            else
            {
                ServerUpdatesValue.Text = DboStrings.Get(DboStrings.Keys.Offline);
                SetDot(ServerUpdatesDot, false);
                _index = null;
            }

            if (launcher is not null && !string.IsNullOrEmpty(launcher.Version))
            {
                ServerLauncherValue.Text = DboStrings.Format(DboStrings.Keys.OnlineVersionFormat, launcher.Version);
                SetDot(ServerLauncherDot, true);
            }
            else
            {
                ServerLauncherValue.Text = DboStrings.Get(DboStrings.Keys.Offline);
                SetDot(ServerLauncherDot, false);
            }

            RefreshLocalInfo();
            if (!_updateInProgress)
            {
                StatusText.Text = _index is null
                    ? DboStrings.Get(DboStrings.Keys.CannotReachUpdateServer)
                    : !GameService.IsInstalled
                        ? DboStrings.Get(DboStrings.Keys.NoGameFolderChooseToUpdate)
                        : GameService.IsGameRunning
                            ? DboStrings.Get(DboStrings.Keys.GameRunningCloseBeforeUpdate)
                            : HasUpdate()
                                ? DboStrings.Format(DboStrings.Keys.NewVersionAvailable, _index.Versions[^1].Version)
                                : DboStrings.Get(DboStrings.Keys.AlreadyLatest);
            }
            // 第九階段：檢查到新版時顯示預下載列；自動預下載開關開就直接開始
            // （MaybeStartAuto 內部已擋：未選目錄/已 Ready/已有更新在跑/失敗冷卻期）
            UpdatePreDownloadPanel();
            PreDownloadService.MaybeStartAuto(_index);
        }
        finally
        {
            _checking = false;
            UpdateCta();
        }
    }


    private static async Task<LauncherUpdateInfo?> FetchLauncherSafeAsync()
    {
        try { return await UpdateService.FetchLauncherLatest(); }
        catch { return null; }
    }


    private static async Task<GameUpdatesIndex?> FetchIndexSafeAsync()
    {
        try { return await UpdateService.FetchGameIndex(); }
        catch { return null; }
    }


    /// <summary>遊戲登入埠 TCP 探測：連兩次取較快者，只計連線建立時間，
    /// 避免首次連線/JIT/SYN 重傳把延遲灌成假高值；兩次都失敗才顯示離線。</summary>
    private async Task CheckGamePortAsync()
    {
        if (_serverChecking)
        {
            return;
        }
        _serverChecking = true;
        try
        {
            long? best = null;
            for (int i = 0; i < 2; i++)
            {
                long? ms = await ProbeGamePortOnceAsync();
                if (ms is not null && (best is null || ms < best))
                {
                    best = ms;
                }
                if (best is not null && best < 300)
                {
                    break;
                }
            }
            if (best is not null)
            {
                ServerGameValue.Text = DboStrings.Format(DboStrings.Keys.OnlineLatencyFormat, best);
                SetDot(ServerGameDot, true);
            }
            else
            {
                ServerGameValue.Text = DboStrings.Get(DboStrings.Keys.Offline);
                SetDot(ServerGameDot, false);
            }
        }
        catch
        {
            ServerGameValue.Text = DboStrings.Get(DboStrings.Keys.Offline);
            SetDot(ServerGameDot, false);
        }
        finally
        {
            _serverChecking = false;
        }
    }


    private static async Task<long?> ProbeGamePortOnceAsync()
    {
        try
        {
            using var client = new TcpClient { NoDelay = true };
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
            var (host, port) = ResolveServerEndpoint();
            var sw = Stopwatch.StartNew();
            await client.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            return client.Connected ? Math.Max(1, sw.ElapsedMilliseconds) : null;
        }
        catch
        {
            return null;
        }
    }


    private static void SetDot(Ellipse dot, bool? online)
    {
        var color = online is null ? Colors.Gray : (online.Value ? Colors.LimeGreen : Colors.OrangeRed);
        dot.Fill = new SolidColorBrush(color);
        dot.Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(0x55, color.R, color.G, color.B));
        dot.StrokeThickness = 3;
    }

    #endregion



    #region 更新／修復

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (_updateInProgress)
        {
            GameUpdateService.Cancel();
            return;
        }
        if (GameService.IsGameRunning)
        {
            StatusText.Text = DboStrings.Get(DboStrings.Keys.GameRunningCloseBeforeUpdate);
            return;
        }
        await RunUpdateAsync();
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(UpdateButton_Click), ex); }
    }


    private async Task RunUpdateAsync()
    {
        if (_updateInProgress || _index is null)
        {
            return;
        }
        // 第九階段：預下載與正式更新共用下載管線與暫存檔，必須互斥；
        // 先停預下載再更新（取消後部分進度保留，正式更新會續傳/認出已完成補丁）
        if (PreDownloadService.IsRunning)
        {
            StatusText.Text = DboStrings.Get(DboStrings.Keys.StoppingPreDownload);
            PreDownloadService.Cancel();
            await PreDownloadService.WaitForIdleAsync();
        }
        if (GameUpdateService.IsRunning)
        {
            return; // 修復等其他流程進行中
        }
        var patches = UpdateService.PatchesAfter(_index, GameService.LocalVersion);
        if (patches.Count == 0)
        {
            StatusText.Text = DboStrings.Get(DboStrings.Keys.AlreadyLatest);
            await RefreshAsync();
            return;
        }

        double totalMb = patches.Sum(p => UpdateService.ParseSizeMb(p.Size));
        // 第九階段：已預下載完成就不必再問「約需下載 X」
        bool preDownloaded = PreDownloadService.Inspect(patches, GameService.RootDir).State
            == PreDownloadService.State.Ready;
        if (totalMb >= 200 && !preDownloaded)
        {
            string sizeText = totalMb >= 1024 ? $"{totalMb / 1024:0.##} GB" : $"{totalMb:0} MB";
            var dlg = new ContentDialog
            {
                XamlRoot = this.XamlRoot,
                Title = DboStrings.Get(DboStrings.Keys.ConfirmUpdateTitle),
                Content = DboStrings.Format(DboStrings.Keys.ConfirmUpdateBody, sizeText),
                PrimaryButtonText = DboStrings.Get(DboStrings.Keys.StartUpdate),
                CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }

        _updateInProgress = true;
        _dlProgress.Clear();
        _dlMaxCurrent = 0;
        _lastProgressPct = -1;
        _lastProgressAt = DateTime.MinValue;
        _speedBytesPerSec = 0;
        _speedLastBytes = 0;
        _speedLastAt = DateTime.MinValue;
        ProgressBar.Value = 0;
        ProgressPercentText.Text = "0%";
        ProgressPanel.Visibility = Visibility.Visible;
        StatusText.Text = DboStrings.Get(DboStrings.Keys.UpdatingEllipsis);
        UpdateCta();

        var dispatcher = DispatcherQueue;
        Action<GameUpdateService.ProgressInfo> handler = pi => dispatcher.TryEnqueue(() => OnProgress(pi));
        GameUpdateService.ProgressChanged += handler;
        bool ok;
        try
        {
            ok = await GameUpdateService.ApplyPatchesAsync(patches, GameService.RootDir);
        }
        finally
        {
            GameUpdateService.ProgressChanged -= handler;
            _updateInProgress = false;
        }

        if (ok)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            await RefreshAsync();
            if (GameService.TryFixFakeX32())
            {
                StatusText.Text = DboStrings.Get(DboStrings.Keys.UpdateDoneX32Repaired);
            }
            else
            {
                StatusText.Text = DboStrings.Get(DboStrings.Keys.UpdateDoneLatest);
            }
        }
        else if (_lastPhase == GameUpdateService.Phase.Cancelled)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            StatusText.Text = DboStrings.Get(DboStrings.Keys.UpdateCancelledResume);
            RefreshLocalInfo();
        }
        else
        {
            StatusText.Text = string.IsNullOrWhiteSpace(ProgressDetailText.Text)
                ? DboStrings.Get(DboStrings.Keys.UpdateFailedRetry)
                : ProgressDetailText.Text;
            RefreshLocalInfo();
        }
        UpdateCta();
    }


    private void OnProgress(GameUpdateService.ProgressInfo pi)
    {
        _lastPhase = pi.Phase;
        switch (pi.Phase)
        {
            case GameUpdateService.Phase.Downloading:
            {
                _dlProgress[pi.CurrentVersion ?? ""] = (pi.BytesDone, pi.BytesTotal);
                _dlMaxCurrent = Math.Max(_dlMaxCurrent, pi.Current);
                long doneSum = _dlProgress.Values.Sum(v => v.Done);
                long totalSum = _dlProgress.Values.Sum(v => v.Total);
                double pct = totalSum > 0
                    ? Math.Min(doneSum * 100.0 / totalSum, 99.0)
                    : Math.Min((pi.Current - 0.5) / Math.Max(1, pi.Total) * 100, 99.0);

                var now = DateTime.UtcNow;
                if (now - _lastProgressAt < TimeSpan.FromMilliseconds(90) &&
                    Math.Abs(pct - _lastProgressPct) < 0.5)
                {
                    break;
                }
                _lastProgressAt = now;
                _lastProgressPct = pct;
                if (pct > ProgressBar.Value) ProgressBar.Value = pct;
                ProgressPercentText.Text = $"{ProgressBar.Value:0}%";

                double dt = (now - _speedLastAt).TotalSeconds;
                if (_speedLastAt != DateTime.MinValue && dt >= 0.25)
                {
                    long delta = doneSum - _speedLastBytes;
                    double inst = delta > 0 ? delta / dt : 0;
                    _speedBytesPerSec = _speedBytesPerSec <= 0 ? inst : _speedBytesPerSec * 0.6 + inst * 0.4;
                    _speedLastBytes = doneSum;
                    _speedLastAt = now;
                }
                else if (_speedLastAt == DateTime.MinValue)
                {
                    _speedLastBytes = doneSum;
                    _speedLastAt = now;
                }

                int active = _dlProgress.Values.Count(v => v.Total <= 0 || v.Done < v.Total);
                int streamsShown = pi.Streams > 0 ? pi.Streams : active;
                ProgressDetailText.Text = DboStrings.Format(DboStrings.Keys.DownloadingProgress, _dlMaxCurrent, pi.Total, ProgressBar.Value.ToString("0"))
                    + (streamsShown > 0 ? DboStrings.Format(DboStrings.Keys.ConnectionCountSuffix, streamsShown) : "")
                    + (_speedBytesPerSec > 0 ? $" · {FormatSpeed(_speedBytesPerSec)}" : "");
                break;
            }
            case GameUpdateService.Phase.Validating:
                ProgressBar.Value = Math.Max(ProgressBar.Value, (double)pi.Current / Math.Max(1, pi.Total) * 100);
                ProgressPercentText.Text = $"{ProgressBar.Value:0}%";
                ProgressDetailText.Text = DboStrings.Format(DboStrings.Keys.ValidatingFormat, pi.CurrentVersion);
                break;
            case GameUpdateService.Phase.Extracting:
                ProgressBar.Value = Math.Max(ProgressBar.Value, (double)pi.Current / Math.Max(1, pi.Total) * 100);
                ProgressPercentText.Text = $"{ProgressBar.Value:0}%";
                ProgressDetailText.Text = DboStrings.Format(DboStrings.Keys.ExtractingFormat, pi.CurrentVersion);
                break;
            case GameUpdateService.Phase.Moving:
                ProgressBar.Value = Math.Max(ProgressBar.Value, (double)pi.Current / Math.Max(1, pi.Total) * 100);
                ProgressPercentText.Text = $"{ProgressBar.Value:0}%";
                ProgressDetailText.Text = DboStrings.Format(DboStrings.Keys.ApplyingFormat, pi.CurrentVersion);
                break;
            case GameUpdateService.Phase.Done:
                ProgressBar.Value = 100;
                ProgressPercentText.Text = "100%";
                ProgressDetailText.Text = string.IsNullOrEmpty(pi.CurrentVersion) ? DboStrings.Get(DboStrings.Keys.Done) : DboStrings.Format(DboStrings.Keys.DoneVersionFormat, pi.CurrentVersion);
                break;
            case GameUpdateService.Phase.Failed:
                ProgressDetailText.Text = DboStrings.Format(DboStrings.Keys.FailedDetailFormat, pi.Detail);
                break;
            case GameUpdateService.Phase.Cancelled:
                ProgressDetailText.Text = DboStrings.Get(DboStrings.Keys.Cancelled);
                break;
        }
    }


    private async void RepairButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try { await RunRepairAsync(); }
        catch (Exception ex) { ReportAsyncVoidError(nameof(RepairButton_Click), ex); }
    }


    /// <summary>修復二選一：重下全部補丁覆蓋／校驗遊戲檔只補缺（抄原設定頁）。</summary>
    private async Task RunRepairAsync()
    {
        if (!GameService.IsInstalled)
        {
            StatusText.Text = DboStrings.Get(DboStrings.Keys.NoGameFolderSelectedPeriod);
            ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.NoGameFolderSelectedPeriod);
            return;
        }
        if (_updateInProgress || GameUpdateService.IsRunning)
        {
            ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.UpdateInProgressWaitRepair);
            return;
        }

        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = DboStrings.Get(DboStrings.Keys.RepairGameFiles),
            Content = DboStrings.Get(DboStrings.Keys.RepairMethodBody),
            PrimaryButtonText = DboStrings.Get(DboStrings.Keys.RepairRedownloadPatches),
            SecondaryButtonText = DboStrings.Get(DboStrings.Keys.RepairVerifyFill),
            CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
            DefaultButton = ContentDialogButton.Secondary,
        };
        var choice = await dlg.ShowAsync();
        if (choice == ContentDialogResult.None)
        {
            return;
        }

        _toolBusy = true;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressBar.Value = 0;
        ProgressPercentText.Text = "0%";
        var dispatcher = DispatcherQueue;
        try
        {
            if (choice == ContentDialogResult.Primary)
            {
                StatusText.Text = DboStrings.Get(DboStrings.Keys.RepairingRedownload);
                ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.RepairingRedownload);
                Action<GameUpdateService.ProgressInfo> handler = pi => dispatcher.TryEnqueue(() => OnProgress(pi));
                GameUpdateService.ProgressChanged += handler;
                string result;
                try
                {
                    result = await RepairService.RepairByPatchesAsync(null);
                }
                finally
                {
                    GameUpdateService.ProgressChanged -= handler;
                }
                string msg = result == "Done" ? DboStrings.Get(DboStrings.Keys.RepairComplete) : DboStrings.Get(DboStrings.Keys.RepairPartialComplete);
                StatusText.Text = msg;
                ToolsStatusText.Text = msg;
            }
            else
            {
                var plan = RepairService.BuildPlan();
                if (plan.Missing.Length == 0)
                {
                    StatusText.Text = DboStrings.Get(DboStrings.Keys.FilesCompleteNoRepair);
                    ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.FilesCompleteNoRepair);
                    return;
                }
                StatusText.Text = DboStrings.Format(DboStrings.Keys.RepairingMissingCount, plan.Missing.Length);
                ToolsStatusText.Text = StatusText.Text;
                var progress = new Progress<double>(p => dispatcher.TryEnqueue(() =>
                {
                    ProgressBar.Value = Math.Clamp(p, 0, 100);
                    ProgressPercentText.Text = $"{ProgressBar.Value:0}%";
                }));
                string result = await RepairService.RepairMissingOnlyAsync(progress);
                var still = GameService.Verify();
                string msg = still.Length == 0
                    ? DboStrings.Get(DboStrings.Keys.RepairCompleteFilesWhole)
                    : DboStrings.Format(DboStrings.Keys.RepairStillMissing, (result == "Done" ? DboStrings.Get(DboStrings.Keys.Done) : DboStrings.Get(DboStrings.Keys.PartiallyDone)), still.Length, string.Join("、", still.Take(5)));
                StatusText.Text = msg;
                ToolsStatusText.Text = msg;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = DboStrings.Format(DboStrings.Keys.RepairFailed, ex.Message);
            ToolsStatusText.Text = StatusText.Text;
        }
        finally
        {
            _toolBusy = false;
            ProgressPanel.Visibility = Visibility.Collapsed;
            RefreshLocalInfo();
            RefreshToolStatus();
        }
    }

    #endregion



    #region 依賴元件

    private void RefreshDeps()
    {
        var items = DependencyService.Check();
        ApplyDepRow(items.FirstOrDefault(x => x.Id == "vcredist_x64"), DepVc64Dot, DepVc64Value);
        ApplyDepRow(items.FirstOrDefault(x => x.Id == "vcredist_x86"), DepVc86Dot, DepVc86Value);
        ApplyDepRow(items.FirstOrDefault(x => x.Id == "directx"), DepDxDot, DepDxValue);

        int missing = items.Count(x => !x.Installed);
        DepsInstallButton.IsEnabled = missing > 0 && !_depsInstalling;
        DepsStatus.Text = missing == 0
            ? DboStrings.Get(DboStrings.Keys.DependenciesComplete)
            : DboStrings.Format(DboStrings.Keys.MissingDepsAdminNote, string.Join(", ", items.Where(x => !x.Installed).Select(x => x.DisplayName)));
    }


    private static void ApplyDepRow(DependencyItem? item, Ellipse dot, TextBlock value)
    {
        if (item is null)
        {
            value.Text = "—";
            SetDot(dot, null);
            return;
        }
        value.Text = item.Installed ? DboStrings.Get(DboStrings.Keys.Installed) : DboStrings.Get(DboStrings.Keys.NotInstalled);
        SetDot(dot, item.Installed);
    }


    private async void DepsInstallButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (_depsInstalling)
        {
            return;
        }
        var missing = DependencyService.Missing();
        if (missing.Count == 0)
        {
            RefreshDeps();
            return;
        }

        _depsInstalling = true;
        DepsInstallButton.IsEnabled = false;
        try
        {
            var dispatcher = DispatcherQueue;
            var progress = new Progress<DependencyProgress>(p => dispatcher.TryEnqueue(() =>
            {
                string name = missing.FirstOrDefault(x => x.Id == p.ItemId)?.DisplayName ?? p.ItemId;
                DepsStatus.Text = name + " · " + p.Message + (p.Percent > 0 && p.Percent < 100 ? $" ({p.Percent:0}%)" : "");
            }));

            var results = await DependencyService.InstallAsync(missing, progress);
            var failed = results.Where(kv => kv.Value != "OK").ToList();
            DepsStatus.Text = failed.Count == 0
                ? DboStrings.Get(DboStrings.Keys.DependenciesInstalledDone)
                : DboStrings.Format(DboStrings.Keys.InstallFailed, string.Join(" ; ", failed.Select(kv => kv.Key + " → " + kv.Value)));
        }
        catch (Exception ex)
        {
            DepsStatus.Text = DboStrings.Format(DboStrings.Keys.InstallFailed, ex.Message);
        }
        finally
        {
            _depsInstalling = false;
            RefreshDeps();
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(DepsInstallButton_Click), ex); }
    }

    #endregion



    #region 工具頁

    private void RefreshToolStatus()
    {
        bool installed = GameService.IsInstalled;
        _ = Task.Run(() =>
        {
            int missing = -1;
            var deps = new List<string>();
            long cache = 0;
            try { if (installed) missing = GameService.Verify().Length; } catch { }
            try { deps.AddRange(DependencyService.Check().Where(x => !x.Installed).Select(x => x.DisplayName)); } catch { }
            try { cache = CacheBytes(); } catch { }
            return (missing, deps, cache);
        }).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            var (missing, deps, cache) = t.Result;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!installed)
                {
                    ToolRepairStatus.Text = DboStrings.Get(DboStrings.Keys.NoGameDirSelected);
                    ToolVerifyStatus.Text = DboStrings.Get(DboStrings.Keys.NoGameDirSelected);
                }
                else
                {
                    ToolRepairStatus.Text = missing <= 0 ? DboStrings.Get(DboStrings.Keys.FilesComplete) : DboStrings.Format(DboStrings.Keys.MissingCountSuggestRepair, missing);
                    ToolVerifyStatus.Text = missing <= 0 ? DboStrings.Get(DboStrings.Keys.VerifyPassed) : DboStrings.Format(DboStrings.Keys.MissingCount, missing);
                }
                ToolDepsStatus.Text = deps.Count == 0 ? DboStrings.Get(DboStrings.Keys.ComponentsComplete) : DboStrings.Format(DboStrings.Keys.MissingListFormat, string.Join(", ", deps));
                ToolCacheStatus.Text = cache > 0 ? DboStrings.Format(DboStrings.Keys.CleanableSize, FormatBytes(cache)) : DboStrings.Get(DboStrings.Keys.AlreadyClean);
                RefreshHanhuaStatus(installed);
                RefreshQosStatus();
                RefreshWifiStatus();
                RefreshHotspotStatus();
            });
        });
    }


    private void RefreshHanhuaStatus(bool installed)
    {
        var flavors = HanhuaService.AvailableFlavors();
        if (flavors.Count == 0)
        {
            ToolHanhuaStatus.Text = DboStrings.Get(DboStrings.Keys.HanhuaBundleMissingShort);
        }
        else if (!installed)
        {
            ToolHanhuaStatus.Text = DboStrings.Get(DboStrings.Keys.NoGameDirSelected);
        }
        else
        {
            string applied = HanhuaService.AppliedFlavor(GameService.RootDir);
            ToolHanhuaStatus.Text = applied switch
            {
                "zh-TW" => DboStrings.Get(DboStrings.Keys.HanhuaAppliedZhTw),
                "zh-CN" => DboStrings.Get(DboStrings.Keys.HanhuaAppliedZhCn),
                _ => DboStrings.Get(DboStrings.Keys.HanhuaNotApplied),
            };
        }
    }


    private void RefreshQosStatus()
    {
        var st = QosService.Read();
        ToolQosStatus.Text = st.IsZero ? DboStrings.Get(DboStrings.Keys.QosNoReserve)
            : st.Configured ? DboStrings.Format(DboStrings.Keys.QosCurrentlyReserved, st.Limit)
            : DboStrings.Get(DboStrings.Keys.QosSystemDefault20Short);
    }


    private void RefreshWifiStatus()
    {
        var st = NetOptService.ReadWifi();
        ToolWifiStatus.Text = !st.HasAdapter ? DboStrings.Get(DboStrings.Keys.NoWifiAdapter)
            : st.AllOptimized ? DboStrings.Format(DboStrings.Keys.WifiOptimizedCount, st.Adapters.Count)
            : st.OptimizedCount > 0 ? DboStrings.Format(DboStrings.Keys.WifiPartiallyOptimized, st.OptimizedCount, st.Adapters.Count)
            : DboStrings.Get(DboStrings.Keys.NotOptimizedYet);
    }


    private void RefreshHotspotStatus()
    {
        var st = NetOptService.ReadHotspot();
        ToolHotspotStatus.Text = st.Optimized ? DboStrings.Get(DboStrings.Keys.HotspotOptimized) : DboStrings.Get(DboStrings.Keys.NotOptimizedYet);
    }


    private async void ToolRepairButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (!_toolBusy) await RunRepairAsync();
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ToolRepairButton_Click), ex); }
    }


    private void ToolVerifyButton_Click(object sender, RoutedEventArgs e)
    {
        if (!GameService.IsInstalled)
        {
            ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.NoGameFolderSelectedPeriod);
            return;
        }
        var missing = GameService.Verify();
        ToolsStatusText.Text = missing.Length == 0
            ? DboStrings.Get(DboStrings.Keys.VerifyPassedFilesWhole)
            : DboStrings.Format(DboStrings.Keys.MissingCountList, missing.Length, string.Join("、", missing.Take(10)));
        RefreshToolStatus();
    }


    private void ToolCheckComponentsButton_Click(object sender, RoutedEventArgs e)
    {
        var missing = DependencyService.Check().Where(x => !x.Installed).Select(x => x.DisplayName).ToList();
        ToolsStatusText.Text = missing.Count == 0
            ? DboStrings.Get(DboStrings.Keys.GameComponentsComplete)
            : DboStrings.Format(DboStrings.Keys.MissingComponentsInstallHint, string.Join(", ", missing));
        RefreshDeps();
        RefreshToolStatus();
    }


    private async void ToolClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (GameUpdateService.IsRunning)
        {
            ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.UpdateInProgressNoCacheClear);
            return;
        }
        var confirm = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = DboStrings.Get(DboStrings.Keys.ClearCache),
            Content = DboStrings.Get(DboStrings.Keys.ClearCacheConfirm),
            PrimaryButtonText = DboStrings.Get(DboStrings.Keys.Clear),
            CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }
        ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.CleaningEllipsis);
        int n = await Task.Run(ClearCacheFiles);
        ToolsStatusText.Text = DboStrings.Format(DboStrings.Keys.ClearedCacheCount, n);
        RefreshToolStatus();
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ToolClearCacheButton_Click), ex); }
    }


    private static long CacheBytes()
    {
        long total = 0;
        foreach (string dir in new[] { GameService.GameDir, GameUpdateService.TempRoot, UpdateService.CacheDir })
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                bool gameDir = dir == GameService.GameDir;
                var files = gameDir
                    ? new[] { "*.log", "*.rpt", "*.tmp", "*.dmp" }
                        .SelectMany(p => Directory.GetFiles(dir, p, SearchOption.TopDirectoryOnly))
                    : Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
                foreach (var f in files)
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
        }
        return total;
    }


    private static int ClearCacheFiles()
    {
        int n = 0;
        try
        {
            string gameDir = GameService.GameDir;
            if (Directory.Exists(gameDir))
            {
                foreach (var pat in new[] { "*.log", "*.rpt", "*.tmp", "*.dmp" })
                {
                    foreach (var f in Directory.GetFiles(gameDir, pat, SearchOption.TopDirectoryOnly))
                    {
                        try { File.Delete(f); n++; } catch { }
                    }
                }
            }
        }
        catch { }
        foreach (string dir in new[] { UpdateService.CacheDir, GameUpdateService.TempRoot })
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(f); n++; } catch { }
                }
            }
            catch { }
        }
        return n;
    }


    private async void ToolHanhuaButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (_toolBusy) return;
        if (!GameService.IsInstalled)
        {
            ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.NoGameFolderSelectedPeriod);
            return;
        }
        var flavors = HanhuaService.AvailableFlavors();
        if (flavors.Count == 0)
        {
            ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.HanhuaBundleMissingLong);
            return;
        }

        string applied = HanhuaService.AppliedFlavor(GameService.RootDir);
        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = DboStrings.Get(DboStrings.Keys.ApplyHanhua),
            Content = string.IsNullOrEmpty(applied)
                ? DboStrings.Get(DboStrings.Keys.HanhuaApplyWarning)
                : DboStrings.Format(DboStrings.Keys.HanhuaCurrentlyApplied, (applied == "zh-CN" ? DboStrings.Get(DboStrings.Keys.FlavorSimplified) : DboStrings.Get(DboStrings.Keys.FlavorTraditional))),
            PrimaryButtonText = DboStrings.Get(DboStrings.Keys.ApplyTraditional),
            SecondaryButtonText = DboStrings.Get(DboStrings.Keys.ApplySimplified),
            CloseButtonText = string.IsNullOrEmpty(applied) ? DboStrings.Get(DboStrings.Keys.Cancel) : DboStrings.Get(DboStrings.Keys.RestoreEnglish),
            DefaultButton = ContentDialogButton.Primary,
        };
        var choice = await dlg.ShowAsync();

        _toolBusy = true;
        try
        {
            string result;
            if (choice == ContentDialogResult.Primary)
            {
                result = await Task.Run(() => HanhuaService.Apply(GameService.RootDir, "zh-TW"));
            }
            else if (choice == ContentDialogResult.Secondary)
            {
                result = await Task.Run(() => HanhuaService.Apply(GameService.RootDir, "zh-CN"));
            }
            else if (!string.IsNullOrEmpty(applied))
            {
                result = await Task.Run(() => HanhuaService.Restore(GameService.RootDir));
            }
            else
            {
                return;
            }
            ToolsStatusText.Text = result switch
            {
                "Done" or "DoneExePatched" => DboStrings.Get(DboStrings.Keys.HanhuaDone),
                "DonePartial" => DboStrings.Get(DboStrings.Keys.HanhuaPartial),
                "NoBundle" => DboStrings.Get(DboStrings.Keys.HanhuaBundleNotFound),
                "NoBackup" => DboStrings.Get(DboStrings.Keys.HanhuaBackupNotFound),
                "ExeMissing" => DboStrings.Get(DboStrings.Keys.GameExeNotFound),
                "ExeUnsupported" => DboStrings.Get(DboStrings.Keys.HanhuaExeUnsupported),
                "Busy" => DboStrings.Get(DboStrings.Keys.FileBusyCloseGame),
                _ => DboStrings.Format(DboStrings.Keys.HanhuaResultFormat, result),
            };
        }
        catch (Exception ex)
        {
            ToolsStatusText.Text = DboStrings.Format(DboStrings.Keys.HanhuaFailed, ex.Message);
        }
        finally
        {
            _toolBusy = false;
            RefreshToolStatus();
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ToolHanhuaButton_Click), ex); }
    }


    private async void ToolQosButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (_toolBusy) return;
        var st = QosService.Read();
        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = DboStrings.Get(DboStrings.Keys.QosDialogTitle),
            Content = DboStrings.Format(DboStrings.Keys.QosDialogBody, (st.Configured ? st.Limit + "%" : DboStrings.Get(DboStrings.Keys.QosSystemDefault20))),
            PrimaryButtonText = DboStrings.Get(DboStrings.Keys.ApplyOptimization),
            SecondaryButtonText = DboStrings.Get(DboStrings.Keys.RestoreDefault),
            CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
            DefaultButton = st.IsZero ? ContentDialogButton.Secondary : ContentDialogButton.Primary,
        };
        var choice = await dlg.ShowAsync();
        if (choice == ContentDialogResult.None) return;
        int? target = choice == ContentDialogResult.Primary ? 0 : null;
        _toolBusy = true;
        ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.ProcessingEllipsis);
        try
        {
            var (ok, cancelled, msg) = await Task.Run(() => QosService.Apply(target));
            ToolsStatusText.Text = cancelled ? DboStrings.Get(DboStrings.Keys.CancelledAdminRequired)
                : !ok ? DboStrings.Format(DboStrings.Keys.QosFailed, msg)
                : target is int ? DboStrings.Get(DboStrings.Keys.QosDone) : DboStrings.Get(DboStrings.Keys.QosRestored);
        }
        finally
        {
            _toolBusy = false;
            RefreshQosStatus();
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ToolQosButton_Click), ex); }
    }


    private async void ToolWifiButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (_toolBusy) return;
        var st = NetOptService.ReadWifi();
        if (!st.HasAdapter)
        {
            ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.NoWifiAdapterDetected);
            return;
        }
        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = DboStrings.Get(DboStrings.Keys.WifiDialogTitle),
            Content = DboStrings.Format(DboStrings.Keys.WifiDialogBody, st.Adapters.Count),
            PrimaryButtonText = DboStrings.Get(DboStrings.Keys.ApplyOptimization),
            SecondaryButtonText = DboStrings.Get(DboStrings.Keys.Restore),
            CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
            DefaultButton = st.AllOptimized ? ContentDialogButton.Secondary : ContentDialogButton.Primary,
        };
        var choice = await dlg.ShowAsync();
        if (choice == ContentDialogResult.None) return;
        bool optimize = choice == ContentDialogResult.Primary;
        _toolBusy = true;
        ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.ProcessingEllipsis);
        try
        {
            var (ok, cancelled, msg) = await Task.Run(() => NetOptService.ApplyWifi(optimize));
            ToolsStatusText.Text = cancelled ? DboStrings.Get(DboStrings.Keys.CancelledAdminRequired)
                : !ok ? DboStrings.Format(DboStrings.Keys.WifiFailed, msg)
                : optimize ? DboStrings.Get(DboStrings.Keys.WifiDone) : DboStrings.Get(DboStrings.Keys.WifiRestored);
        }
        finally
        {
            _toolBusy = false;
            RefreshWifiStatus();
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ToolWifiButton_Click), ex); }
    }


    private async void ToolHotspotButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (_toolBusy) return;
        var st = NetOptService.ReadHotspot();
        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = DboStrings.Get(DboStrings.Keys.HotspotDialogTitle),
            Content = DboStrings.Get(DboStrings.Keys.HotspotDialogBody),
            PrimaryButtonText = DboStrings.Get(DboStrings.Keys.ApplyOptimization),
            SecondaryButtonText = DboStrings.Get(DboStrings.Keys.Restore),
            CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
            DefaultButton = st.Optimized ? ContentDialogButton.Secondary : ContentDialogButton.Primary,
        };
        var choice = await dlg.ShowAsync();
        if (choice == ContentDialogResult.None) return;
        bool optimize = choice == ContentDialogResult.Primary;
        _toolBusy = true;
        ToolsStatusText.Text = DboStrings.Get(DboStrings.Keys.ProcessingEllipsis);
        try
        {
            var (ok, cancelled, msg) = await Task.Run(() => NetOptService.ApplyHotspot(optimize));
            ToolsStatusText.Text = cancelled ? DboStrings.Get(DboStrings.Keys.CancelledAdminRequired)
                : !ok ? DboStrings.Format(DboStrings.Keys.HotspotFailed, msg)
                : optimize ? DboStrings.Get(DboStrings.Keys.HotspotDone) : DboStrings.Get(DboStrings.Keys.HotspotRestored);
        }
        finally
        {
            _toolBusy = false;
            RefreshHotspotStatus();
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ToolHotspotButton_Click), ex); }
    }

    #endregion



    #region 關於

    private void LoadAboutLogo()
    {
        try
        {
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            AboutVersionLine.Text = version is null
                ? DboStrings.Get(DboStrings.Keys.AboutShellNote)
                : DboStrings.Format(DboStrings.Keys.AboutVersionFormat, version);
        }
        catch { }
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "DboZero", "logo-square.png");
            if (File.Exists(path))
            {
                AboutLogo.Source = new BitmapImage(new Uri(path));
            }
        }
        catch { }
    }


    private async Task LoadAboutEngineAsync()
    {
        var info = await FetchLauncherSafeAsync();
        AboutEngineLine.Text = info is not null && !string.IsNullOrEmpty(info.Version)
            ? $"v{info.Version}"
            : DboStrings.Get(DboStrings.Keys.UnavailableOffline);
    }


    private void AboutSiteLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://dbozero.com",
                UseShellExecute = true,
            });
        }
        catch { }
    }

    #endregion




    #region 設定頁

    /// <summary>進設定頁時載入目前設定值；_loadingSettings 期間各 handler 不回寫。</summary>
    private void LoadSettingsValues()
    {
        _loadingSettings = true;
        try
        {
            var s = AppSettings.Current;
            SettingsGameDirText.Text = string.IsNullOrWhiteSpace(s.GameDir) ? DboStrings.Get(DboStrings.Keys.NoGameDirSelected) : s.GameDir;
            RefreshBackgroundSettings();
            try { AccentFollowToggle.IsOn = AppConfig.DboAccentFollow; } catch { AccentFollowToggle.IsOn = true; }

            // stage12：設定頁與啟動讀同一來源（settings.json），不再先讀 DB。
            SelectComboByTag(ThemeComboBox, NormalizedTheme(s.Theme), "auto");
            SelectComboByTag(LanguageComboBox, s.Language, "auto");

            try
            {
                var closeOption = AppConfig.CloseWindowOption;
                CloseHideRadio.IsChecked = closeOption == MainWindowCloseOption.Hide;
                CloseExitRadio.IsChecked = closeOption == MainWindowCloseOption.Exit;
                CloseAskRadio.IsChecked = closeOption != MainWindowCloseOption.Hide
                    && closeOption != MainWindowCloseOption.Exit;
            }
            catch
            {
                CloseAskRadio.IsChecked = true;
            }
            PreviewChannelToggle.IsOn = s.PreviewUpdateChannel;
            DownloadSpeedLimitTextBox.Text = s.DownloadSpeedLimitKBps.ToString();
            RefreshFilesCategory();

            bool autoStart = s.AutoStart;
            try { autoStart = DboShellService.GetAutoStart(); } catch { }
            AutoStartToggle.IsOn = autoStart;
            MinimizeToTrayToggle.IsOn = s.MinimizeToTray;
            try { HotkeyToggle.IsOn = AppConfig.DboHotkeyEnabled; } catch { HotkeyToggle.IsOn = true; }

            SelectComboByTag(DownloadSourceModeComboBox, s.DownloadSourceMode, "official");
            DownloadSourceTextBox.Text = CleanExampleValue(s.DownloadSource);
            DownloadMirrorsTextBox.Text = CleanExampleLines(s.DownloadMirrors);
            AutoPickFastestToggle.IsOn = s.AutoPickFastest;
            AutoPreDownloadToggle.IsOn = s.AutoPreDownload;
            ShowAnnouncementBannerToggle.IsOn = s.ShowAnnouncementBanner;
            AnnouncementUrlTextBox.Text = CleanExampleValue(s.AnnouncementUrl);
            SelectComboByTag(ProxyModeComboBox, s.ProxyMode, "auto");
            ProxyUrlTextBox.Text = CleanExampleValue(s.ProxyUrl);
            SelectComboByTag(RouteModeComboBox, string.IsNullOrWhiteSpace(s.RouteMode) ? (s.AutoPickFastest ? "auto" : "priority") : s.RouteMode, "auto");
            ProxyListTextBox.Text = CleanExampleLines(s.ProxyList);
            ProxyBypassTextBox.Text = s.ProxyBypass;
            HanhuaOnlineToggle.IsOn = s.HanhuaOnlineEnabled;
            HanhuaManifestUrlsTextBox.Text = CleanExampleLines(s.HanhuaManifestUrls);
            SelectComboByTag(HanhuaFlavorComboBox, s.HanhuaOnlineFlavor, "zh-TW");
            HanhuaAutoCheckToggle.IsOn = s.HanhuaAutoCheck;
            HanhuaWithGamePatchToggle.IsOn = s.HanhuaUpdateWithGamePatch;
            SwfExporterUrlTextBox.Text = CleanExampleValue(s.SwfExporterDownloadUrl);
            RefreshHanhuaOnlineCard();
            RefreshRouteStatus(RouteOptimizationService.Current);

            RefreshProtocolStatus();
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.LoadSettingsFailed, ex.Message);
        }
        finally
        {
            _loadingSettings = false;
        }
    }



    // 第六階段：清掉舊版範例佔位值，讀到/存入時都視為空白。
    private static string CleanExampleValue(string? value)
    {
        string v = (value ?? "").Trim();
        if (v.Contains("example.com", StringComparison.OrdinalIgnoreCase)) return "";
        if (v.Equals("http://127.0.0.1:7897", StringComparison.OrdinalIgnoreCase)) return "";
        return v;
    }


    private static string CleanExampleLines(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var lines = value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => CleanExampleValue(l))
            .Where(l => l.Length > 0);
        return string.Join("\n", lines);
    }


    private static void SelectComboByTag(ComboBox combo, string? value, string fallbackTag)
    {
        int fallback = 0;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && item.Tag is string tag)
            {
                if (string.Equals(tag, fallbackTag, StringComparison.OrdinalIgnoreCase)) fallback = i;
                if (string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }
        combo.SelectedIndex = fallback;
    }


    private static string ComboTag(ComboBox combo, string fallback)
        => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;


    /// <summary>stage12 主題正規化：只接受 auto/light/dark，其餘視為 auto。</summary>
    private static string NormalizedTheme(string? theme)
    {
        string t = (theme ?? "").Trim().ToLowerInvariant();
        return t is "light" or "dark" or "auto" ? t : "auto";
    }

    /// <summary>讀權威主題（AppSettings.Theme）並同步 DB 鏡像給 MainWindow/小工具，回傳正規化值。</summary>
    private static string SyncThemeMirror()
    {
        string theme = NormalizedTheme(AppSettings.Current.Theme);
        try { AppConfig.DboTheme = theme; } catch { }
        return theme;
    }

    private void ApplyTheme(string? theme)
    {
        ElementTheme elementTheme = (theme ?? "").Trim().ToLowerInvariant() switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            // auto 解析系統設定，不能用 Default（繼承 App 預設淺色）。
            _ => MainWindow.SystemElementTheme(),
        };
        this.RequestedTheme = elementTheme;
        // 第十一階段：套到整個視窗根元素＋標題列，不只這一頁，即時生效不用重開。
        // 視窗還沒建立完成時（MainView 建構子）MainWindow 會在 InitializeMainWindow 補套。
        try { MainWindow.Current?.ApplyDboTheme(elementTheme); } catch { }
        try { RefreshClientCards(); } catch { }
    }


    private void RefreshBackgroundSettings()
    {
        var (kind, path, _) = _backgroundService.ResolveCurrent();
        SettingsBackgroundText.Text = kind switch
        {
            DboBackgroundKind.Video => DboStrings.Format(DboStrings.Keys.CurrentBackgroundVideo, Path.GetFileName(path)),
            DboBackgroundKind.OnlineImage => DboStrings.Format(DboStrings.Keys.CurrentBackgroundOnline, Path.GetFileName(path)),
            DboBackgroundKind.CustomImage => DboStrings.Format(DboStrings.Keys.CurrentBackgroundFormat, Path.GetFileName(path)),
            _ => DboStrings.Get(DboStrings.Keys.CurrentBackgroundDefault),
        };
        RefreshBackgroundList(kind == DboBackgroundKind.Video ? null : path);
        RefreshOnlineGalleryList(path);
    }


    private void RefreshOnlineGalleryList(string? currentPath)
    {
        OnlineGalleryListView.Items.Clear();
        try
        {
            foreach (var entry in _backgroundService.LoadGallery())
            {
                bool isCurrent = entry.ParsedKind == DboBackgroundKind.Default
                    ? string.IsNullOrEmpty(AppSettings.Current.BackgroundPath)
                    : string.Equals(entry.LocalPath, currentPath, StringComparison.OrdinalIgnoreCase);
                string tag = entry.ParsedKind switch
                {
                    DboBackgroundKind.Default => DboStrings.Get(DboStrings.Keys.GalleryTagDefault),
                    DboBackgroundKind.OnlineImage => DboStrings.Get(DboStrings.Keys.GalleryTagOnline),
                    DboBackgroundKind.Video => DboStrings.Get(DboStrings.Keys.GalleryTagVideo),
                    _ => DboStrings.Get(DboStrings.Keys.Custom),
                };
                // 預設圖名稱走字典（圖庫 json 可能存舊語言的名稱）；其餘是檔名/主機名，原樣顯示。
                string displayName = entry.ParsedKind == DboBackgroundKind.Default
                    ? DboStrings.Get(DboStrings.Keys.BgDefaultDisplayName)
                    : entry.DisplayName;
                OnlineGalleryListView.Items.Add(new ListViewItem
                {
                    Content = $"[{tag}] {displayName}" + (isCurrent ? DboStrings.Get(DboStrings.Keys.CurrentMarker) : ""),
                    Tag = entry,
                });
            }
        }
        catch (Exception ex)
        {
            OnlineBackgroundStatusText.Text = DboStrings.Format(DboStrings.Keys.ReadGalleryFailed, ex.Message);
        }
    }


    private async void OnlineBackgroundDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        string url = OnlineBackgroundUrlBox.Text?.Trim() ?? "";
        OnlineBackgroundDownloadButton.IsEnabled = false;
        OnlineBackgroundStatusText.Text = DboStrings.Get(DboStrings.Keys.DownloadingEllipsis);
        try
        {
            var result = await _backgroundService.DownloadOnlineImageAsync(url);
            OnlineBackgroundStatusText.Text = result.Message;
            if (result.Success && result.Entry != null)
            {
                OnlineBackgroundUrlBox.Text = "";
                _backgroundService.ApplySelection(result.Entry);
                LoadBackground();
                RefreshBackgroundSettings();
                SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.BackgroundUpdatedOnline);
            }
            // 失敗時不清空輸入框，方便改網址重試；原因已顯示在 OnlineBackgroundStatusText。
        }
        catch (Exception ex)
        {
            OnlineBackgroundStatusText.Text = DboStrings.Format(DboStrings.Keys.BgOnlineDownloadFailed, ex.Message);
        }
        finally
        {
            OnlineBackgroundDownloadButton.IsEnabled = true;
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(OnlineBackgroundDownloadButton_Click), ex); }
    }


    private void OnlineGalleryListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ListViewItem { Tag: DboBackgroundEntry entry })
        {
            return;
        }
        try
        {
            _backgroundService.ApplySelection(entry);
            LoadBackground();
            RefreshBackgroundSettings();
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.BackgroundSwitched, entry.DisplayName);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SwitchBackgroundFailed, ex.Message);
        }
    }


    private async void SettingsVideoBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        var picker = new FileOpenPicker();
        foreach (string ext in DboBackgroundService.AllowedVideoExtensions)
        {
            picker.FileTypeFilter.Add(ext);
        }
        picker.SuggestedStartLocation = PickerLocationId.VideosLibrary;
        InitializeWithWindow.Initialize(picker, MainWindow.Current.WindowHandle);

        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }
        var result = _backgroundService.RegisterLocalVideo(file.Path);
        OnlineBackgroundStatusText.Text = result.Message;
        if (result.Success && result.Entry != null)
        {
            _backgroundService.ApplySelection(result.Entry);
            LoadBackground();
            RefreshBackgroundSettings();
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.BackgroundSwitchedVideo, file.Name);
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SettingsVideoBackgroundButton_Click), ex); }
    }


    private void RefreshBackgroundList(string? currentPath)
    {
        BackgroundListView.Items.Clear();
        try
        {
            string dir = _pathService.BackgroundDirectory;
            var files = Directory.Exists(dir)
                ? Directory.GetFiles(dir)
                    .Where(f => new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp" }
                        .Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : new List<string>();
            if (files.Count == 0)
            {
                BackgroundListView.Items.Add(new ListViewItem
                {
                    Content = DboStrings.Get(DboStrings.Keys.NoCustomBackgroundYet),
                    IsEnabled = false,
                });
                return;
            }
            foreach (string file in files)
            {
                bool isCurrent = !string.IsNullOrEmpty(currentPath)
                    && string.Equals(file, currentPath, StringComparison.OrdinalIgnoreCase);
                BackgroundListView.Items.Add(new ListViewItem
                {
                    Content = Path.GetFileName(file) + (isCurrent ? DboStrings.Get(DboStrings.Keys.CurrentMarker) : ""),
                    Tag = file,
                });
            }
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.ReadBackgroundListFailed, ex.Message);
        }
    }


    private void RefreshProtocolStatus()
    {
        try
        {
            ProtocolStatusText.Text = DboShellService.IsProtocolRegistered()
                ? DboStrings.Get(DboStrings.Keys.ProtocolRegistered)
                : DboStrings.Get(DboStrings.Keys.ProtocolNotRegistered);
        }
        catch (Exception ex)
        {
            ProtocolStatusText.Text = DboStrings.Format(DboStrings.Keys.ProtocolStatusUnknown, ex.Message);
        }
    }


    private async void SettingsSelectDirButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (await SelectGameDirectoryAsync())
        {
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.GameFolderUpdated);
        }
        SettingsGameDirText.Text = string.IsNullOrWhiteSpace(AppSettings.Current.GameDir)
            ? DboStrings.Get(DboStrings.Keys.NoGameDirSelected)
            : AppSettings.Current.GameDir;
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SettingsSelectDirButton_Click), ex); }
    }


    private async void SettingsBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (await PickBackgroundAsync())
        {
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.BackgroundUpdated);
        }
        RefreshBackgroundSettings();
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SettingsBackgroundButton_Click), ex); }
    }


    private void SettingsBackgroundResetButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _pathService.SetBackgroundPath("");
            _backgroundService.ResetToDefault();
            LoadBackground();
            RefreshBackgroundSettings();
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.DefaultBackgroundRestored);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.RestoreBackgroundFailed, ex.Message);
        }
    }


    private void BackgroundListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ListViewItem { Tag: string path } || !File.Exists(path))
        {
            return;
        }
        try
        {
            _pathService.SetBackgroundPath(path);
            _backgroundService.ApplySelection(_backgroundService.KindForPath(path), path, null);
            LoadBackground();
            RefreshBackgroundSettings();
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.BackgroundSwitched, Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SwitchBackgroundFailed, ex.Message);
        }
    }


    private void AccentFollowToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            AppConfig.DboAccentFollow = AccentFollowToggle.IsOn;
            if (AccentFollowToggle.IsOn)
            {
                LoadBackground();
                SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.AccentFollowOn);
            }
            else
            {
                SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.AccentFollowOff);
            }
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveFailed, ex.Message);
        }
    }


    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        string theme = NormalizedTheme(ComboTag(ThemeComboBox, "auto"));
        try
        {
            // stage12：寫權威來源 settings.json，DB 只作鏡像同步。
            AppSettings.Current.Theme = theme;
            AppSettings.Current.Save();
            try { AppConfig.DboTheme = theme; } catch { }
            ApplyTheme(theme);
            SettingsStatusText.Text = theme == "light"
                ? DboStrings.Get(DboStrings.Keys.ThemeSwitchedLight)
                : DboStrings.Get(DboStrings.Keys.ThemeSaved);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveThemeFailed, ex.Message);
        }
    }


    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            AppSettings.Current.Language = ComboTag(LanguageComboBox, "auto");
            AppSettings.Current.Save();
            // stage8：即時切換。ReloadFromSettings 觸發 LanguageChanged，
            // OnLanguageChanged -> ApplyLanguage 重刷介面，不用重新啟動。
            DboStrings.ReloadFromSettings();
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.LanguageSavedRestart);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveLanguageFailed, ex.Message);
        }
    }




    private void AutoStartToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            DboShellService.SetAutoStart(AutoStartToggle.IsOn);
            AppSettings.Current.AutoStart = AutoStartToggle.IsOn;
            AppSettings.Current.Save();
            SettingsStatusText.Text = AutoStartToggle.IsOn ? DboStrings.Get(DboStrings.Keys.AutoStartOn) : DboStrings.Get(DboStrings.Keys.AutoStartOff);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SetAutoStartFailed, ex.Message);
        }
    }


    private void MinimizeToTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            AppSettings.Current.MinimizeToTray = MinimizeToTrayToggle.IsOn;
            AppSettings.Current.Save();
            SettingsStatusText.Text = MinimizeToTrayToggle.IsOn ? DboStrings.Get(DboStrings.Keys.MinimizeToTrayOn) : DboStrings.Get(DboStrings.Keys.MinimizeToTrayOff);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveFailed, ex.Message);
        }
    }


    private void HotkeyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            AppConfig.DboHotkeyEnabled = HotkeyToggle.IsOn;
            SettingsStatusText.Text = HotkeyToggle.IsOn
                ? DboStrings.Get(DboStrings.Keys.GlobalHotkeyOn)
                : DboStrings.Get(DboStrings.Keys.GlobalHotkeyOff);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveFailed, ex.Message);
        }
    }


    private void SettingsSaveButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = AppSettings.Current;
            s.DownloadSourceMode = ComboTag(DownloadSourceModeComboBox, "official");
            s.DownloadSource = CleanExampleValue(DownloadSourceTextBox.Text);
            s.DownloadMirrors = CleanExampleLines(DownloadMirrorsTextBox.Text);
            s.AutoPickFastest = AutoPickFastestToggle.IsOn;
            s.ProxyMode = ComboTag(ProxyModeComboBox, "auto");
            s.ProxyUrl = CleanExampleValue(ProxyUrlTextBox.Text);
            s.AnnouncementUrl = CleanExampleValue(AnnouncementUrlTextBox.Text);
            s.RouteMode = ComboTag(RouteModeComboBox, "auto");
            s.ProxyList = CleanExampleLines(ProxyListTextBox.Text);
            s.ProxyBypass = ProxyBypassTextBox.Text.Trim();
            s.HanhuaManifestUrls = CleanExampleLines(HanhuaManifestUrlsTextBox.Text);
            s.HanhuaOnlineFlavor = ComboTag(HanhuaFlavorComboBox, "zh-TW");
            s.HanhuaAutoCheck = HanhuaAutoCheckToggle.IsOn;
            s.HanhuaUpdateWithGamePatch = HanhuaWithGamePatchToggle.IsOn;
            s.SwfExporterDownloadUrl = CleanExampleValue(SwfExporterUrlTextBox.Text);
            RouteOptimizationService.InvalidateSelection();
            RefreshHanhuaOnlineCard();
            s.Save();
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.DownloadSettingsSaved);
            // 第九階段：公告網址可能已改，清快取並重新抓橫幅
            AnnouncementService.InvalidateCache();
            _announcementDismissed = false;
            _ = LoadAnnouncementAsync(force: true);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveDownloadSettingsFailed, ex.Message);
        }
    }


    private void ProtocolRegisterButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DboShellService.RegisterProtocol();
            RefreshProtocolStatus();
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.ProtocolRegisteredDone);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.RegisterProtocolFailed, ex.Message);
        }
    }


    private void ProtocolUnregisterButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DboShellService.UnregisterProtocol();
            RefreshProtocolStatus();
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.ProtocolUnregisteredDone);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.UnregisterProtocolFailed, ex.Message);
        }
    }


    private void WidgetToggleButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DboWidgetWindow.Toggle();
            UpdatePlayTime();
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.ToggleWidgetFailed, ex.Message);
        }
    }


    /// <summary>
    /// 第九階段：自更新實際安裝。檢查（依 PreviewUpdateChannel）→ 發現新版先確認
    /// → 下載＋校驗（進度列、可取消）→ 無雜湊時二次確認 → 安裝前最後確認
    /// → 啟動 helper → 關閉自身（helper 等本程序結束才替換，失敗自動回復備份）。
    /// 私人儲存庫/無 Release 時誠實顯示查不到，不假裝已是最新。
    /// </summary>
    private async void SelfUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        SelfUpdateButton.IsEnabled = false;
        _selfUpdateCts = new System.Threading.CancellationTokenSource();
        try
        {
            bool preview = AppSettings.Current.PreviewUpdateChannel;
            SelfUpdateStatusText.Text = preview
                ? DboStrings.Get(DboStrings.Keys.CheckingUpdaterWithPreview)
                : DboStrings.Get(DboStrings.Keys.CheckingUpdaterNewVersion);

            SelfUpdateService.CheckResult check =
                await SelfUpdateService.CheckAsync(preview, _selfUpdateCts.Token);
            SelfUpdateStatusText.Text = check.Message;

            if (check.Status != SelfUpdateService.CheckStatus.UpdateAvailable
                || check.Release?.SelectedAsset is null)
            {
                // 已是最新 / 查不到（私人儲存庫或無 Release）/ 無可安裝檔：
                // check.Message 已誠實說明，不再往下走。
                return;
            }

            SelfUpdateService.ReleaseInfo release = check.Release!;
            SelfUpdateService.ReleaseAsset asset = release.SelectedAsset!;

            // 安裝前確認（第一次）：版本、通道、檔名、大小
            var confirm = new ContentDialog
            {
                Title = DboStrings.Get(release.IsPrerelease
                    ? DboStrings.Keys.SelfUpdatePreviewFoundTitle
                    : DboStrings.Keys.SelfUpdateFoundTitle),
                Content = DboStrings.Format(DboStrings.Keys.SelfUpdateConfirmBodyFormat,
                    check.CurrentVersion, release.Tag,
                    release.IsPrerelease ? DboStrings.Get(DboStrings.Keys.SelfUpdatePreviewSuffix) : "",
                    asset.Name, SelfUpdateService.FormatBytes(asset.Size)),
                PrimaryButtonText = DboStrings.Get(DboStrings.Keys.DownloadVerb),
                CloseButtonText = DboStrings.Get(DboStrings.Keys.Later),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                SelfUpdateStatusText.Text = DboStrings.Get(DboStrings.Keys.SelfUpdateCancelled);
                return;
            }

            // 下載 + 校驗（進度列 + 可取消）
            SelfUpdateProgress.Visibility = Visibility.Visible;
            SelfUpdateProgress.Value = 0;
            SelfUpdateCancelButton.Visibility = Visibility.Visible;
            var progress = new Progress<SelfUpdateService.DownloadProgress>(pr =>
            {
                SelfUpdateStatusText.Text = pr.StageText;
                SelfUpdateProgress.Value = pr.BytesTotal > 0
                    ? Math.Clamp(pr.BytesDone * 100.0 / pr.BytesTotal, 0, 100)
                    : 0;
            });
            SelfUpdateService.DownloadedUpdate downloaded =
                await SelfUpdateService.DownloadAsync(release, progress, _selfUpdateCts.Token);
            SelfUpdateCancelButton.Visibility = Visibility.Collapsed;

            // 無雜湊（Release 沒附 digest/.sha256）：直接拒裝，不提供「仍要安裝」
            if (downloaded.Hash != SelfUpdateService.HashStatus.Verified)
            {
                SelfUpdateStatusText.Text = DboStrings.Get(DboStrings.Keys.SelfUpdateNoHashBody);
                return;
            }

            // 準備安裝計畫（zip 解壓 staging / Setup 產生 helper bat）
            SelfUpdateService.InstallPlan plan =
                SelfUpdateService.PrepareInstall(downloaded);
            if (!plan.InstallDirWritable
                && plan.Kind == SelfUpdateService.AssetKind.Zip)
            {
                SelfUpdateStatusText.Text = plan.Message + "\n" + release.HtmlUrl;
                return;
            }

            // 安裝前確認（最後一次）：明示會關閉並自動重啟
            var installConfirm = new ContentDialog
            {
                Title = DboStrings.Get(DboStrings.Keys.SelfUpdateInstallConfirmTitle),
                Content = DboStrings.Format(DboStrings.Keys.SelfUpdateInstallConfirmBodyFormat,
                    plan.Message,
                    downloaded.Hash == SelfUpdateService.HashStatus.Verified
                        ? DboStrings.Get(DboStrings.Keys.SelfUpdateHashVerified)
                        : DboStrings.Get(DboStrings.Keys.SelfUpdateHashUnverified),
                    plan.LogPath),
                PrimaryButtonText = DboStrings.Get(DboStrings.Keys.InstallAndRestart),
                CloseButtonText = DboStrings.Get(DboStrings.Keys.Later),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await installConfirm.ShowAsync() != ContentDialogResult.Primary)
            {
                SelfUpdateStatusText.Text = DboStrings.Get(DboStrings.Keys.SelfUpdateDownloadedLater);
                return;
            }

            SelfUpdateStatusText.Text = DboStrings.Get(DboStrings.Keys.SelfUpdateLaunching);
            SelfUpdateService.LaunchInstaller(plan);

            // helper 會等本程序結束才替換檔案；這裡關閉自身。
            // Exit() 會關主視窗與托盤；加一個逾時強制退出，避免托盤殘留鎖檔。
            _ = Task.Run(async () =>
            {
                await Task.Delay(5000);
                Environment.Exit(0);
            });
            App.Current.Exit();
        }
        catch (OperationCanceledException)
        {
            SelfUpdateStatusText.Text = DboStrings.Get(DboStrings.Keys.SelfUpdateDownloadCancelled);
        }
        catch (Exception ex)
        {
            // 含 SHA-256 不符、大小不符、zip 結構不符等：訊息已寫明原因，
            // 舊版未受影響（替換只在 helper 階段發生）。
            SelfUpdateStatusText.Text = DboStrings.Format(DboStrings.Keys.SelfUpdateFailedFormat, ex.Message);
        }
        finally
        {
            _selfUpdateCts?.Dispose();
            _selfUpdateCts = null;
            SelfUpdateProgress.Visibility = Visibility.Collapsed;
            SelfUpdateCancelButton.Visibility = Visibility.Collapsed;
            SelfUpdateButton.IsEnabled = true;
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SelfUpdateButton_Click), ex); }
    }


    private void SelfUpdateCancelButton_Click(object sender, RoutedEventArgs e)
        => _selfUpdateCts?.Cancel();


    private void OpenConfigDirButton_Click(object sender, RoutedEventArgs e)
        => OpenFolder(AppSettings.ConfigDir, msg => SettingsStatusText.Text = msg);






    private static void OpenFolder(string? dir, Action<string> report)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                report(DboStrings.Get(DboStrings.Keys.FolderPathUnknown));
                return;
            }
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{dir}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            report(DboStrings.Format(DboStrings.Keys.OpenFolderFailed, ex.Message));
        }
    }

    #endregion







    #region 第七階段：設定分類／底部客戶端與通道列／尋找已安裝遊戲／檔案管理

    /// <summary>設定頁左側分類切換（關於/一般/下載/檔案管理/鍵盤快捷鍵/進階/工具箱）。</summary>
    private void SettingsCategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        string tag = (SettingsCategoryList.SelectedItem as ListViewItem)?.Tag as string ?? "About";
        ShowSettingsCategory(tag);
    }


    private void ShowSettingsCategory(string tag)
    {
        SettingsCatAbout.Visibility = tag == "About" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatGeneral.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatDownload.Visibility = tag == "Download" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatFiles.Visibility = tag == "Files" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatHotkeys.Visibility = tag == "Hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatAdvanced.Visibility = tag == "Advanced" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatToolbox.Visibility = tag == "Toolbox" ? Visibility.Visible : Visibility.Collapsed;
        SettingsCatGraphics.Visibility = tag == "Graphics" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "Files")
        {
            RefreshFilesCategory();
            _ = RefreshCacheStatsAsync();
        }
        else if (tag == "Toolbox")
        {
            RefreshToolStatus();
        }
        else if (tag == "Graphics")
        {
            RefreshGraphicsCategory();
        }
        else if (tag == "About" && !_aboutLoaded)
        {
            _aboutLoaded = true;
            _ = LoadAboutEngineAsync();
        }
    }


    /// <summary>由左導航「關於」或 Shell 指令進設定頁並選到指定分類。</summary>
    private void SelectSettingsCategory(string tag)
    {
        for (int i = 0; i < SettingsCategoryList.Items.Count; i++)
        {
            if (SettingsCategoryList.Items[i] is ListViewItem item
                && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                if (SettingsCategoryList.SelectedIndex != i)
                {
                    SettingsCategoryList.SelectedIndex = i; // 觸發 SelectionChanged
                }
                else
                {
                    ShowSettingsCategory(tag);
                }
                return;
            }
        }
        ShowSettingsCategory("About");
    }


    private void PreviewChannelToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            AppSettings.Current.PreviewUpdateChannel = PreviewChannelToggle.IsOn;
            AppSettings.Current.Save();
            SettingsStatusText.Text = PreviewChannelToggle.IsOn
                ? DboStrings.Get(DboStrings.Keys.PreviewChannelOn)
                : DboStrings.Get(DboStrings.Keys.PreviewChannelOff);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveFailed, ex.Message);
        }
    }


    #region 第九階段：預下載／公告橫幅／遊戲圖形

    /// <summary>依目前索引與暫存現況刷新預下載列（檢查更新後、清除後、語言切換時呼叫；下載中由事件驅動）。</summary>
    private void UpdatePreDownloadPanel()
    {
        if (PreDownloadService.IsRunning)
        {
            OnPreDownloadStatus(PreDownloadService.Current);
            return;
        }
        if (_index is null || !GameService.IsInstalled)
        {
            PreDownloadPanel.Visibility = Visibility.Collapsed;
            return;
        }
        var patches = UpdateService.PatchesAfter(_index, GameService.LocalVersion);
        if (patches.Count == 0)
        {
            PreDownloadPanel.Visibility = Visibility.Collapsed;
            return;
        }
        OnPreDownloadStatus(PreDownloadService.Inspect(patches, GameService.RootDir));
    }

    private void OnPreDownloadStatus(PreDownloadService.Status st)
    {
        bool running = st.State == PreDownloadService.State.Downloading;
        bool ready = st.State == PreDownloadService.State.Ready;
        PreDownloadPanel.Visibility = Visibility.Visible;
        PreDownloadProgressBar.IsIndeterminate = running && st.BytesTotal <= 0;
        PreDownloadProgressBar.Value = st.Percent;
        PreDownloadPercentText.Text = st.BytesTotal > 0 ? $"{st.Percent:0}%" : "";
        PreDownloadText.Text = st.State switch
        {
            PreDownloadService.State.Downloading => DboStrings.Format(
                DboStrings.Keys.PreDownloadDownloadingFormat,
                st.TargetVersion, FormatBytes(st.BytesDone), FormatBytes(st.BytesTotal)),
            PreDownloadService.State.Ready => DboStrings.Format(
                DboStrings.Keys.PreDownloadReadyFormat, st.TargetVersion),
            PreDownloadService.State.Partial => DboStrings.Format(
                DboStrings.Keys.PreDownloadPartialFormat,
                st.TargetVersion, FormatBytes(st.BytesDone), FormatBytes(st.BytesTotal)),
            PreDownloadService.State.Failed => st.Detail,
            PreDownloadService.State.Cancelled => st.Detail,
            _ => DboStrings.Format(DboStrings.Keys.PreDownloadAvailableFormat, st.TargetVersion),
        };
        PreDownloadButton.Content = DboStrings.Get(running
            ? DboStrings.Keys.CancelPreDownload
            : ready ? DboStrings.Keys.PreDownloaded : DboStrings.Keys.PreDownload);
        PreDownloadButton.IsEnabled = !_updateInProgress && !ready;
        PreDownloadClearButton.Visibility =
            !running && st.State is PreDownloadService.State.Ready
                or PreDownloadService.State.Partial
                or PreDownloadService.State.Failed
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private void PreDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (PreDownloadService.IsRunning)
        {
            PreDownloadService.Cancel();
            return;
        }
        if (_index is null || !GameService.IsInstalled || _updateInProgress)
        {
            return;
        }
        var patches = UpdateService.PatchesAfter(_index, GameService.LocalVersion);
        if (patches.Count == 0)
        {
            PreDownloadPanel.Visibility = Visibility.Collapsed;
            return;
        }
        _ = PreDownloadService.StartAsync(patches, GameService.RootDir);
    }

    private void PreDownloadClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (PreDownloadService.Clear(GameService.RootDir))
        {
            UpdatePreDownloadPanel();
        }
    }

    private void AutoPreDownloadToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            AppSettings.Current.AutoPreDownload = AutoPreDownloadToggle.IsOn;
            AppSettings.Current.Save();
            SettingsStatusText.Text = DboStrings.Get(AutoPreDownloadToggle.IsOn
                ? DboStrings.Keys.AutoPreDownloadOn
                : DboStrings.Keys.AutoPreDownloadOff);
            if (AutoPreDownloadToggle.IsOn)
            {
                PreDownloadService.MaybeStartAuto(_index);
            }
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveFailed, ex.Message);
        }
    }

    /// <summary>抓最新公告填入橫幅；無公告/失敗/已關閉一律隱藏，不打擾使用者。</summary>
    private async Task LoadAnnouncementAsync(bool force = false)
    {
        var banner = await AnnouncementService.FetchLatestAsync(force);
        _announcement = banner;
        if (banner is null || _announcementDismissed)
        {
            AnnouncementBanner.Visibility = Visibility.Collapsed;
            return;
        }
        AnnouncementTitleText.Text = banner.Title;
        AnnouncementMetaText.Text = string.Join(" · ",
            new[] { banner.Date, banner.Author }.Where(x => !string.IsNullOrWhiteSpace(x)));
        AnnouncementMetaText.Visibility =
            string.IsNullOrWhiteSpace(AnnouncementMetaText.Text) ? Visibility.Collapsed : Visibility.Visible;
        AnnouncementBodyText.Text = banner.BodyText;
        AnnouncementBodyText.Visibility =
            string.IsNullOrWhiteSpace(banner.BodyText) ? Visibility.Collapsed : Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(banner.ImageUrl)
            && Uri.TryCreate(banner.ImageUrl, UriKind.Absolute, out var imageUri))
        {
            AnnouncementImage.Source = new BitmapImage(imageUri);
            AnnouncementImage.Visibility = Visibility.Visible;
        }
        else
        {
            AnnouncementImage.Source = null;
            AnnouncementImage.Visibility = Visibility.Collapsed;
        }
        AnnouncementOpenButton.Visibility =
            !string.IsNullOrWhiteSpace(banner.LinkUrl) || banner.FullBody.Length > banner.BodyText.Length
                ? Visibility.Visible
                : Visibility.Collapsed;
        AnnouncementBanner.Visibility = Visibility.Visible;
    }

    private async void AnnouncementOpenButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        if (_announcement is null) return;
        if (!string.IsNullOrWhiteSpace(_announcement.LinkUrl))
        {
            OpenUrl(_announcement.LinkUrl);
            return;
        }
        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = _announcement.Title,
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = new TextBlock
                {
                    Text = _announcement.FullBody,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextScaleFactorEnabled = false,
                },
            },
            CloseButtonText = DboStrings.Get(DboStrings.Keys.Close),
        };
        await dlg.ShowAsync();
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(AnnouncementOpenButton_Click), ex); }
    }

    private void AnnouncementCloseButton_Click(object sender, RoutedEventArgs e)
    {
        _announcementDismissed = true;
        AnnouncementBanner.Visibility = Visibility.Collapsed;
    }

    private void ShowAnnouncementBannerToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            AppSettings.Current.ShowAnnouncementBanner = ShowAnnouncementBannerToggle.IsOn;
            AppSettings.Current.Save();
            AnnouncementService.InvalidateCache();
            SettingsStatusText.Text = DboStrings.Get(ShowAnnouncementBannerToggle.IsOn
                ? DboStrings.Keys.AnnouncementBannerOn
                : DboStrings.Keys.AnnouncementBannerOff);
            if (ShowAnnouncementBannerToggle.IsOn)
            {
                _announcementDismissed = false;
                _ = LoadAnnouncementAsync(force: true);
            }
            else
            {
                AnnouncementBanner.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveFailed, ex.Message);
        }
    }

    /// <summary>第九階段 C：偵測圖形設定檔並填入目前值；格式未確認時套用鈕停用（唯讀偵測）。</summary>
    private void RefreshGraphicsCategory()
    {
        var candidates = GameGraphicsConfigService.Detect();
        var lines = new List<string>();
        foreach (var c in candidates)
        {
            string mark = DboStrings.Get(c.Exists
                ? (c.Writable ? DboStrings.Keys.GraphicsMarkEditable : DboStrings.Keys.GraphicsMarkReadOnly)
                : DboStrings.Keys.GraphicsMarkNotFound);
            lines.Add($"[{mark}] {c.Path}\n    {c.Summary}");
        }
        GraphicsDetectText.Text = string.Join("\n", lines);

        var current = GameGraphicsConfigService.ReadEditable();
        GraphicsApplyButton.IsEnabled = current != null;
        if (current != null)
        {
            GraphicsWidthBox.Text = current.Width?.ToString() ?? "";
            GraphicsHeightBox.Text = current.Height?.ToString() ?? "";
            GraphicsWindowModeToggle.IsOn = current.WindowMode == true;
            GraphicsWindowModeToggle.IsEnabled = current.WindowMode.HasValue;
            GraphicsStatusText.Text = DboStrings.Format(DboStrings.Keys.GraphicsCurrentFormat,
                current.Width, current.Height,
                current.WindowMode == true
                    ? DboStrings.Get(DboStrings.Keys.GraphicsWindowMode)
                    : current.WindowMode == false
                        ? DboStrings.Get(DboStrings.Keys.GraphicsFullscreen)
                        : DboStrings.Get(DboStrings.Keys.GraphicsModeNoKey),
                current.SourcePath);
        }
        else
        {
            GraphicsStatusText.Text = DboStrings.Get(DboStrings.Keys.GraphicsNotFoundStatus);
        }
    }

    private void GraphicsDetectButton_Click(object sender, RoutedEventArgs e) => RefreshGraphicsCategory();

    private void GraphicsApplyButton_Click(object sender, RoutedEventArgs e)
    {
        var current = GameGraphicsConfigService.ReadEditable();
        if (current == null) { RefreshGraphicsCategory(); return; }
        if (!int.TryParse(GraphicsWidthBox.Text, out int w) || !int.TryParse(GraphicsHeightBox.Text, out int h))
        {
            GraphicsStatusText.Text = DboStrings.Get(DboStrings.Keys.GraphicsBadInput);
            return;
        }
        bool? windowMode = current.WindowMode.HasValue ? GraphicsWindowModeToggle.IsOn : null;
        if (GameGraphicsConfigService.TryWriteSystemEnv(current.SourcePath, w, h, windowMode, out string error, out string backup))
        {
            GraphicsStatusText.Text = DboStrings.Format(DboStrings.Keys.GraphicsAppliedFormat, w, h, backup);
            RefreshGraphicsCategory();
        }
        else
        {
            GraphicsStatusText.Text = error switch
            {
                "game-running" => DboStrings.Get(DboStrings.Keys.GraphicsErrGameRunning),
                "launcher-running" => DboStrings.Get(DboStrings.Keys.GraphicsErrLauncherRunning),
                "bad-resolution" => DboStrings.Get(DboStrings.Keys.GraphicsErrBadResolution),
                "format-unconfirmed" => DboStrings.Get(DboStrings.Keys.GraphicsErrFormatUnconfirmed),
                "no-file" => DboStrings.Get(DboStrings.Keys.GraphicsErrNoFile),
                _ => DboStrings.Format(DboStrings.Keys.GraphicsErrWriteFailedFormat, error),
            };
        }
    }

    #endregion


    private void AboutGithubLink_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://github.com/ww123oo/DBOZero-Next");


    private void AboutStarwardLink_Click(object sender, RoutedEventArgs e)
        => OpenUrl("https://github.com/Scighost/Starward");


    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }


    private void OpenPersonalizationButton_Click(object sender, RoutedEventArgs e)
        => OpenUrl("ms-settings:personalization");


    private void OpenEaseOfAccessButton_Click(object sender, RoutedEventArgs e)
        => OpenUrl("ms-settings:easeofaccess");


    /// <summary>關閉視窗單選（最小化到系統匣／完全退出／每次詢問），接既有 CloseWindowOption。</summary>
    private void CloseWindowRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        try
        {
            string tag = (sender as RadioButton)?.Tag as string ?? "ask";
            AppConfig.CloseWindowOption = tag switch
            {
                "hide" => MainWindowCloseOption.Hide,
                "exit" => MainWindowCloseOption.Exit,
                _ => default,
            };
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.CloseBehaviorSaved);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveFailed, ex.Message);
        }
    }


    /// <summary>下載速度限制：存設定後 DownloadThrottle 即時讀取，所有下載合計限速。</summary>
    private void DownloadSpeedLimitButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string text = (DownloadSpeedLimitTextBox.Text ?? "").Trim();
            if (!int.TryParse(text, out int kbps) || kbps < 0)
            {
                SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.SpeedLimitInvalid);
                return;
            }
            AppSettings.Current.DownloadSpeedLimitKBps = kbps;
            AppSettings.Current.Save();
            SettingsStatusText.Text = kbps == 0
                ? DboStrings.Get(DboStrings.Keys.SpeedLimitSavedUnlimited)
                : DboStrings.Format(DboStrings.Keys.SpeedLimitSavedValue, kbps);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.SaveFailed, ex.Message);
        }
    }


    // ---------- 檔案管理 ----------

    private static string LogDirPath()
    {
        try
        {
            string logFile = AppConfig.LogFile;
            if (!string.IsNullOrWhiteSpace(logFile))
            {
                string? dir = Path.GetDirectoryName(logFile);
                if (!string.IsNullOrWhiteSpace(dir)) return dir;
            }
        }
        catch { }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Starward", "log");
    }


    private void RefreshFilesCategory()
    {
        try
        {
            DataDirText.Text = AppSettings.ConfigDir;
            LogDirText.Text = LogDirPath();
            SettingsGameDirText.Text = string.IsNullOrWhiteSpace(AppSettings.Current.GameDir)
                ? DboStrings.Get(DboStrings.Keys.NoGameDirSelected)
                : AppSettings.Current.GameDir;
        }
        catch { }
    }


    private async void DataDirReselectButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = this.XamlRoot,
                Title = DboStrings.Get(DboStrings.Keys.ReselectDataFolder),
                Content = DboStrings.Get(DboStrings.Keys.DataFolderPortableBody),
                PrimaryButtonText = DboStrings.Get(DboStrings.Keys.OpenCurrentDataFolder),
                CloseButtonText = DboStrings.Get(DboStrings.Keys.GotIt),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                OpenFolder(AppSettings.ConfigDir, msg => SettingsStatusText.Text = msg);
            }
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.OpenHelpFailed, ex.Message);
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(DataDirReselectButton_Click), ex); }
    }


    private async void BackupSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        BackupSettingsButton.IsEnabled = false;
        try
        {
            string zipPath = await Task.Run(CreateSettingsBackupZip);
            BackupStatusText.Text = DboStrings.Format(DboStrings.Keys.BackupDonePath, zipPath);
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.SettingsBackupDone);
        }
        catch (Exception ex)
        {
            BackupStatusText.Text = DboStrings.Format(DboStrings.Keys.BackupFailed, ex.Message);
        }
        finally
        {
            BackupSettingsButton.IsEnabled = true;
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(BackupSettingsButton_Click), ex); }
    }


    /// <summary>把 settings.json / playtime.txt / 背景設定打包成 zip 到資料目錄 backups。</summary>
    private static string CreateSettingsBackupZip()
    {
        string backupDir = Path.Combine(AppSettings.ConfigDir, "backups");
        Directory.CreateDirectory(backupDir);
        string zipPath = Path.Combine(backupDir, $"backup_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(AppSettings.ConfigDir, "settings.json"),
            Path.Combine(localAppData, "DBOZeroUpdater", "playtime.txt"),
            Path.Combine(localAppData, "DBOZeroUpdater", "background_path.txt"),
        };
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        int added = 0;
        foreach (string file in candidates)
        {
            try
            {
                if (!File.Exists(file)) continue;
                archive.CreateEntryFromFile(file, Path.GetFileName(file));
                added++;
            }
            catch { }
        }
        if (added == 0)
        {
            throw new InvalidOperationException(DboStrings.Get(DboStrings.Keys.NoSettingsToBackup));
        }
        return zipPath;
    }


    private async void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        try
        {
            var confirm = new ContentDialog
            {
                XamlRoot = this.XamlRoot,
                Title = DboStrings.Get(DboStrings.Keys.ResetSettings),
                Content = DboStrings.Get(DboStrings.Keys.ResetSettingsConfirm),
                PrimaryButtonText = DboStrings.Get(DboStrings.Keys.ResetSettings),
                CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
            AppSettings.Reset();
            try { AppConfig.DeleteAllSettings(); } catch { }
            try { _pathService.SetBackgroundPath(""); } catch { }
            LoadBackground();
            // 重置後主題回權威預設（auto）並同步鏡像，不再寫死 dark 造成雙存不一致。
            ApplyTheme(SyncThemeMirror());
            LoadSettingsValues();
            RefreshLocalInfo();
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.ResetSettingsDone);
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.ResetSettingsFailed, ex.Message);
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ResetSettingsButton_Click), ex); }
    }


    private void OpenLogDirButton_Click(object sender, RoutedEventArgs e)
        => OpenFolder(LogDirPath(), msg => SettingsStatusText.Text = msg);


    private async void RefreshCacheStatsButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try { await RefreshCacheStatsAsync(); }
        catch (Exception ex) { ReportAsyncVoidError(nameof(RefreshCacheStatsButton_Click), ex); }
    }


    /// <summary>快取統計：背景執行緒實際計算各資料夾大小。</summary>
    private async Task RefreshCacheStatsAsync()
    {
        try
        {
            CacheStatsText.Text = DboStrings.Get(DboStrings.Keys.MeasuringEllipsis);
            var (logs, background, temp, cache, settings) = await Task.Run(() =>
            {
                long DirBytes(string dir)
                {
                    long total = 0;
                    try
                    {
                        if (!Directory.Exists(dir)) return 0;
                        foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                        {
                            try { total += new FileInfo(f).Length; } catch { }
                        }
                    }
                    catch { }
                    return total;
                }
                long GameLogBytes()
                {
                    long total = 0;
                    try
                    {
                        string dir = GameService.GameDir;
                        if (!Directory.Exists(dir)) return 0;
                        foreach (string pat in new[] { "*.log", "*.rpt", "*.tmp", "*.dmp" })
                        {
                            foreach (string f in Directory.GetFiles(dir, pat, SearchOption.TopDirectoryOnly))
                            {
                                try { total += new FileInfo(f).Length; } catch { }
                            }
                        }
                    }
                    catch { }
                    return total;
                }
                return (
                    DirBytes(LogDirPath()) + GameLogBytes(),
                    DirBytes(_pathService.BackgroundDirectory),
                    DirBytes(GameUpdateService.TempRoot),
                    DirBytes(UpdateService.CacheDir),
                    DirBytes(AppSettings.ConfigDir));
            });
            CacheStatsText.Text =
                DboStrings.Format(DboStrings.Keys.CacheStatsFormat, FormatBytes(logs), FormatBytes(background), FormatBytes(temp), FormatBytes(cache), FormatBytes(settings));
        }
        catch (Exception ex)
        {
            CacheStatsText.Text = DboStrings.Format(DboStrings.Keys.MeasureFailed, ex.Message);
        }
    }


    private async void SettingsClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        try
        {
            if (GameUpdateService.IsRunning)
            {
                SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.UpdateInProgressNoCacheClear);
                return;
            }
            bool clearBackground = ClearBackgroundCheckBox.IsChecked == true;
            var confirm = new ContentDialog
            {
                XamlRoot = this.XamlRoot,
                Title = DboStrings.Get(DboStrings.Keys.ClearCache),
                Content = clearBackground
                    ? DboStrings.Get(DboStrings.Keys.ClearCacheWithBackgroundConfirm)
                    : DboStrings.Get(DboStrings.Keys.ClearCacheConfirm),
                PrimaryButtonText = DboStrings.Get(DboStrings.Keys.Clear),
                CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
            SettingsStatusText.Text = DboStrings.Get(DboStrings.Keys.CleaningEllipsis);
            int n = await Task.Run(ClearCacheFiles);
            if (clearBackground)
            {
                n += await Task.Run(ClearBackgroundFiles);
                _backgroundService.ResetToDefault();
                LoadBackground();
                RefreshBackgroundSettings();
            }
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.ClearedCacheCount, n);
            await RefreshCacheStatsAsync();
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = DboStrings.Format(DboStrings.Keys.ClearCacheFailed, ex.Message);
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SettingsClearCacheButton_Click), ex); }
    }


    private int ClearBackgroundFiles()
    {
        int n = 0;
        try
        {
            string dir = _pathService.BackgroundDirectory;
            if (Directory.Exists(dir))
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(f); n++; } catch { }
                }
            }
            _pathService.SetBackgroundPath("");
        }
        catch { }
        return n;
    }


    // ---------- 工具箱（設定分類大卡 → 跳工具頁並觸發原 handler） ----------

    private void ToolboxRepairButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("DboTools");
        ToolRepairButton_Click(sender, e);
    }

    private void ToolboxClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("DboTools");
        ToolClearCacheButton_Click(sender, e);
    }

    private void ToolboxDepsButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("DboTools");
        ToolCheckComponentsButton_Click(sender, e);
    }

    private void ToolboxVerifyButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("DboTools");
        ToolVerifyButton_Click(sender, e);
    }

    private void ToolboxHanhuaButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("DboTools");
        ToolHanhuaButton_Click(sender, e);
    }

    private void ToolboxQosButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("DboTools");
        ToolQosButton_Click(sender, e);
    }

    private void ToolboxWifiButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("DboTools");
        ToolWifiButton_Click(sender, e);
    }

    private void ToolboxHotspotButton_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("DboTools");
        ToolHotspotButton_Click(sender, e);
    }


    // ---------- 主畫面底部：客戶端卡片列 + 通道列 ----------

    /// <summary>刷新底部卡片：選中架構黃框、版本、官方啟動器版本、通道頁籤狀態。</summary>
    private void RefreshClientCards()
    {
        try
        {
            string arch = GameService.ClientArch;
            string local = GameService.LocalVersion;
            string versionLabel = string.IsNullOrEmpty(local) ? DboStrings.Get(DboStrings.Keys.NoGameDirSelected) : $"v{local}";
            bool has64 = false, has32 = false;
            try
            {
                has64 = File.Exists(Path.Combine(GameService.GameDir, "DBOZeroX64.exe"));
                has32 = File.Exists(Path.Combine(GameService.GameDir, "DBOZeroX32.exe"));
            }
            catch { }
            ClientX64VersionText.Text = has64 ? versionLabel : DboStrings.Get(DboStrings.Keys.X64ExeNotFound);
            ClientX32VersionText.Text = has32 ? versionLabel : DboStrings.Get(DboStrings.Keys.X32ExeNotFound);
            var selected = new SolidColorBrush(Microsoft.UI.Colors.Gold);
            // 第十一階段：未選中邊框依目前主題（淺色用深色半透明，否則白框在淺底看不見）
            var normal = ActualTheme == ElementTheme.Light
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, 0x1B, 0x24, 0x36))
                : new SolidColorBrush(Windows.UI.Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
            ClientX64Button.BorderBrush = arch == "x64" ? selected : normal;
            ClientX64Button.BorderThickness = new Thickness(arch == "x64" ? 2 : 1);
            ClientX32Button.BorderBrush = arch == "x32" ? selected : normal;
            ClientX32Button.BorderThickness = new Thickness(arch == "x32" ? 2 : 1);
            OfficialLauncherButton.BorderBrush = normal;
            OfficialLauncherButton.BorderThickness = new Thickness(1);

            var launcher = OfficialLauncherService.FindInstalled();
            OfficialLauncherVersionText.Text = launcher is { } found
                ? $"v{found.Version}"
                : DboStrings.Get(DboStrings.Keys.OfficialLauncherNotFoundShort);

            bool mirror = string.Equals(AppSettings.Current.DownloadSourceMode, "mirror", StringComparison.OrdinalIgnoreCase);
            ChannelOfficialButton.BorderBrush = mirror ? normal : selected;
            ChannelOfficialButton.BorderThickness = new Thickness(mirror ? 1 : 2);
            ChannelMirrorButton.BorderBrush = mirror ? selected : normal;
            ChannelMirrorButton.BorderThickness = new Thickness(mirror ? 2 : 1);
        }
        catch { }
    }


    private void ClientX64Button_Click(object sender, RoutedEventArgs e) => SwitchClientArch("x64");


    private void ClientX32Button_Click(object sender, RoutedEventArgs e) => SwitchClientArch("x32");


    private void SwitchClientArch(string arch)
    {
        try
        {
            GameService.SetClientArch(arch);
            string note = "";
            if (!GameService.WriteLauncherArch(arch, out string error))
            {
                note = error switch
                {
                    "launcher-running" => DboStrings.Get(DboStrings.Keys.OfficialLauncherRunningNote),
                    "no-prefs" => DboStrings.Get(DboStrings.Keys.NoOfficialLauncherConfigNote),
                    _ => DboStrings.Format(DboStrings.Keys.OfficialLauncherSyncFailedNote, error),
                };
            }
            RefreshLocalInfo();
            ClientBarStatusText.Text = DboStrings.Format(DboStrings.Keys.ClientSwitched, arch, note);
            StatusText.Text = ClientBarStatusText.Text;
        }
        catch (Exception ex)
        {
            ClientBarStatusText.Text = DboStrings.Format(DboStrings.Keys.SwitchClientFailed, ex.Message);
        }
    }


    private void OfficialLauncherButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var launcher = OfficialLauncherService.FindInstalled();
            ClientBarStatusText.Text = launcher is { } found
                ? DboStrings.Format(DboStrings.Keys.OfficialLauncherInfo, found.Version, found.Path)
                : DboStrings.Get(DboStrings.Keys.OfficialLauncherNotFoundLong);
            StatusText.Text = ClientBarStatusText.Text;
        }
        catch (Exception ex)
        {
            ClientBarStatusText.Text = DboStrings.Format(DboStrings.Keys.QueryOfficialLauncherFailed, ex.Message);
        }
    }


    private void ChannelOfficialButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AppSettings.Current.DownloadSourceMode = "official";
            AppSettings.Current.Save();
            RefreshClientCards();
            ClientBarStatusText.Text = DboStrings.Get(DboStrings.Keys.ChannelOfficialSelected);
        }
        catch (Exception ex)
        {
            ClientBarStatusText.Text = DboStrings.Format(DboStrings.Keys.SwitchChannelFailed, ex.Message);
        }
    }


    private async void ChannelMirrorButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        try
        {
            var s = AppSettings.Current;
            bool hasMirror = !string.IsNullOrWhiteSpace(CleanExampleValue(s.DownloadSource))
                || !string.IsNullOrWhiteSpace(CleanExampleLines(s.DownloadMirrors));
            if (!hasMirror)
            {
                await ShowChannelSettingsDialogAsync();
                return;
            }
            s.DownloadSourceMode = "mirror";
            s.Save();
            RefreshClientCards();
            ClientBarStatusText.Text = DboStrings.Get(DboStrings.Keys.ChannelMirrorSelected);
        }
        catch (Exception ex)
        {
            ClientBarStatusText.Text = DboStrings.Format(DboStrings.Keys.SwitchChannelFailed, ex.Message);
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ChannelMirrorButton_Click), ex); }
    }


    private async void ChannelMoreButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try { await ShowChannelSettingsDialogAsync(); }
        catch (Exception ex) { ReportAsyncVoidError(nameof(ChannelMoreButton_Click), ex); }
    }


    /// <summary>通道設定彈窗：官方通道開關、自訂鏡像通道卡＋開關、新增自訂通道。</summary>
    private async Task ShowChannelSettingsDialogAsync()
    {
        try
        {
            var s = AppSettings.Current;
            bool mirrorMode = string.Equals(s.DownloadSourceMode, "mirror", StringComparison.OrdinalIgnoreCase);

            var officialToggle = new ToggleSwitch
            {
                Header = DboStrings.Get(DboStrings.Keys.ChannelOfficialWithHost),
                IsOn = !mirrorMode,
                OffContent = DboStrings.Get(DboStrings.Keys.ToggleOff),
                OnContent = DboStrings.Get(DboStrings.Keys.ToggleOn),
            };
            var mirrorToggle = new ToggleSwitch
            {
                Header = DboStrings.Get(DboStrings.Keys.ChannelCustomMirrorName),
                IsOn = mirrorMode,
                OffContent = DboStrings.Get(DboStrings.Keys.ToggleOff),
                OnContent = DboStrings.Get(DboStrings.Keys.ToggleOn),
            };
            string mirrors = CleanExampleLines(s.DownloadMirrors);
            string source = CleanExampleValue(s.DownloadSource);
            var mirrorInfo = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(mirrors)
                    ? DboStrings.Get(DboStrings.Keys.MirrorBaseNotSet)
                    : DboStrings.Format(DboStrings.Keys.CurrentMirrorBase, string.Join("、", new[] { source, mirrors.Replace("\n", "、") }.Where(x => !string.IsNullOrWhiteSpace(x)))),
                TextWrapping = TextWrapping.Wrap,
            };
            var newMirrorBox = new TextBox
            {
                Header = DboStrings.Get(DboStrings.Keys.AddCustomChannel),
                PlaceholderText = DboStrings.Get(DboStrings.Keys.MirrorUrlPlaceholder),
            };
            var note = new TextBlock
            {
                Text = DboStrings.Get(DboStrings.Keys.ChannelDialogNote),
                TextWrapping = TextWrapping.Wrap,
            };
            var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
            panel.Children.Add(officialToggle);
            panel.Children.Add(mirrorToggle);
            panel.Children.Add(mirrorInfo);
            panel.Children.Add(newMirrorBox);
            panel.Children.Add(note);

            var dialog = new ContentDialog
            {
                XamlRoot = this.XamlRoot,
                Title = DboStrings.Get(DboStrings.Keys.ChannelSettingsTitle),
                Content = panel,
                PrimaryButtonText = DboStrings.Get(DboStrings.Keys.Save),
                CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            string added = CleanExampleValue(newMirrorBox.Text);
            if (!string.IsNullOrWhiteSpace(added))
            {
                if (!Uri.TryCreate(added, UriKind.Absolute, out _))
                {
                    ClientBarStatusText.Text = DboStrings.Get(DboStrings.Keys.AddChannelInvalidUrl);
                    return;
                }
                var lines = CleanExampleLines(s.DownloadMirrors)
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .ToList();
                if (!lines.Contains(added, StringComparer.OrdinalIgnoreCase))
                {
                    lines.Add(added);
                }
                s.DownloadMirrors = string.Join("\n", lines);
                if (string.IsNullOrWhiteSpace(CleanExampleValue(s.DownloadSource)))
                {
                    s.DownloadSource = added;
                }
                mirrorToggle.IsOn = true;
                officialToggle.IsOn = false;
            }
            // 兩個開關都關時回到官方，避免沒有可用通道
            s.DownloadSourceMode = mirrorToggle.IsOn && !officialToggle.IsOn ? "mirror" : "official";
            if (s.DownloadSourceMode == "mirror"
                && string.IsNullOrWhiteSpace(CleanExampleValue(s.DownloadSource))
                && string.IsNullOrWhiteSpace(CleanExampleLines(s.DownloadMirrors)))
            {
                s.DownloadSourceMode = "official";
                ClientBarStatusText.Text = DboStrings.Get(DboStrings.Keys.MirrorNotSetKeepOfficial);
            }
            else
            {
                ClientBarStatusText.Text = s.DownloadSourceMode == "mirror"
                    ? DboStrings.Get(DboStrings.Keys.ChannelMirrorSelected)
                    : DboStrings.Get(DboStrings.Keys.ChannelOfficialSelected);
            }
            s.Save();
            RefreshClientCards();
            if (SettingsPanel.Visibility == Visibility.Visible)
            {
                LoadSettingsValues();
            }
        }
        catch (Exception ex)
        {
            ClientBarStatusText.Text = DboStrings.Format(DboStrings.Keys.ChannelSettingsFailed, ex.Message);
        }
    }


    // ---------- 尋找已安裝遊戲 ----------

    /// <summary>尋找已安裝遊戲彈窗：快速搜尋／選擇資料夾／掃描所有磁碟機。回傳是否已選定。</summary>
    private async Task<bool> ShowFindGameDialogAsync()
    {
        string choice = "";
        try
        {
            var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
            ContentDialog? dialog = null;
            Button MakeCard(string title, string desc, string tag)
            {
                var inner = new StackPanel { Spacing = 4 };
                inner.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                inner.Children.Add(new TextBlock { Text = desc, TextWrapping = TextWrapping.Wrap });
                var button = new Button
                {
                    Content = inner,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(16),
                };
                button.Click += (_, _) =>
                {
                    choice = tag;
                    dialog?.Hide();
                };
                return button;
            }
            panel.Children.Add(MakeCard(DboStrings.Get(DboStrings.Keys.QuickSearch), DboStrings.Get(DboStrings.Keys.QuickSearchDesc), "quick"));
            panel.Children.Add(MakeCard(DboStrings.Get(DboStrings.Keys.ChooseFolderCard), DboStrings.Get(DboStrings.Keys.ChooseFolderDesc), "folder"));
            panel.Children.Add(MakeCard(DboStrings.Get(DboStrings.Keys.ScanAllDrives), DboStrings.Get(DboStrings.Keys.ScanAllDrivesDesc), "full"));
            dialog = new ContentDialog
            {
                XamlRoot = this.XamlRoot,
                Title = DboStrings.Get(DboStrings.Keys.FindInstalledGame),
                Content = panel,
                CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = DboStrings.Format(DboStrings.Keys.OpenFindGameFailed, ex.Message);
            return false;
        }

        return choice switch
        {
            "folder" => await PickGameDirectoryAsync(),
            "quick" => await ScanForGameAsync(fullScan: false),
            "full" => await ScanForGameAsync(fullScan: true),
            _ => false,
        };
    }


    /// <summary>掃描尋找 DBOZeroX64.exe / DBOZeroX32.exe（背景執行緒＋進度＋取消）。</summary>
    private async Task<bool> ScanForGameAsync(bool fullScan)
    {
        using var cts = new CancellationTokenSource();
        string? foundDir = null;
        bool scanCompleted = false;
        var statusText = new TextBlock
        {
            Text = fullScan ? DboStrings.Get(DboStrings.Keys.ScanningAllDrives) : DboStrings.Get(DboStrings.Keys.QuickSearching),
            TextWrapping = TextWrapping.Wrap,
        };
        var ring = new ProgressRing { IsActive = true, Width = 36, Height = 36 };
        var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
        panel.Children.Add(ring);
        panel.Children.Add(statusText);
        var dialog = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = fullScan ? DboStrings.Get(DboStrings.Keys.ScanAllDrives) : DboStrings.Get(DboStrings.Keys.QuickSearch),
            Content = panel,
            CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
        };
        dialog.Closing += (_, _) => cts.Cancel();

        var scanTask = Task.Run(() =>
        {
            string? result = FindGameExeDirectory(fullScan, cts.Token, current =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    try { statusText.Text = DboStrings.Format(DboStrings.Keys.ScanningPath, current); } catch { }
                });
            });
            foundDir = result;
            scanCompleted = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                try { dialog.Hide(); } catch { }
            });
        });

        try
        {
            await dialog.ShowAsync();
        }
        catch { }
        try { await scanTask; } catch { }

        if (!scanCompleted && foundDir is null)
        {
            StatusText.Text = DboStrings.Get(DboStrings.Keys.SearchCancelled);
            return false;
        }
        if (string.IsNullOrWhiteSpace(foundDir))
        {
            StatusText.Text = fullScan
                ? DboStrings.Get(DboStrings.Keys.ScanNotFound)
                : DboStrings.Get(DboStrings.Keys.QuickSearchNotFound);
            return false;
        }
        return await ApplyFoundGameDirectoryAsync(foundDir);
    }


    /// <summary>找到主程式後填 GameDir 並刷新 UI。exe 在 DBOZero 子夾時 GameDir 存父目錄。</summary>
    private async Task<bool> ApplyFoundGameDirectoryAsync(string exeDir)
    {
        string gameDir = exeDir;
        try
        {
            string leaf = Path.GetFileName(exeDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string? parent = Path.GetDirectoryName(exeDir);
            if (string.Equals(leaf, "DBOZero", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(parent)
                && _pathService.IsValidGameDirectory(parent))
            {
                gameDir = parent;
            }
        }
        catch { }
        if (!_pathService.IsValidGameDirectory(gameDir))
        {
            StatusText.Text = DboStrings.Format(DboStrings.Keys.FoundButValidationFailed, exeDir);
            return false;
        }
        AppSettings.Current.GameDir = gameDir;
        AppSettings.Current.Save();
        RefreshLocalInfo();
        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            LoadSettingsValues();
        }
        StatusText.Text = DboStrings.Format(DboStrings.Keys.GameFolderFoundChecking, gameDir);
        await RefreshAsync();
        return true;
    }


    /// <summary>實際掃描（背景執行緒呼叫）。回傳含主程式的目錄，找不到回 null。</summary>
    private static string? FindGameExeDirectory(bool fullScan, CancellationToken token, Action<string> progress)
    {
        var roots = new List<(string Root, int MaxDepth)>();
        if (!fullScan)
        {
            void AddRoot(string? path, int depth)
            {
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                {
                    roots.Add((path, depth));
                }
            }
            AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), 3);
            AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), 3);
            AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), 3);
            AddRoot(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), 2);
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    foreach (string name in new[] { "DBOZero", "DBO Zero", "Games", "Game", "DragonBall", "Dragon Ball" })
                    {
                        AddRoot(Path.Combine(drive.RootDirectory.FullName, name), 3);
                    }
                }
                catch { }
            }
        }
        else
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    {
                        roots.Add((drive.RootDirectory.FullName, 4));
                    }
                }
                catch { }
            }
        }

        var skipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Windows", "Program Files", "Program Files (x86)", "ProgramData",
            "$Recycle.Bin", "System Volume Information", "AppData", "Recovery",
            "PerfLogs", "node_modules", ".git",
        };
        // 快速搜尋的根目錄本身就是 Program Files 等，只在全掃時套用跳過清單
        foreach (var (root, maxDepth) in roots)
        {
            token.ThrowIfCancellationRequested();
            string? hit = SearchDirectory(root, 0, maxDepth, fullScan ? skipNames : null, token, progress);
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }


    private static string? SearchDirectory(string dir, int depth, int maxDepth,
        HashSet<string>? skipNames, CancellationToken token, Action<string> progress)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (File.Exists(Path.Combine(dir, "DBOZeroX64.exe"))
                || File.Exists(Path.Combine(dir, "DBOZeroX32.exe")))
            {
                return dir;
            }
        }
        catch { }
        if (depth >= maxDepth)
        {
            return null;
        }
        string[] subDirs;
        try
        {
            subDirs = Directory.GetDirectories(dir);
        }
        catch
        {
            return null; // 無權限等直接跳過
        }
        foreach (string sub in subDirs)
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(sub);
            if (skipNames is not null && skipNames.Contains(name))
            {
                continue;
            }
            try
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                {
                    continue; // 跳過連結，避免迴圈
                }
            }
            catch { continue; }
            if (depth <= 1)
            {
                try { progress(sub); } catch { }
            }
            string? hit = SearchDirectory(sub, depth + 1, maxDepth, skipNames, token, progress);
            if (hit is not null)
            {
                return hit;
            }
        }
        return null;
    }

    #endregion


    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024:0} KB/s";
        return $"{bytesPerSec / 1024.0 / 1024.0:0.0} MB/s";
    }


    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:0.0} GB";
        if (bytes >= 1024 * 1024) return $"{bytes / 1024.0 / 1024:0.0} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0} KB";
        return bytes + " B";
    }


    #region 第十階段：SWF 背景 / 路線優化 / 漢化線上更新 / 一鍵全更新

    private SwfAnimationOptions BuildSwfOptions()
    {
        var s = AppSettings.Current;
        return new SwfAnimationOptions
        {
            ExporterPath = s.SwfExporterPath,
            ExporterDownloadUrl = CleanExampleValue(SwfExporterUrlTextBox.Text),
            ExporterDownloadSha256 = s.SwfExporterDownloadSha256,
            MaxFrames = s.SwfAnimationMaxFrames,
            MaxWidth = s.SwfAnimationMaxWidth,
        };
    }

    private async Task<bool> ApplySwfBackgroundAsync(string swfPath)
    {
        var result = await _swfService.ExtractImagesAsync(swfPath);
        StatusText.Text = result.Message;
        try { SwfStatusText.Text = result.Message; } catch { }
        if (!result.Success || result.Largest == null) return false;
        foreach (var img in result.Images) _backgroundService.RegisterCustomImage(img.LocalPath);
        StopSwfAnimation();
        _backgroundService.ApplySelection(DboBackgroundKind.CustomImage, result.Largest.LocalPath, null);
        LoadBackground();
        RefreshBackgroundSettings();
        return true;
    }

    private async void SwfPickButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".swf");
        InitializeWithWindow.Initialize(picker, MainWindow.Current.WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file != null) await ApplySwfBackgroundAsync(file.Path);
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SwfPickButton_Click), ex); }
    }

    private async void SwfAnimButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".swf");
        InitializeWithWindow.Initialize(picker, MainWindow.Current.WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        SwfStatusText.Text = DboStrings.Get(DboStrings.Keys.SwfAnimationExporting);
        var progress = new Progress<string>(m => SwfStatusText.Text = m);
        var result = await _swfService.ExportAnimationAsync(file.Path, BuildSwfOptions(), progress);
        SwfStatusText.Text = result.Message;
        if (!result.Success || result.FrameFiles.Count == 0) return;
        var s = AppSettings.Current;
        s.SwfAnimationFrameDir = result.FrameDirectory;
        s.SwfAnimationFps = result.Fps > 0 ? result.Fps : 24;
        s.Save();
        _backgroundService.ApplySelection(DboBackgroundKind.SwfAnimation, result.FrameDirectory, null);
        LoadBackground();
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SwfAnimButton_Click), ex); }
    }

    private async void SwfDownloadExporterButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        var progress = new Progress<string>(m => SwfStatusText.Text = m);
        var (ok, message, _) = await _swfService.DownloadExporterAsync(BuildSwfOptions(), progress);
        SwfStatusText.Text = message;
        if (ok)
        {
            AppSettings.Current.SwfExporterDownloadUrl = CleanExampleValue(SwfExporterUrlTextBox.Text);
            AppSettings.Current.Save();
        }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(SwfDownloadExporterButton_Click), ex); }
    }

    private void ShowSwfAnimationBackground(string frameDir, double fps)
    {
        StopBackgroundVideo();
        _swfFrames = Directory.GetFiles(frameDir, "*.png").OrderBy(f => f).ToList();
        if (_swfFrames.Count == 0) { ShowDefaultBackground(); return; }
        _swfAnimationWanted = true;
        _swfFrameIndex = 0;
        BackgroundImage.Source = new BitmapImage(new Uri(_swfFrames[0]));
        BackgroundImage.Opacity = 1;
        DefaultBackgroundImage.Opacity = 0;
        _swfFrameTimer?.Stop();
        if (_swfFrames.Count > 1)
        {
            _swfFrameTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.0 / Math.Max(1, fps)) };
            _swfFrameTimer.Tick += (_, _) =>
            {
                _swfFrameIndex = (_swfFrameIndex + 1) % _swfFrames.Count;
                try { BackgroundImage.Source = new BitmapImage(new Uri(_swfFrames[_swfFrameIndex])); } catch { }
            };
            _swfFrameTimer.Start();
        }
    }

    /// <summary>切離 SWF 背景（換圖片/影片/預設）時停幀計時器並清 Wanted。
    /// 背景圖層在視窗根層、全頁可見，故切頁不停（停了其他頁背景會凍結且無恢復點）；
    /// 托盤隱藏走 PauseBackgroundVideoForTray 暫停、顯示時恢復。</summary>
    private void StopSwfAnimation()
    {
        _swfAnimationWanted = false;
        _swfFrameTimer?.Stop();
    }

    private string RouteDisplayName(RouteCandidate route)
    {
        string source = route.IsOfficialSource
            ? DboStrings.Get(DboStrings.Keys.RouteOfficialSource)
            : DboStrings.Format(DboStrings.Keys.RouteMirrorSourceFormat, route.SourceHost);
        string exit = route.Exit switch
        {
            RouteExitKind.Direct => DboStrings.Get(DboStrings.Keys.RouteExitDirect),
            RouteExitKind.System => DboStrings.Get(DboStrings.Keys.RouteExitSystemProxy),
            _ => DboStrings.Format(DboStrings.Keys.RouteExitCustomProxyFormat, route.ExitDisplay),
        };
        return source + " · " + exit;
    }

    private void RefreshRouteStatus(RouteSelection? sel)
    {
        try
        {
            string text;
            if (sel == null) text = DboStrings.Get(DboStrings.Keys.RouteUntested);
            else if (sel.IsFallbackOfficialDirect) text = DboStrings.Get(DboStrings.Keys.RouteFallbackOfficialDirect);
            else if (sel.Result != null && sel.Result.Ms >= 0)
                text = DboStrings.Format(DboStrings.Keys.RouteCurrentMsFormat, RouteDisplayName(sel.Route), sel.Result.Ms);
            else text = DboStrings.Format(DboStrings.Keys.RouteCurrentFormat, RouteDisplayName(sel.Route));
            if (sel != null && sel.IsPinned) text += " " + DboStrings.Get(DboStrings.Keys.RoutePinned);
            RouteStatusText.Text = text;
            RouteSummaryText.Text = text;
        }
        catch { }
    }

    private async void RouteProbeAllButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        RouteProbeAllButton.IsEnabled = false;
        RouteProbeResultsText.Text = DboStrings.Get(DboStrings.Keys.RouteProbing);
        try
        {
            var results = await RouteOptimizationService.ProbeAllForUiAsync();
            var lines = new List<string>();
            foreach (var (route, result) in results)
            {
                string state = result.State switch
                {
                    RouteProbeState.Ok => DboStrings.Get(DboStrings.Keys.RouteStateOk),
                    RouteProbeState.Timeout => DboStrings.Get(DboStrings.Keys.RouteStateTimeout),
                    RouteProbeState.Failed => DboStrings.Get(DboStrings.Keys.RouteStateFailed),
                    _ => DboStrings.Get(DboStrings.Keys.RouteStateUntested),
                };
                string line = RouteDisplayName(route) + " — " + state;
                if (result.Ms >= 0) line += " " + result.Ms + " ms";
                if (result.BytesPerSecond > 0)
                    line += " " + DboStrings.Format(DboStrings.Keys.RouteThroughputFormat, result.BytesPerSecond / 1048576.0);
                if (RouteOptimizationService.Current?.Route.Id == route.Id)
                    line += " " + DboStrings.Get(DboStrings.Keys.RouteInUse);
                lines.Add(line);
            }
            if (RouteOptimizationService.LastProbeTruncatedCount > 0)
                lines.Add(DboStrings.Format(DboStrings.Keys.RouteTruncatedFormat, RouteOptimizationService.LastProbeTruncatedCount));
            RouteProbeResultsText.Text = string.Join("\n", lines);
            RefreshRouteStatus(RouteOptimizationService.Current);
        }
        catch (Exception ex) { RouteProbeResultsText.Text = ex.Message; }
        finally { RouteProbeAllButton.IsEnabled = true; }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(RouteProbeAllButton_Click), ex); }
    }

    private void RouteUnpinButton_Click(object sender, RoutedEventArgs e)
    {
        RouteOptimizationService.UnpinRoute();
        RefreshRouteStatus(RouteOptimizationService.Current);
    }

    private HanhuaOnlineService.HanhuaOnlineOptions BuildHanhuaOptions() => new()
    {
        Enabled = HanhuaOnlineToggle.IsOn,
        ManifestUrlsText = HanhuaManifestUrlsTextBox.Text,
        Flavor = ComboTag(HanhuaFlavorComboBox, "zh-TW"),
        AutoCheck = HanhuaAutoCheckToggle.IsOn,
        UpdateWithGamePatch = HanhuaWithGamePatchToggle.IsOn,
        RootDir = GameService.RootDir,
    };

    private void RefreshHanhuaOnlineCard()
    {
        try
        {
            HanhuaOnlineBody.Opacity = HanhuaOnlineToggle.IsOn ? 1 : 0.5;
            HanhuaOnlineBody.IsHitTestVisible = HanhuaOnlineToggle.IsOn;
            var options = BuildHanhuaOptions();
            string local = HanhuaOnlineService.LocalVersion(options.RootDir, options.Flavor);
            HanhuaOnlineSummaryText.Text = options.ManifestUrls.Count == 0
                ? DboStrings.Get(DboStrings.Keys.HanhuaOnlineSummaryNotConfigured)
                : DboStrings.Format(DboStrings.Keys.HanhuaOnlineSummaryLocalOnlyFormat, local.Length == 0 ? "—" : local);
        }
        catch { }
    }

    private void HanhuaOnlineToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        AppSettings.Current.HanhuaOnlineEnabled = HanhuaOnlineToggle.IsOn;
        AppSettings.Current.Save();
        RefreshHanhuaOnlineCard();
    }

    private void HanhuaCancelButton_Click(object sender, RoutedEventArgs e) => HanhuaOnlineService.Cancel();

    private void OnHanhuaProgress(HanhuaOnlineService.ProgressInfo info)
    {
        try
        {
            if (info.BytesTotal > 0)
                HanhuaProgressBar.Value = Math.Clamp(info.BytesDone * 100.0 / info.BytesTotal, 0, 100);
        }
        catch { }
    }

    private async void HanhuaCheckButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try { await RunHanhuaCheckAsync(false); }
        catch (Exception ex) { ReportAsyncVoidError(nameof(HanhuaCheckButton_Click), ex); }
    }
    private async void HanhuaUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try { await RunHanhuaCheckAsync(true); }
        catch (Exception ex) { ReportAsyncVoidError(nameof(HanhuaUpdateButton_Click), ex); }
    }

    private async Task RunHanhuaCheckAsync(bool applyAfterCheck)
    {
        if (HanhuaOnlineService.IsRunning) return;
        var options = BuildHanhuaOptions();
        HanhuaCheckButton.IsEnabled = false;
        HanhuaUpdateButton.IsEnabled = false;
        HanhuaCancelButton.IsEnabled = true;
        HanhuaProgressBar.Visibility = Visibility.Visible;
        try
        {
            HanhuaStatusText.Text = DboStrings.Get(DboStrings.Keys.HanhuaOnlineChecking);
            var check = await HanhuaOnlineService.CheckAsync(options);
            string local = check.LocalVersion.Length == 0 ? "—" : check.LocalVersion;
            if (check.RemoteVersion.Length > 0)
                HanhuaOnlineSummaryText.Text = DboStrings.Format(DboStrings.Keys.HanhuaOnlineSummaryFormat, local, check.RemoteVersion);
            switch (check.Status)
            {
                case HanhuaOnlineService.CheckStatus.NotConfigured:
                case HanhuaOnlineService.CheckStatus.Disabled:
                    HanhuaStatusText.Text = DboStrings.Get(DboStrings.Keys.HanhuaOnlineNotConfiguredHint);
                    return;
                case HanhuaOnlineService.CheckStatus.UpToDate:
                    HanhuaStatusText.Text = DboStrings.Format(DboStrings.Keys.HanhuaOnlineUpToDateFormat, check.RemoteVersion);
                    if (!applyAfterCheck || check.LocalVersion.Length > 0) return;
                    break;
                case HanhuaOnlineService.CheckStatus.UpdateAvailable:
                    HanhuaStatusText.Text = DboStrings.Format(DboStrings.Keys.HanhuaOnlineUpdateAvailableFormat, check.RemoteVersion, local, check.FilesToDownload);
                    if (!applyAfterCheck) return;
                    if (!await ConfirmHanhuaAsync(DboStrings.Format(DboStrings.Keys.HanhuaOnlineConfirmUpdateFormat, check.RemoteVersion))) return;
                    break;
                case HanhuaOnlineService.CheckStatus.OlderRemote:
                    if (!applyAfterCheck || !await ConfirmHanhuaAsync(DboStrings.Format(DboStrings.Keys.HanhuaOnlineConfirmDowngradeFormat, local, check.RemoteVersion)))
                    { HanhuaStatusText.Text = check.Detail; return; }
                    break;
                case HanhuaOnlineService.CheckStatus.DisabledByManifest:
                    if (!applyAfterCheck || !await ConfirmHanhuaAsync(DboStrings.Format(DboStrings.Keys.HanhuaOnlineConfirmDisabledByManifestFormat, check.RemoteVersion)))
                    { HanhuaStatusText.Text = check.Detail; return; }
                    break;
                case HanhuaOnlineService.CheckStatus.Cancelled:
                    HanhuaStatusText.Text = DboStrings.Get(DboStrings.Keys.HanhuaOnlineCancelled);
                    return;
                default:
                    HanhuaStatusText.Text = DboStrings.Format(DboStrings.Keys.HanhuaOnlineFailedFormat,
                        check.SourceErrors.Count > 0 ? string.Join("\n", check.SourceErrors) : check.Detail);
                    return;
            }
            if (check.GameVersionMismatch && !await ConfirmHanhuaAsync(DboStrings.Format(
                    DboStrings.Keys.HanhuaOnlineConfirmGameVersionMismatchFormat, check.ManifestGameVersion, check.LocalGameVersion)))
            { HanhuaStatusText.Text = check.Detail; return; }
            var applied = await HanhuaOnlineService.ApplyAsync(options, check,
                allowDowngrade: check.Status == HanhuaOnlineService.CheckStatus.OlderRemote,
                allowWhenAutoUpdateDisabled: check.Status == HanhuaOnlineService.CheckStatus.DisabledByManifest,
                allowGameVersionMismatch: check.GameVersionMismatch);
            HanhuaStatusText.Text = applied.Status switch
            {
                HanhuaOnlineService.ApplyStatus.Done => DboStrings.Format(DboStrings.Keys.HanhuaOnlineDoneFormat, applied.Version),
                HanhuaOnlineService.ApplyStatus.AlreadyUpToDate => DboStrings.Get(DboStrings.Keys.HanhuaOnlineAlreadyUpToDate),
                HanhuaOnlineService.ApplyStatus.Cancelled => DboStrings.Get(DboStrings.Keys.HanhuaOnlineCancelled),
                _ => DboStrings.Format(DboStrings.Keys.HanhuaOnlineFailedFormat, applied.Detail),
            };
            RefreshHanhuaOnlineCard();
        }
        finally
        {
            HanhuaCheckButton.IsEnabled = true;
            HanhuaUpdateButton.IsEnabled = true;
            HanhuaCancelButton.IsEnabled = false;
            HanhuaProgressBar.Visibility = Visibility.Collapsed;
            HanhuaProgressBar.Value = 0;
        }
    }

    private async Task<bool> ConfirmHanhuaAsync(string body)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = DboStrings.Get(DboStrings.Keys.HanhuaOnlineCardTitle),
            Content = body,
            PrimaryButtonText = DboStrings.Get(DboStrings.Keys.HanhuaOnlineUpdateButton),
            CloseButtonText = DboStrings.Get(DboStrings.Keys.Cancel),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task AutoCheckHanhuaAsync()
    {
        try
        {
            var s = AppSettings.Current;
            var options = new HanhuaOnlineService.HanhuaOnlineOptions
            {
                Enabled = s.HanhuaOnlineEnabled,
                ManifestUrlsText = s.HanhuaManifestUrls,
                Flavor = s.HanhuaOnlineFlavor,
                AutoCheck = s.HanhuaAutoCheck,
                UpdateWithGamePatch = s.HanhuaUpdateWithGamePatch,
                RootDir = GameService.RootDir,
            };
            var check = await HanhuaOnlineService.CheckIfDueAsync(options);
            if (check.Status == HanhuaOnlineService.CheckStatus.UpdateAvailable)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        HanhuaStatusText.Text = DboStrings.Format(DboStrings.Keys.HanhuaOnlineUpdateAvailableFormat,
                            check.RemoteVersion, check.LocalVersion.Length == 0 ? "—" : check.LocalVersion, check.FilesToDownload);
                    }
                    catch { }
                });
            }
        }
        catch { }
    }

    private async void OneClickAllButton_Click(object sender, RoutedEventArgs e)
    {
        // stage12 async void 薄殼：例外寫 log + 狀態列，不崩潰。
        try
        {
        // 一鍵全更新：路線測速 → 檢查遊戲更新 → 漢化檢查（已開卡才跑）
        OneClickAllButton.IsEnabled = false;
        try
        {
            await RouteOptimizationService.EnsureSelectedAsync();
            RefreshRouteStatus(RouteOptimizationService.Current);
            await RefreshAsync();
            if (HanhuaOnlineToggle.IsOn) await RunHanhuaCheckAsync(false);
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { OneClickAllButton.IsEnabled = true; }
        }
        catch (Exception ex) { ReportAsyncVoidError(nameof(OneClickAllButton_Click), ex); }
    }

    #endregion

}
