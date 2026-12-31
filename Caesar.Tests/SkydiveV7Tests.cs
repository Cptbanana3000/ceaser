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

    [Fact]
    public void HumanGuiControlTools_AreDeclaredWithHoverModifiersAndKeyHold()
    {
        var tools = ToolRegistry.BuildToolsPayload(useNonBlockingBehavior: true);
        var decls = tools[0]!["functionDeclarations"]!.AsArray();
        var names = decls.Select(d => d!["name"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("move_mouse", names);
        Assert.Contains("hold_key", names);
        Assert.Contains("release_key", names);

        foreach (var toolName in new[] { "click", "click_target", "drag", "scroll" })
        {
            var decl = decls.First(d => d!["name"]!.GetValue<string>() == toolName)!;
            var props = decl["parameters"]!["properties"]!.AsObject();
            Assert.True(props.ContainsKey("modifiers"), $"{toolName} should expose modifiers parameter");
        }

        // Verify InputController modifier parsing handles Shift+MMB pan / Alt+Click / Ctrl+Scroll
        var vks = Caesar.App.Native.InputController.ParseModifierVirtualKeys(new[] { "shift", "ctrl", "alt", "shift" });
        Assert.Equal(3, vks.Count);
        Assert.Contains((ushort)0x10, vks);
        Assert.Contains((ushort)0x11, vks);
        Assert.Contains((ushort)0x12, vks);
    }

    [Fact]
    public void AutonomousPlanner_ParsesInspectRoiHoverModifiersAndKeyHoldActions()
    {
        var sampleJson = """
        {
          "candidates": [{
            "content": {
              "parts": [{
                "text": "{\"observation\":\"FL Studio Channel Rack open\",\"threat_check\":\"Safe\",\"complexity\":\"normal\",\"status\":\"acting\",\"inspect_roi\":{\"left\":180,\"top\":140,\"right\":640,\"bottom\":520},\"actions\":[{\"type\":\"move_mouse\",\"x\":320,\"y\":210,\"label\":\"Hover step\"},{\"type\":\"drag\",\"start_x\":400,\"start_y\":300,\"end_x\":400,\"end_y\":240,\"button\":\"left\",\"modifiers\":[\"ctrl\"],\"steps\":24,\"label\":\"Fine knob turn\"},{\"type\":\"drag\",\"start_x\":500,\"start_y\":500,\"end_x\":620,\"end_y\":480,\"button\":\"middle\",\"modifiers\":[\"shift\"],\"label\":\"Blender pan\"},{\"type\":\"scroll\",\"x\":500,\"y\":400,\"delta_y\":4,\"modifiers\":[\"ctrl\"]},{\"type\":\"hold_key\",\"key\":\"shift\"},{\"type\":\"release_key\",\"key\":\"shift\"}]}"
              }]
            }
          }]
        }
        """;

        var plan = AutonomousPlannerClient.ParsePlanResponse(sampleJson);
        Assert.True(plan.ParseOk);
        Assert.NotNull(plan.InspectRoi);
        Assert.Equal(180, plan.InspectRoi!.Left);
        Assert.Equal(640, plan.InspectRoi.Right);
        Assert.Equal(6, plan.Actions.Count);
        Assert.Equal("move_mouse", plan.Actions[0].Type);
        Assert.Equal("drag", plan.Actions[1].Type);
        Assert.Equal(24, plan.Actions[1].Steps);
        Assert.Contains("ctrl", plan.Actions[1].Modifiers);
        Assert.Equal("middle", plan.Actions[2].Button);
        Assert.Contains("shift", plan.Actions[2].Modifiers);
        Assert.Equal("scroll", plan.Actions[3].Type);
        Assert.Contains("ctrl", plan.Actions[3].Modifiers);
        Assert.Equal("hold_key", plan.Actions[4].Type);
        Assert.Equal("shift", plan.Actions[4].Key);
        Assert.Equal("release_key", plan.Actions[5].Type);

        // Verify Human GUI mode injects explicit HUMAN MOUSE & KEYBOARD ONLY directive
        var payload = AutonomousPlannerClient.BuildPlanRequestPayload(
            "gemini-4-hydrogen",
            "Make a kick pattern in FL Studio",
            "FL Studio 2024",
            null,
            Array.Empty<string>(),
            Array.Empty<string>(),
            null,
            new byte[] { 1, 2, 3 },
            new byte[] { 4, 5, 6 },
            "LOW",
            preferHumanGuiControl: true,
            activeInspectRoi: plan.InspectRoi);
        var text = payload["contents"]![0]!["parts"]![2]!["text"]!.GetValue<string>();
        Assert.Contains("HUMAN MOUSE & KEYBOARD ONLY", text);
        Assert.Contains("ACTIVE MAGNIFIER ROI", text);
    }

    [Fact]
    public void ScreenCapture_InspectRoiProducesNativeMagnifiedCropWithGlobalRuler()
    {
        var capture = new Caesar.App.Native.ScreenCaptureService();
        var roi = new NormalizedRect(200, 150, 560, 480);
        var obs = capture.CapturePlannerObservation(inspectRoi: roi);

        Assert.NotNull(obs.FullDesktopJpeg);
        Assert.True(obs.FullDesktopJpeg.Length > 200);
        Assert.NotNull(obs.CroppedGridJpeg);
        Assert.True(obs.CroppedGridJpeg!.Length > 200);
        Assert.Equal(25, Caesar.App.Native.ScreenCaptureService.ChooseRulerStep(200));
        Assert.Equal(50, Caesar.App.Native.ScreenCaptureService.ChooseRulerStep(360));

        // Verify default PreferHumanGuiControl is true
        var settings = new AppSettings();
        Assert.True(settings.PreferHumanGuiControl);
        var sysPrompt = DesktopAgentOrchestrator.BuildSystemInstruction(AgentMode.Drive, voiceOutputEnabled: false, preferHumanGuiControl: true);
        Assert.Contains("HUMAN MOUSE & KEYBOARD CONTROL", sysPrompt);
    }
}
