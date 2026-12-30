using System.IO;

namespace Caesar.App.Models;

/// <summary>
/// Lightweight local diagnostic logger (%APPDATA%\Caesar\caesar.log).
/// Never logs API keys or sensitive user content; auto-rotates at 128 KB.
/// </summary>
public static class CaesarLogger
{
    private static readonly object LockObj = new();

    public static string LogPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Caesar",
            "caesar.log");

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (LockObj)
            {
                var path = LogPath;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024)
                {
                    var prev = path + ".prev";
                    if (File.Exists(prev)) File.Delete(prev);
                    File.Move(path, prev);
                }

                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(path, line);
            }
        }
        catch
        {
            // Never let diagnostic logging interrupt runtime execution.
        }
    }
}
