using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MechControl.Core.Models;
using MechControl.Core.Services;
using MechControl.Hardware.Amd;
using MechControl.Hardware.Display;
using MechControl.Hardware.Ec;
using MechControl.Hardware.Nvidia;
using MechControl.Hardware.Power;
using MechControl.Hardware.SystemControl;

namespace MechControl.Probe;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string? outputPath = ParseOutputPath(args);
        bool verifyRw = args.Any(a => string.Equals(a, "--verify-ec-rw", StringComparison.OrdinalIgnoreCase));
        bool isAdmin = OemTakeoverManager.IsRunningAsAdmin();

        PrintHeader(verifyRw ? "MechControl 硬件诊断探针（含可回滚受控写读自检）" : "MechControl Phase 1 只读硬件诊断探针（绝对零写入）");
        Console.WriteLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine($"管理员权限：{(isAdmin ? "是（可访问 EC / AMD_ACPI WMI）" : "否（WMI 项将提示需提权运行）")}");
        Console.WriteLine($"机型预设：{HardwareCapabilities.ModelName} / {HardwareCapabilities.BoardName}");
        Console.WriteLine($"供电状态：{(PowerEventMonitor.IsOnAcPower() ? "插电（AC）" : "电池（DC）")}");

        var report = new Dictionary<string, object?>
        {
            ["timestamp"] = DateTime.Now.ToString("O"),
            ["isAdmin"] = isAdmin,
            ["isOnAcPower"] = PowerEventMonitor.IsOnAcPower(),
            ["model"] = HardwareCapabilities.ModelName,
            ["board"] = HardwareCapabilities.BoardName
        };

        // 1. 原厂服务与旧任务状态
        PrintSection("1. 原厂控制中心服务与现行任务状态");
        var takeover = new OemTakeoverManager();
        var oemStatus = takeover.QueryStatus();
        Console.WriteLine($"  GCUBridge 服务：{oemStatus.GcuBridgeServiceStatus}（启动类型：{oemStatus.GcuBridgeStartType}）");
        Console.WriteLine($"  GCUService 进程：{(oemStatus.GcuServiceProcessRunning ? $"运行中（{oemStatus.GcuServiceProcessCount} 个）" : "未运行")}");
        Console.WriteLine($"  GpuPowerPolicyAutoSwitch 任务：{oemStatus.GpuPolicyTaskStatus}");
        report["oemStatus"] = oemStatus;

        // 2. NVIDIA GPU（NVML + NVAPI）
        PrintSection("2. NVIDIA 独显只读探测（NVML / NVAPI DRS）");
        using var gpu = new NvidiaGpuController();
        var metrics = gpu.ReadMetrics();
        var procs = gpu.GetActiveProcesses(forceRefresh: true);
        var optimus = gpu.ReadOptimusState();
        if (metrics.Available)
        {
            Console.WriteLine($"  GPU：{metrics.Name}");
            Console.WriteLine($"  温度：{metrics.TempC:F1}°C | 功耗：{metrics.PowerW:F2} W | 占用：{metrics.UsagePercent}% | P-State：{metrics.PState}");
            Console.WriteLine($"  频率：核心 {metrics.CoreClockMHz} MHz / 显存 {metrics.MemClockMHz} MHz");
            Console.WriteLine($"  显存：{metrics.MemoryUsedMB:F0} / {metrics.MemoryTotalMB:F0} MiB");
        }
        else
        {
            Console.WriteLine($"  NVML 不可用：{gpu.LastError}");
        }
        Console.WriteLine($"  NVAPI Base Profile（Optimus）：{optimus.Description}");
        Console.WriteLine($"    0x10F9DC80 (SHIM_MCCOMPAT)       = {optimus.McCompat?.ToString() ?? "未设置"}");
        Console.WriteLine($"    0x10F9DC81 (SHIM_RENDERING_MODE) = {optimus.RenderingMode?.ToString() ?? "未设置"}");
        Console.WriteLine($"    0x10F9DC84 (SHIM_RENDERING_OPTS) = {optimus.RenderingOptions?.ToString() ?? "未设置（期望为空）"}");
        var thermalLimit = gpu.ReadThermalLimit();
        Console.WriteLine(thermalLimit.Available
            ? $"  NVAPI GPU 目标温度墙：当前 {thermalLimit.CurrentC}°C（默认 {thermalLimit.DefaultC}°C，范围 {thermalLimit.MinC}~{thermalLimit.MaxC}°C）"
            : $"  NVAPI GPU 目标温度墙：不可用（{thermalLimit.Error}）");
        Console.WriteLine($"  活跃独显进程（{procs.Count} 个）：");
        foreach (var p in procs.Take(12))
        {
            Console.WriteLine($"    PID {p.Pid,6} | {p.ProcessName,-28} | {p.MemoryDisplay,10} | {p.ExecutablePath}");
        }
        report["nvidia"] = new { metrics, optimus, activeProcesses = procs };

        // 3. 多屏显示器
        PrintSection("3. 显示器枚举与刷新率（Win32 Display）");
        var display = new DisplayManager();
        var displays = display.EnumerateDisplays();
        foreach (var d in displays)
        {
            Console.WriteLine($"  {d.FriendlyName} [{d.DeviceName}] · {d.BadgeText}");
            Console.WriteLine($"    分辨率：{d.ResolutionText} @ {d.CurrentRefreshRateHz}Hz | 支持：{string.Join(", ", d.SupportedRefreshRatesHz)}Hz");
        }
        report["displays"] = displays;

        // 4. Windows 电源方案 CPU 调度
        PrintSection("4. Windows 活动电源方案与 CPU 高级调度");
        var pwr = new WindowsPowerManager();
        var pwrSettings = pwr.ReadCurrentSettings();
        Console.WriteLine($"  活动方案：{pwrSettings.SchemeName} ({pwrSettings.SchemeGuid})");
        Console.WriteLine($"  PERFBOOSTMODE ：AC={pwrSettings.BoostModeAc?.ToString() ?? "N/A"} / DC={pwrSettings.BoostModeDc?.ToString() ?? "N/A"}");
        Console.WriteLine($"  PROCFREQMAX   ：AC={pwrSettings.MaxFreqMHzAc?.ToString() ?? "N/A"} MHz / DC={pwrSettings.MaxFreqMHzDc?.ToString() ?? "N/A"} MHz");
        Console.WriteLine($"  CPMINCORES    ：AC={pwrSettings.MinCoresAc?.ToString() ?? "N/A"}% / DC={pwrSettings.MinCoresDc?.ToString() ?? "N/A"}%");
        Console.WriteLine($"  CPMAXCORES    ：AC={pwrSettings.MaxCoresAc?.ToString() ?? "N/A"}% / DC={pwrSettings.MaxCoresDc?.ToString() ?? "N/A"}%");
        Console.WriteLine($"  PERFEPP       ：AC={pwrSettings.EppAc?.ToString() ?? "N/A"}% / DC={pwrSettings.EppDc?.ToString() ?? "N/A"}%");
        Console.WriteLine($"  GPUPREFPOLICY ：AC={pwrSettings.GpuPrefPolicyAc?.ToString() ?? "N/A"} / DC={pwrSettings.GpuPrefPolicyDc?.ToString() ?? "N/A"}");
        Console.WriteLine($"  PCIe ASPM     ：AC={pwrSettings.PcieAspmAc?.ToString() ?? "N/A"} / DC={pwrSettings.PcieAspmDc?.ToString() ?? "N/A"}");
        report["powerScheme"] = pwrSettings;

        // 5. EC ACPI-WMI 只读寄存器扫描
        PrintSection("5. EC ACPI-WMI 只读寄存器扫描（AcpiTest_MULong）");
        var ecReport = new Dictionary<string, object?>();
        if (!isAdmin)
        {
            Console.WriteLine("  [跳过] 当前非管理员权限。请以管理员身份运行本探针以核验 EC 版本、双风扇 RPM、PL1/2/4/TCC 与 0xF00~0xF5F 风扇曲线。");
            ecReport["available"] = false;
            ecReport["reason"] = "需要管理员权限";
        }
        else
        {
            using var ec = new EcController();
            if (!ec.Client.EnsureConnected())
            {
                Console.WriteLine($"  [失败] 无法连接 AcpiTest_MULong：{ec.LastError}");
                ecReport["available"] = false;
                ecReport["reason"] = ec.LastError;
            }
            else
            {
                ec.TryReadVersion(out string ecVer);
                var fans = ec.ReadFans();
                var bat = ec.ReadBattery();
                Console.WriteLine($"  EC 实例：{ec.Client.InstanceName} | 版本：{ecVer}");
                Console.WriteLine($"  CPU 风扇：0x0464=0x{fans.CpuRpmB1:X2}, 0x0465=0x{fans.CpuRpmB2:X2} => {fans.CpuRpmBest} RPM | DutyRaw={fans.CpuDutyRaw} ({fans.CpuDutyPercent}%)");
                Console.WriteLine($"  GPU 风扇：0x046C=0x{fans.GpuRpmB1:X2}, 0x046B=0x{fans.GpuRpmB2:X2} => {fans.GpuRpmBest} RPM | DutyRaw={fans.GpuDutyRaw} ({fans.GpuDutyPercent}%)");
                Console.WriteLine($"  电池遥测：RSOC={bat.Rsoc?.ToString() ?? "-"}% | 温度={(bat.TemperatureC.HasValue ? $"{bat.TemperatureC:F1}°C" : "-")} | 循环={bat.CycleCount?.ToString() ?? "-"} 次 | 设计容量={bat.DesignCapMah?.ToString() ?? "-"} mAh ({(bat.DesignCapacityMWh.HasValue ? $"{bat.DesignCapacityMWh / 1000.0:F2} Wh" : "-")}) | 实时电压={(bat.VoltageMv.HasValue ? $"{bat.VoltageMv / 1000.0:F2} V" : "-")}");

                var regs = new (string Name, ushort Addr)[]
                {
                    ("FanControlByte", EcRegisterMap.FanControlByte),
                    ("ApOemByte6(RamFanEn)", EcRegisterMap.ApOemByte6),
                    ("StatusByte", EcRegisterMap.StatusByte),
                    ("SupportByte1", EcRegisterMap.SupportByte1),
                    ("SupportByte2", EcRegisterMap.SupportByte2),
                    ("PL1/SPL", EcRegisterMap.Pl1Setting),
                    ("PL2/SPPT", EcRegisterMap.Pl2Setting),
                    ("PL4/FPPT", EcRegisterMap.Pl4Setting),
                    ("TCC", EcRegisterMap.TccOffsetSetting),
                    ("cTGP/DB Ctrl", EcRegisterMap.CtgpDbCtrlByte),
                    ("cTGP Delta", EcRegisterMap.CtgpValue),
                    ("DB TotalTarget", EcRegisterMap.DbTotalPowerTarget),
                    ("DB Watts", EcRegisterMap.DbMaxTgpValue),
                    ("ProjectId", EcRegisterMap.ProjectId),
                    ("PowerSource", EcRegisterMap.PowerSource),
                    ("BatteryRSOC", EcRegisterMap.BatteryRsoc),
                    ("RamFanCtrl", EcRegisterMap.RamFanTableCtrl)
                };

                var regDump = new Dictionary<string, object>();
                var regRaw = new Dictionary<ushort, byte>();
                foreach (var (name, addr) in regs)
                {
                    if (ec.Client.TryReadByte(addr, out byte val))
                    {
                        regRaw[addr] = val;
                        Console.WriteLine($"    0x{addr:X4} {name,-22} = 0x{val:X2} ({val})");
                        regDump[$"0x{addr:X4}_{name}"] = new { hex = $"0x{val:X2}", dec = val };
                    }
                }

                // 语义解码摘要
                if (regRaw.TryGetValue(EcRegisterMap.Pl1Setting, out byte pl1) &&
                    regRaw.TryGetValue(EcRegisterMap.Pl2Setting, out byte pl2) &&
                    regRaw.TryGetValue(EcRegisterMap.Pl4Setting, out byte pl4) &&
                    regRaw.TryGetValue(EcRegisterMap.TccOffsetSetting, out byte tcc))
                {
                    bool tccEn = (tcc & 0x80) != 0;
                    int tccVal = tcc & 0x7F;
                    Console.WriteLine($"  => CPU 功耗解码：{pl1}/{pl2}/{pl4}W · TCC {tccVal}°C ({(tccEn ? "启用" : "禁用")})");
                }
                if (regRaw.TryGetValue(EcRegisterMap.CtgpDbCtrlByte, out byte ctCtrl) &&
                    regRaw.TryGetValue(EcRegisterMap.CtgpValue, out byte ctDelta) &&
                    regRaw.TryGetValue(EcRegisterMap.DbMaxTgpValue, out byte dbW))
                {
                    bool ctEn = (ctCtrl & 0x01) != 0;
                    bool dbEn = (ctCtrl & 0x02) != 0;
                    int totalCtgp = ctEn ? HardwareCapabilities.GpuDefaultTgp + ctDelta : HardwareCapabilities.GpuDefaultTgp;
                    Console.WriteLine($"  => GPU 功耗解码：cTGP {totalCtgp}W ({HardwareCapabilities.GpuDefaultTgp}+{(ctEn ? ctDelta : 0)}) · DB {(dbEn ? $"开 (+{dbW}W)" : "关")}");
                }

                FanCurveProfile? liveCurve = null;
                string? rawHex = null;
                if (ec.TryReadRamFanTable(out liveCurve, out byte[] rawBlock))
                {
                    rawHex = Convert.ToHexString(rawBlock);
                    Console.WriteLine($"  RamFan1.5 (0x0F00~0x0F5F) 解码表（前 11 档）：");
                    for (int i = 0; i < 11; i++)
                    {
                        var cp = liveCurve!.CpuPoints[i];
                        var gp = liveCurve.GpuPoints[i];
                        Console.WriteLine($"    槽位 {i,2} | CPU: Up={cp.UpTemp,3} Down={cp.DownTemp,3} Duty={cp.Duty,3}% | GPU: Up={gp.UpTemp,3} Down={gp.DownTemp,3} Duty={gp.Duty,3}%");
                    }

                    var m4t1 = OemConfigImporter.ImportOemFanTable(
                        Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T1.json"),
                        "cmp_m4t1", "M4T1", enforceSafety: false);
                    if (m4t1 != null)
                    {
                        bool exactMatch = true;
                        for (int i = 0; i < 11; i++)
                        {
                            var lc = liveCurve!.CpuPoints[i]; var mc = m4t1.CpuPoints[i];
                            var lg = liveCurve.GpuPoints[i]; var mg = m4t1.GpuPoints[i];
                            if (lc.UpTemp != mc.UpTemp || lc.DownTemp != mc.DownTemp || lc.Duty != mc.Duty ||
                                lg.UpTemp != mg.UpTemp || lg.DownTemp != mg.DownTemp || lg.Duty != mg.Duty)
                            {
                                exactMatch = false;
                                break;
                            }
                        }
                        Console.WriteLine($"  => 与原厂 M4T1.json 11 档逐点比对：{(exactMatch ? "100% 完全一致" : "存在差异")}");
                    }
                }

                ecReport["available"] = true;
                ecReport["instance"] = ec.Client.InstanceName;
                ecReport["version"] = ecVer;
                ecReport["fans"] = fans;
                ecReport["battery"] = bat;
                ecReport["registers"] = regDump;
                ecReport["ramFanTableHex"] = rawHex;
                ecReport["ramFanTableParsed"] = liveCurve;
            }
        }
        report["ec"] = ecReport;

        // 6. AMD_ACPI 只读枚举
        PrintSection("6. AMD CPU ACPI-WMI 只读枚举（AMD_ACPI）");
        if (!isAdmin)
        {
            Console.WriteLine("  [跳过] 当前非管理员权限。提权后将枚举 AMD_ACPI Version、GetObjectID 与 GetMinMaxSteppingValues。");
            report["amdAcpi"] = new { available = false, reason = "需要管理员权限" };
        }
        else
        {
            var amd = new AmdAcpiClient().ProbeReadOnly();
            if (!amd.Available)
            {
                Console.WriteLine($"  [失败] {amd.Error}");
            }
            else
            {
                Console.WriteLine($"  实例：{amd.InstanceName} | Version：{amd.Version}");
                if (!string.IsNullOrEmpty(amd.Error))
                {
                    Console.WriteLine($"  说明：{amd.Error}");
                }
                Console.WriteLine($"  ObjectID 数量：{amd.ObjectIds.Count} | ObjectID2 数量：{amd.ObjectIds2.Count}");
                foreach (var obj in amd.Objects.Take(40))
                {
                    Console.WriteLine($"    {obj.HexId} | Cur={obj.CurrentValue?.ToString() ?? "-"} | Min={obj.Min?.ToString() ?? "-"} Max={obj.Max?.ToString() ?? "-"} Step={obj.Stepping?.ToString() ?? "-"}");
                }
            }
            report["amdAcpi"] = amd;
        }

        // 7. 原厂自定义档位与白名单对比摘要
        PrintSection("7. 原厂 Mode4 配置与受管应用只读对比");
        var p1 = OemConfigImporter.ImportOemProfile(
            Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserPofiles\Mode4_Profile1.json"),
            "m4p1", "低温静音", "#38BDF8", "curve_m4t1");
        var p2 = OemConfigImporter.ImportOemProfile(
            Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserPofiles\Mode4_Profile2.json"),
            "m4p2", "极致性能", "#F97316", "curve_m4t2");
        var t1 = OemConfigImporter.ImportOemFanTable(
            Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T1.json"),
            "m4t1", "M4T1");
        var apps = OemConfigImporter.ImportManagedApps();
        Console.WriteLine($"  Mode4_Profile1：{(p1 != null ? $"{p1.Name} | {p1.SummaryLine}" : "未找到")}");
        Console.WriteLine($"  Mode4_Profile2：{(p2 != null ? $"{p2.Name} | {p2.SummaryLine}" : "未找到")}");
        Console.WriteLine($"  M4T1 风扇表：{(t1 != null ? $"有效节点 {t1.CpuMaxActivePoints} 个" : "未找到")}");
        Console.WriteLine($"  managed_apps.txt：{apps.Count} 项");
        report["oemImported"] = new { mode4Profile1 = p1, mode4Profile2 = p2, managedAppsCount = apps.Count, managedApps = apps };

        if (verifyRw)
        {
            RunControlledRwSelfTest(isAdmin, gpu);
        }

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(fullPath, JsonSerializer.Serialize(report, JsonOpts), Encoding.UTF8);
            Console.WriteLine($"\n已导出只读诊断报告：{fullPath}");
        }

        Console.WriteLine(verifyRw
            ? "\n探测与受控写读自检完成（已强制还原全部原值）。"
            : "\n探测完成（本次执行未写入任何硬件寄存器或系统设置）。");
        return 0;
    }

    private static void RunControlledRwSelfTest(bool isAdmin, NvidiaGpuController gpu)
    {
        PrintSection("8. 可回滚受控写读自检（--verify-ec-rw）");
        if (!isAdmin)
        {
            Console.WriteLine("  [跳过] 受控写读自检需要管理员权限。");
            return;
        }

        using var ec = new EcController();
        if (!ec.Client.EnsureConnected())
        {
            Console.WriteLine($"  [失败] 无法连接 EC WMI：{ec.LastError}");
            return;
        }

        ushort[] backupAddrs =
        {
            EcRegisterMap.FanControlByte,
            EcRegisterMap.ApOemByte6,
            EcRegisterMap.Pl1Setting,
            EcRegisterMap.Pl2Setting,
            EcRegisterMap.Pl4Setting,
            EcRegisterMap.TccOffsetSetting,
            EcRegisterMap.CtgpDbCtrlByte,
            EcRegisterMap.CtgpValue,
            EcRegisterMap.DbTotalPowerTarget,
            EcRegisterMap.DbMaxTgpValue
        };

        var backup = new Dictionary<ushort, byte>();
        foreach (ushort addr in backupAddrs)
        {
            if (ec.Client.TryReadByte(addr, out byte val)) backup[addr] = val;
        }
        var tlBackup = gpu.ReadThermalLimit();

        SafetyGuard.IsEcWriteUnlocked = true;
        try
        {
            // 1. EC PL1 (0x0783) 写读回环
            if (backup.TryGetValue(EcRegisterMap.Pl1Setting, out byte origPl1))
            {
                byte probePl1 = (byte)(origPl1 < 140 ? origPl1 + 1 : origPl1 - 1);
                bool w = ec.Client.TryWriteByte(EcRegisterMap.Pl1Setting, probePl1, "SelfTest PL1");
                bool r1 = ec.Client.TryReadByte(EcRegisterMap.Pl1Setting, out byte readBack);
                bool restore = ec.Client.TryWriteByte(EcRegisterMap.Pl1Setting, origPl1, "Restore PL1");
                bool r2 = ec.Client.TryReadByte(EcRegisterMap.Pl1Setting, out byte restoredVal);
                bool pass = w && r1 && readBack == probePl1 && restore && r2 && restoredVal == origPl1;
                Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] EC 0x0783 (PL1): {origPl1} -> {readBack} (目标 {probePl1}) -> 还原 {restoredVal}");
            }

            // 2. EC cTGP Delta (0x0744) 写读回环
            if (backup.TryGetValue(EcRegisterMap.CtgpValue, out byte origCtgp))
            {
                byte probeCtgp = (byte)(origCtgp < 45 ? origCtgp + 1 : origCtgp - 1);
                bool w = ec.Client.TryWriteByte(EcRegisterMap.CtgpValue, probeCtgp, "SelfTest cTGP Delta");
                bool r1 = ec.Client.TryReadByte(EcRegisterMap.CtgpValue, out byte readBack);
                bool restore = ec.Client.TryWriteByte(EcRegisterMap.CtgpValue, origCtgp, "Restore cTGP Delta");
                bool r2 = ec.Client.TryReadByte(EcRegisterMap.CtgpValue, out byte restoredVal);
                bool pass = w && r1 && readBack == probeCtgp && restore && r2 && restoredVal == origCtgp;
                Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] EC 0x0744 (cTGP Delta): {origCtgp} -> {readBack} (目标 {probeCtgp}) -> 还原 {restoredVal}");
            }

            // 3. NVAPI GPU 目标温度墙写读回环
            if (tlBackup.Available)
            {
                int origC = tlBackup.CurrentC;
                int probeC = origC < tlBackup.MaxC ? origC + 1 : origC - 1;
                var (wOk, wMsg) = gpu.SetThermalLimit(probeC);
                var after = gpu.ReadThermalLimit();
                var (restOk, _) = gpu.SetThermalLimit(origC);
                var restored = gpu.ReadThermalLimit();
                bool pass = wOk && after.Available && after.CurrentC == probeC && restOk && restored.Available && restored.CurrentC == origC;
                Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] NVAPI GPU 温控墙: {origC}°C -> {after.CurrentC}°C (目标 {probeC}°C) -> 还原 {restored.CurrentC}°C ({wMsg})");
            }
            else
            {
                Console.WriteLine($"  [SKIP] NVAPI GPU 温控墙不可用：{tlBackup.Error}");
            }

            // 4. NVAPI GPU 核心频率偏移 (+15 MHz -> 立刻归零)
            var (ocOk, ocMsg) = gpu.SetClockOffsets(15, 0);
            var (zeroOk, zeroMsg) = gpu.SetClockOffsets(0, 0);
            Console.WriteLine($"  [{(ocOk && zeroOk ? "PASS" : "FAIL")}] NVAPI GPU OC: +15MHz ({ocMsg}) -> 归零 ({zeroMsg})");
        }
        finally
        {
            foreach (var kv in backup)
            {
                if (ec.Client.TryReadByte(kv.Key, out byte cur) && cur != kv.Value)
                {
                    ec.Client.TryWriteByte(kv.Key, kv.Value, "Finally Restore");
                }
            }
            if (tlBackup.Available)
            {
                gpu.SetThermalLimit(tlBackup.CurrentC);
            }
            SafetyGuard.IsEcWriteUnlocked = false;
            Console.WriteLine("  [安全] 已校验并强制还原全部备份寄存器，EC 写锁已重新上锁。");
        }
    }

    private static string? ParseOutputPath(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--output", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(args[i], "-o", StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static void PrintHeader(string title)
    {
        Console.WriteLine(new string('=', 66));
        Console.WriteLine($"  {title}");
        Console.WriteLine(new string('=', 66));
    }

    private static void PrintSection(string title)
    {
        Console.WriteLine();
        Console.WriteLine($"--- {title} ---");
    }
}
