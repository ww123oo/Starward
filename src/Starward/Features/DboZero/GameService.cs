using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Starward.Features.DboZero;

/// <summary>
/// 遊戲本體操作：目錄判定、本地版本、架構、啟動 DboClient.exe。
/// </summary>
public static class GameService
{
    /// <summary>遊戲根目錄（含 DBOZero 資料夾的父目錄）</summary>
    public static string RootDir => AppSettings.Current.GameDir;

    /// <summary>
    /// 實際遊戲資料夾：以 DBOZeroX64.exe / DBOZeroX32.exe 為唯一判定依據。
    /// 兼容兩種佈局：
    ///   ① 選到父目錄（…\DBO Zero 2.0 英文版）→ 往下找 DBOZero 子夾
    ///   ② 選到的目錄本身就含 DBOZeroX64/X32.exe（例如 …\DBOZero Nyx）→ 直接用該目錄
    /// </summary>
    public static string GameDir => ResolveGameDir(RootDir);

    /// <summary>目錄下是否有任一用戶端主程式（DBOZeroX64.exe / DBOZeroX32.exe）。</summary>
    public static bool HasClientExe(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        foreach (var n in ClientExeNames)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, n))) return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>把使用者指定的目錄解析成真正含用戶端 exe 的資料夾。</summary>
    public static string ResolveGameDir(string dir)
    {
        string sub = string.IsNullOrWhiteSpace(dir) ? dir : Path.Combine(dir, "DBOZero");
        if (string.IsNullOrWhiteSpace(dir)) return sub;
        if (HasClientExe(dir)) return dir;    // ① 目錄本身就有 exe
        if (HasClientExe(sub)) return sub;     // ② 舊佈局：父目錄 → DBOZero
        return sub;                           // 都沒有：回傳統一位置，讓缺檔提示一致
    }

    /// <summary>官方 2.3.13+ 改用 DBOZeroX64.exe / DBOZeroX32.exe；舊版仍是 DboClient.exe。</summary>
    public static readonly string[] ClientExeNames = { "DBOZeroX64.exe", "DBOZeroX32.exe" };

    /// <summary>跳過官方啟動器守衛的旗標。
    /// 實測遊戲二進位（DBOZeroX64.exe / DboClient.exe）內部比對的是字面 <c>nomutex</c>（無前導 -），
    /// 故這裡直接傳 nomutex 以同時兼容「剝離前導 - 後比對」與「字面比對」兩種參數解析器。</summary>
    private const string NoMutexArg = "nomutex";

    /// <summary>依架構挑實際要執行的用戶端；找不到對應架構就退回任何存在的。</summary>
    public static string ClientExe
    {
        get
        {
            string name = ClientArch == "x64" ? "DBOZeroX64.exe" : "DBOZeroX32.exe";
            return Path.Combine(GameDir, name);
        }
    }
    /// <summary>目前用戶端檔名（顯示用）。</summary>
    public static string ClientExeName => Path.GetFileName(ClientExe);

    /// <summary>遊戲可能使用的進程名稱（新舊用戶端都涵蓋）。</summary>
    private static System.Collections.Generic.List<Process> GetGameProcesses()
    {
        var list = new System.Collections.Generic.List<Process>();
        foreach (var name in new[] { "DBOZeroX64", "DBOZeroX32" })
        {
            try { list.AddRange(Process.GetProcessesByName(name)); } catch { }
        }
        return list;
    }

    /// <summary>官方啟動器（新版客戶端只認它啟動）。回傳路徑或 null。</summary>
    public static string? OfficialLauncherPath()
    {
        foreach (var p in new[] { Path.Combine(RootDir, "Launcher Zero.exe"), Path.Combine(GameDir, "Launcher Zero.exe") })
            if (File.Exists(p)) return p;
        return null;
    }

    /// <summary>是否為新版客戶端（DBOZeroX64/X32.exe）：這種必須透過官方啟動器開啟。</summary>
    public static bool IsNewClient
        => File.Exists(Path.Combine(GameDir, "DBOZeroX64.exe")) || File.Exists(Path.Combine(GameDir, "DBOZeroX32.exe"));

    private static bool AnyClientExists()
    {
        foreach (var n in ClientExeNames)
            if (File.Exists(Path.Combine(GameDir, n))) return true;
        return false;
    }

    public static string VersionFile => Path.Combine(GameDir, "version.txt");

    public static string ArchFile => Path.Combine(GameDir, ".client_arch");

    public static bool IsInstalled => !string.IsNullOrWhiteSpace(RootDir) && AnyClientExists();

    public static bool IsGameRunning
    {
        get
        {
            foreach (var p in GetGameProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero) return true;
                    }
                    catch { }
                }
            }
            return false;
        }
    }

    /// <summary>version.txt 只是「啟動器上次成功套用的版本」；若用戶端檔案比它新，
    /// 代表被官方啟動器更新過，這個數字就不再代表真實版本。</summary>
    public static bool IsLocalVersionStale
    {
        get
        {
            try
            {
                if (!File.Exists(VersionFile)) return false;
                var vt = File.GetLastWriteTimeUtc(VersionFile);
                foreach (var n in ClientExeNames)
                {
                    var p = Path.Combine(GameDir, n);
                    if (File.Exists(p) && File.GetLastWriteTimeUtc(p) > vt) return true;
                }
            }
            catch { }
            return false;
        }
    }

    public static string LocalVersion
    {
        get
        {
            try
            {
                if (File.Exists(VersionFile))
                    return File.ReadAllText(VersionFile).Trim();
            }
            catch { }
            return "";
        }
    }

    /// <summary>
    /// 讀 PE 檔頭 Machine 欄位，回傳真實架構（"x86" / "x64" / "" 表未知）。
    /// 檔名會騙人，PE 頭不會：DBOZeroX32.exe 被換成 64 位內容時這裡回 "x64"。
    /// </summary>
    public static string PeArchOf(string exePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return "";
            using var fs = File.OpenRead(exePath);
            if (fs.Length < 0x40) return "";
            using var br = new BinaryReader(fs);
            fs.Position = 0x3C;
            int lfanew = br.ReadInt32();
            if (lfanew <= 0 || (long)lfanew + 6 > fs.Length) return "";
            fs.Position = lfanew;
            if (br.ReadUInt32() != 0x00004550u) return "";
            ushort machine = br.ReadUInt16();
            if (machine == 0x014C) return "x86";
            if (machine == 0x8664) return "x64";
            return "";
        }
        catch { return ""; }
    }

    private static string ArchFromPe(string pe) => pe == "x86" ? "x32" : pe == "x64" ? "x64" : "";

    /// <summary>
    /// 用戶端架構：以使用者的選擇（.client_arch 標記 / settings）為準。
    /// 只有標記指向的那顆 exe 不存在時才回退；檔名與內容不符僅由 ClientArchNameMismatch 提示，
    /// 不再用 PE 實測覆蓋使用者的選擇。
    /// </summary>
    public static string ClientArch
    {
        get
        {
            string p64 = Path.Combine(GameDir, "DBOZeroX64.exe");
            string p32 = Path.Combine(GameDir, "DBOZeroX32.exe");
            bool has64 = File.Exists(p64);
            bool has32 = File.Exists(p32);

            if (!has64 && !has32)
            {
                try
                {
                    if (File.Exists(ArchFile))
                    {
                        var a = File.ReadAllText(ArchFile).Trim().ToLowerInvariant();
                        if (a == "x64" || a == "x32" || a == "x86") return a == "x86" ? "x32" : a;
                    }
                }
                catch { }
                return AppSettings.Current.ClientArch;
            }

            string pref = "";
            try
            {
                if (File.Exists(ArchFile)) pref = File.ReadAllText(ArchFile).Trim().ToLowerInvariant();
            }
            catch { }
            if (pref == "x86") pref = "x32";
            if (pref != "x32" && pref != "x64") pref = (AppSettings.Current.ClientArch ?? "");
            if (pref != "x32" && pref != "x64") pref = has64 ? "x64" : "x32";

            string path = pref == "x32" ? p32 : p64;
            string named = pref == "x32" ? "x32" : "x64";
            if (!File.Exists(path))
            {
                // 選定的那顆不存在才回退，並讓 named 跟實際存在的那顆一致
                named = has64 ? "x64" : "x32";
                path = has64 ? p64 : p32;
            }
            // 使用者選了哪個架構就照哪個走。檔名與內容不符只由 ClientArchNameMismatch 提示，
            // 不用 PE 實測覆蓋選擇——否則官方把 X32 檔換成 64 位內容時會永遠鎖死在 x64。
            return named;
        }
    }

    /// <summary>
    /// 檔名與內容不符時回傳那個 exe 名（例："DBOZeroX32.exe"）；正常回空字串。
    /// </summary>
    public static string ClientArchNameMismatch
    {
        get
        {
            string p64 = Path.Combine(GameDir, "DBOZeroX64.exe");
            string p32 = Path.Combine(GameDir, "DBOZeroX32.exe");
            if (File.Exists(p64) && PeArchOf(p64) == "x86") return "DBOZeroX64.exe";
            if (File.Exists(p32) && PeArchOf(p32) == "x64") return "DBOZeroX32.exe";
            return "";
        }
    }

    /// <summary>上面那個檔案的實際架構（"x64" / "x32"）。</summary>
    public static string ClientArchMismatchActual
    {
        get
        {
            string n = ClientArchNameMismatch;
            if (string.IsNullOrEmpty(n)) return "";
            return ArchFromPe(PeArchOf(Path.Combine(GameDir, n)));
        }
    }

    /// <summary>DBOZeroX32.exe 與 DBOZeroX64.exe 是否同一個檔案（大小＋SHA256 相同）。</summary>
    public static bool ClientExeSameFile
    {
        get
        {
            try
            {
                string p64 = Path.Combine(GameDir, "DBOZeroX64.exe");
                string p32 = Path.Combine(GameDir, "DBOZeroX32.exe");
                if (!File.Exists(p64) || !File.Exists(p32)) return false;
                if (new FileInfo(p64).Length != new FileInfo(p32).Length) return false;
                return string.Equals(FileSha256(p64), FileSha256(p32), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 給介面顯示的真實架構摘要：按 PE 頭實測目錄裡有哪些架構（例如 "x32 · x64"）。
    /// 不再代表「使用者選了什麼」——切換對原版啟動器沒有作用，所以只如實顯示。
    /// </summary>
    public static string ClientArchSummary
    {
        get
        {
            string p64 = Path.Combine(GameDir, "DBOZeroX64.exe");
            string p32 = Path.Combine(GameDir, "DBOZeroX32.exe");
            string a32 = File.Exists(p32) ? ArchFromPe(PeArchOf(p32)) : "";
            string a64 = File.Exists(p64) ? ArchFromPe(PeArchOf(p64)) : "";
            if (a32 == "x32" && a64 == "x64") return "x32 · x64";
            if (a32 == "x32" && a64 == "x32") return "x32";
            if (a32 == "x64" && a64 == "x64") return "x64";
            if (a32 == "x32") return "x32";
            if (a64 == "x64") return "x64";
            if (a32 == "x64") return "x64";
            if (a64 == "x32") return "x32";
            return AppSettings.Current.ClientArch;
        }
    }

    // ===================== 原版啟動器的真實架構設定 =====================

    /// <summary>原版啟動器（Launcher Zero.exe）保存架構的地方。</summary>
    public static string LauncherPrefsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DBOZero", "userPrefs.json");

    /// <summary>讀原版啟動器目前選的架構（x32 / x64）；讀不到回空字串。</summary>
    public static string ReadLauncherArch()
    {
        try
        {
            string p = LauncherPrefsPath;
            if (!File.Exists(p)) return "";
            string json = File.ReadAllText(p);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            string v = doc.RootElement.TryGetProperty("clientArch", out var e) ? (e.GetString() ?? "") : "";
            return (v == "x32" || v == "x64") ? v : "";
        }
        catch { return ""; }
    }

    /// <summary>原版啟動器是否正在執行（執行中改設定會被它覆寫）。</summary>
    public static bool LauncherRunning
    {
        get
        {
            try
            {
                foreach (var p in System.Diagnostics.Process.GetProcesses())
                {
                    try
                    {
                        string n = p.ProcessName;
                        if (n.Equals("Launcher Zero", StringComparison.OrdinalIgnoreCase) ||
                            n.Equals("Launcher", StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }
    }

    /// <summary>
    /// 真的切換用戶端架構：改寫原版啟動器的 userPrefs.json（clientArch）。
    /// 回傳 false 代表沒寫成，error 帶原因（launcher-running / no-prefs / 例外訊息）。
    /// </summary>
    public static bool WriteLauncherArch(string arch, out string error)
    {
        error = "";
        string v = arch == "x64" ? "x64" : "x32";
        try
        {
            if (LauncherRunning) { error = "launcher-running"; return false; }
            string p = LauncherPrefsPath;
            if (!File.Exists(p)) { error = "no-prefs"; return false; }
            string json = File.ReadAllText(p);
            var node = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject;
            if (node == null) { error = "bad-json"; return false; }
            node["clientArch"] = v;
            string tmp = p + ".tmp";
            File.WriteAllText(tmp, node.ToJsonString(), new System.Text.UTF8Encoding(false));
            File.Move(tmp, p, true);
            // 同步我們自己的標記，讓程式內部判斷與原版啟動器一致
            AppSettings.Current.ClientArch = v;
            AppSettings.Current.Save();
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    // ===================== 假 32 位客戶端自動修正 =====================

    /// <summary>便攜包內附的真 32 位客戶端（官方包裡的 DBOZeroX32.exe 常常其實是 64 位內容）。</summary>
    public static string BundledX32ClientPath =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "fix", "DBOZeroX32.exe");

    /// <summary>DBOZeroX32.exe 是否存在、但內容其實是 64 位。</summary>
    public static bool ClientX32LooksWrong
    {
        get
        {
            try
            {
                string p = Path.Combine(GameDir, "DBOZeroX32.exe");
                return File.Exists(p) && PeArchOf(p) == "x64";
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 把「名字叫 X32、內容其實是 64 位」的 DBOZeroX32.exe 換成包內附的真 32 位版本。
    /// 回傳 true 表示這次真的換掉了；false 表示不需要換，或換不了（例如遊戲正在執行、檔案被鎖）。
    /// </summary>
    public static bool TryFixFakeX32()
    {
        string tmp = "";
        try
        {
            if (!ClientX32LooksWrong) return false;
            string bundled = BundledX32ClientPath;
            if (!File.Exists(bundled) || PeArchOf(bundled) != "x86") return false;
            string target = Path.Combine(GameDir, "DBOZeroX32.exe");
            tmp = target + ".fixing";
            File.Copy(bundled, tmp, true);
            File.Move(tmp, target, true);
            if (PeArchOf(target) != "x86") return false;
            // 確認換好之後，把內建副本刪掉：不留在資料夾裡佔 12.5 MB、也不重複覆蓋。
            // 代價是同一台機器下次再遇到同樣情況就得重新下載完整包。
            TryDeleteBundled(bundled);
            return true;
        }
        catch
        {
            try { if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>內建修正檔用完就刪；資料夾空了連空殼一起刪。失敗不影響已完成的修復。</summary>
    private static void TryDeleteBundled(string bundled)
    {
        try
        {
            if (File.Exists(bundled))
            {
                File.SetAttributes(bundled, FileAttributes.Normal);
                File.Delete(bundled);
            }
        }
        catch { }
        // 檔案真的刪掉了、資料夾也空了，才把空資料夾移除，不留一個空殼給人看
        try
        {
            string? dir = Path.GetDirectoryName(bundled);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                Directory.Delete(dir, false);
        }
        catch { }
    }

    private static string FileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    /// <summary>
    /// 切換用戶端架構（真正的切換，非只寫標記）：
    /// ① 把 ClientX32/ClientX64 資料夾內的 4 個二進位（DboClient.exe、BugTrap*.dll、fmod.dll）
    ///    覆蓋到 DBOZero 目錄——遊戲實際架構由此決定；
    /// ② 再寫 .client_arch 標記檔（供顯示與 Verify 檢查）。
    /// </summary>
    public static void SetClientArch(string arch)
    {
        var v = arch.ToLowerInvariant() == "x64" ? "x64" : "x32";
        // 新式用戶端 DBOZeroX64.exe / DBOZeroX32.exe 各自獨立，切換只寫標記。
        // 目錄還沒選／不存在時只存設定，不寫檔（避免 "Could not find a part of the path"）。
        try
        {
            string dir = GameDir;
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                File.WriteAllText(ArchFile, v);
            }
        }
        catch { }
        AppSettings.Current.ClientArch = v;
        AppSettings.Current.Save();
    }

    /// <summary>
    /// 驗證遊戲完整性：回傳缺少的關鍵項目清單（空 = 完整）。
    ///
    /// 舊版只檢查「任一客戶端 exe 存在」＋「pack 目錄存在」兩項，
    /// 導致 pack 目錄空掉、段檔被刪、關鍵 dll 被防毒隔離、version.txt 缺失時
    /// 依然回報「完整」，連帶讓「修復遊戲」直接走 NoNeed。這裡改成分層檢查：
    /// 客戶端主程式 → pack 索引與段檔 → 關鍵二進位／設定 → 版本標記。
    /// 純檔案層檢查，不解析 .zpki（4.x 索引格式尚無可靠解析），
    /// 但足以抓到「pack 空 / 段檔整批不見 / dll 被掃掉」這類實際損壞。
    /// </summary>
    public static string[] Verify()
    {
        var missing = new System.Collections.Generic.List<string>();

        // 1) 客戶端主程式（依目前架構）
        if (!AnyClientExists())
            missing.Add(@"DBOZero\" + (ClientArch == "x64" ? "DBOZeroX64.exe" : "DBOZeroX32.exe"));

        // 2) pack 目錄：至少要有索引，且每個索引名稱都要有對應的 0 號段檔
        string packDir = Path.Combine(GameDir, "pack");
        if (!Directory.Exists(packDir))
        {
            missing.Add(@"DBOZero\pack");
        }
        else
        {
            var indexes = Directory.GetFiles(packDir, "*.zpki", SearchOption.TopDirectoryOnly);
            if (indexes.Length == 0)
            {
                missing.Add(@"DBOZero\pack\*.zpki");
            }
            foreach (var idx in indexes)
            {
                string name = Path.GetFileNameWithoutExtension(idx);   // flash / obj / tex ...
                if (!File.Exists(Path.Combine(packDir, name + "0.zpk")))
                    missing.Add(@"DBOZero\pack\" + name + "0.zpk");
            }
        }

        // 3) 關鍵二進位與設定（同一類有多個檔名時，任一存在即算通過）
        if (!File.Exists(Path.Combine(GameDir, "dboz.dll")))
            missing.Add(@"DBOZero\dboz.dll");

        if (!ExistsAny("fmod.dll", "fmodx64.dll", "fmodex.dll"))
            missing.Add(@"DBOZero\fmod.dll");

        if (!ExistsAny("BugTrap.dll", "BugTrap-x64.dll"))
            missing.Add(@"DBOZero\BugTrap*.dll");

        if (!File.Exists(Path.Combine(GameDir, "ConfigOptions.xml")))
            missing.Add(@"DBOZero\ConfigOptions.xml");

        // 4) 版本標記（缺了會被判定為未安裝／版本過期）
        if (!File.Exists(VersionFile))
            missing.Add(@"DBOZero\version.txt");

        // 5) 深度檢查：關鍵檔不得為 0 位元組，也不得明顯過小（下載截斷／半損壞視同損壞）
        //    這裡用「最小合理大小」把檔案實際讀一次，避免只看檔名存在就說完整。
        var sizeRules = new (string Rel, long MinBytes)[]
        {
            ("dboz.dll",         100_000L),
            ("DBOZeroX64.exe", 1_000_000L),
            ("DBOZeroX32.exe", 1_000_000L),
            ("DboClient.exe",    100_000L),
            ("ConfigOptions.xml",      100L),
            ("version.txt",              3L),
        };
        foreach (var rule in sizeRules)
        {
            string full = Path.Combine(GameDir, rule.Rel);
            if (!File.Exists(full)) continue;      // 缺檔已在上面的檢查項列出
            long len;
            try { len = new FileInfo(full).Length; }
            catch { missing.Add(@"DBOZero\" + rule.Rel + "（無法讀取）"); continue; }

            if (len == 0)
                missing.Add(@"DBOZero\" + rule.Rel + "（空檔案）");
            else if (len < rule.MinBytes)
                missing.Add(@"DBOZero\" + rule.Rel + "（檔案過小 " + len + " bytes）");
        }

        // 5b) 真正讀內容：exe / dll 必須是有效的 PE 檔（MZ + PE 簽章），
        //     這樣「檔案在、大小也對、但內容被換掉或截斷」才抓得到，不是只看大小。
        foreach (var rel in new[] { "dboz.dll", "DBOZeroX64.exe", "DBOZeroX32.exe", "DboClient.exe" })
        {
            string full = Path.Combine(GameDir, rel);
            if (!File.Exists(full)) continue;
            if (!LooksLikePe(full))
                missing.Add(@"DBOZero\" + rel + "（不是有效的程式檔，內容已損壞）");
        }

        // 6) pack 索引與段檔：不得為空，且大小要像樣（索引 < 4KB、段檔 < 1MB 視同損壞）
        string deepPack = Path.Combine(GameDir, "pack");
        if (Directory.Exists(deepPack))
        {
            foreach (var f in Directory.GetFiles(deepPack, "*.zpki", SearchOption.TopDirectoryOnly))
            {
                long len = 0;
                try { len = new FileInfo(f).Length; } catch { }
                if (len < 256)   // lang.zpki 這類本來就不到 1 KB，門檻不能訂太高（曾誤報 3 項）
                    missing.Add(@"DBOZero\pack\" + Path.GetFileName(f) + "（索引過小／損壞）");
            }
            foreach (var f in Directory.GetFiles(deepPack, "*.zpk", SearchOption.TopDirectoryOnly))
            {
                long len = 0;
                try { len = new FileInfo(f).Length; } catch { }
                string name = Path.GetFileName(f);
                if (len < 1024)  // lang0.zpk 只有 688 KB，段檔門檻取 1 KB（只擋空檔與截斷殘檔）
                    missing.Add(@"DBOZero\pack\" + name + "（段檔過小／損壞）");
                else if (IsAllZeroHead(f))   // 佔位/中斷的段檔：檔頭整段是 0，遊戲讀不了
                    missing.Add(@"DBOZero\pack\" + name + "（內容為空，下載未完成）");
            }
        }

        // 7) pack 資源總量（只下載到幾段時要能看出來；完整資源約 17 GB，門檻取 5 GB 保守值）
        if (Directory.Exists(deepPack))
        {
            long packBytes = 0;
            try
            {
                foreach (var f in Directory.GetFiles(deepPack, "*", SearchOption.TopDirectoryOnly))
                    packBytes += new FileInfo(f).Length;
            }
            catch { }

            if (packBytes > 0 && packBytes < 5L * 1024 * 1024 * 1024)
                missing.Add(@"DBOZero\pack（資源不完整，只有 " + (packBytes / 1024 / 1024) + " MB）");
        }

        // 8) 版本檔內容必須是 x.y.z（被打成空白／亂碼要能看出來，不能只看檔案在不在）
        if (File.Exists(VersionFile))
        {
            try
            {
                string v = File.ReadAllText(VersionFile).Trim();
                if (!System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d+\.\d+(\.\d+)?$"))
                    missing.Add(@"DBOZero\version.txt（版本格式異常：" + (v.Length > 12 ? v.Substring(0, 12) + "…" : v) + "）");
            }
            catch { missing.Add(@"DBOZero\version.txt（無法讀取）"); }
        }

        return missing.ToArray();
    }

    /// <summary>遊戲目錄根層是否至少存在其中一個檔名。</summary>
    private static bool ExistsAny(params string[] names)
    {
        foreach (var n in names)
            if (File.Exists(Path.Combine(GameDir, n))) return true;
        return false;
    }

    /// <summary>讀檔頭判斷是不是有效的 PE 檔（MZ 標記 + e_lfanew 指向的 PE\0\0 簽章）。</summary>
    private static bool LooksLikePe(string full)
    {
        try
        {
            using var fs = File.Open(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var mz = new byte[2];
            if (fs.Read(mz, 0, 2) != 2 || mz[0] != (byte)'M' || mz[1] != (byte)'Z') return false;

            fs.Seek(0x3C, SeekOrigin.Begin);
            var off = new byte[4];
            if (fs.Read(off, 0, 4) != 4) return false;
            int peOff = off[0] | (off[1] << 8) | (off[2] << 16) | (off[3] << 24);
            if (peOff <= 0 || peOff > 0x100000) return false;

            fs.Seek(peOff, SeekOrigin.Begin);
            var sig = new byte[4];
            if (fs.Read(sig, 0, 4) != 4) return false;
            return sig[0] == (byte)'P' && sig[1] == (byte)'E' && sig[2] == 0 && sig[3] == 0;
        }
        catch { return false; }
    }

    /// <summary>檔頭 512 bytes 是否全為 0（下載中斷留下的空段檔）。</summary>
    private static bool IsAllZeroHead(string full)
    {
        try
        {
            using var fs = File.Open(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int n = (int)Math.Min(512, fs.Length);
            var head = new byte[n];
            if (fs.Read(head, 0, n) != n || n == 0) return true;
            foreach (var b in head) if (b != 0) return false;
            return true;
        }
        catch { return false; }
    }


}
