namespace MechControl.Hardware.Ec;

/// <summary>
/// 严格提取自本机原厂 GCUService.exe（Define.ECSpec &amp; Define.RamFan1p5_ECSpec）的 EC 寄存器映射。
/// 仅供只读核验与在显式解锁安全锁（EcWriteUnlocked=true）后的受控写入使用。
/// </summary>
public static class EcRegisterMap
{
    // 版本与机型标识
    public const ushort EcVersion = 0x0454;
    public const ushort EcSubVersion2 = 0x047D;
    public const ushort SystemId = 0x0456;
    public const ushort ProjectId = 0x0740;
    public const ushort ModuleId = 0x07D3;
    public const ushort ModuleIdGpu = 0x07D2;

    // 电源与电池
    public const ushort BatteryDesignCapByte1 = 0x0402;
    public const ushort BatteryDesignCapByte2 = 0x0403;
    public const ushort BatteryDesignVoltByte1 = 0x0408;
    public const ushort BatteryDesignVoltByte2 = 0x0409;
    public const ushort BatteryPresentRateByte1 = 0x0434;
    public const ushort BatteryPresentRateByte2 = 0x0435;
    public const ushort BatteryRemainingCapByte1 = 0x0436;
    public const ushort BatteryRemainingCapByte2 = 0x0437;
    public const ushort BatteryVoltageByte1 = 0x0438;
    public const ushort BatteryVoltageByte2 = 0x0439;
    public const ushort PowerSource = 0x0490;
    public const ushort BatteryAlertByte = 0x0494;
    public const ushort BatteryTempByte1 = 0x04A2;
    public const ushort BatteryTempByte2 = 0x04A3;
    public const ushort BatteryCycleCountByte1 = 0x04A6;
    public const ushort BatteryCycleCountByte2 = 0x04A7;
    public const ushort BatteryRsoc = 0x04AB;

    // 双风扇遥测
    public const ushort MainFanRpmByte1 = 0x0464;
    public const ushort MainFanRpmByte2 = 0x0465;
    public const ushort SecondFanRpmByte1 = 0x046C;
    public const ushort SecondFanRpmByte2 = 0x046B;
    public const ushort MainFanLDuty = 0x075B;
    public const ushort MainFanRDuty = 0x075C;

    // 控制与状态
    public const ushort ApBiosControlByte = 0x0706;
    public const ushort FanControlByte = 0x0751;
    public const ushort TriggerByte2 = 0x075D;
    public const ushort SupportByte1 = 0x0765;
    public const ushort SupportByte2 = 0x0766;
    public const ushort TriggerByte = 0x0767;
    public const ushort StatusByte = 0x0768;
    public const ushort ApOemByte6 = 0x07C6; // Bit2 = 启用 RamFan1.5 自定义风扇曲线
    public const ushort EshutterStatus = 0x0727;
    public const ushort GpuStatus = 0x072A;

    // CPU 功耗墙与温控
    public const ushort Pl1Setting = 0x0783;
    public const ushort Pl2Setting = 0x0784;
    public const ushort Pl4Setting = 0x0785;
    public const ushort TccOffsetSetting = 0x0786;
    public const ushort FanSwitchSpeed = 0x0787;

    // GPU cTGP / Dynamic Boost
    public const ushort CtgpDbCtrlByte = 0x0743;
    public const ushort CtgpValue = 0x0744;
    public const ushort DbTotalPowerTarget = 0x0745;
    public const ushort DbMaxTgpValue = 0x0746;

    // 单区 RGB 键盘背光（EC_SPEC / Define.ECSpec）
    public const ushort RgbKbLevelR = 0x0769;
    public const ushort RgbKbLevelG = 0x076A;
    public const ushort RgbKbLevelB = 0x076B;
    public const ushort RgbKbDefaultR = 0x076C;
    public const ushort RgbKbDefaultG = 0x076D;
    public const ushort RgbKbDefaultB = 0x076E;
    public const ushort SingleKblEnable = 0x078C;
    public const ushort SingleKblSupportPower = 0x078E;

    // 单区 RGB 硬件 PWM 直写寄存器（0..200 级灰阶，经实测通过 EC 邮箱直连可绕过 BIOS Sleep(60ms) 达 66 FPS 全彩）
    public const ushort PwmRgbMaxImmediate = 0x1801;
    public const ushort PwmRgbRedImmediate = 0x1803;
    public const ushort PwmRgbGreenImmediate = 0x1805;
    public const ushort PwmRgbBlueImmediate = 0x1808;

    // DSDT 核准的 EC RAM 扩展寄存器邮箱（ECXP: 0x048A..0x048E，对应 RKBC/WKBC 协议）
    public const ushort EcMailboxAddrLow = 0x048A;  // LDAT
    public const ushort EcMailboxAddrHigh = 0x048B; // HDAT
    public const ushort EcMailboxCtrl = 0x048C;     // RFLG/WFLG/BFLG/DRDY
    public const ushort EcMailboxDataLow = 0x048D;  // CMDL
    public const ushort EcMailboxDataHigh = 0x048E; // CMDH
    public const byte EcMailboxReadBit = 0x01;      // RFLG
    public const byte EcMailboxWriteBit = 0x02;     // WFLG
    public const byte EcMailboxBusyBit = 0x04;      // BFLG
    public const byte EcMailboxReadyBit = 0x80;     // DRDY

    // SupportByte2 / TriggerByte / SingleKblEnable 键盘背光位标志
    public const byte Support2RgbKeyboardBit = 0x04;
    public const byte TriggerRgbKeyboardBit = 0x20;
    public const byte TriggerRgbKeyboardRainbowBit = 0x80;
    public const byte TriggerRgbKeyboardWelcomeBit = 0x80;
    public const byte SingleKblPowerOffBit = 0x02;
    public const byte SingleKblApplyBit = 0x10;
    public const byte SingleKblBrightnessMask = 0xE0;
    public const byte SingleKblPreserveMask = 0x0D; // 保留低位无关标志，清 Bit1(PowerOff) 与 Bit4(Apply)

    // RamFan 1.5 风扇曲线表块（0x0F00 ~ 0x0F5F，共 96 字节）
    public const ushort CpuFanUpTempBase = 0x0F00;
    public const ushort CpuFanDownTempBase = 0x0F10;
    public const ushort CpuFanDutyBase = 0x0F20;
    public const ushort GpuFanUpTempBase = 0x0F30;
    public const ushort GpuFanDownTempBase = 0x0F40;
    public const ushort GpuFanDutyBase = 0x0F50;
    public const ushort RamFanTableStatus1 = 0x0F5D;
    public const ushort RamFanTableStatus2 = 0x0F5E;
    public const ushort RamFanTableCtrl = 0x0F5F;

    // 风扇模式字节标志（MyFanCTLByteFlag）
    public const byte FanCtlNormal = 0x00;
    public const byte FanCtlTurbo = 0x10;
    public const byte FanCtlFanBoost = 0x40;
    public const byte FanCtlUserFan = 0x80;
    public const byte FanCtlUserFanHi = 0xA0;

    // StatusByte 位标志
    public const byte StatusWinLockBit = 0x01;
    public const byte StatusFanBoostBit = 0x04;

    // TriggerByte 位标志
    public const byte TriggerWinLockBit = 0x01;
    public const byte TriggerFanBoostBit = 0x04;

    // ApOemByte6 位标志（RamFan 1.5 自定义曲线启用）
    public const byte ApOemByte6RamFanEnableBit = 0x04;

    // AcpiTest_EventULong 热键扫描码
    public const int ScanTouchpadOn = 0x04;
    public const int ScanTouchpadOff = 0x05;
    public const int ScanKbLedLevel0 = 0x3B;
    public const int ScanKbLedLevel1 = 0x3C;
    public const int ScanKbLedLevel2 = 0x3D;
    public const int ScanKbLedLevel3 = 0x3E;
    public const int ScanKbLedLevel4 = 0x3F;
    public const int ScanWinKeyLock = 0x40;
    public const int ScanWinKeyUnlock = 0x41;
    public const int ScanCameraOn = 0x90;
    public const int ScanCameraOff = 0x91;
    public const int ScanFanBoostUpdate = 0xA7;
    public const int ScanModeSwitch = 0xB0;
    public const int ScanBacklightLevelChange = 0xB3;
    public const int ScanBacklightPowerChange = 0xB4;
    public const int ScanCallApp = 0xBA;
    public const int ScanThermalProtect = 0xC8;
    public const int ScanCustomMode = 0xC9;

    // GetSetULong 协议掩码（Tongfang / Uniwill ACPI-WMI）
    public const ulong WmiEcReadMask = 0x10000000000UL;
}
