// DBOZero 更新邏輯（第一階段改造）
// 來源：ww123oo/DBOZero-Updater（GitHub main a1f71cd）的 Placeholder 假資料流程，
// 原樣搬進 Starward 本體。版本檢查／完整包／差分／hash 修復目前都是假資料，
// 介面（IVersionChecker / IUpdateEngine）預留接真實 manifest/API，不要在這裡發明協定。
// 注意：使用者本地更新器有更新版未推，套用前請比對本地邏輯是否已改。

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Starward.Features.DboZero;

/// <summary>遠端版本資訊（假資料流程與未來真實 manifest 共用）。</summary>
public sealed class DboVersionInfo
{
    public required string Version { get; init; }
    public string? ReleaseNotes { get; init; }
    public bool ForceFullUpdate { get; init; }
    public long? FullPackageSize { get; init; }
    public long? DiffPackageSize { get; init; }
    public string? DiffPackageUrl { get; init; }
}

public enum DboUpdateStage
{
    Checking,
    Downloading,
    Applying,
    Repairing,
    Done,
}

public sealed class DboUpdateProgress
{
    public DboUpdateStage Stage { get; init; }
    public double Percent { get; init; }
    public string? Message { get; init; }
    public string? CurrentFile { get; init; }
}

/// <summary>修復用的檔案清單項目（未來由真實 manifest 提供）。</summary>
public sealed class DboManifestEntry
{
    public required string RelativePath { get; init; }
    public long Size { get; init; }
    public string? Sha256 { get; init; }
}

public interface IDboVersionChecker
{
    Task<DboVersionInfo> CheckAsync(string localVersion);
}

public interface IDboUpdateEngine
{
    Task UpdateFullAsync(string gameDir, DboVersionInfo info, IProgress<DboUpdateProgress> progress);
    Task UpdateDiffAsync(string gameDir, DboVersionInfo info, IProgress<DboUpdateProgress> progress);
    Task RepairAsync(string gameDir, IReadOnlyList<DboManifestEntry> manifest, IProgress<DboUpdateProgress> progress);
}

/// <summary>
/// 假資料版本檢查：本地版本不是 4.2.0 就提示有新版（與 DBOZero-Updater 原行為一致）。
/// 接真實 API 時換掉這個實作即可，UI 不用改。
/// </summary>
public sealed class PlaceholderVersionChecker : IDboVersionChecker
{
    public const string LatestVersion = "4.2.0";

    public async Task<DboVersionInfo> CheckAsync(string localVersion)
    {
        await Task.Delay(600);
        return new DboVersionInfo
        {
            Version = LatestVersion,
            ReleaseNotes = "（假資料）尚未接真實更新伺服器。",
            ForceFullUpdate = false,
            FullPackageSize = 2_400_000_000,
            DiffPackageSize = 180_000_000,
            DiffPackageUrl = "placeholder://diff",
        };
    }
}

/// <summary>
/// 假資料更新引擎：只跑進度條，不動任何遊戲檔案。
/// 接真實下載／解壓／hash 驗證時換掉這個實作即可。
/// </summary>
public sealed class PlaceholderUpdateEngine : IDboUpdateEngine
{
    public Task UpdateFullAsync(string gameDir, DboVersionInfo info, IProgress<DboUpdateProgress> progress)
        => RunFakeAsync(DboUpdateStage.Downloading, "完整包", progress);

    public Task UpdateDiffAsync(string gameDir, DboVersionInfo info, IProgress<DboUpdateProgress> progress)
        => RunFakeAsync(DboUpdateStage.Downloading, "差分包", progress);

    public Task RepairAsync(string gameDir, IReadOnlyList<DboManifestEntry> manifest, IProgress<DboUpdateProgress> progress)
        => RunFakeAsync(DboUpdateStage.Repairing, "修復", progress);

    public static IReadOnlyList<DboManifestEntry> CreateDemoManifest() =>
    [
        new() { RelativePath = "DBOZeroX64.exe", Size = 17_000_000 },
        new() { RelativePath = "version.txt", Size = 16 },
    ];

    private static async Task RunFakeAsync(DboUpdateStage stage, string label, IProgress<DboUpdateProgress> progress)
    {
        for (int i = 0; i <= 20; i++)
        {
            progress.Report(new DboUpdateProgress
            {
                Stage = stage,
                Percent = i * 5,
                Message = $"{label}（假資料流程）… {i * 5}%",
                CurrentFile = i % 2 == 0 ? "DBOZeroX64.exe" : "pack/data.pak",
            });
            await Task.Delay(120);
        }
        progress.Report(new DboUpdateProgress { Stage = DboUpdateStage.Done, Percent = 100, Message = "完成（假資料流程）。" });
    }
}

/// <summary>
/// 遊戲目錄與背景圖的記住／驗證。設定存在 %LocalAppData%\DBOZeroUpdater\，
/// 不跟 Starward 原本的 UserDataFolder 混在一起，方便第二階段整包搬走。
/// </summary>
public sealed class DboPathService
{
    private static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DBOZeroUpdater");

    public string BackgroundDirectory => Path.Combine(SettingsDirectory, "background");

    private static string LastGameDirFile => Path.Combine(SettingsDirectory, "last_game_dir.txt");
    private static string BackgroundPathFile => Path.Combine(SettingsDirectory, "background_path.txt");

    public string? GetLastGameDir() => ReadText(LastGameDirFile);
    public void SetLastGameDir(string path) => WriteText(LastGameDirFile, path);

    public string? GetBackgroundPath() => ReadText(BackgroundPathFile);
    public void SetBackgroundPath(string path) => WriteText(BackgroundPathFile, path);

    /// <summary>目錄裡有 version.txt、pack 資料夾或主程式任一，即視為有效遊戲目錄。</summary>
    public bool IsValidGameDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }
        return File.Exists(Path.Combine(path, "version.txt"))
            || Directory.Exists(Path.Combine(path, "pack"))
            || File.Exists(Path.Combine(path, "DBOZeroX64.exe"))
            || File.Exists(Path.Combine(path, "DBOZeroX32.exe"));
    }

    public string? ReadLocalVersion(string gameDir)
    {
        try
        {
            string versionFile = Path.Combine(gameDir, "version.txt");
            if (File.Exists(versionFile))
            {
                string text = File.ReadAllText(versionFile).Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    // version.txt 可能是多行，取第一行
                    return text.Split('\n')[0].Trim();
                }
            }
        }
        catch { }
        return null;
    }

    private static string? ReadText(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                string text = File.ReadAllText(file).Trim();
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
        }
        catch { }
        return null;
    }

    private static void WriteText(string file, string text)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(file, text);
        }
        catch { }
    }
}
