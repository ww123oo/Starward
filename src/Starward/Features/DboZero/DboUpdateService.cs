// 第三階段改造：Placeholder 假資料流程已移除，改接真實服務
// （GameService / UpdateService / GameUpdateService / RepairService 等，
//  自 ww123oo/DBOZero-Updater NoLaunch 版 v1.6.48 搬入本資料夾）。
// 本檔只剩一件小事：
//  DboPathService：自訂背景圖路徑記憶（遊戲目錄改由 AppSettings 管，
//     與原更新器共用 %LOCALAPPDATA%\DBOZeroLauncher\settings.json）。
// stage8：原 I18n shim 已移除，9 個 Err* 錯誤鍵併入 DboStrings（三語），
// 服務層改呼叫 DboStrings.T / DboStrings.F。

using System;
using System.IO;

namespace Starward.Features.DboZero;

/// <summary>自訂背景圖的記住／驗證，設定存在 %LocalAppData%\DBOZeroUpdater\。</summary>
public sealed class DboPathService
{
    private static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DBOZeroUpdater");

    public string BackgroundDirectory => Path.Combine(SettingsDirectory, "background");

    private static string BackgroundPathFile => Path.Combine(SettingsDirectory, "background_path.txt");

    public string? GetBackgroundPath()
    {
        try
        {
            if (File.Exists(BackgroundPathFile))
            {
                string text = File.ReadAllText(BackgroundPathFile).Trim();
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
        }
        catch { }
        return null;
    }

    public void SetBackgroundPath(string path)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(BackgroundPathFile, path);
        }
        catch { }
    }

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
            || File.Exists(Path.Combine(path, "DBOZeroX32.exe"))
            || Directory.Exists(Path.Combine(path, "DBOZero"));
    }
}
