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

/// <summary>
/// 第十階段：漢化補丁線上更新服務層（stage10 規劃第 2 項）。
///
/// 定位與邊界：
/// - 只做「檢查遠端 manifest → 下載 → 校驗 → 備份 → 套用 → 失敗回復」這一條鏈，
///   不改 MainView / AppSettings / DboStrings；設定欄位與卡片 UI 由整合層接
///   （見同包 INTEGRATION.md），本檔以 <see cref="HanhuaOnlineOptions"/> 收參數，
///   因此不依賴尚未加入 AppSettings 的新欄位，單獨放進專案即可編譯。
/// - 來源網址完全由使用者設定（manifest URL 清單，每行一個，依序 fallback）。
///   <b>不內建任何預設/假 URL</b>：清單為空或全是範例佔位值時，
///   <see cref="CheckAsync"/> 回 <see cref="CheckStatus.NotConfigured"/>，
///   UI 應誠實顯示「尚未設定漢化來源」，不要假裝檢查過。
/// - manifest 模型借 Starward 安裝器（參考研究 6）：version + files[]
///   （path / url 或相對路徑 / sha256 / size）+ delete_files + disable_auto_update，
///   逐檔 SHA256 比對，已是最新內容的檔案不下載。
/// - manifest 與 payload 分離、多源 fallback（參考研究 3）：manifest 清單逐個試，
///   第一個抓到且格式合法者勝出；payload 相對路徑以勝出的 manifest 為基準解析，
///   下載失敗再依序用其他 manifest 基準重試同一相對路徑，單源失敗不報死。
/// - 實際寫入遊戲目錄不自己重造：下載檔先同步進 exe 旁 hanhua\&lt;flavor&gt;\
///   （與手動放漢化包同一位置），再呼叫既有 <see cref="HanhuaService.Apply"/>
///   做覆蓋 + _hanhua_backup 首次備份 + ZPK2 exe 驗簽補丁；
///   這樣遊戲補丁後的自動重套（GameUpdateService 既有掛點）用的也是新版漢化。
///   套用前另外備份「本次會動到的遊戲檔」與「舊漢化包」到設定目錄，
///   任一步失敗（含取消、校驗不過、Apply 回失敗碼）就回復兩邊，不留半套。
/// - 遊戲執行中拒絕套用（檢查/下載可以，寫入不行），判定範圍只限所選遊戲目錄，
///   與 HanhuaService.Restore 的 Busy 判定同語意（該方法為 private，故本檔自備一份）。
/// - 下載走既有全域限速 <see cref="DownloadThrottle.Shared"/>；
///   HttpClient 經 <see cref="ClientProvider"/> 注入點取得，預設走 NetClient
///   （既有 proxy 設定）；stage10 路線/CDN/proxy 子任務完成後，
///   整合層把 provider 換成走加速路線的版本即可，manifest 與 payload
///   都經同一注入點（參考研究 1：所有請求都要走加速路線，不只 payload）。
///   SHA256 是信任底線：走任何 proxy/鏡像都逐檔校驗，不符就丟棄不用。
/// - 本地漢化版本記錄在 AppSettings.ConfigDir\hanhua-online-state.json
///   （依遊戲目錄 + 語言分筆，原子寫入、壞檔視為無記錄），
///   不寫進遊戲目錄、更不寫進 _hanhua_backup（Restore 會把該目錄整包複製回遊戲）。
///
/// 安全：manifest 的 path / delete_files 一律經 <see cref="TryNormalizeManifestPath"/>
/// 驗證（拒絕絕對路徑、.. 穿越、跳出遊戲目錄、覆蓋遊戲 exe 與 version.txt、
/// 寫入 _hanhua_backup），落盤前再做完整路徑前綴檢查，雙層防護。
/// 遠端 manifest 視為不可信輸入：大小/檔數上限、sha256 格式、重複 path 都擋。
/// stage12 再收緊：manifest/payload 只准 https（含轉址後）、可寫範圍只准
/// localize/** + ConfigOptions.xml、禁可執行副檔名、delete_files ≤500、
/// 單檔 ≤512 MiB / 總量 ≤2 GiB（未宣告 size 串流計數）、version 必須可解析。
/// </summary>
public static class HanhuaOnlineService
{
    // ===== 注入點：HttpClient 來源（路線 / proxy 子任務整合處） =====

    /// <summary>
    /// HttpClient 供應介面。回傳的 client 由呼叫端 Dispose（與既有 NetClient 用法一致）。
    /// 預設實作走 NetClient.Create（既有 ProxyMode/ProxyUrl 設定）；
    /// stage10 路線優化完成後，整合層可指派自訂 provider，
    /// 讓 manifest 檢查與 payload 下載都走選定的 CDN 路線 / 加速 proxy。
    /// </summary>
    public interface IHanhuaHttpClientProvider
    {
        HttpClient Create(TimeSpan? timeout = null, bool decompression = false);
    }

    private sealed class NetClientProvider : IHanhuaHttpClientProvider
    {
        public HttpClient Create(TimeSpan? timeout = null, bool decompression = false)
        {
            // NetClient.Create 既有簽名（stage9 用法）：Create() / Create(TimeSpan) /
            // Create(TimeSpan, decompression: true)。無 timeout 時不傳，沿用其預設。
            // 第十階段整合：漢化 manifest 與 payload 走選定加速路線出口（proxy/系統/直連）
            return RouteHttpClientFactory.CreateForCurrentExit(timeout, decompression);
        }
    }

    /// <summary>目前的 HttpClient 供應者；整合層可替換（例如接上路線/proxy 選擇結果）。</summary>
    public static IHanhuaHttpClientProvider ClientProvider { get; set; } = new NetClientProvider();

    // ===== 選項（整合層由 AppSettings 新欄位組裝，欄位對照見 INTEGRATION.md） =====

    public sealed class HanhuaOnlineOptions
    {
        /// <summary>主開關（卡片 Header 的 ToggleSwitch）。關閉時檢查/套用都不連網、不寫檔。</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>manifest 網址清單，每行一個，依序 fallback。留空 = 未設定來源。</summary>
        public string ManifestUrlsText { get; set; } = "";

        /// <summary>漢化語言：zh-TW / zh-CN（HanhuaService.Flavors 之一）。</summary>
        public string Flavor { get; set; } = "zh-TW";

        /// <summary>自動檢查開關（啟動時/定時，間隔見 AutoCheckInterval）。</summary>
        public bool AutoCheck { get; set; }

        /// <summary>跟遊戲補丁一起更新：遊戲補丁套用後順便檢查並套用新版漢化。</summary>
        public bool UpdateWithGamePatch { get; set; }

        /// <summary>遊戲根目錄（使用者所選目錄）；留空用 GameService.RootDir。</summary>
        public string RootDir { get; set; } = "";

        /// <summary>解析後的 manifest 網址清單（已去空白、去重、剔除範例佔位與非 https（stage12：只准 https））。</summary>
        public List<string> ManifestUrls => ParseManifestUrls(ManifestUrlsText);
    }

    /// <summary>自動檢查最小間隔：上次成功抓到 manifest 後未滿此時間，CheckIfDueAsync 直接回 NotDue。</summary>
    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(6);

    private const int ManifestTimeoutSeconds = 15;
    private const int ManifestMaxBytes = 4 * 1024 * 1024;
    private const int ManifestMaxFiles = 10000;
    // stage12（審查 5）：delete_files 上限、單檔與總下載量上限。
    // 漢化包是 localize 文字/pak，單檔 512 MiB、整包 2 GiB 已遠超合理值；
    // 未宣告 size 時串流計數，超限即中止（不靠 manifest 自報大小）。
    private const int ManifestMaxDeleteFiles = 500;
    private const long MaxFileBytes = 512L * 1024 * 1024;
    private const long MaxTotalDownloadBytes = 2L * 1024 * 1024 * 1024;
    private const int DownloadStallSeconds = 30;

    /// <summary>manifest 路徑禁用的可執行/腳本副檔名（stage12）。</summary>
    private static readonly HashSet<string> ForbiddenExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".bat", ".ps1", ".cmd", ".com", ".scr", ".msi",
            ".msp", ".jar", ".js", ".jse", ".vbs", ".vbe", ".wsf", ".wsh",
            ".hta", ".cpl", ".ocx", ".sys", ".lnk", ".reg", ".inf",
            ".pif", ".gadget", ".application", ".xbap", ".psm1", ".psd1",
        };
    private const string UserAgent = "DBOZeroUpdater/hanhua-online";

    // ===== manifest 模型 =====

    public sealed class ManifestFile
    {
        /// <summary>相對遊戲目錄的路徑（正規化後，'/' 分隔），例如 localize/Taiwan/language/...。</summary>
        public string Path { get; set; } = "";

        /// <summary>
        /// 下載網址：可為絕對 https 網址（stage12：http 一律拒絕），或相對 manifest 位置的路徑；
        /// 留空表示用 Path 本身相對 manifest 位置解析（payload 與 manifest 同目錄結構鏡像）。
        /// </summary>
        public string Url { get; set; } = "";

        /// <summary>SHA256（64 位 hex，小寫）。必填，逐檔校驗與跳過已最新都靠它。</summary>
        public string Sha256 { get; set; } = "";

        /// <summary>檔案大小（bytes）；-1 = manifest 未宣告。</summary>
        public long Size { get; set; } = -1;
    }

    public sealed class Manifest
    {
        /// <summary>漢化版本（語意化版本字串，如 1.2.0；比對走 SelfUpdateService.CompareVersions）。</summary>
        public string Version { get; set; } = "";

        /// <summary>漢化語言（zh-TW / zh-CN）；空字串 = manifest 未宣告，不做語言比對。</summary>
        public string Flavor { get; set; } = "";

        /// <summary>此漢化對應的遊戲版本；空字串 = 未宣告，不做遊戲版本比對。</summary>
        public string GameVersion { get; set; } = "";

        /// <summary>
        /// 發布端要求停用自動更新（借 Starward 安裝器模型）：
        /// 自動檢查只回報、不提示套用；手動套用需使用者明確確認
        /// （ApplyAsync 的 allowWhenAutoUpdateDisabled）。
        /// </summary>
        public bool DisableAutoUpdate { get; set; }

        /// <summary>更新說明（可選，給 UI 顯示；純文字，UI 不可當 HTML 渲染）。</summary>
        public string Notes { get; set; } = "";

        public List<ManifestFile> Files { get; set; } = new List<ManifestFile>();

        /// <summary>套用時要從遊戲目錄（與漢化包）移除的相對路徑清單。</summary>
        public List<string> DeleteFiles { get; set; } = new List<string>();

        /// <summary>實際抓到這份 manifest 的網址（多源 fallback 勝出者），相對路徑解析基準。</summary>
        public string SourceUrl { get; set; } = "";
    }

    // ===== 檢查結果 =====

    public enum CheckStatus
    {
        /// <summary>主開關關閉，未連網。</summary>
        Disabled,
        /// <summary>未設定 manifest 來源（清單為空/全是佔位值），未連網。</summary>
        NotConfigured,
        /// <summary>自動檢查未到期（CheckIfDueAsync 專用），未連網。</summary>
        NotDue,
        /// <summary>本地已是遠端版本且檔案內容一致。</summary>
        UpToDate,
        /// <summary>有新版（或同版本但檔案內容漂移，例如被遊戲補丁覆蓋回原文）。</summary>
        UpdateAvailable,
        /// <summary>遠端版本比本地舊；自動流程不提示，手動套用需明確確認（降版）。</summary>
        OlderRemote,
        /// <summary>遠端有新版但 manifest 宣告 disable_auto_update；自動流程不提示。</summary>
        DisabledByManifest,
        /// <summary>所有來源都抓不到或格式不合法（明細見 SourceErrors）。</summary>
        Error,
        /// <summary>使用者取消。</summary>
        Cancelled,
    }

    public sealed class CheckResult
    {
        public CheckStatus Status { get; set; }
        public string Flavor { get; set; } = "";

        /// <summary>本地已套用的線上漢化版本；空字串 = 無記錄（從未線上更新過，或記錄遺失）。</summary>
        public string LocalVersion { get; set; } = "";

        /// <summary>遠端 manifest 版本；未抓到時為空字串。</summary>
        public string RemoteVersion { get; set; } = "";

        /// <summary>manifest 宣告對應的遊戲版本（可空）。</summary>
        public string ManifestGameVersion { get; set; } = "";

        /// <summary>目前遊戲本地版本（GameService.LocalVersion，可空）。</summary>
        public string LocalGameVersion { get; set; } = "";

        /// <summary>manifest 有宣告遊戲版本且與本地不同；套用預設拒絕，需明確確認。</summary>
        public bool GameVersionMismatch { get; set; }

        /// <summary>manifest 宣告 disable_auto_update。</summary>
        public bool DisableAutoUpdate { get; set; }

        /// <summary>抓到並驗證過的 manifest；Error/NotConfigured 等狀態為 null。</summary>
        public Manifest? Manifest { get; set; }

        /// <summary>勝出的 manifest 網址。</summary>
        public string ManifestUrlUsed { get; set; } = "";

        public int FilesTotal { get; set; }

        /// <summary>遊戲目錄裡內容已與 manifest 一致的檔案數（不需下載）。</summary>
        public int FilesUpToDate { get; set; }

        /// <summary>需要下載的檔案數（遊戲與漢化包兩邊都不是最新內容）。</summary>
        public int FilesToDownload { get; set; }

        /// <summary>待下載總大小（只計 manifest 有宣告 size 者；未知大小另計 FilesUnknownSize）。</summary>
        public long BytesToDownload { get; set; }
        public int FilesUnknownSize { get; set; }

        /// <summary>待移除檔案數（delete_files 中遊戲目錄實際存在者 + 上次線上管理、本次已不存在者）。</summary>
        public int FilesToDelete { get; set; }

        /// <summary>每個失敗來源一行「網址：原因」，給 UI/ log 顯示，不含憑證資訊。</summary>
        public List<string> SourceErrors { get; set; } = new List<string>();

        /// <summary>補充說明（已本地化或原始錯誤訊息；UI 以 Status 對應字串為主、Detail 為輔）。</summary>
        public string Detail { get; set; } = "";
    }

    // ===== 套用結果 =====

    public enum ApplyStatus
    {
        Done,
        /// <summary>已是最新（同版本且內容一致），未做任何寫入。</summary>
        AlreadyUpToDate,
        Disabled,
        NotConfigured,
        /// <summary>遊戲執行中，拒絕套用（未寫入任何檔案）。</summary>
        GameRunning,
        /// <summary>manifest 語言與所選語言不符。</summary>
        FlavorMismatch,
        /// <summary>manifest 對應遊戲版本與本地不同且未經確認。</summary>
        GameVersionMismatch,
        /// <summary>manifest 宣告 disable_auto_update 且未經明確確認。</summary>
        AutoUpdateDisabled,
        /// <summary>遠端比本地舊（降版）且未經明確確認。</summary>
        DowngradeRefused,
        ManifestInvalid,
        DownloadFailed,
        VerifyFailed,
        /// <summary>套用階段失敗，已回復舊漢化與遊戲檔。</summary>
        ApplyFailed,
        /// <summary>套用失敗且回復也未完全成功，遊戲目錄可能處於混合狀態，必須醒目提示。</summary>
        RollbackFailed,
        Cancelled,
        /// <summary>跟遊戲補丁更新掛點專用：條件不符而略過（未開開關/更新前沒套漢化等）。</summary>
        Skipped,
    }

    public sealed class ApplyResult
    {
        public ApplyStatus Status { get; set; }
        public string Flavor { get; set; } = "";

        /// <summary>本次套用（或已是最新）的漢化版本。</summary>
        public string Version { get; set; } = "";

        public int FilesDownloaded { get; set; }
        public int FilesSkipped { get; set; }
        public long BytesDownloaded { get; set; }

        /// <summary>HanhuaService.Apply 的回傳碼（Done / DoneExePatched / NoBundle / ExeMissing / ExeUnsupported）。</summary>
        public string HanhuaApplyCode { get; set; } = "";

        public string Detail { get; set; } = "";
    }

    // ===== 進度（比照 GameUpdateService：靜態事件 + IsRunning + Cancel） =====

    public enum Phase
    {
        Checking,
        Downloading,
        Verifying,
        BackingUp,
        Applying,
        Deleting,
        RollingBack,
        Done,
        Failed,
        Cancelled,
    }

    public sealed class ProgressInfo
    {
        public Phase Phase { get; set; }

        /// <summary>目前處理的相對路徑（可空）。</summary>
        public string CurrentFile { get; set; } = "";

        public int FilesDone { get; set; }
        public int FilesTotal { get; set; }

        /// <summary>下載階段累計位元組（跨檔不歸零；含已跳過檔的宣告大小）。</summary>
        public long BytesDone { get; set; }
        public long BytesTotal { get; set; }

        public string Detail { get; set; } = "";
    }

    /// <summary>進度事件（可能在背景執行緒觸發，訂閱方需自行切回 UI 執行緒）。</summary>
    public static event Action<ProgressInfo>? ProgressChanged;

    private static CancellationTokenSource? _cts;
    private static readonly object Gate = new object();

    /// <summary>是否已有檢查/套用在跑（給 UI 防重入用）。</summary>
    public static bool IsRunning
    {
        get { lock (Gate) { return _cts != null; } }
    }

    /// <summary>取消進行中的檢查/套用。下載階段取消不動任何檔案；套用階段取消會回復。</summary>
    public static void Cancel()
    {
        CancellationTokenSource? cts;
        lock (Gate) { cts = _cts; }
        try { cts?.Cancel(); } catch { }
    }

    private static void Report(ProgressInfo info)
    {
        try { ProgressChanged?.Invoke(info); } catch { }
    }

    // ===== 來源清單與路徑驗證 =====

    /// <summary>是否已設定可用來源（主開關開 + 至少一個合法 manifest 網址）。</summary>
    public static bool IsConfigured(HanhuaOnlineOptions options)
    {
        return options != null && options.Enabled && options.ManifestUrls.Count > 0;
    }

    /// <summary>
    /// 解析 manifest 網址清單：每行一個（也接受分號分隔），去空白、去重；
    /// 只接受 https 絕對網址（stage12；http 來源視為未設定）；example.com 範例佔位值視為未設定
    /// （與 AppSettings.SanitizeExampleValues 同規則，避免範例被當真來源）。
    /// </summary>
    public static List<string> ParseManifestUrls(string? text)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return list;
        foreach (string raw in text.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string url = raw.Trim();
            if (url.Length == 0)
                continue;
            if (url.Contains("example.com", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!IsHttpsUrl(url))
                continue;
            if (!list.Contains(url, StringComparer.OrdinalIgnoreCase))
                list.Add(url);
        }
        return list;
    }

    /// <summary>stage12：manifest 與 payload 只准 https（http 明文可被中間人換包）。</summary>
    private static bool IsHttpsUrl(string? s)
    {
        return !string.IsNullOrWhiteSpace(s)
               && Uri.TryCreate(s.Trim(), UriKind.Absolute, out var u)
               && u.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>字串是否帶 URL scheme（scheme: 開頭）；相對路徑回 false。</summary>
    private static bool HasUrlScheme(string s)
    {
        if (s.Length < 2 || !char.IsLetter(s[0]))
            return false;
        for (int i = 1; i < s.Length; i++)
        {
            char c = s[i];
            if (c == ':')
                return true;
            if (!char.IsLetterOrDigit(c) && c != '+' && c != '-' && c != '.')
                return false;
        }
        return false;
    }

    private static bool IsValidFlavor(string? flavor)
    {
        return flavor != null && HanhuaService.Flavors.Contains(flavor, StringComparer.Ordinal);
    }

    /// <summary>
    /// 驗證並正規化 manifest 內的相對路徑（path / delete_files 共用）。
    /// 通過時 normalized 為 '/' 分隔、無前導斜線的相對路徑。
    /// 拒絕：空路徑、絕對路徑/磁碟機/UNC、'..' 或 '.' 段、非法字元、
    /// 遊戲 exe（DBOZeroX64/X32.exe，驗簽補丁由 HanhuaService 處理，manifest 不得整檔覆蓋）、
    /// version.txt（遊戲版本檔）、_hanhua_backup 目錄內任何路徑（官方原版備份不可污染）。
    /// stage12（審查 5）再收緊：可寫範圍只准 localize/** 與根目錄
    /// ConfigOptions.xml（pack/ 等其他目錄一律拒絕，含 delete_files），
    /// 且禁用可執行/腳本副檔名（exe/dll/bat/ps1/cmd/com/scr/msi 等）。
    /// </summary>
    public static bool TryNormalizeManifestPath(string? raw, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        string s = (raw ?? "").Trim();
        if (s.Length == 0)
        {
            error = "path is empty";
            return false;
        }
        if (s.IndexOfAny(new[] { '<', '>', ':', '"', '|', '?', '*', '\0' }) >= 0)
        {
            error = "path contains invalid characters: " + s;
            return false;
        }
        s = s.Replace('\\', '/');
        if (s.StartsWith("/", StringComparison.Ordinal))
        {
            error = "path must be relative: " + s;
            return false;
        }
        var segments = new List<string>();
        foreach (string seg in s.Split('/'))
        {
            if (seg.Length == 0 || seg == ".")
                continue;
            if (seg == "..")
            {
                error = "path traversal is not allowed: " + s;
                return false;
            }
            if (seg.EndsWith(".", StringComparison.Ordinal) || seg.EndsWith(" ", StringComparison.Ordinal))
            {
                // Windows 會自動剝掉尾隨點/空白，可能繞過下面的檔名檢查
                error = "path segment ends with dot or space: " + s;
                return false;
            }
            segments.Add(seg);
        }
        if (segments.Count == 0)
        {
            error = "path is empty";
            return false;
        }
        normalized = string.Join("/", segments);
        string first = segments[0];
        string last = segments[segments.Count - 1];
        if (first.Equals("_hanhua_backup", StringComparison.OrdinalIgnoreCase))
        {
            error = "path must not write into _hanhua_backup: " + normalized;
            return false;
        }
        if (segments.Count == 1
            && (last.Equals("DBOZeroX64.exe", StringComparison.OrdinalIgnoreCase)
                || last.Equals("DBOZeroX32.exe", StringComparison.OrdinalIgnoreCase)
                || last.Equals("version.txt", StringComparison.OrdinalIgnoreCase)))
        {
            error = "path must not overwrite game exe or version.txt: " + normalized;
            return false;
        }
        // stage12：可寫範圍白名單。localize 必須有檔名段（localize 本身不是檔案），
        // ConfigOptions.xml 只准在根目錄。
        bool inScope = (segments.Count >= 2
                        && first.Equals("localize", StringComparison.OrdinalIgnoreCase))
                       || (segments.Count == 1
                           && last.Equals("ConfigOptions.xml", StringComparison.OrdinalIgnoreCase));
        if (!inScope)
        {
            error = "path is outside the writable scope (localize/** or ConfigOptions.xml): "
                    + normalized;
            return false;
        }
        string ext = Path.GetExtension(last);
        if (ext.Length > 0 && ForbiddenExtensions.Contains(ext))
        {
            error = "path has a forbidden executable/script extension: " + normalized;
            return false;
        }
        return true;
    }

    /// <summary>
    /// 把正規化相對路徑落到指定根目錄下，並做完整路徑前綴檢查（防穿越第二層）。
    /// 不合法時拋 InvalidOperationException，呼叫端應視為 manifest 不合法、整批中止。
    /// </summary>
    private static string ResolveUnder(string rootDir, string normalizedRelPath)
    {
        string root = Path.GetFullPath(rootDir);
        string combined = Path.GetFullPath(Path.Combine(root, normalizedRelPath.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Path escapes target directory: " + normalizedRelPath);
        return combined;
    }

    private static bool IsUnderDir(string filePath, string dir)
    {
        try
        {
            string d = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            string f = Path.GetFullPath(filePath);
            return f.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // ===== manifest 解析（不可信輸入，嚴格驗證） =====

    /// <summary>
    /// 解析 manifest JSON。格式不合法拋 FormatException（訊息為英文原因，給 log/明細用）。
    /// 未知欄位一律忽略（向前相容）；必填 version 與非空 files[]，
    /// 每檔必填 path 與 sha256（64 位 hex），url/size 可選。
    /// 另外要求 files 含 ConfigOptions.xml 與至少一個 localize/ 下的檔案——
    /// 這是 HanhuaService 判定漢化包完整的同一條件，缺了套用必然失敗，提早擋下。
    /// </summary>
    public static Manifest ParseManifest(string json, string sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("manifest is empty");
        json = json.TrimStart('\uFEFF'); // 部分主機/編輯器會帶 BOM，JsonDocument 不接受
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException("manifest is not valid JSON: " + ex.Message);
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("manifest root must be a JSON object");

            var manifest = new Manifest
            {
                Version = GetString(root, "version").Trim(),
                Flavor = GetString(root, "flavor").Trim(),
                GameVersion = GetString(root, "game_version").Trim(),
                Notes = GetString(root, "notes").Trim(),
                SourceUrl = sourceUrl ?? "",
            };
            if (manifest.Version.Length == 0)
                throw new FormatException("manifest version is missing");
            // stage12（審查 17）：垃圾版本字串整包拒絕，降版保護不被繞過。
            if (!SelfUpdateService.IsParsableVersion(manifest.Version))
                throw new FormatException(
                    "manifest version is not a parsable version: " + manifest.Version);
            if (manifest.SourceUrl.Length > 0 && !IsHttpsUrl(manifest.SourceUrl))
                throw new FormatException("manifest source url must be https");
            if (manifest.Flavor.Length > 0 && !IsValidFlavor(manifest.Flavor))
                throw new FormatException("manifest flavor is not supported: " + manifest.Flavor);

            // bool 欄位：非 bool 型別視為未宣告（不用 ??，bool 不是 nullable）
            if (root.TryGetProperty("disable_auto_update", out var dau)
                && (dau.ValueKind == JsonValueKind.True || dau.ValueKind == JsonValueKind.False))
            {
                manifest.DisableAutoUpdate = dau.GetBoolean();
            }

            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                throw new FormatException("manifest files[] is missing");
            if (files.GetArrayLength() == 0)
                throw new FormatException("manifest files[] is empty");
            if (files.GetArrayLength() > ManifestMaxFiles)
                throw new FormatException("manifest files[] exceeds limit " + ManifestMaxFiles);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasConfigOptions = false;
            bool hasLocalize = false;
            long declaredTotalBytes = 0;
            foreach (JsonElement el in files.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object)
                    throw new FormatException("manifest files[] entry must be an object");
                string rawPath = GetString(el, "path");
                if (!TryNormalizeManifestPath(rawPath, out string path, out string pathError))
                    throw new FormatException(pathError);
                if (!seen.Add(path))
                    throw new FormatException("manifest files[] has duplicate path: " + path);

                string sha = GetString(el, "sha256").Trim().ToLowerInvariant();
                if (!IsSha256Hex(sha))
                    throw new FormatException("manifest sha256 is missing or invalid for: " + path);

                long size = -1;
                if (el.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number)
                {
                    if (!sizeEl.TryGetInt64(out size) || size < 0)
                        throw new FormatException("manifest size is invalid for: " + path);
                }
                // stage12：宣告大小先擋單檔/總量上限（未宣告者下載串流計數再擋）。
                if (size > MaxFileBytes)
                    throw new FormatException(
                        "manifest file size exceeds limit " + MaxFileBytes + " for: " + path);
                if (size > 0)
                {
                    declaredTotalBytes += size;
                    if (declaredTotalBytes > MaxTotalDownloadBytes)
                        throw new FormatException(
                            "manifest total declared size exceeds limit "
                            + MaxTotalDownloadBytes);
                }

                string url = GetString(el, "url").Trim();
                if (url.Length > 0 && HasUrlScheme(url) && !IsHttpsUrl(url))
                {
                    // stage12：絕對網址只接受 https（http/file/ftp 等一律拒）；
                    // 相對路徑（無 scheme）留待下載時以 https manifest 為基準解析。
                    throw new FormatException(
                        "manifest url must be https or a relative path for: " + path);
                }

                manifest.Files.Add(new ManifestFile
                {
                    Path = path,
                    Url = url,
                    Sha256 = sha,
                    Size = size,
                });
                if (path.Equals("ConfigOptions.xml", StringComparison.OrdinalIgnoreCase))
                    hasConfigOptions = true;
                if (path.StartsWith("localize/", StringComparison.OrdinalIgnoreCase))
                    hasLocalize = true;
            }
            if (!hasConfigOptions || !hasLocalize)
            {
                throw new FormatException(
                    "manifest must contain ConfigOptions.xml and at least one localize/ file");
            }

            if (root.TryGetProperty("delete_files", out var deletes)
                && deletes.ValueKind == JsonValueKind.Array)
            {
                // stage12：delete_files 超過上限整包拒絕，不部分執行。
                if (deletes.GetArrayLength() > ManifestMaxDeleteFiles)
                    throw new FormatException(
                        "manifest delete_files[] exceeds limit " + ManifestMaxDeleteFiles);
                foreach (JsonElement el in deletes.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String)
                        throw new FormatException("manifest delete_files[] entry must be a string");
                    string rawDelete = el.GetString() ?? "";
                    if (!TryNormalizeManifestPath(rawDelete, out string deletePath, out string deleteError))
                        throw new FormatException(deleteError);
                    if (seen.Contains(deletePath))
                        throw new FormatException("manifest delete_files overlaps files: " + deletePath);
                    if (!manifest.DeleteFiles.Contains(deletePath, StringComparer.OrdinalIgnoreCase))
                        manifest.DeleteFiles.Add(deletePath);
                }
            }
            return manifest;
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

    private static bool IsSha256Hex(string s)
    {
        if (s.Length != 64)
            return false;
        foreach (char c in s)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!ok)
                return false;
        }
        return true;
    }

    /// <summary>漢化版本比較：&gt;0 表示 a 較新。沿用自更新比較；垃圾版本永遠輸給可解析版本（降版保護）。</summary>
    public static int CompareHanhuaVersions(string? a, string? b)
    {
        return SelfUpdateService.CompareVersions(a, b);
    }

    // ===== 本地版本記錄（ConfigDir\hanhua-online-state.json） =====

    public sealed class LocalState
    {
        public string GameDir { get; set; } = "";
        public string Flavor { get; set; } = "";
        public string Version { get; set; } = "";
        public string ManifestUrl { get; set; } = "";
        public DateTime AppliedAtUtc { get; set; }
        public DateTime LastCheckUtc { get; set; }

        /// <summary>上次線上套用管理過的檔案（path + sha256），新版移除檔案時據此清理。</summary>
        public List<ManifestFile> Files { get; set; } = new List<ManifestFile>();
    }

    private sealed class StateFile
    {
        public List<LocalState> Entries { get; set; } = new List<LocalState>();
    }

    private static string OnlineRootDir => Path.Combine(AppSettings.ConfigDir, "hanhua-online");
    private static string StateFilePath => Path.Combine(AppSettings.ConfigDir, "hanhua-online-state.json");

    private static readonly JsonSerializerOptions StateJsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static string NormalizeDirKey(string dir)
    {
        try
        {
            return Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return (dir ?? "").Trim();
        }
    }

    private static StateFile LoadStateFile()
    {
        try
        {
            if (File.Exists(StateFilePath))
            {
                var state = JsonSerializer.Deserialize<StateFile>(
                    File.ReadAllText(StateFilePath), StateJsonOptions);
                if (state != null && state.Entries != null)
                    return state;
            }
        }
        catch
        {
            // 記錄損壞視為無記錄：版本比對退回「本地未記錄」，檔案仍逐檔 hash 把關，不會誤套
        }
        return new StateFile();
    }

    private static void SaveStateFile(StateFile state)
    {
        Directory.CreateDirectory(AppSettings.ConfigDir);
        string tmp = StateFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, StateJsonOptions));
        // 原子替換 + 保留上一份 .bak（壞檔可人工救回）；同目錄內移動不跨磁碟
        if (File.Exists(StateFilePath))
        {
            try { File.Copy(StateFilePath, StateFilePath + ".bak", true); } catch { }
        }
        File.Move(tmp, StateFilePath, true);
    }

    private static LocalState? FindState(StateFile state, string gameDir, string flavor)
    {
        string key = NormalizeDirKey(gameDir);
        foreach (var entry in state.Entries)
        {
            if (entry.Flavor == flavor
                && string.Equals(NormalizeDirKey(entry.GameDir), key, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }
        return null;
    }

    /// <summary>讀本地線上漢化記錄；無記錄回 null。rootDir 留空用 GameService.RootDir。</summary>
    public static LocalState? ReadLocalState(string? rootDir, string flavor)
    {
        try
        {
            string gameDir = GameService.ResolveGameDir(ResolveRootDir(rootDir));
            return FindState(LoadStateFile(), gameDir, flavor);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>本地線上漢化版本；空字串 = 未記錄（UI 顯示「未記錄」，不要顯示成 0 或假版本）。</summary>
    public static string LocalVersion(string? rootDir, string flavor)
    {
        return ReadLocalState(rootDir, flavor)?.Version ?? "";
    }

    private static string ResolveRootDir(string? rootDir)
    {
        return string.IsNullOrWhiteSpace(rootDir) ? GameService.RootDir : rootDir.Trim();
    }

    private static void TouchLastCheck(string gameDir, string flavor)
    {
        try
        {
            var state = LoadStateFile();
            var entry = FindState(state, gameDir, flavor);
            if (entry == null)
            {
                entry = new LocalState { GameDir = NormalizeDirKey(gameDir), Flavor = flavor };
                state.Entries.Add(entry);
            }
            entry.LastCheckUtc = DateTime.UtcNow;
            SaveStateFile(state);
        }
        catch
        {
            // 記錄寫不進去不該讓檢查失敗；下次自動檢查可能提早再查一次，僅此而已
        }
    }

    // ===== 檢查 =====

    /// <summary>
    /// 檢查遠端漢化版本：依序試 manifest 來源 → 驗證格式 → 與本地記錄及
    /// 遊戲目錄實際檔案 hash 比對。只讀不寫（除更新記錄檔的 lastCheck 時間）。
    /// 遠端較新、或同版本但檔案內容漂移（被遊戲補丁覆蓋）才回 UpdateAvailable。
    /// </summary>
    public static async Task<CheckResult> CheckAsync(
        HanhuaOnlineOptions options, CancellationToken cancellationToken = default)
    {
        var result = new CheckResult { Flavor = options?.Flavor ?? "" };
        if (options == null || !options.Enabled)
        {
            result.Status = CheckStatus.Disabled;
            return result;
        }
        if (!IsValidFlavor(options.Flavor))
        {
            result.Status = CheckStatus.Error;
            result.Detail = DboStrings.F("HanhuaOnlineFlavorMismatchFormat", options.Flavor);
            return result;
        }
        var urls = options.ManifestUrls;
        if (urls.Count == 0)
        {
            result.Status = CheckStatus.NotConfigured;
            result.Detail = DboStrings.T("HanhuaOnlineNotConfiguredHint");
            return result;
        }

        string rootDir = ResolveRootDir(options.RootDir);
        string gameDir;
        try
        {
            gameDir = GameService.ResolveGameDir(rootDir);
        }
        catch (Exception ex)
        {
            result.Status = CheckStatus.Error;
            result.Detail = ex.Message;
            return result;
        }
        result.LocalVersion = LocalVersion(rootDir, options.Flavor);
        try { result.LocalGameVersion = GameService.LocalVersion ?? ""; } catch { }

        if (!TryEnterRun(out var runCts, cancellationToken))
        {
            result.Status = CheckStatus.Error;
            result.Detail = DboStrings.T("HanhuaOnlineAlreadyRunning");
            return result;
        }
        try
        {
            var ct = runCts.Token;
            Report(new ProgressInfo { Phase = Phase.Checking });
            Manifest? manifest = await FetchManifestAsync(urls, result.SourceErrors, ct)
                .ConfigureAwait(false);
            if (manifest == null)
            {
                result.Status = CheckStatus.Error;
                result.Detail = DboStrings.T("HanhuaOnlineAllSourcesFailed");
                Report(new ProgressInfo { Phase = Phase.Failed, Detail = result.Detail });
                return result;
            }

            result.Manifest = manifest;
            result.ManifestUrlUsed = manifest.SourceUrl;
            result.RemoteVersion = manifest.Version;
            result.ManifestGameVersion = manifest.GameVersion;
            result.DisableAutoUpdate = manifest.DisableAutoUpdate;
            result.GameVersionMismatch =
                manifest.GameVersion.Length > 0
                && result.LocalGameVersion.Length > 0
                && CompareHanhuaVersions(manifest.GameVersion, result.LocalGameVersion) != 0;

            if (manifest.Flavor.Length > 0 && manifest.Flavor != options.Flavor)
            {
                result.Status = CheckStatus.Error;
                result.Detail = DboStrings.F(
                    "HanhuaOnlineFlavorMismatchFormat", manifest.Flavor + " / " + options.Flavor);
                Report(new ProgressInfo { Phase = Phase.Failed, Detail = result.Detail });
                return result;
            }
            TouchLastCheck(gameDir, options.Flavor);

            var plan = await BuildPlanAsync(options, gameDir, manifest, ct).ConfigureAwait(false);
            result.FilesTotal = manifest.Files.Count;
            result.FilesUpToDate = plan.Count(p => p.GameUpToDate);
            result.FilesToDownload = plan.Count(p => p.NeedsDownload);
            result.BytesToDownload = plan.Where(p => p.NeedsDownload && p.File.Size > 0).Sum(p => p.File.Size);
            result.FilesUnknownSize = plan.Count(p => p.NeedsDownload && p.File.Size < 0);
            result.FilesToDelete = CountPendingDeletes(options, gameDir, manifest);
            bool contentDrift = plan.Any(p => !p.GameUpToDate) || result.FilesToDelete > 0;

            int cmp = result.LocalVersion.Length == 0
                ? 1
                : CompareHanhuaVersions(manifest.Version, result.LocalVersion);
            if (cmp < 0)
            {
                result.Status = CheckStatus.OlderRemote;
            }
            else if (cmp == 0 && !contentDrift)
            {
                result.Status = CheckStatus.UpToDate;
            }
            else if (manifest.DisableAutoUpdate)
            {
                // 有新版/漂移，但發布端要求停用自動更新：自動流程不提示，手動仍可確認後套用
                result.Status = CheckStatus.DisabledByManifest;
            }
            else
            {
                result.Status = CheckStatus.UpdateAvailable;
                if (cmp == 0)
                    result.Detail = DboStrings.T("HanhuaOnlineContentDrift");
                else if (result.LocalVersion.Length == 0)
                    result.Detail = DboStrings.T("HanhuaOnlineLocalVersionUnknown");
            }
            Report(new ProgressInfo
            {
                Phase = Phase.Done,
                FilesDone = result.FilesUpToDate,
                FilesTotal = result.FilesTotal,
                BytesDone = 0,
                BytesTotal = result.BytesToDownload,
                Detail = result.RemoteVersion,
            });
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || runCts.IsCancellationRequested)
        {
            result.Status = CheckStatus.Cancelled;
            Report(new ProgressInfo { Phase = Phase.Cancelled });
            return result;
        }
        catch (Exception ex)
        {
            result.Status = CheckStatus.Error;
            result.Detail = ex.Message;
            Report(new ProgressInfo { Phase = Phase.Failed, Detail = ex.Message });
            return result;
        }
        finally
        {
            ExitRun(runCts);
        }
    }

    /// <summary>
    /// 自動檢查入口（啟動時呼叫）：主開關/自動檢查開關未開、未設定來源、
    /// 或距上次成功檢查未滿 <see cref="AutoCheckInterval"/> 時直接回對應狀態、不連網。
    /// 呼叫端只在 Status == UpdateAvailable 時提示使用者（或依設定自動套用）。
    /// </summary>
    public static async Task<CheckResult> CheckIfDueAsync(
        HanhuaOnlineOptions options, bool force = false, CancellationToken cancellationToken = default)
    {
        if (options == null || !options.Enabled || (!options.AutoCheck && !force))
            return new CheckResult { Status = CheckStatus.Disabled, Flavor = options?.Flavor ?? "" };
        if (options.ManifestUrls.Count == 0)
        {
            return new CheckResult
            {
                Status = CheckStatus.NotConfigured,
                Flavor = options.Flavor,
                Detail = DboStrings.T("HanhuaOnlineNotConfiguredHint"),
            };
        }
        if (!force)
        {
            var state = ReadLocalState(options.RootDir, options.Flavor);
            if (state != null && state.LastCheckUtc != default
                && DateTime.UtcNow - state.LastCheckUtc < AutoCheckInterval)
            {
                return new CheckResult
                {
                    Status = CheckStatus.NotDue,
                    Flavor = options.Flavor,
                    LocalVersion = state.Version,
                };
            }
        }
        return await CheckAsync(options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>依序試每個 manifest 來源；第一個抓到且格式合法者勝出，失敗原因逐條記錄。</summary>
    private static async Task<Manifest?> FetchManifestAsync(
        List<string> urls, List<string> sourceErrors, CancellationToken ct)
    {
        foreach (string url in urls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string json = await DownloadTextCappedAsync(url, ManifestMaxBytes, ct)
                    .ConfigureAwait(false);
                return ParseManifest(json, url);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (FormatException ex)
            {
                sourceErrors.Add(url + " : " + ex.Message);
            }
            catch (HttpRequestException ex)
            {
                sourceErrors.Add(url + " : " + ex.Message);
            }
            catch (TaskCanceledException)
            {
                // 單一來源逾時（非使用者取消）：記錄後試下一個來源
                sourceErrors.Add(url + " : timeout");
            }
            catch (Exception ex)
            {
                sourceErrors.Add(url + " : " + ex.Message);
            }
        }
        return null;
    }

    private static async Task<string> DownloadTextCappedAsync(string url, int maxBytes, CancellationToken ct)
    {
        using var client = ClientProvider.Create(
            TimeSpan.FromSeconds(ManifestTimeoutSeconds), decompression: true);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        // stage12：轉址後仍必須是 https，不接受降級到 http。
        if (resp.RequestMessage?.RequestUri is Uri finalManifestUri
            && finalManifestUri.Scheme != Uri.UriSchemeHttps)
            throw new FormatException("manifest download redirected to a non-https url");
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        while (true)
        {
            int n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
            if (n == 0)
                break;
            if (ms.Length + n > maxBytes)
                throw new FormatException("manifest exceeds size limit " + maxBytes);
            ms.Write(buf, 0, n);
            await DownloadThrottle.Shared.WaitAsync(n, ct).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // ===== 套用計畫（檢查與套用共用同一套 hash 判定） =====

    private sealed class PlanItem
    {
        public ManifestFile File = new ManifestFile();
        /// <summary>遊戲目錄現有檔案內容已與 manifest 一致。</summary>
        public bool GameUpToDate;
        /// <summary>exe 旁漢化包現有檔案內容已與 manifest 一致。</summary>
        public bool BundleUpToDate;
        /// <summary>兩邊都不是最新，必須下載。</summary>
        public bool NeedsDownload => !GameUpToDate && !BundleUpToDate;
    }

    private static async Task<List<PlanItem>> BuildPlanAsync(
        HanhuaOnlineOptions options, string gameDir, Manifest manifest, CancellationToken ct)
    {
        string bundleDir = HanhuaService.BundledDirFor(options.Flavor);
        var plan = new List<PlanItem>();
        int done = 0;
        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            string gamePath = ResolveUnder(gameDir, file.Path);
            string bundlePath = ResolveUnder(bundleDir, file.Path);
            bool gameOk = await FileMatchesAsync(gamePath, file, ct).ConfigureAwait(false);
            bool bundleOk = await FileMatchesAsync(bundlePath, file, ct).ConfigureAwait(false);
            plan.Add(new PlanItem { File = file, GameUpToDate = gameOk, BundleUpToDate = bundleOk });
            done++;
            Report(new ProgressInfo
            {
                Phase = Phase.Checking,
                CurrentFile = file.Path,
                FilesDone = done,
                FilesTotal = manifest.Files.Count,
            });
        }
        return plan;
    }

    /// <summary>待移除數：delete_files 實際存在者 + 上次線上管理、本次 manifest 已無此檔且遊戲裡還在者。</summary>
    private static int CountPendingDeletes(HanhuaOnlineOptions options, string gameDir, Manifest manifest)
    {
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rel in manifest.DeleteFiles)
        {
            try
            {
                if (File.Exists(ResolveUnder(gameDir, rel)))
                    pending.Add(rel);
            }
            catch { }
        }
        foreach (string rel in ManagedRemovedPaths(options, gameDir, manifest))
        {
            try
            {
                if (File.Exists(ResolveUnder(gameDir, rel)))
                    pending.Add(rel);
            }
            catch { }
        }
        return pending.Count;
    }

    /// <summary>
    /// 上次線上套用管理過、本次 manifest 已不再包含的檔案路徑。
    /// 只清理自己管理過的檔案；使用者手動放進漢化包/遊戲目錄的額外檔案一律不動。
    /// </summary>
    private static List<string> ManagedRemovedPaths(
        HanhuaOnlineOptions options, string gameDir, Manifest manifest)
    {
        var removed = new List<string>();
        var state = FindState(LoadStateFile(), gameDir, options.Flavor);
        if (state == null)
            return removed;
        var current = new HashSet<string>(
            manifest.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var old in state.Files)
        {
            if (TryNormalizeManifestPath(old.Path, out string rel, out _)
                && !current.Contains(rel)
                && !removed.Contains(rel, StringComparer.OrdinalIgnoreCase))
            {
                removed.Add(rel);
            }
        }
        return removed;
    }

    // ===== hash 與檔案比對 =====

    private static async Task<bool> FileMatchesAsync(string path, ManifestFile file, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;
            if (file.Size >= 0 && info.Length != file.Size)
                return false;
            string actual = await ComputeSha256Async(path, ct).ConfigureAwait(false);
            return string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        using var sha = SHA256.Create();
        await using var fs = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
        byte[] hash = await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // ===== 遊戲執行中判定（只算所選遊戲目錄，與 HanhuaService.Restore 同語意） =====

    /// <summary>所選遊戲目錄的客戶端是否正在執行；讀不到程序路徑時保守視為占用。</summary>
    public static bool IsGameClientRunning(string? rootDir)
    {
        string gameDir;
        try
        {
            gameDir = GameService.ResolveGameDir(ResolveRootDir(rootDir));
        }
        catch
        {
            return false;
        }
        foreach (string name in new[] { "DBOZeroX64", "DBOZeroX32" })
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch { continue; }
            foreach (var p in processes)
            {
                try
                {
                    string? path = p.MainModule?.FileName;
                    if (path == null)
                        return true;
                    if (IsUnderDir(path, gameDir))
                        return true;
                }
                catch
                {
                    return true;
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        return false;
    }

    // ===== 執行互斥（檢查與套用不可並行；比照 GameUpdateService 防重入） =====

    private static bool TryEnterRun(out CancellationTokenSource runCts, CancellationToken external)
    {
        lock (Gate)
        {
            if (_cts != null)
            {
                runCts = new CancellationTokenSource();
                return false;
            }
            runCts = CancellationTokenSource.CreateLinkedTokenSource(external);
            _cts = runCts;
            return true;
        }
    }

    private static void ExitRun(CancellationTokenSource runCts)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_cts, runCts))
                _cts = null;
        }
        runCts.Dispose();
    }

    // ===== 套用 =====

    /// <summary>
    /// 套用已檢查到的 manifest（check 必須來自同 options 的 CheckAsync 且 Manifest 非 null）。
    /// 流程：守門（開關/語言/降版/disable_auto_update/遊戲版本/遊戲執行中）
    /// → 下載缺檔到暫存（逐檔校驗、限速、可續傳、多源 fallback）
    /// → 備份舊漢化包與本次會動到的遊戲檔 → 同步進 hanhua\&lt;flavor&gt;\
    /// → HanhuaService.Apply 寫入遊戲目錄（含 exe 驗簽補丁）
    /// → 移除 delete_files 與已下架的線上管理檔 → 全檔 hash 校驗 + IsApplied
    /// → 寫本地版本記錄。任一步失敗或取消都回復備份，不留半套。
    /// allow* 參數對應 UI 的明確確認對話框；自動流程一律傳 false。
    /// </summary>
    public static async Task<ApplyResult> ApplyAsync(
        HanhuaOnlineOptions options,
        CheckResult check,
        bool allowDowngrade = false,
        bool allowWhenAutoUpdateDisabled = false,
        bool allowGameVersionMismatch = false,
        CancellationToken cancellationToken = default)
    {
        var result = new ApplyResult { Flavor = options?.Flavor ?? "" };
        if (options == null || !options.Enabled)
        {
            result.Status = ApplyStatus.Disabled;
            return result;
        }
        if (options.ManifestUrls.Count == 0)
        {
            result.Status = ApplyStatus.NotConfigured;
            result.Detail = DboStrings.T("HanhuaOnlineNotConfiguredHint");
            return result;
        }
        if (check == null || check.Manifest == null)
        {
            result.Status = ApplyStatus.ManifestInvalid;
            result.Detail = DboStrings.T("HanhuaOnlineManifestInvalid");
            return result;
        }
        var manifest = check.Manifest;
        result.Version = manifest.Version;
        // stage12：套用前再驗一次（防手構 Manifest 繞過 ParseManifest）：
        // version 可解析、delete_files 上限、每條 path 在可寫範圍內。
        if (!SelfUpdateService.IsParsableVersion(manifest.Version)
            || manifest.DeleteFiles.Count > ManifestMaxDeleteFiles
            || manifest.Files.Any(f => !TryNormalizeManifestPath(f.Path, out _, out _))
            || manifest.DeleteFiles.Any(p => !TryNormalizeManifestPath(p, out _, out _)))
        {
            result.Status = ApplyStatus.ManifestInvalid;
            result.Detail = DboStrings.T("HanhuaOnlineManifestInvalid");
            return result;
        }
        if (!IsValidFlavor(options.Flavor)
            || (manifest.Flavor.Length > 0 && manifest.Flavor != options.Flavor))
        {
            result.Status = ApplyStatus.FlavorMismatch;
            result.Detail = DboStrings.F(
                "HanhuaOnlineFlavorMismatchFormat", manifest.Flavor + " / " + options.Flavor);
            return result;
        }
        if (check.Status == CheckStatus.UpToDate
            && string.Equals(check.LocalVersion, manifest.Version, StringComparison.OrdinalIgnoreCase))
        {
            result.Status = ApplyStatus.AlreadyUpToDate;
            return result;
        }
        if (manifest.DisableAutoUpdate && !allowWhenAutoUpdateDisabled)
        {
            result.Status = ApplyStatus.AutoUpdateDisabled;
            result.Detail = DboStrings.T("HanhuaOnlineDisabledByManifest");
            return result;
        }
        string localVersion = LocalVersion(options.RootDir, options.Flavor);
        if (localVersion.Length > 0
            && CompareHanhuaVersions(manifest.Version, localVersion) < 0
            && !allowDowngrade)
        {
            result.Status = ApplyStatus.DowngradeRefused;
            result.Detail = DboStrings.F(
                "HanhuaOnlineOlderRemoteFormat", localVersion, manifest.Version);
            return result;
        }
        if (check.GameVersionMismatch && !allowGameVersionMismatch)
        {
            result.Status = ApplyStatus.GameVersionMismatch;
            result.Detail = DboStrings.F(
                "HanhuaOnlineGameVersionMismatchFormat",
                manifest.GameVersion, check.LocalGameVersion);
            return result;
        }
        if (IsGameClientRunning(options.RootDir))
        {
            result.Status = ApplyStatus.GameRunning;
            result.Detail = DboStrings.T("HanhuaOnlineGameRunningRefused");
            return result;
        }

        string rootDir = ResolveRootDir(options.RootDir);
        string gameDir = "";
        string bundleDir = "";

        if (!TryEnterRun(out var runCts, cancellationToken))
        {
            result.Status = ApplyStatus.ApplyFailed;
            result.Detail = DboStrings.T("HanhuaOnlineAlreadyRunning");
            return result;
        }

        // 回復所需狀態（下載階段失敗時尚未動任何檔案，不需回復）
        string? bundleBackupDir = null;
        string? gameBackupDir = null;
        bool bundleExistedBefore = false;
        var touchedGameFiles = new List<(string Rel, bool ExistedBefore)>();
        bool writePhaseStarted = false;
        string stage = "download";

        try
        {
            var ct = runCts.Token;
            gameDir = GameService.ResolveGameDir(rootDir);
            bundleDir = HanhuaService.BundledDirFor(options.Flavor);
            bundleExistedBefore = Directory.Exists(bundleDir);

            // 下載前先確認漢化包目錄可寫（exe 旁可能是唯讀位置），
            // 不要下載完幾百 MB 才發現套不進去。
            EnsureDirectoryWritable(bundleDir);

            var plan = await BuildPlanAsync(options, gameDir, manifest, ct).ConfigureAwait(false);
            var toDownload = plan.Where(p => p.NeedsDownload).ToList();
            result.FilesSkipped = plan.Count - toDownload.Count;
            long bytesTotal = toDownload.Where(p => p.File.Size > 0).Sum(p => p.File.Size);

            // ---- 階段 1：下載到暫存（取消/失敗不動遊戲與漢化包，暫存保留供續傳） ----
            string stagingDir = StagingDirFor(options.Flavor, manifest.Version);
            long bytesDone = 0;
            // stage12：已完成檔案的實際大小累計，供總量上限串流檢查。
            long completedDownloadBytes = 0;
            int filesDone = 0;
            foreach (var item in toDownload)
            {
                ct.ThrowIfCancellationRequested();
                string stagingPath = ResolveUnder(stagingDir, item.File.Path);
                long downloaded = await DownloadFileWithFallbackAsync(
                    options, manifest, item.File, stagingPath, completedDownloadBytes,
                    fileBytes =>
                    {
                        Report(new ProgressInfo
                        {
                            Phase = Phase.Downloading,
                            CurrentFile = item.File.Path,
                            FilesDone = filesDone,
                            FilesTotal = toDownload.Count,
                            BytesDone = bytesDone + fileBytes,
                            BytesTotal = bytesTotal,
                        });
                    },
                    ct).ConfigureAwait(false);
                completedDownloadBytes += new FileInfo(stagingPath).Length;
                bytesDone += item.File.Size > 0 ? item.File.Size : downloaded;
                result.BytesDownloaded += downloaded;
                filesDone++;
                result.FilesDownloaded++;
                Report(new ProgressInfo
                {
                    Phase = Phase.Downloading,
                    CurrentFile = item.File.Path,
                    FilesDone = filesDone,
                    FilesTotal = toDownload.Count,
                    BytesDone = bytesDone,
                    BytesTotal = bytesTotal,
                });
            }

            // ---- 階段 2：備份（舊漢化包整包 + 本次會動到的遊戲檔） ----
            stage = "backup";
            Report(new ProgressInfo { Phase = Phase.BackingUp, FilesTotal = manifest.Files.Count });
            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            bundleBackupDir = Path.Combine(
                OnlineRootDir, "bundle-backup", options.Flavor + "-" + stamp);
            gameBackupDir = Path.Combine(
                OnlineRootDir, "apply-backup", options.Flavor + "-" + stamp);
            var removedPaths = ManagedRemovedPaths(options, gameDir, manifest);
            var deletePaths = manifest.DeleteFiles
                .Concat(removedPaths)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (bundleExistedBefore)
                CopyDirectory(bundleDir, bundleBackupDir);
            foreach (string rel in manifest.Files.Select(f => f.Path).Concat(deletePaths)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                string gamePath = ResolveUnder(gameDir, rel);
                bool existed = File.Exists(gamePath);
                touchedGameFiles.Add((rel, existed));
                if (existed)
                {
                    string backupPath = ResolveUnder(gameBackupDir, rel);
                    EnsureParentDirectory(backupPath);
                    File.Copy(gamePath, backupPath, true);
                }
            }

            // ---- 階段 3：同步進漢化包（下載檔從暫存複製；遊戲已最新但包舊的檔從遊戲回填） ----
            stage = "apply";
            writePhaseStarted = true;
            Report(new ProgressInfo { Phase = Phase.Applying, FilesTotal = manifest.Files.Count });
            foreach (var item in plan)
            {
                ct.ThrowIfCancellationRequested();
                if (item.BundleUpToDate)
                    continue;
                string bundlePath = ResolveUnder(bundleDir, item.File.Path);
                EnsureParentDirectory(bundlePath);
                if (item.GameUpToDate)
                {
                    // 遊戲裡就是正確內容（hash 已驗），回填漢化包免下載，
                    // 之後遊戲補丁後的自動重套才有新版可用。
                    File.Copy(ResolveUnder(gameDir, item.File.Path), bundlePath, true);
                }
                else
                {
                    File.Copy(ResolveUnder(stagingDir, item.File.Path), bundlePath, true);
                }
            }
            // delete_files 與已下架管理檔也從漢化包移除，避免日後重套時復活
            foreach (string rel in deletePaths)
            {
                string bundlePath = ResolveUnder(bundleDir, rel);
                if (File.Exists(bundlePath))
                    File.Delete(bundlePath);
            }

            // ---- 階段 4：既有套用邏輯寫入遊戲目錄（含 _hanhua_backup 與 exe 驗簽補丁） ----
            ct.ThrowIfCancellationRequested();
            string applyCode = await Task.Run(
                () => HanhuaService.Apply(rootDir, options.Flavor), ct).ConfigureAwait(false);
            result.HanhuaApplyCode = applyCode;
            if (applyCode != "Done" && applyCode != "DoneExePatched")
            {
                throw new InvalidOperationException(
                    DboStrings.F("HanhuaOnlineApplyCodeFormat", applyCode));
            }

            // ---- 階段 5：移除遊戲目錄的 delete_files / 已下架管理檔 ----
            if (deletePaths.Count > 0)
            {
                Report(new ProgressInfo { Phase = Phase.Deleting, FilesTotal = deletePaths.Count });
                int deleted = 0;
                foreach (string rel in deletePaths)
                {
                    ct.ThrowIfCancellationRequested();
                    string gamePath = ResolveUnder(gameDir, rel);
                    if (File.Exists(gamePath))
                        File.Delete(gamePath);
                    deleted++;
                    Report(new ProgressInfo
                    {
                        Phase = Phase.Deleting,
                        CurrentFile = rel,
                        FilesDone = deleted,
                        FilesTotal = deletePaths.Count,
                    });
                }
            }

            // ---- 階段 6：全檔校驗（manifest hash + 既有 IsApplied 判定） ----
            Report(new ProgressInfo { Phase = Phase.Verifying, FilesTotal = manifest.Files.Count });
            int verified = 0;
            foreach (var file in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                string gamePath = ResolveUnder(gameDir, file.Path);
                if (!await FileMatchesAsync(gamePath, file, ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        DboStrings.F("HanhuaOnlineVerifyFailedFormat", file.Path));
                }
                verified++;
                Report(new ProgressInfo
                {
                    Phase = Phase.Verifying,
                    CurrentFile = file.Path,
                    FilesDone = verified,
                    FilesTotal = manifest.Files.Count,
                });
            }
            if (!HanhuaService.IsApplied(rootDir, options.Flavor))
            {
                throw new InvalidOperationException(DboStrings.T("HanhuaOnlineVerifyFailed"));
            }

            // ---- 階段 7：寫本地版本記錄、清暫存、修剪舊備份 ----
            SaveAppliedState(gameDir, options.Flavor, manifest);
            TryDeleteDirectory(stagingDir);
            PruneOldBackups(options.Flavor, bundleBackupDir, gameBackupDir);

            result.Status = ApplyStatus.Done;
            Report(new ProgressInfo
            {
                Phase = Phase.Done,
                FilesDone = manifest.Files.Count,
                FilesTotal = manifest.Files.Count,
                BytesDone = bytesDone,
                BytesTotal = bytesTotal,
                Detail = manifest.Version,
            });
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || runCts.IsCancellationRequested)
        {
            result.Status = ApplyStatus.Cancelled;
            if (writePhaseStarted)
            {
                bool rolledBack = Rollback(
                    gameDir, bundleDir, bundleExistedBefore,
                    bundleBackupDir, gameBackupDir, touchedGameFiles);
                if (!rolledBack)
                {
                    result.Status = ApplyStatus.RollbackFailed;
                    result.Detail = DboStrings.T("HanhuaOnlineRollbackFailed");
                }
            }
            Report(new ProgressInfo { Phase = Phase.Cancelled, Detail = result.Detail });
            return result;
        }
        catch (Exception ex)
        {
            result.Detail = ex.Message;
            if (writePhaseStarted)
            {
                bool rolledBack = Rollback(
                    gameDir, bundleDir, bundleExistedBefore,
                    bundleBackupDir, gameBackupDir, touchedGameFiles);
                result.Status = rolledBack ? ApplyStatus.ApplyFailed : ApplyStatus.RollbackFailed;
                if (!rolledBack)
                    result.Detail = DboStrings.T("HanhuaOnlineRollbackFailed") + " " + ex.Message;
            }
            else
            {
                // 下載/備份階段失敗：尚未寫入遊戲與漢化包（備份本身只讀來源），無需回復
                result.Status = stage == "download"
                    ? ApplyStatus.DownloadFailed
                    : ApplyStatus.ApplyFailed;
            }
            Report(new ProgressInfo { Phase = Phase.Failed, Detail = result.Detail });
            return result;
        }
        finally
        {
            ExitRun(runCts);
        }
    }

    /// <summary>
    /// 手動「立即更新」與自動套用共用入口：先檢查，有新版（或內容漂移）才套用；
    /// 已最新回 AlreadyUpToDate；disable_auto_update/降版/遊戲版本不符
    /// 依 allow* 參數決定是否放行（自動流程全傳 false，只會回對應拒絕狀態）。
    /// </summary>
    public static async Task<ApplyResult> CheckAndApplyAsync(
        HanhuaOnlineOptions options,
        bool allowDowngrade = false,
        bool allowWhenAutoUpdateDisabled = false,
        bool allowGameVersionMismatch = false,
        CancellationToken cancellationToken = default)
    {
        var check = await CheckAsync(options, cancellationToken).ConfigureAwait(false);
        switch (check.Status)
        {
            case CheckStatus.Disabled:
                return new ApplyResult { Status = ApplyStatus.Disabled, Flavor = options.Flavor };
            case CheckStatus.NotConfigured:
                return new ApplyResult
                {
                    Status = ApplyStatus.NotConfigured,
                    Flavor = options.Flavor,
                    Detail = check.Detail,
                };
            case CheckStatus.Cancelled:
                return new ApplyResult { Status = ApplyStatus.Cancelled, Flavor = options.Flavor };
            case CheckStatus.Error:
                return new ApplyResult
                {
                    Status = ApplyStatus.ManifestInvalid,
                    Flavor = options.Flavor,
                    Detail = check.Detail,
                };
            case CheckStatus.UpToDate:
                // 本地無記錄但內容已一致：仍走一次 Apply 建立漢化包與版本記錄
                if (check.LocalVersion.Length > 0)
                {
                    return new ApplyResult
                    {
                        Status = ApplyStatus.AlreadyUpToDate,
                        Flavor = options.Flavor,
                        Version = check.RemoteVersion,
                    };
                }
                break;
            case CheckStatus.OlderRemote:
                if (!allowDowngrade)
                {
                    return new ApplyResult
                    {
                        Status = ApplyStatus.DowngradeRefused,
                        Flavor = options.Flavor,
                        Version = check.RemoteVersion,
                        Detail = DboStrings.F(
                            "HanhuaOnlineOlderRemoteFormat", check.LocalVersion, check.RemoteVersion),
                    };
                }
                break;
            case CheckStatus.DisabledByManifest:
                if (!allowWhenAutoUpdateDisabled)
                {
                    return new ApplyResult
                    {
                        Status = ApplyStatus.AutoUpdateDisabled,
                        Flavor = options.Flavor,
                        Version = check.RemoteVersion,
                        Detail = DboStrings.T("HanhuaOnlineDisabledByManifest"),
                    };
                }
                break;
        }
        return await ApplyAsync(
            options, check, allowDowngrade, allowWhenAutoUpdateDisabled,
            allowGameVersionMismatch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 跟遊戲補丁一起更新的掛點：遊戲補丁套用完成後呼叫（取代或接在既有
    /// HanhuaService.Apply 重套之後，整合方式見 INTEGRATION.md）。
    /// 條件不符（未開開關、更新前沒套漢化、未設定來源）回 Skipped、不連網；
    /// 檢查/套用失敗只回狀態不拋例外，絕不讓遊戲補丁更新本身判失敗，
    /// 呼叫端失敗時應退回既有 HanhuaService.Apply 重套舊漢化。
    /// 注意：遊戲補丁會把漢化檔覆蓋回原文，同版本也會因內容漂移觸發重套。
    /// </summary>
    public static async Task<ApplyResult> ReapplyAfterGamePatchAsync(
        string rootDir,
        string flavorBeforeUpdate,
        HanhuaOnlineOptions options,
        CancellationToken cancellationToken = default)
    {
        var skipped = new ApplyResult { Status = ApplyStatus.Skipped, Flavor = flavorBeforeUpdate ?? "" };
        try
        {
            if (options == null || !options.Enabled || !options.UpdateWithGamePatch)
                return skipped;
            if (string.IsNullOrEmpty(flavorBeforeUpdate) || !IsValidFlavor(flavorBeforeUpdate))
                return skipped;
            if (options.ManifestUrls.Count == 0)
                return skipped;

            var effective = new HanhuaOnlineOptions
            {
                Enabled = true,
                ManifestUrlsText = options.ManifestUrlsText,
                Flavor = flavorBeforeUpdate,
                AutoCheck = options.AutoCheck,
                UpdateWithGamePatch = true,
                RootDir = rootDir,
            };
            return await CheckAndApplyAsync(
                effective, allowDowngrade: false, allowWhenAutoUpdateDisabled: false,
                allowGameVersionMismatch: false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ApplyResult { Status = ApplyStatus.Cancelled, Flavor = flavorBeforeUpdate ?? "" };
        }
        catch (Exception ex)
        {
            return new ApplyResult
            {
                Status = ApplyStatus.ApplyFailed,
                Flavor = flavorBeforeUpdate ?? "",
                Detail = ex.Message,
            };
        }
    }

    // ===== 下載（多源 fallback + 續傳 + 限速 + 逐檔校驗） =====

    private static string StagingDirFor(string flavor, string version)
    {
        return Path.Combine(OnlineRootDir, "staging", flavor + "-" + SanitizeFolderName(version));
    }

    private static string SanitizeFolderName(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in (name ?? "").Trim())
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                      || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_';
            sb.Append(ok ? c : '_');
        }
        string result = sb.ToString().Trim('.', ' ');
        return result.Length == 0 ? "unknown" : result;
    }

    /// <summary>
    /// 單檔候選下載網址（依序嘗試）：
    /// - url 為絕對 https：只有該網址（不擅自改 host，避免打到不存在的鏡像路徑）。
    /// - url 為相對路徑或留空（用 path）：先以勝出的 manifest 為基準解析，
    ///   再以清單中其他 manifest 為基準解析同一相對路徑（鏡像同結構時可救援）。
    /// </summary>
    private static List<string> ResolveFileUrls(
        HanhuaOnlineOptions options, Manifest manifest, ManifestFile file)
    {
        var urls = new List<string>();
        string raw = file.Url.Length > 0 ? file.Url : file.Path;
        if (IsHttpsUrl(raw))
        {
            urls.Add(raw.Trim());
            return urls;
        }
        var bases = new List<string> { manifest.SourceUrl };
        foreach (string u in options.ManifestUrls)
        {
            if (!bases.Contains(u, StringComparer.OrdinalIgnoreCase))
                bases.Add(u);
        }
        foreach (string baseUrl in bases)
        {
            try
            {
                var resolved = new Uri(new Uri(baseUrl), raw);
                if (resolved.Scheme != Uri.UriSchemeHttps)
                    continue;
                string text = resolved.ToString();
                if (!urls.Contains(text, StringComparer.OrdinalIgnoreCase))
                    urls.Add(text);
            }
            catch
            {
                // 基準網址或相對路徑不合法：跳過此候選，其他來源照試
            }
        }
        return urls;
    }

    /// <summary>
    /// 下載單檔到暫存路徑並校驗 SHA256；候選網址依序試，全部失敗拋 IOException
    /// （訊息含每條候選的失敗原因）。已下載完整且校驗通過的暫存檔直接跳過
    /// （上次中斷後重跑不重下）；.part 支援 Range 續傳。
    /// 回傳實際下載位元組數（跳過時為 0）。
    /// </summary>
    private static async Task<long> DownloadFileWithFallbackAsync(
        HanhuaOnlineOptions options,
        Manifest manifest,
        ManifestFile file,
        string stagingPath,
        long completedDownloadBytes,
        Action<long> onFileBytes,
        CancellationToken ct)
    {
        if (await FileMatchesAsync(stagingPath, file, ct).ConfigureAwait(false))
        {
            onFileBytes(file.Size > 0 ? file.Size : new FileInfo(stagingPath).Length);
            return 0;
        }

        var candidates = ResolveFileUrls(options, manifest, file);
        if (candidates.Count == 0)
            throw new IOException(DboStrings.F("HanhuaOnlineNoDownloadUrlFormat", file.Path));

        var errors = new List<string>();
        foreach (string url in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                long downloaded = await DownloadOneAsync(url, file, stagingPath, completedDownloadBytes, onFileBytes, ct)
                    .ConfigureAwait(false);
                if (!await FileMatchesAsync(stagingPath, file, ct).ConfigureAwait(false))
                {
                    // 校驗不過的檔案絕不留著續傳/套用（proxy 竄改、鏡像放錯檔都在這裡擋下）
                    TryDeleteFile(stagingPath);
                    TryDeleteFile(stagingPath + ".part");
                    throw new IOException(
                        DboStrings.F("HanhuaOnlineVerifyFailedFormat", file.Path));
                }
                return downloaded;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (DownloadLimitExceededException)
            {
                // 超限是整包問題，換鏡像只會再下一次上限量；超限 .part 不留著續傳。
                TryDeleteFile(stagingPath + ".part");
                throw;
            }
            catch (Exception ex)
            {
                errors.Add(url + " : " + ex.Message);
                onFileBytes(0);
            }
        }
        throw new IOException(
            DboStrings.F("HanhuaOnlineDownloadFailedFormat", file.Path)
            + " " + string.Join(" | ", errors));
    }

    /// <summary>下載大小超限（單檔/總量）：不換源重試，避免每條鏡像各下一次上限量。</summary>
    private sealed class DownloadLimitExceededException : IOException
    {
        public DownloadLimitExceededException(string message) : base(message) { }
    }

    private static async Task<long> DownloadOneAsync(
        string url,
        ManifestFile file,
        string stagingPath,
        long completedDownloadBytes,
        Action<long> onFileBytes,
        CancellationToken ct)
    {
        // stage12：payload 只准 https（候選網址產生處已擋，這裡再驗一次）。
        if (!IsHttpsUrl(url))
            throw new IOException("hanhua payload url must be https: " + file.Path);
        // 單檔上限：宣告大小與硬上限取小；未宣告 size 時就是硬上限串流計數。
        long fileLimit = file.Size >= 0 ? Math.Min(file.Size, MaxFileBytes) : MaxFileBytes;
        EnsureParentDirectory(stagingPath);
        string partPath = stagingPath + ".part";
        long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (existing > fileLimit
            || completedDownloadBytes + existing > MaxTotalDownloadBytes)
        {
            TryDeleteFile(partPath);
            existing = 0;
        }
        if (file.Size >= 0 && existing == file.Size && existing > 0)
        {
            // 上次已下完但還沒改名；直接改名交給外層校驗，校驗不過會整檔丟棄
            File.Move(partPath, stagingPath, true);
            onFileBytes(existing);
            return 0;
        }

        using var client = ClientProvider.Create();
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0)
            req.Headers.Range = new RangeHeaderValue(existing, null);

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
        {
            // 伺服器認為已超出範圍：丟掉 .part 從頭來（只重試一次，避免無限迴圈）
            TryDeleteFile(partPath);
            return await DownloadOneFreshAsync(url, file, stagingPath, completedDownloadBytes, onFileBytes, ct)
                .ConfigureAwait(false);
        }
        resp.EnsureSuccessStatusCode();
        // stage12：轉址後仍必須是 https。
        if (resp.RequestMessage?.RequestUri is Uri finalUri
            && finalUri.Scheme != Uri.UriSchemeHttps)
            throw new IOException("hanhua payload redirected to a non-https url: " + file.Path);

        bool append = existing > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
        if (append && resp.Content.Headers.ContentRange?.From is long from && from != existing)
            append = false;
        if (!append)
            existing = 0;

        // 宣告 Content-Length 就超限：不開始串流。
        if (resp.Content.Headers.ContentLength is long contentLength
            && (existing + contentLength > MaxFileBytes
                || completedDownloadBytes + existing + contentLength
                   > MaxTotalDownloadBytes))
        {
            TryDeleteFile(partPath);
            throw new DownloadLimitExceededException(
                "hanhua download exceeds size limit (single file "
                + MaxFileBytes + " bytes, total " + MaxTotalDownloadBytes
                + " bytes): " + file.Path);
        }

        long total = file.Size;
        long downloadedThisRun = 0;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var fs = new FileStream(
            partPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buf = new byte[81920];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var readTask = src.ReadAsync(buf, 0, buf.Length, ct);
                var stallTask = Task.Delay(TimeSpan.FromSeconds(DownloadStallSeconds), ct);
                var finished = await Task.WhenAny(readTask, stallTask).ConfigureAwait(false);
                if (finished == stallTask && !readTask.IsCompleted)
                {
                    ct.ThrowIfCancellationRequested();
                    // 停滯看門狗：長時間無位元組視為此來源卡死，換下一條候選（.part 保留續傳）；
                    // 遲到的 read 例外吞掉，避免未觀察例外
                    _ = readTask.ContinueWith(
                        t => { _ = t.Exception; },
                        TaskContinuationOptions.OnlyOnFaulted);
                    throw new IOException(DboStrings.T("HanhuaOnlineDownloadStalled"));
                }
                int n = await readTask.ConfigureAwait(false);
                if (n == 0)
                    break;
                // stage12：寫入前串流計數，未宣告 size 也擋單檔/總量硬上限；
                // 只超過宣告大小（未超硬上限）仍走大小不符、可換鏡像。
                if (existing + n > MaxFileBytes
                    || completedDownloadBytes + existing + n > MaxTotalDownloadBytes)
                {
                    throw new DownloadLimitExceededException(
                        "hanhua download exceeds size limit (single file "
                        + MaxFileBytes + " bytes, total " + MaxTotalDownloadBytes
                        + " bytes): " + file.Path);
                }
                if (total >= 0 && existing + n > total)
                {
                    throw new IOException(
                        DboStrings.F("HanhuaOnlineSizeMismatchFormat", file.Path));
                }
                await fs.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                existing += n;
                downloadedThisRun += n;
                if (total >= 0 && existing > total)
                {
                    throw new IOException(
                        DboStrings.F("HanhuaOnlineSizeMismatchFormat", file.Path));
                }
                onFileBytes(existing);
                // 全域下載限速（stage8）：與遊戲補丁共用同一額度池
                if (total < 0 || existing < total)
                    await DownloadThrottle.Shared.WaitAsync(n, ct).ConfigureAwait(false);
            }
            await fs.FlushAsync(ct).ConfigureAwait(false);
        }

        if (total >= 0 && existing != total)
        {
            throw new IOException(DboStrings.F("HanhuaOnlineSizeMismatchFormat", file.Path));
        }
        File.Move(partPath, stagingPath, true);
        onFileBytes(existing);
        return downloadedThisRun;
    }

    private static async Task<long> DownloadOneFreshAsync(
        string url,
        ManifestFile file,
        string stagingPath,
        long completedDownloadBytes,
        Action<long> onFileBytes,
        CancellationToken ct)
    {
        // .part 已被清掉，DownloadOneAsync 會走全新下載路徑（existing = 0，不帶 Range）
        return await DownloadOneAsync(url, file, stagingPath, completedDownloadBytes, onFileBytes, ct).ConfigureAwait(false);
    }

    // ===== 備份 / 回復 / 清理 =====

    private static void EnsureParentDirectory(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static void EnsureDirectoryWritable(string dir)
    {
        Directory.CreateDirectory(dir);
        string probe = Path.Combine(dir, ".hanhua-online-write-probe");
        File.WriteAllText(probe, "");
        File.Delete(probe);
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string src in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDir, src);
            string dst = Path.Combine(destDir, rel);
            EnsureParentDirectory(dst);
            File.Copy(src, dst, true);
        }
    }

    /// <summary>
    /// 回復套用前狀態：遊戲檔逐檔還原（原本不存在的刪掉）、漢化包整包還原
    /// （原本不存在就刪掉本次建立的）。best-effort 全做完才回報，任一失敗回 false。
    /// exe 驗簽補丁不回復：維持寬鬆驗簽對官方/舊漢化內容都可啟動
    /// （與 HanhuaService.Restore 的 DonePartial 同一取捨），整檔覆蓋 exe 反而危險。
    /// </summary>
    private static bool Rollback(
        string gameDir,
        string bundleDir,
        bool bundleExistedBefore,
        string? bundleBackupDir,
        string? gameBackupDir,
        List<(string Rel, bool ExistedBefore)> touchedGameFiles)
    {
        Report(new ProgressInfo { Phase = Phase.RollingBack });
        bool ok = true;
        foreach (var (rel, existedBefore) in touchedGameFiles)
        {
            try
            {
                string gamePath = ResolveUnder(gameDir, rel);
                if (existedBefore && gameBackupDir != null)
                {
                    string backupPath = ResolveUnder(gameBackupDir, rel);
                    EnsureParentDirectory(gamePath);
                    File.Copy(backupPath, gamePath, true);
                }
                else if (!existedBefore && File.Exists(gamePath))
                {
                    File.Delete(gamePath);
                }
            }
            catch
            {
                ok = false;
            }
        }
        try
        {
            // 只刪已驗證語言的漢化包目錄本身，絕不遞迴刪其他路徑
            if (Directory.Exists(bundleDir))
                Directory.Delete(bundleDir, true);
            if (bundleExistedBefore && bundleBackupDir != null && Directory.Exists(bundleBackupDir))
                CopyDirectory(bundleBackupDir, bundleDir);
        }
        catch
        {
            ok = false;
        }
        return ok;
    }

    private static void SaveAppliedState(string gameDir, string flavor, Manifest manifest)
    {
        var state = LoadStateFile();
        var entry = FindState(state, gameDir, flavor);
        if (entry == null)
        {
            entry = new LocalState { GameDir = NormalizeDirKey(gameDir), Flavor = flavor };
            state.Entries.Add(entry);
        }
        entry.Version = manifest.Version;
        entry.ManifestUrl = manifest.SourceUrl;
        entry.AppliedAtUtc = DateTime.UtcNow;
        entry.LastCheckUtc = DateTime.UtcNow;
        entry.Files = manifest.Files
            .Select(f => new ManifestFile { Path = f.Path, Sha256 = f.Sha256, Size = f.Size })
            .ToList();
        SaveStateFile(state);
    }

    /// <summary>備份只留最近一份（本次這份），舊的修剪掉，避免 pak 備份吃爆磁碟。</summary>
    private static void PruneOldBackups(string flavor, string? keepBundleBackup, string? keepGameBackup)
    {
        PruneBackupRoot(Path.Combine(OnlineRootDir, "bundle-backup"), flavor, keepBundleBackup);
        PruneBackupRoot(Path.Combine(OnlineRootDir, "apply-backup"), flavor, keepGameBackup);
    }

    private static void PruneBackupRoot(string root, string flavor, string? keepDir)
    {
        try
        {
            if (!Directory.Exists(root))
                return;
            foreach (string dir in Directory.GetDirectories(root, flavor + "-*"))
            {
                if (keepDir != null
                    && string.Equals(
                        NormalizeDirKey(dir), NormalizeDirKey(keepDir),
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                TryDeleteDirectory(dir);
            }
        }
        catch
        {
            // 修剪失敗只是多占磁碟，不影響更新結果
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
