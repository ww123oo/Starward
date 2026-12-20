using Microsoft.Win32;
using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 第五階段 B：通用殼層服務（開機自啟 / dbozero:// 協定 / named pipe RPC / 自更新檢查）。
/// 指令字串約定："show"、"check"、"tools"、"settings"、"widget"、"exit"。
/// "show"/"exit" 由 App 處理，其餘由 MainView（A 部分）訂閱 CommandReceived 處理。
/// </summary>
public static class DboShellService
{

    /// <summary>收到指令（熱鍵 / 托盤 / 協定 / RPC / CLI 轉發）時觸發，參數為指令字串。</summary>
    public static event Action<string>? CommandReceived;


    /// <summary>發送指令給所有訂閱者；單一訂閱者拋例外不影響其他訂閱者與呼叫端。</summary>
    public static void RaiseCommand(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd))
        {
            return;
        }
        cmd = cmd.Trim().ToLowerInvariant();
        Action<string>? handlers = CommandReceived;
        if (handlers is null)
        {
            return;
        }
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<string>)handler)(cmd);
            }
            catch
            {
                // 殼層不因單一指令處理失敗而崩潰
            }
        }
    }


    #region 開機自啟（HKCU Run）

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DBOZeroUpdater";


    public static bool GetAutoStart()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }


    public static void SetAutoStart(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (key is null)
            {
                return;
            }
            if (enable)
            {
                string exe = Environment.ProcessPath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(exe))
                {
                    return;
                }
                // --hide：開機自啟只進托盤，不彈主視窗
                key.SetValue(RunValueName, $"\"{exe}\" --hide", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 註冊表寫入失敗不崩潰；GetAutoStart 會如實反映未生效
        }
    }

    #endregion


    #region dbozero:// 協定（HKCU Classes）

    private const string ProtocolKeyPath = @"Software\Classes\dbozero";
    private const string ProtocolCommandKeyPath = @"Software\Classes\dbozero\shell\open\command";


    public static bool IsProtocolRegistered()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(ProtocolCommandKeyPath, writable: false);
            return key?.GetValue(null) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch
        {
            return false;
        }
    }


    public static void RegisterProtocol()
    {
        try
        {
            string exe = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(exe))
            {
                return;
            }
            using (RegistryKey? key = Registry.CurrentUser.CreateSubKey(ProtocolKeyPath))
            {
                key?.SetValue(null, "URL:DBOZero Protocol", RegistryValueKind.String);
                key?.SetValue("URL Protocol", string.Empty, RegistryValueKind.String);
            }
            using RegistryKey? commandKey = Registry.CurrentUser.CreateSubKey(ProtocolCommandKeyPath);
            commandKey?.SetValue(null, $"\"{exe}\" \"%1\"", RegistryValueKind.String);
        }
        catch
        {
            // 同上：失敗不崩潰，IsProtocolRegistered 如實反映
        }
    }


    public static void UnregisterProtocol()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(ProtocolKeyPath, throwOnMissingSubKey: false);
        }
        catch
        {
        }
    }

    #endregion


    #region Named Pipe RPC（不用 gRPC）

    private const string PipeName = "DBOZeroUpdater";

    private static int _rpcStarted;


    /// <summary>
    /// 啟動背景 pipe server：讀一行指令 → RaiseCommand。
    /// 重複呼叫只啟一次；單一連線例外不中斷迴圈。
    /// </summary>
    public static void StartRpcServer()
    {
        if (Interlocked.Exchange(ref _rpcStarted, 1) != 0)
        {
            return;
        }
        _ = Task.Run(RpcServerLoopAsync);
    }


    private static async Task RpcServerLoopAsync()
    {
        while (true)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync().ConfigureAwait(false);
                using var reader = new StreamReader(server);
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    RaiseCommand(line);
                }
            }
            catch
            {
                // 連線層級錯誤（對端中斷、pipe 被占用等）不崩潰，稍候重建 server
                try
                {
                    await Task.Delay(500).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }


    /// <summary>
    /// 第二實例 / CLI（--rpc &lt;cmd&gt;）用：連上既有實例的 pipe 寫一行指令。
    /// 連不上（無既有實例）回傳 false，呼叫端應改走正常啟動。
    /// </summary>
    public static bool TrySendCommand(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd))
        {
            return false;
        }
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(timeout: 1000);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine(cmd.Trim());
            return true;
        }
        catch
        {
            return false;
        }
    }

    #endregion


    #region 自更新檢查（第九階段：委派 SelfUpdateService，與設定頁結果一致）

    /// <summary>
    /// 查 GitHub 最新發布版，回傳目前語言的訊息。stage9 起委派 SelfUpdateService.CheckAsync
    /// （正式通道查 releases/latest、預覽通道查 releases 清單含 prerelease；
    /// 私人儲存庫/無 Release 誠實回查不到）。實際下載安裝走設定頁「檢查並安裝更新」。
    /// </summary>
    public static async Task<string> CheckSelfUpdateAsync()
    {
        bool previewChannel;
        try
        {
            previewChannel = AppSettings.Current.PreviewUpdateChannel;
        }
        catch
        {
            previewChannel = false;   // 設定讀不到時退回正式通道，不讓檢查本身失敗
        }
        SelfUpdateService.CheckResult result = await SelfUpdateService
            .CheckAsync(previewChannel)
            .ConfigureAwait(false);
        return result.Message;
    }

    #endregion



}
