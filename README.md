# MechControl

基于 `.NET 8 + WPF` 的机械革命（MECHREVO）笔记本轻量级硬件控制台，面向 `JIAOLONG Series (X6xR55xK)` 等支持 `UWACPIDriver` ACPI-WMI 的机型设计。

- **单进程轻量驻留**：无本地 MQTT 服务，不受代理 / TUN 规则影响，低内存与低 CPU 占用。
- **免自研内核驱动**：基于系统已签名的 `UWACPIDriver` WMI 接口、`nvapi64.dll`、`nvml.dll` 与 Windows 原生电源/显示 API，兼容 Secure Boot 与 HVCI（内存完整性）。
- **默认电池策略**：保持电池正常充满，不主动截断充电上限。

## 核心功能

- **双界面形态与 Ant Design 视觉体系**
  - **极简托盘浮窗**：快速切换性能档位、键盘背光、刷新率、深浅色与 HUD。
  - **详尽多页控制台**：无边框一体化标题栏与实时监控仪表盘，支持深色 / 浅色 / 跟随系统、多款预设主题色、内置渐变壁纸与自定义背景图片。
- **性能与功耗调度**
  - 自定义 CPU `SPL / SPPT / FPPT` 功耗墙与 `TCC` 温度上限，以及 GPU `cTGP / Dynamic Boost`、温度墙与核心/显存频率偏移。
  - 内置「静音省电」极致续航档位：支持低功耗限幅、关闭睿频、核心使用与最大处理器状态控制、低亮度与自动熄灭键盘背光（离开档位自动恢复），以及极静停转风扇曲线。
- **双风扇自定义曲线**
  - 可视化拖拽编辑 CPU / GPU 独立或联动风扇曲线（RamFan 1.5 格式），内置高温安全兜底阈值（`90°C` / `95°C`）。
- **60 FPS 键盘 RGB 光效**
  - Direct PWM 直驱控制，支持静态、呼吸、霓虹光谱、极光双色、温控变色、分区多彩、音频律动、屏幕取色等多种光效。
  - 内置冷启动/唤醒重试、硬件寄存器漂移自愈看门狗与默认音频输出设备热切换重绑，避免重启或切换档位后背光异常熄灭。
- **透明置顶 HUD 浮层**
  - 类似监控浮层的全透明置顶 HUD，实时展示 CPU / GPU 占用、温度、功耗、频率等关键指标，支持自定义样式与位置。
- **实时网络监控**
  - 统计物理网卡实时上下行速率与累计流量，内置动态折线图，自动过滤 TUN / Loopback 等虚拟接口避免重复计数。
- **显卡、多屏显示与自动化场景**
  - 支持内置屏/外接屏独立刷新率切换、Windows 图形首选项（进程级独显/核显）管理。
  - 内置场景规则引擎与开机自启计划任务（`InteractiveToken + HighestAvailable`）。

## 目录结构

```text
├── MechControl.sln             # 解决方案文件
├── build.ps1                   # 构建、测试与只读探针脚本
├── nuget.config                # NuGet 包源配置
└── src/
    ├── MechControl.Core/       # 数据模型、配置存储、安全边界、风扇曲线与光效数学库
    ├── MechControl.Hardware/   # EC/WMI、NVAPI/NVML、电源/显示、键盘 RGB、音频采样与网络监控
    ├── MechControl.App/        # WPF 主程序（详尽面板、托盘浮窗、HUD、OSD 与主题系统）
    ├── MechControl.Probe/      # 只读硬件探测与诊断工具
    └── MechControl.Tests/      # xUnit 单元测试
```

## 环境要求与构建

- Windows 10 / 11（64 位）
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### 构建与运行单元测试

```powershell
.\build.ps1 -Configuration Release -Test
```

### 常用启动参数

```powershell
# 无界面冒烟校验
.\src\MechControl.App\bin\Release\net8.0-windows\MechControl.App.exe --smoke-test

# 打开详尽控制台窗口
.\src\MechControl.App\bin\Release\net8.0-windows\MechControl.App.exe --detailed

# 最小化驻留托盘启动（与开机自启一致）
.\src\MechControl.App\bin\Release\net8.0-windows\MechControl.App.exe --minimized
```

> 控制 EC 寄存器、性能档位、键盘背光及管理开机自启需要管理员权限。

## 硬件兼容与安全声明

- EC 寄存器地址、功耗上限与风扇表格式会随笔记本机型与 BIOS 版本变化。**切勿在未验证的机型上盲写寄存器**，建议先运行只读探针 `MechControl.Probe` 核验本地接口与能力。
- 本项目为个人开发与学习交流工具，不附带任何原厂专有二进制文件。**使用本项目调整功耗墙、超频或风扇曲线所产生的风险由使用者自行承担。**

## 开源协议

本项目基于 [MIT License](./LICENSE) 开源。
