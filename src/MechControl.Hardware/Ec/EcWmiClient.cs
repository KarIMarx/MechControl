using System.Management;
using System.Runtime.InteropServices;
using MechControl.Core.Logging;
using MechControl.Core.Services;

namespace MechControl.Hardware.Ec;

/// <summary>
/// EC RAM 读写客户端：
/// 优先使用本机已签名运行中的 UWACPIDriver（\\.\ACPIDriver）长连接 16 字节 IOCTL 直连通道（实测 ~0.04ms/字节）；
/// 若驱动不可用，自动无缝回退至 root\WMI\AcpiTest_MULong（GetSetULong）通道，且失败后自动退避重连，绝不永久锁死。
/// 同时提供独立的持久化 WMI 通道（TryReadByteWmi / TryWriteByteWmi），专供 0x1800..0x18FF 硬件 PWM 寄存器高刷直写。
/// 所有写入操作严格受 SafetyGuard.IsEcWriteUnlocked 控制。
/// </summary>
public sealed class EcWmiClient : IDisposable
{
    private const string DevicePath = @"\\.\ACPIDriver";
    private const uint GenericReadWrite = 0xC0000000u;
    private const uint FileShareReadWrite = 3u;
    private const uint OpenExisting = 3u;
    private const uint IoctlReadEc = 0x9C40A488u;
    private const uint IoctlWriteEc = 0x9C40A48Cu;
    private const uint IoctlReadPci = 0x9C40A4A0u;
    private const uint IoctlWritePci = 0x9C40A4A4u;
    private const ushort AmdVendorId = 0x1022;
    private const uint AmdSmnIndexReg = 0x60u;
    private const uint AmdSmnDataReg = 0x64u;
    private const uint AmdSmnTctlAddr = 0x00059800u;
    private const uint AmdSmnStepCtrlAddr = 0x000599D4u;
    private static readonly IntPtr InvalidHandle = new(-1);
    private static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(5);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        byte[] lpInBuffer,
        uint nInBufferSize,
        byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly object _busLock = new();
    private readonly object _wmiLock = new();
    private readonly byte[] _ioctlBuf = new byte[16];
    private IntPtr _ioctlHandle = InvalidHandle;
    private DateTime _lastIoctlRetryUtc = DateTime.MinValue;

    private ManagementObject? _instance;
    private ManagementBaseObject? _wmiInParams;
    private string? _instanceName;
    private DateTime _lastWmiRetryUtc = DateTime.MinValue;
    private bool _amdSmnProbed;
    private bool _amdSmnSupported;
    private bool _amdSmnQuarterStep;

    public bool IsConnected => _ioctlHandle != InvalidHandle || _instance != null;
    public bool IsIoctlConnected => _ioctlHandle != InvalidHandle;
    public string TransportName => _ioctlHandle != InvalidHandle ? "ACPIDriver-IOCTL" : (_instance != null ? "WMI" : "未连接");
    public string? InstanceName => _ioctlHandle != InvalidHandle ? DevicePath : _instanceName;
    public string? LastError { get; private set; }

    public bool EnsureConnected()
    {
        lock (_busLock)
        {
            if (_ioctlHandle != InvalidHandle) return true;

            // 优先直连 \\.\ACPIDriver（WHQL 签名，兼容 HVCI，单字节 ~0.04ms）；失败后退避 5 秒允许重试
            if (DateTime.UtcNow - _lastIoctlRetryUtc >= RetryBackoff)
            {
                _lastIoctlRetryUtc = DateTime.UtcNow;
                IntPtr h = CreateFile(DevicePath, GenericReadWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (h != InvalidHandle)
                {
                    _ioctlHandle = h;
                    LastError = null;
                    RingLogger.Default.Info("EC", $"已连接极速通道：{TransportName} ({DevicePath})");
                    return true;
                }
            }

            if (EnsureWmiConnected()) return true;
            return false;
        }
    }

    private bool EnsureWmiConnected()
    {
        lock (_wmiLock)
        {
            if (_instance != null) return true;
            if (DateTime.UtcNow - _lastWmiRetryUtc < RetryBackoff) return false;
            _lastWmiRetryUtc = DateTime.UtcNow;

            try
            {
                var scope = new ManagementScope(@"root\WMI");
                var query = new ObjectQuery("SELECT * FROM AcpiTest_MULong");
                var options = new System.Management.EnumerationOptions
                {
                    Timeout = TimeSpan.FromSeconds(2),
                    ReturnImmediately = true,
                    Rewindable = false
                };
                using var searcher = new ManagementObjectSearcher(scope, query, options);
                foreach (ManagementObject obj in searcher.Get())
                {
                    _instance = obj;
                    _wmiInParams = obj.GetMethodParameters("GetSetULong");
                    _instanceName = obj["InstanceName"]?.ToString();
                    LastError = null;
                    RingLogger.Default.Info("EC", $"已连接 WMI 通道：{_instanceName}");
                    return true;
                }

                LastError = "未找到可用的 EC 访问通道（ACPIDriver / AcpiTest_MULong）";
                return false;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return false;
            }
        }
    }

    public void ResetConnection()
    {
        lock (_busLock)
        {
            if (_ioctlHandle != InvalidHandle)
            {
                CloseHandle(_ioctlHandle);
                _ioctlHandle = InvalidHandle;
            }
            _lastIoctlRetryUtc = DateTime.MinValue;
            LastError = null;
        }

        lock (_wmiLock)
        {
            _wmiInParams?.Dispose();
            _wmiInParams = null;
            _instance?.Dispose();
            _instance = null;
            _instanceName = null;
            _lastWmiRetryUtc = DateTime.MinValue;
        }
    }

    public bool TryReadByte(ushort addr, out byte value)
    {
        value = 0;
        lock (_busLock)
        {
            if (!EnsureConnected()) return false;

            // 1. IOCTL 极速直读
            if (_ioctlHandle != InvalidHandle)
            {
                Array.Clear(_ioctlBuf, 0, _ioctlBuf.Length);
                BitConverter.GetBytes((uint)addr).CopyTo(_ioctlBuf, 0);
                if (DeviceIoControl(_ioctlHandle, IoctlReadEc, _ioctlBuf, 16, _ioctlBuf, 16, out _, IntPtr.Zero))
                {
                    value = _ioctlBuf[0];
                    return true;
                }

                int err = Marshal.GetLastWin32Error();
                RingLogger.Default.Warn("EC", $"ACPIDriver-IOCTL 读取 0x{addr:X4} 失败 (err={err})，临时回退至 WMI 通道。");
                CloseHandle(_ioctlHandle);
                _ioctlHandle = InvalidHandle;
                _lastIoctlRetryUtc = DateTime.UtcNow;
            }
        }

        // 2. WMI 回退读取
        return TryReadByteWmi(addr, out value);
    }

    /// <summary>
    /// 使用持久化 WMI 句柄直接读取 EC/PWM 寄存器（适用于 0x1800..0x18FF 等仅 WMI 暴露的通道）。
    /// </summary>
    public bool TryReadByteWmi(ushort addr, out byte value)
    {
        value = 0;
        lock (_wmiLock)
        {
            if (!EnsureWmiConnected() || _instance == null) return false;
            try
            {
                _wmiInParams ??= _instance.GetMethodParameters("GetSetULong");
                _wmiInParams["Data"] = EcRegisterMap.WmiEcReadMask | addr;
                using var outParams = _instance.InvokeMethod("GetSetULong", _wmiInParams, null);
                if (outParams?["Return"] == null) return false;

                uint ret = Convert.ToUInt32(outParams["Return"]);
                value = (byte)(ret & 0xFF);
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"WMI 读取 0x{addr:X4} 失败：{ex.Message}";
                _wmiInParams?.Dispose();
                _wmiInParams = null;
                _instance?.Dispose();
                _instance = null;
                _lastWmiRetryUtc = DateTime.UtcNow;
                return false;
            }
        }
    }

    public bool TryReadRange(ushort startAddr, int count, out byte[] buffer)
    {
        buffer = new byte[count];
        lock (_busLock)
        {
            if (!EnsureConnected()) return false;

            if (_ioctlHandle != InvalidHandle)
            {
                for (int i = 0; i < count; i++)
                {
                    Array.Clear(_ioctlBuf, 0, _ioctlBuf.Length);
                    BitConverter.GetBytes((uint)(startAddr + i)).CopyTo(_ioctlBuf, 0);
                    if (!DeviceIoControl(_ioctlHandle, IoctlReadEc, _ioctlBuf, 16, _ioctlBuf, 16, out _, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        RingLogger.Default.Warn("EC", $"ACPIDriver-IOCTL 连续读取 0x{startAddr + i:X4} 失败 (err={err})，临时回退至 WMI 通道。");
                        CloseHandle(_ioctlHandle);
                        _ioctlHandle = InvalidHandle;
                        _lastIoctlRetryUtc = DateTime.UtcNow;
                        break;
                    }
                    buffer[i] = _ioctlBuf[0];
                }
                if (_ioctlHandle != InvalidHandle) return true;
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (!TryReadByteWmi((ushort)(startAddr + i), out byte val))
            {
                return false;
            }
            buffer[i] = val;
        }
        return true;
    }

    public bool TryWriteByte(ushort addr, byte value, string reason, bool logEachByte = false)
    {
        if (!SafetyGuard.IsEcWriteUnlocked)
        {
            RingLogger.Default.Warn("EC", $"[安全锁拦截] 跳过写入 0x{addr:X4} = 0x{value:X2}（{reason}）");
            return false;
        }

        lock (_busLock)
        {
            if (!EnsureConnected()) return false;

            // 1. IOCTL 极速直写
            if (_ioctlHandle != InvalidHandle)
            {
                Array.Clear(_ioctlBuf, 0, _ioctlBuf.Length);
                BitConverter.GetBytes((uint)addr).CopyTo(_ioctlBuf, 0);
                BitConverter.GetBytes((uint)value).CopyTo(_ioctlBuf, 4);
                if (DeviceIoControl(_ioctlHandle, IoctlWriteEc, _ioctlBuf, 16, _ioctlBuf, 16, out _, IntPtr.Zero))
                {
                    if (logEachByte)
                    {
                        RingLogger.Default.Info("EC", $"写入 0x{addr:X4} = 0x{value:X2}（{reason}）");
                    }
                    return true;
                }

                int err = Marshal.GetLastWin32Error();
                RingLogger.Default.Warn("EC", $"ACPIDriver-IOCTL 写入 0x{addr:X4} 失败 (err={err})，临时回退至 WMI 通道。");
                CloseHandle(_ioctlHandle);
                _ioctlHandle = InvalidHandle;
                _lastIoctlRetryUtc = DateTime.UtcNow;
            }
        }

        // 2. WMI 回退写入
        return TryWriteByteWmi(addr, value, reason, delayAfterWrite: true, logEachByte: logEachByte);
    }

    /// <summary>
    /// 使用持久化 WMI 句柄直接写入 EC/PWM 寄存器（delayAfterWrite=false 时零盲等，专供高刷 PWM 动画）。
    /// </summary>
    public bool TryWriteByteWmi(ushort addr, byte value, string reason, bool delayAfterWrite = false, bool logEachByte = false)
    {
        if (!SafetyGuard.IsEcWriteUnlocked)
        {
            RingLogger.Default.Warn("EC", $"[安全锁拦截] 跳过 WMI 写入 0x{addr:X4} = 0x{value:X2}（{reason}）");
            return false;
        }

        lock (_wmiLock)
        {
            if (!EnsureWmiConnected() || _instance == null) return false;
            try
            {
                _wmiInParams ??= _instance.GetMethodParameters("GetSetULong");
                _wmiInParams["Data"] = ((ulong)value << 16) | addr;
                using var _ = _instance.InvokeMethod("GetSetULong", _wmiInParams, null);
                if (delayAfterWrite) Thread.Sleep(5);
                if (logEachByte)
                {
                    RingLogger.Default.Info("EC", $"WMI 写入 0x{addr:X4} = 0x{value:X2}（{reason}）");
                }
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"WMI 写入 0x{addr:X4} 失败：{ex.Message}";
                RingLogger.Default.Error("EC", LastError);
                _wmiInParams?.Dispose();
                _wmiInParams = null;
                _instance?.Dispose();
                _instance = null;
                _lastWmiRetryUtc = DateTime.UtcNow;
                return false;
            }
        }
    }

    private bool ReadByteIoctlUnlocked(ushort addr, out byte value)
    {
        value = 0;
        if (_ioctlHandle == InvalidHandle) return false;
        Array.Clear(_ioctlBuf, 0, _ioctlBuf.Length);
        BitConverter.GetBytes((uint)addr).CopyTo(_ioctlBuf, 0);
        if (!DeviceIoControl(_ioctlHandle, IoctlReadEc, _ioctlBuf, 16, _ioctlBuf, 16, out _, IntPtr.Zero))
        {
            return false;
        }
        value = _ioctlBuf[0];
        return true;
    }

    private bool WriteByteIoctlUnlocked(ushort addr, byte value)
    {
        if (_ioctlHandle == InvalidHandle) return false;
        Array.Clear(_ioctlBuf, 0, _ioctlBuf.Length);
        BitConverter.GetBytes((uint)addr).CopyTo(_ioctlBuf, 0);
        BitConverter.GetBytes((uint)value).CopyTo(_ioctlBuf, 4);
        return DeviceIoControl(_ioctlHandle, IoctlWriteEc, _ioctlBuf, 16, _ioctlBuf, 16, out _, IntPtr.Zero);
    }

    private bool ReadPciDwordUnlocked(uint pciOffset, out uint value)
    {
        value = 0;
        if (_ioctlHandle == InvalidHandle) return false;
        Array.Clear(_ioctlBuf, 0, _ioctlBuf.Length);
        BitConverter.GetBytes(pciOffset).CopyTo(_ioctlBuf, 0);
        if (!DeviceIoControl(_ioctlHandle, IoctlReadPci, _ioctlBuf, 16, _ioctlBuf, 16, out _, IntPtr.Zero))
        {
            return false;
        }
        value = BitConverter.ToUInt32(_ioctlBuf, 0);
        return true;
    }

    private bool WritePciDwordUnlocked(uint pciOffset, uint value)
    {
        if (_ioctlHandle == InvalidHandle) return false;
        Array.Clear(_ioctlBuf, 0, _ioctlBuf.Length);
        BitConverter.GetBytes(pciOffset).CopyTo(_ioctlBuf, 0);
        BitConverter.GetBytes(value).CopyTo(_ioctlBuf, 4);
        return DeviceIoControl(_ioctlHandle, IoctlWritePci, _ioctlBuf, 16, _ioctlBuf, 16, out _, IntPtr.Zero);
    }

    private bool ReadAmdSmnUnlocked(uint smnAddr, out uint value)
    {
        value = 0;
        if (!ReadPciDwordUnlocked(AmdSmnIndexReg, out uint origIdx)) return false;
        try
        {
            if (!WritePciDwordUnlocked(AmdSmnIndexReg, smnAddr)) return false;
            return ReadPciDwordUnlocked(AmdSmnDataReg, out value);
        }
        finally
        {
            // 还原 SMN 索引寄存器，避免干扰系统其他 SMN 访问
            WritePciDwordUnlocked(AmdSmnIndexReg, origIdx);
        }
    }

    /// <summary>
    /// 按本机 SSDG TZ01 AML 与 AMD Family 19h 规范解码 SMN 0x00059800（THM_TCON_CUR_TMP）温度。
    /// 当 bit19(rangeSel)==1 或 bits[17:16](tjSel)==3 时（即 !(tjSel != 3 &amp;&amp; rangeSel == 0)）减去 49.0°C。
    /// </summary>
    public static double? DecodeAmdSmnTempC(uint raw59800, bool quarterDegreeStep)
    {
        if (raw59800 == 0 || raw59800 == uint.MaxValue) return null;
        double step = quarterDegreeStep ? 0.25 : 0.125;
        double tempC = ((raw59800 >> 21) & 0x7FFu) * step;
        uint tjSel = (raw59800 >> 16) & 0x03u;
        uint rangeSel = (raw59800 >> 19) & 0x01u;
        if (!(tjSel != 3u && rangeSel == 0u))
        {
            tempC -= 49.0;
        }
        if (tempC < 10.0 || tempC > 125.0) return null;
        return tempC;
    }

    /// <summary>
    /// 直接通过 \\.\ACPIDriver 的 PCIe ECAM/SMN 通道读取 AMD CPU 实时硅片温度（0.125°C 精度，&lt;0.5ms），
    /// 彻底绕过 Windows ACPI.sys 对 MSAcpi_ThermalZoneTemperature 的 30 秒内核缓存。
    /// 属纯只读遥测（即时还原索引窗口），不受 EC 写锁限制。
    /// </summary>
    public bool TryReadAmdCpuTempC(out double tempC)
    {
        tempC = 0;
        lock (_busLock)
        {
            if (!EnsureConnected() || _ioctlHandle == InvalidHandle) return false;

            if (!_amdSmnProbed)
            {
                _amdSmnProbed = true;
                if (!ReadPciDwordUnlocked(0x00u, out uint vidDid) || (ushort)(vidDid & 0xFFFFu) != AmdVendorId)
                {
                    _amdSmnSupported = false;
                    return false;
                }

                _amdSmnQuarterStep = ReadAmdSmnUnlocked(AmdSmnStepCtrlAddr, out uint stepReg)
                    && ((stepReg >> 11) & 1u) != 0;
                _amdSmnSupported = true;
            }

            if (!_amdSmnSupported) return false;
            if (!ReadAmdSmnUnlocked(AmdSmnTctlAddr, out uint raw)) return false;

            double? decoded = DecodeAmdSmnTempC(raw, _amdSmnQuarterStep);
            if (!decoded.HasValue) return false;
            tempC = Math.Round(decoded.Value, 1);
            return true;
        }
    }

    /// <summary>
    /// 通过 \\.\ACPIDriver IOCTL 直驱 DSDT 核准的 EC 邮箱（0x048A..0x048E）读取扩展寄存器（如 0x1800..0x18FF），
    /// 绕过 BIOS WKBC/RKBC 中硬编码的 Sleep(60ms)；未连接 IOCTL 时自动回退至 WMI 通道。
    /// </summary>
    public bool TryReadByteExtended(ushort addr, out byte value)
    {
        value = 0;
        bool useWmiFallback = false;
        lock (_busLock)
        {
            if (EnsureConnected() && _ioctlHandle != InvalidHandle)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                byte ctrl = 0;
                while (sw.ElapsedMilliseconds < 50)
                {
                    if (!ReadByteIoctlUnlocked(EcRegisterMap.EcMailboxCtrl, out ctrl))
                    {
                        useWmiFallback = true;
                        break;
                    }
                    if ((ctrl & EcRegisterMap.EcMailboxBusyBit) == 0) break;
                    Thread.SpinWait(200);
                }

                if (!useWmiFallback)
                {
                    try
                    {
                        if (!WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxCtrl, EcRegisterMap.EcMailboxBusyBit))
                            return false;
                        WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxAddrLow, (byte)(addr & 0xFF));
                        WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxAddrHigh, (byte)(addr >> 8));
                        WriteByteIoctlUnlocked(
                            EcRegisterMap.EcMailboxCtrl,
                            (byte)(EcRegisterMap.EcMailboxBusyBit | EcRegisterMap.EcMailboxReadBit));

                        bool ready = false;
                        while (sw.ElapsedMilliseconds < 100)
                        {
                            if (!ReadByteIoctlUnlocked(EcRegisterMap.EcMailboxCtrl, out ctrl)) break;
                            if ((ctrl & EcRegisterMap.EcMailboxReadyBit) != 0)
                            {
                                ready = true;
                                break;
                            }
                            Thread.SpinWait(100);
                        }

                        if (!ready) return false;
                        return ReadByteIoctlUnlocked(EcRegisterMap.EcMailboxDataLow, out value);
                    }
                    finally
                    {
                        // 必须清除 BFLG 与 DRDY，避免阻塞系统其他 ACPI WMI 访问
                        WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxCtrl, 0x00);
                    }
                }
            }
            else
            {
                useWmiFallback = true;
            }
        }

        return useWmiFallback && TryReadByteWmi(addr, out value);
    }

    /// <summary>
    /// 通过 \\.\ACPIDriver IOCTL 直驱 DSDT 核准的 EC 邮箱（0x048A..0x048E）写入扩展寄存器（如 0x1803/0x1805/0x1808），
    /// 实测单通道 ~4.9ms（202 FPS）、三通道全帧 ~15.1ms（66.4 FPS），比 WMI 快 26× 以上；未连接 IOCTL 时回退至 WMI。
    /// </summary>
    public bool TryWriteByteExtended(ushort addr, byte value, string reason)
    {
        if (!SafetyGuard.IsEcWriteUnlocked)
        {
            RingLogger.Default.Warn("EC", $"[安全锁拦截] 跳过扩展写入 0x{addr:X4} = 0x{value:X2}（{reason}）");
            return false;
        }

        bool useWmiFallback = false;
        lock (_busLock)
        {
            if (EnsureConnected() && _ioctlHandle != InvalidHandle)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                byte ctrl = 0;
                while (sw.ElapsedMilliseconds < 50)
                {
                    if (!ReadByteIoctlUnlocked(EcRegisterMap.EcMailboxCtrl, out ctrl))
                    {
                        useWmiFallback = true;
                        break;
                    }
                    if ((ctrl & EcRegisterMap.EcMailboxBusyBit) == 0) break;
                    Thread.SpinWait(200);
                }

                if (!useWmiFallback)
                {
                    try
                    {
                        if (!WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxCtrl, EcRegisterMap.EcMailboxBusyBit))
                            return false;
                        WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxAddrLow, (byte)(addr & 0xFF));
                        WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxAddrHigh, (byte)(addr >> 8));
                        WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxDataLow, value);
                        WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxDataHigh, 0x00);
                        WriteByteIoctlUnlocked(
                            EcRegisterMap.EcMailboxCtrl,
                            (byte)(EcRegisterMap.EcMailboxBusyBit | EcRegisterMap.EcMailboxWriteBit));

                        while (sw.ElapsedMilliseconds < 100)
                        {
                            if (!ReadByteIoctlUnlocked(EcRegisterMap.EcMailboxCtrl, out ctrl)) break;
                            if ((ctrl & EcRegisterMap.EcMailboxReadyBit) != 0)
                            {
                                return true;
                            }
                            Thread.SpinWait(100);
                        }
                        return false;
                    }
                    finally
                    {
                        // 必须清除 BFLG 与 DRDY，避免遗留锁位导致 ACPI WMI 返回 0xFE
                        WriteByteIoctlUnlocked(EcRegisterMap.EcMailboxCtrl, 0x00);
                    }
                }
            }
            else
            {
                useWmiFallback = true;
            }
        }

        return useWmiFallback && TryWriteByteWmi(addr, value, reason);
    }

    public void Dispose()
    {
        ResetConnection();
    }
}
