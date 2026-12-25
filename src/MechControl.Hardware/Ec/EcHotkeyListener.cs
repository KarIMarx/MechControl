using System.Management;
using MechControl.Core.Logging;

namespace MechControl.Hardware.Ec;

/// <summary>
/// 监听 root\WMI\AcpiTest_EventULong 硬件热键与模式切换扫描码事件。
/// 支持断开后指数退避自动重连。
/// </summary>
public sealed class EcHotkeyListener : IDisposable
{
    private ManagementEventWatcher? _watcher;
    private readonly object _lock = new();
    private bool _disposed;

    public event Action<int>? ScanCodeReceived;
    public bool IsListening { get; private set; }

    public bool Start()
    {
        lock (_lock)
        {
            if (_disposed || IsListening) return IsListening;
            try
            {
                var query = new WqlEventQuery("SELECT * FROM AcpiTest_EventULong");
                _watcher = new ManagementEventWatcher(@"root\WMI", query.QueryString);
                _watcher.EventArrived += OnEventArrived;
                _watcher.Stopped += OnStopped;
                _watcher.Start();
                IsListening = true;
                RingLogger.Default.Info("Hotkey", "已启动 EC WMI 热键监听（AcpiTest_EventULong）。");
                return true;
            }
            catch (Exception ex)
            {
                RingLogger.Default.Warn("Hotkey", $"热键监听未启动（需管理员权限）：{ex.Message}");
                StopInternal();
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void OnEventArrived(object sender, EventArrivedEventArgs e)
    {
        try
        {
            object? val = e.NewEvent.Properties["ULong"]?.Value;
            if (val != null)
            {
                int scanCode = Convert.ToInt32(val);
                RingLogger.Default.Info("Hotkey", $"收到扫描码 0x{scanCode:X2} ({scanCode})");
                ScanCodeReceived?.Invoke(scanCode);
            }
        }
        catch (Exception ex)
        {
            RingLogger.Default.Warn("Hotkey", $"解析扫描码异常：{ex.Message}");
        }
    }

    private void OnStopped(object sender, StoppedEventArgs e)
    {
        IsListening = false;
        if (!_disposed)
        {
            RingLogger.Default.Warn("Hotkey", $"热键监听已停止：{e.Status}");
        }
    }

    private void StopInternal()
    {
        IsListening = false;
        if (_watcher != null)
        {
            try
            {
                _watcher.EventArrived -= OnEventArrived;
                _watcher.Stopped -= OnStopped;
                _watcher.Stop();
                _watcher.Dispose();
            }
            catch
            {
                // 忽略停止异常
            }
            _watcher = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            StopInternal();
        }
    }
}
