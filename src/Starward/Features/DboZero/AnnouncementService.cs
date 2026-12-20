using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 第九階段：公告橫幅欄的資料來源。
///
/// 調查結論（2026-12-18，依 stage3 服務層原始碼）：官方公告來源「已經存在且已逆向實測」，
/// 不需要爬 dbozero.com 網頁：
///   - DboEndpoints.Announcements = https://www.rendernyx.com/launcher/dbozero/api/announcements.php
///     （Discord #announcements 鏡像，{"updatedAt","stale","items":[{id,date,author,title,body}]}）
///   - fallback DboEndpoints.News = .../news.json（{"news":[{title,date,body,content,author}]}）
///   - UpdateService.FetchNews() 已封裝兩者 + 本機快取（斷網顯示上次內容），回傳 List&lt;NewsItem&gt;。
///   - 舊 dbozero.com/WebView2/ 路徑已廢棄且過時（UpdateService.cs 檔頭註解），不要再用。
/// 缺口只有兩個：NewsItem 沒有 imageUrl/link 欄位、主畫面（stage7 MainView）還沒接 FetchNews 顯示。
///
/// 因此本服務：
///   1. 預設走官方 FetchNews()，取最新一則，清洗 Discord markdown 後給橫幅顯示；
///      link 從內文第一個 http(s) 連結擷取，imageUrl 為空（橫幅自動隱藏圖片區）。
///   2. 若設定了 AppSettings.AnnouncementUrl（自訂遠端公告 JSON，網址可在設定頁改），
///      優先抓它，格式：陣列 / {"items":[...]} / 單一物件，欄位
///      title、body|content、date、author、imageUrl|image、link|url。
///      自訂來源逾時/失敗/格式不符時靜默 fallback 官方公告；官方也沒有就回 null，UI 隱藏橫幅。
///   3. AppSettings.ShowAnnouncementBanner = false 時直接回 null（不連網）。
///
/// 任何失敗都不拋例外、不吵使用者：回 null = 隱藏橫幅。
/// </summary>
public static class AnnouncementService
{
    public sealed class Banner
    {
        public string Title { get; set; } = "";
        /// <summary>橫幅顯示用內文（已清洗、截斷約 180 字）。</summary>
        public string BodyText { get; set; } = "";
        /// <summary>完整內文（已清洗，給「查看」彈窗用，上限 4000 字）。</summary>
        public string FullBody { get; set; } = "";
        public string Date { get; set; } = "";
        public string Author { get; set; } = "";
        /// <summary>橫幅圖（官方公告無此欄位，為空字串；自訂 JSON 才有）。</summary>
        public string ImageUrl { get; set; } = "";
        /// <summary>點擊連結（自訂 JSON 的 link，或官方內文擷取的第一個連結；可能為空）。</summary>
        public string LinkUrl { get; set; } = "";
        /// <summary>"official"（rendernyx 公告端點）或 "custom"（自訂 JSON）。</summary>
        public string Source { get; set; } = "official";
    }

    /// <summary>stage12：自訂公告回應大小上限（1 MiB），超限中止不解析，
    /// 避免惡意/誤設端點回傳巨量內容吃記憶體。公告 JSON 正常遠小於此。</summary>
    private const int MaxCustomResponseBytes = 1024 * 1024;

    private static readonly TimeSpan CustomTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan OfficialTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private static readonly object Gate = new();
    private static Banner? _cache;
    private static DateTime _cacheAt = DateTime.MinValue;
    private static bool _cacheValid;

    /// <summary>
    /// 取最新一則公告。回 null = 無公告/已關閉/全部來源失敗，UI 應隱藏橫幅。
    /// 結果快取 5 分鐘（含 null，避免切頁反覆連網）；force=true 略過快取（例如手動重新檢查時）。
    /// </summary>
    public static async Task<Banner?> FetchLatestAsync(bool force = false, CancellationToken ct = default)
    {
        try
        {
            if (!AppSettings.Current.ShowAnnouncementBanner)
                return null;

            if (!force)
            {
                lock (Gate)
                {
                    if (_cacheValid && DateTime.UtcNow - _cacheAt < CacheTtl)
                        return _cache;
                }
            }

            Banner? banner = null;

            string customUrl = (AppSettings.Current.AnnouncementUrl ?? "").Trim();
            if (IsHttpUrl(customUrl))
                banner = await TryFetchCustomAsync(customUrl, ct).ConfigureAwait(false);

            banner ??= await TryFetchOfficialAsync(ct).ConfigureAwait(false);

            // stage12：使用者取消（切頁/關閉）不把 null 快取 5 分鐘，
            // 否則取消一次後公告整段時間都不再出現。
            if (ct.IsCancellationRequested)
                return null;

            lock (Gate)
            {
                _cache = banner;
                _cacheAt = DateTime.UtcNow;
                _cacheValid = true;
            }
            return banner;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null; // 取消不快取
        }
        catch
        {
            return null; // 公告永遠不該讓主畫面出錯
        }
    }

    /// <summary>清除記憶體快取（設定改了公告網址/開關後呼叫，下次 Fetch 重新抓）。</summary>
    public static void InvalidateCache()
    {
        lock (Gate)
        {
            _cache = null;
            _cacheValid = false;
            _cacheAt = DateTime.MinValue;
        }
    }

    // ===== 官方公告（既有端點） =====

    private static async Task<Banner?> TryFetchOfficialAsync(CancellationToken ct)
    {
        try
        {
            // FetchNews 內部已有重試（3 次）+ 快取 fallback；這裡再加總逾時上限，
            // 避免公告拖慢主畫面。逾時被取消時 FetchNews 可能改回快取內容，屬可接受行為
            // （橫幅會顯示日期，使用者看得出新舊）。
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(OfficialTimeout);
            List<NewsItem> items = await UpdateService.FetchNews(linked.Token).ConfigureAwait(false);

            foreach (var item in items)
            {
                string rawBody = !string.IsNullOrWhiteSpace(item.Body) ? item.Body : item.Content;
                if (string.IsNullOrWhiteSpace(item.Title) && string.IsNullOrWhiteSpace(rawBody))
                    continue;
                return MakeBanner(item.Title, rawBody, item.Date, item.Author, "", "", "official");
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    // ===== 自訂遠端公告 JSON =====

    private static async Task<Banner?> TryFetchCustomAsync(string url, CancellationToken ct)
    {
        try
        {
            // stage10：自訂公告也走選定出口（proxy）；來源不重寫（非官方 host）。
            using var client = RouteHttpClientFactory.CreateForCurrentExit(CustomTimeout, decompression: true);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("DBOZeroUpdater/announcement");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(CustomTimeout);
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is long len && len > MaxCustomResponseBytes)
                return null;
            await using var src = await resp.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            int n;
            while ((n = await src.ReadAsync(buf, 0, buf.Length, linked.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > MaxCustomResponseBytes) return null;
                ms.Write(buf, 0, n);
            }
            string json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            return ParseCustomJson(json);
        }
        catch
        {
            return null; // 逾時/失敗靜默，交給官方 fallback
        }
    }

    /// <summary>
    /// 解析自訂公告 JSON：接受陣列、{"items":[...]}、{"news":[...]} 或單一物件。
    /// 每則欄位：title、body|content、date、author、imageUrl|image、link|url（皆為字串）。
    /// 取第一則 title 或 body 非空者；link/imageUrl 只接受 http/https，否則丟棄該欄位。
    /// </summary>
    public static Banner? ParseCustomJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            JsonElement? first = null;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object) { first = el; break; }
                }
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if ((root.TryGetProperty("items", out var items) || root.TryGetProperty("news", out items))
                    && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in items.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.Object) { first = el; break; }
                    }
                }
                else
                {
                    first = root;
                }
            }
            if (first is not { } obj) return null;

            string title = GetString(obj, "title");
            string body = GetString(obj, "body");
            if (string.IsNullOrWhiteSpace(body)) body = GetString(obj, "content");
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body)) return null;

            string image = GetString(obj, "imageUrl");
            if (string.IsNullOrWhiteSpace(image)) image = GetString(obj, "image");
            string link = GetString(obj, "link");
            if (string.IsNullOrWhiteSpace(link)) link = GetString(obj, "url");

            return MakeBanner(
                title, body,
                GetString(obj, "date"), GetString(obj, "author"),
                IsHttpUrl(image) ? image.Trim() : "",
                IsHttpUrl(link) ? link.Trim() : "",
                "custom");
        }
        catch
        {
            return null;
        }
    }

    private static string GetString(JsonElement obj, string name)
    {
        return obj.ValueKind == JsonValueKind.Object
               && obj.TryGetProperty(name, out var v)
               && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
    }

    private static bool IsHttpUrl(string? s)
    {
        return !string.IsNullOrWhiteSpace(s)
               && Uri.TryCreate(s.Trim(), UriKind.Absolute, out var u)
               && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
    }

    // ===== 文字清洗 =====

    private static Banner MakeBanner(string title, string rawBody, string date, string author,
        string imageUrl, string linkUrl, string source)
    {
        string full = CleanText(rawBody ?? "", 4000);
        string cleanTitle = CleanText(title ?? "", 120);
        if (string.IsNullOrWhiteSpace(cleanTitle))
        {
            // 官方公告偶爾只有 body：拿第一行當標題
            string firstLine = full.Split('\n')[0].Trim();
            cleanTitle = Truncate(firstLine, 60);
        }
        if (string.IsNullOrWhiteSpace(linkUrl))
            linkUrl = ExtractFirstLink(rawBody ?? "");

        return new Banner
        {
            Title = cleanTitle,
            BodyText = Truncate(full.Replace("\n", " "), 180),
            FullBody = full,
            Date = (date ?? "").Trim(),
            Author = (author ?? "").Trim(),
            ImageUrl = imageUrl ?? "",
            LinkUrl = linkUrl ?? "",
            Source = source,
        };
    }

    /// <summary>
    /// 清洗 Discord markdown：[文字](連結) 只留文字、去掉 ** __ ` ~~ 與標題 #、&gt; 引言符，
    /// 連續空白壓成一個（保留換行給彈窗）。不做 HTML 解析，公告內文一律當純文字顯示。
    /// </summary>
    public static string CleanText(string raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Replace("\r\n", "\n").Replace("\r", "\n");
        s = Regex.Replace(s, @"\[([^\]]+)\]\((https?://[^)\s]+)\)", "$1");
        s = Regex.Replace(s, @"(\*\*|__|~~|`+)", "");
        s = Regex.Replace(s, @"(?m)^\s{0,3}#{1,6}\s*", "");
        s = Regex.Replace(s, @"(?m)^\s*>\s?", "");
        s = Regex.Replace(s, @"[ \t]+", " ");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return Truncate(s.Trim(), maxLength);
    }

    private static string ExtractFirstLink(string raw)
    {
        var m = Regex.Match(raw ?? "", @"https?://[^\s)>\]]+");
        if (!m.Success) return "";
        string url = m.Value.TrimEnd('.', ',', ';', ':', '!', '?');
        return IsHttpUrl(url) ? url : "";
    }

    private static string Truncate(string s, int max)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= max) return s ?? "";
        return s.Substring(0, Math.Max(0, max - 1)).TrimEnd() + "…";
    }
}
