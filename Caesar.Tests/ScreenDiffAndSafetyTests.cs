using System.Text.Json.Nodes;
using Caesar.App.Agent;
using Caesar.App.Models;
using Caesar.App.Native;

namespace Caesar.Tests;

public class ScreenDiffAndSafetyTests
{
    [Fact]
    public void ComputeLumaDiffRatio_DetectsStaticVsChangedFrames()
    {
        var a = Enumerable.Repeat((byte)100, 1000).ToArray();
        var b = Enumerable.Repeat((byte)100, 1000).ToArray();
        Assert.Equal(0.0, ScreenCaptureService.ComputeLumaDiffRatio(a, b));

        for (int i = 0; i < 100; i++) b[i] = 200;
        Assert.Equal(0.1, ScreenCaptureService.ComputeLumaDiffRatio(a, b), precision: 3);
    }

    [Fact]
    public void CaptureDesktop_ProducesValidJpegAndRespectsChangeGate()
    {
        var service = new ScreenCaptureService();
        var first = service.CaptureDesktop(maxWidth: 640, jpegQuality: 65, drawEdgeRuler: true);

        Assert.True(first.IsKeyframe);
        Assert.True(first.JpegBytes.Length > 1000);
        // JPEG SOI magic header: 0xFF 0xD8
        Assert.Equal(0xFF, first.JpegBytes[0]);
        Assert.Equal(0xD8, first.JpegBytes[1]);
        Assert.InRange(first.Width, 100, 640);

        var grid1 = service.CaptureOrReuseGridFrame(maxWidth: 640, jpegQuality: 65, maxReuseAgeMs: 5000);
        var grid2 = service.CaptureOrReuseGridFrame(maxWidth: 640, jpegQuality: 65, maxReuseAgeMs: 5000);
        Assert.Same(grid1, grid2);
    }

    [Fact]
    public void SafetyGate_EnforcesModesAndFlagsDestructiveActions()
    {
        var gate = new SafetyGate();
        var settings = new AppSettings();

        // Read-only always allowed even in Guide mode
        var readEval = gate.Evaluate("inspect_ui_tree", new JsonObject(), AgentMode.Guide, settings);
        Assert.Equal(GateDecision.Allow, readEval.Decision);

        // Guide mode never clicks
        var guideClick = gate.Evaluate("click", new JsonObject { ["x"] = 100, ["y"] = 100, ["label"] = "Open Menu" }, AgentMode.Guide, settings);
        Assert.Equal(GateDecision.GuideOnly, guideClick.Decision);

        // DryRun simulates
        var dryClick = gate.Evaluate("click", new JsonObject { ["x"] = 100, ["y"] = 100 }, AgentMode.DryRun, settings);
        Assert.Equal(GateDecision.SimulateOnly, dryClick.Decision);

        // ConfirmAll prompts for normal clicks
        var confirmClick = gate.Evaluate("click", new JsonObject { ["x"] = 100, ["y"] = 100 }, AgentMode.ConfirmAll, settings);
        Assert.Equal(GateDecision.RequireConfirmation, confirmClick.Decision);

        // Drive mode allows safe click
        var driveSafe = gate.Evaluate("click", new JsonObject { ["x"] = 100, ["y"] = 100, ["label"] = "Add Cube" }, AgentMode.Drive, settings);
        Assert.Equal(GateDecision.Allow, driveSafe.Decision);

        // Drive mode blocks/confirms risky click label
        var driveRiskyClick = gate.Evaluate("click", new JsonObject { ["x"] = 100, ["y"] = 100, ["label"] = "Delete All Files" }, AgentMode.Drive, settings);
        Assert.Equal(GateDecision.RequireConfirmation, driveRiskyClick.Decision);
        Assert.True(driveRiskyClick.IsRisky);

        // Drive mode flags destructive PowerShell
        var driveDestructiveShell = gate.Evaluate("run_shell", new JsonObject { ["command"] = "Remove-Item C:\\important -Recurse" }, AgentMode.Drive, settings);
        Assert.Equal(GateDecision.RequireConfirmation, driveDestructiveShell.Decision);
        Assert.True(driveDestructiveShell.IsRisky);

        // Drive mode flags Alt+F4
        var altF4 = gate.Evaluate("press_hotkey", new JsonObject { ["keys"] = new JsonArray("alt", "f4") }, AgentMode.Drive, settings);
        Assert.Equal(GateDecision.RequireConfirmation, altF4.Decision);
        Assert.True(altF4.IsRisky);

        // Drive mode allows safe click_target and flags risky click_target
        var safeTarget = gate.Evaluate("click_target", new JsonObject { ["description"] = "first MrBeast video" }, AgentMode.Drive, settings);
        Assert.Equal(GateDecision.Allow, safeTarget.Decision);

        // Drive mode allows safe batch_actions and flags risky nested step inside batch_actions
        var safeBatch = gate.Evaluate("batch_actions", new JsonObject
        {
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "focus_window", ["target"] = "Brave" },
                new JsonObject { ["action"] = "type_text", ["text"] = "MrBeast", ["press_enter"] = true }
            }
        }, AgentMode.Drive, settings);
        Assert.Equal(GateDecision.Allow, safeBatch.Decision);

        var riskyBatch = gate.Evaluate("batch_actions", new JsonObject
        {
            ["steps"] = new JsonArray
            {
                new JsonObject { ["action"] = "focus_window", ["target"] = "Brave" },
                new JsonObject { ["action"] = "click_target", ["target"] = "Delete Account" }
            }
        }, AgentMode.Drive, settings);
        Assert.Equal(GateDecision.RequireConfirmation, riskyBatch.Decision);
        Assert.True(riskyBatch.IsRisky);
    }

    [Fact]
    public void Settings_AutoMigratesLegacyFreefallApiKeyToCaesarDefaults()
    {
        var tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "caesar_mig_" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tmpDir);
        try
        {
            var legacyPath = System.IO.Path.Combine(tmpDir, "legacy.json");
            var primaryPath = System.IO.Path.Combine(tmpDir, "caesar.json");
            System.IO.File.WriteAllText(legacyPath, "{\"GeminiApiKey\":\"AIzaTestKey123\",\"VoiceName\":\"Fola\",\"VisionModel\":\"gemini-3.8-flash\"}");

            var migrated = AppSettings.LoadFromPaths(primaryPath, legacyPath);
            Assert.Equal("AIzaTestKey123", migrated.GeminiApiKey);
            Assert.Equal("Charon", migrated.VoiceName);
            Assert.Equal("gemini-3.5-flash-lite", migrated.VisionModel);
            Assert.Equal("Snappy", migrated.VadSpeedProfile);
            Assert.True(System.IO.File.Exists(primaryPath));
        }
        finally
        {
            try { System.IO.Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SafetyHook_IgnoresPostInjectionGraceWindowAndSmallJitter()
    {
        var anchor = new Win32Api.POINT { X = 500, Y = 500 };
        var farPt = new Win32Api.POINT { X = 700, Y = 500 };
        var jitterPt = new Win32Api.POINT { X = 510, Y = 505 };

        // Within post-injection grace window, do NOT falsely trip even on large delta
        Assert.False(SafetyHookService.ShouldTripMouseOverride(farPt, anchor, msSinceLastInjection: 40));

        // After grace window, tiny jitter (< 50px) must NOT trip
        Assert.False(SafetyHookService.ShouldTripMouseOverride(jitterPt, anchor, msSinceLastInjection: 300));

        // After grace window, intentional physical drag (>= 50px) MUST trip immediately
        Assert.True(SafetyHookService.ShouldTripMouseOverride(farPt, anchor, msSinceLastInjection: 300));
    }
}
