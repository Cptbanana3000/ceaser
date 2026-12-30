using System.Diagnostics;
using System.Text;
using System.Windows.Automation;

namespace Caesar.App.Native;

public sealed record UiElementSummary(
    string Name,
    string ControlType,
    string AutomationId,
    double CenterNormX,
    double CenterNormY,
    bool IsEnabled,
    bool IsPassword);

/// <summary>
/// Reads the Windows UI Automation (UIA) accessibility tree for the foreground or named window,
/// returning named interactive elements with normalized [0..1000] coordinates.
/// </summary>
public sealed class UiAutomationService
{
    private static readonly HashSet<ControlType> InteractiveTypes = new()
    {
        ControlType.Button,
        ControlType.Edit,
        ControlType.MenuItem,
        ControlType.TabItem,
        ControlType.CheckBox,
        ControlType.RadioButton,
        ControlType.ComboBox,
        ControlType.ListItem,
        ControlType.TreeItem,
        ControlType.Hyperlink,
        ControlType.Slider,
        ControlType.SplitButton,
        ControlType.Document
    };

    public IReadOnlyList<UiElementSummary> InspectWindowElements(
        IntPtr targetHwnd,
        int maxElements = 80,
        int maxDepth = 6,
        int timeoutMs = 80)
    {
        var results = new List<UiElementSummary>();
        var virtualBounds = Win32Api.GetVirtualScreenBounds();
        var sw = Stopwatch.StartNew();

        try
        {
            if (targetHwnd == IntPtr.Zero)
                targetHwnd = Win32Api.GetForegroundWindow();
            if (targetHwnd == IntPtr.Zero)
                return results;

            var root = AutomationElement.FromHandle(targetHwnd);
            if (root is null)
                return results;

            var queue = new Queue<(AutomationElement Element, int Depth)>();
            queue.Enqueue((root, 0));

            while (queue.Count > 0 && results.Count < maxElements && sw.ElapsedMilliseconds < timeoutMs)
            {
                var (current, depth) = queue.Dequeue();
                if (depth > maxDepth) continue;

                try
                {
                    var ctrlType = current.Current.ControlType;
                    var rect = current.Current.BoundingRectangle;
                    var name = (current.Current.Name ?? string.Empty).Trim();
                    var autoId = (current.Current.AutomationId ?? string.Empty).Trim();
                    var isOffscreen = current.Current.IsOffscreen;
                    var isPassword = current.Current.IsPassword;

                    if (!isOffscreen
                        && !rect.IsEmpty
                        && rect.Width > 2
                        && rect.Height > 2
                        && InteractiveTypes.Contains(ctrlType)
                        && (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(autoId)))
                    {
                        double cx = rect.Left + rect.Width / 2.0;
                        double cy = rect.Top + rect.Height / 2.0;
                        double normX = Math.Clamp((cx - virtualBounds.Left) / Math.Max(1, virtualBounds.Width) * 1000.0, 0, 1000);
                        double normY = Math.Clamp((cy - virtualBounds.Top) / Math.Max(1, virtualBounds.Height) * 1000.0, 0, 1000);

                        results.Add(new UiElementSummary(
                            Name: isPassword ? "[PASSWORD FIELD]" : Truncate(name, 60),
                            ControlType: ctrlType.ProgrammaticName.Replace("ControlType.", ""),
                            AutomationId: Truncate(autoId, 40),
                            CenterNormX: Math.Round(normX, 1),
                            CenterNormY: Math.Round(normY, 1),
                            IsEnabled: current.Current.IsEnabled,
                            IsPassword: isPassword));
                    }

                    if (depth < maxDepth && sw.ElapsedMilliseconds < timeoutMs)
                    {
                        var child = TreeWalker.ControlViewWalker.GetFirstChild(current);
                        int siblingsVisited = 0;
                        while (child is not null && siblingsVisited < 45 && sw.ElapsedMilliseconds < timeoutMs)
                        {
                            queue.Enqueue((child, depth + 1));
                            child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                            siblingsVisited++;
                        }
                    }
                }
                catch
                {
                    // Skip stale or protected UIA nodes cleanly.
                }
            }
        }
        catch
        {
            // UIA access can fail on elevated windows (UIPI); return what we collected.
        }

        return results;
    }

    public UiElementSummary? FindBestElement(IntPtr targetHwnd, string query, int maxElements = 90, int timeoutMs = 55)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var items = InspectWindowElements(targetHwnd, maxElements, maxDepth: 6, timeoutMs: timeoutMs);
        return ScoreBestElement(items, query);
    }

    /// <summary>
    /// Single-pass UIA scan with a strict millisecond cap so Chromium/Electron apps NEVER stall
    /// or get walked twice during click_target!
    /// </summary>
    public (UiElementSummary? Match, string CompactContext) FindBestElementAndContext(
        IntPtr targetHwnd,
        string query,
        int timeoutMs = 55)
    {
        var items = InspectWindowElements(targetHwnd, maxElements: 90, maxDepth: 6, timeoutMs: timeoutMs);
        var match = ScoreBestElement(items, query);
        if (match is not null)
            return (match, string.Empty);

        var sb = new StringBuilder();
        foreach (var el in items.Take(24))
        {
            sb.AppendLine($"[{el.ControlType}] \"{el.Name}\" @({el.CenterNormX:0},{el.CenterNormY:0})");
        }
        return (null, sb.ToString());
    }

    public static UiElementSummary? ScoreBestElement(IReadOnlyList<UiElementSummary> elements, string query)
    {
        if (elements.Count == 0 || string.IsNullOrWhiteSpace(query)) return null;

        var trimmed = query.Trim();
        var tokens = trimmed
            .ToLowerInvariant()
            .Split(new[] { ' ', '-', '_', '/', '.', ',', ':', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2 && t is not ("the" or "button" or "link" or "video" or "icon" or "tab" or "menu" or "click" or "on"))
            .Distinct()
            .ToArray();

        UiElementSummary? best = null;
        double bestScore = 0;

        foreach (var el in elements)
        {
            if (!el.IsEnabled || el.IsPassword) continue;
            var name = el.Name;
            if (string.IsNullOrWhiteSpace(name)) continue;

            double score = 0;
            if (name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                score = 1.0;
            }
            else if (name.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                score = 0.85;
            }
            else if (tokens.Length > 0)
            {
                var lowerName = name.ToLowerInvariant();
                int hits = tokens.Count(t => lowerName.Contains(t, StringComparison.Ordinal));
                if (hits > 0)
                {
                    score = (double)hits / tokens.Length * 0.78;
                }
            }

            // Slight boost for clickable links/buttons/tabs over generic containers
            if (score > 0 && el.ControlType is "Hyperlink" or "Button" or "TabItem" or "MenuItem")
                score += 0.06;

            if (score > bestScore)
            {
                bestScore = score;
                best = el;
            }
        }

        // Require high confidence so we don't click the wrong element; otherwise vision grounder handles it!
        return bestScore >= 0.70 ? best : null;
    }

    public string FormatCompactReport(IntPtr targetHwnd, int maxElements = 70)
    {
        var title = targetHwnd != IntPtr.Zero ? Win32Api.GetWindowTitle(targetHwnd) : "(foreground)";
        var items = InspectWindowElements(targetHwnd, maxElements);
        var sb = new StringBuilder();
        sb.AppendLine($"Window: {title} | Interactive UIA elements: {items.Count}");
        foreach (var el in items)
        {
            var idPart = string.IsNullOrEmpty(el.AutomationId) ? "" : $" id={el.AutomationId}";
            var state = el.IsEnabled ? "" : " [disabled]";
            sb.AppendLine($"- [{el.ControlType}] \"{el.Name}\"{idPart}{state} @ ({el.CenterNormX:0},{el.CenterNormY:0})");
        }
        return sb.ToString();
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
