using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 第八階段：背景類型。名稱字串直接存進 AppSettings.BackgroundKind，
/// 所以 enum 成員名不要改名（改名會讓舊設定對不上，解析失敗時退回 Default）。
/// </summary>
public enum DboBackgroundKind
{
    /// <summary>本機預設圖（Assets/DboZero/background-default.jpg，龍徽壓暗圖）。</summary>
    Default,

    /// <summary>使用者從本機選的自訂圖（已複製進背景資料夾）。</summary>
    CustomImage,

    /// <summary>使用者貼網址下載加入圖庫的線上圖（已下載到背景資料夾，離線可用）。</summary>
    OnlineImage,

    /// <summary>本機影片（mp4 等）。只記原始路徑、不複製檔案（影片通常很大）。</summary>
    Video,

    /// <summary>第十階段：SWF 動畫幀序列（Ruffle Exporter 離線轉幀）。</summary>
    SwfAnimation,
}


/// <summary>圖庫一筆項目。預設圖是即時合成的，不寫進 json。</summary>
public sealed class DboBackgroundEntry
{
    /// <summary>穩定識別碼（guid 字串；預設圖固定為 "default"）。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>DboBackgroundKind 名稱字串。</summary>
    public string Kind { get; set; } = nameof(DboBackgroundKind.CustomImage);

    /// <summary>清單顯示名（檔名或來源主機名 + 檔名）。</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>本機檔案完整路徑（線上圖 = 下載後的路徑；影片 = 使用者原檔路徑）。</summary>
    public string LocalPath { get; set; } = "";

    /// <summary>線上圖的來源網址；其他類型為空。</summary>
    public string SourceUrl { get; set; } = "";

    /// <summary>加入時間（UTC，ISO 8601）。</summary>
    public string AddedAtUtc { get; set; } = DateTime.UtcNow.ToString("o");

    /// <summary>解析後的類型（字串對不上時視為 CustomImage）。</summary>
    public DboBackgroundKind ParsedKind => DboBackgroundService.ParseKind(Kind, DboBackgroundKind.CustomImage);
}


/// <summary>下載／加入圖庫的結果。失敗一律帶誠實原因，不丟例外給 UI。</summary>
public sealed class DboBackgroundResult
{
    public bool Success { get; init; }

    /// <summary>成功時的圖庫項目（已在圖庫時回傳既有項目）。</summary>
    public DboBackgroundEntry? Entry { get; init; }

    /// <summary>給使用者看的訊息（成功或失敗原因，繁中）。</summary>
    public string Message { get; init; } = "";

    public static DboBackgroundResult Ok(DboBackgroundEntry entry, string message)
        => new() { Success = true, Entry = entry, Message = message };

    public static DboBackgroundResult Fail(string message)
        => new() { Success = false, Message = message };
}


/// <summary>
/// 第八階段：線上圖庫 + 影片背景的服務層（不碰 UI，MainView 只負責顯示與播放）。
///
/// 圖庫組成：本機預設圖（即時合成、永遠第一筆）+ 使用者自己加入的項目。
/// 沒有任何內建線上清單／伺服器圖庫——線上圖只能由使用者貼網址下載加入，
/// 下載後存本機背景資料夾，之後離線也能用。
///
/// 存放位置：
///   圖庫清單 json：AppSettings.ConfigDir\background_gallery.json（資料目錄，跟 settings.json 同處）
///   下載的圖片：DboPathService.BackgroundDirectory（與既有自訂背景同一資料夾，
///               所以設定頁舊的背景切換器清單也會看得到這些圖）
///   影片：不複製，只在清單與 AppSettings 記原始路徑。
///
/// 目前選用哪個背景：AppSettings.BackgroundKind / BackgroundPath / BackgroundSourceUrl。
/// 同時同步舊的 background_path.txt（DboPathService），讓既有清理／還原邏輯不失效：
/// 圖片類寫入圖片路徑，Default／Video 寫空字串（舊邏輯看到空 = 預設圖）。
/// </summary>
public sealed class DboBackgroundService
{
    /// <summary>線上圖下載大小上限（20 MB）。背景圖不需要更大，擋住誤貼影片／壓縮檔。</summary>
    public const long MaxOnlineImageBytes = 20L * 1024 * 1024;

    /// <summary>允許的圖片副檔名（與設定頁既有背景切換器清單一致）。</summary>
    public static readonly string[] AllowedImageExtensions = { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };

    /// <summary>允許的影片副檔名。實際能否播放取決於系統解碼器（mp4/H.264 最穩）。</summary>
    public static readonly string[] AllowedVideoExtensions = { ".mp4", ".m4v", ".webm", ".mov" };

    private readonly DboPathService _pathService;
    private readonly object _galleryLock = new();

    public DboBackgroundService() : this(new DboPathService())
    {
    }

    public DboBackgroundService(DboPathService pathService)
    {
        _pathService = pathService;
    }

    /// <summary>下載圖片存放的背景資料夾（與既有自訂背景相同）。</summary>
    public string BackgroundDirectory => _pathService.BackgroundDirectory;

    /// <summary>圖庫清單 json 路徑（資料目錄）。</summary>
    public string GalleryFilePath => Path.Combine(AppSettings.ConfigDir, "background_gallery.json");

    /// <summary>本機預設圖完整路徑（可能不存在，呼叫端自行檢查）。</summary>
    public static string DefaultImagePath =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "DboZero", "background-default.jpg");


    public static DboBackgroundKind ParseKind(string? value, DboBackgroundKind fallback = DboBackgroundKind.Default)
        => Enum.TryParse(value, ignoreCase: true, out DboBackgroundKind kind) && Enum.IsDefined(kind)
            ? kind
            : fallback;


    // ---------- 圖庫清單 ----------

    /// <summary>
    /// 讀圖庫：第一筆永遠是本機預設圖，之後是使用者加入的項目（依加入時間舊到新）。
    /// 檔案已不存在的項目會被剔除並回寫 json（例如使用者手動刪了背景資料夾的圖）。
    /// </summary>
    public IReadOnlyList<DboBackgroundEntry> LoadGallery()
    {
        var list = new List<DboBackgroundEntry>
        {
            new()
            {
                Id = "default",
                Kind = nameof(DboBackgroundKind.Default),
                DisplayName = DboStrings.Get(DboStrings.Keys.BgDefaultDisplayName),
                LocalPath = DefaultImagePath,
            },
        };
        list.AddRange(LoadUserEntries(pruneMissing: true));
        return list;
    }


    private List<DboBackgroundEntry> LoadUserEntries(bool pruneMissing)
    {
        lock (_galleryLock)
        {
            var entries = ReadGalleryFileNoLock();
            if (pruneMissing)
            {
                int before = entries.Count;
                entries = entries
                    .Where(e => !string.IsNullOrWhiteSpace(e.LocalPath) && File.Exists(e.LocalPath))
                    .ToList();
                if (entries.Count != before)
                {
                    WriteGalleryFileNoLock(entries);
                }
            }
            return entries;
        }
    }


    private List<DboBackgroundEntry> ReadGalleryFileNoLock()
    {
        try
        {
            if (File.Exists(GalleryFilePath))
            {
                var json = File.ReadAllText(GalleryFilePath);
                var entries = JsonSerializer.Deserialize<List<DboBackgroundEntry>>(json);
                if (entries != null)
                {
                    return entries
                        .Where(e => e != null && ParseKind(e.Kind, DboBackgroundKind.CustomImage) != DboBackgroundKind.Default)
                        .OrderBy(e => e.AddedAtUtc, StringComparer.Ordinal)
                        .ToList();
                }
            }
        }
        catch
        {
            // 清單損壞時視為空圖庫（預設圖仍可用），不讓設定頁打不開。
        }
        return new List<DboBackgroundEntry>();
    }


    private void WriteGalleryFileNoLock(List<DboBackgroundEntry> entries)
    {
        Directory.CreateDirectory(AppSettings.ConfigDir);
        string tmp = GalleryFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, GalleryFilePath, overwrite: true);
    }


    /// <summary>加入或更新一筆（同 LocalPath 視為同一筆，更新顯示名／來源）。回傳存入的項目。</summary>
    private DboBackgroundEntry UpsertEntry(DboBackgroundEntry entry)
    {
        lock (_galleryLock)
        {
            var entries = ReadGalleryFileNoLock();
            var existing = entries.FirstOrDefault(e =>
                string.Equals(e.LocalPath, entry.LocalPath, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Kind = entry.Kind;
                if (!string.IsNullOrWhiteSpace(entry.DisplayName)) existing.DisplayName = entry.DisplayName;
                if (!string.IsNullOrWhiteSpace(entry.SourceUrl)) existing.SourceUrl = entry.SourceUrl;
                WriteGalleryFileNoLock(entries);
                return existing;
            }
            entries.Add(entry);
            WriteGalleryFileNoLock(entries);
            return entry;
        }
    }


    /// <summary>
    /// 從圖庫移除一筆。deleteFile=true 時只刪「背景資料夾內」的檔案
    /// （線上圖／自訂圖副本）；影片原檔與預設圖永遠不刪。
    /// </summary>
    public DboBackgroundResult RemoveEntry(string id, bool deleteFile)
    {
        try
        {
            DboBackgroundEntry? removed = null;
            lock (_galleryLock)
            {
                var entries = ReadGalleryFileNoLock();
                removed = entries.FirstOrDefault(e => e.Id == id);
                if (removed == null)
                {
                    return DboBackgroundResult.Fail(DboStrings.Get(DboStrings.Keys.BgGalleryEntryNotFound));
                }
                entries.Remove(removed);
                WriteGalleryFileNoLock(entries);
            }
            if (deleteFile && IsInsideBackgroundDirectory(removed.LocalPath))
            {
                try { File.Delete(removed.LocalPath); } catch { /* 刪不掉不影響移除結果 */ }
            }
            return DboBackgroundResult.Ok(removed, DboStrings.Format(DboStrings.Keys.BgRemovedFromGallery, removed.DisplayName));
        }
        catch (Exception ex)
        {
            return DboBackgroundResult.Fail(DboStrings.Format(DboStrings.Keys.BgRemoveFailed, ex.Message));
        }
    }


    private bool IsInsideBackgroundDirectory(string path)
    {
        try
        {
            string dir = Path.GetFullPath(BackgroundDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }


    // ---------- 目前選用 ----------

    /// <summary>
    /// 解析目前應顯示的背景。優先序：
    /// AppSettings 的 BackgroundKind/Path（檔案存在才算）→ 舊 background_path.txt（視為自訂圖）→ 預設圖。
    /// 這樣 stage7 以前選的自訂圖升級後不會遺失。
    /// </summary>
    public (DboBackgroundKind Kind, string Path, string SourceUrl) ResolveCurrent()
    {
        try
        {
            var s = AppSettings.Current;
            var kind = ParseKind(s.BackgroundKind);
            string path = (s.BackgroundPath ?? "").Trim();
            if (kind == DboBackgroundKind.Default)
            {
                return (DboBackgroundKind.Default, DefaultImagePath, "");
            }
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                return (kind, path, s.BackgroundSourceUrl ?? "");
            }
            // 選過的檔案不見了（被刪／影片原檔被移走）→ 往下退回，不顯示破圖。
        }
        catch
        {
            // 設定讀取異常時退回舊路徑／預設圖。
        }

        try
        {
            string? legacy = _pathService.GetBackgroundPath();
            if (!string.IsNullOrEmpty(legacy) && File.Exists(legacy))
            {
                return (DboBackgroundKind.CustomImage, legacy, "");
            }
        }
        catch
        {
        }
        return (DboBackgroundKind.Default, DefaultImagePath, "");
    }


    /// <summary>套用一個圖庫項目為目前背景（寫 AppSettings + 同步舊 background_path.txt）。</summary>
    public void ApplySelection(DboBackgroundEntry entry)
        => ApplySelection(entry.ParsedKind, entry.LocalPath, entry.SourceUrl);


    /// <summary>套用指定類型／路徑為目前背景（寫 AppSettings + 同步舊 background_path.txt）。</summary>
    public void ApplySelection(DboBackgroundKind kind, string? path, string? sourceUrl)
    {
        var s = AppSettings.Current;
        s.BackgroundKind = kind.ToString();
        s.BackgroundPath = kind == DboBackgroundKind.Default ? "" : (path ?? "");
        s.BackgroundSourceUrl = kind == DboBackgroundKind.OnlineImage ? (sourceUrl ?? "") : "";
        s.Save();

        // 同步舊機制：圖片類寫路徑；Default／Video 寫空（舊邏輯看到空 = 預設圖，
        // 不會在清理／還原流程誤判還在用某張舊圖）。
        try
        {
            _pathService.SetBackgroundPath(
                kind is DboBackgroundKind.CustomImage or DboBackgroundKind.OnlineImage
                    ? (path ?? "")
                    : "");
        }
        catch
        {
        }
    }


    /// <summary>還原預設圖（等同 ApplySelection(Default)）。</summary>
    public void ResetToDefault() => ApplySelection(DboBackgroundKind.Default, "", "");


    /// <summary>查某路徑在圖庫裡的類型（舊切換器點圖時用）；不在圖庫視為自訂圖。</summary>
    public DboBackgroundKind KindForPath(string path)
    {
        var hit = LoadUserEntries(pruneMissing: false)
            .FirstOrDefault(e => string.Equals(e.LocalPath, path, StringComparison.OrdinalIgnoreCase));
        return hit?.ParsedKind ?? DboBackgroundKind.CustomImage;
    }


    // ---------- 加入本機項目 ----------

    /// <summary>把已複製進背景資料夾的自訂圖登記進圖庫（選圖流程複製完呼叫）。</summary>
    public DboBackgroundResult RegisterCustomImage(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            return DboBackgroundResult.Fail(DboStrings.Get(DboStrings.Keys.BgCustomImageNotFound));
        }
        if (!AllowedImageExtensions.Contains(Path.GetExtension(localPath), StringComparer.OrdinalIgnoreCase))
        {
            return DboBackgroundResult.Fail(DboStrings.Format(DboStrings.Keys.BgUnsupportedImageFormat, Path.GetExtension(localPath)));
        }
        try
        {
            var entry = UpsertEntry(new DboBackgroundEntry
            {
                Kind = nameof(DboBackgroundKind.CustomImage),
                DisplayName = Path.GetFileName(localPath),
                LocalPath = localPath,
            });
            return DboBackgroundResult.Ok(entry, DboStrings.Format(DboStrings.Keys.BgAddedToGallery, entry.DisplayName));
        }
        catch (Exception ex)
        {
            return DboBackgroundResult.Fail(DboStrings.Format(DboStrings.Keys.BgAddToGalleryFailed, ex.Message));
        }
    }


    /// <summary>
    /// 登記本機影片為圖庫項目。只記原始路徑、不複製檔案；
    /// 原檔被移動或刪除後，ResolveCurrent 會自動退回預設圖，圖庫也會剔除該筆。
    /// </summary>
    public DboBackgroundResult RegisterLocalVideo(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            return DboBackgroundResult.Fail(DboStrings.Get(DboStrings.Keys.BgVideoNotFound));
        }
        string ext = Path.GetExtension(localPath);
        if (!AllowedVideoExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            return DboBackgroundResult.Fail(DboStrings.Format(DboStrings.Keys.BgUnsupportedVideoFormat, ext));
        }
        try
        {
            var entry = UpsertEntry(new DboBackgroundEntry
            {
                Kind = nameof(DboBackgroundKind.Video),
                DisplayName = Path.GetFileName(localPath),
                LocalPath = localPath,
            });
            return DboBackgroundResult.Ok(entry, DboStrings.Format(DboStrings.Keys.BgVideoAddedToGallery, entry.DisplayName));
        }
        catch (Exception ex)
        {
            return DboBackgroundResult.Fail(DboStrings.Format(DboStrings.Keys.BgAddToGalleryFailed, ex.Message));
        }
    }


    // ---------- 線上圖下載 ----------

    /// <summary>
    /// 下載使用者貼的圖片網址到背景資料夾並加入圖庫。
    /// 驗證：網址格式與 http/https、副檔名、Content-Type、大小上限（20 MB）、
    /// 檔案魔術位元組（實際內容必須真的是 jpg／png／webp／bmp，副檔名以內容為準）。
    /// 任何失敗都回傳 Success=false + 原因，不留半成品檔案、不丟例外（取消除外也轉成訊息）。
    /// </summary>
    public async Task<DboBackgroundResult> DownloadOnlineImageAsync(
        string? url, CancellationToken cancellationToken = default)
    {
        string input = (url ?? "").Trim();
        if (input.Length == 0)
        {
            return DboBackgroundResult.Fail(DboStrings.Get(DboStrings.Keys.BgOnlineUrlEmpty));
        }
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return DboBackgroundResult.Fail(DboStrings.Get(DboStrings.Keys.BgOnlineUrlInvalid));
        }

        string urlExt = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if (urlExt.Length > 0 && !AllowedImageExtensions.Contains(urlExt, StringComparer.OrdinalIgnoreCase))
        {
            return DboBackgroundResult.Fail(
                DboStrings.Format(DboStrings.Keys.BgOnlineUrlNotImageExt, urlExt));
        }

        // 同一網址已下載過且檔案還在 → 直接回既有項目，不重複下載。
        var existing = LoadUserEntries(pruneMissing: true)
            .FirstOrDefault(e => string.Equals(e.SourceUrl, input, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            return DboBackgroundResult.Ok(existing, DboStrings.Format(DboStrings.Keys.BgOnlineAlreadyInGallery, existing.DisplayName));
        }

        string? tmpPath = null;
        try
        {
            Directory.CreateDirectory(BackgroundDirectory);
            tmpPath = Path.Combine(BackgroundDirectory, ".online_download_" + Guid.NewGuid().ToString("N") + ".tmp");

            using var http = NetClient.Create(TimeSpan.FromSeconds(60));
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DBOZeroLauncher/1.0");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return DboBackgroundResult.Fail(
                    DboStrings.Format(DboStrings.Keys.BgOnlineDownloadHttpFailed, (int)response.StatusCode, response.ReasonPhrase));
            }

            string mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            if (mediaType.Length > 0
                && !mediaType.StartsWith("image/", StringComparison.Ordinal)
                && mediaType != "application/octet-stream")
            {
                return DboBackgroundResult.Fail(
                    DboStrings.Format(DboStrings.Keys.BgOnlineNotImageContentType, mediaType));
            }
            if (mediaType == "image/gif" || mediaType == "image/svg+xml")
            {
                return DboBackgroundResult.Fail(DboStrings.Format(DboStrings.Keys.BgOnlineUnsupportedContentType, mediaType));
            }

            long? declared = response.Content.Headers.ContentLength;
            if (declared.HasValue && declared.Value > MaxOnlineImageBytes)
            {
                return DboBackgroundResult.Fail(
                    DboStrings.Format(DboStrings.Keys.BgOnlineTooLargeDeclared, declared.Value / 1024 / 1024, MaxOnlineImageBytes / 1024 / 1024));
            }

            // 串流寫入暫存檔，邊寫邊計大小（伺服器沒給 Content-Length 也擋得住）。
            long total = 0;
            var head = new byte[16];
            int headLen = 0;
            await using (var src = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var dst = File.Create(tmpPath))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await src.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxOnlineImageBytes)
                    {
                        return DboBackgroundResult.Fail(
                            DboStrings.Format(DboStrings.Keys.BgOnlineTooLargeAborted, MaxOnlineImageBytes / 1024 / 1024));
                    }
                    if (headLen < head.Length)
                    {
                        int copy = Math.Min(head.Length - headLen, read);
                        Array.Copy(buffer, 0, head, headLen, copy);
                        headLen += copy;
                    }
                    await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            if (total == 0)
            {
                return DboBackgroundResult.Fail(DboStrings.Get(DboStrings.Keys.BgOnlineEmptyContent));
            }

            // 以實際內容判定格式（魔術位元組），不信任網址副檔名／Content-Type。
            string? realExt = DetectImageExtension(head, headLen);
            if (realExt == null)
            {
                return DboBackgroundResult.Fail(
                    DboStrings.Get(DboStrings.Keys.BgOnlineNotImageContent));
            }

            string displayName = BuildOnlineDisplayName(uri, realExt);
            string dest = Path.Combine(BackgroundDirectory, BuildOnlineFileName(uri, realExt));
            File.Move(tmpPath, dest, overwrite: true);
            tmpPath = null;

            var entry = UpsertEntry(new DboBackgroundEntry
            {
                Kind = nameof(DboBackgroundKind.OnlineImage),
                DisplayName = displayName,
                LocalPath = dest,
                SourceUrl = input,
            });
            return DboBackgroundResult.Ok(entry,
                DboStrings.Format(DboStrings.Keys.BgOnlineDownloaded, displayName, Math.Max(1, total / 1024)));
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return DboBackgroundResult.Fail(DboStrings.Get(DboStrings.Keys.BgOnlineDownloadTimeout));
        }
        catch (OperationCanceledException)
        {
            return DboBackgroundResult.Fail(DboStrings.Get(DboStrings.Keys.BgOnlineDownloadCancelled));
        }
        catch (HttpRequestException ex)
        {
            return DboBackgroundResult.Fail(DboStrings.Format(DboStrings.Keys.BgOnlineConnectFailed, ex.Message));
        }
        catch (Exception ex)
        {
            return DboBackgroundResult.Fail(DboStrings.Format(DboStrings.Keys.BgOnlineDownloadFailed, ex.Message));
        }
        finally
        {
            if (tmpPath != null)
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }


    /// <summary>魔術位元組判定：回傳副檔名（.jpg/.png/.webp/.bmp），不是圖片回 null。</summary>
    private static string? DetectImageExtension(byte[] head, int len)
    {
        if (len >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
        {
            return ".jpg";
        }
        if (len >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47
            && head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A)
        {
            return ".png";
        }
        if (len >= 12
            && head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F'
            && head[8] == (byte)'W' && head[9] == (byte)'E' && head[10] == (byte)'B' && head[11] == (byte)'P')
        {
            return ".webp";
        }
        if (len >= 2 && head[0] == (byte)'B' && head[1] == (byte)'M')
        {
            return ".bmp";
        }
        return null;
    }


    /// <summary>存檔名：online_&lt;網址雜湊前 8 碼&gt;_&lt;原檔名&gt;，同網址重下會覆蓋同一檔。</summary>
    private static string BuildOnlineFileName(Uri uri, string ext)
    {
        string hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)))[..8].ToLowerInvariant();
        string baseName = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath));
        baseName = SanitizeFileName(baseName);
        if (baseName.Length == 0) baseName = "image";
        if (baseName.Length > 40) baseName = baseName[..40];
        return $"online_{hash}_{baseName}{ext}";
    }


    private static string BuildOnlineDisplayName(Uri uri, string ext)
    {
        string name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(name) || !name.Contains('.'))
        {
            name = "image" + ext;
        }
        return $"{uri.Host}／{name}";
    }


    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(invalid.Contains(c) ? '_' : c);
        }
        return sb.ToString().Trim(' ', '.');
    }
}
