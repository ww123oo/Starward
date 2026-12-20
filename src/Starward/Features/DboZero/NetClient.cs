using System;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;

namespace Starward.Features.DboZero;

/// <summary>
/// 統一 HTTP 出口（stage10 改造版，取代 stage3 版）。
///
/// stage3 版的 ApplyProxy 自 1.6.46 起一律直連（UseProxy=false）：當時
/// 「自動偵測本機代理埠」會掃到開著但連不通的 7897，造成 SSL EOF、
/// 更新索引抓不到而誤報。stage10 不恢復掃埠：出口改由
/// RouteOptimizationService 選線決定（直連／系統 proxy／使用者自訂
/// proxy 清單，逐條探測驗證真的通才選用，通不過退官方直連）。
///
/// 本類保留舊 API 給尚未改造的呼叫端（線上背景圖等非 rendernyx 請求）：
/// Create() 用目前選定路線的出口建 client，來源不重寫；
/// rendernyx 請求請走 RouteOptimizationService.OrderedEndpointsAsync +
/// RouteHttpClientFactory.Create(route)，才能同時換來源與出口並 fallback。
/// </summary>
public static class NetClient
{
    /// <summary>stage12：User-Agent（DBOZeroUpdater/&lt;組件版本&gt;），由工廠統一設定，
    /// 不再寫死舊版號。Create() 回傳的 client 已帶此 UA。</summary>
    public static string UserAgent => RouteHttpClientFactory.UserAgentValue;

    /// <summary>建立 HttpClient（目前選定出口）。timeout 預設無限，decompression 依呼叫端需求。</summary>
    public static HttpClient Create(TimeSpan? timeout = null, bool decompression = false)
        => RouteHttpClientFactory.CreateForCurrentExit(timeout, decompression);

    /// <summary>目前選定出口的顯示字串（直連回 null，沿用舊語義；proxy 已遮罩帳密）。</summary>
    public static string? CurrentProxyDescription()
    {
        var route = RouteOptimizationService.CurrentOrDefaultRoute();
        return route.Exit == RouteExitKind.Direct ? null : route.ExitDisplay;
    }

    /// <summary>把使用者輸入補成正規代理位址（沒寫 scheme 一律 http://；不支援的 scheme 回 null）。</summary>
    public static string? Normalize(string? raw)
        => RouteHttpClientFactory.NormalizeProxyUrl(raw);

    // ===== 以下為 stage3 相容 API：stage10 不再用掃埠結果選線 =====
    // 保留是為了不破壞可能存在的舊呼叫端（設定頁舊測速按鈕等）；
    // 掃到的本機代理不會自動被使用，使用者要加速請把位址填進自訂 proxy 清單，
    // 探測驗證通過後才會成為候選出口。整合時若確認無呼叫端可整段刪除。

    private static readonly int[] CommonPorts = { 7897, 7890, 10809, 10808, 1080, 8889 };
    private static string? _autoCache;
    private static DateTime _autoAt = DateTime.MinValue;
    private static readonly object _autoLock = new();
    private const int AutoTtlSeconds = 120;

    [Obsolete("stage10 起不掃本機代理埠選線；請用 RouteOptimizationService 探測自訂 proxy 清單。")]
    public static string? DetectAuto()
    {
        lock (_autoLock)
        {
            if ((DateTime.UtcNow - _autoAt).TotalSeconds < AutoTtlSeconds)
                return _autoCache;
            _autoCache = null;
            foreach (var port in CommonPorts)
            {
                if (PortOpen(port))
                {
                    _autoCache = "http://127.0.0.1:" + port;
                    break;
                }
            }
            _autoAt = DateTime.UtcNow;
            return _autoCache;
        }
    }

    [Obsolete("stage10 起不掃本機代理埠選線；請用 RouteOptimizationService 探測自訂 proxy 清單。")]
    public static string? RescanAuto()
    {
        lock (_autoLock) { _autoAt = DateTime.MinValue; }
        return DetectAuto();
    }

    private static bool PortOpen(int port)
    {
        try
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var task = sock.ConnectAsync("127.0.0.1", port);
            var deadline = DateTime.UtcNow.AddMilliseconds(150);
            while (!task.IsCompleted && DateTime.UtcNow < deadline)
                Thread.Sleep(3);
            return task.IsCompletedSuccessfully && sock.Connected;
        }
        catch
        {
            return false;
        }
    }
}
