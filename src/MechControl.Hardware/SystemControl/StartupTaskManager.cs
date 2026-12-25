using System.Diagnostics;
using System.Management;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace MechControl.Hardware.SystemControl;

/// <summary>
/// 注册/查询/卸载/自动升级开机登录自动提权启动（HighestAvailable）计划任务。
/// 使用显式 XML 配置禁用电池限制与执行超时，避免笔记本拔电开机不启动或切电池被强杀。
/// </summary>
public static class StartupTaskManager
{
    public const string TaskName = "MechControlAutoStart";

    public static bool IsEnabled()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\TaskScheduler",
                $"SELECT State FROM MSFT_ScheduledTask WHERE TaskName = '{TaskName}'");
            foreach (ManagementObject task in searcher.Get())
            {
                uint state = Convert.ToUInt32(task["State"]);
                return state != 1; // 非 Disabled 即为已启用
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 检查现存计划任务是否缺失电池安全策略、无限时运行、启动延迟或路径不一致。
    /// </summary>
    public static bool NeedsUpgrade(string expectedExePath)
    {
        try
        {
            var (ok, xml) = QueryTaskXml();
            if (!ok || string.IsNullOrWhiteSpace(xml)) return true;

            bool noDisallowBattery = xml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", StringComparison.OrdinalIgnoreCase);
            bool noStopBattery = xml.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", StringComparison.OrdinalIgnoreCase);
            bool noTimeLimit = xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", StringComparison.OrdinalIgnoreCase);
            bool hasDelay = xml.Contains("<Delay>PT3S</Delay>", StringComparison.OrdinalIgnoreCase);
            bool hasExe = xml.Contains(expectedExePath, StringComparison.OrdinalIgnoreCase);
            bool hasMinimized = xml.Contains("--minimized", StringComparison.OrdinalIgnoreCase);
            bool hasHighest = xml.Contains("<RunLevel>HighestAvailable</RunLevel>", StringComparison.OrdinalIgnoreCase);

            return !(noDisallowBattery && noStopBattery && noTimeLimit && hasDelay && hasExe && hasMinimized && hasHighest);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 生成 Task Scheduler 1.2 标准 XML（UTF-16 声明），便于单元测试与安全注册。
    /// </summary>
    public static string BuildTaskXml(string exePath, string userId)
    {
        string safeExe = SecurityElement.Escape(exePath) ?? string.Empty;
        string workDir = Path.GetDirectoryName(exePath) ?? string.Empty;
        string safeDir = SecurityElement.Escape(workDir) ?? string.Empty;
        string safeUser = SecurityElement.Escape(userId) ?? string.Empty;

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>{safeUser}</Author>
                <URI>\{TaskName}</URI>
                <Description>MechControl 硬件控制台开机自动静默启动（支持电池供电与无限时后台运行）</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{safeUser}</UserId>
                  <Delay>PT3S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{safeUser}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{safeExe}</Command>
                  <Arguments>--minimized</Arguments>
                  <WorkingDirectory>{safeDir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    public static (bool Ok, string Message) SetEnabled(bool enable, string exePath)
    {
        if (!OemTakeoverManager.IsRunningAsAdmin())
        {
            return (false, "注册/移除最高权限登录自启任务需要管理员权限。");
        }

        string? tmpXml = null;
        try
        {
            string args;
            if (enable)
            {
                string userId = GetCurrentUserId();
                string xml = BuildTaskXml(exePath, userId);
                tmpXml = Path.Combine(Path.GetTempPath(), $"MechControlAutoStart_{Guid.NewGuid():N}.xml");
                File.WriteAllText(tmpXml, xml, Encoding.Unicode);
                args = $"/Create /F /TN \"{TaskName}\" /XML \"{tmpXml}\"";
            }
            else
            {
                args = $"/Delete /F /TN \"{TaskName}\"";
            }

            var (exitCode, output) = RunSchtasks(args);
            return exitCode == 0
                ? (true, enable ? "已开启开机自动启动（支持电池供电 · 最高权限静默托盘）。" : "已关闭开机自动启动。")
                : (false, string.IsNullOrWhiteSpace(output) ? $"schtasks 退出码 {exitCode}" : output.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            if (tmpXml != null)
            {
                try { File.Delete(tmpXml); } catch { }
            }
        }
    }

    private static (bool Ok, string Xml) QueryTaskXml()
    {
        var (exitCode, output) = RunSchtasks($"/Query /TN \"{TaskName}\" /XML");
        return (exitCode == 0, output);
    }

    private static (int ExitCode, string Output) RunSchtasks(string args)
    {
        var psi = new ProcessStartInfo("schtasks.exe", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi);
        if (p == null) return (-1, "启动 schtasks.exe 失败。");
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(5000);
        return (p.ExitCode, output);
    }

    private static string GetCurrentUserId()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User != null) return identity.User.Value;
        }
        catch { }
        return $"{Environment.UserDomainName}\\{Environment.UserName}";
    }
}
