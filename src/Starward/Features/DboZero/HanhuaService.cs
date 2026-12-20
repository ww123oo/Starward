using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Starward.Features.DboZero;

/// <summary>
/// 內置漢化：便攜包 hanhua\ 下按語言分資料夾，每個語言資料夾是一份「鏡像」——
///   hanhua\zh-TW\pack\...            繁體翻譯 pak（ZERO3/ZERO4 索引 + tbl0/1/2 + lang0）
///   hanhua\zh-TW\localize\Taiwan\... 台灣繁體語言檔（rdf / dat / alm）
///   hanhua\zh-TW\ConfigOptions.xml   把 &lt;localize folder="Taiwan" /&gt; 指到台灣語言
///   簡體同結構（hanhua\zh-CN\...）
///
/// 由使用者在設定頁按下、並在對話框選要哪種中文後才動作；
/// 覆蓋前會把遊戲原本的同路徑檔案備份到 &lt;遊戲目錄&gt;\_hanhua_backup\，
/// 只留第一次備份、不覆蓋舊備份（所以切換簡繁後想還原，備份仍是原本那份）。
/// </summary>
public static class HanhuaService
{
    /// <summary>支持的語言（顯示順序：繁體優先）。</summary>
    public static readonly string[] Flavors = { "zh-TW", "zh-CN" };

    /// <summary>客戶端主程式（ZPK2 驗簽繞過補丁要打在這兩個檔）。</summary>
    private static readonly string[] GameExeNames = { "DBOZeroX64.exe", "DBOZeroX32.exe" };

    /// <summary>
    /// 驗簽分支偏移（原版 75 1D → 補丁 EB 1D）。客戶端每次更新程式碼會位移，
    /// 這裡按 exe 檔案大小對表；不在表內（未知版本）一律視為 unsupported，不打錯位置。
    /// </summary>
    private static readonly (long Size, long Offset)[] SignCheckLayouts =
    {
        (16315392L, 0x8FA22BL), // 11/18 版客戶端
        (16317440L, 0x90A09BL), // 12/03 版客戶端（簽章檢查 call 後的 test al,al / jne +0x1D）
    };

    private static readonly byte[] SignCheckOriginal = { 0x75, 0x1D };
    private static readonly byte[] SignCheckBypass = { 0xEB, 0x1D };

    /// <summary>依 exe 檔案大小取驗簽分支偏移；未知版本回 null。</summary>
    private static long? SignCheckOffsetFor(string path)
    {
        try
        {
            long len = new FileInfo(path).Length;
            foreach (var layout in SignCheckLayouts)
                if (layout.Size == len) return layout.Offset;
        }
        catch { }
        return null;
    }

    public static string BundledRoot => Path.Combine(AppContext.BaseDirectory, "hanhua");

    public static string BundledDirFor(string flavor) => Path.Combine(BundledRoot, flavor);

    /// <summary>
    /// 便攜包 official\ 內置的官方原版檔（pack 分卷 + localize\Taiwan\language + ConfigOptions.xml）。
    /// 「還原為英文」優先從這裡還原，不再只依賴 _hanhua_backup（備份可能被污染或缺失）。
    /// </summary>
    public static string OfficialRoot => Path.Combine(AppContext.BaseDirectory, "official");

    private static bool OfficialHasPack =>
        Directory.Exists(Path.Combine(OfficialRoot, "pack")) &&
        Directory.GetFiles(Path.Combine(OfficialRoot, "pack"), "*.zpk").Length > 0;

    /// <summary>
    /// 便攜包 official\ 內置原版能否用來「還原為英文」：
    /// 需有實際檔案、含 pack 分卷，且內置漢化版本標記與目前遊戲版本一致
    /// （版本不一致時新舊格式互蓋會弄壞客戶端，寧可不給還原）。
    /// </summary>
    public static bool OfficialUsable
    {
        get
        {
            try
            {
                if (!Directory.Exists(OfficialRoot)) return false;
                if (Directory.GetFiles(OfficialRoot, "*", SearchOption.AllDirectories).Length == 0) return false;
                if (!OfficialHasPack) return false;

                string bundled = BundledVersion;
                string local = GameService.LocalVersion ?? "";
                if (string.IsNullOrEmpty(bundled) || string.IsNullOrEmpty(local)) return false;
                return string.Equals(bundled, local, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 「還原為英文」是否可用：有 _hanhua_backup 備份、便攜包內置官方原版與遊戲版本對得上，
    /// 或遊戲 pack 目錄裡還留著漢化 .pak（可直接刪掉回落官方封包，不需要備份）。
    /// </summary>
    public static bool CanRestore(string rootDir)
    {
        if (RemainingHanhuaPaks(rootDir) > 0) return true;
        try
        {
            string backup = BackupDir(rootDir);
            if (Directory.Exists(backup) &&
                Directory.GetFiles(backup, "*", SearchOption.AllDirectories).Length > 0)
                return true;
        }
        catch { }
        return OfficialUsable;
    }

    /// <summary>便攜包該語言 pack 目錄下的 .pak 相對路徑（漢化獨有檔名，官方是 zpki/zpk）。</summary>
    private static List<string> BundledPaks(string flavor)
    {
        var list = new List<string>();
        string root = BundledDirFor(flavor);
        string pack = Path.Combine(root, "pack");
        if (!Directory.Exists(pack)) return list;
        foreach (var f in Directory.GetFiles(pack, "*.pak"))
            list.Add(Path.GetRelativePath(root, f));
        return list;
    }

    /// <summary>
    /// 遊戲 pack 目錄裡還留著幾個漢化 .pak（大小與 SHA256 都和便攜包那份一致才算）。
    /// 0 = 已回到官方封包（英文狀態）。
    /// 舊 pak 客戶端（pack 裡沒有官方 *.zpki 卷）一律回 0，避免誤刪造成缺檔。
    /// </summary>
    public static int RemainingHanhuaPaks(string rootDir)
    {
        try
        {
            string game = GameService.ResolveGameDir(rootDir);
            string pack = Path.Combine(game, "pack");
            if (!Directory.Exists(pack)) return 0;
            if (Directory.GetFiles(pack, "*.zpki").Length == 0) return 0;

            int n = 0;
            foreach (var fl in Flavors)
            {
                foreach (var rel in BundledPaks(fl))
                {
                    string dst = Path.Combine(game, rel);
                    string src = Path.Combine(BundledDirFor(fl), rel);
                    if (!File.Exists(dst) || !File.Exists(src)) continue;
                    if (new FileInfo(dst).Length != new FileInfo(src).Length) continue;
                    if (SameHash(src, dst)) n++;
                }
            }
            return n;
        }
        catch { return 0; }
    }

    /// <summary>刪掉遊戲 pack 目錄裡內容與便攜包一致的漢化 .pak，回傳刪除數。</summary>
    private static int RemoveHanhuaPaks(string game, string rootDir)
    {
        string pack = Path.Combine(game, "pack");
        if (!Directory.Exists(pack)) return 0;
        if (Directory.GetFiles(pack, "*.zpki").Length == 0) return 0;   // 舊 pak 客戶端：不動

        int removed = 0;
        foreach (var fl in Flavors)
        {
            foreach (var rel in BundledPaks(fl))
            {
                string dst = Path.Combine(game, rel);
                string src = Path.Combine(BundledDirFor(fl), rel);
                if (!File.Exists(dst) || !File.Exists(src)) continue;
                if (new FileInfo(dst).Length != new FileInfo(src).Length) continue;
                if (!SameHash(src, dst)) continue;    // 不是這份漢化 → 不刪
                try { File.Delete(dst); removed++; } catch { }
            }
        }
        return removed;
    }

    /// <summary>內置漢化標記的遊戲版本（hanhua\hanhua.version），沒有就回空字串。</summary>
    public static string BundledVersion
    {
        get
        {
            try
            {
                string p = Path.Combine(BundledRoot, "hanhua.version");
                return File.Exists(p) ? File.ReadAllText(p).Trim() : "";
            }
            catch
            {
                return "";
            }
        }
    }

    /// <summary>
    /// 該語言的內置漢化是否完整。pack 目錄改為「可選」：
    /// 1.6.45 起的對外分發包只帶 localize 實體檔 + ConfigOptions.xml，不重封 pack；
    /// 有 pack 時照舊走 ZPK2 + exe 驗簽補丁流程，沒有 pack 就只覆蓋 localize。
    /// </summary>
    private static bool IsFlavorComplete(string flavor)
    {
        string d = BundledDirFor(flavor);
        return Directory.Exists(Path.Combine(d, "localize"))
            && File.Exists(Path.Combine(d, "ConfigOptions.xml"));
    }

    /// <summary>
    /// 這份漢化是否用 ZPK2 封裝（pack 目錄含 .zpki / .zpk）。
    /// ZPK2 索引帶 ECDSA 簽章，內容一改就驗不過，套用時必須連同 exe 驗簽補丁一起處理；
    /// 舊的 .pak 格式沒有這層簽章，不需要動 exe。
    /// </summary>
    public static bool BundleUsesZpk2(string flavor)
    {
        string pack = Path.Combine(BundledDirFor(flavor), "pack");
        if (!Directory.Exists(pack)) return false;
        foreach (var f in Directory.GetFiles(pack))
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext == ".zpki" || ext == ".zpk") return true;
        }
        return false;
    }

    /// <summary>套用這份漢化時是否需要同步打 exe 驗簽補丁。</summary>
    public static bool NeedsExePatch(string flavor) => BundleUsesZpk2(flavor);

    /// <summary>該 exe 目前是否已是繞過版（75 1D 已改成 EB 1D）。</summary>
    private static bool IsExeBypassed(string gameDir, string name)
    {
        string path = Path.Combine(gameDir, name);
        if (!File.Exists(path)) return false;
        var off = SignCheckOffsetFor(path);
        if (off is null) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < off.Value + 2) return false;
            fs.Seek(off.Value, SeekOrigin.Begin);
            var b = new byte[2];
            return fs.Read(b, 0, 2) == 2 && b[0] == SignCheckBypass[0] && b[1] == SignCheckBypass[1];
        }
        catch { return false; }
    }

    /// <summary>
    /// 目前客戶端實際會啟動的那個 exe：依原版啟動器 userPrefs.json 的 clientArch（x32/x64）。
    /// 讀不到架構時以 x64 為預設；該架構的檔案不存在才退回另一個。
    /// 只補「真正會被跑起來」的 exe，避免另一架構的偏移不同而被誤判成 unsupported。
    /// </summary>
    private static string[] ActiveExeNames(string gameDir)
    {
        string arch = (GameService.ReadLauncherArch() ?? "").Trim().ToLowerInvariant();
        string preferred = arch == "x32" ? "DBOZeroX32.exe" : "DBOZeroX64.exe";
        if (File.Exists(Path.Combine(gameDir, preferred))) return new[] { preferred };
        foreach (var n in GameExeNames)
            if (File.Exists(Path.Combine(gameDir, n))) return new[] { n };
        return Array.Empty<string>();
    }

    /// <summary>
    /// 單一 exe 打補丁。回傳 patched / already / missing / unsupported。
    /// 原檔先複製到 _hanhua_backup（只留第一次備份）。
    /// </summary>
    private static string PatchOneExe(string gameDir, string name)
    {
        string path = Path.Combine(gameDir, name);
        if (!File.Exists(path)) return "missing";

        var off = SignCheckOffsetFor(path);
        if (off is null) return "unsupported";

        byte[] head = new byte[2];
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < off.Value + 2) return "unsupported";
            fs.Seek(off.Value, SeekOrigin.Begin);
            if (fs.Read(head, 0, 2) != 2) return "unsupported";
        }
        catch { return "unsupported"; }

        if (head[0] == SignCheckBypass[0] && head[1] == SignCheckBypass[1]) return "already";
        if (head[0] != SignCheckOriginal[0] || head[1] != SignCheckOriginal[1]) return "unsupported";

        try
        {
            string bak = Path.Combine(gameDir, "_hanhua_backup", name);
            string? bdir = Path.GetDirectoryName(bak);
            if (!string.IsNullOrEmpty(bdir)) Directory.CreateDirectory(bdir);
            if (!File.Exists(bak)) File.Copy(path, bak, false);

            // 保留原 mtime：改兩個位元組不代表檔案被換掉，
            // 若 mtime 變新，首頁「本地版本 vs version.txt」的過期判斷會誤標星號。
            DateTime mtime = File.GetLastWriteTimeUtc(path);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Seek(off.Value, SeekOrigin.Begin);
                fs.Write(SignCheckBypass, 0, 2);
                fs.Flush(true);
            }
            try { File.SetLastWriteTimeUtc(path, mtime); } catch { }
            return "patched";
        }
        catch { return "unsupported"; }
    }

    /// <summary>便攜包裡實際可用的語言（簡繁可能只放了一份）。</summary>
    public static List<string> AvailableFlavors()
    {
        var list = new List<string>();
        foreach (var f in Flavors)
            if (IsFlavorComplete(f)) list.Add(f);
        return list;
    }

    /// <summary>要覆蓋的相對路徑清單（該語言資料夾下的內容）。</summary>
    private static List<string> RelativeFiles(string flavor)
    {
        var list = new List<string>();
        string root = BundledDirFor(flavor);
        if (!Directory.Exists(root)) return list;
        foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            list.Add(Path.GetRelativePath(root, f));
        return list;
    }

    private static string GamePath(string rootDir, string rel) =>
        Path.Combine(GameService.ResolveGameDir(rootDir), rel);

    public static string BackupDir(string rootDir) =>
        Path.Combine(GameService.ResolveGameDir(rootDir), "_hanhua_backup");

    /// <summary>
    /// 這個語言是否已套用：該語言每個檔在遊戲目錄都存在、大小一致、內容雜湊一致，
    /// 而且 ConfigOptions.xml 的 localize 指向 Taiwan。
    /// 大小先做快速否決；大小相同再算 SHA256（有些 pak 索引換了內容但大小不變）。
    /// </summary>
    public static bool IsApplied(string rootDir, string flavor)
    {
        if (!IsFlavorComplete(flavor)) return false;

        foreach (var rel in RelativeFiles(flavor))
        {
            var target = new FileInfo(GamePath(rootDir, rel));
            var bundled = new FileInfo(Path.Combine(BundledDirFor(flavor), rel));
            if (!target.Exists || target.Length != bundled.Length) return false;
            if (!SameHash(bundled.FullName, target.FullName)) return false;
        }

        try
        {
            string cfg = GamePath(rootDir, "ConfigOptions.xml");
            if (!File.Exists(cfg)) return false;
            if (!File.ReadAllText(cfg).Contains("folder=\"Taiwan\"", StringComparison.OrdinalIgnoreCase)) return false;

            // ZPK2 內容套了但 exe 沒打驗簽補丁 → 啟動會閃退，不能算「已套用」
            if (BundleUsesZpk2(flavor))
            {
                string game = GameService.ResolveGameDir(rootDir);
                var actives = ActiveExeNames(game);
                if (actives.Length == 0) return false;
                foreach (var n in actives)
                    if (!IsExeBypassed(game, n)) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>兩個檔內容是否完全相同（先比長度，再比 SHA256）。</summary>
    private static bool SameContent(string a, string b)
    {
        try
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            return SameHash(a, b);
        }
        catch { return false; }
    }

    private static bool SameHash(string a, string b)
    {
        try
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var fa = File.OpenRead(a);
            byte[] ha = sha.ComputeHash(fa);
            using var fb = File.OpenRead(b);
            byte[] hb = sha.ComputeHash(fb);
            return ha.AsSpan().SequenceEqual(hb);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>目前遊戲套用的是哪個語言（比對不到回空字串）。</summary>
    public static string AppliedFlavor(string rootDir)
    {
        foreach (var f in Flavors)
            if (IsApplied(rootDir, f)) return f;
        return "";
    }

    /// <summary>
    /// 套用某語言漢化：按相對路徑逐檔覆蓋（pack、localize\Taiwan、ConfigOptions.xml），
    /// 原檔先備份到 &lt;遊戲目錄&gt;\_hanhua_backup。回傳 Done；該語言不完整回 NoBundle。
    /// </summary>
    public static string Apply(string rootDir, string flavor)
    {
        if (!IsFlavorComplete(flavor)) return "NoBundle";

        string game = GameService.ResolveGameDir(rootDir);
        string backup = BackupDir(rootDir);
        string root = BundledDirFor(flavor);

        // ZPK2 漢化：先確保 exe 是驗簽繞過版，補不了就中止（避免套完一啟動就閃退）
        string exeState = "";
        if (BundleUsesZpk2(flavor))
        {
            var actives = ActiveExeNames(game);
            if (actives.Length == 0) return "ExeMissing";
            bool anyPatched = false;
            foreach (var n in actives)
            {
                string r = PatchOneExe(game, n);
                if (r == "missing") return "ExeMissing";
                if (r == "unsupported") return "ExeUnsupported";
                if (r == "patched") anyPatched = true;
            }
            exeState = anyPatched ? "patched" : "already";
        }

        foreach (var rel in RelativeFiles(flavor))
        {
            string src = Path.Combine(root, rel);
            string dst = Path.Combine(game, rel);

            string? dir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (File.Exists(dst))
            {
                // 目標檔與漢化包內容相同 = 套用前遊戲裡就是這份漢化（例如先手動放過），
                // 這種檔不能當「官方原版」備份，否則以後一還原就只把漢化再蓋回去。
                // 便攜包已有 official\ 內置官方原版時也不需要備份（還原直接以內置為準）。
                bool hasOfficial = File.Exists(Path.Combine(OfficialRoot, rel));
                if (!hasOfficial && !SameContent(src, dst))
                {
                    string bak = Path.Combine(backup, rel);
                    string? bdir = Path.GetDirectoryName(bak);
                    if (!string.IsNullOrEmpty(bdir)) Directory.CreateDirectory(bdir);
                    if (!File.Exists(bak)) File.Copy(dst, bak, false);
                }
            }

            File.Copy(src, dst, true);
        }
        return exeState == "patched" ? "DoneExePatched" : "Done";
    }

    private static bool IsGameExeRel(string rel) =>
        rel.Equals(GameExeNames[0], StringComparison.OrdinalIgnoreCase) ||
        rel.Equals(GameExeNames[1], StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 還原成官方原文（英文）：先從 &lt;遊戲目錄&gt;\_hanhua_backup 還原，
    /// 再用便攜包 official\ 內置的官方原版覆蓋（有內置檔時一律以內置為準，這樣即使備份被污染或缺檔也能真的回到英文）。
    /// exe 不整檔覆蓋（避免版本回退），只把驗簽分支 EB 1D 打回原版 75 1D。
    ///
    /// 重要：ZPK2 路線若拿不到官方 pack 分卷（備份缺 + 便攜包沒內置），還原後 pack 仍是漢化分卷，
    /// 驗簽一定不過；此時把 exe 打回原版只會造成一啟動就閃退，
    /// 所以維持寬鬆驗簽並回傳 DonePartial，提示改用「修復缺少下載補丁檔案」拉官方檔。
    /// pak 路線的漢化 pak 屬新增檔（官方是 zpki/zpk），還原時直接刪掉讓客戶端回落到官方封包；
    /// 這一步不依賴備份，所以即使從沒用本工具套過漢化，只要 pack 裡還有漢化 pak 也能還原。
    /// 刪完會再校驗一次 pack：漢化 pak 已清空才算成功（DonePakOnly）。
    ///
    /// 回傳 Done / DoneExeRestored / DonePakOnly / DonePartial / PakDeleteFailed / NoBackup / Busy / CopyFailed。
    /// </summary>
    public static string Restore(string rootDir)
    {
        string game = GameService.ResolveGameDir(rootDir);
        string backup = BackupDir(rootDir);
        string official = OfficialRoot;
        bool hasBackup = Directory.Exists(backup) &&
                         Directory.GetFiles(backup, "*", SearchOption.AllDirectories).Length > 0;
        bool hasOfficial = Directory.Exists(official) &&
                           Directory.GetFiles(official, "*", SearchOption.AllDirectories).Length > 0;
        int pakCount = RemainingHanhuaPaks(rootDir);
        if (!hasBackup && !hasOfficial && pakCount == 0) return "NoBackup";

        // 客戶端還開著時 pack 分卷被鎖住，copy 會中途失敗留下「半套」檔案——
        // 這種狀態下若再把 exe 打回原版就是必閃退，所以一律先要求關閉遊戲。
        if (GameClientRunning(game)) return "Busy";

        int restored = 0;
        var failed = new List<string>();

        if (hasBackup)
        {
            foreach (var f in Directory.GetFiles(backup, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(backup, f);
                if (IsGameExeRel(rel)) continue;   // exe 只按位元組還原
                if (TryCopyToGame(game, f, rel)) restored++; else failed.Add(rel);
            }
        }

        if (hasOfficial)
        {
            foreach (var f in Directory.GetFiles(official, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(official, f);
                if (IsGameExeRel(rel)) continue;
                if (TryCopyToGame(game, f, rel)) restored++; else failed.Add(rel);
            }
        }

        // pak 路線：漢化 .pak 是新增檔（官方是 zpki/zpk），不管有沒有備份都要清掉，
        // 否則客戶端仍會讀漢化 pak，還原後文本還是中文。
        int removed = RemoveHanhuaPaks(game, rootDir);

        if (restored == 0 && removed == 0) return failed.Count > 0 ? "CopyFailed" : "NoBackup";

        // 有內置官方 pack 分卷 → pack 一定是官方；否則退回用備份檢查
        bool officialPack = hasOfficial && OfficialHasPack;
        // 任何檔案（尤其 pack 分卷）沒複製成功，就代表遊戲目錄可能是半套狀態：
        // 這時絕不能把 exe 打回原版，否則一啟動就驗簽失敗閃退。
        if (failed.Count > 0) return "CopyFailed";
        if (officialPack && !VerifyPackApplied(game, Path.Combine(official, "pack")))
            return "CopyFailed";
        if (!officialPack)
        {
            // ZPK2 路線：缺這幾卷代表套用前放的就是漢化檔，不刪（刪了會缺分卷），
            // 只讓 exe 維持寬鬆驗簽。
            // （pak 路線的 .pak 已在上一步清掉，不會再卡在這裡。）
            string applied = AppliedFlavor(rootDir);
            var flavors = string.IsNullOrEmpty(applied) ? Flavors : new[] { applied };
            bool packNoBackup = false;
            foreach (var fl in flavors)
            {
                if (!BundleUsesZpk2(fl)) continue;
                foreach (var rel in RelativeFiles(fl))
                {
                    if (IsGameExeRel(rel)) continue;
                    if (File.Exists(Path.Combine(backup, rel))) continue;
                    if (rel.StartsWith("pack", StringComparison.OrdinalIgnoreCase))
                    {
                        packNoBackup = true;
                        break;
                    }
                }
                if (packNoBackup) break;
            }
            if (packNoBackup) return "DonePartial";
            if (Directory.Exists(Path.Combine(backup, "pack")) &&
                !VerifyPackApplied(game, Path.Combine(backup, "pack")))
                return "DonePartial";
        }

        // 沒有備份也沒有官方原檔：只清了 pak。刪完再校驗一次，
        // pack 裡已經沒有漢化 pak 才算真的回到官方文本。
        if (!hasBackup && !hasOfficial)
        {
            if (RemainingHanhuaPaks(rootDir) > 0) return "PakDeleteFailed";
            return "DonePakOnly";
        }

        bool exeRestored = RestoreExeBytes(game);
        return exeRestored ? "DoneExeRestored" : "Done";
    }

    /// <summary>客戶端是否正在執行（pack 分卷被鎖住時 copy 會失敗）。</summary>
    /// <summary>
    /// 只算「所選遊戲目錄裡的」客戶端在執行才算占用。
    /// 同一台機器常有兩三個客戶端資料夾（例如 DBO Zero 2.0 與 DBO Zero 2.0 英文版），
    /// 另一個資料夾在跑跟本次還原毫無關係，不能因此攔下操作。
    /// </summary>
    private static bool GameClientRunning(string game)
    {
        foreach (var n in new[] { "DBOZeroX64", "DBOZeroX32" })
        {
            Process[] ps;
            try { ps = Process.GetProcessesByName(n); }
            catch { continue; }

            foreach (var p in ps)
            {
                try
                {
                    string? path = p.MainModule?.FileName;
                    if (path == null) return true;          // 讀不到路徑 → 保守視為占用
                    if (IsUnderDir(path, game)) return true;
                }
                catch { return true; }                      // 權限不足讀不到 → 保守視為占用
                finally { p.Dispose(); }
            }
        }
        return false;
    }

    private static bool IsUnderDir(string filePath, string dir)
    {
        try
        {
            string d = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string f = Path.GetFullPath(filePath);
            return f.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool TryCopyToGame(string game, string srcFile, string rel)
    {
        try { CopyToGame(game, srcFile, rel); return true; }
        catch { return false; }
    }

    /// <summary>比對來源 pack 目錄裡每個檔是否真的已落到遊戲目錄（大小一致），確認不是半套狀態。</summary>
    private static bool VerifyPackApplied(string game, string srcPackDir)
    {
        try
        {
            foreach (var f in Directory.GetFiles(srcPackDir, "*", SearchOption.AllDirectories))
            {
                var src = new FileInfo(f);
                string rel = Path.GetRelativePath(srcPackDir, f);
                var dst = new FileInfo(Path.Combine(game, "pack", rel));
                if (!dst.Exists || dst.Length != src.Length) return false;
            }
            return true;
        }
        catch { return false; }
    }

    private static void CopyToGame(string game, string srcFile, string rel)
    {
        string dst = Path.Combine(game, rel);
        string? dir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.Copy(srcFile, dst, true);
    }

    /// <summary>把 exe 的驗簽分支從 EB 1D 打回原版 75 1D（只改這兩位元組，不動整檔）。</summary>
    private static bool RestoreExeBytes(string game)
    {
        bool any = false;
        foreach (var n in ActiveExeNames(game))
        {
            string path = Path.Combine(game, n);
            if (!File.Exists(path)) continue;
            if (!IsExeBypassed(game, n)) continue;
            var off = SignCheckOffsetFor(path);
            if (off is null) continue;
            try
            {
                DateTime mtime = File.GetLastWriteTimeUtc(path);
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    fs.Seek(off.Value, SeekOrigin.Begin);
                    fs.Write(SignCheckOriginal, 0, 2);
                    fs.Flush(true);
                }
                try { File.SetLastWriteTimeUtc(path, mtime); } catch { }
                any = true;
            }
            catch { }
        }
        return any;
    }
}

