using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>一條線路的探測結果（Ms = -1 表示連不上）。stage3 相容型別。</summary>
public sealed class RouteLatency
{
    public string Url { get; init; } = "";
    public string Host { get; init; } = "";
    public int Ms { get; init; } = -1;
    public bool Ok => Ms >= 0;
    public override string ToString() => Ok ? $"{Host}: {Ms} ms" : $"{Host}: timeout";
}

/// <summary>
/// stage10 相容層（取代 stage3 DownloadRace）：舊 API 只量「來源 host 延遲」，
/// 不含出口（proxy）維度；stage10 的正式選線在 RouteOptimizationService
/// （來源 × 出口、探兩次、吞吐取樣、tolerance、持久化）。
/// 本類保留舊簽名給尚未改造的呼叫端（設定頁舊測速顯示等），內部轉呼叫新服務，
/// 不再自己發 HEAD——避免兩套探測打爆私服、結果互相矛盾。
/// 整合時若確認無呼叫端，可整檔刪除。
/// </summary>
public static class DownloadRace
{
    /// <summary>查某個位址所屬來源的延遲（取該來源目前選定/最佳出口的結果；無結果回 null）。</summary>
    public static int? TryGetMs(string url)
    {
        string host = HostOf(url);
        var candidates = RouteOptimizationService.BuildCandidates()
            .Where(c => string.Equals(c.SourceHost, host, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return null;
        var results = RouteOptimizationService.ResultsSnapshot();
        // stage12：成功與失敗分開記。舊寫法先遇到失敗把 best 設 -1 後，
        // 後面的成功因 Ms < -1 不成立被忽略，整來源誤報連不上。
        int? bestOk = null;
        bool anyFailed = false;
        foreach (var c in candidates)
        {
            if (!results.TryGetValue(c.Id, out var r)) continue;
            if (r.IsOk)
            {
                if (bestOk == null || r.Ms < bestOk.Value) bestOk = r.Ms;
            }
            else if (r.State != RouteProbeState.Untested)
            {
                anyFailed = true;
            }
        }
        if (bestOk != null) return bestOk;
        return anyFailed ? -1 : null;
    }

    /// <summary>排序權重：可測者按 ms 由小到大，未知排最後，連不上的排更後（舊語義）。</summary>
    public static int RankWeight(string url)
    {
        var ms = TryGetMs(url);
        if (ms is null) return int.MaxValue / 2;
        if (ms < 0) return int.MaxValue;
        return ms.Value;
    }

    /// <summary>清掉目前選線（下次請求重新探測選線）；探測結果快取保留供遲滯比較。</summary>
    public static void ClearCache() => RouteOptimizationService.InvalidateSelection();

    /// <summary>
    /// 並行探測多條來源基址（舊語義）：實際探測全部「來源 × 出口」候選，
    /// 每個來源回報其最佳出口的 ms，排序可測優先、ms 小優先。
    /// </summary>
    public static async Task<RouteLatency[]> RankAsync(IEnumerable<string> urls, CancellationToken ct = default)
    {
        var list = urls.Where(u => !string.IsNullOrWhiteSpace(u))
                       .Select(u => u.Trim())
                       .Distinct(StringComparer.OrdinalIgnoreCase)
                       .ToList();
        if (list.Count == 0) return Array.Empty<RouteLatency>();
        await RouteOptimizationService.ProbeAllForUiAsync(ct).ConfigureAwait(false);
        return list
            .Select(u => new RouteLatency { Url = u, Host = HostOf(u), Ms = TryGetMs(u) ?? -1 })
            .OrderBy(r => r.Ms < 0 ? int.MaxValue : r.Ms)
            .ToArray();
    }

    /// <summary>只測一次某來源（舊語義）：探該來源在目前選定出口下的路線，回毫秒（-1 失敗）。</summary>
    public static async Task<int> MeasureAsync(string url, CancellationToken ct = default)
    {
        string host = HostOf(url);
        var candidates = RouteOptimizationService.BuildCandidates()
            .Where(c => string.Equals(c.SourceHost, host, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return -1;
        var current = RouteOptimizationService.CurrentOrDefaultRoute();
        var target = candidates.FirstOrDefault(c => c.Exit == current.Exit && c.ProxyUrl == current.ProxyUrl)
            ?? candidates[0];
        var result = await RouteOptimizationService.ProbeRouteAsync(target.Id, ct).ConfigureAwait(false);
        return result.IsOk ? result.Ms : -1;
    }

    private static string HostOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;
}
