using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace Starward.Features.DboZero;

/// <summary>
/// QoS 封包排程器的「限制可保留的頻寬」（gpedit.msc：網路 → QoS 封包排程器）。
/// 對應登錄值 HKLM\SOFTWARE\Policies\Microsoft\Windows\Psched 的 NonBestEffortLimit（DWORD，百分比）。
/// 未設定 = 系統預設保留 20%；設為 0 = 不保留。
///
/// 寫 HKLM 需要管理員權限，因此用 reg.exe + runas 執行（會跳出 Windows 授權視窗一次），
/// 不把整個程式提權，避免影響其他功能與便攜包的使用體驗。
/// </summary>
public static class QosService
{
    private const string PolicyPath = @"SOFTWARE\Policies\Microsoft\Windows\Psched";
    private const string ValueName = "NonBestEffortLimit";

    /// <summary>Windows 預設保留的百分比（未設定此原則時）。</summary>
    public const int DefaultLimit = 20;

    public sealed class QosState
    {
        public bool Configured { get; set; }
        public int Limit { get; set; } = DefaultLimit;
        public bool IsZero => Configured && Limit == 0;
    }

    public static QosState Read()
    {
        var st = new QosState();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(PolicyPath);
            if (key?.GetValue(ValueName) is int v)
            {
                st.Configured = true;
                st.Limit = v;
            }
        }
        catch { }
        return st;
    }

    /// <summary>目前這個行程是不是管理員（便攜包一般不是，需要時才提權一次）。</summary>
    public static bool IsAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>
    /// 寫入登錄。limit 給數字 = 設為該百分比（0 即不限制）；給 null = 移除原則（回到系統預設 20%）。
    /// 回傳：ok（有沒有改成功）、cancelled（使用者取消了 UAC）、msg（失敗原因）。
    /// </summary>
    public static (bool ok, bool cancelled, string msg) Apply(int? limit)
    {
        string args = limit is int v
            ? $"add \"HKLM\\{PolicyPath}\" /v {ValueName} /t REG_DWORD /d {v} /f"
            : $"delete \"HKLM\\{PolicyPath}\" /v {ValueName} /f";

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = args,
                UseShellExecute = true,
                Verb = "runas",                 // 觸發 UAC
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, false, "reg.exe 無法啟動");

            // 使用者可能一直沒按 UAC 的「是」：別無限等待（最多 5 分鐘）
            if (!p.WaitForExit(300000))
                return (false, false, "等待 Windows 授權逾時（授權視窗沒有回應）");

            // delete 在「值本來就不存在」時也會回非 0，那其實就是我們要的狀態
            if (limit is null)
            {
                var st0 = Read();
                if (!st0.Configured) return (true, false, "");
            }

            var st = Read();
            bool good = limit is int want ? (st.Configured && st.Limit == want) : !st.Configured;
            return (good, false, good ? "" : $"reg.exe 回傳 {p.ExitCode}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, true, ""); // ERROR_CANCELLED：使用者在 UAC 視窗按了取消
        }
        catch (Exception ex)
        {
            return (false, false, ex.Message);
        }
    }
}
