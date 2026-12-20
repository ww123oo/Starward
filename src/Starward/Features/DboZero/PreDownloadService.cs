using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>
/// 第九階段：預下載補丁。
///
/// 設計原則：不重造下載層。實際下載完全走 GameUpdateService.DownloadPatchesOnlyAsync
/// （第九階段已整合進 GameUpdateService），
/// 它與正式更新 ApplyPatchesAsync 共用同一條下載管線：
///   - 同一個暫存目錄 GameUpdateService.TempRootFor(gameDir)，檔名 patch_{version}.zip；
///   - 同一套可續傳／分段並行／鏡像競速（DownloadRace）／低速換線；
///   - 因此 stage8 在下載層做的限速（DownloadSingleAsync / DownloadSegmentAsync 讀取迴圈節流）
///     會自動套用到預下載，本檔不另外節流，避免雙重限速或分段路徑漏限。
///
/// 預下載只下載 + 校驗（SHA256，有 checksum 時），不解壓、不合併、不寫 version.txt、不重套漢化。
/// 正式更新時 ApplyPatchesAsync 會在下載階段認出已完整且校驗通過的 patch_*.zip 直接跳過下載，
/// 套用階段照舊再校驗一次才解壓（雙保險，見 patch 說明 Hunk 3/4）。
///
/// 狀態檔 predownload_state.json 放在同一個暫存目錄，記錄每個補丁的 version/checksum/長度/mtime，
/// 讓程式重啟後 Inspect() 不必重算 SHA256 就能判斷「已預下載完成」；
/// 檔案長度或 mtime 對不上（被動過、被清掉）就降級為 Partial，正式更新時會續傳/重下，不會拿壞檔套用。
/// 暫存仍受既有規則管理：超過 7 天未動的 patch_* 會被 CleanupStalePatches 回收，
/// 正式更新成功後 CleanupTempAfterUpdate 會整包清掉（含本狀態檔，見 Clear 的 glob 說明）。
/// </summary>
public static class PreDownloadService
{
    public enum State
    {
        /// <summary>沒有待預下載的補丁（已最新或尚未檢查）。</summary>
        Idle,
        /// <summary>預下載進行中（含校驗階段）。</summary>
        Downloading,
        /// <summary>全部補丁已下載並校驗通過，正式更新可直接套用。</summary>
        Ready,
        /// <summary>暫存裡有部分進度（中斷/取消/狀態檔對不上），可續傳。</summary>
        Partial,
        /// <summary>上次預下載失敗（部分進度保留，下次續傳）。</summary>
        Failed,
        /// <summary>上次預下載被取消（部分進度保留，下次續傳）。</summary>
        Cancelled,
    }

    public sealed class Status
    {
        public State State { get; set; } = State.Idle;
        /// <summary>目標版本（補丁清單最後一個版本）；無補丁時為空字串。</summary>
        public string TargetVersion { get; set; } = "";
        public int PatchCount { get; set; }
        /// <summary>已下載位元組（下載中為整體進度；Inspect 時為暫存檔實際大小合計）。</summary>
        public long BytesDone { get; set; }
        /// <summary>預估總位元組（索引 size 字串換算，未知為 0；僅供進度條參考）。</summary>
        public long BytesTotal { get; set; }
        /// <summary>附加訊息（失敗原因、校驗中等）。</summary>
        public string Detail { get; set; } = "";

        public double Percent => BytesTotal > 0
            ? Math.Min(100.0, BytesDone * 100.0 / BytesTotal)
            : (State == State.Ready ? 100.0 : 0.0);
    }

    /// <summary>狀態變化事件（可能在背景執行緒觸發，訂閱方需自行切回 UI 執行緒，與 GameUpdateService.ProgressChanged 相同約定）。</summary>
    public static event Action<Status>? StatusChanged;

    private static readonly object Gate = new();
    private static Task<bool>? _runTask;
    private static bool _cancelRequested;
    private static Status _current = new();

    // 自動預下載節流：同一目標版本失敗後 30 分鐘內不自動重試，避免 RefreshAsync 被頻繁觸發時反覆打伺服器。
    // 手動按「預下載」不受此限。
    private static string _lastAutoTarget = "";
    private static DateTime _lastAutoAttemptUtc = DateTime.MinValue;
    private static readonly TimeSpan AutoRetryCooldown = TimeSpan.FromMinutes(30);

    public static bool IsRunning
    {
        get { lock (Gate) return _runTask is { IsCompleted: false }; }
    }

    public static Status Current
    {
        get { lock (Gate) return Clone(_current); }
    }

    private static Status Clone(Status s) => new()
    {
        State = s.State,
        TargetVersion = s.TargetVersion,
        PatchCount = s.PatchCount,
        BytesDone = s.BytesDone,
        BytesTotal = s.BytesTotal,
        Detail = s.Detail,
    };

    private static void Publish(Status s)
    {
        lock (Gate) _current = Clone(s);
        try { StatusChanged?.Invoke(Clone(s)); } catch { /* 訂閱方例外不影響下載 */ }
    }

    // ===== 狀態檔 =====

    // public 是為了 System.Text.Json 反序列化（private nested 型別 STJ 無法建立實例）
    public sealed class StateFile
    {
        [JsonPropertyName("targetVersion")] public string TargetVersion { get; set; } = "";
        [JsonPropertyName("localVersionAtDownload")] public string LocalVersionAtDownload { get; set; } = "";
        [JsonPropertyName("completedUtc")] public string CompletedUtc { get; set; } = "";
        [JsonPropertyName("patches")] public List<StatePatch> Patches { get; set; } = new();
    }

    public sealed class StatePatch
    {
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("checksum")] public string Checksum { get; set; } = "";
        [JsonPropertyName("length")] public long Length { get; set; }
        [JsonPropertyName("lastWriteUtcTicks")] public long LastWriteUtcTicks { get; set; }
    }

    private const string StateFileName = "predownload_state.json";

    private static string TempRootOf(string rootDir)
        => GameUpdateService.TempRootFor(GameService.ResolveGameDir(rootDir));

    private static string ZipPathOf(string tmpRoot, GamePatchInfo p)
    {
        if (!GameUpdateService.IsValidVersion(p.Version))
            throw new InvalidDataException("refusing patch with invalid version string: " + (p.Version ?? "<null>"));
        return Path.Combine(tmpRoot, $"patch_{p.Version}.zip");
    }

    private static StateFile? LoadState(string tmpRoot)
    {
        try
        {
            string path = Path.Combine(tmpRoot, StateFileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<StateFile>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    private static void SaveState(string tmpRoot, List<GamePatchInfo> patches)
    {
        try
        {
            Directory.CreateDirectory(tmpRoot);
            var sf = new StateFile
            {
                TargetVersion = patches.Count > 0 ? patches[^1].Version : "",
                LocalVersionAtDownload = GameService.LocalVersion,
                CompletedUtc = DateTime.UtcNow.ToString("o"),
            };
            foreach (var p in patches)
            {
                var fi = new FileInfo(ZipPathOf(tmpRoot, p));
                sf.Patches.Add(new StatePatch
                {
                    Version = p.Version,
                    Checksum = p.Checksum ?? "",
                    Length = fi.Exists ? fi.Length : 0,
                    LastWriteUtcTicks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0,
                });
            }
            File.WriteAllText(
                Path.Combine(tmpRoot, StateFileName),
                JsonSerializer.Serialize(sf, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 狀態檔寫失敗只影響重啟後的 Ready 判斷，不影響已下載的補丁本身 */ }
    }

    // ===== 檢查（不連網、不算 hash） =====

    /// <summary>
    /// 依暫存目錄現況判斷預下載狀態（程式啟動/檢查更新後給 UI 顯示用）。
    /// Ready 的條件：每個補丁的 patch_*.zip 都存在、非空，且狀態檔記錄的
    /// version/checksum/長度/mtime 與現況完全一致（代表下載完成當下已校驗通過且之後沒被動過）。
    /// 只要有任何進度痕跡（zip 或 .partN）但未達 Ready，一律 Partial。
    /// </summary>
    public static Status Inspect(List<GamePatchInfo> patches, string rootDir)
    {
        if (IsRunning) return Current;
        return InspectCore(patches, rootDir);
    }

    private static Status InspectCore(List<GamePatchInfo> patches, string rootDir)
    {
        if (patches == null || patches.Count == 0)
            return new Status { State = State.Idle };

        string tmpRoot = TempRootOf(rootDir);
        long total = EstimatedTotal(patches);
        long done = 0;
        bool anyProgress = false;
        bool allPresent = true;

        foreach (var p in patches)
        {
            long onDisk = OnDiskBytes(tmpRoot, p);
            done += Math.Min(onDisk, EstimatedBytes(p) > 0 ? EstimatedBytes(p) : onDisk);
            if (onDisk > 0) anyProgress = true;
            string zip = ZipPathOf(tmpRoot, p);
            if (!File.Exists(zip) || new FileInfo(zip).Length == 0)
                allPresent = false;
        }

        var status = new Status
        {
            TargetVersion = patches[^1].Version,
            PatchCount = patches.Count,
            BytesDone = done,
            BytesTotal = total,
        };

        if (allPresent && StateMatches(tmpRoot, patches))
        {
            status.State = State.Ready;
            status.BytesDone = total > 0 ? total : done;
            status.Detail = DboStrings.Get(DboStrings.Keys.PreDownloadReadyDetail);
        }
        else if (anyProgress)
        {
            status.State = State.Partial;
            status.Detail = DboStrings.Get(DboStrings.Keys.PreDownloadPartialDetail);
        }
        else
        {
            status.State = State.Idle;
        }
        return status;
    }

    /// <summary>便利重載：直接吃更新索引（本地版本以 GameService.LocalVersion 為準）。</summary>
    public static Status Inspect(GameUpdatesIndex? index, string rootDir)
    {
        if (index == null) return new Status { State = State.Idle };
        return Inspect(UpdateService.PatchesAfter(index, GameService.LocalVersion), rootDir);
    }

    private static bool StateMatches(string tmpRoot, List<GamePatchInfo> patches)
    {
        var sf = LoadState(tmpRoot);
        if (sf == null || sf.Patches.Count != patches.Count) return false;
        for (int i = 0; i < patches.Count; i++)
        {
            var rec = sf.Patches[i];
            var p = patches[i];
            if (!string.Equals(rec.Version, p.Version, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(rec.Checksum ?? "", p.Checksum ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            var fi = new FileInfo(ZipPathOf(tmpRoot, p));
            if (!fi.Exists || fi.Length != rec.Length || fi.Length == 0) return false;
            if (fi.LastWriteTimeUtc.Ticks != rec.LastWriteUtcTicks) return false;
        }
        return true;
    }

    private static long EstimatedBytes(GamePatchInfo p)
        => (long)Math.Round(UpdateService.ParseSizeMb(p.Size) * 1024.0 * 1024.0);

    private static long EstimatedTotal(List<GamePatchInfo> patches)
        => patches.Sum(EstimatedBytes);

    /// <summary>某補丁在暫存裡的實際位元組：整檔 zip 優先，否則加總分段殘檔 .partN（與 GameUpdateService 命名一致）。</summary>
    private static long OnDiskBytes(string tmpRoot, GamePatchInfo p)
    {
        try
        {
            string zip = ZipPathOf(tmpRoot, p);
            if (File.Exists(zip)) return new FileInfo(zip).Length;
            if (!Directory.Exists(tmpRoot)) return 0;
            long sum = 0;
            foreach (var part in Directory.GetFiles(tmpRoot, Path.GetFileName(zip) + ".part*"))
            {
                try { sum += new FileInfo(part).Length; } catch { }
            }
            return sum;
        }
        catch { return 0; }
    }

    // ===== 啟動 / 取消 =====

    /// <summary>
    /// 開始預下載（手動）。已在跑時回傳同一個進行中任務，不重複啟動。
    /// 正式更新/修復進行中（GameUpdateService.IsRunning 且不是本服務）時直接回 false，
    /// 避免兩個流程搶同一個 patch 檔（下載層另有 PatchLocked 保護，這裡先擋在門口）。
    /// 回傳 true = 全部下載並校驗完成（Ready）；false = 失敗/取消（部分進度保留可續傳）。
    /// </summary>
    public static Task<bool> StartAsync(List<GamePatchInfo> patches, string rootDir)
    {
        lock (Gate)
        {
            if (_runTask is { IsCompleted: false })
                return _runTask;
            _cancelRequested = false;
            _runTask = RunAsync(new List<GamePatchInfo>(patches), rootDir);
            return _runTask;
        }
    }

    /// <summary>
    /// 自動預下載入口（檢查更新完成後呼叫）：設定開關開、已選遊戲目錄、有新補丁、
    /// 尚未 Ready、沒有其他更新在跑、且未在失敗冷卻期內，才啟動。回傳是否已啟動。
    /// 遊戲執行中也允許（只寫暫存目錄，不碰遊戲檔案）——這正是預下載的用途。
    /// </summary>
    public static bool MaybeStartAuto(GameUpdatesIndex? index)
    {
        try
        {
            if (!AppSettings.Current.AutoPreDownload) return false;
            if (index == null || !GameService.IsInstalled) return false;
            if (IsRunning || GameUpdateService.IsRunning) return false;

            var patches = UpdateService.PatchesAfter(index, GameService.LocalVersion);
            if (patches.Count == 0) return false;
            if (Inspect(patches, GameService.RootDir).State == State.Ready) return false;

            string target = patches[^1].Version;
            lock (Gate)
            {
                if (target == _lastAutoTarget
                    && DateTime.UtcNow - _lastAutoAttemptUtc < AutoRetryCooldown
                    && Current.State is State.Failed or State.Cancelled)
                    return false;
                _lastAutoTarget = target;
                _lastAutoAttemptUtc = DateTime.UtcNow;
            }

            _ = StartAsync(patches, GameService.RootDir);
            return true;
        }
        catch { return false; }
    }

    /// <summary>取消預下載（部分進度保留，下次續傳）。只取消本服務啟動的下載，不誤殺正式更新。</summary>
    public static void Cancel()
    {
        lock (Gate)
        {
            if (_runTask is not { IsCompleted: false }) return;
            _cancelRequested = true;
        }
        GameUpdateService.Cancel();
    }

    /// <summary>等預下載完全停下（正式更新開始前呼叫：先 Cancel 再等這個，確保 patch 檔不被佔用）。</summary>
    public static async Task WaitForIdleAsync()
    {
        Task<bool>? task;
        lock (Gate) task = _runTask;
        if (task == null) return;
        try { await task.ConfigureAwait(false); } catch { }
    }

    /// <summary>
    /// 清除預下載暫存（patch_*.zip 與分段殘檔、狀態檔）。進行中時回 false 不清。
    /// 注意：這會連同「正式更新取消後保留的續傳進度」一起清掉，兩者本來就共用同一暫存目錄。
    /// </summary>
    public static bool Clear(string rootDir)
    {
        if (IsRunning || GameUpdateService.IsRunning) return false;
        try
        {
            string tmpRoot = TempRootOf(rootDir);
            if (Directory.Exists(tmpRoot))
            {
                foreach (var f in Directory.GetFiles(tmpRoot, "patch_*"))
                {
                    try { File.Delete(f); } catch { }
                }
                try { File.Delete(Path.Combine(tmpRoot, StateFileName)); } catch { }
            }
            Publish(new Status { State = State.Idle, Detail = DboStrings.Get(DboStrings.Keys.PreDownloadCleared) });
            return true;
        }
        catch { return false; }
    }

    private static async Task<bool> RunAsync(List<GamePatchInfo> patches, string rootDir)
    {
        string target = patches.Count > 0 ? patches[^1].Version : "";
        long total = EstimatedTotal(patches);
        var status = new Status
        {
            State = State.Downloading,
            TargetVersion = target,
            PatchCount = patches.Count,
            BytesTotal = total,
            Detail = DboStrings.Get(DboStrings.Keys.PreDownloadInProgress),
        };

        if (patches.Count == 0)
        {
            Publish(new Status { State = State.Idle, Detail = DboStrings.Get(DboStrings.Keys.PreDownloadNotNeeded) });
            return true;
        }
        if (GameUpdateService.IsRunning)
        {
            status.State = State.Failed;
            status.Detail = DboStrings.Get(DboStrings.Keys.PreDownloadBusy);
            Publish(status);
            return false;
        }
        // 已經 Ready 就不重跑（例如自動預下載與手動點擊撞在一起）
        var existing = InspectCore(patches, rootDir);
        if (existing.State == State.Ready)
        {
            Publish(existing);
            return true;
        }

        Publish(status);
        string lastDetail = "";
        void Handler(GameUpdateService.ProgressInfo pi)
        {
            switch (pi.Phase)
            {
                case GameUpdateService.Phase.Downloading:
                    status.BytesDone = pi.OverallTotal > 0 ? pi.OverallDone : status.BytesDone;
                    if (pi.OverallTotal > 0) status.BytesTotal = pi.OverallTotal;
                    status.Detail = DboStrings.Format(DboStrings.Keys.PreDownloadProgressFormat, pi.Current, pi.Total, pi.CurrentVersion);
                    Publish(status);
                    break;
                case GameUpdateService.Phase.Validating:
                    status.Detail = DboStrings.Format(DboStrings.Keys.ValidatingFormat, pi.CurrentVersion);
                    Publish(status);
                    break;
                case GameUpdateService.Phase.Failed:
                case GameUpdateService.Phase.Cancelled:
                    lastDetail = pi.Detail ?? "";
                    break;
            }
        }

        GameUpdateService.ProgressChanged += Handler;
        bool ok;
        try
        {
            // 下載 + 校驗都在 GameUpdateService 裡（與正式更新共用管線與 stage8 限速）；
            // 這裡不解壓、不寫 version.txt，套用留給正式更新。
            ok = await GameUpdateService.DownloadPatchesOnlyAsync(patches, rootDir).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ok = false;
            lastDetail = ex.Message;
        }
        finally
        {
            GameUpdateService.ProgressChanged -= Handler;
        }

        if (ok)
        {
            SaveState(TempRootOf(rootDir), patches);
            status.State = State.Ready;
            status.BytesDone = status.BytesTotal > 0 ? status.BytesTotal : EstimatedTotal(patches);
            status.Detail = DboStrings.Get(DboStrings.Keys.PreDownloadReadyDetail);
            Publish(status);
            return true;
        }

        bool cancelled;
        lock (Gate) cancelled = _cancelRequested;
        status.State = cancelled ? State.Cancelled : State.Failed;
        status.Detail = cancelled
            ? DboStrings.Get(DboStrings.Keys.PreDownloadCancelledDetail)
            : (string.IsNullOrWhiteSpace(lastDetail) ? DboStrings.Get(DboStrings.Keys.PreDownloadFailedDetail) : DboStrings.Format(DboStrings.Keys.PreDownloadFailedFormat, lastDetail));
        Publish(status);
        return false;
    }
}
