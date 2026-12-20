using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 只讀遠端 zip 的「目錄」（中央目錄），不抓整包。
/// 補丁動輒幾 GB，靠這個才能在不下的情況下判斷「哪個補丁含有缺少的檔案」。
/// 做法：HTTP Range 讀檔尾 EOCD（含 ZIP64 locator）→ 讀中央目錄 → 解出檔名清單。
/// 伺服器不支援 Range 或檔案不是 zip 時回空清單，呼叫端自行退回全量補丁。
/// </summary>
public static class RemoteZip
{
    // stage10（子任務 B）：Range 讀取改走呼叫端給的路線端點（來源×出口），
    // 不再持有只吃系統 proxy 的靜態 HttpClient。

    // stage12 上限：中央目錄異常大（偽造/損壞 zip 或伺服器忽略 Range 回整包）時中止，
    // 不把幾 GB 讀進記憶體。64 MiB 中央目錄約可容納數十萬條目，遠超補丁實際規模。
    private const long MaxCentralDirectoryBytes = 64L * 1024 * 1024;
    private const int MaxEntries = 500_000;
    private const int MaxEntryNameBytes = 8192;

    /// <summary>同一支 URL 的目錄查一次就記住（一次修復要問 16 個補丁，重問沒意義）。
    /// stage12：成功結果常駐；失敗/空清單只短 TTL 快取（30 秒），
    /// 避免一次網路抖動就永久判定「補丁內沒檔案」、整輪修復走錯路。</summary>
    private static readonly ConcurrentDictionary<string, (DateTime AtUtc, bool Ok, List<string> Names)> Cache = new();
    private static readonly TimeSpan FailureCacheTtl = TimeSpan.FromSeconds(30);

    /// <summary>讀出 zip 內全部條目名（統一用 / 分隔）。失敗回空清單，不丟例外。</summary>
    public static async Task<List<string>> ListEntriesAsync(RouteEndpoint endpoint, CancellationToken ct = default)
    {
        string url = endpoint.Url;
        string cacheKey = endpoint.Route.Id + "|" + url;
        if (Cache.TryGetValue(cacheKey, out var cached)
            && (cached.Ok || DateTime.UtcNow - cached.AtUtc < FailureCacheTtl))
            return cached.Names;

        var names = new List<string>();
        bool ok = false;
        try
        {
            long total = await GetTotalAsync(endpoint, ct).ConfigureAwait(false);
            if (total <= 0) return StoreCache(cacheKey, names, ok: false);

            long tailStart = Math.Max(0, total - 65557);
            byte[] tail = await ReadRangeAsync(endpoint, tailStart, total - 1, ct).ConfigureAwait(false);

            int eocd = LastIndexOf(tail, new byte[] { 0x50, 0x4B, 0x05, 0x06 });
            if (eocd < 0 || eocd + 22 > tail.Length) return StoreCache(cacheKey, names, ok: false);

            long cdSize = BitConverter.ToUInt32(tail, eocd + 12);
            long cdOff = BitConverter.ToUInt32(tail, eocd + 16);
            int entries = BitConverter.ToUInt16(tail, eocd + 10);

            // ZIP64：三個關鍵欄位被填成 0xFFFF / 0xFFFFFFFF 時，真正的數字在 ZIP64 EOCD
            if (entries == 0xFFFF || cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF)
            {
                int loc = LastIndexOf(tail, new byte[] { 0x50, 0x4B, 0x06, 0x07 });
                if (loc < 0 || loc + 20 > tail.Length) return StoreCache(cacheKey, names, ok: false);
                long zip64Off = BitConverter.ToInt64(tail, loc + 8);
                if (zip64Off < 0 || zip64Off + 56 > total) return StoreCache(cacheKey, names, ok: false);
                byte[] locBuf = await ReadRangeAsync(endpoint, zip64Off, zip64Off + 55, ct).ConfigureAwait(false);
                if (locBuf.Length < 56 || locBuf[0] != 0x50 || locBuf[1] != 0x4B) return StoreCache(cacheKey, names, ok: false);
                cdSize = BitConverter.ToInt64(locBuf, 40);
                cdOff = BitConverter.ToInt64(locBuf, 48);
            }
            // stage12 cap：cdSize 超限/超出檔案範圍直接中止，不發 Range 讀取。
            if (cdSize <= 0 || cdSize > MaxCentralDirectoryBytes
                || cdOff < 0 || cdOff > total || cdSize > total - cdOff)
                return StoreCache(cacheKey, names, ok: false);

            byte[] cd = await ReadRangeAsync(endpoint, cdOff, cdOff + cdSize - 1, ct).ConfigureAwait(false);
            if (cd.Length < cdSize) return StoreCache(cacheKey, names, ok: false);
            int p = 0;
            while (p + 46 <= cd.Length && cd[p] == 0x50 && cd[p + 1] == 0x4B && cd[p + 2] == 0x01 && cd[p + 3] == 0x02)
            {
                if (names.Count >= MaxEntries) break;
                int nameLen = BitConverter.ToUInt16(cd, p + 28);
                if (nameLen > MaxEntryNameBytes || p + 46 + nameLen > cd.Length) break;
                string name = System.Text.Encoding.UTF8.GetString(cd, p + 46, nameLen).Replace('\\', '/');
                names.Add(name);
                int extraLen = BitConverter.ToUInt16(cd, p + 30);
                int commentLen = BitConverter.ToUInt16(cd, p + 32);
                p += 46 + nameLen + extraLen + commentLen;
            }
            ok = names.Count > 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 使用者取消不快取空清單
        }
        catch
        {
            // 伺服器不支援 Range、連線中斷、不是 zip —— 一律回空，讓呼叫端走全量補丁
            names = new List<string>();
            ok = false;
        }
        return StoreCache(cacheKey, names, ok);
    }

    private static List<string> StoreCache(string cacheKey, List<string> names, bool ok)
    {
        Cache[cacheKey] = (DateTime.UtcNow, ok, names);
        return names;
    }

    /// <summary>用 Range 問出檔案總長度（順便確認伺服器支不支援）。</summary>
    private static async Task<long> GetTotalAsync(RouteEndpoint endpoint, CancellationToken ct)
    {
        using var http = RouteHttpClientFactory.Create(endpoint.Route, TimeSpan.FromMinutes(3));
        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint.Url);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode != System.Net.HttpStatusCode.PartialContent) return -1;
        string? cr = resp.Content.Headers.ContentRange?.ToString();
        if (string.IsNullOrEmpty(cr)) return -1;
        string tail = cr.Substring(cr.LastIndexOf('/') + 1);
        long.TryParse(tail, out long n);
        return n;
    }

    private static async Task<byte[]> ReadRangeAsync(RouteEndpoint endpoint, long start, long end, CancellationToken ct)
    {
        if (start < 0 || end < start) return Array.Empty<byte>();
        // stage12 cap：單次 Range 讀取不得超過中央目錄上限（tail/locator 遠小於此）。
        if (end - start + 1 > MaxCentralDirectoryBytes) return Array.Empty<byte>();
        using var http = RouteHttpClientFactory.Create(endpoint.Route, TimeSpan.FromMinutes(3));
        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint.Url);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode != System.Net.HttpStatusCode.PartialContent) return Array.Empty<byte>();
        // stage8：中央目錄可能有數 MB，改串流讀取並接全域限速（原 ReadAsByteArrayAsync 整包讀、無法限速）。
        long expected = end - start + 1;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        long done = 0;
        int n;
        while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
        {
            done += n;
            // stage12：伺服器忽略 Range 回整包時，超過預期長度立即中止，
            // 不把整支補丁讀進記憶體（回空清單，呼叫端走全量補丁）。
            if (done > expected) return Array.Empty<byte>();
            ms.Write(buf, 0, n);
            if (done < expected)
                await DownloadThrottle.Shared.WaitAsync(n, ct).ConfigureAwait(false);
        }
        return ms.ToArray();
    }

    private static int LastIndexOf(byte[] data, byte[] sig)
    {
        for (int i = data.Length - sig.Length; i >= 0; i--)
        {
            bool ok = true;
            for (int k = 0; k < sig.Length; k++)
                if (data[i + k] != sig[k]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }
}
