using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Caesar.App.Agent;
using Caesar.App.Gemini;
using Caesar.App.Models;

namespace Caesar.Tests;

public class SkydiveV7Tests
{
    [Fact]
    public void BlenderAddonV11_ContainsPersistentTimerPidAndLowercaseOperatorId()
    {
        var addonPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "blender-bridge", "caesar_blender_bridge.py"));
        Assert.True(File.Exists(addonPath));
        var src = File.ReadAllText(addonPath);

        Assert.Contains("persistent=True", src);
        Assert.Contains("os.getpid()", src);
        Assert.Contains("\"blend_file\"", src);
        Assert.Contains("bl_idname = \"caesar.toggle_bridge\"", src);
    }

    [Fact]
    public async Task BlenderBridgeClient_ParsesPidAndBlendFileFromDetailedPing()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var reqLine = await reader.ReadLineAsync();
            Assert.Contains("\"cmd\":\"ping\"", reqLine);

            var respBytes = Encoding.UTF8.GetBytes(
                "{\"ok\":true,\"pid\":4242,\"blend_file\":\"C:/scene.blend\",\"output\":\"pong\",\"scene\":\"Active=Cube | Objects(1): Cube(MESH)\"}\n");
            await stream.WriteAsync(respBytes);
            await stream.FlushAsync();
        });

        try
        {
            var bridge = new BlenderBridgeClient();
            var res = await bridge.PingDetailedAsync("127.0.0.1", port);
            await serverTask;

            Assert.True(res.Ok);
            Assert.Equal(4242, res.BlenderPid);
            Assert.Equal("C:/scene.blend", res.BlendFile);
            Assert.Contains("Cube(MESH)", res.SceneSummary);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData(12, 12)]
    [InlineData(988, 988)]
    [InlineData(500, 500)]
    [InlineData(960, 45)]
    [InlineData(30, 940)]
    public void OverlayGeometry_ComputePointerTail_StaysInBoundsAndClearOfTarget(double tx, double ty)
    {
        var (tailX, tailY) = OverlayGeometry.ComputePointerTail(tx, ty);
        Assert.InRange(tailX, 60, 940);
        Assert.InRange(tailY, 60, 920);
        Assert.True(double.Hypot(tx - tailX, ty - tailY) >= 75.0);
    }

    [Fact]
    public void OverlayGeometry_CurveAndArrowhead_ProduceValidGeometry()
    {
        var (cxStraight, cyStraight) = OverlayGeometry.ComputeQuadraticControlPoint(100, 100, 300, 100, straight: true);
        Assert.Equal(200, cxStraight, 3);
        Assert.Equal(100, cyStraight, 3);

        var (cxCurved, cyCurved) = OverlayGeometry.ComputeQuadraticControlPoint(100, 100, 300, 100, straight: false);
        Assert.Equal(200, cxCurved, 3);
        Assert.True(cyCurved < 100, "Curved horizontal arrow should bow subtly upward.");

        var (lw, rw) = OverlayGeometry.ComputeArrowheadCorners(100, 100, 300, 100, headLength: 16);
        Assert.True(lw.X < 300 && rw.X < 300);
        Assert.True(Math.Abs(lw.Y - 100) > 4 && Math.Abs(rw.Y - 100) > 4);
        Assert.Equal(Math.Abs(lw.Y - 100), Math.Abs(rw.Y - 100), 3);
    }

    [Fact]
    public void SkydiveDrawingTools_AreDeclaredAndAlwaysReadOnlyInAllModes()
    {
        var tools = ToolRegistry.BuildToolsPayload(useNonBlockingBehavior: false);
        var decls = tools[0]!["functionDeclarations"]!.AsArray();
        Assert.Contains(decls, d => d!["name"]!.GetValue<string>() == "point_to_element");
        Assert.Contains(decls, d => d!["name"]!.GetValue<string>() == "draw_annotation");
        Assert.Contains(decls, d => d!["name"]!.GetValue<string>() == "clear_annotations");

        var gate = new SafetyGate();
        var settings = new AppSettings();
        foreach (var mode in Enum.GetValues<AgentMode>())
        {
            foreach (var tool in new[] { "point_to_element", "draw_annotation", "clear_annotations" })
            {
                var eval = gate.Evaluate(tool, new JsonObject(), mode, settings);
                Assert.Equal(GateDecision.Allow, eval.Decision);
            }
        }
    }

    [Fact]
    public void ParseAnnotationShapeAndColors_CoverFullSkydiveGrammar()
    {
        Assert.Equal((AnnotationShape.Arrow, false), DesktopAgentOrchestrator.ParseAnnotationShape("pointer_line"));
        Assert.Equal((AnnotationShape.Line, false), DesktopAgentOrchestrator.ParseAnnotationShape("line"));
        Assert.Equal((AnnotationShape.Box, false), DesktopAgentOrchestrator.ParseAnnotationShape("highlight"));
        Assert.Equal((AnnotationShape.Arc, false), DesktopAgentOrchestrator.ParseAnnotationShape("arc"));
        Assert.Equal((AnnotationShape.Polyline, false), DesktopAgentOrchestrator.ParseAnnotationShape("ink"));
        Assert.Equal((AnnotationShape.Polyline, true), DesktopAgentOrchestrator.ParseAnnotationShape("marker"));
        Assert.Equal((AnnotationShape.StepBadge, false), DesktopAgentOrchestrator.ParseAnnotationShape("step"));
        Assert.Equal((AnnotationShape.Platter, false), DesktopAgentOrchestrator.ParseAnnotationShape("platter"));

        Assert.Equal("#10B981", DesktopAgentOrchestrator.ResolveOverlayColorHex("emerald", "#FAFAFA"));
        Assert.Equal("#38BDF8", DesktopAgentOrchestrator.ResolveOverlayColorHex("sky", "#10B981"));
        Assert.Equal("#ABCDEF", DesktopAgentOrchestrator.ResolveOverlayColorHex("#ABCDEF", "#10B981"));
    }

    [Fact]
    public void AppSettings_DefaultsToSkydiveSilentCaptionsAndRoundTripsCleanly()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.VoiceOutputEnabled);
        Assert.True(defaults.ShowCaptionsHud);
        Assert.True(defaults.EnableScreenDrawings);
        Assert.True(defaults.HideFromScreenCapture);
        Assert.Equal("#10B981", defaults.OverlayAccentHex);

        var tmpPath = Path.Combine(Path.GetTempPath(), $"caesar_v7_test_{Guid.NewGuid():N}.json");
        try
        {
            defaults.VoiceOutputEnabled = true;
            defaults.CaptionPosition = "Top";
            defaults.OverlayAccentHex = "#38BDF8";
            defaults.SavedOrbLeft = 612.5;
            defaults.SavedOrbTop = 14.0;
            defaults.SaveToPath(tmpPath);

            var reloaded = AppSettings.LoadFromPaths(tmpPath, tmpPath + ".legacy");
            Assert.True(reloaded.VoiceOutputEnabled);
            Assert.Equal("Top", reloaded.CaptionPosition);
            Assert.Equal("#38BDF8", reloaded.OverlayAccentHex);
            Assert.Equal(612.5, reloaded.SavedOrbLeft);
            Assert.Equal(14.0, reloaded.SavedOrbTop);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }

        var prompt = DesktopAgentOrchestrator.BuildSystemInstruction(AgentMode.Guide, voiceOutputEnabled: false);
        Assert.Contains("SKYDIVE SILENT ON-SCREEN CAPTIONS", prompt);
        Assert.Contains("point_to_element", prompt);
    }

    [Fact]
    public async Task WpfWindows_InstantiateAndLayOutCleanlyOnStaThread()
    {
        Exception? captured = null;
        DesktopAgentOrchestrator? orchestrator = null;
        var thread = new Thread(() =>
        {
            try
            {
                var settings = new AppSettings();
                orchestrator = new DesktopAgentOrchestrator(settings);

                var overlay = new Caesar.App.UI.OverlayWindow();
                overlay.ApplySettings(settings);
                overlay.Measure(new System.Windows.Size(1280, 720));
                overlay.Arrange(new System.Windows.Rect(0, 0, 1280, 720));

                var pill = new Caesar.App.UI.FloatingPillWindow(orchestrator);
                pill.Measure(new System.Windows.Size(400, 800));
                pill.Arrange(new System.Windows.Rect(0, 0, 400, 800));

                var settingsWin = new Caesar.App.UI.SettingsWindow(settings);
                settingsWin.Measure(new System.Windows.Size(780, 560));
                settingsWin.Arrange(new System.Windows.Rect(0, 0, 780, 560));

                var confirmWin = new Caesar.App.UI.ConfirmationDialog("Test Action", "Confirm details.", isRisky: false);
                confirmWin.Measure(new System.Windows.Size(440, 260));
                confirmWin.Arrange(new System.Windows.Rect(0, 0, 440, 260));
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA UI instantiation timed out.");
        if (orchestrator is not null)
            await orchestrator.DisposeAsync();
        Assert.Null(captured);
    }
}
