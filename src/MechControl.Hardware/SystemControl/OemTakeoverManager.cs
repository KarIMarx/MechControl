using System.Diagnostics;
using System.Management;
using System.Security.Principal;
using MechControl.Core.Logging;
using MechControl.Core.Models;

namespace MechControl.Hardware.SystemControl;

/// <summary>
/// 路线 B 原厂控制中心接管与无损恢复管理器。
/// 严格要求管理员权限并由用户手动确认后执行，绝不静默停用系统服务。
/// </summary>
public sealed class OemTakeoverManager
{
    private const string ServiceName = "GCUBridge";
    private const string LegacyTaskName = "GpuPowerPolicyAutoSwitch";

    public static bool IsRunningAsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public OemServiceStatus QueryStatus()
    {
        var status = new OemServiceStatus();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT State, StartMode FROM Win32_Service WHERE Name = '{ServiceName}'");
            foreach (ManagementObject svc in searcher.Get())
            {
                status.GcuBridgeServiceStatus = svc["State"]?.ToString() ?? "未知";
                status.GcuBridgeStartType = svc["StartMode"]?.ToString() ?? "未知";
                break;
            }
        }
        catch
        {
            status.GcuBridgeServiceStatus = "查询失败";
        }

        try
        {
            var procs = Process.GetProcessesByName("GCUService");
            status.GcuServiceProcessCount = procs.Length;
            status.GcuServiceProcessRunning = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
        }
        catch { }

        status.GpuPolicyTaskStatus = QueryScheduledTaskState(LegacyTaskName);
        return status;
    }

    public async Task<(bool Ok, string Message)> EnableFullTakeoverAsync(bool disableLegacyGpuPolicyTask)
    {
        if (!IsRunningAsAdmin())
        {
            return (false, "需要管理员权限才能停止并禁用原厂服务。");
        }

        return await Task.Run(() =>
        {
            try
            {
                RunProcess("sc.exe", $"stop {ServiceName}");
                RunProcess("sc.exe", $"config {ServiceName} start= disabled");

                foreach (var proc in Process.GetProcessesByName("GCUService"))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    finally { proc.Dispose(); }
                }

                if (disableLegacyGpuPolicyTask)
                {
                    RunProcess("schtasks.exe", $"/Change /TN \"{LegacyTaskName}\" /DISABLE");
                }

                RingLogger.Default.Info("Takeover", "已执行完全接管：GCUBridge 已停用并设为禁用。");
                return (true, "已接管原厂控制中心（GCUBridge 已停止并禁用）。");
            }
            catch (Exception ex)
            {
                RingLogger.Default.Error("Takeover", $"接管失败：{ex.Message}");
                return (false, $"接管失败：{ex.Message}");
            }
        });
    }

    public async Task<(bool Ok, string Message)> RestoreOemAsync()
    {
        if (!IsRunningAsAdmin())
        {
            return (false, "需要管理员权限才能恢复原厂服务。");
        }

        return await Task.Run(() =>
        {
            try
            {
                RunProcess("sc.exe", $"config {ServiceName} start= auto");
                RunProcess("sc.exe", $"start {ServiceName}");
                RunProcess("schtasks.exe", $"/Change /TN \"{LegacyTaskName}\" /ENABLE");

                RingLogger.Default.Info("Takeover", "已无损恢复原厂 GCUBridge 与 GpuPowerPolicyAutoSwitch 任务。");
                return (true, "已无损恢复原厂服务与旧版切换任务。");
            }
            catch (Exception ex)
            {
                RingLogger.Default.Error("Takeover", $"恢复失败：{ex.Message}");
                return (false, $"恢复失败：{ex.Message}");
            }
        });
    }

    private static string QueryScheduledTaskState(string taskName)
    {
        try
        {
            string safeName = taskName.Replace("'", "''");
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\TaskScheduler",
                $"SELECT State FROM MSFT_ScheduledTask WHERE TaskName = '{safeName}'");
            foreach (ManagementObject task in searcher.Get())
            {
                uint state = Convert.ToUInt32(task["State"]);
                return state switch
                {
                    1 => "已禁用 (Disabled)",
                    2 => "排队中 (Queued)",
                    3 => "就绪 (Ready)",
                    4 => "运行中 (Running)",
                    _ => $"未知 ({state})"
                };
            }
            return "未安装";
        }
        catch
        {
            return "未知";
        }
    }

    private static (int ExitCode, string Output) RunProcess(string fileName, string args)
    {
        var psi = new ProcessStartInfo(fileName, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return (-1, string.Empty);
        string outText = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
        proc.WaitForExit(8000);
        return (proc.ExitCode, outText);
    }
}
