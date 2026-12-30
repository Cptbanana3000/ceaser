using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Caesar.App.Models;

namespace Caesar.App.Agent;

/// <summary>
/// Persistent self-learning episodic memory for Caesar (%APPDATA%\Caesar\memory.json).
/// Automatically records failure->correction lessons, calibrated UI/game grids, and user-taught rules
/// per application or website, recalling them on every future autonomous or voice session.
/// </summary>
public sealed class AgentMemoryService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly object _lock = new();
    private AgentMemoryStore _store;

    public static string DefaultMemoryPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Caesar",
            "memory.json");

    public AgentMemoryService(string? customPath = null)
    {
        _path = string.IsNullOrWhiteSpace(customPath) ? DefaultMemoryPath : customPath;
        _store = LoadInternal();
    }

    public int TotalLessonCount
    {
        get
        {
            lock (_lock)
            {
                return _store.Profiles.Values.Sum(p => p.Lessons.Count);
            }
        }
    }

    public int TotalProfileCount
    {
        get
        {
            lock (_lock)
            {
                return _store.Profiles.Count;
            }
        }
    }

    /// <summary>
    /// Extracts a stable app/domain key from a Windows title + process name
    /// (e.g., "Play • lichess.org - Brave" -> "lichess.org", "YouTube - Brave" -> "youtube", "Blender" -> "blender").
    /// </summary>
    public static string ResolveAppKey(string? windowTitle, string? processName)
    {
        var title = (windowTitle ?? string.Empty).Trim();
        var proc = (processName ?? string.Empty).Trim().ToLowerInvariant();

        // Check for explicit domains in browser titles first (e.g. lichess.org, chess.com, github.com)
        var domainMatch = Regex.Match(title, @"\b([a-zA-Z0-9-]+\.(?:org|com|net|io|ai|gg|dev|app))\b", RegexOptions.IgnoreCase);
        if (domainMatch.Success)
            return domainMatch.Groups[1].Value.ToLowerInvariant();

        // Well-known web apps inside browsers
        if (proc is "brave" or "chrome" or "msedge" or "firefox" or "opera" or "vivaldi")
        {
            var lower = title.ToLowerInvariant();
            if (lower.Contains("lichess")) return "lichess.org";
            if (lower.Contains("chess.com") || lower.Contains("chess -")) return "chess.com";
            if (lower.Contains("youtube")) return "youtube";
            if (lower.Contains("google docs")) return "google-docs";
            if (lower.Contains("google sheets")) return "google-sheets";
            if (lower.Contains("gmail")) return "gmail";
            if (lower.Contains("poki")) return "poki.com";

            // Strip trailing browser suffix ("Page Title - Brave") and marketing tails ("Play Online...")
            var dashIdx = title.LastIndexOf(" - ", StringComparison.Ordinal);
            var clean = dashIdx > 2 ? title[..dashIdx].Trim() : title;
            clean = Regex.Replace(clean, @"\b(play online.*|free online.*)$", string.Empty, RegexOptions.IgnoreCase).Trim(' ', '-', '—', '|', '!');
            if (!string.IsNullOrWhiteSpace(clean))
            {
                var slug = Regex.Replace(clean.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
                if (slug.Length > 32) slug = slug[..32].Trim('-');
                if (!string.IsNullOrWhiteSpace(slug)) return $"web:{slug}";
            }
        }

        if (!string.IsNullOrWhiteSpace(proc))
            return proc;

        return "desktop";
    }

    public AppMemoryProfile GetOrCreateProfile(string appKey)
    {
        var key = NormalizeKey(appKey);
        lock (_lock)
        {
            if (!_store.Profiles.TryGetValue(key, out var profile))
            {
                profile = new AppMemoryProfile { AppKey = key };
                _store.Profiles[key] = profile;
            }
            return profile;
        }
    }

    public void RecordLesson(string appKey, string lessonText, string category = "correction")
    {
        if (string.IsNullOrWhiteSpace(lessonText) || IsIgnoredInternalAppKey(appKey)) return;
        var clean = lessonText.Trim();
        if (clean.Length > 260) clean = clean[..260] + "...";

        lock (_lock)
        {
            var profile = GetOrCreateProfile(appKey);
            var existing = profile.Lessons.FirstOrDefault(l => IsNearDuplicate(l.Text, clean));
            if (existing is not null)
            {
                existing.Text = clean;
                existing.ReinforcementCount++;
                existing.UpdatedAtUtc = DateTime.UtcNow;
                if (category == "user") existing.Category = "user";
            }
            else
            {
                profile.Lessons.Add(new LearnedLesson
                {
                    Text = clean,
                    Category = category,
                    ReinforcementCount = 1,
                    UpdatedAtUtc = DateTime.UtcNow
                });

                // Keep top 16 most useful lessons per app
                if (profile.Lessons.Count > 16)
                {
                    profile.Lessons = profile.Lessons
                        .OrderByDescending(l => l.Category == "user" ? 1 : 0)
                        .ThenByDescending(l => l.ReinforcementCount)
                        .ThenByDescending(l => l.UpdatedAtUtc)
                        .Take(16)
                        .ToList();
                }
            }

            profile.LastUpdatedUtc = DateTime.UtcNow;
            SaveInternal();
        }
    }

    public void SaveGridCalibration(string appKey, LearnedGridCalibration grid)
    {
        if (grid is null || !grid.Bounds.IsValid || string.IsNullOrWhiteSpace(grid.Name) || IsIgnoredInternalAppKey(appKey)) return;
        lock (_lock)
        {
            var profile = GetOrCreateProfile(appKey);
            var clamped = grid.Bounds;
            profile.Grids[grid.Name.Trim()] = new LearnedGridCalibration
            {
                Name = grid.Name.Trim(),
                Cols = Math.Clamp(grid.Cols, 1, 26),
                Rows = Math.Clamp(grid.Rows, 1, 26),
                Left = clamped.Left,
                Top = clamped.Top,
                Right = clamped.Right,
                Bottom = clamped.Bottom,
                Flipped = grid.Flipped,
                LastVerifiedUtc = DateTime.UtcNow
            };
            profile.LastUpdatedUtc = DateTime.UtcNow;
            SaveInternal();
        }
    }

    public LearnedGridCalibration? TryGetGrid(string appKey, string gridName)
    {
        lock (_lock)
        {
            if (!_store.Profiles.TryGetValue(NormalizeKey(appKey), out var profile))
                return null;
            return profile.Grids.TryGetValue(gridName.Trim(), out var grid) ? grid : null;
        }
    }

    public IReadOnlyList<LearnedGridCalibration> GetGridsForApp(string appKey)
    {
        lock (_lock)
        {
            if (!_store.Profiles.TryGetValue(NormalizeKey(appKey), out var profile))
                return Array.Empty<LearnedGridCalibration>();
            return profile.Grids.Values.ToList();
        }
    }

    public void RecordActionOutcome(string appKey, bool verifiedChanged, bool wasRetryCorrection = false)
    {
        if (IsIgnoredInternalAppKey(appKey)) return;
        lock (_lock)
        {
            var profile = GetOrCreateProfile(appKey);
            if (verifiedChanged)
            {
                profile.VerifiedActions++;
                if (wasRetryCorrection) profile.CorrectedFailures++;
            }
            profile.LastUpdatedUtc = DateTime.UtcNow;
            SaveInternal();
        }
    }

    public void RecordAutonomousRunStart(string appKey)
    {
        if (IsIgnoredInternalAppKey(appKey)) return;
        lock (_lock)
        {
            var profile = GetOrCreateProfile(appKey);
            profile.TotalAutonomousRuns++;
            profile.LastUpdatedUtc = DateTime.UtcNow;
            SaveInternal();
        }
    }

    public void SaveReflexScript(string appKey, string name, string code, string notes = "", double bestFps = 0)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code) || IsIgnoredInternalAppKey(appKey) || IsShellFallbackAppKey(appKey))
            return;
        var cleanName = name.Trim();
        var trimmedCode = code.Length > 6000 ? code[..6000] : code;
        lock (_lock)
        {
            var profile = GetOrCreateProfile(appKey);
            profile.ReflexScripts[cleanName] = new SavedReflexScript
            {
                Name = cleanName,
                Code = trimmedCode,
                Notes = notes.Length > 260 ? notes[..260] : notes,
                BestFps = Math.Round(bestFps, 1),
                UpdatedAtUtc = DateTime.UtcNow
            };
            // Keep at most 3 latest reflex scripts per app
            if (profile.ReflexScripts.Count > 3)
            {
                var keep = profile.ReflexScripts
                    .OrderByDescending(kv => kv.Value.UpdatedAtUtc)
                    .Take(3)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                profile.ReflexScripts = keep;
            }
            profile.LastUpdatedUtc = DateTime.UtcNow;
            SaveInternal();
        }
    }

    public string FormatRecallContext(string appKey)
    {
        lock (_lock)
        {
            var key = NormalizeKey(appKey);
            if (!_store.Profiles.TryGetValue(key, out var profile))
                return string.Empty;

            if (profile.Lessons.Count == 0 && profile.Grids.Count == 0 && profile.ReflexScripts.Count == 0)
                return string.Empty;

            var sb = new StringBuilder();
            sb.AppendLine($"SELF-LEARNING MEMORY FOR '{profile.AppKey}' (runs={profile.TotalAutonomousRuns}, verified={profile.VerifiedActions}, self-corrected={profile.CorrectedFailures}):");

            foreach (var lesson in profile.Lessons
                         .OrderByDescending(l => l.Category == "user" ? 1 : 0)
                         .ThenByDescending(l => l.ReinforcementCount)
                         .ThenByDescending(l => l.UpdatedAtUtc)
                         .Take(10))
            {
                sb.AppendLine($"- [{lesson.Category}] {lesson.Text}");
            }

            foreach (var grid in profile.Grids.Values.Take(3))
            {
                sb.AppendLine($"- [calibrated_grid '{grid.Name}'] {grid.Cols}x{grid.Rows} bounds=({grid.Left:0.0},{grid.Top:0.0},{grid.Right:0.0},{grid.Bottom:0.0}) flipped={grid.Flipped}");
            }

            foreach (var script in profile.ReflexScripts.Values.OrderByDescending(s => s.UpdatedAtUtc).Take(1))
            {
                sb.AppendLine($"- [saved_reflex '{script.Name}' ({script.BestFps:0} FPS)] {script.Notes}");
                var snippet = script.Code.Length > 1800 ? script.Code[..1800] + "\n# ...[truncated]" : script.Code;
                sb.AppendLine("```python");
                sb.AppendLine(snippet);
                sb.AppendLine("```");
            }

            return sb.ToString().TrimEnd();
        }
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _store = new AgentMemoryStore();
            SaveInternal();
        }
    }

    private static string NormalizeKey(string appKey) =>
        string.IsNullOrWhiteSpace(appKey) ? "desktop" : appKey.Trim().ToLowerInvariant();

    private static bool IsNearDuplicate(string a, string b)
    {
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase)) return true;
        var ta = Tokenize(a);
        var tb = Tokenize(b);
        if (ta.Count == 0 || tb.Count == 0) return false;
        int overlap = ta.Intersect(tb).Count();
        double jaccard = (double)overlap / Math.Max(1, ta.Union(tb).Count());
        return jaccard >= 0.65;
    }

    private static HashSet<string> Tokenize(string s) =>
        Regex.Split(s.ToLowerInvariant(), @"[^a-z0-9]+")
            .Where(t => t.Length >= 3)
            .ToHashSet();

    public static bool IsIgnoredInternalAppKey(string? appKey)
    {
        var k = (appKey ?? string.Empty).Trim().ToLowerInvariant();
        return k is "caesar" or "caesar.app" or "freefall" or "freefall.app";
    }

    /// <summary>
    /// Shell / desktop fallback keys that should NOT overwrite a real active application key
    /// (e.g. when the user clicks the taskbar or Stop button at the end of an autonomous task).
    /// </summary>
    public static bool IsShellFallbackAppKey(string? appKey)
    {
        var k = (appKey ?? string.Empty).Trim().ToLowerInvariant();
        return k is "" or "explorer" or "desktop" or "shellexperiencehost" or "searchhost" or "startmenuexperiencehost" or "applicationframehost";
    }

    private AgentMemoryStore LoadInternal()
    {
        try
        {
            if (File.Exists(_path))
            {
                var json = File.ReadAllText(_path);
                var loaded = JsonSerializer.Deserialize<AgentMemoryStore>(json, JsonOpts);
                if (loaded is not null)
                {
                    // Clean up any legacy self-focus profile entries (e.g. clicking Caesar's own floating pill)
                    var bogusKeys = loaded.Profiles.Keys.Where(IsIgnoredInternalAppKey).ToList();
                    if (bogusKeys.Count > 0)
                    {
                        foreach (var bk in bogusKeys) loaded.Profiles.Remove(bk);
                        try
                        {
                            File.WriteAllText(_path, JsonSerializer.Serialize(loaded, JsonOpts));
                        }
                        catch { }
                    }
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            CaesarLogger.Warn($"Memory load fallback to empty store: {ex.Message}");
        }
        return new AgentMemoryStore();
    }

    private void SaveInternal()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(_store, JsonOpts);
            File.WriteAllText(_path, json);
        }
        catch (Exception ex)
        {
            CaesarLogger.Warn($"Memory save failed: {ex.Message}");
        }
    }
}
