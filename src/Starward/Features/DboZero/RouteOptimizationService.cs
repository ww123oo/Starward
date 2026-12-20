using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>路線出口：直連／跟隨系統 proxy／自訂 proxy 清單中的一個。</summary>
public enum RouteExitKind
{
    Direct,
    System,
    CustomProxy,
}

/// <summary>路線探測狀態（UI 三態：未測／已測／逾時或失敗）。</summary>
public enum RouteProbeState
{
    Untested,
    Ok,
    Timeout,
    Failed,
}

/// <summary>選線模式（AppSettings.RouteMode）：auto=url-test 式自動最快；
/// priority=fallback 式依清單順序第一個可用；manual=select 式手動釘住。</summary>
public enum RouteSelectMode
{
    Auto,
    Priority,
    Manual,
}

/// <summary>
/// 一條候選路線 = 來源 × 出口（規劃研究 5：候選單位是組合，不是單一鏡像或單一 proxy）。
/// 來源：官方 rendernyx，或自訂鏡像（換 host、保留完整路徑，鏡像須照抄官方目錄結構）。
/// 出口：直連／系統 proxy／自訂 proxy（HTTP/SOCKS5）。
/// </summary>
public sealed class RouteCandidate
{
    /// <summary>穩定識別（來源|出口種類|proxy 雜湊前 8 碼）。proxy 帳密不進 Id，
    /// 所以釘住設定與 route-cache.json 都不會洩漏密碼。</summary>
    public string Id { get; init; } = "";

    /// <summary>來源基址：官方 = DboEndpoints.Base；鏡像 = 使用者填的基址（已去尾斜線）。</summary>
    public string SourceBase { get; init; } = "";

    public bool IsOfficialSource { get; init; }

    public RouteExitKind Exit { get; init; }

    /// <summary>Exit=CustomProxy 時的 proxy 位址（可能含帳密，顯示一律用 MaskProxyUrl）。</summary>
    public string ProxyUrl { get; init; } = "";

    /// <summary>清單順序（priority 模式與同分排序用；越小越優先）。</summary>
    public int PriorityIndex { get; init; }

    public bool IsOfficialDirect => IsOfficialSource && Exit == RouteExitKind.Direct;

    /// <summary>來源顯示名（host；官方加註記由 UI 字串處理，這裡只給原始值）。</summary>
    public string SourceHost =>
        Uri.TryCreate(SourceBase, UriKind.Absolute, out var u) ? u.Host : SourceBase;

    /// <summary>出口顯示名（proxy 已遮罩帳密）。</summary>
    public string ExitDisplay => Exit switch
    {
        RouteExitKind.Direct => "direct",
        RouteExitKind.System => "system-proxy",
        _ => RouteHttpClientFactory.MaskProxyUrl(ProxyUrl),
    };

    /// <summary>把官方 URL 重寫到本路線來源（鏡像換 authority 保留路徑；官方來源原樣）。
    /// stage12：不再用 DownloadResolver.Rewrite（它只拼 m.Host、丟掉鏡像 port，
    /// 且不限 scheme）；這裡保留 Authority（含非預設 port）、剝除 userinfo，
    /// 鏡像非 https 或官方 URL 非 https 時不重寫、回官方原址兜底。</summary>
    public string RewriteUrl(string officialUrl)
    {
        if (IsOfficialSource) return officialUrl;
        if (!Uri.TryCreate(SourceBase, UriKind.Absolute, out var m)) return officialUrl;
        if (!Uri.TryCreate(officialUrl, UriKind.Absolute, out var o)) return officialUrl;
        if (m.Scheme != Uri.UriSchemeHttps || o.Scheme != Uri.UriSchemeHttps) return officialUrl;
        if (!DownloadResolver.OfficialHosts.Any(
                h => string.Equals(o.Host, h, StringComparison.OrdinalIgnoreCase)))
            return officialUrl;
        string mirrorPath = (m.AbsolutePath ?? "/").TrimEnd('/');
        string combined = m.Scheme + "://" + m.Authority + mirrorPath + o.AbsolutePath;
        if (!string.IsNullOrEmpty(o.Query)) combined += o.Query;
        return combined;
    }

    internal static string MakeId(string sourceBase, RouteExitKind exit, string proxyUrl)
    {
        string exitPart = exit switch
        {
            RouteExitKind.Direct => "direct",
            RouteExitKind.System => "system",
            _ => "proxy:" + ShortHash(proxyUrl.Trim().ToLowerInvariant()),
        };
        // stage12：來源基址先剝 userinfo，鏡像帳密不進 Id（釘住設定/route-cache 不洩密）。
        string source = RouteHttpClientFactory.StripUserInfo(sourceBase);
        return source.Trim().TrimEnd('/').ToLowerInvariant() + "|" + exitPart;
    }

    /// <summary>把既有 route Id（可能來自舊版釘住設定/快取、含鏡像 userinfo）正規化。</summary>
    internal static string SanitizeRouteId(string? routeId)
    {
        string id = (routeId ?? "").Trim();
        int sep = id.LastIndexOf('|');
        if (sep <= 0) return id;
        string source = RouteHttpClientFactory.StripUserInfo(id.Substring(0, sep));
        return source.Trim().TrimEnd('/').ToLowerInvariant() + id.Substring(sep);
    }

    private static string ShortHash(string s)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(hash).Substring(0, 8).ToLowerInvariant();
    }
}

/// <summary>一條路線的探測結果。Ms=-1/BytesPerSecond=0 表示未測到。</summary>
public sealed class RouteProbeResult
{
    public string RouteId { get; set; } = "";
    public RouteProbeState State { get; set; } = RouteProbeState.Untested;
    public int Ms { get; set; } = -1;
    public long BytesPerSecond { get; set; }
    public DateTime MeasuredAtUtc { get; set; } = DateTime.MinValue;
    public int ConsecutiveFailures { get; set; }
    public string Error { get; set; } = "";

    public bool IsOk => State == RouteProbeState.Ok && Ms >= 0;

    /// <summary>
    /// 排序成本（越小越快）：ms 初篩 + 吞吐取樣為主（規劃研究 5 兩段評分）。
    /// 有吞吐時成本 = ms + 下載 10 MiB 的預估毫秒；沒取樣到吞吐的路線
    /// （ms 初篩沒進前段）加固定罰分，避免未取樣者憑低 ms 贏過實測吞吐者。
    /// </summary>
    public double EffectiveCostMs
    {
        get
        {
            if (!IsOk) return double.MaxValue;
            double throughputPart = BytesPerSecond > 0
                ? 10.0 * 1024 * 1024 * 1000.0 / BytesPerSecond
                : UnsampledPenaltyMs;
            return Ms + throughputPart;
        }
    }

    internal const double UnsampledPenaltyMs = 3000.0;
}

/// <summary>目前選定路線快照（UI 顯示路線+ms 用）。</summary>
public sealed class RouteSelection
{
    public RouteCandidate Route { get; init; } = null!;
    public RouteProbeResult? Result { get; init; }
    public RouteSelectMode Mode { get; init; }

    /// <summary>true = 全部路線探測失敗（或釘住路線已不存在），兜底官方直連。
    /// UI 必須誠實顯示這個狀態，不可假裝已加速。</summary>
    public bool IsFallbackOfficialDirect { get; init; }

    public bool IsPinned { get; init; }
    public DateTime SelectedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>一條路線對某個官方 URL 的實際請求端點（路線 + 重寫後 URL）。</summary>
public sealed class RouteEndpoint
{
    public RouteCandidate Route { get; init; } = null!;
    public string Url { get; init; } = "";
}

/// <summary>
/// 第十階段（子任務 B）：CDN 路線優化 + proxy 加速 + 多鏡像測速服務層。
///
/// 借 Clash/mihomo 概念（不內嵌核心）：url-test（自動最低成本 + tolerance 遲滯防跳線）、
/// fallback（priority 順序第一個可用）、select（manual 釘住）、lazy（沒用到不測）、
/// max-failed-times（連續失敗強制重測）、empty-fallback（全掛兜底官方直連並誠實標記）、
/// store-selected（結果持久化含時效，過期重測）。
///
/// 探測紀律（私服小伺服器，不打爆）：
///  - 探測 URL 用官方/鏡像 manifest 小檔（updates/game_updates.json），不用 gstatic 204；
///  - 每條路線探兩次取第二次（避 TLS/連線握手污染）；HEAD 為主，405/501 改 Range GET；
///  - ms 初篩後只對前段路線做吞吐取樣（Range 讀上限 256 KiB、限時），且取樣讀取
///    一樣走 DownloadThrottle 全域限速，不繞過使用者限速設定；
///  - 並行上限 3、逐條錯開啟動；候選總數上限 24（超出依清單順序截斷並標記）。
///
/// 切換紀律：新請求用新路線（工廠每次新建 client）；下載中不中途換線，
/// 只在檔案邊界換（候選迴圈）——分段下載整檔同路線，失敗整檔換下一條續傳。
/// 所有 rendernyx 請求（latest/索引/公告/補丁/完整客戶端/官方啟動器包）
/// 都經 OrderedEndpointsAsync 走同一條加速路線，不只補丁檔。
/// </summary>
public static class RouteOptimizationService
{
    // ===== 探測參數（保守值，私服友善） =====
    private const int ProbeTimeoutMs = 4000;
    private const int ProbeConcurrency = 3;
    private const int ProbeStaggerMs = 100;
    private const int MaxCandidates = 24;
    private const int ThroughputTopK = 4;
    private const int ThroughputSampleBytes = 256 * 1024;
    private const int ThroughputTimeoutMs = 6000;
    private const int MaxFailedTimes = 3;
    /// <summary>stage12：單一請求 fallback 端點總量上限（含選定路線與官方直連兜底），
    /// 避免候選很多時一支檔案依序打遍全部路線、長時間卡住。</summary>
    private const int MaxFallbackEndpoints = 8;

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim EnsureGate = new(1, 1);
    private static RouteSelection? _current;
    private static Dictionary<string, RouteProbeResult> _results = new();
    private static bool _cacheLoaded;
    private static string _cacheCandidateHash = "";
    private static DateTime _cacheSavedAtUtc = DateTime.MinValue;
    private static bool _backgroundRetestRunning;

    /// <summary>選線變更事件（可能在背景執行緒觸發，訂閱方自行切 UI 執行緒）。</summary>
    public static event Action<RouteSelection>? SelectionChanged;

    /// <summary>探測完成事件（參數為全部候選的最新結果快照）。</summary>
    public static event Action<IReadOnlyList<RouteProbeResult>>? ProbeCompleted;

    /// <summary>上次探測是否因候選超過上限被截斷（UI 誠實顯示用）。</summary>
    public static int LastProbeTruncatedCount { get; private set; }

    // ===== 設定解讀 =====

    public static RouteSelectMode CurrentMode()
    {
        string raw = (AppSettings.Current.RouteMode ?? "").Trim().ToLowerInvariant();
        return raw switch
        {
            "priority" or "fallback" => RouteSelectMode.Priority,
            "manual" or "select" => RouteSelectMode.Manual,
            "auto" or "url-test" => RouteSelectMode.Auto,
            // 未設定（舊設定檔）：沿用既有 AutoPickFastest 語義——
            // 開 = 自動選最快；關 = 照清單順序（priority）。
            _ => AppSettings.Current.AutoPickFastest ? RouteSelectMode.Auto : RouteSelectMode.Priority,
        };
    }

    /// <summary>
    /// 自訂 proxy 清單：AppSettings.ProxyList 每行一個（http:// 或 socks5://，可帶帳密），
    /// 另相容舊的單一 ProxyUrl（排清單最前）。不內建公開清單，留空就是沒有。
    /// 無效行（scheme 不支援/解析失敗/example.com 佔位）直接跳過。
    /// </summary>
    public static List<string> CustomProxyList()
    {
        var list = new List<string>();
        var s = AppSettings.Current;
        void Add(string? raw)
        {
            string? n = RouteHttpClientFactory.NormalizeProxyUrl(raw);
            if (n == null) return;
            if (n.Contains("example.com", StringComparison.OrdinalIgnoreCase)) return;
            if (!list.Contains(n, StringComparer.OrdinalIgnoreCase)) list.Add(n);
        }
        Add(s.ProxyUrl);
        foreach (string line in (s.ProxyList ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string t = line.Trim();
            if (t.StartsWith("#")) continue;
            Add(t);
        }
        return list;
    }

    /// <summary>
    /// 出口清單，依 ProxyMode 解讀（相容既有值 auto/off/custom，新增 system）：
    ///  off    = 只直連（忽略 proxy 清單）；
    ///  custom = 自訂清單（依序）+ 直連兜底；
    ///  system = 系統 proxy + 直連兜底；
    ///  auto   = 自訂清單（若有）+ 系統 proxy（若系統真的有設）+ 直連。
    /// 注意與 stage3 的差異：auto 不再掃本機常見代理埠（7897 等）——
    /// 1.6.46 的教訓是掃到開著但連不通的本機代理會造成 SSL EOF 誤報；
    /// 本機代理請使用者自己填進自訂清單（例如 http://127.0.0.1:7897），
    /// 探測會驗證它真的通才選用，通不過自動退直連。
    /// </summary>
    private static List<(RouteExitKind Kind, string ProxyUrl)> ExitList()
    {
        var exits = new List<(RouteExitKind, string)>();
        string mode = (AppSettings.Current.ProxyMode ?? "auto").Trim().ToLowerInvariant();
        var custom = CustomProxyList();
        bool hasSystem = RouteHttpClientFactory.SystemProxyForOfficial() != null;
        switch (mode)
        {
            case "off":
            case "direct":
                exits.Add((RouteExitKind.Direct, ""));
                break;
            case "custom":
                foreach (string p in custom) exits.Add((RouteExitKind.CustomProxy, p));
                exits.Add((RouteExitKind.Direct, ""));
                break;
            case "system":
                exits.Add((RouteExitKind.System, ""));
                exits.Add((RouteExitKind.Direct, ""));
                break;
            default: // auto
                foreach (string p in custom) exits.Add((RouteExitKind.CustomProxy, p));
                if (hasSystem) exits.Add((RouteExitKind.System, ""));
                exits.Add((RouteExitKind.Direct, ""));
                break;
        }
        return exits;
    }

    /// <summary>
    /// 全部候選路線（來源 × 出口）。順序 = priority 語義：
    /// 來源在外層（鏡像依 DownloadMirrors 清單順序、官方最後），
    /// 出口在內層（自訂 proxy 依清單順序、系統、直連最後）。
    /// 官方直連永遠在候選內（兜底保證）。
    /// </summary>
    public static List<RouteCandidate> BuildCandidates()
    {
        var sources = new List<(string Base, bool Official)>();
        foreach (string mirror in DownloadResolver.MirrorBases())
        {
            // stage12：鏡像只接受 https（http 鏡像可被中間人竄改補丁索引/檔案，
            // SHA256 是最後防線但不該把流量先送進明文）；userinfo 剝除後才入候選，
            // 帳密不進 Id/快取（鏡像若需認證請改用 proxy 出口，不要把帳密寫進基址）。
            if (!Uri.TryCreate(mirror.Trim(), UriKind.Absolute, out var mu)) continue;
            if (mu.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(mu.Host)) continue;
            string clean = RouteHttpClientFactory.StripUserInfo(mirror).Trim().TrimEnd('/');
            if (!sources.Any(x => string.Equals(x.Base, clean, StringComparison.OrdinalIgnoreCase)))
                sources.Add((clean, false));
        }
        sources.Add((DboEndpoints.Base.TrimEnd('/'), true));

        var exits = ExitList();
        var list = new List<RouteCandidate>();
        int index = 0;
        foreach (var (sourceBase, official) in sources)
        {
            foreach (var (kind, proxyUrl) in exits)
            {
                list.Add(new RouteCandidate
                {
                    Id = RouteCandidate.MakeId(sourceBase, kind, proxyUrl),
                    SourceBase = sourceBase,
                    IsOfficialSource = official,
                    Exit = kind,
                    ProxyUrl = proxyUrl,
                    PriorityIndex = index++,
                });
            }
        }
        // 兜底保證：ProxyMode=off 以外官方直連已在清單內；off 時出口只有直連也在。
        // 這裡再保險一次（例如未來改 ExitList 邏輯時不漏）。
        if (!list.Any(c => c.IsOfficialDirect))
        {
            string officialBase = DboEndpoints.Base.TrimEnd('/');
            list.Add(new RouteCandidate
            {
                Id = RouteCandidate.MakeId(officialBase, RouteExitKind.Direct, ""),
                SourceBase = officialBase,
                IsOfficialSource = true,
                Exit = RouteExitKind.Direct,
                PriorityIndex = index,
            });
        }
        // stage12：候選 Id 去重（鏡像重複填寫/剝 userinfo 後撞 Id 時保留第一條，
        // 後續 ToDictionary 不因重複鍵崩潰）。
        return list
            .GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private static RouteCandidate OfficialDirectCandidate(List<RouteCandidate> candidates)
        => candidates.First(c => c.IsOfficialDirect);

    private static string CandidateHash(List<RouteCandidate> candidates)
    {
        string joined = string.Join("\n", candidates.Select(c => c.Id));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(hash).Substring(0, 16).ToLowerInvariant();
    }

    // ===== 目前選線（同步快照，不觸發探測） =====

    public static RouteSelection? Current
    {
        get { lock (Gate) { return _current; } }
    }

    /// <summary>
    /// 同步取得目前路線（未選線時回同步預設：釘住路線若存在用釘住的，
    /// 否則官方來源 + 第一個出口）。不探測、不連網，給工廠建 client 用；
    /// 真正請求前應先 await EnsureSelectedAsync 取得實測選線。
    /// </summary>
    public static RouteCandidate CurrentOrDefaultRoute()
    {
        lock (Gate)
        {
            if (_current != null) return _current.Route;
        }
        var candidates = BuildCandidates();
        string pinnedId = RouteCandidate.SanitizeRouteId(AppSettings.Current.PinnedRouteId);
        if (pinnedId.Length > 0)
        {
            var pinned = candidates.FirstOrDefault(c => c.Id == pinnedId);
            if (pinned != null) return pinned;
        }
        // 未選線預設：官方來源 + 出口清單第一個（有自訂 proxy 先用它，
        // 探測完成後 EnsureSelected 會修正）；完全沒設定時就是官方直連。
        return candidates.FirstOrDefault(c => c.IsOfficialSource) ?? OfficialDirectCandidate(candidates);
    }

    // ===== 選線主入口 =====

    /// <summary>
    /// 確保已有選線（lazy：第一次 rendernyx 請求或 UI 按測速時才探測）。
    /// 單一候選（沒鏡像沒 proxy 的海外直連典型情境）直接選它、零探測延遲。
    /// 快取未過期且候選集合沒變時用持久化結果，不重測。force=true 強制重測全部。
    /// </summary>
    public static async Task<RouteSelection> EnsureSelectedAsync(bool force = false, CancellationToken ct = default)
    {
        var candidates = BuildCandidates();
        string hash = CandidateHash(candidates);
        var mode = CurrentMode();
        string pinnedId = RouteCandidate.SanitizeRouteId(AppSettings.Current.PinnedRouteId);

        if (!force)
        {
            lock (Gate)
            {
                // stage12：部分測速（priority/manual）不標記探測快取新鮮，
                // 但本次執行剛選定的路線在快取時效內直接沿用，不必每次請求重探。
                if (_current != null && _cacheCandidateHash == hash
                    && (IsCacheFreshLocked() || IsSelectionRecentLocked()))
                    return _current;
            }
            // 單候選或手動釘住且路線存在：不需全探測
            if (candidates.Count == 1)
                return SetCurrent(candidates[0], ResultOf(candidates[0].Id), mode,
                    isFallback: false, isPinned: pinnedId == candidates[0].Id, hash);
        }

        await EnsureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 等鎖期間可能已有別人選好
            if (!force)
            {
                lock (Gate)
                {
                    if (_current != null && _cacheCandidateHash == hash
                        && (IsCacheFreshLocked() || IsSelectionRecentLocked()))
                        return _current;
                }
            }
            LoadCacheIfNeeded(hash);

            // 快取/剛測完的結果還新鮮時直接依結果選線，不重測
            // （含手動測速 ProbeAllForUiAsync 後的重新選線、重啟後 store-selected）。
            if (!force)
            {
                var fromCache = TrySelectFromResults(candidates, mode, pinnedId, hash);
                if (fromCache != null) return fromCache;
            }

            // 手動/釘住：只探釘住的那條（給 UI 顯示 ms），探測失敗也照用
            // （select 語義：使用者指定就走那條，失敗由請求層 fallback 官方直連兜底）。
            if (pinnedId.Length > 0 && (mode == RouteSelectMode.Manual || force == false))
            {
                var pinned = candidates.FirstOrDefault(c => c.Id == pinnedId);
                if (pinned != null && mode == RouteSelectMode.Manual)
                {
                    var r = await ProbeOneAsync(pinned, ct).ConfigureAwait(false);
                    StoreResults(new[] { r }, hash, complete: false);
                    return SetCurrent(pinned, r, mode, isFallback: false, isPinned: true, hash);
                }
                if (pinned == null && mode == RouteSelectMode.Manual)
                {
                    // 釘住的路線已不存在（鏡像/proxy 被刪）：誠實兜底，不假裝還在用它
                    var od = OfficialDirectCandidate(candidates);
                    return SetCurrent(od, ResultOf(od.Id), mode, isFallback: true, isPinned: false, hash);
                }
            }

            if (mode == RouteSelectMode.Priority)
            {
                foreach (var candidate in candidates)
                {
                    var r = await ProbeOneAsync(candidate, ct).ConfigureAwait(false);
                    StoreResults(new[] { r }, hash, complete: false);
                    if (r.IsOk)
                        return SetCurrent(candidate, r, mode, isFallback: false,
                            isPinned: candidate.Id == pinnedId, hash);
                }
                var od = OfficialDirectCandidate(candidates);
                return SetCurrent(od, ResultOf(od.Id), mode, isFallback: true, isPinned: false, hash);
            }

            // Auto：全探測 + 吞吐取樣 + tolerance 遲滯
            var results = await ProbeAllAsync(candidates, ct).ConfigureAwait(false);
            // 候選被截斷時屬部分測速，不標記快取新鮮（重啟後會重測）。
            StoreResults(results, hash, complete: results.Count >= candidates.Count);
            var byId = results
                .GroupBy(r => r.RouteId)
                .ToDictionary(g => g.Key, g => g.First());
            var ok = candidates
                .Where(c => byId.TryGetValue(c.Id, out var r) && r.IsOk)
                .OrderBy(c => byId[c.Id].EffectiveCostMs)
                .ThenBy(c => c.PriorityIndex)
                .ToList();
            if (ok.Count == 0)
            {
                var od = OfficialDirectCandidate(candidates);
                return SetCurrent(od, ResultOf(od.Id), mode, isFallback: true, isPinned: false, hash);
            }

            RouteCandidate best = ok[0];
            // 釘住（非 manual 模式下的 fixed）：釘住路線可用就優先用它，
            // 除非它探測失敗才退回自動最佳（UI 顯示釘住狀態）。
            if (pinnedId.Length > 0)
            {
                var pinned = ok.FirstOrDefault(c => c.Id == pinnedId);
                if (pinned != null)
                    return SetCurrent(pinned, byId[pinned.Id], mode, isFallback: false, isPinned: true, hash);
            }

            // tolerance 遲滯：現行路線還可用、且挑戰者沒有快超過門檻就不換，防跳線。
            RouteSelection? previous;
            lock (Gate) { previous = _current; }
            if (previous != null && previous.Route.Id != best.Id)
            {
                var prevCandidate = ok.FirstOrDefault(c => c.Id == previous.Route.Id);
                if (prevCandidate != null)
                {
                    double prevCost = byId[prevCandidate.Id].EffectiveCostMs;
                    double bestCost = byId[best.Id].EffectiveCostMs;
                    double tolerance = Math.Max(AppSettings.Current.RouteToleranceMs, prevCost * 0.10);
                    if (prevCost - bestCost <= tolerance)
                        return SetCurrent(prevCandidate, byId[prevCandidate.Id], mode,
                            isFallback: false, isPinned: false, hash);
                }
            }
            return SetCurrent(best, byId[best.Id], mode, isFallback: false, isPinned: false, hash);
        }
        finally
        {
            EnsureGate.Release();
        }
    }

    /// <summary>
    /// 結果新鮮時依既有探測結果選線（不連網）。結果不完整/過期回 null，
    /// 呼叫端走正式探測。manual 模式不在這裡處理（要探釘住路線顯示最新 ms）。
    /// </summary>
    private static RouteSelection? TrySelectFromResults(
        List<RouteCandidate> candidates, RouteSelectMode mode, string pinnedId, string hash)
    {
        if (mode == RouteSelectMode.Manual) return null;
        Dictionary<string, RouteProbeResult> snapshot;
        lock (Gate)
        {
            if (!IsCacheFreshLocked() || _results.Count == 0) return null;
            snapshot = new Dictionary<string, RouteProbeResult>(_results);
        }
        var ok = candidates
            .Where(c => snapshot.TryGetValue(c.Id, out var r) && r.IsOk)
            .ToList();
        if (ok.Count == 0) return null;
        RouteCandidate chosen;
        bool pinned = false;
        var pinnedCandidate = pinnedId.Length > 0 ? ok.FirstOrDefault(c => c.Id == pinnedId) : null;
        if (pinnedCandidate != null)
        {
            chosen = pinnedCandidate;
            pinned = true;
        }
        else if (mode == RouteSelectMode.Priority)
        {
            chosen = ok.OrderBy(c => c.PriorityIndex).First();
        }
        else
        {
            chosen = ok.OrderBy(c => snapshot[c.Id].EffectiveCostMs)
                .ThenBy(c => c.PriorityIndex).First();
        }
        return SetCurrent(chosen, snapshot[chosen.Id], mode,
            isFallback: false, isPinned: pinned, hash);
    }

    /// <summary>手動測速（UI「立即測速」）：強制重測全部候選並重新選線，回傳每條結果。</summary>
    public static async Task<IReadOnlyList<(RouteCandidate Route, RouteProbeResult Result)>> ProbeAllForUiAsync(
        CancellationToken ct = default)
    {
        var candidates = BuildCandidates();
        string hash = CandidateHash(candidates);
        var results = await ProbeAllAsync(candidates, ct).ConfigureAwait(false);
        StoreResults(results, hash, complete: results.Count >= candidates.Count);
        InvalidateSelection(); // 依剛測完的結果重新選線（TrySelectFromResults，不重測）
        await EnsureSelectedAsync(force: false, ct).ConfigureAwait(false);
        var byId = results
            .GroupBy(r => r.RouteId)
            .ToDictionary(g => g.Key, g => g.First());
        return candidates
            .Select(c => (c, byId.TryGetValue(c.Id, out var r) ? r : new RouteProbeResult { RouteId = c.Id }))
            .ToList();
    }

    /// <summary>單條測速（UI 路線列「測這一條」）。</summary>
    public static async Task<RouteProbeResult> ProbeRouteAsync(string routeId, CancellationToken ct = default)
    {
        var candidates = BuildCandidates();
        var candidate = candidates.FirstOrDefault(c => c.Id == routeId)
            ?? throw new ArgumentException("unknown route: " + routeId);
        var result = await ProbeOneAsync(candidate, ct, sampleThroughput: true).ConfigureAwait(false);
        StoreResults(new[] { result }, CandidateHash(candidates), complete: false);
        return result;
    }

    /// <summary>釘住路線（寫入設定並存檔；manual 模式下即手動選擇）。</summary>
    public static void PinRoute(string routeId)
    {
        AppSettings.Current.PinnedRouteId = RouteCandidate.SanitizeRouteId(routeId);
        AppSettings.Current.Save();
        lock (Gate) { _current = null; }
    }

    public static void UnpinRoute() => PinRoute("");

    /// <summary>設定變更後呼叫：清掉目前選線，下次請求重新選（快取結果保留供遲滯比較）。</summary>
    public static void InvalidateSelection()
    {
        lock (Gate) { _current = null; }
    }

    // ===== 請求端點排序（所有 rendernyx 請求的統一入口） =====

    /// <summary>
    /// 給一個官方 URL，回傳依序嘗試的端點：選定路線第一，其餘可用路線依成本，
    /// 未測者依清單順序，失敗者最後；官方直連保證在清單內（兜底）。
    /// manual 模式只回釘住路線 + 官方直連（尊重手動選擇，不偷換鏡像）。
    /// 非官方 host 的 URL（補丁索引給的第三方 CDN、自訂公告等）不重寫來源，
    /// 只套用選定出口 + 直連兜底。
    /// </summary>
    public static async Task<List<RouteEndpoint>> OrderedEndpointsAsync(
        string officialUrl, CancellationToken ct = default)
    {
        var selection = await EnsureSelectedAsync(false, ct).ConfigureAwait(false);
        var candidates = BuildCandidates();
        bool isOfficialHost = IsOfficialHost(officialUrl);

        if (!isOfficialHost)
        {
            var list = new List<RouteEndpoint>
            {
                new() { Route = selection.Route, Url = officialUrl },
            };
            if (selection.Route.Exit != RouteExitKind.Direct)
            {
                var direct = OfficialDirectCandidate(candidates);
                list.Add(new RouteEndpoint { Route = direct, Url = officialUrl });
            }
            return list;
        }

        List<RouteCandidate> ordered;
        if (selection.Mode == RouteSelectMode.Manual)
        {
            ordered = new List<RouteCandidate> { selection.Route };
            var od = OfficialDirectCandidate(candidates);
            if (od.Id != selection.Route.Id) ordered.Add(od);
        }
        else
        {
            Dictionary<string, RouteProbeResult> snapshot;
            lock (Gate) { snapshot = new Dictionary<string, RouteProbeResult>(_results); }
            ordered = candidates
                .OrderBy(c => c.Id == selection.Route.Id ? 0 : 1)
                .ThenBy(c => snapshot.TryGetValue(c.Id, out var r) && r.IsOk ? 0
                    : snapshot.ContainsKey(c.Id) && snapshot[c.Id].State != RouteProbeState.Untested ? 2 : 1)
                .ThenBy(c => snapshot.TryGetValue(c.Id, out var r) ? r.EffectiveCostMs : double.MaxValue)
                .ThenBy(c => c.PriorityIndex)
                .ToList();
            var od = OfficialDirectCandidate(candidates);
            if (!ordered.Any(c => c.Id == od.Id)) ordered.Add(od);
            // stage12：fallback 總量上限；截斷時官方直連必須留在清單內（最後一席）。
            if (ordered.Count > MaxFallbackEndpoints)
            {
                var capped = ordered.Take(MaxFallbackEndpoints).ToList();
                if (!capped.Any(c => c.IsOfficialDirect))
                    capped[capped.Count - 1] = od;
                ordered = capped;
            }
        }
        return ordered
            .Select(c => new RouteEndpoint { Route = c, Url = c.RewriteUrl(officialUrl) })
            .ToList();
    }

    public static bool IsOfficialHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return DownloadResolver.OfficialHosts.Any(
            h => string.Equals(uri.Host, h, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>目前全部探測結果快照（UI 路線清單/舊 DownloadRace 相容層用）。</summary>
    public static IReadOnlyDictionary<string, RouteProbeResult> ResultsSnapshot()
    {
        lock (Gate) { return new Dictionary<string, RouteProbeResult>(_results); }
    }

    // ===== 成功/失敗回報（連續失敗強制重測） =====

    public static void ReportSuccess(string routeId)
    {
        lock (Gate)
        {
            if (_results.TryGetValue(routeId, out var r))
                r.ConsecutiveFailures = 0;
        }
    }

    /// <summary>
    /// 請求失敗回報。同一路線連續失敗達 MaxFailedTimes 時：
    /// 標記該路線失敗、清掉選線、背景強制重測（不阻塞目前請求的 fallback）。
    /// manual 釘住路線不自動換線（只記錄，UI 誠實顯示失敗狀態）。
    /// </summary>
    public static void ReportFailure(string routeId, Exception? ex = null)
    {
        bool shouldRetest = false;
        lock (Gate)
        {
            if (!_results.TryGetValue(routeId, out var r))
            {
                r = new RouteProbeResult { RouteId = routeId };
                _results[routeId] = r;
            }
            r.ConsecutiveFailures++;
            if (ex != null) r.Error = ex.GetType().Name + ": " + ex.Message;
            if (r.ConsecutiveFailures >= MaxFailedTimes
                && CurrentMode() != RouteSelectMode.Manual
                && _current != null && _current.Route.Id == routeId
                && !_backgroundRetestRunning)
            {
                r.State = RouteProbeState.Failed;
                r.Ms = -1;
                _current = null;
                _backgroundRetestRunning = true;
                shouldRetest = true;
            }
        }
        if (shouldRetest)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    await EnsureSelectedAsync(force: true, cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // 背景重測失敗不吵使用者；下次請求 EnsureSelected 會再試，
                    // 且請求層本身有官方直連兜底。
                }
                finally
                {
                    lock (Gate) { _backgroundRetestRunning = false; }
                }
            });
        }
    }

    // ===== 探測實作 =====

    private static async Task<List<RouteProbeResult>> ProbeAllAsync(
        List<RouteCandidate> candidates, CancellationToken ct)
    {
        var targets = candidates.Take(MaxCandidates).ToList();
        // stage12：截斷時官方直連不可被排掉——它是兜底路線，必須有探測結果可比；
        // 未入選時以它取代最後一席（截斷數照實回報）。
        if (targets.Count < candidates.Count && !targets.Any(c => c.IsOfficialDirect))
        {
            var od = candidates.FirstOrDefault(c => c.IsOfficialDirect);
            if (od != null && targets.Count > 0) targets[targets.Count - 1] = od;
        }
        LastProbeTruncatedCount = Math.Max(0, candidates.Count - targets.Count);
        using var sem = new SemaphoreSlim(ProbeConcurrency, ProbeConcurrency);
        int stagger = 0;
        var tasks = targets.Select(async candidate =>
        {
            int delay = Interlocked.Increment(ref stagger) - 1;
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (delay > 0)
                    await Task.Delay(Math.Min(delay, ProbeConcurrency) * ProbeStaggerMs, ct)
                        .ConfigureAwait(false);
                return await ProbeOneAsync(candidate, ct).ConfigureAwait(false);
            }
            finally
            {
                sem.Release();
            }
        }).ToArray();
        var results = (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();

        // 兩段評分第二段：ms 初篩前段才做吞吐取樣（限大小、限時、走限速）
        if (AppSettings.Current.RouteProbeThroughput)
        {
            var top = results
                .Where(r => r.IsOk)
                .OrderBy(r => r.Ms)
                .Take(ThroughputTopK)
                .ToList();
            foreach (var r in top)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = targets.FirstOrDefault(c => c.Id == r.RouteId);
                if (candidate == null) continue;
                long bps = await SampleThroughputAsync(candidate, ct).ConfigureAwait(false);
                if (bps > 0) r.BytesPerSecond = bps;
            }
        }
        ProbeCompleted?.Invoke(results);
        return results;
    }

    /// <summary>
    /// 探一條路線：manifest 小檔 HEAD 探兩次取第二次（第一次暖機避握手污染）。
    /// HEAD 回 405/501 改 Range GET 0-0；其他 4xx/5xx 視為路線不可用
    /// （鏡像沒同步 manifest 時 404，正是要淘汰的情況）。
    /// </summary>
    private static async Task<RouteProbeResult> ProbeOneAsync(
        RouteCandidate candidate, CancellationToken ct, bool sampleThroughput = false)
    {
        var result = new RouteProbeResult
        {
            RouteId = candidate.Id,
            MeasuredAtUtc = DateTime.UtcNow,
        };
        string probeUrl = candidate.RewriteUrl(DboEndpoints.GameUpdates);
        try
        {
            using var client = RouteHttpClientFactory.Create(
                candidate, TimeSpan.FromMilliseconds(ProbeTimeoutMs), decompression: true);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("DBOZeroUpdater/route-probe");

            // 第一次：暖機（建連/TLS），不計時；但連不上就直接判失敗，不打第二次。
            int firstStatus = await SendProbeOnceAsync(client, probeUrl, ct).ConfigureAwait(false);
            if (firstStatus < 0)
            {
                result.State = RouteProbeState.Failed;
                result.Error = "warmup failed";
                return result;
            }
            if (!IsProbeStatusOk(firstStatus))
            {
                result.State = RouteProbeState.Failed;
                result.Error = "HTTP " + firstStatus;
                return result;
            }

            // 第二次：計時
            var sw = Stopwatch.StartNew();
            int status = await SendProbeOnceAsync(client, probeUrl, ct).ConfigureAwait(false);
            sw.Stop();
            if (status < 0 || !IsProbeStatusOk(status))
            {
                result.State = RouteProbeState.Failed;
                result.Error = status < 0 ? "probe failed" : "HTTP " + status;
                return result;
            }
            result.State = RouteProbeState.Ok;
            result.Ms = (int)Math.Min(sw.ElapsedMilliseconds, int.MaxValue);
            result.ConsecutiveFailures = 0;

            if (sampleThroughput && AppSettings.Current.RouteProbeThroughput)
            {
                long bps = await SampleThroughputAsync(candidate, ct).ConfigureAwait(false);
                if (bps > 0) result.BytesPerSecond = bps;
            }
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            result.State = RouteProbeState.Timeout;
            result.Error = "timeout";
            return result;
        }
        catch (Exception ex)
        {
            result.State = RouteProbeState.Failed;
            result.Error = ex.GetType().Name + ": " + ex.Message;
            return result;
        }
    }

    private static bool IsProbeStatusOk(int status) => status >= 200 && status < 400;

    /// <summary>送一次探測請求，回 HTTP 狀態碼；網路層失敗回 -1。HEAD 不支援時改 Range GET。</summary>
    private static async Task<int> SendProbeOnceAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(ProbeTimeoutMs);
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await client.SendAsync(
                head, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            int status = (int)resp.StatusCode;
            if (status != 405 && status != 501) return status;
        }
        catch (HttpRequestException)
        {
            // HEAD 被拒/連線問題：落到 Range GET 再確認一次
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(0, 0);
        using var resp2 = await client.SendAsync(
            req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        return (int)resp2.StatusCode;
    }

    /// <summary>
    /// 吞吐取樣：Range 讀完整客戶端 zip 前段上限 256 KiB 計速率。
    /// 伺服器忽略 Range 回 200 時也只讀上限就停（不抓整包）。
    /// 讀取走 DownloadThrottle 全域限速（不繞過使用者設定；限速時各路線
    /// 同等受限，排名仍可比，UI 應註明限速中取樣僅供參考）。
    /// 失敗回 0（不淘汰路線，ms 排名仍有效）。
    /// </summary>
    private static async Task<long> SampleThroughputAsync(RouteCandidate candidate, CancellationToken ct)
    {
        string url = candidate.RewriteUrl(DboEndpoints.FullClient);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(ThroughputTimeoutMs);
            using var client = RouteHttpClientFactory.Create(
                candidate, TimeSpan.FromMilliseconds(ThroughputTimeoutMs));
            client.DefaultRequestHeaders.UserAgent.ParseAdd("DBOZeroUpdater/route-probe");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, ThroughputSampleBytes - 1);
            var sw = Stopwatch.StartNew();
            using var resp = await client.SendAsync(
                req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.PartialContent && resp.StatusCode != HttpStatusCode.OK)
                return 0;
            await using var src = await resp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            var buf = new byte[32768];
            long done = 0;
            int n;
            while (done < ThroughputSampleBytes
                && (n = await src.ReadAsync(buf, 0, (int)Math.Min(buf.Length, ThroughputSampleBytes - done), linked.Token)
                    .ConfigureAwait(false)) > 0)
            {
                done += n;
                if (done < ThroughputSampleBytes)
                    await DownloadThrottle.Shared.WaitAsync(n, linked.Token).ConfigureAwait(false);
            }
            sw.Stop();
            if (done <= 0 || sw.ElapsedMilliseconds <= 0) return 0;
            return done * 1000L / sw.ElapsedMilliseconds;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return 0;
        }
    }

    // ===== 結果儲存/持久化（含時效） =====

    private static RouteProbeResult? ResultOf(string routeId)
    {
        lock (Gate)
        {
            return _results.TryGetValue(routeId, out var r) ? r : null;
        }
    }

    private static bool IsCacheFreshLocked()
    {
        int minutes = AppSettings.Current.RouteCacheMinutes;
        if (minutes <= 0) minutes = 30;
        return _cacheSavedAtUtc != DateTime.MinValue
            && DateTime.UtcNow - _cacheSavedAtUtc < TimeSpan.FromMinutes(minutes);
    }

    /// <summary>本次執行選定的路線是否還在快取時效內（呼叫端須持有 Gate）。
    /// 與 IsCacheFreshLocked 分開：部分測速不讓探測快取變新鮮，
    /// 但已選定路線不必因每次請求而重探。</summary>
    private static bool IsSelectionRecentLocked()
    {
        if (_current == null) return false;
        int minutes = AppSettings.Current.RouteCacheMinutes;
        if (minutes <= 0) minutes = 30;
        return DateTime.UtcNow - _current.SelectedAtUtc < TimeSpan.FromMinutes(minutes);
    }

    private static RouteSelection SetCurrent(
        RouteCandidate route, RouteProbeResult? result, RouteSelectMode mode,
        bool isFallback, bool isPinned, string candidateHash)
    {
        var selection = new RouteSelection
        {
            Route = route,
            Result = result,
            Mode = mode,
            IsFallbackOfficialDirect = isFallback,
            IsPinned = isPinned,
            SelectedAtUtc = DateTime.UtcNow,
        };
        bool changed;
        lock (Gate)
        {
            changed = _current == null || _current.Route.Id != route.Id
                || _current.IsFallbackOfficialDirect != isFallback;
            _current = selection;
            _cacheCandidateHash = candidateHash;
        }
        SaveCache(candidateHash, route.Id);
        if (changed) SelectionChanged?.Invoke(selection);
        return selection;
    }

    private static void StoreResults(
        IEnumerable<RouteProbeResult> results, string candidateHash, bool complete)
    {
        lock (Gate)
        {
            foreach (var r in results)
            {
                r.RouteId = RouteCandidate.SanitizeRouteId(r.RouteId);
                if (_results.TryGetValue(r.RouteId, out var old) && r.IsOk)
                    r.ConsecutiveFailures = 0;
                else if (old != null && !r.IsOk)
                    r.ConsecutiveFailures = old.ConsecutiveFailures + 1;
                _results[r.RouteId] = r;
            }
            _cacheCandidateHash = candidateHash;
            // stage12：只有完整測速才標記快取新鮮；部分測速（priority/manual/
            // 單條/截斷）保留舊時間戳，重啟後不誤用不完整結果選線。
            if (complete) _cacheSavedAtUtc = DateTime.UtcNow;
        }
    }

    private sealed class RouteCacheFile
    {
        public DateTime SavedAtUtc { get; set; }
        public string CandidateHash { get; set; } = "";
        public string SelectedRouteId { get; set; } = "";
        public List<RouteProbeResult> Results { get; set; } = new();
    }

    private static string CacheFilePath => Path.Combine(PortableMode.DataDir, "route-cache.json");

    private static void LoadCacheIfNeeded(string candidateHash)
    {
        lock (Gate)
        {
            if (_cacheLoaded && _cacheCandidateHash == candidateHash) return;
            _cacheLoaded = true;
        }
        try
        {
            if (!File.Exists(CacheFilePath)) return;
            var cache = JsonSerializer.Deserialize<RouteCacheFile>(File.ReadAllText(CacheFilePath));
            if (cache == null || cache.CandidateHash != candidateHash) return;
            lock (Gate)
            {
                // 記憶體已有較新結果時不覆蓋
                if (_cacheSavedAtUtc > cache.SavedAtUtc) return;
                _results = cache.Results
                    .GroupBy(r => RouteCandidate.SanitizeRouteId(r.RouteId))
                    .ToDictionary(g => g.Key, g =>
                    {
                        var r = g.First();
                        r.RouteId = g.Key;
                        return r;
                    });
                _cacheSavedAtUtc = cache.SavedAtUtc;
                _cacheCandidateHash = candidateHash;
            }
        }
        catch
        {
            // 快取壞掉就當沒快取，下次探測重建
        }
    }

    private static void SaveCache(string candidateHash, string selectedRouteId)
    {
        try
        {
            RouteCacheFile cache;
            lock (Gate)
            {
                cache = new RouteCacheFile
                {
                    // stage12：部分測速時 _cacheSavedAtUtc 可能是 MinValue/舊值，
                    // 照實寫入，不可冒充剛完整測速（LoadCache 後 IsCacheFresh 會判過期）。
                    SavedAtUtc = _cacheSavedAtUtc,
                    CandidateHash = candidateHash,
                    SelectedRouteId = RouteCandidate.SanitizeRouteId(selectedRouteId),
                    Results = _results.Values
                        .GroupBy(r => RouteCandidate.SanitizeRouteId(r.RouteId))
                        .Select(g => g.First())
                        .ToList(),
                };
            }
            Directory.CreateDirectory(PortableMode.DataDir);
            string tmp = CacheFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cache));
            File.Move(tmp, CacheFilePath, overwrite: true);
        }
        catch
        {
            // 持久化失敗不影響選線本身
        }
    }
}
