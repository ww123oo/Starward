using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Starward.Features.Database;
using Starward.Features.DboZero;
using Starward.Features.ViewHost;
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Timers;
using Vanara.PInvoke;
using Windows.ApplicationModel.Activation;


namespace Starward;

public partial class App : Application
{

    private readonly DispatcherQueue _uiDispatcherQueue;

    public static new App Current => (App)Application.Current;


    public App()
    {
        this.InitializeComponent();
        // stage12 主題單一來源：權威值 AppSettings.Theme（settings.json）；
        // AppConfig.DboTheme 只是給 MainWindow/小工具讀的 DB 鏡像，啟動時同步。
        // auto 不設 RequestedTheme，跟隨 Windows；設定讀不到時不設，
        // 之後 MainView.ApplyTheme 會套到整個視窗根元素。
        try
        {
            string dboTheme = (AppSettings.Current.Theme ?? "auto").Trim().ToLowerInvariant();
            if (dboTheme is not ("light" or "dark" or "auto")) dboTheme = "auto";
            try { AppConfig.DboTheme = dboTheme; } catch { }
            // auto 也要明確設定：不設時 ApplicationTheme 預設淺色，
            // 系統深色也不會跟隨（原版主題 bug 根因）。
            RequestedTheme = dboTheme switch
            {
                "light" => ApplicationTheme.Light,
                "dark" => ApplicationTheme.Dark,
                _ => MainWindow.SystemElementTheme() == ElementTheme.Dark
                    ? ApplicationTheme.Dark
                    : ApplicationTheme.Light,
            };
        }
        catch
        {
        }
        _uiDispatcherQueue = DispatcherQueue.GetForCurrentThread();
        UnhandledException += App_UnhandledException;
        // stage12：移除每 60 秒強制 GC.Collect（造成週期性卡頓，交給 runtime 自行回收）。
    }


    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // stage12：標記已處理，避免未處理例外直接終止程式；
        // handler 本身包 try，寫 log 失敗不可二次崩潰。
        e.Handled = true;
        try
        {
            LogAppException("App Crash", e.Exception);
        }
        catch
        {
        }
    }


    private static void LogAppException(string title, Exception exception)
    {
        string logFile = AppConfig.LogFile;
        if (string.IsNullOrWhiteSpace(logFile))
        {
            string logFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Starward", "log");
            Directory.CreateDirectory(logFolder);
            logFile = Path.Combine(logFolder, $"Starward_{DateTime.Now:yyMMdd}.log");
        }
        var sb = new StringBuilder();
        sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {title}:");
        sb.AppendLine(exception.ToString());
        if (exception.Data.Count > 0)
        {
            foreach (DictionaryEntry item in exception.Data)
            {
                sb.AppendLine($"{item.Key}: {item.Value}");
            }
        }
        using var fs = File.Open(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var sw = new StreamWriter(fs);
        sw.Write(sb);
    }


    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs _)
    {
        // stage12：async void 薄殼，啟動流程例外寫 log 不崩潰。
        try
        {
            await OnLaunchedCoreAsync();
        }
        catch (Exception ex)
        {
            try { LogAppException("OnLaunched", ex); } catch { }
        }
    }


    private async Task OnLaunchedCoreAsync()
    {
        string[] args = Environment.GetCommandLineArgs().Skip(1).ToArray();

        // 第九階段：自更新 helper 模式（由 staging 新版 exe 執行）。
        // 必須在 AppInstance 單例註冊與任何視窗/托盤/RPC 建立之前攔截，
        // 否則會被單例機制轉發給舊實例、永遠不執行替換。
        // TryHandleApplyUpdateArgs 內部等舊程序結束、備份、替換、重啟，
        // 失敗自動回復備份。它不擲例外，處理完直接退出本程序。
        if (SelfUpdateService.TryHandleApplyUpdateArgs(args))
        {
            Environment.Exit(0);
        }


        // 第五階段 B：--rpc <cmd> 先試著轉給已在跑的實例，成功就退出；
        // 連不上（沒有既有實例）則照常啟動，啟動後在本實例執行該指令。
        string? pendingCommand = null;
        int rpcIndex = Array.IndexOf(args, "--rpc");
        if (rpcIndex >= 0 && rpcIndex + 1 < args.Length)
        {
            string rpcCommand = args[rpcIndex + 1];
            if (DboShellService.TrySendCommand(rpcCommand))
            {
                Environment.Exit(0);
            }
            pendingCommand = rpcCommand;
        }

        // dbozero://update|check|tools|settings|widget 協定啟動
        foreach (string arg in args)
        {
            string? protocolCommand = ParseProtocolCommand(arg);
            if (protocolCommand is not null)
            {
                pendingCommand = protocolCommand;
                break;
            }
        }


        if (AppConfig.UserDataFolder is null)
        {
            // 第一階段改造：不再跳 WelcomeWindow 選資料夾，
            // 直接用預設資料夾進 DBOZero 更新頁（不要求選遊戲或登入）。
            string defaultFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Starward");
            Directory.CreateDirectory(defaultFolder);
            AppConfig.UserDataFolder = defaultFolder;
            DatabaseService.SetDatabase(defaultFolder);
            AppConfig.SaveConfiguration();
            AppConfig.LoadConfiguration();
        }

        instance = AppInstance.FindOrRegisterForKey("Starward.Main");
        if (!instance.IsCurrent)
        {
            await instance.RedirectActivationToAsync(instance.GetActivatedEventArgs());
            Environment.Exit(0);
        }
        instance = AppInstance.GetCurrent();
        instance.Activated += AppInstance_Activated;

        // 第五階段 B：殼層指令通道（named pipe RPC + 指令訂閱）。
        // "exit"/"show" 由 App 處理，其餘指令（check/tools/settings/widget）
        // 由 MainView 訂閱 CommandReceived 處理。pipe 在背景執行緒觸發，故切回 UI 執行緒。
        DboShellService.CommandReceived += OnShellCommandReceived;
        DboShellService.StartRpcServer();

        if (Environment.GetCommandLineArgs().Contains("--hide") && pendingCommand is null)
        {
            m_SystemTrayWindow = new SystemTrayWindow();
        }
        else
        {
            m_MainWindow = new MainWindow();
            m_MainWindow.Activate();
        }

        if (pendingCommand is not null)
        {
            // 等 MainWindow/MainView 建好再派指令（排入 UI 佇列尾端）
            string command = pendingCommand;
            _uiDispatcherQueue.TryEnqueue(() => DispatchShellCommand(command));
        }
    }



    private void OnShellCommandReceived(string cmd)
    {
        if (cmd == "exit")
        {
            _uiDispatcherQueue.TryEnqueue(() => Exit());
        }
        else if (cmd == "show")
        {
            _uiDispatcherQueue.TryEnqueue(EnsureMainWindow);
        }
        else if (cmd is "check" or "tools" or "settings")
        {
            // stage12 托盤隱藏 RPC 不遺失：--hide 時 MainView 尚未建立/訂閱，
            // 原本只 EnsureMainWindow，指令在 MainView 訂閱前就已派完而遺失。
            // 改為：先記錄 MainView 是否已存在，確保主視窗（同步建立 MainView
            // 並完成訂閱）後，若剛才是新建立的就重派一次指令。
            // 重派會再進本 handler，但那時 MainView 已存在，只 Ensure 不再重派，不迴圈。
            string command = cmd;
            _uiDispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    bool hadMainView = MainView.Current != null;
                    EnsureMainWindow();
                    if (!hadMainView)
                    {
                        DboShellService.RaiseCommand(command);
                    }
                }
                catch { }
            });
        }
        else if (cmd == "widget")
        {
            // 同理：MainView 未建立時直接切換小工具（不彈主視窗）；
            // 已建立時交給 MainView 的訂閱者，避免切換兩次。
            _uiDispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (MainView.Current == null) DboWidgetWindow.Toggle();
                }
                catch { }
            });
        }
    }



    /// <summary>先確保主視窗存在，再派指令給 MainView。</summary>
    private void DispatchShellCommand(string cmd)
    {
        try
        {
            if (cmd == "exit")
            {
                Exit();
                return;
            }
            EnsureMainWindow();
            DboShellService.RaiseCommand(cmd);
        }
        catch { }
    }



    /// <summary>
    /// 解析 dbozero://&lt;動作&gt; 為殼層指令；非協定字串回傳 null。
    /// update/check→check，tools/settings/widget/show/exit 同名。
    /// </summary>
    private static string? ParseProtocolCommand(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        int start = text.IndexOf("dbozero://", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }
        string rest = text[(start + "dbozero://".Length)..];
        int end = rest.IndexOfAny(new[] { '/', '?', '#', ' ', '"', '\'' });
        string action = (end >= 0 ? rest[..end] : rest).Trim().ToLowerInvariant();
        return action switch
        {
            "update" or "check" => "check",
            "tools" => "tools",
            "settings" => "settings",
            "widget" => "widget",
            "show" => "show",
            "exit" => "exit",
            _ => null,
        };
    }




    private AppInstance instance;

    private MainWindow m_MainWindow;

    private SystemTrayWindow m_SystemTrayWindow;



    public void EnsureMainWindow()
    {
        m_MainWindow ??= new MainWindow();
        m_MainWindow.Activate();
        m_MainWindow.Show();
    }


    public void EnsureSystemTray()
    {
        m_SystemTrayWindow ??= new SystemTrayWindow();
    }



    private void AppInstance_Activated(object? sender, AppActivationArguments e)
    {
        try
        {
            // 第二實例轉發進來：arguments 內若有 dbozero:// 協定，轉成殼層指令；
            // 否則維持原行為（顯示主視窗）。
            string? protocolCommand = null;
            if (e.Data is ILaunchActivatedEventArgs { Arguments: string arguments })
            {
                protocolCommand = ParseProtocolCommand(arguments);
                if (protocolCommand is null)
                {
                    string?[] args = Shell32.CommandLineToArgvW(arguments);
                    foreach (string? arg in args)
                    {
                        protocolCommand = ParseProtocolCommand(arg);
                        if (protocolCommand is not null)
                        {
                            break;
                        }
                    }
                }
            }
            if (protocolCommand is not null)
            {
                string command = protocolCommand;
                _uiDispatcherQueue.TryEnqueue(() => DispatchShellCommand(command));
            }
            else
            {
                _uiDispatcherQueue.TryEnqueue(EnsureMainWindow);
            }
        }
        catch { }
    }



    public static AppInstance? FindInstanceForKey(string key)
    {
        foreach (var item in AppInstance.GetInstances())
        {
            if (item.Key == key)
            {
                return item;
            }
        }
        return null;
    }



    public async void Exit(bool quickExit = false)
    {
        // stage12：async void 薄殼（本體無 await，例外不可逸出到 UI 執行緒）。
        try
        {
            ExitCore(quickExit);
        }
        catch (Exception ex)
        {
            try { LogAppException("Exit", ex); } catch { }
            try { Application.Current.Exit(); } catch { }
        }
        await Task.CompletedTask;
    }


    private void ExitCore(bool quickExit)
    {
        m_MainWindow?.Close();
        m_SystemTrayWindow?.Close();
        if (!quickExit)
        {
            try
            {
                var timer = new Timer(30_000);
                timer.Elapsed += (_, _) => Environment.Exit(0);
                timer.Start();
                AppInstance.GetCurrent().UnregisterKey();
                DatabaseService.AutoBackupToAppDataLocal();
            }
            catch { }
        }
        Application.Current.Exit();
    }



}
