using System.Collections.Generic;
using System.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>官方啟動器正在執行，檔案被鎖 → 呼叫端提示先關閉它。</summary>
public sealed class LauncherRunningException : Exception
{
    public LauncherRunningException() : base("official launcher is running") { }
}

/// <summary>
/// 官方啟動器（Launcher Zero.exe）：版本偵測 + 線上下載安裝。
/// latest.json 給的是 zip（launcher-x.y.z.zip），流程：
///   下載 → SHA256 比對 → 解壓 → 找 Launcher Zero.exe 所在層 → 覆蓋到每個已安裝位置（根目錄 / DBOZero\）。
/// </summary>
public static class OfficialLauncherService
{
    public const string ExeName = "Launcher Zero.exe";
    private const string ProcessName = "Launcher Zero";
    private static readonly string[] SearchSubDirs = { "", "DBOZero" };
    // stage10：下載改走加速路線（見 DownloadAsync），不再持有靜態 HttpClient。

    public static string? ReadVersion(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return null;
            var v = FileVersionInfo.GetVersionInfo(exePath).FileVersion;
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }
        catch { return null; }
    }

    /// <summary>本機已安裝的官方啟動器（多個位置取版本最高的）。</summary>
    public static (string Path, string Version)? FindInstalled()
    {
        string root = GameService.RootDir;
        if (string.IsNullOrWhiteSpace(root)) return null;
        (string Path, string Version)? best = null;
        foreach (var sub in SearchSubDirs)
        {
            string dir = string.IsNullOrEmpty(sub) ? root : Path.Combine(root, sub);
            string exe = Path.Combine(dir, ExeName);
            var ver = ReadVersion(exe);
            if (ver == null) continue;
            if (best == null || CompareVersions(ver, best.Value.Version) > 0)
                best = (exe, ver);
        }
        return best;
    }

    public static int CompareVersions(string a, string b)
    {
        if (Version.TryParse(a, out var va) && Version.TryParse(b, out var vb))
            return va.CompareTo(vb);
        return string.CompareOrdinal(a, b);
    }

    /// <summary>官方啟動器是否正在執行。</summary>
    public static bool IsRunning()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName(ProcessName))
            {
                using (p)
                {
                    try { if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero) return true; }
                    catch { }
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>下載並就地安裝官方啟動器。progress 回報 0~100，回傳安裝後版本。</summary>
    public static async Task<string> InstallAsync(LauncherUpdateInfo info, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (info == null || string.IsNullOrWhiteSpace(info.Url))
            throw new InvalidOperationException("latest.json 沒有提供下載網址");
        if (!UpdateService.IsHttpsUrl(info.Url))
            throw new InvalidOperationException("refusing non-https launcher download URL");
        if (string.IsNullOrWhiteSpace(info.Checksum))
            throw new InvalidOperationException("refusing launcher install: latest.json provides no SHA256 checksum");
        if (!GameService.IsInstalled)
            throw new InvalidOperationException("尚未設定遊戲目錄");
        if (IsRunning())
            throw new LauncherRunningException();

        string tmpZip = Path.Combine(Path.GetTempPath(), "dbozero_launcher_" + Guid.NewGuid().ToString("N") + ".zip");
        string tmpDir = Path.Combine(Path.GetTempPath(), "dbozero_launcher_" + Guid.NewGuid().ToString("N"));
        try
        {
            // 逐來源下載+校驗：checksum 不符換下一個來源重下，不整輪失敗（見 DownloadAsync）。
            await DownloadAsync(info.Url, info.Checksum.Trim(), tmpZip, progress, ct).ConfigureAwait(false);

            progress?.Report(96);
            ZipFile.ExtractToDirectory(tmpZip, tmpDir);

            string? srcDir = FindExeDir(tmpDir);
            if (srcDir == null)
                throw new InvalidDataException("壓縮包裡找不到 " + ExeName);
            if (File.Exists(Path.Combine(srcDir, "DboClient.exe")) || Directory.Exists(Path.Combine(srcDir, "DBOZero")))
                throw new InvalidDataException("下載到的不是啟動器包（內含遊戲本體），已中止");

            string root = GameService.RootDir;
            var targets = new System.Collections.Generic.List<string>();
            foreach (var sub in SearchSubDirs)
            {
                string dir = string.IsNullOrEmpty(sub) ? root : Path.Combine(root, sub);
                if (File.Exists(Path.Combine(dir, ExeName))) targets.Add(dir);
            }
            if (targets.Count == 0) targets.Add(root);

            // 舊主程式備份
            foreach (var dir in targets)
            {
                string exe = Path.Combine(dir, ExeName);
                if (!File.Exists(exe)) continue;
                string bakSuffix = ReadVersion(exe) ?? "old";
                if (!System.Text.RegularExpressions.Regex.IsMatch(bakSuffix, @"^[\w.\-]+$")) bakSuffix = "old";
                try { File.Copy(exe, exe + ".bak-" + bakSuffix, true); } catch { }
            }

            progress?.Report(98);
            foreach (var dir in targets) CopyTree(srcDir, dir);
            progress?.Report(100);

            return ReadVersion(Path.Combine(targets[0], ExeName)) ?? info.Version;
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static async Task DownloadAsync(string url, string checksum, string dest, IProgress<double>? progress, CancellationToken ct)
    {
        // stage10：info.Url 是 rendernyx 官方啟動器包，走加速路線依序 fallback
        // （鏡像換 host 保留路徑、出口含自訂 proxy），官方直連兜底。
        // 完整性仍由呼叫端 SHA256 校驗把關，換路線不放寬校驗。
        var endpoints = await RouteOptimizationService.OrderedEndpointsAsync(url, ct).ConfigureAwait(false);
        Exception? last = null;
        foreach (var endpoint in endpoints)
        {
            try
            {
                if (!UpdateService.IsHttpsUrl(endpoint.Url))
                    throw new IOException("refusing non-https launcher download endpoint");
                using var http = RouteHttpClientFactory.Create(endpoint.Route, TimeSpan.FromMinutes(10));
                using var resp = await http.GetAsync(endpoint.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? -1;
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = File.Create(dest);
                var buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                    done += n;
                    if (total > 0) progress?.Report(Math.Min(done * 95.0 / total, 95.0));
                    // 全域下載限速（stage8）；已收滿就不等最後一塊。
                    if (total <= 0 || done < total)
                        await DownloadThrottle.Shared.WaitAsync(n, ct).ConfigureAwait(false);
                }
                using (var sha = SHA256.Create())
                await using (var fs = File.OpenRead(dest))
                {
                    var hash = Convert.ToHexString(await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false));
                    if (!string.Equals(hash, checksum, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(dest); } catch { }
                        throw new InvalidDataException("SHA256 不符（下載不完整或檔案被竄改），換下一個來源");
                    }
                }
                RouteOptimizationService.ReportSuccess(endpoint.Route.Id);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RouteOptimizationService.ReportFailure(endpoint.Route.Id, ex);
                last = ex;
                try { if (File.Exists(dest)) File.Delete(dest); } catch { }
            }
        }
        throw last ?? new IOException("download official launcher failed");
    }

    private static string? FindExeDir(string root)
    {
        if (File.Exists(Path.Combine(root, ExeName))) return root;
        return Search(root, 0);
    }

    private static string? Search(string dir, int depth)
    {
        if (depth > 3) return null;
        if (File.Exists(Path.Combine(dir, ExeName))) return dir;
        foreach (var sub in Directory.GetDirectories(dir))
        {
            var r = Search(sub, depth + 1);
            if (r != null) return r;
        }
        return null;
    }

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
        {
            try { File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true); }
            catch (IOException) when (IsRunning()) { throw new LauncherRunningException(); }
        }
        foreach (var d in Directory.GetDirectories(src))
            CopyTree(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}
