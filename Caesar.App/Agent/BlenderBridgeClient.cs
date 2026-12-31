using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Caesar.App.Native;

namespace Caesar.App.Agent;

public sealed record BlenderBridgeResponse(
    bool Ok,
    string Output,
    string? Error,
    string? SceneSummary,
    int? BlenderPid = null,
    string? BlendFile = null);

/// <summary>
/// Local TCP JSON-RPC client for the Caesar Blender Live Bridge add-on (default 127.0.0.1:9876).
/// Allows real-time 3D modeling, modifiers, materials, and lighting directly inside an open Blender viewport,
/// with persistent timer support and multi-instance PID verification.
/// </summary>
public sealed class BlenderBridgeClient
{
    public static string BuildRequestJson(string command, string? code = null)
    {
        var req = new JsonObject { ["cmd"] = command };
        if (code is not null)
            req["code"] = code;
        return req.ToJsonString() + "\n";
    }

    public static BlenderBridgeResponse ParseResponseJson(string rawLine)
    {
        try
        {
            var obj = JsonNode.Parse(rawLine)?.AsObject();
            if (obj is null)
                return new BlenderBridgeResponse(false, string.Empty, "Invalid JSON from Blender bridge.", null);

            bool ok = obj["ok"]?.GetValue<bool>() ?? false;
            string output = obj["output"]?.GetValue<string>() ?? string.Empty;
            string? error = obj["error"]?.GetValue<string>();
            string? scene = obj["scene"]?.GetValue<string>();

            int? pid = null;
            var pidNode = obj["pid"];
            if (pidNode is not null)
            {
                try { pid = pidNode.GetValue<int>(); }
                catch
                {
                    if (int.TryParse(pidNode.ToString(), out int parsedPid))
                        pid = parsedPid;
                }
            }

            string? blendFile = obj["blend_file"]?.GetValue<string>();
            return new BlenderBridgeResponse(ok, output, error, scene, pid, blendFile);
        }
        catch (Exception ex)
        {
            return new BlenderBridgeResponse(false, string.Empty, $"Bridge parse error: {ex.Message}", null);
        }
    }

    public async Task<bool> PingAsync(string host, int port, CancellationToken ct = default)
    {
        var res = await PingDetailedAsync(host, port, ct);
        return res.Ok;
    }

    public Task<BlenderBridgeResponse> PingDetailedAsync(string host, int port, CancellationToken ct = default) =>
        SendRequestAsync(host, port, "ping", null, TimeSpan.FromSeconds(2), ct);

    public Task<BlenderBridgeResponse> GetSceneInfoAsync(string host, int port, CancellationToken ct = default) =>
        SendRequestAsync(host, port, "scene_info", null, TimeSpan.FromSeconds(4), ct);

    public Task<BlenderBridgeResponse> ExecutePythonAsync(
        string host,
        int port,
        string pythonCode,
        CancellationToken ct = default) =>
        SendRequestAsync(host, port, "exec", pythonCode, TimeSpan.FromSeconds(15), ct);

    /// <summary>
    /// Detects if a different Blender process is currently in the foreground than the one hosting
    /// the TCP bridge, and brings the bridge-connected Blender window to the foreground so visual
    /// verification and user observation always target the exact scene being modified.
    /// </summary>
    public static (bool WasMismatched, bool FocusedBridgeWindow, string Note) EnsureConnectedBlenderFocused(int? bridgePid)
    {
        if (bridgePid is null || bridgePid <= 0)
            return (false, false, string.Empty);

        try
        {
            var fgHwnd = Win32Api.GetForegroundWindow();
            uint fgPid = 0;
            if (fgHwnd != IntPtr.Zero)
                Win32Api.GetWindowThreadProcessId(fgHwnd, out fgPid);

            if (fgPid == (uint)bridgePid.Value)
                return (false, false, string.Empty);

            var fgProc = fgPid != 0 ? Win32Api.GetProcessNameSafe(fgPid) : string.Empty;
            bool fgWasOtherBlender = fgProc.Contains("blender", StringComparison.OrdinalIgnoreCase);

            IntPtr targetHwnd = FindMainWindowForPid((uint)bridgePid.Value);
            if (targetHwnd != IntPtr.Zero)
            {
                bool focused = Win32Api.ForceForegroundWindow(targetHwnd);
                var note = fgWasOtherBlender
                    ? $"Multiple Blender windows detected (foreground PID {fgPid} != bridge PID {bridgePid}); switched focus to connected Blender PID {bridgePid}."
                    : $"Focused connected Blender window (PID {bridgePid}).";
                return (fgWasOtherBlender, focused, note);
            }

            if (fgWasOtherBlender)
            {
                return (
                    true,
                    false,
                    $"WARNING: Bridge is connected to background Blender PID {bridgePid}, NOT foreground Blender PID {fgPid}. Close the extra Blender window so port 9876 targets the active window.");
            }
        }
        catch { }

        return (false, false, string.Empty);
    }

    private static IntPtr FindMainWindowForPid(uint targetPid)
    {
        IntPtr found = IntPtr.Zero;
        Win32Api.EnumWindows((hWnd, _) =>
        {
            if (!Win32Api.IsWindowVisible(hWnd)) return true;
            Win32Api.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid != targetPid) return true;
            var title = Win32Api.GetWindowTitle(hWnd);
            if (string.IsNullOrWhiteSpace(title)) return true;
            found = hWnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static async Task<BlenderBridgeResponse> SendRequestAsync(
        string host,
        int port,
        string command,
        string? code,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, linked.Token);
            await using var stream = client.GetStream();

            var payloadBytes = Encoding.UTF8.GetBytes(BuildRequestJson(command, code));
            await stream.WriteAsync(payloadBytes, linked.Token);
            await stream.FlushAsync(linked.Token);

            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var line = await reader.ReadLineAsync(linked.Token);
            if (string.IsNullOrWhiteSpace(line))
                return new BlenderBridgeResponse(false, string.Empty, "Empty response from Blender bridge.", null);

            return ParseResponseJson(line);
        }
        catch (SocketException)
        {
            return new BlenderBridgeResponse(
                false,
                string.Empty,
                $"Blender Live Bridge is not listening on {host}:{port}. Open Blender and enable the 'Caesar Live Bridge' add-on (or control Blender via normal mouse/hotkeys).",
                null);
        }
        catch (OperationCanceledException)
        {
            return new BlenderBridgeResponse(false, string.Empty, "Timed out waiting for Blender Live Bridge.", null);
        }
        catch (Exception ex)
        {
            return new BlenderBridgeResponse(false, string.Empty, $"Blender bridge error: {ex.Message}", null);
        }
    }

    /// <summary>
    /// Copies caesar_blender_bridge.py into every detected Blender user addons directory on Windows.
    /// </summary>
    public static (int InstalledCount, string Message) InstallAddonToDetectedBlenders(string sourceScriptPath)
    {
        if (!File.Exists(sourceScriptPath))
            return (0, $"Add-on script not found at '{sourceScriptPath}'.");

        var blenderRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Blender Foundation",
            "Blender");

        if (!Directory.Exists(blenderRoot))
            return (0, "No Blender user profile folder found yet. Launch Blender once, then click Install Bridge again.");

        int installed = 0;
        var targets = new List<string>();
        foreach (var versionDir in Directory.EnumerateDirectories(blenderRoot))
        {
            var addonsDir = Path.Combine(versionDir, "scripts", "addons");
            Directory.CreateDirectory(addonsDir);
            var dest = Path.Combine(addonsDir, "caesar_blender_bridge.py");
            File.Copy(sourceScriptPath, dest, overwrite: true);
            installed++;
            targets.Add(Path.GetFileName(versionDir));
        }

        if (installed == 0)
            return (0, "No Blender version folders found under AppData\\Roaming\\Blender Foundation\\Blender.");

        return (installed, $"Installed Caesar Live Bridge v1.1 for Blender {string.Join(", ", targets)}. Enable it in Edit > Preferences > Add-ons > 'Caesar Live Bridge'.");
    }
}
