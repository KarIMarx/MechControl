using System.Windows.Forms;
using Microsoft.Win32;

namespace MechControl.Hardware.Power;

/// <summary>
/// 监听 Windows 供电状态切换（AC/DC）、唤醒恢复与显示器热插拔变更事件。
/// </summary>
public sealed class PowerEventMonitor : IDisposable
{
    public event Action<bool>? PowerLineChanged;
    public event Action? SystemResumed;
    public event Action? DisplayChanged;

    private bool _started;

    public static bool IsOnAcPower()
    {
        return SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Offline;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.StatusChange)
        {
            PowerLineChanged?.Invoke(IsOnAcPower());
        }
        else if (e.Mode == PowerModes.Resume)
        {
            SystemResumed?.Invoke();
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        DisplayChanged?.Invoke();
    }

    public void Dispose()
    {
        if (!_started) return;
        _started = false;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }
}
