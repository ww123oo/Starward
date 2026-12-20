using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 全域下載限速（stage8）：token bucket，全程式共用同一個額度池（<see cref="Shared"/>），
/// 所有並行下載（多補丁 × 分段連接、修復、官方啟動器、必要元件等）合計受限，
/// 不是每條連接各一份上限。
///
/// 用法：串流讀取迴圈每讀到一塊、寫檔後呼叫
/// <c>await DownloadThrottle.Shared.WaitAsync(n, ct)</c>，再讀下一塊。
/// 延遲消費會經 TCP 接收窗口回壓到伺服器，持續速率即被壓到上限附近；
/// 第一塊（與 socket 緩衝裡已到的資料）不等待，屬正常突發。
///
/// 限速值即時讀 <see cref="AppSettings.Current"/> 的 DownloadSpeedLimitKBps
/// （1 KB = 1024 bytes，與 GameUpdateService 的 SlowBytesPerSecond 同基準）：
/// 0 或負數 = 不限速；下載進行中改設定不用重啟，下一次 WaitAsync 就生效，
/// 正在等待的那次也會在約 200ms 內察覺新值並按比例縮短/拉長剩餘等待，
/// 改成 0 則立即放行。
///
/// 演算法：允許 token 變負數的「預約」式 token bucket。
/// 每位呼叫者在鎖內先扣掉自己這塊的位元組（token 可為負，代表排隊中的債），
/// 再依負債換算等待時間到鎖外等；因此 N 條連接同時呼叫會拿到先後不同的
/// 放行時刻，不會同醒齊發。桶容量 = 1 秒的額度：閒置後最多突發 1 秒份量，
/// 不會累積出大額度。等待被取消時，該次預約的債保留（不退款）——
/// 總速率仍不超限，只是該塊額度空轉到自然回填為止，換取排隊順序不被打亂。
/// </summary>
public sealed class DownloadThrottle
{
    /// <summary>全域共享單例：所有下載服務都必須用這一個，另建實例等於另開額度池。</summary>
    public static DownloadThrottle Shared { get; } = new DownloadThrottle();

    private DownloadThrottle()
    {
    }

    private readonly object _lock = new object();

    /// <summary>目前 token 餘額（bytes，可為負 = 已預約排隊的債）。只在鎖內存取。</summary>
    private double _tokens;

    /// <summary>上次回填的單調時鐘刻度（Stopwatch.GetTimestamp）。只在鎖內存取。</summary>
    private long _lastRefillTimestamp = Stopwatch.GetTimestamp();

    /// <summary>上次看到的限速設定（KB/s），用來偵測設定變更並夾住正餘額。只在鎖內存取。</summary>
    private int _lastLimitKBps;

    /// <summary>等待切片上限：等待中每隔這麼久重讀一次設定，改設定即時生效。</summary>
    private const int WaitSliceMs = 200;

    /// <summary>stage12：設定讀取失敗時的保守預設限速（KB/s）= 1024（1 MiB/s）。
    /// fail-safe：讀不到設定不等于使用者選了不限速，不可全速打爆私服/使用者頻寬。</summary>
    internal const int FallbackLimitKBps = 1024;

    /// <summary>目前限速設定（KB/s，0 = 不限速）。即時讀設定，不快取。
    /// 只有「成功讀到且值 &lt;= 0」才是不限速；讀取失敗回保守預設 FallbackLimitKBps。</summary>
    public int CurrentLimitKBps
    {
        get
        {
            try
            {
                int v = AppSettings.Current.DownloadSpeedLimitKBps;
                return v > 0 ? v : 0;
            }
            catch
            {
                return FallbackLimitKBps;
            }
        }
    }

    /// <summary>目前限速換算的 bytes/s（0 = 不限速）。</summary>
    public long CurrentLimitBytesPerSecond => (long)CurrentLimitKBps * 1024L;

    /// <summary>
    /// 是否正限速在 <paramref name="bytesPerSecond"/> 或以下。
    /// 給 GameUpdateService 低速換線判定用：使用者自己把速度壓到換線門檻以下時，
    /// 速率低是設定造成的，不可誤判成線路被限流而一直換線。
    /// </summary>
    public bool LimitsBelowOrAt(long bytesPerSecond)
    {
        long limit = CurrentLimitBytesPerSecond;
        return limit > 0 && limit <= bytesPerSecond;
    }

    /// <summary>
    /// 為剛下載的 <paramref name="bytes"/> 位元組等待額度。
    /// 不限速（設定 0）或 bytes &lt;= 0 時立即返回；取消時拋 OperationCanceledException。
    /// 執行緒安全，可由任意多條下載連接同時呼叫，合計速率受限。
    /// </summary>
    public async Task WaitAsync(int bytes, CancellationToken cancellationToken = default)
    {
        if (bytes <= 0)
            return;
        cancellationToken.ThrowIfCancellationRequested();

        double waitSeconds;
        double rateBytesPerSecond;
        lock (_lock)
        {
            int limitKBps = CurrentLimitKBps;
            long now = Stopwatch.GetTimestamp();
            if (limitKBps <= 0)
            {
                // 不限速：清掉舊債並把時鐘推到現在，之後重新啟用限速時
                // 不會因閒置期間的累積而突發（容量本來也只給 1 秒份量）。
                _tokens = 0;
                _lastRefillTimestamp = now;
                _lastLimitKBps = 0;
                return;
            }

            rateBytesPerSecond = limitKBps * 1024.0;
            double capacity = rateBytesPerSecond;   // 桶容量 = 1 秒額度

            // 依經過時間回填（單調時鐘，不受系統時間調整影響）
            double elapsedSeconds = (now - _lastRefillTimestamp) / (double)Stopwatch.Frequency;
            _lastRefillTimestamp = now;
            if (elapsedSeconds > 0)
                _tokens += elapsedSeconds * rateBytesPerSecond;

            if (limitKBps != _lastLimitKBps)
            {
                // 設定剛變更：正餘額夾到新容量，避免調低限速後還能突發一大口；
                // 負債保留，排隊中的等待者會在切片迴圈按新速率縮放剩餘時間。
                if (_tokens > capacity)
                    _tokens = capacity;
                _lastLimitKBps = limitKBps;
            }
            else if (_tokens > capacity)
            {
                _tokens = capacity;
            }

            // 預約：先扣再等，token 可為負；負債大小決定放行時刻，
            // 同時呼叫的多條連接因此自然錯開，不會同醒齊發。
            _tokens -= bytes;
            if (_tokens >= 0)
                return;
            waitSeconds = -_tokens / rateBytesPerSecond;
        }

        // 鎖外等待，切片重讀設定：改成 0 立即放行；調高/調低按速率比例縮放剩餘等待。
        double remainingSeconds = waitSeconds;
        double currentRate = rateBytesPerSecond;
        while (remainingSeconds > 0)
        {
            double sliceSeconds = Math.Min(remainingSeconds, WaitSliceMs / 1000.0);
            await Task.Delay(TimeSpan.FromSeconds(sliceSeconds), cancellationToken)
                .ConfigureAwait(false);
            remainingSeconds -= sliceSeconds;
            if (remainingSeconds <= 0)
                break;

            int limitKBps = CurrentLimitKBps;
            if (limitKBps <= 0)
                return;   // 使用者中途取消限速，立即放行
            double newRate = limitKBps * 1024.0;
            if (newRate != currentRate)
            {
                remainingSeconds *= currentRate / newRate;
                currentRate = newRate;
            }
        }
    }
}
