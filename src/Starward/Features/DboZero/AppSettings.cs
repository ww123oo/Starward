using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Starward.Features.DboZero;

/// <summary>
/// 啟動器設定（遊戲目錄、語言、架構）。存 %LOCALAPPDATA%\DBOZeroLauncher\settings.json。
/// </summary>
public class AppSettings
{
    private static string Dir => PortableMode.DataDir;

    private static string FilePath => Path.Combine(Dir, "settings.json");

    /// <summary>設定目錄（便攜 = exe 旁 data；一般 = %LOCALAPPDATA%\DBOZeroLauncher）。</summary>
    public static string ConfigDir => Dir;

    public string GameDir { get; set; } = "";
    public string Language { get; set; } = "auto";
    public string ClientArch { get; set; } = "x32";

    /// <summary>主題：auto（跟隨系統）/ light / dark。</summary>
    public string Theme { get; set; } = "auto";

    /// <summary>啟動遊戲成功後是否自動最小化到托盤。</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>開機是否自動啟動啟動器。</summary>
    public bool AutoStart { get; set; }

    /// <summary>下載來源模式：official（官方 dbozero.com，預設）/ mirror（自訂鏡像）。</summary>
    public string DownloadSourceMode { get; set; } = "official";

    /// <summary>自訂鏡像基址（僅 DownloadSourceMode=mirror 時生效）（留空 = 官方來源）。
    /// 啟動器會把官方下載位址的 host 換成此基址（保留原路徑）並優先使用，失敗再回退官方。</summary>
    public string DownloadSource { get; set; } = "";

    /// <summary>多線路清單（每行一個基址）。會併入 Candidates：鏡像清單全部嘗試，官方永遠最後兜底。
    /// 每行一個基址，留空即可。</summary>
    public string DownloadMirrors { get; set; } = "";

    /// <summary>更新前自動量各線路延遲（ms）、按最快排序再下載。</summary>
    public bool AutoPickFastest { get; set; } = true;

    /// <summary>代理模式：auto（自動偵測本機代理埠，預設）/ off（直連）/ custom（自訂位址）。</summary>
    public string ProxyMode { get; set; } = "auto";

    /// <summary>自訂代理位址（留空 = 自動偵測）。可含帳密，存檔時 DPAPI 加密
    /// （settings.json 內為 ProxyUrlProtected，明文欄位不落盤；舊明文檔相容讀取）。</summary>
    public string ProxyUrl { get; set; } = "";

    /// <summary>下載速度限制（KB/s），0 = 不限速。stage8 起已生效：DownloadThrottle
    /// 全域合計限速（所有並行下載共用），下載中修改即時生效。</summary>
    public int DownloadSpeedLimitKBps { get; set; }

    /// <summary>預覽版更新通道。stage8 起已生效：開啟時自更新檢查查 GitHub releases
    /// 列表（含 prerelease），關閉時只查最新正式版（releases/latest）。</summary>
    public bool PreviewUpdateChannel { get; set; }

    /// <summary>第八階段：目前背景類型，值為 DboBackgroundKind 名稱：
    /// Default（預設圖）/ CustomImage（本機自訂圖）/ OnlineImage（線上圖庫下載圖）/ Video（本機影片）。
    /// 存字串而非 enum 數字，設定檔可讀、舊版讀到也不會爆。解析與套用走 DboBackgroundService。</summary>
    public string BackgroundKind { get; set; } = "Default";

    /// <summary>第八階段：目前背景的本機檔案路徑（圖片或影片；Default 時為空）。
    /// 圖片在背景資料夾內；影片是使用者原檔路徑（不複製），原檔被移走會自動退回預設圖。</summary>
    public string BackgroundPath { get; set; } = "";

    /// <summary>第八階段：BackgroundKind=OnlineImage 時的來源圖片網址（其他類型為空）。</summary>
    public string BackgroundSourceUrl { get; set; } = "";

    /// <summary>第九階段：檢查到新版時自動預下載補丁到暫存（不套用）。預設關，避免未經同意占用頻寬/磁碟；
    /// 手動預下載不受此開關影響。下載走正式更新同一管線，stage8 限速一併生效。</summary>
    public bool AutoPreDownload { get; set; }

    /// <summary>第九階段：主畫面公告橫幅開關。預設開；關閉後不連網抓公告、橫幅隱藏。</summary>
    public bool ShowAnnouncementBanner { get; set; } = true;

    /// <summary>第九階段：自訂遠端公告 JSON 網址（留空 = 用官方公告端點
    /// DboEndpoints.Announcements / news.json）。格式見 AnnouncementService.ParseCustomJson。
    /// 自訂來源失敗時靜默 fallback 官方公告。</summary>
    public string AnnouncementUrl { get; set; } = "";


    // ===== 第十階段：SWF 背景 / 路線優化 / 漢化線上更新 =====
    public string SwfExporterPath { get; set; } = "";
    public string SwfExporterDownloadUrl { get; set; } = "";
    public string SwfExporterDownloadSha256 { get; set; } = "";
    public int SwfAnimationMaxFrames { get; set; } = 600;
    public int SwfAnimationMaxWidth { get; set; } = 1920;
    public string SwfAnimationFrameDir { get; set; } = "";
    public double SwfAnimationFps { get; set; } = 24;
    public string RouteMode { get; set; } = "";
    /// <summary>自訂 proxy 清單（每行一個，可含帳密）。存檔時 DPAPI 加密
    /// （settings.json 內為 ProxyListProtected，明文欄位不落盤；舊明文檔相容讀取，
    /// 下次存檔自動遷移為密文）。記憶體中仍是明文供 UI/選線使用。</summary>
    public string ProxyList { get; set; } = "";
    public string ProxyBypass { get; set; } = "";
    public string PinnedRouteId { get; set; } = "";
    public int RouteToleranceMs { get; set; } = 50;
    public int RouteCacheMinutes { get; set; } = 30;
    public bool RouteProbeThroughput { get; set; } = true;
    public bool HanhuaOnlineEnabled { get; set; }
    public string HanhuaManifestUrls { get; set; } = "";
    public string HanhuaOnlineFlavor { get; set; } = "zh-TW";
    public bool HanhuaAutoCheck { get; set; }
    public bool HanhuaUpdateWithGamePatch { get; set; }

    private static AppSettings? _current;

    public static AppSettings Current
    {
        get
        {
            if (_current == null)
                _current = Load();
            return _current;
        }
    }


    /// <summary>第六階段：舊版範例佔位值視為空白，避免 example.com 被當真鏡像使用。</summary>
    public void SanitizeExampleValues()
    {
        DownloadSource = Clean(DownloadSource);
        ProxyUrl = Clean(ProxyUrl);
        AnnouncementUrl = Clean(AnnouncementUrl);
        SwfExporterDownloadUrl = Clean(SwfExporterDownloadUrl);
        ProxyList = CleanLines(ProxyList);
        HanhuaManifestUrls = CleanLines(HanhuaManifestUrls);
        if (!string.IsNullOrWhiteSpace(DownloadMirrors))
        {
            var lines = DownloadMirrors.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => Clean(l)).Where(l => l.Length > 0);
            DownloadMirrors = string.Join("\n", lines);
        }
        static string CleanLines(string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return "";
            var ls = v.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => Clean(l)).Where(l => l.Length > 0);
            return string.Join("\n", ls);
        }
        static string Clean(string? v)
        {
            string t = (v ?? "").Trim();
            if (t.Contains("example.com", StringComparison.OrdinalIgnoreCase)) return "";
            if (t.Equals("http://127.0.0.1:7897", StringComparison.OrdinalIgnoreCase)) return "";
            return t;
        }
    }

    // ===== stage12：DPAPI 加密（proxy 帳密不落明文）+ 原子寫 + .bak 還原 =====
    // 用 crypt32 CryptProtectData P/Invoke（CurrentUser 範圍），不引
    // System.Security.Cryptography.ProtectedData NuGet 套件——csproj 不在本包內，
    // 無法確認該套件已引用，P/Invoke 在 Windows 上零依賴。
    // 密文綁目前 Windows 使用者：換使用者/換機複製 settings.json 時解不開，
    // 該欄位視為空白（其餘設定不受影響），使用者重填 proxy 即可。

    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("DBOZeroUpdater.AppSettings.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn, string? szDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, IntPtr ppszDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private const uint CryptProtectUiForbidden = 0x1;

    private static string? ProtectToBase64(string plain)
    {
        IntPtr inPtr = IntPtr.Zero, entropyPtr = IntPtr.Zero;
        var outBlob = new DataBlob();
        try
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
            inPtr = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inPtr, plainBytes.Length);
            entropyPtr = Marshal.AllocHGlobal(DpapiEntropy.Length);
            Marshal.Copy(DpapiEntropy, 0, entropyPtr, DpapiEntropy.Length);
            var inBlob = new DataBlob { cbData = plainBytes.Length, pbData = inPtr };
            var entropyBlob = new DataBlob { cbData = DpapiEntropy.Length, pbData = entropyPtr };
            if (!CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob))
                return null;
            byte[] cipher = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipher, 0, cipher.Length);
            return Convert.ToBase64String(cipher);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
            if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static string? UnprotectFromBase64(string base64)
    {
        IntPtr inPtr = IntPtr.Zero, entropyPtr = IntPtr.Zero;
        var outBlob = new DataBlob();
        try
        {
            byte[] cipher = Convert.FromBase64String(base64);
            if (cipher.Length == 0) return null;
            inPtr = Marshal.AllocHGlobal(cipher.Length);
            Marshal.Copy(cipher, 0, inPtr, cipher.Length);
            entropyPtr = Marshal.AllocHGlobal(DpapiEntropy.Length);
            Marshal.Copy(DpapiEntropy, 0, entropyPtr, DpapiEntropy.Length);
            var inBlob = new DataBlob { cbData = cipher.Length, pbData = inPtr };
            var entropyBlob = new DataBlob { cbData = DpapiEntropy.Length, pbData = entropyPtr };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob))
                return null;
            byte[] plainBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plainBytes, 0, plainBytes.Length);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
            if (entropyPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyPtr);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    /// <summary>序列化前把含帳密欄位換成 DPAPI 密文欄位，明文不落盤。
    /// 加密失敗（非 Windows/DPAPI 不可用）時寧可不存該欄位，也不寫明文。</summary>
    private static void ProtectSensitiveFields(JsonObject node)
    {
        foreach (string field in new[] { "ProxyList", "ProxyUrl" })
        {
            string plain = node[field]?.GetValue<string>() ?? "";
            node.Remove(field);
            if (string.IsNullOrEmpty(plain)) continue;
            string? cipher = ProtectToBase64(plain);
            if (cipher != null) node[field + "Protected"] = cipher;
        }
    }

    /// <summary>反序列化前還原密文字段；舊版明文字段原樣保留（相容遷移，
    /// 下次 Save 自動加密）。密文解不開（換使用者/換機）時該欄位清空，其餘設定照常。</summary>
    private static void UnprotectSensitiveFields(JsonObject node)
    {
        foreach (string field in new[] { "ProxyList", "ProxyUrl" })
        {
            string protectedField = field + "Protected";
            if (node[protectedField] is JsonNode cipherNode)
            {
                string? plain = UnprotectFromBase64(cipherNode.GetValue<string>() ?? "");
                node[field] = plain ?? "";
                node.Remove(protectedField);
            }
        }
    }

    private static AppSettings? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            if (JsonNode.Parse(json) is not JsonObject node) return null;
            UnprotectSensitiveFields(node);
            var s = JsonSerializer.Deserialize<AppSettings>(node.ToJsonString());
            if (s != null) s.SanitizeExampleValues();
            return s;
        }
        catch
        {
            return null;
        }
    }

    private static AppSettings Load()
    {
        // 主檔損壞時用 .bak 還原，不要整份重置回預設（遊戲目錄/鏡像/proxy 全丟）。
        return TryLoadFile(FilePath)
            ?? TryLoadFile(FilePath + ".bak")
            ?? new AppSettings();
    }

    public void Save()
    {
        string tmp = "";
        try
        {
            Directory.CreateDirectory(Dir);
            var node = JsonSerializer.SerializeToNode(this) as JsonObject ?? new JsonObject();
            ProtectSensitiveFields(node);
            string json = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

            // 原子寫：先寫同目錄 temp 並 Flush 落盤，再 File.Replace 換入，
            // 被換下的舊檔保留為 .bak；中途斷電/崩潰不會留下半截 settings.json。
            tmp = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs))
            {
                sw.Write(json);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }
            if (File.Exists(FilePath))
            {
                File.Replace(tmp, FilePath, FilePath + ".bak");
            }
            else
            {
                File.Move(tmp, FilePath);
            }
            tmp = "";
        }
        catch
        {
            // 存檔失敗不崩潰；舊 settings.json 仍完整（Replace 前失敗不動主檔）。
            try { if (tmp.Length > 0 && File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>重置所有設定：刪除設定檔（含 .bak，否則 Load 會從備份還原）並回到預設值。</summary>
    public static void Reset()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
            if (File.Exists(FilePath + ".bak")) File.Delete(FilePath + ".bak");
        }
        catch { }
        _current = new AppSettings();
    }
}
