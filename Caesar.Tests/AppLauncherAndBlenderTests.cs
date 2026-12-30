using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Caesar.App.Agent;
using Caesar.App.Native;

namespace Caesar.Tests;

public class AppLauncherAndBlenderTests
{
    [Fact]
    public void ListOpenWindows_AndUiAutomation_RunCleanlyOnWindows()
    {
        var launcher = new AppLauncherService();
        var windows = launcher.ListOpenWindows();
        Assert.NotNull(windows);

        var uia = new UiAutomationService();
        var report = uia.FormatCompactReport(IntPtr.Zero, maxElements: 10);
        Assert.Contains("Interactive UIA elements:", report);
    }

    [Fact]
    public async Task BlenderBridgeClient_CommunicatesOverLoopbackJsonRpc()
    {
        // Spin up an ephemeral loopback TCP server mimicking caesar_blender_bridge.py
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var reqLine = await reader.ReadLineAsync();
            Assert.Contains("\"cmd\":\"exec\"", reqLine);
            Assert.Contains("primitive_cube_add", reqLine);

            var respBytes = Encoding.UTF8.GetBytes("{\"ok\":true,\"output\":\"Created Cube\",\"scene\":\"Active=Cube | Objects(1): Cube(MESH)\"}\n");
            await stream.WriteAsync(respBytes);
            await stream.FlushAsync();
        });

        try
        {
            var bridge = new BlenderBridgeClient();
            var result = await bridge.ExecutePythonAsync("127.0.0.1", port, "bpy.ops.mesh.primitive_cube_add()");
            await serverTask;

            Assert.True(result.Ok);
            Assert.Equal("Created Cube", result.Output);
            Assert.Contains("Cube(MESH)", result.SceneSummary);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void ResolveFromStartApps_FindsBuiltInWindowsStoreApp()
    {
        // Every Windows 10/11 install includes Settings or Calculator in Get-StartApps.
        var appId = AppLauncherService.ResolveFromStartApps(new[] { "Settings", "Calculator", "Notepad" });
        Assert.False(string.IsNullOrWhiteSpace(appId));
    }

    [Fact]
    public void BlenderAddonScript_ExistsAndContainsRequiredHooks()
    {
        var addonPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "blender-bridge", "caesar_blender_bridge.py"));
        Assert.True(File.Exists(addonPath), $"Expected Blender add-on script at {addonPath}");

        var src = File.ReadAllText(addonPath);
        Assert.Contains("bl_info", src);
        Assert.Contains("bpy.app.timers.register", src);
        Assert.Contains("def register():", src);
        Assert.Contains("def unregister():", src);
    }

    [Fact]
    public void FindMatchingWindow_MatchesMinimizedAndNormalizedAppNames()
    {
        var windows = new List<WindowSummary>
        {
            new((IntPtr)100, "Spend | Google AI Studio - Brave", "brave", 0, 0, 1920, 1080, IsMinimized: false, IsForeground: true),
            new((IntPtr)200, "Researching Skydive and Caesar", "Antigravity", -32000, -32000, 160, 28, IsMinimized: true, IsForeground: false)
        };

        // Must match minimized window even when user says "Anti Gravity" (with space) or "antigravity"
        var hit1 = AppLauncherService.FindMatchingWindow(windows, new[] { "Anti Gravity" });
        Assert.NotNull(hit1);
        Assert.Equal((IntPtr)200, hit1!.Handle);
        Assert.True(hit1.IsMinimized);

        var hit2 = AppLauncherService.FindMatchingWindow(windows, new[] { "AntiGravity" });
        Assert.NotNull(hit2);
        Assert.Equal("Antigravity", hit2!.ProcessName);

        var hit3 = AppLauncherService.FindMatchingWindow(windows, new[] { "Brave Browser", "brave" });
        Assert.NotNull(hit3);
        Assert.Equal((IntPtr)100, hit3!.Handle);
    }

    [Fact]
    public void ScoreBestElement_FindsHighConfidenceUiTargetAndSkipsLowConfidence()
    {
        var elements = new List<UiElementSummary>
        {
            new("Search", "Edit", "search", 480, 65, true, false),
            new("I Spent 7 Days Buried Alive! - MrBeast", "Hyperlink", "", 420, 380, true, false),
            new("Subscribe", "Button", "sub-btn", 610, 520, true, false)
        };

        var videoHit = UiAutomationService.ScoreBestElement(elements, "MrBeast Buried Alive video");
        Assert.NotNull(videoHit);
        Assert.Equal(420, videoHit!.CenterNormX);
        Assert.Equal(380, videoHit.CenterNormY);

        var subHit = UiAutomationService.ScoreBestElement(elements, "Subscribe button");
        Assert.NotNull(subHit);
        Assert.Equal("Subscribe", subHit!.Name);

        // Unrelated description returns null so GeminiVisionGrounder handles it accurately
        var miss = UiAutomationService.ScoreBestElement(elements, "red thumbnail on right");
        Assert.Null(miss);
    }
}
