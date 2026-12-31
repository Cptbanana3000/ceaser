using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Caesar.App.Models;

namespace Caesar.App.Agent;

public enum GateDecision
{
    Allow,
    RequireConfirmation,
    SimulateOnly,
    GuideOnly
}

public sealed record GateEvaluation(GateDecision Decision, string Reason, bool IsRisky);

/// <summary>
/// Enforces AgentMode (Drive, Guide, DryRun, ConfirmAll) and blocks/confirms
/// potentially destructive or sensitive desktop actions before execution.
/// </summary>
public sealed class SafetyGate
{
    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_windows",
        "inspect_ui_tree",
        "locate_target_precise",
        "point_to_element",
        "draw_annotation",
        "clear_annotations",
        "draw_hint",
        "wait_and_observe"
    };

    private static readonly Regex DestructiveShellPattern = new(
        @"\b(remove-item|rm\s|del\s|erase\s|rmdir|format-volume|diskpart|shutdown|restart-computer|stop-computer|reg\s+delete|bcdedit|net\s+user|icacls|takeown|cipher\s+/w)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RiskyLabelPattern = new(
        @"\b(delete|erase|remove|format|uninstall|purchase|buy\s+now|place\s+order|pay\s+now|checkout|transfer\s+money|send\s+email|send\s+message|submit\s+payment|empty\s+recycle)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public GateEvaluation Evaluate(string toolName, JsonObject args, AgentMode mode, AppSettings settings)
    {
        if (ReadOnlyTools.Contains(toolName))
            return new GateEvaluation(GateDecision.Allow, "Read-only or visual hint tool.", false);

        if (mode == AgentMode.Guide)
            return new GateEvaluation(GateDecision.GuideOnly, "Guide mode active: visual overlay hints only, no real input sent.", false);

        if (mode == AgentMode.DryRun)
            return new GateEvaluation(GateDecision.SimulateOnly, "Dry-Run mode active: action previewed without execution.", false);

        bool isRisky = IsHighRiskAction(toolName, args, out string riskReason);

        if (mode == AgentMode.ConfirmAll)
            return new GateEvaluation(GateDecision.RequireConfirmation, isRisky ? riskReason : "Confirm-All mode requires approval.", isRisky);

        // Drive mode
        if (toolName.Equals("run_shell", StringComparison.OrdinalIgnoreCase) && settings.RequireConfirmForShell)
            return new GateEvaluation(GateDecision.RequireConfirmation, isRisky ? riskReason : "Shell command requires user confirmation.", isRisky);

        if (toolName.Equals("blender_run_python", StringComparison.OrdinalIgnoreCase) && settings.RequireConfirmForBlenderCode)
            return new GateEvaluation(GateDecision.RequireConfirmation, "Blender Python execution requires user confirmation.", false);

        if (isRisky && settings.RequireConfirmForRiskyActions)
            return new GateEvaluation(GateDecision.RequireConfirmation, riskReason, true);

        return new GateEvaluation(GateDecision.Allow, "Allowed in Drive mode.", false);
    }

    public static bool IsHighRiskAction(string toolName, JsonObject args, out string reason)
    {
        reason = string.Empty;

        if (toolName.Equals("run_shell", StringComparison.OrdinalIgnoreCase))
        {
            var cmd = args["command"]?.GetValue<string>() ?? string.Empty;
            if (DestructiveShellPattern.IsMatch(cmd))
            {
                reason = $"Potentially destructive shell command detected: {Truncate(cmd, 80)}";
                return true;
            }
        }

        if (toolName.Equals("click", StringComparison.OrdinalIgnoreCase)
            || toolName.Equals("click_target", StringComparison.OrdinalIgnoreCase)
            || toolName.Equals("drag", StringComparison.OrdinalIgnoreCase))
        {
            var label = args["label"]?.GetValue<string>()
                        ?? args["description"]?.GetValue<string>()
                        ?? string.Empty;
            if (RiskyLabelPattern.IsMatch(label))
            {
                reason = $"Potentially irreversible UI action: \"{label}\"";
                return true;
            }
        }

        if (toolName.Equals("press_hotkey", StringComparison.OrdinalIgnoreCase)
            && args["keys"] is JsonArray keysArr)
        {
            var joined = string.Join("+", keysArr.Select(k => k?.GetValue<string>()?.ToLowerInvariant() ?? ""));
            if (joined is "alt+f4" or "shift+delete" or "shift+del")
            {
                reason = $"High-impact shortcut: {joined}";
                return true;
            }
        }

        if (toolName.Equals("batch_actions", StringComparison.OrdinalIgnoreCase)
            && args["steps"] is JsonArray steps)
        {
            foreach (var stepNode in steps)
            {
                if (stepNode is not JsonObject step) continue;
                var subAction = step["action"]?.GetValue<string>() ?? string.Empty;
                if (IsHighRiskAction(subAction, step, out var subReason))
                {
                    reason = $"Batch contains risky step ({subAction}): {subReason}";
                    return true;
                }
                var target = step["target"]?.GetValue<string>() ?? string.Empty;
                if ((subAction.Equals("click_target", StringComparison.OrdinalIgnoreCase)
                     || subAction.Equals("click", StringComparison.OrdinalIgnoreCase))
                    && RiskyLabelPattern.IsMatch(target))
                {
                    reason = $"Batch contains potentially irreversible click: \"{target}\"";
                    return true;
                }
            }
        }

        return false;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
