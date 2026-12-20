using System.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 一鍵修復：驗證遊戲完整性，缺少關鍵檔案時自動下載原版完整客戶端補齊，
/// 完成後再次驗證。串流下載（不佔記憶體）、解壓、覆蓋到遊戲目錄。
/// </summary>
public static class RepairService
{
    // stage10（子任務 B）：不再持有靜態 HttpClient（舊寫法只吃系統 proxy、
    // 不吃自訂 proxy/選定出口）。完整客戶端與補丁下載都經
    // RouteOptimizationService.OrderedEndpointsAsync 依路線 fallback，
    // 每條路線新建 client，換線只在檔案邊界發生。

    /// <summary>
    /// 只重新下載補丁覆蓋（Nyx「重新下載遊戲補丁」語義）：不下 4GB 完整客戶端。
    /// 依索引順序重下所有補丁，經 SHA256 校驗後解壓覆蓋回遊戲目錄。
    /// 回傳 Done / Partial。
    /// </summary>
    public static async Task<string> RepairByPatchesAsync(IProgress<double>? progress, CancellationToken ct = default)
    {
        var idx = await UpdateService.FetchGameIndex(ct).ConfigureAwait(false);
        if (idx == null || idx.Versions.Count == 0)
            throw new IOException("no patch index available");

        // Nyx 官方語義：修復＝重新下載「所有」補丁，不是只補最新一筆。
        // 逐筆下載→SHA256 校驗→解壓覆蓋→寫 version.txt；中途失敗時已套用的保留。
        var patches = idx.Versions
            .Where(v => v.Type != "full" && !string.IsNullOrWhiteSpace(v.Url))
            .ToList();
        if (patches.Count == 0)
            throw new IOException("index has no downloadable patch");

        progress?.Report(5.0);
        bool ok = await GameUpdateService
            .ApplyPatchesAsync(patches, GameService.RootDir, forceRedownload: true)
            .ConfigureAwait(false);

        return ok ? "Done" : "Partial";
    }

    /// <summary>
    /// 執行修復。progress 回報 0~100（下載+解壓合併）。
    /// 回傳狀態碼：NoNeed / Done / Partial（呼叫端負責翻譯）。
    /// </summary>
    public static async Task<string> RepairAsync(IProgress<double>? progress, CancellationToken ct = default)
    {
        var missing = GameService.Verify();
        if (missing.Length == 0)
            return "NoNeed";

        string tmpZip = Path.Combine(Path.GetTempPath(), "dbozero_repair_" + Guid.NewGuid().ToString("N") + ".zip");
        string tmpDir = Path.Combine(Path.GetTempPath(), "dbozero_repair_" + Guid.NewGuid().ToString("N"));

        try
        {
            // 完整客戶端 checksum 只能來自官方 https 索引的 full 條目；
            // 索引沒有 full 條目或沒給 checksum 就拒絕套用，不下載未校驗的整包。
            var idx = await UpdateService.FetchGameIndex(ct).ConfigureAwait(false);
            var full = idx?.Versions
                .Where(v => v.Type == "full")
                .OrderByDescending(v => Version.TryParse(v.Version, out var fv) ? fv : new Version(0, 0))
                .FirstOrDefault();
            if (full == null || string.IsNullOrWhiteSpace(full.Checksum))
                throw new IOException("refusing full-client repair: index provides no full-client SHA256 checksum");
            string fullUrl = string.IsNullOrWhiteSpace(full.Url) ? DboEndpoints.FullClient : full.Url;
            if (!UpdateService.IsHttpsUrl(fullUrl))
                throw new IOException("refusing non-https full-client URL");
            string fullChecksum = full.Checksum.Trim();

            // ① 串流下載完整客戶端（有進度，0~95）：優先鏡像、失敗回退官方
            var clientEndpoints = await RouteOptimizationService.OrderedEndpointsAsync(fullUrl, ct).ConfigureAwait(false);
            bool downloaded = false;
            Exception? lastEx = null;
            foreach (var endpoint in clientEndpoints)
            {
                try
                {
                    if (!UpdateService.IsHttpsUrl(endpoint.Url))
                        throw new IOException("refusing non-https full-client endpoint");
                    using var http = RouteHttpClientFactory.Create(endpoint.Route, TimeSpan.FromMinutes(60));
                    using (var resp = await http.GetAsync(endpoint.Url,
                               HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        long total = resp.Content.Headers.ContentLength ?? -1;
                        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                        await using var dst = File.Create(tmpZip);
                        var buf = new byte[81920];
                        long done = 0;
                        int n;
                        while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                            done += n;
                            if (total > 0)
                                progress?.Report(Math.Min(done * 95.0 / total, 95.0));
                            // 全域下載限速（stage8）；已收滿就不等最後一塊。
                            if (total <= 0 || done < total)
                                await DownloadThrottle.Shared.WaitAsync(n, ct).ConfigureAwait(false);
                        }
                    }
                    // 逐來源校驗：checksum 不符刪檔換下一個來源，不整輪失敗、不套用壞包。
                    string actual;
                    using (var fs = File.OpenRead(tmpZip))
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                        actual = Convert.ToHexString(await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false));
                    if (!string.Equals(actual, fullChecksum, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(tmpZip); } catch { }
                        throw new IOException("full-client SHA256 mismatch from this source");
                    }
                    RouteOptimizationService.ReportSuccess(endpoint.Route.Id);
                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;   // 使用者取消（含限速等待中取消）不可當成候選失敗去試下一條
                }
                catch (Exception ex)
                {
                    RouteOptimizationService.ReportFailure(endpoint.Route.Id, ex);
                    lastEx = ex; // 嘗試下一條路線（鏡像/proxy 失敗 → 官方直連兜底）
                    try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                }
            }
            if (!downloaded && (lastEx?.Message.Contains("404") == true)) throw new IOException("官方已撤下完整客戶端下載（404），請改用官方啟動器重新安裝遊戲");
            if (!downloaded)
                throw new IOException("download full client failed: " + (lastEx?.Message ?? "unknown"));

            // ② 解壓到臨時目錄（95~99.5）
            progress?.Report(96.0);
            ZipFile.ExtractToDirectory(tmpZip, tmpDir);

            // ③ 找到 DboClient.exe 所在層，複製到遊戲目錄
            string? clientDir = FindClientDir(tmpDir);
            if (clientDir == null)
                throw new InvalidDataException("壓縮包內找不到 DboClient.exe");
            progress?.Report(99.0);
            CopyAll(clientDir, GameService.GameDir);

            // ③.5 補齊啟動器標記檔（.client_arch / version.txt 不在原版 zip 內，
            // 不補的話 Verify 永遠缺這兩個檔 → 永遠回報 Partial）。
            // 完整包實際版號未知（通常是舊基底），version.txt 強制重置為 0.0，
            // 讓更新流程重新判斷並補齊所有補丁，絕不寫假最新版。
            // 寫入失敗會擲例外，不會回 Done。
            await EnsureMarkerFilesAsync(ct, forceResetVersion: true).ConfigureAwait(false);

            // ④ 再次驗證
            return GameService.Verify().Length == 0 ? "Done" : "Partial";
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        }
    }

    /// <summary>補齊啟動器標記檔：.client_arch（沿用目前架構設定）與 version.txt。
    /// forceResetVersion（完整包修復後）：實際版號未知，強制寫 0.0 讓更新流程重判，
    /// 不寫伺服器最新版冒充已更新。寫入失敗直接擲例外，呼叫端不會誤報 Done。</summary>
    private static Task EnsureMarkerFilesAsync(CancellationToken ct, bool forceResetVersion = false)
    {
        ct.ThrowIfCancellationRequested();
        // .client_arch：沿用目前架構設定（原版 zip 不含此檔）
        if (!File.Exists(GameService.ArchFile))
        {
            File.WriteAllText(GameService.ArchFile,
                string.IsNullOrEmpty(AppSettings.Current.ClientArch) ? "x32" : AppSettings.Current.ClientArch);
        }

        // version.txt：forceResetVersion、不存在、或內容不是 x.y.z（空白／亂碼）都要重寫。
        // 一律寫 0.0（格式合法、Verify 內容檢查會過，且低於所有補丁版號，
        // 更新流程會重新判斷需要套用的補丁）；不寫伺服器最新版——
        // 本地檔案未必真的到那一版，寫了會讓更新被跳過、遊戲停在舊檔。
        bool needVersion = forceResetVersion || !File.Exists(GameService.VersionFile);
        if (!needVersion)
        {
            try
            {
                string cur = File.ReadAllText(GameService.VersionFile).Trim();
                if (!System.Text.RegularExpressions.Regex.IsMatch(cur, @"^\d+\.\d+(\.\d+)?$"))
                    needVersion = true;
            }
            catch { needVersion = true; }
        }
        if (needVersion)
            File.WriteAllText(GameService.VersionFile, "0.0");
        return Task.CompletedTask;
    }

    // ===================== 只補缺少的檔案（不下整包補丁） =====================

    /// <summary>修復計畫：把 Verify 的缺項分成「本地能補」「要從補丁抓」「補不回」三類。</summary>
    public sealed class RepairPlan
    {
        public string[] Missing = Array.Empty<string>();
        /// <summary>標記檔（version.txt / .client_arch）：本地寫一個就補好，不用下載。</summary>
        public List<string> MarkerFiles = new();
        /// <summary>真正的資源檔案（相對遊戲目錄），需要從補丁裡取。</summary>
        public List<string> DataFiles = new();
        /// <summary>無法用單一檔案補回的缺項（整包資源不足、索引整批不見等）。</summary>
        public List<string> Unfixable = new();
    }

    /// <summary>目前缺什麼、能不能只補這幾檔。純本地判斷，不連網。</summary>
    public static RepairPlan BuildPlan()
    {
        var plan = new RepairPlan();
        var missing = GameService.Verify();
        plan.Missing = missing;
        foreach (var raw in missing)
        {
            string rel = NormalizeMissing(raw);
            if (string.IsNullOrEmpty(rel)) continue;

            if (rel.Equals("version.txt", StringComparison.OrdinalIgnoreCase) ||
                rel.Equals(".client_arch", StringComparison.OrdinalIgnoreCase))
            {
                plan.MarkerFiles.Add(rel);
                continue;
            }
            if (rel.Contains('*') || rel.Equals("pack", StringComparison.OrdinalIgnoreCase))
            {
                plan.Unfixable.Add(raw);
                continue;
            }
            plan.DataFiles.Add(rel);
        }
        return plan;
    }

    /// <summary>把 Verify 的顯示字串（"DBOZero\pack\terrain0.zpk（檔案過小 …）"）還原成相對路徑。</summary>
    private static string NormalizeMissing(string raw)
    {
        int paren = raw.IndexOf('（');
        if (paren < 0) paren = raw.IndexOf('(');
        string s = (paren > 0 ? raw.Substring(0, paren) : raw).Trim();
        if (s.StartsWith(@"DBOZero\", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(@"DBOZero\".Length);
        return s.Replace('/', '\\').Trim();
    }

    /// <summary>補丁內的條目名與缺少的相對路徑是否同一個檔案（容忍有無前置資料夾）。</summary>
    private static bool SameFile(string entry, string rel)
    {
        string e = entry.Replace('\\', '/').Trim('/');
        string r = rel.Replace('\\', '/').Trim('/');
        if (e.Equals(r, StringComparison.OrdinalIgnoreCase)) return true;
        if (e.EndsWith("/" + r, StringComparison.OrdinalIgnoreCase)) return true;
        if (!r.Contains('/') && e.EndsWith("/" + r, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// 只補缺少的檔案：先本地補標記檔（零下載），剩下的資源檔用 Range 讀補丁目錄，
    /// 找出「含有這些檔案的最小補丁」，只下那幾個包、只解出缺的檔案。
    /// 找不到對應補丁的缺項保留在 Unfixable，不硬下整包。
    /// 回傳 Done / Partial。
    /// </summary>
    public static async Task<string> RepairMissingOnlyAsync(IProgress<double>? progress, CancellationToken ct = default)
    {
        var plan0 = BuildPlan();
        // ① 標記檔：本地直接寫，不花流量
        if (plan0.MarkerFiles.Count > 0)
            await EnsureMarkerFilesAsync(ct).ConfigureAwait(false);
        progress?.Report(1.0);

        var plan = BuildPlan();
        if (plan.Missing.Length == 0) return "Local";   // 只補了本地標記檔，沒動網路

        // 只是資源總量不足 / 索引整批不見 → 單檔補不回，交給呼叫端提示
        if (plan.DataFiles.Count == 0) return "Partial";

        var idx = await UpdateService.FetchGameIndex(ct).ConfigureAwait(false);
        if (idx == null || idx.Versions.Count == 0)
            throw new IOException("no patch index available");

        // 最新版優先：缺檔要從含有它的最新補丁取，拿到的是最新內容；
        // 大小升序會先命中舊小包，把舊版檔案補回去。同版才比大小。
        var patches = idx.Versions
            .Where(v => v.Type != "full" && !string.IsNullOrWhiteSpace(v.Url))
            .OrderByDescending(v => Version.TryParse(v.Version, out var pv) ? pv : new Version(0, 0))
            .ThenBy(v => UpdateService.ParseSizeMb(v.Size))
            .ToList();
        if (patches.Count == 0) throw new IOException("index has no downloadable patch");

        var remaining = new List<string>(plan.DataFiles);
        var todo = new List<(GamePatchInfo Patch, List<string> Files)>();

        // ② 只讀目錄（每個補丁幾十 KB 流量），決定每個缺檔要從哪個包取
        foreach (var p in patches)
        {
            ct.ThrowIfCancellationRequested();
            if (remaining.Count == 0) break;

            List<string> entries = new();
            if (!UpdateService.IsHttpsUrl(p.Url)) continue;   // 補丁 URL 限 https
            foreach (var endpoint in await RouteOptimizationService.OrderedEndpointsAsync(p.Url, ct).ConfigureAwait(false))
            {
                if (!UpdateService.IsHttpsUrl(endpoint.Url)) continue;
                entries = await RemoteZip.ListEntriesAsync(endpoint, ct).ConfigureAwait(false);
                if (entries.Count > 0) break;
            }
            if (entries.Count == 0) continue;   // 讀不到目錄 → 這個包跳過，改用下一個

            var hit = remaining.Where(f => entries.Any(e => SameFile(e, f))).ToList();
            if (hit.Count == 0) continue;

            todo.Add((p, hit));
            remaining.RemoveAll(f => hit.Contains(f));
        }

        if (todo.Count == 0) return "Partial";

        // ③ 逐包下載（含 SHA256 校驗）→ 只解出缺的那幾個檔
        double used = 0, totalMb = todo.Sum(t => UpdateService.ParseSizeMb(t.Patch.Size));
        foreach (var (patch, files) in todo)
        {
            ct.ThrowIfCancellationRequested();
            if (!GameUpdateService.IsValidVersion(patch.Version))
                throw new InvalidDataException("refusing patch with invalid version string: " + (patch.Version ?? "<null>"));
            string zipPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dbozero_fix_" + patch.Version + ".zip"));
            if (!zipPath.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("refusing patch path outside temp directory");
            double pkgMb = UpdateService.ParseSizeMb(patch.Size);
            long pkgBase = (long)(used * 1024.0 * 1024.0);

            await DownloadPatchAsync(await RouteOptimizationService.OrderedEndpointsAsync(patch.Url, ct).ConfigureAwait(false), zipPath, patch.Checksum, patch.Version,
                pkgBase, (long)(totalMb * 1024.0 * 1024.0), progress, ct).ConfigureAwait(false);

            ExtractOnlyAsync(zipPath, GameService.GameDir, files);
            try { File.Delete(zipPath); } catch { }

            used += pkgMb;
            progress?.Report(totalMb > 0 ? Math.Min(used * 100.0 / totalMb, 100.0) : 100.0);
        }

        if (GameService.Verify().Length == 0)
            return used > 0 ? "Done" : "Local";
        return "Partial";
    }

    /// <summary>下載單一補丁（先試鏡像，失敗換官方），校驗 SHA256 不符就刪檔。</summary>
    private static async Task DownloadPatchAsync(List<RouteEndpoint> endpoints, string dest, string checksum, string version,
        long baseBytes, long allBytes, IProgress<double>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(checksum))
            throw new InvalidDataException($"refusing patch v{version}: index provides no SHA256 checksum");
        Exception? last = null;
        foreach (var endpoint in endpoints)
        {
            try
            {
                if (!UpdateService.IsHttpsUrl(endpoint.Url))
                    throw new IOException($"refusing non-https download endpoint for v{version}");
                using var http = RouteHttpClientFactory.Create(endpoint.Route, TimeSpan.FromMinutes(60));
                using (var resp = await http.GetAsync(endpoint.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long len = resp.Content.Headers.ContentLength ?? -1;
                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dst = File.Create(dest);
                    var buf = new byte[81920];
                    long done = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                        done += n;
                        if (allBytes > 0)
                            progress?.Report(Math.Min((baseBytes + done) * 100.0 / allBytes, 99.0));
                        else if (len > 0)
                            progress?.Report(Math.Min(done * 100.0 / len, 99.0));
                        // 全域下載限速（stage8）；已收滿就不等最後一塊。
                        if (len <= 0 || done < len)
                            await DownloadThrottle.Shared.WaitAsync(n, ct).ConfigureAwait(false);
                    }
                }

                {
                    // 串流算雜湊：補丁最大 6.5 GB，整檔讀進記憶體會直接爆掉。
                    // 不符刪檔並換下一個來源（catch 迴圈續試），不整輪失敗。
                    string actual;
                    using (var fs = File.OpenRead(dest))
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                        actual = Convert.ToHexString(sha.ComputeHash(fs));
                    if (!string.Equals(actual, checksum.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(dest); } catch { }
                        throw new IOException(DboStrings.F("ErrChecksum", version));
                    }
                }
                RouteOptimizationService.ReportSuccess(endpoint.Route.Id);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;   // 使用者取消（含限速等待中取消）不可當成候選失敗去試下一條
            }
            catch (Exception ex)
            {
                RouteOptimizationService.ReportFailure(endpoint.Route.Id, ex);
                last = ex;
                try { if (File.Exists(dest)) File.Delete(dest); } catch { }
            }
        }
        throw new IOException("download patch failed: " + (last?.Message ?? "unknown"));
    }

    /// <summary>只解出補丁裡指定的幾個檔，覆蓋到遊戲目錄（其餘條目不碰）。</summary>
    private static void ExtractOnlyAsync(string zipPath, string gameDir, List<string> files)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var rootFull = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/')) continue;
            if (name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)) continue; // 舊 pak 封裝不再需要
            string? rel = files.FirstOrDefault(f => SameFile(name, f));
            if (rel == null) continue;

            string target = Path.GetFullPath(Path.Combine(gameDir, rel));
            if (!target.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                continue;   // 防目錄跳脫（正常缺項不會出現 ..）
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, true);
        }
    }

    /// <summary>在解壓目錄中定位 DboClient.exe 的父目錄（處理 zip 有/無頂層 DBOZero 資料夾兩種結構）。</summary>
    private static string? FindClientDir(string root)
    {
        if (File.Exists(Path.Combine(root, "DBOZero", "DboClient.exe")))
            return Path.Combine(root, "DBOZero");
        if (File.Exists(Path.Combine(root, "DboClient.exe")))
            return root;
        return Search(root, 0);
    }

    private static string? Search(string dir, int depth)
    {
        if (depth > 3) return null;
        if (File.Exists(Path.Combine(dir, "DboClient.exe"))) return dir;
        foreach (var sub in Directory.GetDirectories(dir))
        {
            var r = Search(sub, depth + 1);
            if (r != null) return r;
        }
        return null;
    }

    private static void CopyAll(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src))
            CopyAll(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}
