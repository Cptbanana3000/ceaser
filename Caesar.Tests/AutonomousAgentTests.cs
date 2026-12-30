using System.IO;
using System.Text.Json.Nodes;
using Caesar.App.Agent;
using Caesar.App.Gemini;
using Caesar.App.Models;
using Xunit;

namespace Caesar.Tests;

public sealed class AutonomousAgentTests
{
    [Fact]
    public void LearnedGridCalibration_ResolvesChessCellsForWhiteAndBlackOrientations()
    {
        // 800x800 board from (100,100) to (900,900) => each square is 100x100!
        var whiteGrid = new LearnedGridCalibration
        {
            Name = "chessboard",
            Cols = 8,
            Rows = 8,
            Left = 100,
            Top = 100,
            Right = 900,
            Bottom = 900,
            Flipped = false
        };

        Assert.True(whiteGrid.TryResolveCellCenter("a1", out double a1x, out double a1y));
        Assert.Equal(150.0, a1x);
        Assert.Equal(850.0, a1y);

        Assert.True(whiteGrid.TryResolveCellCenter("h8", out double h8x, out double h8y));
        Assert.Equal(850.0, h8x);
        Assert.Equal(150.0, h8y);

        Assert.True(whiteGrid.TryResolveCellCenter("e4", out double e4x, out double e4y));
        Assert.Equal(550.0, e4x);
        Assert.Equal(550.0, e4y);

        // Now Black at bottom (Flipped = true): h8 bottom-left, a1 top-right
        var blackGrid = new LearnedGridCalibration
        {
            Name = "chessboard",
            Cols = 8,
            Rows = 8,
            Left = 100,
            Top = 100,
            Right = 900,
            Bottom = 900,
            Flipped = true
        };

        Assert.True(blackGrid.TryResolveCellCenter("h8", out double bh8x, out double bh8y));
        Assert.Equal(150.0, bh8x);
        Assert.Equal(850.0, bh8y);

        Assert.True(blackGrid.TryResolveCellCenter("a1", out double ba1x, out double ba1y));
        Assert.Equal(850.0, ba1x);
        Assert.Equal(150.0, ba1y);

        // Universal 1-based C3R5 / 3,5 coordinates work identically
        Assert.True(whiteGrid.TryResolveCellCenter("C3R5", out double c3x, out double c3y));
        Assert.Equal(350.0, c3x);
        Assert.Equal(550.0, c3y);

        Assert.True(whiteGrid.TryResolveCellCenter("3,5", out double c3x2, out double c3y2));
        Assert.Equal(c3x, c3x2);
        Assert.Equal(c3y, c3y2);
    }

    [Fact]
    public void AgentMemoryService_ResolvesAppKeysAndPersistsLessonsAndGrids()
    {
        Assert.Equal("lichess.org", AgentMemoryService.ResolveAppKey("Play • lichess.org - Brave", "brave"));
        Assert.Equal("chess.com", AgentMemoryService.ResolveAppKey("Play Chess Online - Chess.com - Chrome", "chrome"));
        Assert.Equal("youtube", AgentMemoryService.ResolveAppKey("MrBeast - YouTube - Brave", "brave"));
        Assert.Equal("blender", AgentMemoryService.ResolveAppKey("Blender 4.2 - untitled.blend", "blender"));

        var tempFile = Path.Combine(Path.GetTempPath(), $"caesar_mem_test_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new AgentMemoryService(tempFile);
            svc.RecordLesson("lichess.org", "Click source square then destination square instead of fast dragging.", "correction");
            svc.RecordLesson("lichess.org", "Click source square then destination square instead of fast dragging.", "correction"); // near-duplicate reinforces instead of duplicating
            svc.SaveGridCalibration("lichess.org", new LearnedGridCalibration
            {
                Name = "chessboard",
                Cols = 8,
                Rows = 8,
                Left = 220,
                Top = 120,
                Right = 700,
                Bottom = 880,
                Flipped = true
            });

            // Reload fresh instance from disk to verify persistence
            var reloaded = new AgentMemoryService(tempFile);
            Assert.Equal(1, reloaded.TotalLessonCount);
            var grid = reloaded.TryGetGrid("lichess.org", "chessboard");
            Assert.NotNull(grid);
            Assert.True(grid!.Flipped);
            Assert.Equal(220.0, grid.Left);

            var ctx = reloaded.FormatRecallContext("lichess.org");
            Assert.Contains("lichess.org", ctx);
            Assert.Contains("Click source square", ctx);
            Assert.Contains("calibrated_grid 'chessboard'", ctx);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AutonomousPlannerClient_ParsesStructuredPlanWithGridAndThoughtSkipping()
    {
        var rawApiJson = """
        {
          "candidates": [
            {
              "content": {
                "parts": [
                  { "thought": true, "text": "Checking board state..." },
                  {
                    "text": "{\"observation\":\"White played e4; Black clock ticking. My turn.\",\"status\":\"acting\",\"wait_for_change_after\":true,\"watch_roi\":{\"left\":210,\"top\":130,\"right\":690,\"bottom\":870},\"calibrate_grid\":{\"name\":\"chessboard\",\"cols\":8,\"rows\":8,\"left\":210,\"top\":130,\"right\":690,\"bottom\":870,\"flipped\":true},\"actions\":[{\"type\":\"grid_click\",\"grid\":\"chessboard\",\"cell\":\"e7\",\"label\":\"Select e7\"},{\"type\":\"grid_click\",\"grid\":\"chessboard\",\"cell\":\"e5\",\"label\":\"Move to e5\"}],\"expected_change\":\"Black pawn moves e7->e5\",\"lesson_learned\":\"Watch board ROI excluding clock.\"}"
                  }
                ]
              }
            }
          ]
        }
        """;

        var plan = AutonomousPlannerClient.ParsePlanResponse(rawApiJson);
        Assert.True(plan.ParseOk);
        Assert.Equal("acting", plan.Status);
        Assert.True(plan.WaitForChangeAfter);
        Assert.NotNull(plan.CalibrateGrid);
        Assert.True(plan.CalibrateGrid!.Flipped);
        Assert.Equal(2, plan.Actions.Count);
        Assert.Equal("grid_click", plan.Actions[0].Type);
        Assert.Equal("e7", plan.Actions[0].Cell);
        Assert.Equal("e5", plan.Actions[1].Cell);
        Assert.Equal("Watch board ROI excluding clock.", plan.LessonLearned);
    }

    [Fact]
    public void ToolRegistry_DeclaresDualBrainAutonomousTools()
    {
        var tools = ToolRegistry.BuildToolsPayload(useNonBlockingBehavior: false);
        var decls = tools[0]!["functionDeclarations"]!.AsArray();
        var names = decls.Select(d => d!["name"]!.GetValue<string>()).ToHashSet();

        Assert.Contains("start_autonomous_task", names);
        Assert.Contains("steer_autonomous_task", names);
        Assert.Contains("stop_autonomous_task", names);
        Assert.Contains("remember_lesson", names);
    }

    [Fact]
    public async Task LocalPythonSandbox_BlocksUnsafeOpsAndRunsPureComputation()
    {
        Assert.False(LocalPythonSandbox.ValidateCodeSafety("import subprocess\nsubprocess.run(['dir'])").IsSafe);
        Assert.False(LocalPythonSandbox.ValidateCodeSafety("import os\nos.remove('x.txt')").IsSafe);
        Assert.False(LocalPythonSandbox.ValidateCodeSafety("import socket").IsSafe);
        Assert.True(LocalPythonSandbox.ValidateCodeSafety("import math\nprint(math.factorial(6))").IsSafe);

        var sandbox = new LocalPythonSandbox();
        var res = await sandbox.ExecuteAsync("print(sum(range(1, 101)))");
        Assert.True(res.Ok);
        Assert.Equal("5050", res.Output);
    }

    [Fact]
    public void AutonomousTaskRunner_ResolvesDynamicThinkingAndSmartRoiVerification()
    {
        Assert.Equal("LOW", AutonomousTaskRunner.ResolveThinkingLevel("Adaptive", "normal", 0, 3));
        Assert.Equal("MEDIUM", AutonomousTaskRunner.ResolveThinkingLevel("Adaptive", "high", 0, 3));
        Assert.Equal("MEDIUM", AutonomousTaskRunner.ResolveThinkingLevel("Adaptive", "normal", 0, 12));
        Assert.Equal("MEDIUM", AutonomousTaskRunner.ResolveThinkingLevel("Adaptive", "normal", 1, 2));
        Assert.Equal("HIGH", AutonomousTaskRunner.ResolveThinkingLevel("Adaptive", "normal", 2, 2));
        Assert.Equal("MEDIUM", AutonomousTaskRunner.ResolveThinkingLevel("Deep", "normal", 0, 1));
        Assert.Equal("HIGH", AutonomousTaskRunner.ResolveThinkingLevel("Deep", "high", 0, 1));

        var boardRoi = new NormalizedRect(300, 160, 665, 815);
        Assert.True(AutonomousTaskRunner.ShouldVerifyInsideRoi(
            new[] { new PlannedAction { Type = "grid_click", Cell = "e7" }, new PlannedAction { Type = "grid_click", Cell = "e5" } },
            boardRoi));
        // Clicking 'NEW OPPONENT' at (814, 620) is OUTSIDE the board ROI -> must verify full-screen!
        Assert.False(AutonomousTaskRunner.ShouldVerifyInsideRoi(
            new[] { new PlannedAction { Type = "click", X = 814, Y = 620 } },
            boardRoi));
    }

    [Fact]
    public void AgentMemoryService_IgnoresCaesarOwnProfileAndPrunesLegacyEntries()
    {
        Assert.True(AgentMemoryService.IsIgnoredInternalAppKey("caesar"));
        Assert.False(AgentMemoryService.IsIgnoredInternalAppKey("lichess.org"));

        var tempFile = Path.Combine(Path.GetTempPath(), $"caesar_prune_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempFile, """
            {
              "SchemaVersion": 1,
              "Profiles": {
                "caesar": { "AppKey": "caesar", "VerifiedActions": 5, "Lessons": [], "Grids": {} },
                "lichess.org": { "AppKey": "lichess.org", "VerifiedActions": 20, "Lessons": [], "Grids": {} }
              }
            }
            """);

            var svc = new AgentMemoryService(tempFile);
            Assert.Equal(1, svc.TotalProfileCount);
            svc.RecordLesson("caesar", "Should be ignored");
            Assert.Equal(1, svc.TotalProfileCount);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AutonomousPlannerClient_ParsesPostTaskReflectionLessons()
    {
        var raw = """
        {
          "candidates": [
            {
              "content": {
                "parts": [
                  { "thought": true, "text": "Reviewing game..." },
                  { "text": "{\"summary\":\"Lost on move 33 due to Qxg6+ mate-in-2.\",\"lessons\":[\"Defend g6/g7 batteries whenever opponent aligns Queen and Rook on the g-file.\",\"Check for mate-in-2 forcing checks before pushing wing pawns.\"]}" }
                ]
              }
            }
          ]
        }
        """;

        var res = AutonomousPlannerClient.ParseReflectionResponse(raw);
        Assert.True(res.Ok);
        Assert.Equal(2, res.Lessons.Count);
        Assert.Contains("mate-in-2", res.Summary);
    }

    [Fact]
    public async Task LocalReflexEngine_RunsRealTimeCaptureLoopAndBlocksUnsafeCode()
    {
        // Safety checks
        var (unsafeOk, violation) = LocalReflexEngine.ValidateReflexCode("import ctypes\nprint('x')");
        Assert.False(unsafeOk);
        Assert.NotNull(violation);

        var (subOk, _) = LocalReflexEngine.ValidateReflexCode("import subprocess\nsubprocess.run(['calc'])");
        Assert.False(subOk);

        // Live real-time GDI ROI capture + NumPy diff test (no input injected during unit test)
        var engine = new LocalReflexEngine();
        var script = """
            import caesar_rt as rt
            import numpy as np
            import time

            prev = None
            frames = 0
            while not rt.should_stop() and frames < 25:
                t0 = time.perf_counter()
                img = rt.grab_roi(200, 200, 550, 550, max_width=200)
                assert img.ndim == 3 and img.shape[2] == 3 and img.dtype == np.uint8
                edges, luma, sat = rt.grid_features(img, rows=2, cols=3)
                assert edges.shape == (2, 3) and luma.shape == (2, 3) and sat.shape == (2, 3)
                pe, pl, ps, prgb = rt.perspective_grid(img, rows=2, cols=3, top_inset=0.22)
                assert pe.shape == (2, 3) and prgb.shape == (2, 3, 3)
                cd = rt.color_dist(prgb, [120, 110, 100])
                assert cd.shape == (2, 3)
                if frames == 10:
                    rt.record_action("UNIT_ACT")
                diff = rt.frame_diff(prev, img) if prev is not None else 0.0
                prev = img
                frames += 1
                rt.sleep_fps(t0, 60)

            rt.log(f"CAPTURED={frames} SHAPE={prev.shape[0]}x{prev.shape[1]}")
            rt.log("STOP_REASON: unit_test_ok")
            """;

        var res = await engine.RunAsync("unit_capture_probe", script, durationSec: 4);
        Assert.True(res.Ok, $"Reflex failed: {res.Error} | telemetry={string.Join("; ", res.TelemetryTail)}");
        Assert.Equal("unit_test_ok", res.StopReason);
        Assert.True(res.AvgFps >= 15.0, $"Expected >=15 FPS, got {res.AvgFps:0.0} FPS");
        Assert.Contains(res.TelemetryTail, line => line.Contains("CAPTURED=25"));
        Assert.NotNull(res.FlightRecorderJpeg);
        Assert.True(res.FlightRecorderJpeg!.Length > 1000, $"Expected valid JPEG flight recorder, got {res.FlightRecorderJpeg.Length} bytes");
        Assert.Equal(0xFF, res.FlightRecorderJpeg[0]);
        Assert.Equal(0xD8, res.FlightRecorderJpeg[1]);
    }

    [Fact]
    public void AgentMemoryService_SavesReflexScriptsAndFiltersShellFallbackKeys()
    {
        Assert.True(AgentMemoryService.IsShellFallbackAppKey("explorer"));
        Assert.True(AgentMemoryService.IsShellFallbackAppKey("desktop"));
        Assert.False(AgentMemoryService.IsShellFallbackAppKey("lichess.org"));
        Assert.False(AgentMemoryService.IsShellFallbackAppKey("poki.com"));

        Assert.Equal("web:subway-surfers",
            AgentMemoryService.ResolveAppKey("Subway Surfers - Play Online for Free! - Brave", "brave"));

        var tempFile = Path.Combine(Path.GetTempPath(), $"caesar_reflex_mem_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new AgentMemoryService(tempFile);
            svc.SaveReflexScript("web:subway-surfers", "lane_dodger_v1", "import caesar_rt as rt\nprint('ok')", "48 FPS lane dodger", 48.2);
            svc.SaveReflexScript("explorer", "should_ignore", "print(1)", "ignored", 30);

            var recall = svc.FormatRecallContext("web:subway-surfers");
            Assert.Contains("saved_reflex 'lane_dodger_v1'", recall);
            Assert.Contains("48 FPS", recall);
            Assert.Contains("import caesar_rt as rt", recall);
            Assert.Equal(string.Empty, svc.FormatRecallContext("explorer"));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AutonomousPlannerClient_ParsesRunRealtimeReflexAndUses8192TokensOnMedium()
    {
        var payload = AutonomousPlannerClient.BuildPlanRequestPayload(
            "gemini-4-hydrogen", "Play Subway Surfers", "Subway Surfers - Brave",
            null, Array.Empty<string>(), Array.Empty<string>(), null,
            new byte[] { 1, 2, 3 }, null, thinkingLevel: "MEDIUM");
        Assert.Equal(8192, payload["generationConfig"]?["maxOutputTokens"]?.GetValue<int>());

        var raw = """
        {
          "candidates": [
            {
              "content": {
                "parts": [
                  {
                    "text": "{\"observation\":\"Subway Surfers running\",\"threat_check\":\"Low barrier approaching\",\"complexity\":\"normal\",\"status\":\"acting\",\"actions\":[{\"type\":\"run_realtime_reflex\",\"name\":\"subway_v1\",\"duration_sec\":22,\"code\":\"import caesar_rt as rt\",\"label\":\"Fast dodger\"}]}"
                  }
                ]
              }
            }
          ]
        }
        """;

        var plan = AutonomousPlannerClient.ParsePlanResponse(raw);
        Assert.True(plan.ParseOk);
        Assert.Single(plan.Actions);
        Assert.Equal("run_realtime_reflex", plan.Actions[0].Type);
        Assert.Equal("subway_v1", plan.Actions[0].Name);
        Assert.Equal(22, plan.Actions[0].DurationSec);
        Assert.Equal("import caesar_rt as rt", plan.Actions[0].Code);
    }
}
