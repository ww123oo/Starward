using System.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// DBOZero 後台端點（已逆向實測，2026-10-29 校正）。
/// 官方啟動器 v2.3.11 實測其更新邏輯位於 LauncherUpdate.cpp，硬編碼使用 RenderNyx API：
///   https://www.rendernyx.com/launcher/dbozero/...
/// 舊路徑 dbozero.com/WebView2/ 已廢棄且版本資訊過時（latest.json 卡在 2.2.3、game_updates 漏 4.1.17+），
/// 故全部改指向官方現用端點，才抓得到原版啟動器與遊戲的最新版本。
/// </summary>
public static class DboEndpoints
{
    public const string Base = "https://www.rendernyx.com/launcher/dbozero/";
    public const string LauncherLatest = Base + "latest.json";
    public const string GameUpdates = Base + "updates/game_updates.json";
    public const string News = Base + "news.json";
    /// <summary>官方新版公告端點（Discord #announcements 鏡像，含 author，比 news.json 更新鮮）。</summary>
    public const string Announcements = Base + "api/announcements.php";
    public const string PatchBase = Base + "patches/";
    public const string FullClient = Base + "downloads/DBOZero.zip";
}

public class LauncherUpdateInfo
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("checksum")] public string Checksum { get; set; } = "";
    [JsonPropertyName("changelog")] public string Changelog { get; set; } = "";
}

public class GamePatchInfo
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("checksum")] public string Checksum { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    // 伺服器端 changelog/whatsNew 是陣列（也可能有些版本是字串），用 JsonElement 避免型別不符直接拋異常
    [JsonPropertyName("changelog")] public System.Text.Json.JsonElement Changelog { get; set; }
    [JsonPropertyName("whatsNew")] public System.Text.Json.JsonElement WhatsNew { get; set; }
    [JsonPropertyName("size")] public string Size { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "update";

    /// <summary>補丁說明（陣列轉單行；空陣列/無欄位回空字串）。</summary>
    public string Notes
    {
        get
        {
            var el = WhatsNew.ValueKind == System.Text.Json.JsonValueKind.Array && WhatsNew.GetArrayLength() > 0
                ? WhatsNew
                : Changelog;
            if (el.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    {
                        if (sb.Length > 0) sb.Append("；");
                        sb.Append(s);
                    }
                }
                return sb.ToString();
            }
            if (el.ValueKind == System.Text.Json.JsonValueKind.String && el.GetString() is { Length: > 0 } str)
                return str;
            return Summary;
        }
    }
}

public class GameUpdatesIndex
{
    [JsonPropertyName("app")] public string App { get; set; } = "";
    [JsonPropertyName("channel")] public string Channel { get; set; } = "";
    [JsonPropertyName("minimumLauncher")] public string MinimumLauncher { get; set; } = "";
    [JsonPropertyName("versions")] public List<GamePatchInfo> Versions { get; set; } = new();
}

public class NewsItem
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("date")] public string Date { get; set; } = "";
    [JsonPropertyName("body")] public string Body { get; set; } = "";
    [JsonPropertyName("content")] public string Content { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
}

/// <summary>
/// 後台讀取：啟動器版本、遊戲補丁清單、新聞。
/// </summary>
public static class UpdateService
{
    // stage10（子任務 B）：不再持有靜態 HttpClient。所有 rendernyx 請求
    // （latest/索引/公告/news/DownloadBytes）都經 RouteOptimizationService
    // .OrderedEndpointsAsync 走選定加速路線（來源×出口），失敗依序 fallback
    // 到其他路線、官方直連兜底；每次請求新建 client，改設定/換線對新請求立即生效。

    /// <summary>啟動器自身快取（公告、更新索引）。「清除快取」會清掉，下次需要時重新下載。</summary>
    public static string CacheDir => Path.Combine(PortableMode.DataDir, "cache");

    private static void SaveCache(string name, string json)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllText(Path.Combine(CacheDir, name), json);
        }
        catch { }
    }

    private static string? LoadCache(string name)
    {
        try
        {
            string p = Path.Combine(CacheDir, name);
            return File.Exists(p) ? File.ReadAllText(p) : null;
        }
        catch { return null; }
    }

    /// <summary>遮罩 URL userinfo（scheme://user:pass@host → scheme://***@host），proxy 帳密不進日誌。</summary>
    private static string MaskUrlCredentials(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"(://)[^/@\s]+@", "$1***@");

    /// <summary>診斷日誌（%TEMP%\dbz_update_err.txt），更新失敗時記錄真實原因。
    /// 寫入前遮罩 URL 帳密；超過 256 KiB 輪替為 .1（只留一份），避免無上限增長。</summary>
    private static void LogError(string where, Exception ex)
    {
        try
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dbz_update_err.txt");
            try
            {
                if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 256 * 1024)
                    System.IO.File.Move(path, path + ".1", overwrite: true);
            }
            catch { }
            System.IO.File.AppendAllText(path,
                MaskUrlCredentials($"[{DateTime.Now:HH:mm:ss}] {where}: {ex.GetType().Name}: {ex.Message}\r\n{ex}\r\n"));
        }
        catch { }
    }

    internal static bool IsHttpsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        string.Equals(u.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 沿加速路線依序嘗試請求：選定路線試 2 次（間隔 600ms，沿用舊抖動重試語義），
    /// 其餘路線各試 1 次，官方直連永遠在清單內兜底。成功/失敗回報給選線服務
    /// （連續失敗達門檻會背景重測）。使用者取消直接往上拋，不當成路線失敗。
    /// </summary>
    /// <param name="officialOnly">信任錨（game_updates.json / latest.json）專用：
    /// 只走官方來源（可經 proxy 出口，TLS 仍直達官方），鏡像重寫絕不套用到索引；
    /// 鏡像只供 payload。payload 亦限 https 端點。</param>
    private static async Task<T> WithRouteFallback<T>(
        string officialUrl, Func<HttpClient, string, CancellationToken, Task<T>> fn, CancellationToken ct,
        bool officialOnly = false)
    {
        if (!IsHttpsUrl(officialUrl))
            throw new InvalidOperationException("refusing non-https URL: " + MaskUrlCredentials(officialUrl ?? ""));
        var endpoints = (await RouteOptimizationService.OrderedEndpointsAsync(officialUrl, ct)
            .ConfigureAwait(false))
            .Where(e => IsHttpsUrl(e.Url) && (!officialOnly || e.Route.IsOfficialSource))
            .ToList();
        if (endpoints.Count == 0)
            throw new InvalidOperationException("no https " + (officialOnly ? "official " : "") + "endpoint for: " + officialUrl);
        Exception? last = null;
        for (int i = 0; i < endpoints.Count; i++)
        {
            var endpoint = endpoints[i];
            int attempts = i == 0 ? 2 : 1;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    using var http = RouteHttpClientFactory.Create(
                        endpoint.Route, TimeSpan.FromSeconds(15), decompression: true);
                    T result = await fn(http, endpoint.Url, ct).ConfigureAwait(false);
                    RouteOptimizationService.ReportSuccess(endpoint.Route.Id);
                    return result;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                    RouteOptimizationService.ReportFailure(endpoint.Route.Id, ex);
                    if (attempt + 1 < attempts)
                        await Task.Delay(600, ct).ConfigureAwait(false);
                }
            }
        }
        throw last ?? new Exception("request failed: " + officialUrl);
    }

    public static async Task<LauncherUpdateInfo?> FetchLauncherLatest(CancellationToken ct = default)
    {
        try
        {
            return await WithRouteFallback(DboEndpoints.LauncherLatest, async (http, url, token) =>
            {
                var json = await http.GetStringAsync(url, token).ConfigureAwait(false);
                return JsonSerializer.Deserialize<LauncherUpdateInfo>(json);
            }, ct, officialOnly: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogError("LauncherLatest " + DboEndpoints.LauncherLatest, ex);
            return null;
        }
    }

    public static async Task<GameUpdatesIndex?> FetchGameIndex(CancellationToken ct = default)
    {
        try
        {
            var idx = await WithRouteFallback(DboEndpoints.GameUpdates, async (http, url, token) =>
            {
                var json = await http.GetStringAsync(url, token).ConfigureAwait(false);
                SaveCache("game_updates.json", json);
                return JsonSerializer.Deserialize<GameUpdatesIndex>(json) ?? new GameUpdatesIndex();
            }, ct, officialOnly: true).ConfigureAwait(false);
            return idx;
        }
        catch (Exception ex)
        {
            LogError("GameIndex " + DboEndpoints.GameUpdates, ex);
            // 斷網時用上次存下的索引（清除快取後就沒了，符合「需要時重新下載」）
            string? cached = LoadCache("game_updates.json");
            if (!string.IsNullOrWhiteSpace(cached))
            {
                try { return JsonSerializer.Deserialize<GameUpdatesIndex>(cached); } catch { }
            }
            return null;
        }
    }

    /// <summary>
    /// 抓伺服器公告：優先新版 api/announcements.php（items 陣列），失敗或空時 fallback 舊 news.json（.news 陣列）。
    /// 兩者皆失敗回空清單（UI 隱藏公告卡，不吵使用者）。
    /// </summary>
    public static async Task<List<NewsItem>> FetchNews(CancellationToken ct = default)
    {
        var fromApi = await TryFetchAnnouncements(ct).ConfigureAwait(false);
        if (fromApi.Count > 0) return fromApi;

        try
        {
            return await WithRouteFallback(DboEndpoints.News, async (http, url, token) =>
            {
                var json = await http.GetStringAsync(url, token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                List<NewsItem> list;
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("news", out var newsArr)
                    && newsArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    list = newsArr.Deserialize<List<NewsItem>>() ?? new List<NewsItem>();
                else
                    list = doc.RootElement.Deserialize<List<NewsItem>>() ?? new List<NewsItem>();
                if (list.Count > 0) SaveCache("news.json", JsonSerializer.Serialize(list));
                return list;
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            return LoadCachedNews();
        }
    }

    /// <summary>公告快取：斷網時顯示上次抓到的內容；清除快取後會重新下載。</summary>
    private static List<NewsItem> LoadCachedNews()
    {
        foreach (var name in new[] { "announcements.json", "news.json" })
        {
            string? json = LoadCache(name);
            if (string.IsNullOrWhiteSpace(json)) continue;
            try
            {
                var list = JsonSerializer.Deserialize<List<NewsItem>>(json);
                if (list != null && list.Count > 0) return list;
            }
            catch { }
        }
        return new List<NewsItem>();
    }

    /// <summary>新版公告端點：{"updatedAt","stale","items":[{id,date,author,title,body}]}。</summary>
    private static async Task<List<NewsItem>> TryFetchAnnouncements(CancellationToken ct)
    {
        try
        {
            return await WithRouteFallback(DboEndpoints.Announcements, async (http, url, token) =>
            {
                var json = await http.GetStringAsync(url, token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("items", out var items)
                    && items.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var list = items.Deserialize<List<NewsItem>>() ?? new List<NewsItem>();
                    if (list.Count > 0) SaveCache("announcements.json", JsonSerializer.Serialize(list));
                    return list;
                }
                return new List<NewsItem>();
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            return new List<NewsItem>();
        }
    }

    /// <summary>下載檔案位元組（原版更新包/補丁等）。
    /// stage8 改串流讀取並接全域限速（原 GetByteArrayAsync 整包讀、無法限速）；
    /// 非成功狀態碼仍拋 HttpRequestException，語義與原寫法相同。
    /// 注意：仍整包進記憶體，大檔請走 GameUpdateService 的串流寫檔路徑。</summary>
    public static async Task<byte[]> DownloadBytesAsync(string url, CancellationToken ct = default)
    {
        // payload 限 https（WithRouteFallback 會再驗一次端點）；http 直接拒絕，不下載未加密內容。
        if (!IsHttpsUrl(url))
            throw new InvalidOperationException("refusing non-https download URL: " + MaskUrlCredentials(url ?? ""));
        // stage10：官方 URL 走加速路線依序 fallback；非官方 URL 只套選定出口+直連兜底。
        // 限速語義不變（DownloadThrottle 全域合計）。
        return await WithRouteFallback(url, async (http, endpointUrl, token) =>
        {
            using var resp = await http.GetAsync(endpointUrl, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf, 0, buf.Length, token).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, n);
                done += n;
                if (total <= 0 || done < total)
                    await DownloadThrottle.Shared.WaitAsync(n, token).ConfigureAwait(false);
            }
            return ms.ToArray();
        }, ct).ConfigureAwait(false);
    }

    /// <summary>找本地版本在清單中的位置（從後往前）。找不到回 -1。</summary>
    public static int FindVersionIndex(GameUpdatesIndex index, string localVersion)
    {
        if (string.IsNullOrEmpty(localVersion)) return -1;
        for (int i = index.Versions.Count - 1; i >= 0; i--)
        {
            if (string.Equals(index.Versions[i].Version, localVersion, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>需要下載的補丁：版本高於本地版本的所有補丁（版本字串比較，本地比 index 最新還新時回空）。</summary>
    /// <summary>把索引裡的 size 字串（"1366mb" / "4.1gb" / "600kb"）換算成 MB；無法解析回 0。</summary>
    public static double ParseSizeMb(string size)
    {
        if (string.IsNullOrWhiteSpace(size)) return 0;
        var m = System.Text.RegularExpressions.Regex.Match(size.Trim().ToLowerInvariant(), @"([\d.]+)\s*([a-z]*)");
        if (!m.Success) return 0;
        double n = double.TryParse(m.Groups[1].Value, out var d) ? d : 0;
        return m.Groups[2].Value switch
        {
            "gb" or "g" => n * 1024,
            "kb" or "k" => n / 1024,
            "b" => n / 1048576,
            _ => n,
        };
    }

    public static List<GamePatchInfo> PatchesAfter(GameUpdatesIndex index, string localVersion)
    {
        var result = new List<GamePatchInfo>();
        if (string.IsNullOrEmpty(localVersion)) return result;
        if (!Version.TryParse(localVersion, out var lv)) return result;
        foreach (var v in index.Versions)
        {
            if (Version.TryParse(v.Version, out var vv) && vv > lv)
                result.Add(v);
        }
        return result;
    }

}

    /// <summary>
    /// 下載來源解析：把官方下載位址依設定重寫到各個鏡像基址，
    /// 產生「多鏡像（按延遲排序）優先、官方永遠兜底」的候選陣列。
    /// </summary>
    public static class DownloadResolver
    {
        /// <summary>官方下載域名（用於鏡像重寫辨識）。含 rendernyx（官方現用端點）與舊 dbozero 域。</summary>
        public static readonly string[] OfficialHosts = { "www.rendernyx.com", "rendernyx.com", "www.dbozero.com", "dbozero.com" };

        /// <summary>使用者設定的全部鏡像基址：DownloadMirrors 每行一個，另相容舊的 DownloadSource（mirror 模式）。</summary>
        public static List<string> MirrorBases()
        {
            var list = new List<string>();
            var s = AppSettings.Current;

            foreach (var raw in (s.DownloadMirrors ?? "").Split('\n'))
            {
                var b = raw.Trim().TrimEnd('/');
                if (b.Length == 0) continue;
                // 鏡像 payload 限 https：http 鏡像整條忽略（不重寫、不探測、不下載）。
                if (!UpdateService.IsHttpsUrl(b)) continue;
                if (!list.Contains(b, StringComparer.OrdinalIgnoreCase)) list.Add(b);
            }

            if (string.Equals(s.DownloadSourceMode, "mirror", StringComparison.OrdinalIgnoreCase))
            {
                var b = (s.DownloadSource ?? "").Trim().TrimEnd('/');
                if (b.Length > 0 && UpdateService.IsHttpsUrl(b) &&
                    !list.Contains(b, StringComparer.OrdinalIgnoreCase))
                    list.Add(b);
            }
            return list;
        }

        /// <summary>要探測的線路基址（鏡像 + 官方），給設定頁測速與更新前預熱用。</summary>
        public static string[] ProbeUrls()
        {
            var list = MirrorBases();
            list.Add(DboEndpoints.Base);
            return list.ToArray();
        }

        /// <summary>候選下載位址：每個鏡像的重寫版（未排序）+ 官方原址（最後）。</summary>
        public static string[] Candidates(string officialUrl)
        {
            var result = new List<string>();
            foreach (var b in MirrorBases())
            {
                var rewritten = Rewrite(officialUrl, b);
                if (rewritten != officialUrl && !result.Contains(rewritten, StringComparer.OrdinalIgnoreCase))
                    result.Add(rewritten);
            }
            result.Add(officialUrl);   // 官方永遠兜底
            return result.ToArray();
        }

        /// <summary>
        /// 同步相容入口（stage10 起新程式碼請用
        /// RouteOptimizationService.OrderedEndpointsAsync，含出口選擇與實測排序）。
        /// 這裡只回來源候選 URL（鏡像依清單順序、官方最後），不含 proxy 出口資訊，
        /// 保留給尚未改造的呼叫端；排序不再依賴舊 DownloadRace 快取。
        /// </summary>
        public static string[] Resolve(string officialUrl) => Candidates(officialUrl);

        /// <summary>
        /// 把官方 URL 的 host 替換為鏡像基址的 host（保留原路徑/查詢）。非官方域或基址無效則原樣回傳。
        /// 例：official=https://www.dbozero.com/WebUpdate/v1.zip, mirror=https://m.example.com/dbo
        ///   → https://m.example.com/dbo/WebUpdate/v1.zip
        /// </summary>
        public static string Rewrite(string officialUrl, string mirrorBase)
        {
            if (string.IsNullOrWhiteSpace(mirrorBase)) return officialUrl;
            if (!Uri.TryCreate(mirrorBase.Trim(), UriKind.Absolute, out var m)) return officialUrl;
            if (!Uri.TryCreate(officialUrl, UriKind.Absolute, out var o)) return officialUrl;
            bool official = false;
            foreach (var h in OfficialHosts)
                if (string.Equals(o.Host, h, StringComparison.OrdinalIgnoreCase)) { official = true; break; }
            if (!official) return officialUrl;
            // 鏡像限 https；http 鏡像不重寫（回官方原址），不讓 payload 走未加密線路。
            if (!string.Equals(m.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return officialUrl;
            var mirrorPath = (m.AbsolutePath ?? "/").TrimEnd('/');
            var officialPath = o.AbsolutePath; // 以 / 開頭
            // Authority 含非預設 port（Host 會把 :8443 之類的 port 丟掉）。
            var combined = m.Scheme + "://" + m.Authority + mirrorPath + officialPath;
            if (!string.IsNullOrEmpty(o.Query)) combined += o.Query;
            return combined;
        }
    }

