using System.Diagnostics;
using System.Runtime.InteropServices;
using MechControl.Core.Logging;
using MechControl.Core.Models;
using MechControl.Core.Services;
using MechControl.Hardware.Ec;

namespace MechControl.Hardware.Keyboard;

public enum KeyboardDriverMode
{
    FastRegister50,
    DirectPwm200
}

public sealed record KeyboardHardwareProbeResult(
    bool Available,
    bool IsSupported,
    int HardwareBrightnessLevel,
    RgbColor BootDefaultColor,
    string TransportName);

/// <summary>
/// 本机单区 EC RGB 键盘控制器：
/// - 启动时自动实机探测 ITE EC 直接硬件 PWM 寄存器（0x1803/0x1805/0x1808，0..200 级灰阶），
///   并通过 \\.\ACPIDriver IOCTL 直驱 EC 邮箱（0x048A..0x048E），绕过 BIOS WMI Sleep(60ms) 限制，
///   实测单通道最高 202 FPS、三通道全彩最高 66.4 FPS（目标锁定 60 FPS，无 0x0767 轮询卡顿）；
/// - 若驱动或固件不支持直接 PWM，无缝回退至 FastRegister50 模式。
/// 写入绝不持有高层 _ecIoLock，不会阻塞性能切档。
/// </summary>
public sealed class KeyboardRgbController : IDisposable
{
    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private readonly EcController _ec;
    private readonly object _hwCacheLock = new();
    private readonly SemaphoreSlim _configSignal = new(0, 1);

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private bool _highResTimerActive;

    private int _lastR50 = -1;
    private int _lastG50 = -1;
    private int _lastB50 = -1;
    private int _lastR200 = -1;
    private int _lastG200 = -1;
    private int _lastB200 = -1;
    private int _lastHwLevel = -1;
    private bool _pwmEnsuredOn;
    private bool _pwmProbeAttempted;
    private int _pwmProbeFailures;
    private DateTime _lastPwmProbeRetryUtc = DateTime.MinValue;
    private DateTime _lastHealthCheckUtc = DateTime.MinValue;
    private RgbColor _lastPreview = new(0xFF, 0xFF, 0xFF);
    private bool _previewInitialized;
    private bool _forceReapply = true;
    private volatile bool _uiPreviewActive = true;

    public bool IsSupported { get; private set; }
    public string TransportName => _ec.Client.TransportName;
    public KeyboardDriverMode DriverMode { get; private set; } = KeyboardDriverMode.FastRegister50;
    public string DriverModeDescription => DriverMode == KeyboardDriverMode.DirectPwm200
        ? (_ec.Client.IsIoctlConnected ? "200 级直连 PWM" : "200 级 WMI PWM")
        : "50 级标准通道";

    private void SetHighResTimer(bool enable)
    {
        if (enable == _highResTimerActive) return;
        try
        {
            if (enable) timeBeginPeriod(1);
            else timeEndPeriod(1);
            _highResTimerActive = enable;
        }
        catch { }
    }

    public event Action<RgbColor>? PreviewColorChanged;

    public KeyboardRgbController(EcController ec)
    {
        _ec = ec;
    }

    /// <summary>控制是否向 UI 线程推送预览色（窗口隐藏到托盘时跳过无效 Dispatch）。</summary>
    public void SetUiPreviewActive(bool active)
    {
        _uiPreviewActive = active;
    }

    /// <summary>
    /// 只读探测单区 RGB 键盘支持位、当前硬件亮度档位与开机默认颜色。
    /// </summary>
    public KeyboardHardwareProbeResult ProbeHardware()
    {
        var client = _ec.Client;
        if (!client.TryReadByte(EcRegisterMap.SupportByte2, out byte sup2))
        {
            return new KeyboardHardwareProbeResult(false, false, 0, RgbColor.DefaultCyan, client.TransportName);
        }

        bool supported = (sup2 & EcRegisterMap.Support2RgbKeyboardBit) != 0;
        IsSupported = supported;

        int lvl = 4;
        if (client.TryReadByte(EcRegisterMap.SingleKblEnable, out byte kbl))
        {
            lvl = (kbl >> 5) & 0x07;
        }

        RgbColor defColor = RgbColor.DefaultCyan;
        if (client.TryReadByte(EcRegisterMap.RgbKbDefaultR, out byte dr) &&
            client.TryReadByte(EcRegisterMap.RgbKbDefaultG, out byte dg) &&
            client.TryReadByte(EcRegisterMap.RgbKbDefaultB, out byte db))
        {
            defColor = new RgbColor(
                (byte)Math.Clamp((int)Math.Round(dr * 255.0 / 50.0), 0, 255),
                (byte)Math.Clamp((int)Math.Round(dg * 255.0 / 50.0), 0, 255),
                (byte)Math.Clamp((int)Math.Round(db * 255.0 / 50.0), 0, 255));
        }

        return new KeyboardHardwareProbeResult(true, supported, lvl, defColor, client.TransportName);
    }

    /// <summary>
    /// 判定 EC 背光使能寄存器或硬件 PWM 通道是否发生漂移/被重置（供 2 秒自愈看门狗与单元测试复用）。
    /// </summary>
    public static bool IsHardwareBacklightDrifted(byte reg78c, byte hwR, byte hwG, byte hwB, byte expR, byte expG, byte expB)
    {
        int liveLvl = (reg78c >> 5) & 0x07;
        bool poweredOff = (reg78c & EcRegisterMap.SingleKblPowerOffBit) != 0;
        if (liveLvl != 4 || poweredOff) return true;

        bool expectLit = expR > 0 || expG > 0 || expB > 0;
        if (!expectLit) return false;

        // 目标非黑但硬件三通道全部归零，直接判定为被 EC/BIOS 灭灯重置
        if (hwR == 0 && hwG == 0 && hwB == 0) return true;

        // 任一通道与期望值偏差超过 12（约 6%）判定为漂移需重刷
        if (Math.Abs(hwR - expR) > 12 || Math.Abs(hwG - expG) > 12 || Math.Abs(hwB - expB) > 12)
            return true;

        return false;
    }

    /// <summary>
    /// 实机安全探测 0x1803/0x1805/0x1808 直接硬件 PWM 是否可持久写入（冷启动瞬时失败支持最多 4 次重试）。
    /// </summary>
    private void ProbeDirectPwmIfNeeded()
    {
        if (_pwmProbeAttempted || !SafetyGuard.IsEcWriteUnlocked) return;
        if (_pwmProbeFailures >= 4)
        {
            _pwmProbeAttempted = true;
            return;
        }
        if (_pwmProbeFailures > 0 && DateTime.UtcNow - _lastPwmProbeRetryUtc < TimeSpan.FromMilliseconds(1500))
        {
            return;
        }

        var client = _ec.Client;
        try
        {
            if (!client.TryReadByteExtended(EcRegisterMap.PwmRgbMaxImmediate, out byte maxPwm))
            {
                _pwmProbeFailures++;
                _lastPwmProbeRetryUtc = DateTime.UtcNow;
                RingLogger.Default.Warn("Keyboard", $"DirectPwm200 探测读取 0x1801 失败（第 {_pwmProbeFailures}/4 次），稍后重试。");
                DriverMode = KeyboardDriverMode.FastRegister50;
                return;
            }

            _pwmProbeAttempted = true;
            if (maxPwm != 0xC8)
            {
                RingLogger.Default.Info("Keyboard", $"DirectPwm200 探测未通过（0x1801=0x{maxPwm:X2}），保持 50 级通道。");
                DriverMode = KeyboardDriverMode.FastRegister50;
                return;
            }

            if (!client.TryReadByteExtended(EcRegisterMap.PwmRgbRedImmediate, out byte origR))
            {
                _pwmProbeAttempted = false;
                _pwmProbeFailures++;
                _lastPwmProbeRetryUtc = DateTime.UtcNow;
                DriverMode = KeyboardDriverMode.FastRegister50;
                return;
            }

            byte testVal = (byte)(origR >= 10 ? origR - 4 : origR + 4);
            if (!client.TryWriteByteExtended(EcRegisterMap.PwmRgbRedImmediate, testVal, "探测 DirectPwm200"))
            {
                _pwmProbeAttempted = false;
                _pwmProbeFailures++;
                _lastPwmProbeRetryUtc = DateTime.UtcNow;
                DriverMode = KeyboardDriverMode.FastRegister50;
                return;
            }

            Thread.Sleep(160);
            bool okRead = client.TryReadByteExtended(EcRegisterMap.PwmRgbRedImmediate, out byte readBack);
            client.TryWriteByteExtended(EcRegisterMap.PwmRgbRedImmediate, origR, "恢复 DirectPwm200 探测值");

            if (okRead && readBack == testVal)
            {
                DriverMode = KeyboardDriverMode.DirectPwm200;
                string via = client.IsIoctlConnected ? "IOCTL 直连邮箱 · 60 FPS 目标" : "WMI 通道";
                RingLogger.Default.Info("Keyboard", $"已启用 DirectPwm200 高刷键盘背光模式（0x1803/0x1805/0x1808，200 级灰阶，{via}）。");
            }
            else
            {
                DriverMode = KeyboardDriverMode.FastRegister50;
                RingLogger.Default.Info("Keyboard", $"DirectPwm200 被 EC 覆盖（读回=0x{readBack:X2}，预期=0x{testVal:X2}），回退 50 级通道。");
            }
        }
        catch (Exception ex)
        {
            _pwmProbeFailures++;
            _lastPwmProbeRetryUtc = DateTime.UtcNow;
            DriverMode = KeyboardDriverMode.FastRegister50;
            RingLogger.Default.Warn("Keyboard", $"DirectPwm200 探测异常（第 {_pwmProbeFailures}/4 次）：{ex.Message}");
        }
    }

    public bool ReadHardwareBrightnessLevel(out int level0To4)
    {
        level0To4 = 4;
        if (!_ec.Client.TryReadByte(EcRegisterMap.SingleKblEnable, out byte kbl))
        {
            return false;
        }
        level0To4 = Math.Clamp((kbl >> 5) & 0x07, 0, 4);
        return true;
    }

    /// <summary>
    /// 清空硬件差分缓存（睡眠/休眠唤醒或解锁写锁后强制重下发当前光效）。
    /// </summary>
    public void InvalidateHardwareCache()
    {
        lock (_hwCacheLock)
        {
            _lastR50 = -1;
            _lastG50 = -1;
            _lastB50 = -1;
            _lastR200 = -1;
            _lastG200 = -1;
            _lastB200 = -1;
            _lastHwLevel = -1;
            _pwmEnsuredOn = false;
            _forceReapply = true;
            _lastHealthCheckUtc = DateTime.MinValue;
        }
        NotifyConfigChanged();
    }

    public void NotifyConfigChanged()
    {
        lock (_hwCacheLock)
        {
            _forceReapply = true;
        }
        try
        {
            if (_configSignal.CurrentCount == 0)
            {
                _configSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // 已有待处理信号
        }
    }

    /// <summary>
    /// 将单帧线性 RGB（0.0~1.0）写入硬件（自动适配 DirectPwm200 高刷或 FastRegister50 回退）。
    /// </summary>
    public bool ApplyLinearFrameToHardware(RgbLinear linear, bool turnOffHardwareLevel, bool isStatic)
    {
        if (!SafetyGuard.IsEcWriteUnlocked)
        {
            return false;
        }

        if (!_pwmProbeAttempted && !turnOffHardwareLevel)
        {
            ProbeDirectPwmIfNeeded();
        }

        bool isOff = turnOffHardwareLevel || (linear.R <= 0.001 && linear.G <= 0.001 && linear.B <= 0.001);
        if (isOff)
        {
            return ApplyOffToHardware();
        }

        if (DriverMode == KeyboardDriverMode.DirectPwm200)
        {
            return ApplyDirectPwm200(linear, isStatic);
        }

        return ApplyFastRegister50(linear.ToRgbColor());
    }

    /// <summary>兼容 8-bit RgbColor 调用入口。</summary>
    public bool ApplyStaticOrFrameToHardware(RgbColor color, bool turnOffHardwareLevel)
        => ApplyLinearFrameToHardware(KeyboardEffectMath.ToLinear(color), turnOffHardwareLevel, isStatic: true);

    private bool ApplyOffToHardware()
    {
        bool needOff;
        lock (_hwCacheLock)
        {
            needOff = _lastHwLevel != 0 || _forceReapply;
        }
        if (!needOff) return true;

        var client = _ec.Client;
        bool ok = true;
        if (DriverMode == KeyboardDriverMode.DirectPwm200)
        {
            ok &= client.TryWriteByteExtended(EcRegisterMap.PwmRgbRedImmediate, 0, "PWM-R 归零");
            ok &= client.TryWriteByteExtended(EcRegisterMap.PwmRgbGreenImmediate, 0, "PWM-G 归零");
            ok &= client.TryWriteByteExtended(EcRegisterMap.PwmRgbBlueImmediate, 0, "PWM-B 归零");
        }

        // 关闭背光时严禁向 0x0769~0x076B 写入 (0,0,0)（EC 会将其视为恢复默认青色！）
        ok &= WriteBrightnessWithApply(client, 0);

        if (ok)
        {
            lock (_hwCacheLock)
            {
                _lastHwLevel = 0;
                _lastR200 = 0;
                _lastG200 = 0;
                _lastB200 = 0;
                _pwmEnsuredOn = false;
                _forceReapply = false;
            }
        }
        return ok;
    }

    private bool ApplyDirectPwm200(RgbLinear linear, bool isStatic)
    {
        var client = _ec.Client;
        byte r200 = KeyboardEffectMath.ScaleToPwm200(linear.R);
        byte g200 = KeyboardEffectMath.ScaleToPwm200(linear.G);
        byte b200 = KeyboardEffectMath.ScaleToPwm200(linear.B);
        if (r200 == 0 && g200 == 0 && b200 == 0)
        {
            if (linear.R >= linear.G && linear.R >= linear.B) r200 = 1;
            else if (linear.G >= linear.R && linear.G >= linear.B) g200 = 1;
            else b200 = 1;
        }

        bool needEnable;
        bool force;
        int prevR, prevG, prevB;
        DateTime lastCheck;
        lock (_hwCacheLock)
        {
            needEnable = !_pwmEnsuredOn || _lastHwLevel != 4;
            force = _forceReapply;
            prevR = _lastR200;
            prevG = _lastG200;
            prevB = _lastB200;
            lastCheck = _lastHealthCheckUtc;
        }

        // 每 2 秒执行一次轻量级 EC 背光状态自愈巡检（防止冷启动后期或 EC 自动灭灯重置 0x078C / PWM）
        // 必须与上一帧已实际写入硬件的 prevR/prevG/prevB 对比，而非尚未写入的当前帧，避免动态光效误触发
        if (!needEnable && prevR >= 0 && prevG >= 0 && prevB >= 0 && (DateTime.UtcNow - lastCheck >= TimeSpan.FromSeconds(2)))
        {
            lock (_hwCacheLock) { _lastHealthCheckUtc = DateTime.UtcNow; }
            if (client.TryReadByte(EcRegisterMap.SingleKblEnable, out byte live8c) &&
                client.TryReadByteExtended(EcRegisterMap.PwmRgbRedImmediate, out byte hwR) &&
                client.TryReadByteExtended(EcRegisterMap.PwmRgbGreenImmediate, out byte hwG) &&
                client.TryReadByteExtended(EcRegisterMap.PwmRgbBlueImmediate, out byte hwB))
            {
                byte expR = (byte)Math.Clamp(prevR, 0, 200);
                byte expG = (byte)Math.Clamp(prevG, 0, 200);
                byte expB = (byte)Math.Clamp(prevB, 0, 200);
                if (IsHardwareBacklightDrifted(live8c, hwR, hwG, hwB, expR, expG, expB))
                {
                    RingLogger.Default.Info("Keyboard",
                        $"检测到 EC 背光状态漂移（0x078C=0x{live8c:X2}, PWM={hwR}/{hwG}/{hwB}，预期={expR}/{expG}/{expB}），自动重新点亮。");
                    needEnable = true;
                    force = true;
                }
            }
        }

        // 首次开启、自愈重连、唤醒恢复或静态持久化时，严格按序使能硬件通道并回读校验 0x078C
        if (needEnable || (isStatic && force))
        {
            var c = linear.ToRgbColor();
            byte r50 = KeyboardEffectMath.ScaleToEcLevel(c.R);
            byte g50 = KeyboardEffectMath.ScaleToEcLevel(c.G);
            byte b50 = KeyboardEffectMath.ScaleToEcLevel(c.B);
            if (r50 == 0 && g50 == 0 && b50 == 0)
            {
                if (r200 >= g200 && r200 >= b200) r50 = 1;
                else if (g200 >= r200 && g200 >= b200) g50 = 1;
                else b50 = 1;
            }

            EnsureDirectPwmChannelEnabled(client, r50, g50, b50);

            lock (_hwCacheLock)
            {
                _pwmEnsuredOn = true;
                _lastHwLevel = 4;
                _lastR50 = r50;
                _lastG50 = g50;
                _lastB50 = b50;
                _lastHealthCheckUtc = DateTime.UtcNow;
            }
            // 触发 0x0767 会覆盖 PWM，强制后续写入精确 200 级值
            force = true;
        }

        bool needR = force || r200 != prevR;
        bool needG = force || g200 != prevG;
        bool needB = force || b200 != prevB;
        if (!needR && !needG && !needB)
        {
            return true;
        }

        bool ok = true;
        if (needR) ok &= client.TryWriteByteExtended(EcRegisterMap.PwmRgbRedImmediate, r200, "PWM-R");
        if (needG) ok &= client.TryWriteByteExtended(EcRegisterMap.PwmRgbGreenImmediate, g200, "PWM-G");
        if (needB) ok &= client.TryWriteByteExtended(EcRegisterMap.PwmRgbBlueImmediate, b200, "PWM-B");

        if (ok)
        {
            lock (_hwCacheLock)
            {
                _lastR200 = r200;
                _lastG200 = g200;
                _lastB200 = b200;
                _forceReapply = false;
            }
        }
        return ok;
    }

    private bool ApplyFastRegister50(RgbColor color)
    {
        var client = _ec.Client;
        byte r50 = KeyboardEffectMath.ScaleToEcLevel(color.R);
        byte g50 = KeyboardEffectMath.ScaleToEcLevel(color.G);
        byte b50 = KeyboardEffectMath.ScaleToEcLevel(color.B);

        if (r50 == 0 && g50 == 0 && b50 == 0)
        {
            if (color.R >= color.G && color.R >= color.B) r50 = 1;
            else if (color.G >= color.R && color.G >= color.B) g50 = 1;
            else b50 = 1;
        }

        int prevR, prevG, prevB, prevLvl;
        bool force;
        lock (_hwCacheLock)
        {
            prevR = _lastR50;
            prevG = _lastG50;
            prevB = _lastB50;
            prevLvl = _lastHwLevel;
            force = _forceReapply;
        }

        bool needR = force || r50 != prevR;
        bool needG = force || g50 != prevG;
        bool needB = force || b50 != prevB;
        bool needColorTrigger = needR || needG || needB;
        bool needLevelSync = force || prevLvl != 4;
        if (!needLevelSync && !needColorTrigger) return true;

        // 非阻塞检查：若 EC 仍在消费上一帧 Bit5，则跳过本帧避免撕裂或盲目 Sleep
        if (needColorTrigger && !force && client.TryReadByte(EcRegisterMap.TriggerByte, out byte trig) &&
            (trig & EcRegisterMap.TriggerRgbKeyboardBit) != 0)
        {
            return false;
        }

        bool ok = true;
        if (needColorTrigger)
        {
            if (needR) ok &= client.TryWriteByte(EcRegisterMap.RgbKbLevelR, r50, "键盘 RGB-R");
            if (needG) ok &= client.TryWriteByte(EcRegisterMap.RgbKbLevelG, g50, "键盘 RGB-G");
            if (needB) ok &= client.TryWriteByte(EcRegisterMap.RgbKbLevelB, b50, "键盘 RGB-B");
            ok &= TriggerColorApply(client);
        }

        if (!needLevelSync && client.TryReadByte(EcRegisterMap.SingleKblEnable, out byte live8c))
        {
            int liveLvl = (live8c >> 5) & 0x07;
            if (liveLvl != 4 || (live8c & EcRegisterMap.SingleKblPowerOffBit) != 0)
            {
                needLevelSync = true;
            }
        }

        if (needLevelSync)
        {
            ok &= WriteBrightnessWithApply(client, 4);
        }

        if (ok)
        {
            lock (_hwCacheLock)
            {
                _lastR50 = r50;
                _lastG50 = g50;
                _lastB50 = b50;
                _lastHwLevel = 4;
                _forceReapply = false;
            }
        }
        return ok;
    }

    private static bool TriggerColorApply(EcWmiClient client)
    {
        byte cur767 = 0;
        client.TryReadByte(EcRegisterMap.TriggerByte, out cur767);
        byte next767 = (byte)((cur767 & ~EcRegisterMap.TriggerRgbKeyboardRainbowBit) | EcRegisterMap.TriggerRgbKeyboardBit);
        return client.TryWriteByte(EcRegisterMap.TriggerByte, next767, "触发键盘 RGB 更新");
    }

    private static void WaitTriggerConsumed(EcWmiClient client, int maxWaitMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            if (!client.TryReadByte(EcRegisterMap.TriggerByte, out byte trg)) return;
            if ((trg & EcRegisterMap.TriggerRgbKeyboardBit) == 0) return;
            Thread.Sleep(5);
        }
    }

    private static void EnsureDirectPwmChannelEnabled(EcWmiClient client, byte r50, byte g50, byte b50)
    {
        client.TryWriteByte(EcRegisterMap.RgbKbLevelR, r50, "基准 RGB-R");
        client.TryWriteByte(EcRegisterMap.RgbKbLevelG, g50, "基准 RGB-G");
        client.TryWriteByte(EcRegisterMap.RgbKbLevelB, b50, "基准 RGB-B");

        // 先清 PowerOff 并设为 4 档亮度，等待 ApplyBit 清零，再触发 RGB 更新，避免冷启动顺序竞态
        WriteBrightnessWithApply(client, 4);
        WaitBrightnessApplyConsumed(client, maxWaitMs: 80);

        TriggerColorApply(client);
        WaitTriggerConsumed(client, maxWaitMs: 120);

        // 回读验证 0x078C：若档位未达 4 或 PowerOff 位仍被置位，立即补发一次
        if (client.TryReadByte(EcRegisterMap.SingleKblEnable, out byte live8c))
        {
            int liveLvl = (live8c >> 5) & 0x07;
            if (liveLvl != 4 || (live8c & EcRegisterMap.SingleKblPowerOffBit) != 0)
            {
                WriteBrightnessWithApply(client, 4);
                WaitBrightnessApplyConsumed(client, maxWaitMs: 40);
            }
        }
    }

    private static void WaitBrightnessApplyConsumed(EcWmiClient client, int maxWaitMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            if (!client.TryReadByte(EcRegisterMap.SingleKblEnable, out byte kbl)) return;
            if ((kbl & EcRegisterMap.SingleKblApplyBit) == 0) return;
            Thread.Sleep(5);
        }
    }

    private static bool WriteBrightnessWithApply(EcWmiClient client, int level0To4)
    {
        byte cur8c = 0;
        client.TryReadByte(EcRegisterMap.SingleKblEnable, out cur8c);
        int clamped = Math.Clamp(level0To4, 0, 4);
        byte next8c = (byte)((cur8c & EcRegisterMap.SingleKblPreserveMask) | (clamped << 5) | EcRegisterMap.SingleKblApplyBit);
        return client.TryWriteByte(EcRegisterMap.SingleKblEnable, next8c, $"键盘背光档位={clamped}");
    }

    /// <summary>
    /// 将指定颜色写入 EC 开机默认 RGB 寄存器（0x076C~0x076E）并立即生效。
    /// </summary>
    public bool SaveBootDefaultColor(RgbColor color)
    {
        SafetyGuard.EnsureEcWriteAllowed("保存键盘开机默认背光色");

        byte r50 = KeyboardEffectMath.ScaleToEcLevel(color.R);
        byte g50 = KeyboardEffectMath.ScaleToEcLevel(color.G);
        byte b50 = KeyboardEffectMath.ScaleToEcLevel(color.B);
        if (r50 == 0 && g50 == 0 && b50 == 0)
        {
            r50 = 1;
            g50 = 1;
            b50 = 1;
        }

        var client = _ec.Client;
        bool ok = true;
        ok &= client.TryWriteByte(EcRegisterMap.RgbKbDefaultR, r50, "键盘默认 RGB-R", logEachByte: true);
        Thread.Sleep(3);
        ok &= client.TryWriteByte(EcRegisterMap.RgbKbDefaultG, g50, "键盘默认 RGB-G", logEachByte: true);
        Thread.Sleep(3);
        ok &= client.TryWriteByte(EcRegisterMap.RgbKbDefaultB, b50, "键盘默认 RGB-B", logEachByte: true);

        lock (_hwCacheLock) { _forceReapply = true; }
        ok &= ApplyStaticOrFrameToHardware(color, turnOffHardwareLevel: false);

        if (ok)
        {
            RingLogger.Default.Info("Keyboard", $"已保存开机默认背光色：{color.ToHex()}（EC {r50}/{g50}/{b50}）");
        }
        return ok;
    }

    /// <summary>
    /// 启动高刷轻量级键盘光效后台循环（DirectPwm200 下 50 FPS；FastRegister50 下 40 FPS 就绪轮询；静态模式 250 ms 低功耗等待）。
    /// </summary>
    public void StartEffectLoop(
        Func<KeyboardLightingConfig> configProvider,
        Func<KeyboardEffectInputs> inputProvider,
        Func<bool> canWriteHardware)
    {
        StopEffectLoop();
        _loopCts = new CancellationTokenSource();
        var token = _loopCts.Token;

        _loopTask = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            var frameSw = new Stopwatch();
            while (!token.IsCancellationRequested)
            {
                frameSw.Restart();
                bool isDynamic = false;
                try
                {
                    var cfg = configProvider();
                    var baseInput = inputProvider();
                    var input = baseInput with { ElapsedSeconds = sw.Elapsed.TotalSeconds };
                    var linear = KeyboardEffectMath.ComputeFrameLinear(cfg, input);
                    var frame = linear.ToRgbColor();

                    bool offMode = !cfg.Enabled || cfg.Effect == KeyboardEffectMode.Off;
                    bool isStatic = !offMode && cfg.Effect == KeyboardEffectMode.Static;
                    isDynamic = !offMode && !isStatic;

                    if (_uiPreviewActive && (!_previewInitialized || frame != _lastPreview))
                    {
                        _previewInitialized = true;
                        _lastPreview = frame;
                        PreviewColorChanged?.Invoke(frame);
                    }

                    if (canWriteHardware())
                    {
                        ApplyLinearFrameToHardware(linear, turnOffHardwareLevel: offMode, isStatic: isStatic);
                    }
                }
                catch (Exception ex)
                {
                    RingLogger.Default.Warn("Keyboard", $"光效帧更新异常：{ex.Message}");
                }

                try
                {
                    bool highRate = isDynamic && DriverMode == KeyboardDriverMode.DirectPwm200;
                    SetHighResTimer(highRate);
                    int targetMs = isDynamic
                        ? (DriverMode == KeyboardDriverMode.DirectPwm200 ? 16 : 25)
                        : 250;
                    int remainMs = targetMs - (int)frameSw.ElapsedMilliseconds;
                    if (remainMs > 0)
                    {
                        await _configSignal.WaitAsync(remainMs, token);
                    }
                    else
                    {
                        // 帧耗时已达到硬件极限（如三通道全变 ~15ms），仅做极短让步避免空转
                        await _configSignal.WaitAsync(1, token);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            SetHighResTimer(false);
        }, token);
    }

    public void StopEffectLoop()
    {
        if (_loopCts == null) return;
        try
        {
            _loopCts.Cancel();
            _loopTask?.Wait(500);
        }
        catch { }
        finally
        {
            SetHighResTimer(false);
            _loopCts.Dispose();
            _loopCts = null;
            _loopTask = null;
        }
    }

    public void Dispose()
    {
        StopEffectLoop();
        SetHighResTimer(false);
        _configSignal.Dispose();
    }
}
