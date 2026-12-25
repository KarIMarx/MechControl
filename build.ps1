# MechControl 构建与验证脚本
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$Test,
    [switch]$RunProbe,
    [string]$ProbeOutput = "probe_report.json"
)

$ErrorActionPreference = "Stop"

# 优先使用已包含 SDK 的用户态目录，其次回退到系统 PATH
$userDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
$dotnetExe = $null

if (Test-Path $userDotnet) {
    $sdks = & $userDotnet --list-sdks 2>$null
    if ($sdks) {
        $dotnetExe = $userDotnet
        $env:DOTNET_ROOT = Split-Path $userDotnet -Parent
    }
}

if (-not $dotnetExe) {
    $sysCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($sysCmd) {
        $sdks = & $sysCmd.Source --list-sdks 2>$null
        if ($sdks) {
            $dotnetExe = $sysCmd.Source
        }
    }
}

if (-not $dotnetExe) {
    Write-Error "未检测到 .NET 8 SDK。请先运行 dotnet-install.ps1 安装 .NET 8 SDK。"
    exit 1
}

Write-Host "[MechControl] 使用 dotnet: $dotnetExe" -ForegroundColor Cyan
Write-Host "[MechControl] 开始构建 ($Configuration)..." -ForegroundColor Cyan

$slnPath = Join-Path $PSScriptRoot "MechControl.sln"
& $dotnetExe build $slnPath -c $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($Test) {
    Write-Host "[MechControl] 运行单元测试..." -ForegroundColor Cyan
    $testProj = Join-Path $PSScriptRoot "src\MechControl.Tests\MechControl.Tests.csproj"
    & $dotnetExe test $testProj -c $Configuration --no-build --logger "console;verbosity=normal"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if ($RunProbe) {
    Write-Host "[MechControl] 运行只读硬件探针..." -ForegroundColor Cyan
    $probeExe = Join-Path $PSScriptRoot "src\MechControl.Probe\bin\$Configuration\net8.0-windows\MechControl.Probe.exe"
    & $probeExe --output (Join-Path $PSScriptRoot $ProbeOutput)
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "[MechControl] 完成。" -ForegroundColor Green
