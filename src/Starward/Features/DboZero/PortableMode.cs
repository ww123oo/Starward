using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System;
using System.IO;

namespace Starward.Features.DboZero;

/// <summary>
/// 便攜模式判定：當 exe 旁存在 portable.txt 時，帳號/設定寫在 exe 目錄下的 data 子目錄
/// （資料隨資料夾走、不碰系統 %LOCALAPPDATA%）；否則維持一般模式
/// （%LOCALAPPDATA%\DBOZeroLauncher）。
/// </summary>
public static class PortableMode
{
    /// <summary>exe 旁是否存在便攜標記檔。</summary>
    public static bool IsPortable =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.txt"));

    /// <summary>資料目錄：便攜 = exe 旁 data\；一般 = %LOCALAPPDATA%\DBOZeroLauncher。</summary>
    public static string DataDir
    {
        get
        {
            if (IsPortable)
            {
                var dir = Path.Combine(AppContext.BaseDirectory, "data");
                try { Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DBOZeroLauncher");
        }
    }
}
