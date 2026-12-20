using System.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 遊戲補丁下載/安裝執行器（事件式，HomePage 進度條訂閱）：
/// ① 並行可續傳下載（HTTP Range 續傳 + 429/503/網路抖動自動重試 + 停滯看門狗）
/// ② 依序 校驗 → 解壓 → 移動合併 → 更新 version.txt。
/// 補丁 zip 內結構直接對應遊戲目錄（pack/tbl0.pak → DBOZero\pack\tbl0.pak）。
///
/// 與舊版差異（解決官方啟動器「更新不動、很慢」）：
/// - 舊版：單一 HttpClient 60s 逾時、無續傳、無重試、依序下載 → 任一補丁中途失敗就整輪重來、大檔容易逾時。
/// - 新版：每個補丁都可從中斷處續傳；遇到 429/503 依 Retry-After 退避重試；超過 20s 沒收到任何位元組就視為停滯並重試；
///         多個補丁同時下載（預設 2 個並行）下載完再依序套用，牆上時間明顯縮短。
/// </summary>
public static class GameUpdateService
{
    public enum Phase { Downloading, Validating, Extracting, Moving, Done, Failed, Cancelled }

    /// <summary>同時下載的補丁數（套用仍依序）。官方服會限流，3 是速度與不踩限流的平衡點（若 429 變多可調回 2）。</summary>
    private const int MaxConcurrentDownloads = 3;

    /// <summary>大於這個大小才用分段並行下載（小檔分段反而多花連線開銷）。</summary>
    private const long SegmentedThresholdBytes = 4L * 1024 * 1024;

    /// <summary>低速換線：目前線路持續 5 秒低於 30 KB/s、且還有備用線路時，自動切下一條。</summary>
    private const long SlowBytesPerSecond = 30L * 1024;
    private const int SlowWindowMs = 5000;

    /// <summary>單連接被限流（例如網吧出口限速 40 KB/s）時，把檔案切成多段、每段一條連接同時拉。</summary>
    private static int StreamCountFor(long total)
    {
        if (total >= 128L * 1024 * 1024) return 8;
        if (total >= 16L * 1024 * 1024) return 6;
        return 4;
    }

    /// <summary>
    /// 補丁暫存目錄：依「遊戲目錄」區分，不是依 exe 路徑。
    /// 這樣同一份遊戲不論換了哪個更新器資料夾（v1.6.3 → v1.6.4）、換了 exe 位置，
    /// 都還是同一個暫存目錄，暫停／繼續才接得到上次的斷點；不同遊戲則互不干擾。
    /// </summary>
    public static string TempRoot => TempRootFor(GameService.RootDir);

    public static string TempRootFor(string gameDir)
    {
        string seed = (string.IsNullOrWhiteSpace(gameDir) ? AppContext.BaseDirectory : gameDir)
            .TrimEnd('\\', '/').ToLowerInvariant();
        using var sha = System.Security.Cryptography.SHA256.Create();
        byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(seed));
        string key = Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        return Path.Combine(Path.GetTempPath(), "DBOZeroLauncher", "patches_" + key);
    }

    public sealed class ProgressInfo
    {
        public Phase Phase { get; set; }
        public string CurrentVersion { get; set; } = "";
        public int Current { get; set; }
        public int Total { get; set; }
        public long BytesDone { get; set; }
        public long BytesTotal { get; set; }
        /// <summary>本次任務「全部補丁」層級的已下載位元組（用索引宣告大小累加，跨補丁不歸零）。</summary>
        public long OverallDone { get; set; }
        /// <summary>本次任務全部補丁的總位元組（索引宣告大小加總；未知為 0）。</summary>
        public long OverallTotal { get; set; }
        /// <summary>失敗原因等附加訊息。</summary>
        public string Detail { get; set; } = "";
        /// <summary>這個補丁目前用了幾條下載連接（分段並行）。0 = 單連接。</summary>
        public int Streams { get; set; }
    }

    /// <summary>進度事件（可能在背景執行緒觸發，訂閱方需自行切回 UI 執行緒）。</summary>
    public static event Action<ProgressInfo>? ProgressChanged;

    private static CancellationTokenSource? _cts;

    /// <summary>是否已有更新在跑（給 UI 防重入用）。</summary>
    public static bool IsRunning => _cts != null;

    /// <summary>取消進行中的更新。</summary>
    public static void Cancel() => _cts?.Cancel();

    /// <summary>版本字串格式（進路徑前必驗，防 ../ 路徑穿越）：1~4 段純數字。</summary>
    internal static bool IsValidVersion(string? v) =>
        v != null && System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+(\.\d+){1,3}$");

    /// <summary>入口驗證：版本格式、https 補丁 URL、checksum 必備（無 checksum 拒絕套用/下載）。</summary>
    private static void ValidatePatches(List<GamePatchInfo> patches)
    {
        foreach (var p in patches)
        {
            if (!IsValidVersion(p.Version))
                throw new InvalidDataException("refusing patch with invalid version string: " + (p.Version ?? "<null>"));
            if (!UpdateService.IsHttpsUrl(p.Url))
                throw new InvalidDataException($"refusing non-https patch URL for v{p.Version}");
            if (string.IsNullOrWhiteSpace(p.Checksum))
                throw new InvalidDataException($"refusing patch v{p.Version}: index provides no SHA256 checksum");
        }
    }

    /// <summary>遞迴刪除前驗證目標仍在 tmpRoot 內（版本字串已被格式驗證，這是第二道防線）。</summary>
    private static string EnsureInside(string root, string path)
    {
        string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(path);
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("refusing path outside temp root: " + full);
        return full;
    }

    /// <summary>
    /// 下載並套用補丁。成功回傳 true（含已是最新）。
    /// 流程：先並行可續傳下載所有補丁到暫存 → 再依序校驗/解壓/合併/寫版本檔。
    /// </summary>
    public static async Task<bool> ApplyPatchesAsync(List<GamePatchInfo> patches, string rootDir, bool forceRedownload = false)
    {
        if (_cts != null) return false; // 已有更新/預下載在跑，呼叫端應先取消並等它停下（第九階段防重入）
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        // 遊戲實際資料夾以 DBOZeroX64/X32.exe 為準（exe 可能直接放在所選目錄，不一定有 DBOZero 子夾）
        var gameDir = GameService.ResolveGameDir(rootDir);
        var tmpRoot = TempRootFor(gameDir);

        // 更新前先記住目前套用的漢化語言：補丁會把 pack/localize 翻譯檔覆蓋回原文，
        // 更新後 HanhuaService.AppliedFlavor() 就偵測不到了，必須在這裡先抓。
        // 若使用者沒套漢化，flavor 為空字串，更新後不做任何動作。
        string hanhuaFlavorBeforeUpdate = "";
        try { hanhuaFlavorBeforeUpdate = HanhuaService.AppliedFlavor(rootDir); } catch { }
        try
        {
            ValidatePatches(patches);
            // 第九階段：階段 1 下載抽成共用方法（正式更新與預下載同一管線，stage8 限速一併生效）
            var plan = await DownloadPatchesCoreAsync(patches, tmpRoot, ct, allowSkipDownloaded: !forceRedownload, forceRedownload: forceRedownload)
                .ConfigureAwait(false);
            var zipPaths = plan.ZipPaths;
            var pkgBytes = plan.PkgBytes;
            var baseDone = plan.BaseDone;
            long allTotal = plan.AllTotal;

            // ===== 階段 2：依序套用 =====
            for (int i = 0; i < patches.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var p = patches[i];
                var zipPath = zipPaths[i];

                // ② 校驗：checksum 必備（ValidatePatches 已擋無 checksum 者），逐檔 SHA256 比對；
                //    下載階段已逐來源校驗並換線重試，這裡是套用前最後一道防線。
                Report(new ProgressInfo { Phase = Phase.Validating, CurrentVersion = p.Version, Current = i + 1, Total = patches.Count, OverallDone = baseDone[i] + pkgBytes[i], OverallTotal = allTotal });
                if (!File.Exists(zipPath) || new FileInfo(zipPath).Length == 0)
                    throw new IOException(DboStrings.F("ErrPatchEmpty", p.Version));

                {
                    string actual = await ComputeSha256Async(zipPath, ct).ConfigureAwait(false);
                    if (!string.Equals(actual, p.Checksum.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(zipPath);   // 壞檔一定要刪，否則下一輪會拿它續傳
                        TryDeleteParts(zipPath);
                        throw new IOException(DboStrings.F("ErrChecksum", p.Version));
                    }
                }

                // ③ 解壓到暫存
                Report(new ProgressInfo { Phase = Phase.Extracting, CurrentVersion = p.Version, Current = i + 1, Total = patches.Count, OverallDone = baseDone[i] + pkgBytes[i], OverallTotal = allTotal });
                var extractDir = EnsureInside(tmpRoot, Path.Combine(tmpRoot, $"v{p.Version}"));
                if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                Directory.CreateDirectory(extractDir);
                ExtractZip(zipPath, extractDir);

                // ④ 移動合併到遊戲目錄
                Report(new ProgressInfo { Phase = Phase.Moving, CurrentVersion = p.Version, Current = i + 1, Total = patches.Count, OverallDone = baseDone[i] + pkgBytes[i], OverallTotal = allTotal });
                MergeDir(extractDir, gameDir);

                // 清理暫存 + 更新版本檔。version.txt 寫失敗不可回報成功：
                // 檔案已合併但版號沒落地，下次會重複套用同一補丁，必須讓整輪判失敗。
                try { File.Delete(zipPath); Directory.Delete(extractDir, true); } catch { }
                File.WriteAllText(Path.Combine(gameDir, "version.txt"), p.Version);
            }

            // 補丁已把 pack/localize 翻譯檔覆蓋回原文 → 更新前若有漢化，這裡自動重套。
            // HanhuaService.Apply 的 _hanhua_backup 只備份第一次，所以重套不會毀掉原始備份。
            if (!string.IsNullOrEmpty(hanhuaFlavorBeforeUpdate))
            {
                try
                {
                    Report(new ProgressInfo { Phase = Phase.Validating, Detail = "正在重新套用漢化..." });
                    // 第十階段：先試漢化線上更新（開關開+來源已設定才連網），失敗退回舊重套
                    bool hanhuaDone = false;
                    try
                    {
                        var hs = AppSettings.Current;
                        if (hs.HanhuaOnlineEnabled && hs.HanhuaUpdateWithGamePatch)
                        {
                            var hanhuaOptions = new HanhuaOnlineService.HanhuaOnlineOptions
                            {
                                Enabled = hs.HanhuaOnlineEnabled,
                                ManifestUrlsText = hs.HanhuaManifestUrls,
                                Flavor = hanhuaFlavorBeforeUpdate,
                                AutoCheck = hs.HanhuaAutoCheck,
                                UpdateWithGamePatch = hs.HanhuaUpdateWithGamePatch,
                                RootDir = rootDir,
                            };
                            var hanhuaResult = await HanhuaOnlineService.ReapplyAfterGamePatchAsync(
                                rootDir, hanhuaFlavorBeforeUpdate, hanhuaOptions, ct).ConfigureAwait(false);
                            hanhuaDone = hanhuaResult.Status == HanhuaOnlineService.ApplyStatus.Done
                                || hanhuaResult.Status == HanhuaOnlineService.ApplyStatus.AlreadyUpToDate;
                        }
                    }
                    catch { }
                    if (!hanhuaDone) HanhuaService.Apply(rootDir, hanhuaFlavorBeforeUpdate);
                }
                catch { /* 重套失敗不讓整個更新判失敗，使用者可從設定頁手動重套 */ }
            }

            // 全部套用完成 → 把這次（以及以前殘留）的 patch 暫存整個清掉
            CleanupTempAfterUpdate(tmpRoot);
            Report(new ProgressInfo { Phase = Phase.Done });
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Report(new ProgressInfo { Phase = Phase.Cancelled });
            return false;
        }
        catch (Exception ex)
        {
            Report(new ProgressInfo { Phase = Phase.Failed, Detail = ex.Message });
            return false;
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }


    /// <summary>下載階段產出：各補丁 zip 路徑與整體進度換算基準（正式更新與預下載共用）。</summary>
    private sealed class DownloadPlan
    {
        public string[] ZipPaths = Array.Empty<string>();
        public long[] PkgBytes = Array.Empty<long>();
        public long[] BaseDone = Array.Empty<long>();
        public long AllTotal;
    }

    /// <summary>
    /// 階段 1（共用）：依序可續傳下載所有補丁到暫存，不套用。
    /// ApplyPatchesAsync 與 DownloadPatchesOnlyAsync（預下載）都走這裡，
    /// 線路競速/鏡像/分段/續傳/限速（stage8 DownloadThrottle）行為完全一致。
    /// allowSkipDownloaded=true 時，已完整下載且 SHA256 校驗通過的 patch_*.zip 直接跳過（預下載命中）。
    /// </summary>
    private static async Task<DownloadPlan> DownloadPatchesCoreAsync(
        List<GamePatchInfo> patches, string tmpRoot, CancellationToken ct, bool allowSkipDownloaded,
        bool forceRedownload = false)
    {
        ValidatePatches(patches);
        Directory.CreateDirectory(tmpRoot);
        CleanupStalePatches(tmpRoot);

        // stage10 路線優化：更新前確保已選線（auto 全探測+吞吐取樣、
        // priority 依序找第一條可用、manual 用釘住路線；快取未過期不重測，
        // 單候選零探測）。測速失敗不影響更新——選線服務會兜底官方直連。
        try { await RouteOptimizationService.EnsureSelectedAsync(false, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* 選線失敗（含探測逾時）照官方直連兜底，不擋更新 */ }

        var zipPaths = new string[patches.Count];

        // ===== 階段 1：可續傳下載（依序，一次一個補丁） =====
        // 並行下載會讓多個補丁同時回報進度，狀態列的 (n/total) 與 MB 數字在多個補丁之間來回跳；
        // 依序下載可保證數字單調遞增，使用者看到的是實際已下載量。
        int degree = 1;
        using var sem = new SemaphoreSlim(degree, degree);

        // 整體位元組進度：各補丁的宣告大小相加，每一包回報「前面幾包 + 本包已下載」，
        // 這樣百分比與 GB 數字永遠對得上（不會出現 70% 卻只下了 1.6 GB 的矛盾）
        long[] pkgBytes = patches
            .Select(p => (long)Math.Round(UpdateService.ParseSizeMb(p.Size) * 1024.0 * 1024.0))
            .ToArray();
        long allTotal = pkgBytes.Sum();
        long[] baseDone = new long[patches.Count];
        long accDone = 0;
        for (int k = 0; k < patches.Count; k++) { baseDone[k] = accDone; accDone += pkgBytes[k]; }

        var downloads = new Task[patches.Count];
        for (int i = 0; i < patches.Count; i++)
        {
            int idx = i;
            downloads[i] = Task.Run(async () =>
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var p = patches[idx];
                    var zipPath = EnsureInside(tmpRoot, Path.Combine(tmpRoot, $"patch_{p.Version}.zip"));
                    zipPaths[idx] = zipPath;

                    // forceRedownload（修復重下）必須真的重下：先清掉既有完整檔/分段/ETag，
                    // 不可被「大小一致就跳過」的捷徑架空。
                    if (forceRedownload)
                    {
                        TryDelete(zipPath);
                        TryDeleteParts(zipPath);
                    }

                    // 第九階段預下載命中：檔案已完整且 SHA256 校驗通過 → 跳過下載
                    // （正式更新套用階段仍會再校驗一次；checksum 必備，見 ValidatePatches）
                    if (allowSkipDownloaded && await IsAlreadyDownloadedAsync(p, zipPath, ct).ConfigureAwait(false))
                    {
                        long len = new FileInfo(zipPath).Length;
                        Report(new ProgressInfo
                        {
                            Phase = Phase.Downloading,
                            CurrentVersion = p.Version,
                            Current = idx + 1,
                            Total = patches.Count,
                            BytesDone = len,
                            BytesTotal = len,
                            OverallDone = baseDone[idx] + pkgBytes[idx],
                            OverallTotal = allTotal,
                        });
                        return;
                    }

                    await DownloadFileResumableAsync(await RouteOptimizationService.OrderedEndpointsAsync(p.Url, ct).ConfigureAwait(false), zipPath, p.Version, idx + 1, patches.Count, ct, baseDone[idx], allTotal, p.Checksum)
                        .ConfigureAwait(false);
                }
                finally
                {
                    sem.Release();
                }
            }, ct);
        }
        await Task.WhenAll(downloads).ConfigureAwait(false);
        return new DownloadPlan { ZipPaths = zipPaths, PkgBytes = pkgBytes, BaseDone = baseDone, AllTotal = allTotal };
    }

    /// <summary>
    /// 暫存裡的 patch zip 是否已完整下載且可信：
    /// 算 SHA256 比對（不符就刪檔回 false，讓下載層重下，不留壞檔）。
    /// checksum 必備（ValidatePatches 已擋），無 checksum 一律回 false 不信任既有檔。
    /// </summary>
    private static async Task<bool> IsAlreadyDownloadedAsync(GamePatchInfo p, string zipPath, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(zipPath) || new FileInfo(zipPath).Length == 0) return false;
            if (string.IsNullOrWhiteSpace(p.Checksum)) return false;
            string actual = await ComputeSha256Async(zipPath, ct).ConfigureAwait(false);
            if (string.Equals(actual, p.Checksum.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
            TryDelete(zipPath);        // 壞檔一定要刪，否則下一輪會拿它續傳（與套用階段同原則）
            TryDeleteParts(zipPath);
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    /// <summary>
    /// 第九階段預下載：只把補丁下載到暫存並校驗，不解壓/合併/寫 version.txt/重套漢化。
    /// 成功回 true（含全部已預下載），成功後不清暫存（補丁留給正式更新；
    /// 7 天回收與更新成功後清理照舊）。與 ApplyPatchesAsync 共用 _cts/IsRunning/Cancel，
    /// 兩者互斥；正式更新開始前呼叫端應先 Cancel() 並等本方法返回（部分進度可續傳）。
    /// </summary>
    public static async Task<bool> DownloadPatchesOnlyAsync(List<GamePatchInfo> patches, string rootDir)
    {
        if (_cts != null) return false;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var gameDir = GameService.ResolveGameDir(rootDir);
        var tmpRoot = TempRootFor(gameDir);
        try
        {
            ValidatePatches(patches);
            var plan = await DownloadPatchesCoreAsync(patches, tmpRoot, ct, allowSkipDownloaded: true)
                .ConfigureAwait(false);

            // 下載後逐檔校驗（與套用階段同規則）：checksum 必備，比 SHA256，不符刪檔並失敗。
            // 先在預下載階段抓壞檔，正式更新就不會套到一半才爆。
            for (int i = 0; i < patches.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var p = patches[i];
                var zipPath = plan.ZipPaths[i];
                Report(new ProgressInfo
                {
                    Phase = Phase.Validating,
                    CurrentVersion = p.Version,
                    Current = i + 1,
                    Total = patches.Count,
                    OverallDone = plan.BaseDone[i] + plan.PkgBytes[i],
                    OverallTotal = plan.AllTotal,
                });
                if (!File.Exists(zipPath) || new FileInfo(zipPath).Length == 0)
                    throw new IOException(DboStrings.F("ErrPatchEmpty", p.Version));
                {
                    string actual = await ComputeSha256Async(zipPath, ct).ConfigureAwait(false);
                    if (!string.Equals(actual, p.Checksum.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(zipPath);
                        TryDeleteParts(zipPath);
                        throw new IOException(DboStrings.F("ErrChecksum", p.Version));
                    }
                }
            }

            Report(new ProgressInfo
            {
                Phase = Phase.Done,
                CurrentVersion = patches.Count > 0 ? patches[^1].Version : "",
                Detail = DboStrings.Get(DboStrings.Keys.PreDownloadDoneDetail),
            });
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Report(new ProgressInfo { Phase = Phase.Cancelled });
            return false;
        }
        catch (Exception ex)
        {
            Report(new ProgressInfo { Phase = Phase.Failed, Detail = ex.Message });
            return false;
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    private static void Report(ProgressInfo pi) => ProgressChanged?.Invoke(pi);

    /// <summary>
    /// 開啟補丁檔。若被另一個啟動器實例佔用（兩個視窗同時更新會互搶同一個 patch 檔），
    /// 先等它一下；真的等不到才丟出看得懂的訊息，而不是「all download sources failed」。
    /// </summary>
    private static async Task<FileStream> OpenPatchFileAsync(string path, FileMode mode, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Exception? last = null;
        for (int i = 0; i < 20; i++)
        {
            try
            {
                return new FileStream(path, mode, FileAccess.Write, FileShare.None);
            }
            catch (IOException ex)
            {
                last = ex;
                try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
            }
        }
        var lockEx = new IOException(DboStrings.F("ErrPatchLocked", Path.GetFileName(path)), last);
        lockEx.Data["PatchLocked"] = true;
        throw lockEx;
    }

    /// <summary>清掉超過 7 天沒動的續傳暫存檔，避免 %TEMP% 愈積愈大。</summary>
    private static void CleanupStalePatches(string tmpRoot)
    {
        try
        {
            // 含整檔（patch_x.zip）、分段殘檔（patch_x.zip.partN）與合併暫存（.merging）
            foreach (var f in Directory.GetFiles(tmpRoot))
            {
                if (!Path.GetFileName(f).StartsWith("patch_", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(7))
                        File.Delete(f);
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// 更新「成功套用完成」後清理暫存：patch_*.zip、解壓目錄 v*，
    /// 連同空的 patches / DBOZeroLauncher 資料夾一起收掉。
    /// （取消或失敗時不清，保留續傳進度；那些由 7 天回收規則兜底。）
    /// </summary>
    private static void CleanupTempAfterUpdate(string tmpRoot)
    {
        try
        {
            foreach (var f in Directory.GetFiles(tmpRoot, "patch_*.zip"))
            {
                try { File.Delete(f); } catch { }
            }
            foreach (var f in Directory.GetFiles(tmpRoot, "patch_*.zip.*"))
            {
                try { File.Delete(f); } catch { }   // .partN / .merging / .etag / .total sidecar
            }
            foreach (var d in Directory.GetDirectories(tmpRoot, "v*"))
            {
                try { Directory.Delete(EnsureInside(tmpRoot, d), true); } catch { }
            }

            // 空目錄一併移除（patches → 上一層 DBOZeroLauncher）
            try
            {
                if (Directory.Exists(tmpRoot) && Directory.GetFileSystemEntries(tmpRoot).Length == 0)
                    Directory.Delete(tmpRoot);
            }
            catch { }

            var parent = Path.GetDirectoryName(tmpRoot);
            try
            {
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) &&
                    Directory.GetFileSystemEntries(parent).Length == 0)
                    Directory.Delete(parent);
            }
            catch { }
        }
        catch { }
    }

    /// <summary>
    /// 可續傳下載（多候選來源）：優先用鏡像、鏡像徹底失敗再回退官方。
    /// 單一來源重試耗盡後自動切下一個候選；切換候選時清空殘留部分檔（不同源未必是同一檔）。
    /// 回傳檔案總大小（未知回 0）。
    /// </summary>
    private static async Task<long> DownloadFileResumableAsync(List<RouteEndpoint> endpoints, string destPath, string version, int current, int total, CancellationToken ct, long baseDone = 0, long allTotal = 0, string checksum = "")
    {
        if (endpoints == null || endpoints.Count == 0)
            throw new ArgumentException(DboStrings.T("ErrNoUrl"));
        if (string.IsNullOrWhiteSpace(checksum))
            throw new InvalidDataException($"refusing patch v{version}: no SHA256 checksum");

        Exception? lastErr = null;
        for (int u = 0; u < endpoints.Count; u++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!UpdateService.IsHttpsUrl(endpoints[u].Url))
                    throw new InvalidDataException($"refusing non-https download endpoint for v{version}");
                // 切到下一個候選來源時，刪除可能的殘留部分檔（不同來源未必是同一個檔，留著會拼出壞 zip）。
                // 唯一例外：低速換線（SlowSourceException）保留殘檔，下一條線路可以接著續傳。
                if (u > 0 && lastErr is not SlowSourceException)
                {
                    TryDelete(destPath);
                    TryDeleteParts(destPath);
                }
                bool hasFallback = u < endpoints.Count - 1;
                // 換線只在檔案邊界：整檔（含分段）同路線，失敗/低速才換下一條路線續傳。
                long size = await DownloadSingleAsync(endpoints[u], destPath, version, current, total, ct, u, baseDone, allTotal, hasFallback).ConfigureAwait(false);
                // 逐來源校驗：checksum 不符換下一個來源重下，不整輪失敗（同 RepairService 寫法）。
                string actual = await ComputeSha256Async(destPath, ct).ConfigureAwait(false);
                if (!string.Equals(actual, checksum.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(destPath);
                    TryDeleteParts(destPath);
                    throw new IOException(DboStrings.F("ErrChecksum", version));
                }
                RouteOptimizationService.ReportSuccess(endpoints[u].Route.Id);
                return size;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                RouteOptimizationService.ReportFailure(endpoints[u].Route.Id, ex);
                lastErr = ex; // 嘗試下一條路線（鏡像/proxy 失敗 → 官方直連兜底）
            }
        }
        // 補丁檔被別的啟動器實例鎖住時，直接把它自己的訊息往上拋（訊息已經是中文化過的說明），
        // 不要再包一層「所有下載來源都失敗」。
        if (lastErr is IOException io && io.Data.Contains("PatchLocked"))
            throw new IOException(io.Message);

        throw new IOException(DboStrings.F("ErrAllSources", lastErr?.Message ?? "unknown"));
    }

    /// <summary>
    /// 單一來源可續傳下載：HTTP Range 從中斷處續傳；遇到 429/503/502/504 依 Retry-After 退避重試；
    /// 超過 <see cref="StallMs"/> 沒收到任何位元組視為停滯並重試。每次重試都從實際檔案大小續傳。
    /// 回傳檔案總大小（未知回 0）。
    /// </summary>
    private static async Task<long> DownloadSingleAsync(RouteEndpoint endpoint, string destPath, string version, int current, int total, CancellationToken ct, int sourceIndex, long baseDone = 0, long allTotal = 0, bool hasFallback = false)
    {
        string url = endpoint.Url;
        const int MaxAttempts = 6;
        const int StallMs = 20_000;

        var (headTotal, headETag) = await GetHeadInfoAsync(endpoint, ct).ConfigureAwait(false); // headTotal -1 未知

        // 第九階段：已完整下載（預下載命中、或上次下載完但套用前被取消）：
        // 大小與伺服器一致就直接完成，不要進續傳邏輯把完整檔刪掉重下
        // （existing >= headTotal 的刪除只該處理「殘檔比檔案大」）。
        // 內容正確性由呼叫端逐來源 SHA256 校驗把關（checksum 必備，不符換來源重下）；
        // forceRedownload 時呼叫端已先刪檔，不會走到這個捷徑。
        long existingComplete = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
        if (headTotal > 0 && existingComplete == headTotal)
        {
            Report(new ProgressInfo
            {
                Phase = Phase.Downloading,
                CurrentVersion = version,
                Current = current,
                Total = total,
                BytesDone = headTotal,
                BytesTotal = headTotal,
                OverallDone = baseDone + headTotal,
                OverallTotal = allTotal,
            });
            return headTotal;
        }

        // 大檔改走「分段並行」：把檔案切成 N 段、每段一條連接同時下載。
        // 單連接被限流時（網吧常見 40 KB/s），8 條連接可以直接把吞吐拉起來。
        if (headTotal >= SegmentedThresholdBytes)
        {
            int streams = StreamCountFor(headTotal);
            try
            {
                return await DownloadSegmentedAsync(endpoint, destPath, headTotal, version, current, total, ct,
                    baseDone, allTotal, streams, hasFallback, headETag).ConfigureAwait(false);
            }
            catch (RangeUnsupportedException)
            {
                // 伺服器忽略 Range（回 200）→ 清掉分段殘檔，掉回下面單連接續傳
                foreach (var part in PartPathsFor(destPath, streams)) TryDelete(part);
                TryDelete(PartStagingPath(destPath));
            }
        }

        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // 每次重試都從實際檔案大小續傳（檔案可能已有部分內容）
            long existing = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
            if (headTotal > 0 && existing > headTotal) { TryDelete(destPath); existing = 0; }

            long finalTotal = headTotal;
            try
            {
                using var client = RouteHttpClientFactory.Create(endpoint.Route);   // stage10：本檔案路線的出口
                // 自行管控逾時：連線/收頭 30s，下載過程靠停滯看門狗，不再用單一總逾時殺掉大檔
                client.Timeout = Timeout.InfiniteTimeSpan;

                // 殘檔 >= 伺服器總長度（上次下載到一半被截斷/檔案變小）→ 直接重下，避免 416
                if (existing > 0 && headTotal > 0 && existing >= headTotal)
                {
                    TryDelete(destPath);
                    existing = 0;
                }

                var req = new HttpRequestMessage(HttpMethod.Get, url);
                string? savedETag = ReadETagTag(destPath);
                if (existing > 0)
                {
                    req.Headers.Range = new RangeHeaderValue(existing, null);
                    // 跨來源/跨次續傳：帶 If-Range，檔案已換版時伺服器回 200 整檔，
                    // 下方邏輯會刪殘檔重下，不會把新舊兩版拼在一起。
                    if (!string.IsNullOrEmpty(savedETag) &&
                        System.Net.Http.Headers.EntityTagHeaderValue.TryParse(savedETag, out var ifRangeTag))
                        req.Headers.IfRange = new RangeConditionHeaderValue(ifRangeTag);
                }

                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(30));
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                    .ConfigureAwait(false);

                                // 416：續傳位置超過伺服器實際檔案大小（殘檔比檔案還大）→ 刪掉重下
                if ((int)resp.StatusCode == 416)
                {
                    resp.Dispose();
                    TryDelete(destPath);
                    existing = 0;
                    continue;
                }

                // 限流 / 網關錯誤：依 Retry-After 退避後重試（從 existing 續傳）
                if ((int)resp.StatusCode == 429
                    || resp.StatusCode == HttpStatusCode.ServiceUnavailable   // 503
                    || resp.StatusCode == HttpStatusCode.GatewayTimeout        // 504
                    || resp.StatusCode == HttpStatusCode.BadGateway)           // 502
                {
                    int wait = ComputeRetryDelay(resp, attempt);
                    resp.Dispose();
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }

                resp.EnsureSuccessStatusCode();

                bool partial = resp.StatusCode == HttpStatusCode.PartialContent; // 206
                long serverLen = resp.Content.Headers.ContentLength ?? 0;
                string? respETag = resp.Headers.ETag?.ToString();
                if (partial)
                {
                    // 續傳驗證：Content-Range 起點必須等於殘檔大小、總長須與 HEAD 一致、
                    // ETag 不可與殘檔所屬版本不同；任一不符刪殘檔整檔重下，不拼壞檔。
                    var cr = resp.Content.Headers.ContentRange;
                    bool rangeOk = cr == null || cr.From == null || cr.From == existing;
                    bool totalOk = cr?.Length == null || headTotal <= 0 || cr.Length == headTotal;
                    bool etagOk = string.IsNullOrEmpty(savedETag) || string.IsNullOrEmpty(respETag) ||
                                  string.Equals(savedETag, respETag, StringComparison.Ordinal);
                    if (!rangeOk || !totalOk || !etagOk)
                    {
                        resp.Dispose();
                        TryDelete(destPath);
                        TryDeleteParts(destPath);
                        continue;
                    }
                    // 206 的 Content-Length 是剩餘位元組，總長需從 Content-Range 解析
                    finalTotal = ParseContentRangeTotal(resp) ?? (existing + serverLen);
                }
                else
                {
                    // 伺服器忽略 Range（或 If-Range 不符）→ 重新下載
                    if (existing > 0) { TryDelete(destPath); existing = 0; }
                    finalTotal = serverLen;
                }
                if (!string.IsNullOrEmpty(respETag)) WriteETagTag(destPath, respETag);
                if (finalTotal <= 0) finalTotal = headTotal;

                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = await OpenPatchFileAsync(
                    destPath,
                    (existing > 0 && partial) ? FileMode.Append : FileMode.Create,
                    ct).ConfigureAwait(false);

                // 每 80KB 回報一次會讓 UI 佇列被灌爆（多個補丁並行時更慘），
                // 這裡節流到約每 120ms 一次；檔案結束時再補一次最終值。
                var reportClock = System.Diagnostics.Stopwatch.StartNew();
                // 低速換線窗口：每 5 秒結算一次本線路平均速率
                var slowClock = System.Diagnostics.Stopwatch.StartNew();
                long slowBytes = 0;

                var buf = new byte[81920];
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var readTask = src.ReadAsync(buf, 0, buf.Length, ct);
                    var stallTask = Task.Delay(StallMs, ct);
                    var finished = await Task.WhenAny(readTask, stallTask).ConfigureAwait(false);
                    if (finished == stallTask)
                    {
                        _ = readTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        throw new IOException(DboStrings.T("ErrStalled"));
                    }
                    int n = await readTask.ConfigureAwait(false);
                    if (n == 0) break; // 正常結束
                    await fs.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                    existing += n;
                    slowBytes += n;
                    if (reportClock.ElapsedMilliseconds >= 120)
                    {
                        reportClock.Restart();
                        Report(new ProgressInfo
                        {
                            Phase = Phase.Downloading,
                            CurrentVersion = version,
                            Current = current,
                            Total = total,
                            BytesDone = existing,
                            BytesTotal = finalTotal,
                            OverallDone = baseDone + existing,
                            OverallTotal = allTotal,
                        });
                    }

                    // 低速換線：還有備用線路，且這 5 秒平均低於 30 KB/s → 直接換下一條（保留已下載進度）。
                    // 使用者自己限速到 30 KB/s 以下時速率本來就低，不可誤判成線路被限流而一直換線。
                    if (hasFallback && slowClock.ElapsedMilliseconds >= SlowWindowMs)
                    {
                        if (DownloadThrottle.Shared.LimitsBelowOrAt(SlowBytesPerSecond))
                        {
                            // 使用者限速中：不判定，並重置窗口，免得之後調高限速時
                            // 把限速期間的低速率算進新窗口而誤判換線。
                            slowClock.Restart();
                            slowBytes = 0;
                        }
                        else
                        {
                            double bps = slowBytes / Math.Max(0.001, slowClock.Elapsed.TotalSeconds);
                            if (bps < SlowBytesPerSecond)
                                throw new SlowSourceException(url, (long)bps);
                            slowClock.Restart();
                            slowBytes = 0;
                        }
                    }

                    // 全域下載限速（stage8）：寫檔與進度回報後、讀下一塊前等額度；
                    // 已收滿總長度就不等（最後一塊不用白等）。0 = 不限速，立即返回。
                    if (finalTotal <= 0 || existing < finalTotal)
                        await DownloadThrottle.Shared.WaitAsync(n, ct).ConfigureAwait(false);
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);

                // 收尾補報一次，確保這條補丁的進度條真的走到滿
                Report(new ProgressInfo
                {
                    Phase = Phase.Downloading,
                    CurrentVersion = version,
                    Current = current,
                    Total = total,
                    BytesDone = existing,
                    BytesTotal = finalTotal > 0 ? finalTotal : existing,
                    OverallDone = baseDone + existing,
                    OverallTotal = allTotal,
                });

                if (finalTotal > 0 && existing != finalTotal)
                    throw new IOException(DboStrings.F("ErrSizeMismatch", existing, finalTotal));

                return finalTotal;
            }
            catch (SlowSourceException) { throw; }   // 低速換線：立刻交上層換來源，不在本來源重試
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) when (attempt < MaxAttempts - 1)
            {
                // 其餘錯誤（網路抖動、停滯、收頭逾時、長度不符）→ 退避後續傳重試；
                // 收頭逾時的 OperationCanceledException 不是使用者取消，走這裡重試/換線。
                await Task.Delay(1000 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
        throw new IOException(DboStrings.F("ErrRetryFailed", url));
    }

    /// <summary>HEAD 取得檔案總大小與 ETag（拿不到回 -1 / null）。ETag 供跨來源續傳驗證。</summary>
    private static async Task<(long Length, string? ETag)> GetHeadInfoAsync(RouteEndpoint endpoint, CancellationToken ct)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                using var client = RouteHttpClientFactory.Create(endpoint.Route, TimeSpan.FromSeconds(15));
                var req = new HttpRequestMessage(HttpMethod.Head, endpoint.Url);
                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.OK && resp.Content.Headers.ContentLength is { } len)
                    return (len, resp.Headers.ETag?.ToString());
                return (-1, null); // 不支援 HEAD 或無長度
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                // 含 HEAD 逾時（非使用者取消）：重試，耗盡回未知交給 GET 流程判斷
                if (i == 2) return (-1, null);
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        return (-1, null);
    }

    /// <summary>殘檔所屬版本的 ETag 標籤（destPath + ".etag"），跨來源續傳前比對。</summary>
    private static string ETagTagPath(string destPath) => destPath + ".etag";

    private static string? ReadETagTag(string destPath)
    {
        try
        {
            string p = ETagTagPath(destPath);
            return File.Exists(p) ? File.ReadAllText(p).Trim() : null;
        }
        catch { return null; }
    }

    private static void WriteETagTag(string destPath, string etag)
    {
        try { File.WriteAllText(ETagTagPath(destPath), etag); } catch { }
    }

    /// <summary>從 Content-Range（bytes start-end/total）解析總大小。</summary>
    private static long? ParseContentRangeTotal(HttpResponseMessage resp)
    {
        if (resp.Content.Headers.ContentRange is { Length: { } len })
            return len;
        return null;
    }

    /// <summary>依 Retry-After 計算退避毫秒（無則線性成長，封頂 30s）。</summary>
    private static int ComputeRetryDelay(HttpResponseMessage resp, int attempt)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra != null)
        {
            if (ra.Delta is { } d) return (int)Math.Min(d.TotalMilliseconds, 30_000);
            if (ra.Date is { } date) return (int)Math.Max(0, Math.Min((date - DateTimeOffset.UtcNow).TotalMilliseconds, 30_000));
        }
        return 2000 * (attempt + 1);
    }

    /// <summary>串流算 SHA256（大補丁不會整檔讀進記憶體）。</summary>
    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        await using var fs = File.OpenRead(path);
        var hash = await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    // ===== 分段並行下載 =====

    /// <summary>伺服器不支援 Range（對分段請求回 200 整檔）時拋出，讓上層退回單連接。</summary>
    private sealed class RangeUnsupportedException : IOException
    {
        public RangeUnsupportedException() : base("range-not-supported") { }
    }

    /// <summary>線路被限流（持續低於 30 KB/s）時拋出；上層據此換下一條線路，殘檔保留續傳。</summary>
    private sealed class SlowSourceException : IOException
    {
        public readonly long Bps;
        public SlowSourceException(string url, long bps)
            : base($"slow-source: {bps} B/s at {url}") { Bps = bps; }
    }

    private static string[] PartPathsFor(string destPath, int streams)
    {
        var parts = new string[streams];
        for (int i = 0; i < streams; i++) parts[i] = destPath + ".part" + i;
        return parts;
    }

    private static string PartStagingPath(string destPath) => destPath + ".merging";

    /// <summary>記錄分段下載對應的檔案總大小，換線續傳前用來判斷殘檔是否屬於同一個檔。</summary>
    private static string TotalTagPath(string destPath) => destPath + ".total";

    /// <summary>
    /// 分段並行下載：切成 <paramref name="streams"/> 段，每段一條連接（HTTP Range）同時拉，
    /// 各自可續傳在自己的 .partN 檔；全部到齊後合併成 destPath。
    /// 進度由單一 ticker 每 120ms 回報所有段的合計，數字仍單調遞增。
    /// </summary>
    private static async Task<long> DownloadSegmentedAsync(RouteEndpoint endpoint, string destPath, long total,
        string version, int current, int totalPatches, CancellationToken ct, long baseDone, long allTotal, int streams, bool hasFallback = false,
        string? headETag = null)
    {
        string url = endpoint.Url;
        var parts = PartPathsFor(destPath, streams);

        // 換線後續傳安全檢查：殘檔若屬於不同大小/不同 ETag 的檔案（別條線路版本不同），全部作廢重下
        var totalTag = TotalTagPath(destPath);
        try
        {
            bool stale = false;
            if (File.Exists(totalTag))
            {
                long saved = long.TryParse(File.ReadAllText(totalTag).Trim(), out var v) ? v : -1;
                if (saved > 0 && saved != total) stale = true;
            }
            string? savedETag = ReadETagTag(destPath);
            if (!string.IsNullOrEmpty(savedETag) && !string.IsNullOrEmpty(headETag) &&
                !string.Equals(savedETag, headETag, StringComparison.Ordinal))
                stale = true;
            if (stale)
            {
                foreach (var p in parts) TryDelete(p);
                TryDelete(destPath);
                TryDelete(totalTag);
                TryDelete(ETagTagPath(destPath));
            }
            File.WriteAllText(totalTag, total.ToString());
            if (!string.IsNullOrEmpty(headETag)) WriteETagTag(destPath, headETag);
        }
        catch { }

        long[] segLen = new long[streams];
        long chunk = total / streams;
        for (int i = 0; i < streams; i++)
            segLen[i] = (i == streams - 1) ? total - chunk * (streams - 1) : chunk;

        // 舊單連接模式留下的殘檔 → 依段長拆進 .partN，接著續傳而不是整檔重下
        bool anyPart = false;
        foreach (var p in parts) if (File.Exists(p)) { anyPart = true; break; }
        if (!anyPart && File.Exists(destPath))
            MigrateToParts(destPath, parts, segLen, total);

        long[] segDone = new long[streams];
        for (int i = 0; i < streams; i++)
        {
            long have = File.Exists(parts[i]) ? new FileInfo(parts[i]).Length : 0;
            if (have > segLen[i]) { TryDelete(parts[i]); have = 0; }
            segDone[i] = have;
        }

        Report(new ProgressInfo
        {
            Phase = Phase.Downloading,
            CurrentVersion = version,
            Current = current,
            Total = totalPatches,
            BytesDone = SumSegDone(segDone),
            BytesTotal = total,
            OverallDone = baseDone + SumSegDone(segDone),
            OverallTotal = allTotal,
            Streams = streams,
        });

        using var stopTicker = new CancellationTokenSource();
        // innerCts 連結外部 ct：使用者取消能即時停下所有分段；
        // 低速換線則由 ticker 單獨 Cancel innerCts（外部 ct 未取消）區分。
        using var innerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inner = innerCts.Token;
        long slowAnchor = SumSegDone(segDone);
        var slowClock = System.Diagnostics.Stopwatch.StartNew();
        long? slowBps = null;

        var ticker = Task.Run(async () =>
        {
            while (!stopTicker.IsCancellationRequested)
            {
                try { await Task.Delay(120, stopTicker.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                long done = SumSegDone(segDone);
                if (done > total) done = total;
                Report(new ProgressInfo
                {
                    Phase = Phase.Downloading,
                    CurrentVersion = version,
                    Current = current,
                    Total = totalPatches,
                    BytesDone = done,
                    BytesTotal = total,
                    OverallDone = baseDone + done,
                    OverallTotal = allTotal,
                    Streams = streams,
                });

                // 低速換線：所有分段合計 5 秒平均低於 30 KB/s（被限流的典型特徵）→ 中止本線路換下一條。
                // 使用者自己限速到 30 KB/s 以下時不判定（速率低是設定造成的，不是線路問題）。
                if (hasFallback && slowClock.ElapsedMilliseconds >= SlowWindowMs
                    && DownloadThrottle.Shared.LimitsBelowOrAt(SlowBytesPerSecond))
                {
                    // 使用者限速中：不判定，並重置窗口（理由同單連接路徑）。
                    slowAnchor = done;
                    slowClock.Restart();
                }
                else if (hasFallback && slowClock.ElapsedMilliseconds >= SlowWindowMs)
                {
                    double bps = (done - slowAnchor) / Math.Max(0.001, slowClock.Elapsed.TotalSeconds);
                    if (bps < SlowBytesPerSecond)
                    {
                        slowBps = (long)bps;
                        innerCts.Cancel();
                        return;
                    }
                    slowAnchor = done;
                    slowClock.Restart();
                }
            }
        }, stopTicker.Token);

        try
        {
            var segTasks = new Task[streams];
            long offset = 0;
            for (int i = 0; i < streams; i++)
            {
                int idx = i;
                long start = offset;
                long end = offset + segLen[i] - 1;
                offset += segLen[i];
                segTasks[idx] = Task.Run(() => DownloadSegmentAsync(endpoint, parts[idx], start, end, total, headETag, segDone, idx, inner), inner);
            }
            await Task.WhenAll(segTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && slowBps is not null)
        {
            throw new SlowSourceException(url, slowBps.Value);
        }
        finally
        {
            stopTicker.Cancel();
            try { await ticker.ConfigureAwait(false); } catch { }
        }

        // 合併（只取每段應有的長度，伺服器多給的尾端不會混進來）
        MergeParts(destPath, parts, segLen);
        foreach (var p in parts) TryDelete(p);
        TryDelete(TotalTagPath(destPath));

        long finalLen = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
        if (finalLen != total)
            throw new IOException(DboStrings.F("ErrSizeMismatch", finalLen, total));

        Report(new ProgressInfo
        {
            Phase = Phase.Downloading,
            CurrentVersion = version,
            Current = current,
            Total = totalPatches,
            BytesDone = total,
            BytesTotal = total,
            OverallDone = baseDone + total,
            OverallTotal = allTotal,
            Streams = streams,
        });
        return total;
    }

    private static long SumSegDone(long[] segDone)
    {
        long sum = 0;
        for (int i = 0; i < segDone.Length; i++) sum += Volatile.Read(ref segDone[i]);
        return sum;
    }

    /// <summary>單一段的下載：從 start 拉到位元組 end（含），寫進自己的 .partN，可續傳、可退避重試。</summary>
    private static async Task DownloadSegmentAsync(RouteEndpoint endpoint, string partPath, long start, long end,
        long total, string? expectedETag, long[] segDone, int index, CancellationToken ct)
    {
        const int MaxAttempts = 6;
        const int StallMs = 20_000;
        long len = end - start + 1;
        long have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (have > len) { TryDelete(partPath); have = 0; }
        Interlocked.Exchange(ref segDone[index], have);

        for (int attempt = 0; attempt < MaxAttempts && have < len; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var client = RouteHttpClientFactory.Create(endpoint.Route);   // stage10：整檔同路線，分段不中途換線
                client.Timeout = Timeout.InfiniteTimeSpan;

                var req = new HttpRequestMessage(HttpMethod.Get, endpoint.Url);
                req.Headers.Range = new RangeHeaderValue(start + have, end);

                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(30));
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                    .ConfigureAwait(false);

                // 416：這段的位置超過伺服器檔案長度 → 該段重下
                if ((int)resp.StatusCode == 416)
                {
                    resp.Dispose();
                    TryDelete(partPath);
                    have = 0;
                    Interlocked.Exchange(ref segDone[index], 0);
                    continue;
                }

                if ((int)resp.StatusCode == 429
                    || resp.StatusCode == HttpStatusCode.ServiceUnavailable
                    || resp.StatusCode == HttpStatusCode.GatewayTimeout
                    || resp.StatusCode == HttpStatusCode.BadGateway)
                {
                    int wait = ComputeRetryDelay(resp, attempt);
                    resp.Dispose();
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }

                // 200 = 伺服器忽略 Range → 這台不適合分段，交給上層退回單連接
                if (resp.StatusCode == HttpStatusCode.OK)
                    throw new RangeUnsupportedException();

                resp.EnsureSuccessStatusCode();

                // 續傳驗證：Content-Range 起訖/總長與 ETag 必須與請求及 HEAD 一致，
                // 不符表示殘檔屬於另一版檔案 → 該段作廢重下，不拼壞檔。
                var cr = resp.Content.Headers.ContentRange;
                string? respETag = resp.Headers.ETag?.ToString();
                bool rangeOk = cr == null ||
                    ((cr.From == null || cr.From == start + have) &&
                     (cr.To == null || cr.To == end) &&
                     (cr.Length == null || cr.Length == total));
                bool etagOk = string.IsNullOrEmpty(expectedETag) || string.IsNullOrEmpty(respETag) ||
                              string.Equals(expectedETag, respETag, StringComparison.Ordinal);
                if (!rangeOk || !etagOk)
                {
                    resp.Dispose();
                    TryDelete(partPath);
                    have = 0;
                    Interlocked.Exchange(ref segDone[index], 0);
                    continue;
                }

                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = await OpenPatchFileAsync(partPath, have > 0 ? FileMode.Append : FileMode.Create, ct)
                    .ConfigureAwait(false);

                var buf = new byte[81920];
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var readTask = src.ReadAsync(buf, 0, buf.Length, ct);
                    var stallTask = Task.Delay(StallMs, ct);
                    var finished = await Task.WhenAny(readTask, stallTask).ConfigureAwait(false);
                    if (finished == stallTask)
                    {
                        _ = readTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        throw new IOException(DboStrings.T("ErrStalled"));
                    }
                    int n = await readTask.ConfigureAwait(false);
                    if (n == 0) break;
                    int readBytes = n;   // 限速按實際收到的位元組算（截掉的尾端也佔了流量）
                    if (have + n > len) n = (int)(len - have);   // 伺服器多給就截掉
                    await fs.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                    have += n;
                    Interlocked.Exchange(ref segDone[index], have);
                    if (have >= len) break;
                    // 全域下載限速（stage8）：所有分段共用同一個額度池，總量受限而非每段各一份。
                    await DownloadThrottle.Shared.WaitAsync(readBytes, ct).ConfigureAwait(false);
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (RangeUnsupportedException) { throw; }
            // ct 是 inner token：使用者取消或低速換線都經它進來，往上拋由上層區分；
            // 收頭逾時（headerCts 到期、inner 未取消）不是取消，走下方重試。
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) when (attempt < MaxAttempts - 1)
            {
                await Task.Delay(1000 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }

        if (have != len)
            throw new IOException(DboStrings.F("ErrSizeMismatch", have, len));
        Interlocked.Exchange(ref segDone[index], len);
    }

    /// <summary>把舊的整檔殘檔依段長拆進各 .partN（升級後第一次跑分段時接續舊進度）。</summary>
    private static void MigrateToParts(string destPath, string[] parts, long[] segLen, long total)
    {
        try
        {
            long existing = new FileInfo(destPath).Length;
            if (existing <= 0 || existing > total) { TryDelete(destPath); return; }

            using var src = File.OpenRead(destPath);
            var buf = new byte[81920];
            long pos = 0;
            for (int i = 0; i < parts.Length && pos < existing; i++)
            {
                long take = Math.Min(segLen[i], existing - pos);
                if (take <= 0) break;
                using var dst = new FileStream(parts[i], FileMode.Create, FileAccess.Write, FileShare.None);
                long copied = 0;
                while (copied < take)
                {
                    int want = (int)Math.Min(buf.Length, take - copied);
                    int n = src.Read(buf, 0, want);
                    if (n <= 0) break;
                    dst.Write(buf, 0, n);
                    copied += n;
                    pos += n;
                }
            }
            TryDelete(destPath);
        }
        catch
        {
            // 遷移失敗（殘檔被鎖或讀不完整）→ 清掉 parts，整檔重下，不留半套狀態
            foreach (var p in parts) TryDelete(p);
            TryDelete(destPath);
        }
    }

    /// <summary>依段長合併各 .partN 成完整檔（先寫暫存再換名，避免中途失敗留下殘缺主檔）。</summary>
    private static void MergeParts(string destPath, string[] parts, long[] segLen)
    {
        string staging = PartStagingPath(destPath);
        TryDelete(staging);

        using (var output = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buf = new byte[81920];
            for (int i = 0; i < parts.Length; i++)
            {
                using var input = File.OpenRead(parts[i]);
                long copied = 0;
                while (copied < segLen[i])
                {
                    int want = (int)Math.Min(buf.Length, segLen[i] - copied);
                    int n = input.Read(buf, 0, want);
                    if (n <= 0) break;
                    output.Write(buf, 0, n);
                    copied += n;
                }
            }
        }

        TryDelete(destPath);
        File.Move(staging, destPath);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>刪掉這個 zip 的所有分段殘檔（.part0..N 與 .merging）。</summary>
    private static void TryDeleteParts(string destPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                foreach (var f in Directory.GetFiles(dir, Path.GetFileName(destPath) + ".part*"))
                    TryDelete(f);
            }
        }
        catch { }
        TryDelete(PartStagingPath(destPath));
        TryDelete(ETagTagPath(destPath));
        TryDelete(TotalTagPath(destPath));
    }

    /// <summary>
    /// 舊 .pak 封裝：客戶端改用 ZPK2（.zpki/.zpk）之後就不讀 .pak 了，
    /// 官方補丁裡若還夾著舊 pak，解壓與覆蓋一律跳過，避免白佔磁碟（一份資源十幾 GB）。
    /// </summary>
    private static bool IsLegacyPak(string name) =>
        name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase);

    /// <summary>解壓到暫存目錄；回傳被跳過的舊 .pak 條目數。</summary>
    private static int ExtractZip(string zipPath, string destDir)
    {
        int skippedPak = 0;
        using var zip = ZipFile.OpenRead(zipPath);
        var root = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var entry in zip.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(destDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // zip slip 防護
            if (string.IsNullOrEmpty(entry.Name)) continue;
            if (IsLegacyPak(entry.Name)) { skippedPak++; continue; }   // 舊 pak 不落地
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true); // 失敗即拋異常 → 更新中止，不靜默
        }
        return skippedPak;
    }

    private static void MergeDir(string srcDir, string destDir)
    {
        foreach (var dir in Directory.GetDirectories(srcDir, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(srcDir, destDir));
        foreach (var file in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            if (IsLegacyPak(file)) continue;   // 雙保險：解壓目錄若有殘留 pak 也不覆蓋進遊戲
            var target = file.Replace(srcDir, destDir);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyWithRetry(file, target);
        }
    }

    /// <summary>覆蓋檔案時若被執行中的程式鎖住（例如 Launcher Zero.exe / 遊戲）就等它一下，
    /// 等不到才用看得懂的訊息中止，而不是丟「being used by another process」。</summary>
    private static void CopyWithRetry(string src, string dst)
    {
        Exception? last = null;
        for (int i = 0; i < 10; i++)
        {
            try { File.Copy(src, dst, true); return; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                last = ex;
                System.Threading.Thread.Sleep(500);
            }
        }
        throw new IOException(DboStrings.F("ErrFileBusy", Path.GetFileName(dst)), last);
    }
}
