using System.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>一個「遊戲必要元件」的狀態。</summary>
public sealed class DependencyItem
{
    public string Id = "";
    public string DisplayName = "";
    public bool Installed;
    public string Url = "";
    public string InstallArgs = "";
    public string Detail = "";
}

/// <summary>元件安裝的進度回報。</summary>
public sealed class DependencyProgress
{
    public string ItemId = "";
    public string Stage = "";       // download / verify / install / done / failed
    public double Percent;
    public string Message = "";
}

/// <summary>
/// 遊戲必要元件檢查與一鍵安裝（對齊原版 Launcher Zero 的 deps 模組）：
///   Visual C++ 2015-2022（x64 / x86）＋ DirectX End-User Runtime（d3dx9）。
///
/// 安全邊界：
///  - 只從微軟官方網域下載（aka.ms / download.microsoft.com）；
///  - 下載後先做 Authenticode 驗簽（WinVerifyTrust + 簽章主體必須是 Microsoft），
///    驗不過一律不執行；
///  - 安裝走 UAC 提權（runas），用官方安裝器的靜默參數；
///  - 全程不改系統檔案、不寫註冊表，只把官方安裝器跑起來。
/// stage12（審查 8）再收緊：Id 查內建白名單（呼叫端給的 Url/參數一律不採信，
/// 改用白名單的官方網址與靜默參數）、隨機暫存目錄、執行前再驗簽一次、
/// 簽章主體 CN 與 O 必須精確等於 "Microsoft Corporation"（不再只含子字串）。
/// </summary>
public static class DependencyService
{
    public const string VcRedistX64Url = "https://aka.ms/vs/17/release/vc_redist.x64.exe";
    public const string VcRedistX86Url = "https://aka.ms/vs/17/release/vc_redist.x86.exe";
    public const string DirectXUrl =
        "https://download.microsoft.com/download/1/7/1/1718CCC4-6315-4D8E-9543-8E28A4E18C4C/dxwebsetup.exe";

    /// <summary>內建白名單：Id →（官方下載網址， 靜默安裝參數）。不在表內一律拒絕。</summary>
    private static readonly Dictionary<string, (string Url, string InstallArgs)> Allowlist =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["vcredist_x64"] = (VcRedistX64Url, "/install /quiet /norestart"),
            ["vcredist_x86"] = (VcRedistX86Url, "/install /quiet /norestart"),
            ["directx"] = (DirectXUrl, "/Q"),
        };

    /// <summary>安裝器下載上限（vc_redist 約 25 MB，512 MiB 已遠超合理值）。</summary>
    private const long MaxInstallerBytes = 512L * 1024 * 1024;

    /// <summary>簽章主體 CN/O 必須精確等於此值（vc_redist / dxwebsetup 的簽署者）。</summary>
    private const string RequiredSignerName = "Microsoft Corporation";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true });
        h.Timeout = TimeSpan.FromMinutes(5);
        h.DefaultRequestHeaders.UserAgent.ParseAdd("ZeroUpdater/1.4");
        return h;
    }

    /// <summary>檢查目前系統缺哪些元件（純讀取，不修改任何東西）。</summary>
    public static List<DependencyItem> Check()
    {
        var list = new List<DependencyItem>();

        // --- Visual C++ 2015-2022 x64 ---
        bool vc64 = RegistryInstalled(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64")
                    && File.Exists(Path.Combine(Environment.SystemDirectory, "vcruntime140.dll"))
                    && File.Exists(Path.Combine(Environment.SystemDirectory, "vcruntime140_1.dll"))
                    && File.Exists(Path.Combine(Environment.SystemDirectory, "msvcp140.dll"));
        list.Add(new DependencyItem
        {
            Id = "vcredist_x64",
            DisplayName = "Visual C++ 2015-2022 (x64)",
            Installed = vc64,
            Url = VcRedistX64Url,
            InstallArgs = "/install /quiet /norestart",
            Detail = vc64 ? "" : "vcruntime140 / vcruntime140_1 / msvcp140（System32）",
        });

        // --- Visual C++ 2015-2022 x86 ---
        string sysWow64 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        bool vc86 = RegistryInstalled(@"SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x86")
                    && File.Exists(Path.Combine(sysWow64, "vcruntime140.dll"))
                    && File.Exists(Path.Combine(sysWow64, "msvcp140.dll"));
        list.Add(new DependencyItem
        {
            Id = "vcredist_x86",
            DisplayName = "Visual C++ 2015-2022 (x86)",
            Installed = vc86,
            Url = VcRedistX86Url,
            InstallArgs = "/install /quiet /norestart",
            Detail = vc86 ? "" : "vcruntime140 / msvcp140（SysWOW64）",
        });

        // --- DirectX End-User Runtime（d3dx9_43.dll）---
        bool dx = File.Exists(Path.Combine(sysWow64, "d3dx9_43.dll"));
        list.Add(new DependencyItem
        {
            Id = "directx",
            DisplayName = "DirectX End-User Runtime (d3dx9)",
            Installed = dx,
            Url = DirectXUrl,
            InstallArgs = "/Q",
            Detail = dx ? "" : "d3dx9_43.dll（SysWOW64）",
        });

        return list;
    }

    /// <summary>只回傳缺少的元件。</summary>
    public static List<DependencyItem> Missing() => Check().FindAll(d => !d.Installed);

    /// <summary>
    /// 一鍵安裝指定元件（依序下載 → 驗簽 → 提權安裝 → 複查）。
    /// 回傳每個元件的最終結果字串（成功 / 失敗原因）。
    /// </summary>
    public static async Task<Dictionary<string, string>> InstallAsync(
        IEnumerable<DependencyItem> items,
        IProgress<DependencyProgress>? progress,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>();

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            // stage12：Id 查內建白名單；不在白名單拒絕，且不採信呼叫端
            // 傳入的 Url / InstallArgs，一律用白名單的官方值。
            if (item == null || !Allowlist.TryGetValue(item.Id ?? "", out var allowed))
            {
                string badId = item?.Id ?? "";
                string message = "不在內建白名單的元件，已拒絕安裝：" + badId;
                Report(progress, badId, "failed", 0, message);
                result[badId] = message;
                continue;
            }
            // 隨機暫存目錄（不可預測路徑，防他人預先植入/竄改安裝器）。
            string tmpDir = Path.Combine(Path.GetTempPath(), "ZeroUpdater", "deps",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string file = Path.Combine(tmpDir, item.Id + ".exe");
            try
            {
                // 1) 下載（白名單網址）
                Report(progress, item.Id, "download", 0, "下載中…");
                await DownloadAsync(allowed.Url, file, item.Id, progress, ct).ConfigureAwait(false);

                // 2) Authenticode 驗簽（必須是 Microsoft Corporation 精確主體）
                Report(progress, item.Id, "verify", 0, "驗證簽章…");
                VerifyMicrosoftSignature(file);

                // 3) 提權安裝前再驗簽一次（縮小驗簽與執行之間的竄改窗口）
                VerifyMicrosoftSignature(file);
                Report(progress, item.Id, "install", 0, "安裝中（Windows 會詢問權限）…");
                int exit = RunElevatedAndWait(file, allowed.InstallArgs);
                // 3010 = 需要重開機但成功；1638 = 已安裝更新版本
                if (exit != 0 && exit != 3010 && exit != 1638)
                    throw new InvalidOperationException("安裝器回傳代碼 " + exit);

                Report(progress, item.Id, "done", 100, "完成");
                result[item.Id] = "OK";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Report(progress, item.Id, "failed", 0, ex.Message);
                result[item.Id] = ex.Message;
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }

        return result;
    }

    /// <summary>
    /// 驗簽 + 主體精確比對：WinVerifyTrust 必須通過（憑證鏈完整且受信任），
    /// 且簽章主體的 CN 與 O 都必須精確等於 "Microsoft Corporation"
    /// （不再接受只含 "Microsoft" 子字串的主體，例如 "Microsoft Fans Ltd"）。
    /// 不符擲 InvalidOperationException，呼叫端拒絕執行。
    /// </summary>
    private static void VerifyMicrosoftSignature(string file)
    {
        var verdict = Authenticode.Verify(file);
        if (!verdict.Ok)
            throw new InvalidOperationException("簽章驗證失敗，已拒絕執行：" + verdict.Message);
        if (!IsExactMicrosoftSubject(verdict.Subject))
            throw new InvalidOperationException(
                "簽章主體不是 " + RequiredSignerName + "，已拒絕執行：" + verdict.Subject);
    }

    private static bool IsExactMicrosoftSubject(string subject)
    {
        var fields = ParseDistinguishedName(subject);
        return fields.TryGetValue("CN", out string? cn)
               && string.Equals(cn, RequiredSignerName, StringComparison.OrdinalIgnoreCase)
               && fields.TryGetValue("O", out string? org)
               && string.Equals(org, RequiredSignerName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析 X.500 DN 字串（如 "CN=Microsoft Corporation, O=Microsoft Corporation, C=US"）
    /// 成欄位表；處理引號包覆與反斜線跳脫的逗號。重複欄位取第一個。
    /// </summary>
    private static Dictionary<string, string> ParseDistinguishedName(string dn)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dn))
            return fields;
        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < dn.Length; i++)
        {
            char c = dn[i];
            if (c == '\\' && i + 1 < dn.Length)
            {
                current.Append(dn[i + 1]);
                i++;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (c == ',' && !inQuotes)
            {
                parts.Add(current.ToString());
                current.Clear();
                continue;
            }
            current.Append(c);
        }
        parts.Add(current.ToString());
        foreach (string part in parts)
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            string key = part[..eq].Trim();
            string value = part[(eq + 1)..].Trim();
            if (!fields.ContainsKey(key))
                fields[key] = value;
        }
        return fields;
    }

    private static void Report(IProgress<DependencyProgress>? p, string id, string stage, double pct, string msg)
    {
        p?.Report(new DependencyProgress { ItemId = id, Stage = stage, Percent = pct, Message = msg });
    }

    private static async Task DownloadAsync(string url, string dest, string id,
        IProgress<DependencyProgress>? progress, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        // stage12：轉址後仍必須是 https 且微軟官方網域（aka.ms 會轉到
        // download.microsoft.com / download.visualstudio.microsoft.com 等）。
        if (resp.RequestMessage?.RequestUri is Uri finalUri
            && (finalUri.Scheme != Uri.UriSchemeHttps || !IsMicrosoftHost(finalUri.Host)))
            throw new InvalidOperationException(
                "安裝器下載轉址到非微軟官方網域，已拒絕：" + finalUri.Host);
        long total = resp.Content.Headers.ContentLength ?? -1;
        if (total > MaxInstallerBytes)
            throw new InvalidOperationException("安裝器檔案超過大小上限，已拒絕下載。");
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = File.Create(dest);
        var buf = new byte[81920];
        long done = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
            if (n <= 0) break;
            done += n;
            if (done > MaxInstallerBytes)
                throw new InvalidOperationException("安裝器檔案超過大小上限，已中止下載。");
            await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
            if (total > 0) Report(progress, id, "download", Math.Min(done * 100.0 / total, 100.0), "下載中…");
            // 全域下載限速（stage8）；已收滿就不等最後一塊。
            if (total <= 0 || done < total)
                await DownloadThrottle.Shared.WaitAsync(n, ct).ConfigureAwait(false);
        }
    }

    private static bool IsMicrosoftHost(string host)
        => string.Equals(host, "aka.ms", StringComparison.OrdinalIgnoreCase)
           || string.Equals(host, "microsoft.com", StringComparison.OrdinalIgnoreCase)
           || host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>以管理員身分執行安裝器並等待結束。使用者取消 UAC 時回 1223。</summary>
    private static int RunElevatedAndWait(string exe, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p == null) throw new InvalidOperationException("無法啟動安裝程式");
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("使用者取消了 UAC 提權");
        }
    }

    private static bool RegistryInstalled(string keyPath)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(keyPath);
            return key != null && Convert.ToInt32(key.GetValue("Installed", 0)) == 1;
        }
        catch { return false; }
    }

    /// <summary>Authenticode 驗簽（WinVerifyTrust），並取出簽章憑證主體。</summary>
    public static class Authenticode
    {
        public sealed class Verdict
        {
            public bool Ok;
            public string Subject = "";
            public string Message = "";
        }

        private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 =
            new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", PreserveSig = true, SetLastError = false)]
        private static extern uint WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, IntPtr pWVTData);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static Verdict Verify(string filePath)
        {
            var v = new Verdict();
            if (!File.Exists(filePath))
            {
                v.Message = "檔案不存在";
                return v;
            }

            IntPtr pFile = IntPtr.Zero;
            IntPtr pData = IntPtr.Zero;
            IntPtr pPath = IntPtr.Zero;
            try
            {
                pPath = Marshal.StringToHGlobalUni(filePath);

                var fileInfo = new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                    pcwszFilePath = pPath,
                };
                pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
                Marshal.StructureToPtr(fileInfo, pFile, false);

                var data = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    dwUIChoice = 2,          // WTD_UI_NONE
                    fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                    dwUnionChoice = 1,       // WTD_CHOICE_FILE
                    pFile = pFile,
                    dwStateAction = 0,       // WTD_STATEACTION_VERIFY
                    dwProvFlags = 0x00000010,// WTD_REVOCATION_CHECK_NONE
                    dwUIContext = 0,
                };
                pData = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_DATA>());
                Marshal.StructureToPtr(data, pData, false);

                uint status = WinVerifyTrust(IntPtr.Zero, WINTRUST_ACTION_GENERIC_VERIFY_V2, pData);

                // 釋放狀態
                data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                Marshal.StructureToPtr(data, pData, false);
                WinVerifyTrust(IntPtr.Zero, WINTRUST_ACTION_GENERIC_VERIFY_V2, pData);

                v.Ok = status == 0;
                if (!v.Ok)
                {
                    v.Message = status switch
                    {
                        0x800B0100 => "檔案沒有簽章（TRUST_E_NOSIGNATURE）",
                        0x800B0109 => "簽章憑證不受信任（CERT_E_UNTRUSTEDROOT）",
                        0x80096010 => "簽章驗證失敗（TRUST_E_BAD_DIGEST）",
                        0x800B010A => "憑證鏈無法建立（CERT_E_CHAINING）",
                        _ => "WinVerifyTrust 回傳 0x" + status.ToString("X8"),
					};
                }

                try
                {
                    var cert = X509Certificate.CreateFromSignedFile(filePath);
                    v.Subject = cert.Subject;
                }
                catch { }

                return v;
            }
            catch (Exception ex)
            {
                v.Message = ex.Message;
                return v;
            }
            finally
            {
                if (pData != IntPtr.Zero) Marshal.FreeHGlobal(pData);
                if (pFile != IntPtr.Zero) Marshal.FreeHGlobal(pFile);
                if (pPath != IntPtr.Zero) Marshal.FreeHGlobal(pPath);
            }
        }
    }
}
