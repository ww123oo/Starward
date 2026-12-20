using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starward.Features.Background;
using Starward.Features.DboZero;
using System;
using Microsoft.Win32;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Vanara.PInvoke;
using Windows.Graphics;


namespace Starward.Features.ViewHost;

[INotifyPropertyChanged]
public sealed partial class MainWindow : WindowBase
{


    public static new MainWindow Current { get; private set; }


    public MainWindow()
    {
        Current = this;
        MainWindowId = AppWindow.Id;
        this.InitializeComponent();
        InitializeMainWindow();
        App.Current.EnsureSystemTray();
        WeakReferenceMessenger.Default.Register<AccentColorChangedMessage>(this, OnAccentColorChanged);
    }



    private void InitializeMainWindow()
    {
        Title = DboStrings.Get(DboStrings.Keys.AboutAppName);
        AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.Closing += AppWindow_Closing;
        Content.KeyDown += Content_KeyDown;
        CenterInScreen(1200, 676);
        // 第十一階段：啟動就把設定主題套到整個視窗根元素（含標題列），
        // 不只 MainView 一頁；auto 時 RequestedTheme=Default，Windows 切深淺色
        // 會觸發 ActualThemeChanged，標題列按鈕顏色跟著更新。
        try { ApplyDboTheme(ThemeFromConfig()); } catch { }
        AdaptTitleBarButtonColorToActuallTheme();
        SetDragRectangles(new RectInt32(0, 0, 100000, (int)(48 * UIScale)));
        SetIcon();
        WTSRegisterSessionNotification(WindowHandle, 0);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
        }
        RegisterGlobalHotkeys();
    }



    private bool _hotkeysRegistered;


    /// <summary>
    /// 第五階段 B：全域熱鍵 Ctrl+Alt+D 顯示/隱藏、Ctrl+Alt+U 檢查更新。
    /// AppConfig.DboHotkeyEnabled 只在啟動（視窗建立）時判斷一次，
    /// 設定變更需重啟程式才生效。
    /// </summary>
    private void RegisterGlobalHotkeys()
    {
        if (_hotkeysRegistered)
        {
            return;
        }
        try
        {
            if (!AppConfig.DboHotkeyEnabled)
            {
                return;
            }
            const uint MOD_ALT = 0x0001;
            const uint MOD_CONTROL = 0x0002;
            const uint MOD_NOREPEAT = 0x4000;
            const uint VK_D = 0x44;
            const uint VK_U = 0x55;
            uint modifiers = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
            // 註冊失敗（熱鍵被其他程式占用）不崩潰，該熱鍵只是沒作用
            RegisterHotKey(WindowHandle, 44446, modifiers, VK_D);
            RegisterHotKey(WindowHandle, 44448, modifiers, VK_U);
            _hotkeysRegistered = true;
        }
        catch
        {
        }
    }



    public override void Show()
    {
        double uiScale = UIScale;
        if (Math.Abs(AppWindow.Size.Width - 1200 * uiScale) > 10 || Math.Abs(AppWindow.Size.Height - 676 * uiScale) > 10)
        {
            CenterInScreen(1200, 676);
        }
        base.Show();
        // 第八階段：從托盤顯示，恢復影片背景（目前背景不是影片時自動略過）。
        // 托盤「顯示」走 App.EnsureMainWindow() -> Show()，同樣覆蓋。
        try { MainView.Current?.ResumeBackgroundVideoFromTray(); } catch { }
    }



    public void ShowByGamepad()
    {
        CenterInScreen(1200, 676);
        User32.SetCursorPos(AppWindow.Position.X + AppWindow.Size.Width / 2, AppWindow.Position.Y + AppWindow.Size.Height / 2);
        base.Show();
        // 第八階段：ShowByGamepad 繞過 Show() override，恢復影片背景要另外掛。
        try { MainView.Current?.ResumeBackgroundVideoFromTray(); } catch { }
    }






    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        try
        {
            args.Cancel = true;
            MainWindowCloseOption option = AppConfig.CloseWindowOption;
            if (option is not MainWindowCloseOption.Hide and not MainWindowCloseOption.Exit)
            {
                var dialog = new MainWindowCloseDialog
                {
                    Title = Lang.ExperienceSettingPage_CloseWindowOption,
                    PrimaryButtonText = Lang.Common_Confirm,
                    CloseButtonText = Lang.Common_Cancel,
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Content.XamlRoot,
                };
                var result = await dialog.ShowAsync();
                if (result is not ContentDialogResult.Primary)
                {
                    return;
                }
                option = dialog.MainWindowCloseOption.Value;
                AppConfig.CloseWindowOption = option;
            }
            if (option is MainWindowCloseOption.Hide)
            {
                Hide();
            }
            if (option is MainWindowCloseOption.Exit)
            {
                App.Current.Exit();
            }
        }
        catch { }
    }



    /// <summary>讀 Windows 應用程式深淺色設定（AppsUseLightTheme），讀不到預設深色。</summary>
    public static ElementTheme SystemElementTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? value = key?.GetValue("AppsUseLightTheme");
            if (value is int i)
            {
                return i == 0 ? ElementTheme.Dark : ElementTheme.Light;
            }
        }
        catch { }
        return ElementTheme.Dark;
    }


    private static ElementTheme ThemeFromConfig()
    {
        string theme = "";
        try { theme = (AppConfig.DboTheme ?? "").Trim().ToLowerInvariant(); } catch { }
        // auto 不能用 ElementTheme.Default：它繼承 App.RequestedTheme（預設淺色），
        // 不是跟隨 Windows。必須自己讀系統設定解析成明確深/淺。
        return theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => SystemElementTheme(),
        };
    }


    private bool _actualThemeHooked;


    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();


    /// <summary>
    /// 第十一階段：主題套到視窗根元素並更新標題列按鈕顏色，即時生效。
    /// MainView 設定頁切換時呼叫這裡；auto（Default）時訂閱 ActualThemeChanged，
    /// Windows 深淺色變化時標題列跟著變。
    /// </summary>
    public void ApplyDboTheme(ElementTheme theme)
    {
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = theme;
            if (!_actualThemeHooked)
            {
                _actualThemeHooked = true;
                root.ActualThemeChanged += (_, _) => AdaptTitleBarButtonColorToActuallTheme();
                // auto 時 Windows 切深淺色要即時跟隨（Default 不會自己變）。
                _uiSettings.ColorValuesChanged += (_, _) =>
                {
                    try
                    {
                        string t = (AppConfig.DboTheme ?? "").Trim().ToLowerInvariant();
                        if (t is not ("light" or "dark"))
                        {
                            DispatcherQueue.TryEnqueue(() => ApplyDboTheme(SystemElementTheme()));
                        }
                    }
                    catch { }
                };
            }
        }
        AdaptTitleBarButtonColorToActuallTheme();
    }


    private void OnAccentColorChanged(object _, AccentColorChangedMessage __)
    {
        FrameworkElement ele = (FrameworkElement)Content;
        // 第十一階段修復：舊版最後寫死還原成 Default，會把使用者選的深/淺色洗掉；
        // 改為還原切換前的主題。
        ElementTheme requested = ele.RequestedTheme;
        ele.RequestedTheme = ele.ActualTheme switch
        {
            ElementTheme.Light => ElementTheme.Dark,
            ElementTheme.Dark => ElementTheme.Light,
            _ => ElementTheme.Default,
        };
        ele.RequestedTheme = requested;
        AdaptTitleBarButtonColorToActuallTheme();
    }



    private void Content_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Escape)
        {
            Hide();
        }
    }



    public override void Hide()
    {
        // 第八階段：隱藏到托盤先暫停影片背景（省電/省 CPU），顯示時由 Show() 恢復。
        // 關閉選 Hide、Esc、熱鍵 Ctrl+Alt+D 都匯流到這裡，一個掛點全覆蓋。
        try { MainView.Current?.PauseBackgroundVideoForTray(); } catch { }
        base.Hide();
        GC.Collect();
    }



    private DateTimeOffset _lastActivatedTime = DateTimeOffset.Now;


    protected override nint WindowSubclassProc(HWND hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nint dwRefData)
    {
        if (uMsg == (uint)User32.WindowMessage.WM_ACTIVATE || uMsg == (uint)User32.WindowMessage.WM_POINTERACTIVATE)
        {
            // 窗口激活
            if (wParam is 0x1 or 0x2)
            {
                // WA_ACTIVE or WA_CLICKACTIVE
                var now = DateTimeOffset.Now;
                _lastActivatedTime = now;
            }
        }
        else if (uMsg == (uint)User32.WindowMessage.WM_SYSCOMMAND)
        {
            if (wParam == 0xF030)
            {
                // SC_MAXIMIZE
                // 防止双击标题栏使窗口最大化，WinAppSDK 某个版本的 Bug
                return IntPtr.Zero;
            }
        }
        else if (uMsg == (uint)User32.WindowMessage.WM_WTSSESSION_CHANGE)
        {
            if (wParam == 0x7)
            {
                // WTS_SESSION_LOCK
                // 第八階段：鎖屏暫停影片背景
                try { MainView.Current?.PauseBackgroundVideoForTray(); } catch { }
            }
            else if (wParam == 0x8)
            {
                // WTS_SESSION_UNLOCK
                // 第八階段：解鎖且視窗可見時恢復影片背景
                if (AppWindow.IsVisible)
                {
                    try { MainView.Current?.ResumeBackgroundVideoFromTray(); } catch { }
                }
            }
        }
        else if (uMsg == (uint)User32.WindowMessage.WM_DEVICECHANGE)
        {
            // 存储设备插入/拔出
            if (wParam == 0x8000)
            {
                // DBT_DEVICEARRIVAL
                User32.DEV_BROADCAST_HDR dev = Marshal.PtrToStructure<User32.DEV_BROADCAST_HDR>(lParam);
                if (dev.dbch_devicetype is User32.DBT_DEVTYPE.DBT_DEVTYP_VOLUME)
                {
                }
            }
            else if (wParam == 0x8004)
            {
                // DBT_DEVICEREMOVECOMPLETE
                User32.DEV_BROADCAST_HDR dev = Marshal.PtrToStructure<User32.DEV_BROADCAST_HDR>(lParam);
                if (dev.dbch_devicetype is User32.DBT_DEVTYPE.DBT_DEVTYP_VOLUME)
                {
                }
            }
        }
        else if (uMsg == (uint)User32.WindowMessage.WM_HOTKEY)
        {
            if (wParam == 44444 || wParam == 44445)
            {
                // 第一階段改造：原版 overlay 熱鍵已停用，改為顯示主視窗
                this.Show();
            }
            else if (wParam == 44446)
            {
                // Ctrl+Alt+D：顯示/隱藏切換
                if (AppWindow.IsVisible)
                {
                    Hide();
                }
                else
                {
                    Show();
                    Activate();
                }
            }
            else if (wParam == 44448)
            {
                // Ctrl+Alt+U：檢查更新（MainView 處理指令）
                App.Current.EnsureMainWindow();
                DboShellService.RaiseCommand("check");
            }
        }
        return base.WindowSubclassProc(hWnd, uMsg, wParam, lParam, uIdSubclass, dwRefData);
    }



    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);


    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);


}
