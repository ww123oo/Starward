using System;
using System.Diagnostics;
using System.IO;

namespace Starward.Features.DboZero;

/// <summary>
/// 第五階段 B：遊戲時數統計。
/// 偵測 DBOZeroX64 / DBOZeroX32 任一程序存在即視為執行中；
/// 由呼叫端（MainView 計時器）定期 Tick() 累計。
/// </summary>
public static class PlayTimeService
{

    private static readonly object _lock = new();

    private static readonly string _totalFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DBOZeroUpdater",
        "playtime.txt");

    private static bool _loaded;
    private static double _sessionSeconds;
    private static double _totalSeconds;
    private static DateTimeOffset? _lastTick;
    private static DateTimeOffset _lastPersist = DateTimeOffset.MinValue;


    /// <summary>
    /// 呼叫一次結算一次：以距上次 Tick 的秒數累計（單次上限夾 30 秒，
    /// 防睡眠/休眠喚醒後把整段離線時間算進去）。
    /// 回傳 (是否執行中, 本次啟動累計, 總累計)。
    /// </summary>
    public static (bool Running, TimeSpan Session, TimeSpan Total) Tick()
    {
        lock (_lock)
        {
            EnsureLoaded();
            bool running = IsGameRunning();
            DateTimeOffset now = DateTimeOffset.Now;
            if (_lastTick is DateTimeOffset last)
            {
                double delta = (now - last).TotalSeconds;
                if (delta < 0)
                {
                    delta = 0;
                }
                else if (delta > 30)
                {
                    delta = 30;
                }
                if (running && delta > 0)
                {
                    _sessionSeconds += delta;
                    _totalSeconds += delta;
                    // 節流寫檔：最多每 30 秒寫一次，避免每 Tick 都碰磁碟
                    if (now - _lastPersist >= TimeSpan.FromSeconds(30))
                    {
                        Persist();
                        _lastPersist = now;
                    }
                }
            }
            _lastTick = now;
            return (running, TimeSpan.FromSeconds(_sessionSeconds), TimeSpan.FromSeconds(_totalSeconds));
        }
    }


    private static bool IsGameRunning()
    {
        return HasProcess("DBOZeroX64") || HasProcess("DBOZeroX32");
    }


    private static bool HasProcess(string name)
    {
        Process[] processes = Array.Empty<Process>();
        try
        {
            processes = Process.GetProcessesByName(name);
            return processes.Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }


    private static void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        try
        {
            if (File.Exists(_totalFilePath)
                && double.TryParse(File.ReadAllText(_totalFilePath).Trim(), out double total)
                && total > 0)
            {
                _totalSeconds = total;
            }
        }
        catch
        {
            // 讀不到就從 0 起算，不崩潰
        }
    }


    private static void Persist()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_totalFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(_totalFilePath, ((long)_totalSeconds).ToString());
        }
        catch
        {
            // 寫檔失敗不崩潰；下次節流到期再試
        }
    }

}
