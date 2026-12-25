using System.Text.RegularExpressions;
using Microsoft.Win32;
using MechControl.Core.Logging;

namespace MechControl.Hardware.Power;

/// <summary>
/// 增量管理 HKCU\Software\Microsoft\DirectX\UserGpuPreferences 中的应用首选项。
/// 完整保留 SwapEffectUpgradeEnable=1; 等既有字段，仅更新 GpuPreference=1/2;。
/// </summary>
public static class UserGpuPreferenceStore
{
    private const string DirectXPrefSubKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private static readonly Regex PrefRegex = new(@"(^|;)\s*GpuPreference\s*=\s*\d+\s*;?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string BuildUpdatedPreference(string? existing, int gpuPreference)
    {
        string targetToken = $"GpuPreference={gpuPreference};";
        if (string.IsNullOrWhiteSpace(existing))
        {
            return targetToken;
        }

        if (PrefRegex.IsMatch(existing))
        {
            return PrefRegex.Replace(existing, m => m.Groups[1].Value + targetToken, 1);
        }

        string trimmed = existing.Trim();
        if (!trimmed.EndsWith(';'))
        {
            trimmed += ";";
        }
        return trimmed + targetToken;
    }

    public static int ApplyPreferences(IEnumerable<string> exePaths, int gpuPreference)
    {
        int updated = 0;
        using var key = Registry.CurrentUser.CreateSubKey(DirectXPrefSubKey);
        if (key == null) return 0;

        foreach (string rawPath in exePaths)
        {
            string exePath = rawPath.Trim();
            if (exePath.Length == 0) continue;

            string? existing = key.GetValue(exePath) as string;
            string next = BuildUpdatedPreference(existing, gpuPreference);
            if (!string.Equals(existing, next, StringComparison.Ordinal))
            {
                key.SetValue(exePath, next, RegistryValueKind.String);
                updated++;
            }
        }

        if (updated > 0)
        {
            RingLogger.Default.Info("GpuPref", $"已更新 {updated} 项应用 GPU 首选项 -> GpuPreference={gpuPreference}");
        }
        return updated;
    }

    public static string? ReadPreference(string exePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(DirectXPrefSubKey, writable: false);
        return key?.GetValue(exePath) as string;
    }
}
