using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace Starward.Features.DboZero;

/// <summary>
/// 網路優化（WiFi / 熱點）：
///
/// WiFi 優化 ＝ ① 無線網卡關閉「允許計算機關閉此裝置以節省電源」
///              （PnPCapabilities = 24 / 0x18，網卡類登錄）；
///            ② 目前電源計畫的「無線介面卡設定 → 省電模式」設為最高效能（0）。
///            改完要重新連線 WiFi（或重開機）才完全生效。
///
/// 熱點優化 ＝ 把 Windows 行動熱點服務 icssvc 與 Internet 連線共用 SharedAccess
///             的啟動類型改自動（開機即可用、不因閒置被停掉），並嘗試啟動服務。
///
/// 一律用 cmd + runas 執行一次（只跳一次 UAC），程式本身不提權；
/// 還原把網卡寫回 0、無線省電設回高度省電（3）、服務改回手動（demand）。
/// </summary>
public static class NetOptService
{
    private const string NicClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";

    /// <summary>電源計畫「無線介面卡設定」子群組 GUID。</summary>
    private const string WifiSubGuid = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1";
    /// <summary>「省電模式」設定 GUID：0=最高效能 / 1=低度 / 2=中度 / 3=高度省電。</summary>
    private const string WifiSettingGuid = "12bbebe6-58d6-4636-95bb-3217ef867c1a";

    /// <summary>PnPCapabilities 含這個位 = 關閉「允許關閉此裝置以節省電源」。</summary>
    private const int PnpNoPowerSave = 0x18;

    private const string IcssvcKey = @"SYSTEM\CurrentControlSet\Services\icssvc";
    private const string IcsKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess";

    // ===================== WiFi =====================

    public sealed class WifiState
    {
        /// <summary>偵測到的實體無線網卡（DriverDesc）。</summary>
        public List<string> Adapters { get; } = new();
        /// <summary>其中已關閉省電的數量。</summary>
        public int OptimizedCount { get; set; }

        public bool HasAdapter => Adapters.Count > 0;
        public bool AllOptimized => Adapters.Count > 0 && OptimizedCount == Adapters.Count;
    }

    /// <summary>列出實體無線網卡（排除 Wi-Fi Direct 虛擬裝置），並檢查省電設定。</summary>
    public static WifiState ReadWifi()
    {
        var st = new WifiState();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(NicClassPath);
            if (cls == null) return st;
            foreach (var name in cls.GetSubKeyNames())
            {
                if (name.Length != 4 || !char.IsDigit(name[0])) continue;   // 只要 0001、0002 這種實例鍵
                using var sub = cls.OpenSubKey(name);
                if (sub == null) continue;

                int? media = sub.GetValue("*PhysicalMediaType") as int?;
                string desc = (sub.GetValue("DriverDesc") as string) ?? "";
                bool virtualNic = desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                                  desc.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                                  desc.Contains("Hosted Network", StringComparison.OrdinalIgnoreCase);
                if (virtualNic) continue;
                if (media != 9 && !IsWifiName(desc)) continue;

                st.Adapters.Add(desc);
                if (sub.GetValue("PnPCapabilities") is int v && (v & PnpNoPowerSave) == PnpNoPowerSave)
                    st.OptimizedCount++;
            }
        }
        catch { }
        return st;
    }

    private static bool IsWifiName(string desc)
    {
        string d = desc.ToLowerInvariant();
        return d.Contains("wireless") || d.Contains("wi-fi") || d.Contains("wifi") ||
               d.Contains("802.11") || d.Contains("wlan");
    }

    /// <summary>套用 / 還原 WiFi 優化。optimize=true 關省電，false 還原。</summary>
    public static (bool ok, bool canceled, string msg) ApplyWifi(bool optimize)
    {
        var adapters = ReadWifi();
        if (!adapters.HasAdapter)
            return (false, false, "no-wireless-adapter");

        var sb = new StringBuilder();
        var subKeys = ReadWifiSubKeys();
        foreach (var key in subKeys)
        {
            // 登錄值 24（0x18）= 取消「允許關閉此裝置以節省電源」；0 = 交還驅動預設
            sb.AppendLine($"reg add \"HKLM\\{NicClassPath}\\{key}\" /v PnPCapabilities /t REG_DWORD /d {(optimize ? 24 : 0)} /f");
        }
        int mode = optimize ? 0 : 3;   // 0 = 最高效能；3 = 高度省電
        sb.AppendLine($"powercfg /setacvalueindex SCHEME_CURRENT {WifiSubGuid} {WifiSettingGuid} {mode}");
        sb.AppendLine($"powercfg /setdcvalueindex SCHEME_CURRENT {WifiSubGuid} {WifiSettingGuid} {mode}");
        sb.AppendLine("powercfg /setactive SCHEME_CURRENT");

        var result = RunElevated(sb.ToString());
        if (result.canceled || !result.ok) return result;

        // 驗證：每張實體網卡都要達到目標狀態
        var st = ReadWifi();
        bool good = optimize ? st.AllOptimized : st.OptimizedCount == 0;
        return (good, false, good ? "" : "registry-verify-failed");
    }

    /// <summary>取出要寫的網卡子鍵名（與 ReadWifi 相同的過濾規則）。</summary>
    private static List<string> ReadWifiSubKeys()
    {
        var keys = new List<string>();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(NicClassPath);
            if (cls == null) return keys;
            foreach (var name in cls.GetSubKeyNames())
            {
                if (name.Length != 4 || !char.IsDigit(name[0])) continue;
                using var sub = cls.OpenSubKey(name);
                if (sub == null) continue;
                int? media = sub.GetValue("*PhysicalMediaType") as int?;
                string desc = (sub.GetValue("DriverDesc") as string) ?? "";
                if (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Hosted Network", StringComparison.OrdinalIgnoreCase)) continue;
                if (media == 9 || IsWifiName(desc)) keys.Add(name);
            }
        }
        catch { }
        return keys;
    }

    // ===================== 熱點 =====================

    public sealed class HotspotState
    {
        public int IcssvcStart { get; set; } = 3;      // 3 = 手動
        public int IcsStart { get; set; } = 3;
        public bool Optimized => IcssvcStart == 2 && IcsStart == 2;
    }

    /// <summary>讀行動熱點服務（icssvc）與 ICS（SharedAccess）的啟動類型（不需管理員）。</summary>
    public static HotspotState ReadHotspot()
    {
        var st = new HotspotState();
        try
        {
            using var k1 = Registry.LocalMachine.OpenSubKey(IcssvcKey);
            if (k1?.GetValue("Start") is int s1) st.IcssvcStart = s1;
        }
        catch { }
        try
        {
            using var k2 = Registry.LocalMachine.OpenSubKey(IcsKey);
            if (k2?.GetValue("Start") is int s2) st.IcsStart = s2;
        }
        catch { }
        return st;
    }

    /// <summary>套用 / 還原熱點優化：服務啟動類型改自動（optimize）或改回手動。</summary>
    public static (bool ok, bool canceled, string msg) ApplyHotspot(bool optimize)
    {
        var sb = new StringBuilder();
        if (optimize)
        {
            sb.AppendLine("sc config icssvc start= auto");
            sb.AppendLine("sc start icssvc");
            sb.AppendLine("sc config SharedAccess start= auto");
        }
        else
        {
            sb.AppendLine("sc config icssvc start= demand");
            sb.AppendLine("sc config SharedAccess start= demand");
        }

        var result = RunElevated(sb.ToString());
        if (result.canceled || !result.ok) return result;

        var st = ReadHotspot();
        bool good = optimize ? st.IcssvcStart == 2 && st.IcsStart == 2
                             : st.IcssvcStart == 3 && st.IcsStart == 3;
        return (good, false, good ? "" : "service-verify-failed");
    }

    // ===================== 提權執行 =====================

    /// <summary>
    /// 把多行命令寫成臨時 .cmd，用 cmd + runas 執行一次（只跳一次 UAC）。
    /// 腳本內容全為 ASCII，避免編碼問題；執行後刪除。
    /// </summary>
    private static (bool ok, bool canceled, string msg) RunElevated(string body)
    {
        string script = Path.Combine(Path.GetTempPath(), "dbozero_netopt_" + Guid.NewGuid().ToString("N") + ".cmd");
        try
        {
            File.WriteAllText(script, "@echo off\r\n" + body + "exit /b 0\r\n", Encoding.ASCII);

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c \"" + script + "\"",
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, false, "cmd 無法啟動");
            if (!p.WaitForExit(300000))
                return (false, false, "等待 Windows 授權逾時（授權視窗沒有回應）");
            return (true, false, "");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, true, "");   // 使用者在 UAC 按取消
        }
        catch (Exception ex)
        {
            return (false, false, ex.Message);
        }
        finally
        {
            try { if (File.Exists(script)) File.Delete(script); } catch { }
        }
    }
}
