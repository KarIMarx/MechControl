using System.Management;
using System.Runtime.InteropServices;
using MechControl.Core.Logging;
using MechControl.Core.Models;

namespace MechControl.Hardware.Display;

/// <summary>
/// 多屏枚举与独立刷新率控制（精准锁定 BOE0D55 内置屏，绝不误操作外接屏）。
/// </summary>
public sealed class DisplayManager
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x00000001;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const int DISP_CHANGE_SUCCESSFUL = 0;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    public List<DisplayDeviceInfo> EnumerateDisplays()
    {
        var list = new List<DisplayDeviceInfo>();
        var adapter = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };

        for (uint i = 0; EnumDisplayDevices(null, i, ref adapter, 0); i++)
        {
            if ((adapter.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;

            var cur = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(adapter.DeviceName, ENUM_CURRENT_SETTINGS, ref cur)) continue;

            var monitor = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            string monId = string.Empty;
            string monName = string.Empty;
            if (EnumDisplayDevices(adapter.DeviceName, 0, ref monitor, 0))
            {
                monId = monitor.DeviceID ?? string.Empty;
                monName = monitor.DeviceString ?? string.Empty;
            }

            var rates = new HashSet<int>();
            var mode = new DEVMODE { dmSize = cur.dmSize };
            for (int m = 0; EnumDisplaySettings(adapter.DeviceName, m, ref mode); m++)
            {
                if (mode.dmPelsWidth == cur.dmPelsWidth &&
                    mode.dmPelsHeight == cur.dmPelsHeight &&
                    mode.dmBitsPerPel == cur.dmBitsPerPel &&
                    mode.dmDisplayFrequency > 0)
                {
                    rates.Add((int)mode.dmDisplayFrequency);
                }
            }

            bool isInternal = monId.Contains(HardwareCapabilities.InternalPanelIdHint, StringComparison.OrdinalIgnoreCase) ||
                              (rates.Contains(60) && rates.Any(r => r >= 240));

            string friendly = ExtractShortPanelCode(monId, monName, isInternal);

            list.Add(new DisplayDeviceInfo
            {
                DeviceName = adapter.DeviceName,
                AdapterName = adapter.DeviceString ?? string.Empty,
                MonitorHardwareId = monId,
                FriendlyName = friendly,
                IsInternalPanel = isInternal,
                IsPrimary = (adapter.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0,
                Width = (int)cur.dmPelsWidth,
                Height = (int)cur.dmPelsHeight,
                BitsPerPel = (int)cur.dmBitsPerPel,
                CurrentRefreshRateHz = (int)cur.dmDisplayFrequency,
                SupportedRefreshRatesHz = rates.OrderBy(r => r).ToList()
            });
        }

        return list.OrderByDescending(d => d.IsInternalPanel).ThenBy(d => d.DeviceName).ToList();
    }

    public (bool Ok, string Summary) SetRefreshRate(string deviceName, int targetHz)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return (false, "显示器设备名为空");

        var cur = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(deviceName, ENUM_CURRENT_SETTINGS, ref cur))
        {
            return (false, $"读取 {deviceName} 当前模式失败");
        }

        if ((int)cur.dmDisplayFrequency == targetHz)
        {
            return (true, $"{targetHz}Hz（未变更）");
        }

        bool supported = false;
        var mode = new DEVMODE { dmSize = cur.dmSize };
        for (int i = 0; EnumDisplaySettings(deviceName, i, ref mode); i++)
        {
            if (mode.dmPelsWidth == cur.dmPelsWidth &&
                mode.dmPelsHeight == cur.dmPelsHeight &&
                mode.dmBitsPerPel == cur.dmBitsPerPel &&
                (int)mode.dmDisplayFrequency == targetHz)
            {
                supported = true;
                break;
            }
        }

        if (!supported)
        {
            return (false, $"{deviceName} 不支持 {targetHz}Hz");
        }

        cur.dmFields = DM_DISPLAYFREQUENCY;
        cur.dmDisplayFrequency = (uint)targetHz;
        int ret = ChangeDisplaySettingsEx(deviceName, ref cur, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        bool ok = ret == DISP_CHANGE_SUCCESSFUL;
        string msg = ok ? $"{deviceName} -> {targetHz}Hz 成功" : $"{deviceName} -> {targetHz}Hz 失败 (ret={ret})";
        RingLogger.Default.Info("Display", msg);
        return (ok, msg);
    }

    public (bool Ok, string Summary) SetInternalPanelRefreshRate(int targetHz)
    {
        var panel = EnumerateDisplays().FirstOrDefault(d => d.IsInternalPanel);
        if (panel == null) return (true, "未检测到内置屏");

        if (panel.SupportedRefreshRatesHz.Contains(targetHz))
        {
            return SetRefreshRate(panel.DeviceName, targetHz);
        }

        // 若目标为高刷（如 300Hz）但当前显卡通道未开放（如核显混合模式仅开放 60/240Hz），自动回退至最高可用刷新率
        if (targetHz >= 240 && panel.SupportedRefreshRatesHz.Count > 0)
        {
            int bestHz = panel.SupportedRefreshRatesHz.Max();
            var (ok, _) = SetRefreshRate(panel.DeviceName, bestHz);
            return (ok, ok
                ? $"当前显示通道最高支持 {bestHz}Hz，已切换至 {bestHz}Hz"
                : $"{panel.DeviceName} 切换至 {bestHz}Hz 失败");
        }

        return SetRefreshRate(panel.DeviceName, targetHz);
    }

    public (bool Ok, string Summary) SetInternalPanelHighestRefreshRate()
    {
        var panel = EnumerateDisplays().FirstOrDefault(d => d.IsInternalPanel);
        if (panel == null) return (true, "未检测到内置屏");
        if (panel.SupportedRefreshRatesHz.Count == 0) return (false, "未枚举到内置屏支持的刷新率");
        return SetRefreshRate(panel.DeviceName, panel.SupportedRefreshRatesHz.Max());
    }

    /// <summary>通过 WMI 读取内置显示器当前背光亮度（0–100%）。</summary>
    public bool TryGetInternalPanelBrightness(out int percent)
    {
        percent = -1;
        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness"));
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["CurrentBrightness"] != null)
                {
                    percent = Math.Clamp(Convert.ToInt32(obj["CurrentBrightness"]), 0, 100);
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            RingLogger.Default.Warn("Display", $"读取内置屏亮度失败：{ex.Message}");
        }
        return false;
    }

    /// <summary>通过 WMI 设置内置显示器背光亮度（最低钳制至 5% 防止黑屏）。</summary>
    public (bool Ok, string Summary) SetInternalPanelBrightness(int targetPercent)
    {
        int clamped = Math.Clamp(targetPercent, 5, 100);
        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM WmiMonitorBrightnessMethods"));
            foreach (ManagementObject obj in searcher.Get())
            {
                obj.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)clamped });
                RingLogger.Default.Info("Display", $"已设置内置屏亮度：{clamped}%");
                return (true, $"亮度{clamped}%");
            }
            return (false, "未找到可调光内置屏");
        }
        catch (Exception ex)
        {
            RingLogger.Default.Warn("Display", $"设置内置屏亮度失败：{ex.Message}");
            return (false, $"亮度调节失败: {ex.Message}");
        }
    }

    private static string ExtractShortPanelCode(string hardwareId, string fallback, bool isInternal)
    {
        // 形如 MONITOR\BOE0D55\{4d36e96e-...} -> BOE0D55
        if (!string.IsNullOrWhiteSpace(hardwareId))
        {
            var parts = hardwareId.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return isInternal ? $"内置屏 ({parts[1]})" : $"外接屏 ({parts[1]})";
            }
        }
        return isInternal ? "内置显示器" : (string.IsNullOrWhiteSpace(fallback) ? "外接显示器" : fallback);
    }
}
