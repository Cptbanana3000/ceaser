using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Caesar.App.Native;

public sealed record WindowSummary(
    IntPtr Handle,
    string Title,
    string ProcessName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsMinimized = false,
    bool IsForeground = false);

/// <summary>
/// Universal Windows application launcher & window manager.
/// Finds and launches Start Menu apps, Registry App Paths, Program Files executables (e.g. Blender, VS Code, Chrome),
/// PATH binaries, UWP / Windows Store apps, folders, and URLs.
/// </summary>
public sealed class AppLauncherService
{
    private static volatile List<string>? _cachedShortcuts;
    private static volatile List<(string Name, string AppId)>? _cachedStartApps;
    private static readonly object _cacheLock = new();

    public void WarmCacheInBackground()
    {
        _ = Task.Run(() =>
        {
            try { _ = GetOrBuildShortcutIndex(); } catch { }
            try { _ = GetOrBuildStartAppsIndex(); } catch { }
        });
    }

    private static readonly Dictionary<string, string[]> BuiltinAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = new[] { "chrome", "Google Chrome" },
        ["brave"] = new[] { "brave", "Brave Browser", "Brave" },
        ["edge"] = new[] { "msedge", "Microsoft Edge" },
        ["firefox"] = new[] { "firefox", "Mozilla Firefox" },
        ["antigravity"] = new[] { "antigravity", "Antigravity" },
        ["anti gravity"] = new[] { "antigravity", "Antigravity" },
        ["vscode"] = new[] { "code", "Visual Studio Code" },
        ["vs code"] = new[] { "code", "Visual Studio Code" },
        ["cursor"] = new[] { "cursor", "Cursor" },
        ["claude"] = new[] { "claude", "Claude" },
        ["blender"] = new[] { "blender", "Blender" },
        ["notepad"] = new[] { "notepad.exe" },
        ["calculator"] = new[] { "calc.exe" },
        ["calc"] = new[] { "calc.exe" },
        ["explorer"] = new[] { "explorer.exe" },
        ["files"] = new[] { "explorer.exe" },
        ["terminal"] = new[] { "wt.exe", "powershell.exe" },
        ["powershell"] = new[] { "powershell.exe" },
        ["cmd"] = new[] { "cmd.exe" },
        ["paint"] = new[] { "mspaint.exe" },
        ["settings"] = new[] { "ms-settings:" },
        ["spotify"] = new[] { "spotify", "Spotify" },
        ["discord"] = new[] { "discord", "Discord" },
        ["slack"] = new[] { "slack", "Slack" },
        ["notion"] = new[] { "notion", "Notion" },
        ["steam"] = new[] { "steam", "Steam" },
        ["obs"] = new[] { "obs64", "OBS Studio" },
        ["word"] = new[] { "winword", "Word" },
        ["excel"] = new[] { "excel", "Excel" },
        ["powerpoint"] = new[] { "powerpnt", "PowerPoint" }
    };

    public (bool Success, string Message) Launch(string appNameOrPath, string? arguments = null, bool forceNewInstance = false)
    {
        if (string.IsNullOrWhiteSpace(appNameOrPath))
            return (false, "Application name or path was empty.");

        var query = appNameOrPath.Trim().Trim('"');

        // 1. Direct URL or Windows URI protocol (https://, ms-settings:, etc.)
        if (query.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || query.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || query.Contains("://", StringComparison.Ordinal)
            || query.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
        {
            return StartShellExecute(query, arguments);
        }

        // 2. Direct file or folder path
        if (File.Exists(query) || Directory.Exists(query))
        {
            return StartShellExecute(query, arguments);
        }

        // Expand alias candidates
        var candidates = new List<string> { query };
        if (BuiltinAliases.TryGetValue(query, out var aliases))
            candidates.AddRange(aliases);

        // 2.5 Fast-path: if the app is already open (even minimized to taskbar!), restore & focus it immediately.
        if (!forceNewInstance && string.IsNullOrWhiteSpace(arguments))
        {
            var runningMatch = FindMatchingWindow(ListOpenWindows(), candidates);
            if (runningMatch is not null)
            {
                bool wasMinimized = runningMatch.IsMinimized;
                bool focused = Win32Api.ForceForegroundWindow(runningMatch.Handle);
                var action = wasMinimized ? "Restored from taskbar and focused" : "Focused already-open";
                var suffix = focused ? "" : " (activation requested)";
                return (true, $"{action} '{runningMatch.Title}' ({runningMatch.ProcessName}){suffix}.");
            }
        }

        // 3. Registry App Paths (HKLM & HKCU)
        foreach (var candidate in candidates)
        {
            var regPath = ResolveFromRegistryAppPaths(candidate);
            if (regPath is not null)
                return StartShellExecute(regPath, arguments);
        }

        // 4. Start Menu shortcuts (.lnk) — finds installed apps like Blender, Photoshop, Unity, OBS, Steam, etc.
        var shortcut = ResolveFromStartMenu(candidates);
        if (shortcut is not null)
            return StartShellExecute(shortcut, arguments);

        // 5. Well-known Blender / Program Files install locations (common when no shortcut exists)
        var programFileHit = ResolveFromProgramFiles(candidates);
        if (programFileHit is not null)
            return StartShellExecute(programFileHit, arguments);

        // 6. Windows Store / UWP / MSIX apps via Get-StartApps -> shell:AppsFolder\<AppID>
        var uwpAppId = ResolveFromStartApps(candidates);
        if (uwpAppId is not null)
            return StartShellExecute("explorer.exe", $@"shell:AppsFolder\{uwpAppId}");

        // 7. Direct ShellExecute via Windows PATH (notepad.exe, calc.exe, wt.exe, code, etc.)
        foreach (var candidate in candidates)
        {
            var direct = StartShellExecute(candidate, arguments);
            if (direct.Success)
                return direct;
        }

        return (false, $"Could not find application '{appNameOrPath}'. Try providing its full path or opening it via Start Menu hotkey.");
    }

    public IReadOnlyList<WindowSummary> ListOpenWindows()
    {
        var list = new List<WindowSummary>();
        var ownPid = (uint)Environment.ProcessId;
        var fgHwnd = Win32Api.GetForegroundWindow();

        Win32Api.EnumWindows((hWnd, _) =>
        {
            if (!Win32Api.IsWindowVisible(hWnd)) return true;
            if (Win32Api.IsWindowCloaked(hWnd)) return true;

            var title = Win32Api.GetWindowTitle(hWnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            bool isMinimized = Win32Api.IsIconic(hWnd);
            Win32Api.GetWindowRect(hWnd, out var rect);

            // Minimized windows have sentinel rect (-32000,-32000) and small height — NEVER drop them!
            if (!isMinimized && (rect.Width <= 40 || rect.Height <= 40)) return true;

            Win32Api.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == ownPid) return true;

            var procName = Win32Api.GetProcessNameSafe(pid);
            if (procName.Equals("Caesar", StringComparison.OrdinalIgnoreCase)
                || procName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase))
                return true;

            list.Add(new WindowSummary(
                hWnd,
                title,
                procName,
                rect.Left,
                rect.Top,
                rect.Width,
                rect.Height,
                IsMinimized: isMinimized,
                IsForeground: hWnd == fgHwnd));
            return true;
        }, IntPtr.Zero);

        return list
            .OrderByDescending(w => w.IsForeground)
            .ThenBy(w => w.IsMinimized)
            .ToList();
    }

    public (bool Success, string Message, IntPtr Handle) FocusWindow(string titleOrProcess)
    {
        if (string.IsNullOrWhiteSpace(titleOrProcess))
            return (false, "Target window name was empty.", IntPtr.Zero);

        var candidates = new List<string> { titleOrProcess.Trim() };
        if (BuiltinAliases.TryGetValue(titleOrProcess.Trim(), out var aliases))
            candidates.AddRange(aliases);

        var match = FindMatchingWindow(ListOpenWindows(), candidates);
        if (match is null)
            return (false, $"No open or minimized window matched '{titleOrProcess}'.", IntPtr.Zero);

        bool wasMinimized = match.IsMinimized;
        bool focused = Win32Api.ForceForegroundWindow(match.Handle);
        var verb = wasMinimized ? "Restored and focused" : "Focused";
        return (true, $"{verb} window '{match.Title}' ({match.ProcessName}, foreground={focused}).", match.Handle);
    }

    public static string NormalizeToken(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var s = input.Trim().ToLowerInvariant();
        if (s.EndsWith(".exe", StringComparison.Ordinal))
            s = s[..^4];
        var chars = s.Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    public static WindowSummary? FindMatchingWindow(IReadOnlyList<WindowSummary> windows, IEnumerable<string> candidates)
    {
        var rawList = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var normList = rawList.Select(NormalizeToken).Where(n => n.Length > 0).Distinct().ToList();

        // 1. Exact normalized process name match (e.g. "Anti Gravity" -> "antigravity" == "Antigravity")
        foreach (var norm in normList)
        {
            var hit = windows.FirstOrDefault(w => NormalizeToken(w.ProcessName) == norm);
            if (hit is not null) return hit;
        }

        // 2. Process name contains candidate (normalized)
        foreach (var norm in normList)
        {
            if (norm.Length < 3) continue;
            var hit = windows.FirstOrDefault(w => NormalizeToken(w.ProcessName).Contains(norm, StringComparison.Ordinal));
            if (hit is not null) return hit;
        }

        // 3. Window title contains raw or normalized candidate
        foreach (var raw in rawList)
        {
            var hit = windows.FirstOrDefault(w => w.Title.Contains(raw, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }

        foreach (var norm in normList)
        {
            if (norm.Length < 3) continue;
            var hit = windows.FirstOrDefault(w => NormalizeToken(w.Title).Contains(norm, StringComparison.Ordinal));
            if (hit is not null) return hit;
        }

        return null;
    }

    public static string? ResolveFromRegistryAppPaths(string candidate)
    {
        var exeName = candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? candidate
            : candidate + ".exe";

        var subKeyPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey(subKeyPath);
                var val = key?.GetValue(null)?.ToString()?.Trim('"');
                if (!string.IsNullOrWhiteSpace(val) && File.Exists(val))
                    return val;
            }
            catch { }
        }
        return null;
    }

    public static string? ResolveFromStartMenu(IEnumerable<string> candidates)
    {
        var candidateList = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        var allLinks = GetOrBuildShortcutIndex();

        // Exact stem match first, then substring match (preferring shortest clean name).
        foreach (var c in candidateList)
        {
            var exact = allLinks.FirstOrDefault(p =>
                Path.GetFileNameWithoutExtension(p).Equals(c, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }

        foreach (var c in candidateList)
        {
            var partial = allLinks
                .Where(p => Path.GetFileNameWithoutExtension(p).Contains(c, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => Path.GetFileNameWithoutExtension(p).Length)
                .FirstOrDefault();
            if (partial is not null) return partial;
        }

        return null;
    }

    private static List<string> GetOrBuildShortcutIndex()
    {
        var cached = _cachedShortcuts;
        if (cached is not null) return cached;

        lock (_cacheLock)
        {
            if (_cachedShortcuts is not null) return _cachedShortcuts;
            var dirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            }.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d));

            var allLinks = new List<string>();
            foreach (var dir in dirs)
            {
                try
                {
                    allLinks.AddRange(Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories));
                }
                catch { }
            }
            _cachedShortcuts = allLinks;
            return allLinks;
        }
    }

    public static string? ResolveFromProgramFiles(IEnumerable<string> candidates)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        }.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d));

        foreach (var candidate in candidates)
        {
            var exeName = candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? candidate
                : candidate + ".exe";

            // Fast targeted check for common folder structures (depth <= 2) so we never freeze scanning all of Program Files.
            foreach (var root in roots)
            {
                try
                {
                    foreach (var topDir in Directory.EnumerateDirectories(root))
                    {
                        var dirName = Path.GetFileName(topDir);
                        if (!dirName.Contains(candidate, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var direct = Path.Combine(topDir, exeName);
                        if (File.Exists(direct)) return direct;

                        foreach (var subDir in Directory.EnumerateDirectories(topDir).OrderByDescending(s => s))
                        {
                            var nested = Path.Combine(subDir, exeName);
                            if (File.Exists(nested)) return nested;
                        }
                    }
                }
                catch { }
            }
        }

        return null;
    }

    public static string? ResolveFromStartApps(IEnumerable<string> candidates)
    {
        var list = candidates.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        if (list.Count == 0) return null;

        var entries = GetOrBuildStartAppsIndex();
        foreach (var c in list)
        {
            var exact = entries.FirstOrDefault(e => e.Name.Equals(c, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(exact.AppId)) return exact.AppId;
        }
        foreach (var c in list)
        {
            var partial = entries
                .Where(e => e.Name.Contains(c, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.Name.Length)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(partial.AppId)) return partial.AppId;
        }

        return null;
    }

    private static List<(string Name, string AppId)> GetOrBuildStartAppsIndex()
    {
        var cached = _cachedStartApps;
        if (cached is not null) return cached;

        lock (_cacheLock)
        {
            if (_cachedStartApps is not null) return _cachedStartApps;
            var entries = new List<(string Name, string AppId)>();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -NonInteractive -Command \"Get-StartApps | ForEach-Object { $_.Name + '|' + $_.AppID }\"",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(3500);
                    entries = output
                        .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(line => line.Split('|', 2))
                        .Where(parts => parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                        .Select(parts => (Name: parts[0].Trim(), AppId: parts[1].Trim()))
                        .ToList();
                }
            }
            catch { }

            _cachedStartApps = entries;
            return entries;
        }
    }

    private static (bool Success, string Message) StartShellExecute(string target, string? arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = target,
                Arguments = arguments ?? string.Empty,
                UseShellExecute = true
            };
            Process.Start(psi);
            return (true, $"Launched '{target}'.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to launch '{target}': {ex.Message}");
        }
    }
}
