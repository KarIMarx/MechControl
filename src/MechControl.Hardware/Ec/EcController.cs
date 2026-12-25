using System.Diagnostics;
using System.Management;
using Microsoft.Win32;
using MechControl.Core.Logging;
using MechControl.Core.Models;
using MechControl.Core.Services;

namespace MechControl.Hardware.Ec;

public sealed class EcFanReadout
{
    public bool Available { get; set; }
    public byte CpuRpmB1 { get; set; }
    public byte CpuRpmB2 { get; set; }
    public byte GpuRpmB1 { get; set; }
    public byte GpuRpmB2 { get; set; }
    public int CpuRpmBigEndian => (CpuRpmB1 << 8) | CpuRpmB2;
    public int GpuRpmBigEndian => (GpuRpmB1 << 8) | GpuRpmB2;
    public int CpuRpmLittleEndian => (CpuRpmB2 << 8) | CpuRpmB1;
    public int GpuRpmLittleEndian => (GpuRpmB2 << 8) | GpuRpmB1;
    public byte CpuDutyRaw { get; set; }
    public byte GpuDutyRaw { get; set; }

    // 经本机实测核准：双风扇 RPM 均为大端 16 位（CPU: 0x0464高/0x0465低，GPU: 0x046C高/0x046B低）
    public int CpuRpmBest => CpuRpmBigEndian;
    public int GpuRpmBest => GpuRpmBigEndian;

    // 经本机实测核准：Duty 原始值范围为 0~200（步进 0.5%）
    public int CpuDutyPercent => DecodeDutyRaw(CpuDutyRaw);
    public int GpuDutyPercent => DecodeDutyRaw(GpuDutyRaw);

    public static int DecodeDutyRaw(byte raw) => Math.Clamp((int)Math.Round(raw / 2.0), 0, 100);
}

public sealed class EcBatteryReadout
{
    public bool Available { get; set; }
    public byte? Rsoc { get; set; }
    public byte? PowerSource { get; set; }
    public int? CycleCount { get; set; }
    public int? TemperatureRaw { get; set; }
    public double? TemperatureC { get; set; }
    public int? DesignCapMah { get; set; }
    public int? DesignVoltageMv { get; set; }
    public int? DesignCapacityMWh => (DesignCapMah is > 0 && DesignVoltageMv is > 0)
        ? (int)Math.Round(DesignCapMah.Value * (double)DesignVoltageMv.Value / 1000.0)
        : null;
    public int? RemainingCapMah { get; set; }
    public int? VoltageMv { get; set; }
    public int? FullChargeCapacityMWh => (RemainingCapMah is > 0 && DesignVoltageMv is > 0 && Rsoc == 100)
        ? (int)Math.Round(RemainingCapMah.Value * (double)DesignVoltageMv.Value / 1000.0)
        : null;

    /// <summary>EC 电池温度为小端 16 位 0.1K（实测 0x0BC2=3010 => 27.9°C）。</summary>
    public static double DecodeTemperatureC(int rawTenthsKelvin)
        => Math.Round(rawTenthsKelvin / 10.0 - 273.15, 1);
}

public sealed record EcLivePowerReadout(
    bool Available,
    int SplW,
    int SpptW,
    int FpptW,
    int TccC,
    bool TccEnabled,
    int GpuCtgpW,
    bool CtgpEnabled,
    int GpuDbW,
    bool DbEnabled,
    bool RamFanEnabled,
    bool FanBoostActive)
{
    public string Summary => !Available
        ? "当前硬件：未读取（需管理员权限）"
        : $"当前硬件：CPU {SplW}/{SpptW}/{FpptW}W · {TccC}°C{(TccEnabled ? "" : "(关)")} | GPU {GpuCtgpW}W{(DbEnabled ? $"+{GpuDbW}W DB" : "")} | {(FanBoostActive ? "强冷" : RamFanEnabled ? "自定义风扇" : "自动风扇")}";
}

public sealed record EcPowerLimitBytes(
    byte Spl,
    byte Sppt,
    byte Fppt,
    byte TccByte,
    byte CtgpDbCtrl,
    byte CtgpDelta,
    byte DbTotalPowerTarget,
    byte DbWatts);

/// <summary>
/// 高层 EC 硬件控制器：提供双风扇遥测、版本查询、RamFan1.5 自定义曲线与功耗墙编解码及受控写入。
/// 所有字节编码已与本机 Mode4_Profile1 / Mode4_Profile2 / M4T1.json 实测 100% 核准。
/// </summary>
public sealed class EcController : IDisposable
{
    private readonly EcWmiClient _client;
    private readonly object _cacheLock = new();
    private byte[]? _lastKnownRamFanBlock;
    private readonly Dictionary<ushort, byte> _lastKnownRegs = new();

    public EcController(EcWmiClient? client = null)
    {
        _client = client ?? new EcWmiClient();
    }

    public EcWmiClient Client => _client;
    public bool IsConnected => _client.IsConnected;
    public string? LastError => _client.LastError;

    /// <summary>直读 AMD Ryzen SMN 0x00059800 实时硅片温度（绕过 ACPI.sys 30 秒缓存）。</summary>
    public bool TryReadAmdCpuTempC(out double tempC) => _client.TryReadAmdCpuTempC(out tempC);

    /// <summary>清空 EC 寄存器与 RamFan1.5 差分缓存（例如睡眠/休眠唤醒后强制重新下发）。</summary>
    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _lastKnownRamFanBlock = null;
            _lastKnownRegs.Clear();
        }
    }

    private void CacheReg(ushort addr, byte val)
    {
        lock (_cacheLock)
        {
            _lastKnownRegs[addr] = val;
        }
    }

    private bool WriteRegIfChanged(ushort addr, byte val, string label, ref int written)
    {
        lock (_cacheLock)
        {
            if (_lastKnownRegs.TryGetValue(addr, out byte prev) && prev == val)
            {
                return true;
            }
        }

        if (!_client.TryWriteByte(addr, val, label))
        {
            return false;
        }

        CacheReg(addr, val);
        written++;
        return true;
    }

    /// <summary>
    /// 优先从原厂注册表读取完整版本（如 1.46.0），其次从 WMI Win32_BIOS 读取 EC 主次版本（如 1.46）。
    /// </summary>
    public bool TryReadVersion(out string version)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OEM\GamingCenter2\MyFanTable", writable: false);
            string? regVer = key?.GetValue("EcVersion") as string;
            if (!string.IsNullOrWhiteSpace(regVer))
            {
                version = regVer.Trim();
                return true;
            }
        }
        catch { }

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT EmbeddedControllerMajorVersion, EmbeddedControllerMinorVersion FROM Win32_BIOS");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["EmbeddedControllerMajorVersion"] != null && obj["EmbeddedControllerMinorVersion"] != null)
                {
                    version = $"{obj["EmbeddedControllerMajorVersion"]}.{obj["EmbeddedControllerMinorVersion"]}";
                    return true;
                }
            }
        }
        catch { }

        if (_client.TryReadByte(EcRegisterMap.EcVersion, out byte v1) &&
            _client.TryReadByte(EcRegisterMap.EcSubVersion2, out byte v2))
        {
            version = $"raw:0x{v1:X2}.0x{v2:X2}";
            return true;
        }

        version = "N/A";
        return false;
    }

    public EcFanReadout ReadFans()
    {
        var r = new EcFanReadout();
        bool ok1 = _client.TryReadByte(EcRegisterMap.MainFanRpmByte1, out byte cb1);
        bool ok2 = _client.TryReadByte(EcRegisterMap.MainFanRpmByte2, out byte cb2);
        bool ok3 = _client.TryReadByte(EcRegisterMap.SecondFanRpmByte1, out byte gb1);
        bool ok4 = _client.TryReadByte(EcRegisterMap.SecondFanRpmByte2, out byte gb2);
        _client.TryReadByte(EcRegisterMap.MainFanLDuty, out byte cd);
        _client.TryReadByte(EcRegisterMap.MainFanRDuty, out byte gd);

        r.Available = ok1 && ok2 && ok3 && ok4;
        r.CpuRpmB1 = cb1;
        r.CpuRpmB2 = cb2;
        r.GpuRpmB1 = gb1;
        r.GpuRpmB2 = gb2;
        r.CpuDutyRaw = cd;
        r.GpuDutyRaw = gd;
        return r;
    }

    public EcBatteryReadout ReadBattery()
    {
        var r = new EcBatteryReadout();
        if (_client.TryReadByte(EcRegisterMap.BatteryRsoc, out byte rsoc)) { r.Rsoc = rsoc; r.Available = true; }
        if (_client.TryReadByte(EcRegisterMap.PowerSource, out byte ps)) r.PowerSource = ps;
        if (_client.TryReadByte(EcRegisterMap.BatteryCycleCountByte1, out byte c1) &&
            _client.TryReadByte(EcRegisterMap.BatteryCycleCountByte2, out byte c2))
        {
            r.CycleCount = (c2 << 8) | c1;
        }
        if (_client.TryReadByte(EcRegisterMap.BatteryTempByte1, out byte t1) &&
            _client.TryReadByte(EcRegisterMap.BatteryTempByte2, out byte t2))
        {
            int raw = (t2 << 8) | t1;
            r.TemperatureRaw = raw;
            if (raw > 2000 && raw < 4500)
            {
                r.TemperatureC = EcBatteryReadout.DecodeTemperatureC(raw);
            }
        }
        if (_client.TryReadByte(EcRegisterMap.BatteryDesignCapByte1, out byte d1) &&
            _client.TryReadByte(EcRegisterMap.BatteryDesignCapByte2, out byte d2))
        {
            r.DesignCapMah = (d2 << 8) | d1;
        }
        if (_client.TryReadByte(EcRegisterMap.BatteryDesignVoltByte1, out byte dv1) &&
            _client.TryReadByte(EcRegisterMap.BatteryDesignVoltByte2, out byte dv2))
        {
            r.DesignVoltageMv = (dv2 << 8) | dv1;
        }
        if (_client.TryReadByte(EcRegisterMap.BatteryRemainingCapByte1, out byte rc1) &&
            _client.TryReadByte(EcRegisterMap.BatteryRemainingCapByte2, out byte rc2))
        {
            r.RemainingCapMah = (rc2 << 8) | rc1;
        }
        if (_client.TryReadByte(EcRegisterMap.BatteryVoltageByte1, out byte v1) &&
            _client.TryReadByte(EcRegisterMap.BatteryVoltageByte2, out byte v2))
        {
            r.VoltageMv = (v2 << 8) | v1;
        }
        return r;
    }

    public bool TryReadWinKeyLocked(out bool locked)
    {
        locked = false;
        if (!_client.TryReadByte(EcRegisterMap.StatusByte, out byte status)) return false;
        locked = (status & EcRegisterMap.StatusWinLockBit) != 0;
        return true;
    }

    /// <summary>
    /// 只读查询当前 EC 中实际生效的 CPU/GPU 功耗墙、TCC、RamFan1.5 与强冷状态。
    /// </summary>
    public EcLivePowerReadout ReadLivePowerLimits()
    {
        if (!_client.TryReadByte(EcRegisterMap.Pl1Setting, out byte pl1) ||
            !_client.TryReadByte(EcRegisterMap.Pl2Setting, out byte pl2) ||
            !_client.TryReadByte(EcRegisterMap.Pl4Setting, out byte pl4) ||
            !_client.TryReadByte(EcRegisterMap.TccOffsetSetting, out byte tcc))
        {
            return new(false, 0, 0, 0, 0, false, 0, false, 0, false, false, false);
        }

        _client.TryReadByte(EcRegisterMap.CtgpDbCtrlByte, out byte ctrl);
        _client.TryReadByte(EcRegisterMap.CtgpValue, out byte ctgpDelta);
        _client.TryReadByte(EcRegisterMap.DbMaxTgpValue, out byte dbW);
        _client.TryReadByte(EcRegisterMap.ApOemByte6, out byte oem6);
        _client.TryReadByte(EcRegisterMap.FanControlByte, out byte fanCtl);

        lock (_cacheLock)
        {
            _lastKnownRegs[EcRegisterMap.Pl1Setting] = pl1;
            _lastKnownRegs[EcRegisterMap.Pl2Setting] = pl2;
            _lastKnownRegs[EcRegisterMap.Pl4Setting] = pl4;
            _lastKnownRegs[EcRegisterMap.TccOffsetSetting] = tcc;
            _lastKnownRegs[EcRegisterMap.CtgpDbCtrlByte] = ctrl;
            _lastKnownRegs[EcRegisterMap.CtgpValue] = ctgpDelta;
            _lastKnownRegs[EcRegisterMap.DbMaxTgpValue] = dbW;
            _lastKnownRegs[EcRegisterMap.ApOemByte6] = oem6;
            _lastKnownRegs[EcRegisterMap.FanControlByte] = fanCtl;
        }

        bool tccEn = (tcc & 0x80) != 0;
        int tccC = tcc & 0x7F;
        bool ctEn = (ctrl & 0x01) != 0;
        bool dbEn = (ctrl & 0x02) != 0;
        int totalCtgp = ctEn ? HardwareCapabilities.GpuDefaultTgp + ctgpDelta : HardwareCapabilities.GpuDefaultTgp;
        bool ramFan = (oem6 & EcRegisterMap.ApOemByte6RamFanEnableBit) != 0;
        bool boost = (fanCtl & EcRegisterMap.FanCtlFanBoost) != 0;

        return new(true, pl1, pl2, pl4, tccC, tccEn, totalCtgp, ctEn, dbW, dbEn, ramFan, boost);
    }

    /// <summary>
    /// 解码 RamFan 1.5 的 96 字节物理布局（0x0F00~0x0F5F）为 16 点应用模型。
    /// 实测偏移映射（100% 吻合本机 M4T1.json）：
    ///   Point[0].UpTemp = 0; Point[k].UpTemp = rawUp[k - 1] (k=1..15)
    ///   Point[k].DownTemp = (k &lt; 15) ? rawDown[k + 1] : 255（遇终止槽位强制 255）
    ///   Point[k].Duty = Round(rawDuty[k] / 2.0)
    /// </summary>
    public static FanCurveProfile DecodeRamFan1p5(byte[] rawBlock)
    {
        if (rawBlock.Length < 96)
        {
            throw new ArgumentException("RamFan1.5 数据块长度必须 >= 96 字节", nameof(rawBlock));
        }

        var cpu = DecodeSingleChannel(rawBlock, 0x00, 0x10, 0x20);
        var gpu = DecodeSingleChannel(rawBlock, 0x30, 0x40, 0x50);

        return new FanCurveProfile
        {
            Id = "ec_live",
            Name = "EC 当前实时曲线",
            CpuPoints = cpu,
            GpuPoints = gpu,
            CpuMaxActivePoints = cpu.Count(p => p.UpTemp < 255),
            GpuMaxActivePoints = gpu.Count(p => p.UpTemp < 255)
        };
    }

    private static List<FanCurvePoint> DecodeSingleChannel(byte[] raw, int upOffset, int downOffset, int dutyOffset)
    {
        var points = new List<FanCurvePoint>(FanCurveProfile.SlotCount);
        for (int k = 0; k < FanCurveProfile.SlotCount; k++)
        {
            int up = (k == 0) ? 0 : raw[upOffset + k - 1];
            int duty = EcFanReadout.DecodeDutyRaw(raw[dutyOffset + k]);
            int down;
            if (up >= 255)
            {
                down = 255;
            }
            else if (k < 15 && raw[upOffset + k] < 255)
            {
                down = raw[downOffset + k + 1];
            }
            else
            {
                down = 255;
            }
            points.Add(new FanCurvePoint(k, up, down, duty));
        }
        return points;
    }

    /// <summary>
    /// 编码 16 点应用模型为 RamFan 1.5 的 96 字节物理布局（0x0F00~0x0F5F）。
    ///   EC_Up[k]   = (k &lt; 15) ? Point[k + 1].UpTemp : 255
    ///   EC_Down[k] = (k == 0) ? 0 : Point[k - 1].DownTemp
    ///   EC_Duty[k] = Clamp(Point[k].Duty * 2, 0, 200)
    /// </summary>
    public static byte[] EncodeRamFan1p5(FanCurveProfile curve)
    {
        var raw = new byte[96];
        EncodeSingleChannel(curve.CpuPoints, raw, 0x00, 0x10, 0x20);
        EncodeSingleChannel(curve.GpuPoints, raw, 0x30, 0x40, 0x50);
        return raw;
    }

    private static void EncodeSingleChannel(IReadOnlyList<FanCurvePoint> points, byte[] raw, int upOffset, int downOffset, int dutyOffset)
    {
        for (int k = 0; k < FanCurveProfile.SlotCount; k++)
        {
            var cur = k < points.Count ? points[k] : new FanCurvePoint(k, 255, 255, 100);
            int ecUp = (k < 15 && k + 1 < points.Count) ? points[k + 1].UpTemp : 255;
            int ecDown = (k == 0) ? 0 : (k - 1 < points.Count ? points[k - 1].DownTemp : 255);
            int ecDuty = Math.Clamp(cur.Duty * 2, 0, 200);

            raw[upOffset + k] = (byte)Math.Clamp(ecUp, 0, 255);
            raw[downOffset + k] = (byte)Math.Clamp(ecDown, 0, 255);
            raw[dutyOffset + k] = (byte)ecDuty;
        }
    }

    /// <summary>
    /// 编码 CPU 功耗墙/TCC 与 GPU cTGP/Dynamic Boost 寄存器字节（已核准本机实测语义）。
    /// </summary>
    public static EcPowerLimitBytes EncodePowerLimitBytes(PerformanceProfile rawProfile)
    {
        var p = SafetyGuard.SanitizeProfile(rawProfile);

        // 0x0786: Bit7 = TCC 开关，低 7 位 = 目标温度墙 (°C)
        byte tccByte = (byte)(0x80 | (p.TccTargetC & 0x7F));

        // 0x0743: Bit0 = cTGP, Bit1 = DB, Bit2 = 功能控制总使能（任一开启即置位）
        byte ctrl = 0;
        if (p.ConfigurableTgpEnable) ctrl |= 0x01;
        if (p.DynamicBoostEnable) ctrl |= 0x02;
        if (ctrl != 0) ctrl |= 0x04;

        // 0x0744: 相对 DefaultTGP (65W) 的 cTGP 增量（如 90W -> 25）
        byte ctgpDelta = p.ConfigurableTgpEnable
            ? (byte)Math.Clamp(p.ConfigurableTgpW - HardwareCapabilities.GpuDefaultTgp, 0, 50)
            : (byte)0;

        // 0x0745 / 0x0746: DB 总功耗目标与 DB 增量瓦数
        byte dbTarget = p.DynamicBoostEnable ? (byte)255 : (byte)0;
        byte dbWatts = p.DynamicBoostEnable ? (byte)Math.Clamp(p.DynamicBoostW, 0, 25) : (byte)0;

        return new EcPowerLimitBytes(
            Spl: (byte)p.SplW,
            Sppt: (byte)p.SpptW,
            Fppt: (byte)p.FpptW,
            TccByte: tccByte,
            CtgpDbCtrl: ctrl,
            CtgpDelta: ctgpDelta,
            DbTotalPowerTarget: dbTarget,
            DbWatts: dbWatts);
    }

    public bool TryReadRamFanTable(out FanCurveProfile? profile, out byte[] rawBlock)
    {
        profile = null;
        if (!_client.TryReadRange(EcRegisterMap.CpuFanUpTempBase, 96, out rawBlock))
        {
            return false;
        }

        lock (_cacheLock)
        {
            _lastKnownRamFanBlock = (byte[])rawBlock.Clone();
        }
        profile = DecodeRamFan1p5(rawBlock);
        return true;
    }

    public bool SetFanBoost(bool enable)
    {
        SafetyGuard.EnsureEcWriteAllowed(enable ? "开启强冷 FanBoost" : "关闭强冷 FanBoost");
        if (!_client.TryReadByte(EcRegisterMap.FanControlByte, out byte cur)) return false;
        byte next = enable
            ? (byte)(cur | EcRegisterMap.FanCtlFanBoost)
            : (byte)(cur & ~EcRegisterMap.FanCtlFanBoost);
        if (cur == next)
        {
            CacheReg(EcRegisterMap.FanControlByte, next);
            return true;
        }
        bool ok = _client.TryWriteByte(EcRegisterMap.FanControlByte, next, enable ? "开启 FanBoost" : "关闭 FanBoost");
        if (ok) CacheReg(EcRegisterMap.FanControlByte, next);
        return ok;
    }

    /// <summary>
    /// RamFan 1.5 风扇模式切换（实测自定义曲线状态为 0x0751=0x00, 0x07C6 Bit2=1）。
    /// </summary>
    public bool SetFanMode(FanControlMode mode)
    {
        SafetyGuard.EnsureEcWriteAllowed($"切换风扇模式 -> {mode}");
        if (mode == FanControlMode.Boost)
        {
            return SetFanBoost(true);
        }

        int written = 0;
        if (!WriteRegIfChanged(EcRegisterMap.FanControlByte, EcRegisterMap.FanCtlNormal, $"清除强冷/模式标志={mode}", ref written))
        {
            return false;
        }

        byte oem6;
        bool hasCached;
        lock (_cacheLock)
        {
            hasCached = _lastKnownRegs.TryGetValue(EcRegisterMap.ApOemByte6, out oem6);
        }
        if (!hasCached)
        {
            if (!_client.TryReadByte(EcRegisterMap.ApOemByte6, out oem6)) return false;
            CacheReg(EcRegisterMap.ApOemByte6, oem6);
        }

        byte next = mode == FanControlMode.CustomCurve
            ? (byte)(oem6 | EcRegisterMap.ApOemByte6RamFanEnableBit)
            : (byte)(oem6 & ~EcRegisterMap.ApOemByte6RamFanEnableBit);
        return WriteRegIfChanged(EcRegisterMap.ApOemByte6, next, $"RamFan1.5 使能位={mode == FanControlMode.CustomCurve}", ref written);
    }

    public bool ApplyRamFanCurve(FanCurveProfile rawCurve, bool enforceHighTempSafety, Func<bool>? shouldCancel = null)
    {
        SafetyGuard.EnsureEcWriteAllowed($"写入 RamFan1.5 曲线「{rawCurve.Name}」");
        var sw = Stopwatch.StartNew();
        var curve = FanCurveValidator.NormalizeProfile(rawCurve, enforceHighTempSafety);
        byte[] raw = EncodeRamFan1p5(curve);

        byte[]? baseline;
        lock (_cacheLock)
        {
            baseline = _lastKnownRamFanBlock != null ? (byte[])_lastKnownRamFanBlock.Clone() : null;
        }

        // 首次写入前只读一次基线，后续切档仅写入有差异的字节
        if (baseline == null && _client.TryReadRange(EcRegisterMap.CpuFanUpTempBase, 96, out byte[] readBack))
        {
            baseline = readBack;
            lock (_cacheLock)
            {
                _lastKnownRamFanBlock = (byte[])readBack.Clone();
            }
        }

        byte[] nextCache = baseline ?? new byte[96];
        int written = 0;
        for (int i = 0; i < 96; i++)
        {
            if (shouldCancel?.Invoke() == true)
            {
                lock (_cacheLock)
                {
                    _lastKnownRamFanBlock = baseline != null ? nextCache : null;
                }
                RingLogger.Default.Info("EC", $"RamFan1.5 写入已被新切档请求抢占取消（已写入 {written} 字节）。");
                return false;
            }
            if (baseline != null && baseline[i] == raw[i])
            {
                continue;
            }
            if (!_client.TryWriteByte((ushort)(EcRegisterMap.CpuFanUpTempBase + i), raw[i], $"RamFan1.5[+0x{i:X2}]"))
            {
                return false;
            }
            nextCache[i] = raw[i];
            written++;
        }

        lock (_cacheLock)
        {
            _lastKnownRamFanBlock = nextCache;
        }

        // 置位 0x7C6 Bit2 通知 EC 启用 RAM 自定义曲线（如缓存已置位则跳过）
        byte oem6;
        bool hasCached;
        lock (_cacheLock)
        {
            hasCached = _lastKnownRegs.TryGetValue(EcRegisterMap.ApOemByte6, out oem6);
        }
        if (!hasCached && _client.TryReadByte(EcRegisterMap.ApOemByte6, out oem6))
        {
            hasCached = true;
            CacheReg(EcRegisterMap.ApOemByte6, oem6);
        }
        if (hasCached)
        {
            byte enabled = (byte)(oem6 | EcRegisterMap.ApOemByte6RamFanEnableBit);
            int flagWritten = 0;
            WriteRegIfChanged(EcRegisterMap.ApOemByte6, enabled, "启用 RamFan1.5 标志(0x7C6 Bit2)", ref flagWritten);
        }

        sw.Stop();
        RingLogger.Default.Info("EC", $"RamFan1.5 差分写入 {written}/96 字节（{sw.ElapsedMilliseconds} ms，曲线「{curve.Name}」）。");
        return true;
    }

    public bool ApplyPowerLimits(PerformanceProfile rawProfile)
    {
        var p = SafetyGuard.SanitizeProfile(rawProfile);
        SafetyGuard.EnsureEcWriteAllowed($"写入档位「{p.Name}」CPU/GPU 功耗墙");

        var sw = Stopwatch.StartNew();
        var b = EncodePowerLimitBytes(p);
        int written = 0;
        bool ok = true;
        ok &= WriteRegIfChanged(EcRegisterMap.Pl1Setting, b.Spl, "CPU SPL/PL1", ref written);
        ok &= WriteRegIfChanged(EcRegisterMap.Pl2Setting, b.Sppt, "CPU SPPT/PL2", ref written);
        ok &= WriteRegIfChanged(EcRegisterMap.Pl4Setting, b.Fppt, "CPU FPPT/PL4", ref written);
        ok &= WriteRegIfChanged(EcRegisterMap.TccOffsetSetting, b.TccByte, "CPU TCC Target (Bit7=EN)", ref written);

        ok &= WriteRegIfChanged(EcRegisterMap.CtgpDbCtrlByte, b.CtgpDbCtrl, "GPU cTGP/DB 开关", ref written);
        ok &= WriteRegIfChanged(EcRegisterMap.CtgpValue, b.CtgpDelta, "GPU cTGP 增量", ref written);
        ok &= WriteRegIfChanged(EcRegisterMap.DbTotalPowerTarget, b.DbTotalPowerTarget, "GPU DB 总功耗目标", ref written);
        ok &= WriteRegIfChanged(EcRegisterMap.DbMaxTgpValue, b.DbWatts, "GPU DB 增量瓦数", ref written);
        sw.Stop();
        RingLogger.Default.Info("EC", $"功耗墙差分写入 {written}/8 字节（{sw.ElapsedMilliseconds} ms，档位「{p.Name}」）。");
        return ok;
    }

    public bool ToggleWinKeyLock(bool lockWinKey)
    {
        SafetyGuard.EnsureEcWriteAllowed(lockWinKey ? "锁定 Win 键" : "解锁 Win 键");
        if (!_client.TryReadByte(EcRegisterMap.TriggerByte, out byte trg)) return false;
        byte next = (byte)(trg | EcRegisterMap.TriggerWinLockBit);
        return _client.TryWriteByte(EcRegisterMap.TriggerByte, next, "切换 WinLock 触发位");
    }

    public void Dispose() => _client.Dispose();
}
