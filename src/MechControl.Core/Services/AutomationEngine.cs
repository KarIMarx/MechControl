using MechControl.Core.Models;

namespace MechControl.Core.Services;

/// <summary>
/// 自动化规则评估时的瞬时环境上下文。
/// </summary>
public sealed class AutomationContext
{
    public bool IsOnAcPower { get; set; } = true;
    public bool ExternalMonitorConnected { get; set; }
    public string? ForegroundProcessName { get; set; }
    public HashSet<string> RunningProcessNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class AutomationDecision
{
    public AutomationRule? MatchedRule { get; set; }
    public string TargetProfileId { get; set; } = "quiet_custom";
    public NvidiaOptimusMode? OverrideOptimusMode { get; set; }
    public int? OverrideInternalRefreshRateHz { get; set; }
    public bool EnableFanBoost { get; set; }
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// 按优先级评估自动化场景规则，带稳定防抖能力。
/// </summary>
public sealed class AutomationEngine
{
    private string? _pendingDecisionKey;
    private DateTime _pendingSinceUtc;
    private string? _lastAppliedDecisionKey;

    public TimeSpan DebounceDuration { get; set; } = TimeSpan.FromSeconds(2);

    public static AutomationDecision Evaluate(
        AutomationContext context,
        IEnumerable<AutomationRule> rules,
        string defaultAcProfileId,
        string defaultDcProfileId)
    {
        var ordered = rules
            .Where(r => r.Enabled)
            .OrderBy(r => r.Priority)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var rule in ordered)
        {
            if (IsMatch(rule, context))
            {
                return new AutomationDecision
                {
                    MatchedRule = rule,
                    TargetProfileId = rule.TargetProfileId,
                    OverrideOptimusMode = rule.OverrideOptimusMode,
                    OverrideInternalRefreshRateHz = rule.OverrideInternalRefreshRateHz,
                    EnableFanBoost = rule.EnableFanBoost,
                    Reason = $"命中规则「{rule.Name}」（{rule.ConditionSummary}）"
                };
            }
        }

        string fallbackProfile = context.IsOnAcPower ? defaultAcProfileId : defaultDcProfileId;
        return new AutomationDecision
        {
            MatchedRule = null,
            TargetProfileId = fallbackProfile,
            Reason = context.IsOnAcPower ? "无匹配规则，回退插电默认档位" : "无匹配规则，回退电池默认档位"
        };
    }

    public static bool IsMatch(AutomationRule rule, AutomationContext ctx)
    {
        if (rule.PowerCondition == PowerSourceCondition.AcOnly && !ctx.IsOnAcPower) return false;
        if (rule.PowerCondition == PowerSourceCondition.DcOnly && ctx.IsOnAcPower) return false;

        if (rule.MonitorCondition == ExternalMonitorCondition.Connected && !ctx.ExternalMonitorConnected) return false;
        if (rule.MonitorCondition == ExternalMonitorCondition.Disconnected && ctx.ExternalMonitorConnected) return false;

        if (rule.ProcessNames.Count > 0)
        {
            if (rule.ProcessScope == ProcessMatchScope.ForegroundOnly)
            {
                if (string.IsNullOrWhiteSpace(ctx.ForegroundProcessName)) return false;
                string fg = NormalizeProcessName(ctx.ForegroundProcessName);
                bool hit = rule.ProcessNames.Any(p => string.Equals(NormalizeProcessName(p), fg, StringComparison.OrdinalIgnoreCase));
                if (!hit) return false;
            }
            else
            {
                bool hit = rule.ProcessNames.Any(p =>
                {
                    string target = NormalizeProcessName(p);
                    return ctx.RunningProcessNames.Any(r =>
                        string.Equals(NormalizeProcessName(r), target, StringComparison.OrdinalIgnoreCase));
                });
                if (!hit) return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 带防抖的状态机：只有候选决策稳定维持超过 DebounceDuration 且不同于上次已应用决策时才返回该决策。
    /// </summary>
    public AutomationDecision? EvaluateWithDebounce(
        AutomationContext context,
        IEnumerable<AutomationRule> rules,
        string defaultAcProfileId,
        string defaultDcProfileId,
        DateTime utcNow)
    {
        var decision = Evaluate(context, rules, defaultAcProfileId, defaultDcProfileId);
        string key = BuildDecisionKey(decision);

        if (string.Equals(key, _lastAppliedDecisionKey, StringComparison.Ordinal))
        {
            _pendingDecisionKey = null;
            return null;
        }

        if (!string.Equals(key, _pendingDecisionKey, StringComparison.Ordinal))
        {
            _pendingDecisionKey = key;
            _pendingSinceUtc = utcNow;
            return null;
        }

        if (utcNow - _pendingSinceUtc >= DebounceDuration)
        {
            _lastAppliedDecisionKey = key;
            _pendingDecisionKey = null;
            return decision;
        }

        return null;
    }

    /// <summary>
    /// 记录用户手动切换/启动保底时的当前环境决策键：
    /// 在环境本身（插拔电/外接屏/目标进程规则）未发生切换前，不强行覆盖用户的手动选择。
    /// </summary>
    public void AcknowledgeManualOverride(
        AutomationContext context,
        IEnumerable<AutomationRule> rules,
        string defaultAcProfileId,
        string defaultDcProfileId)
    {
        var current = Evaluate(context, rules, defaultAcProfileId, defaultDcProfileId);
        _lastAppliedDecisionKey = BuildDecisionKey(current);
        _pendingDecisionKey = null;
    }

    public void ResetDebounce(string? currentAppliedProfileId = null)
    {
        _pendingDecisionKey = null;
        _lastAppliedDecisionKey = currentAppliedProfileId == null ? null : $"{currentAppliedProfileId}|";
    }

    private static string BuildDecisionKey(AutomationDecision d) =>
        $"{d.MatchedRule?.Id ?? "fallback"}|{d.TargetProfileId}|{(int?)d.OverrideOptimusMode}|{d.OverrideInternalRefreshRateHz}|{d.EnableFanBoost}";

    public static string NormalizeProcessName(string name)
    {
        string trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }
        return trimmed;
    }
}
