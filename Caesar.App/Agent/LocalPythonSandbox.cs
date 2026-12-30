using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Caesar.App.Models;

namespace Caesar.App.Agent;

public sealed record PythonSandboxResult(bool Ok, string Output, string? Error, long ElapsedMs);

/// <summary>
/// Safe, isolated local Python 3 computation sandbox for Caesar's System-2 Brain.
/// Allows System 2 to run fast algorithmic reasoning (math, geometry, data transforms,
/// puzzle/CSP solvers, game-tree tactical checks) in <150-500ms while blocking destructive
/// filesystem, process-spawning, registry, and network operations.
/// </summary>
public sealed class LocalPythonSandbox
{
    private static readonly Regex[] BlockedPatterns =
    {
        new(@"\bimport\s+(subprocess|ctypes|winreg|socket|urllib|http|requests|ftplib|smtplib|shutil|webbrowser)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bfrom\s+(subprocess|ctypes|winreg|socket|urllib|http|requests|ftplib|smtplib|shutil|webbrowser)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bos\.(system|popen|remove|unlink|rmdir|removedirs|rename|replace|startfile|kill|exec\w*|spawn\w*)\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bpathlib\.Path\b.*\.(unlink|rmdir|write_text|write_bytes)\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bopen\s*\([^)]*['""][wa+x]", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(__import__|eval|exec)\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled)
    };

    private string? _cachedPythonExe;
    private readonly string _sandboxDir;

    public LocalPythonSandbox()
    {
        _sandboxDir = Path.Combine(Path.GetTempPath(), "CaesarPythonSandbox");
    }

    public static (bool IsSafe, string? Violation) ValidateCodeSafety(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return (false, "Python code cannot be empty.");

        if (code.Length > 24000)
            return (false, "Python code exceeds 24 KB sandbox limit.");

        foreach (var rx in BlockedPatterns)
        {
            var m = rx.Match(code);
            if (m.Success)
                return (false, $"Blocked unsafe operation in computation sandbox: '{m.Value}'. Use pure Python computation only.");
        }

        return (true, null);
    }

    public async Task<PythonSandboxResult> ExecuteAsync(
        string code,
        int timeoutMs = 6000,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var (isSafe, violation) = ValidateCodeSafety(code);
        if (!isSafe)
        {
            sw.Stop();
            return new PythonSandboxResult(false, string.Empty, violation, sw.ElapsedMilliseconds);
        }

        var pythonExe = ResolvePythonExecutable();
        if (string.IsNullOrWhiteSpace(pythonExe))
        {
            sw.Stop();
            return new PythonSandboxResult(false, string.Empty, "Python 3 executable not found on PATH.", sw.ElapsedMilliseconds);
        }

        Directory.CreateDirectory(_sandboxDir);
        var scriptPath = Path.Combine(_sandboxDir, $"step_{Guid.NewGuid():N}.py");

        try
        {
            await File.WriteAllTextAsync(scriptPath, code, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = $"-I -B \"{scriptPath}\"",
                WorkingDirectory = _sandboxDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            using var proc = Process.Start(psi);
            if (proc is null)
                return new PythonSandboxResult(false, string.Empty, "Failed to start Python sandbox process.", sw.ElapsedMilliseconds);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Math.Clamp(timeoutMs, 1000, 12000));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                sw.Stop();
                return new PythonSandboxResult(false, string.Empty, $"Python computation timed out after {timeoutMs}ms.", sw.ElapsedMilliseconds);
            }

            var stdout = (await stdoutTask).Trim();
            var stderr = (await stderrTask).Trim();
            sw.Stop();

            if (stdout.Length > 3000) stdout = stdout[..3000] + "\n...[truncated]";
            if (stderr.Length > 1200) stderr = stderr[..1200] + "\n...[truncated]";

            bool ok = proc.ExitCode == 0;
            CaesarLogger.Info($"PythonSandbox: ok={ok} ms={sw.ElapsedMilliseconds} outLen={stdout.Length}");
            return new PythonSandboxResult(ok, stdout, ok ? null : (string.IsNullOrWhiteSpace(stderr) ? $"Exit code {proc.ExitCode}" : stderr), sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new PythonSandboxResult(false, string.Empty, $"Sandbox execution error: {ex.Message}", sw.ElapsedMilliseconds);
        }
        finally
        {
            try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { }
        }
    }

    private string? ResolvePythonExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_cachedPythonExe) && File.Exists(_cachedPythonExe))
            return _cachedPythonExe;

        // Check PATH and common Windows Python locations
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "python.exe", "python3.exe" })
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), name);
                    if (File.Exists(full) && !full.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedPythonExe = full;
                        return full;
                    }
                }
                catch { }
            }
        }

        // Fallback to py launcher if present
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var py = Path.Combine(dir.Trim(), "py.exe");
                if (File.Exists(py))
                {
                    _cachedPythonExe = py;
                    return py;
                }
            }
            catch { }
        }

        return null;
    }
}
