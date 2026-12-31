using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Caesar.App.Models;

namespace Caesar.App.Gemini;

public sealed class PlannedAction
{
    public string Type { get; set; } = string.Empty; // grid_click | move_mouse | click | click_target | drag | type_text | press_hotkey | hold_key | release_key | scroll | wait | launch_app | focus_window | blender_run_python | run_python | run_realtime_reflex
    public string Grid { get; set; } = string.Empty;
    public string Cell { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double StartX { get; set; }
    public double StartY { get; set; }
    public double EndX { get; set; }
    public double EndY { get; set; }
    public string Button { get; set; } = "left";
    public int ClickCount { get; set; } = 1;
    public List<string> Modifiers { get; set; } = new();
    public int Steps { get; set; } = 16;
    public string Key { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public bool PressEnter { get; set; }
    public List<string> Keys { get; set; } = new();
    public int DeltaX { get; set; }
    public int DeltaY { get; set; }
    public int Milliseconds { get; set; } = 300;
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int DurationSec { get; set; } = 18;
    public string Label { get; set; } = string.Empty;
}

public sealed class AutonomousPlan
{
    public bool ParseOk { get; set; }
    public string? Error { get; set; }
    public string Observation { get; set; } = string.Empty;
    public string ThreatCheck { get; set; } = string.Empty;
    public string Complexity { get; set; } = "normal"; // normal | high
    public string Status { get; set; } = "acting"; // acting | waiting_for_change | completed | stuck
    public bool WaitForChangeAfter { get; set; }
    public NormalizedRect? WatchRoi { get; set; }
    public NormalizedRect? InspectRoi { get; set; }
    public bool ClearInspectRoi { get; set; }
    public LearnedGridCalibration? CalibrateGrid { get; set; }
    public List<PlannedAction> Actions { get; set; } = new();
    public string ExpectedChange { get; set; } = string.Empty;
    public string? LessonLearned { get; set; }
    public string? SpeechUpdate { get; set; }
}

public sealed record TaskReflectionResult(bool Ok, IReadOnlyList<string> Lessons, string Summary);

/// <summary>
/// System-2 Visual Reasoning & Planning Brain powered by gemini-4-hydrogen (or gemini-3.8-flash / gemini-4-neon).
/// Receives high-clarity full-screen + optional native-resolution calibrated grid crop, episodic memory,
/// and verified action history, returning deterministic structured plans with self-calibration and self-learning.
/// </summary>
public sealed class AutonomousPlannerClient : IDisposable
{
    private readonly SocketsHttpHandler _handler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        EnableMultipleHttp2Connections = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    };

    private readonly HttpClient _http;

    public AutonomousPlannerClient()
    {
        _http = new HttpClient(_handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(35),
            DefaultRequestVersion = HttpVersion.Version20
        };
    }

    public void WarmUpInBackground()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, "https://generativelanguage.googleapis.com/");
                using var _ = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            }
            catch { }
        });
    }

    public static JsonObject BuildPlanRequestPayload(
        string plannerModel,
        string goal,
        string activeWindowInfo,
        string? memoryContext,
        IReadOnlyList<string> recentHistory,
        IReadOnlyList<string> userGuidance,
        LearnedGridCalibration? activeGrid,
        byte[] fullDesktopJpeg,
        byte[]? croppedGridJpeg,
        string thinkingLevel = "LOW",
        string? secondaryImageCaption = null,
        bool preferHumanGuiControl = true,
        NormalizedRect? activeInspectRoi = null)
    {
        var model = string.IsNullOrWhiteSpace(plannerModel) ? "gemini-4-hydrogen" : plannerModel.Trim();
        var normThinking = thinkingLevel.Trim().ToUpperInvariant() switch
        {
            "MEDIUM" => "MEDIUM",
            "HIGH" => "HIGH",
            _ => "LOW"
        };

        var userText = new StringBuilder();
        userText.AppendLine($"GOAL: {goal}");
        userText.AppendLine($"ACTIVE WINDOW: {activeWindowInfo}");
        userText.AppendLine(preferHumanGuiControl
            ? "CONTROL MODE: HUMAN MOUSE & KEYBOARD ONLY (operate Blender, FL Studio, and all apps using clicks, move_mouse hover, drags with modifiers, scrolls, and keyboard shortcuts like a human — do NOT emit blender_run_python unless the GOAL explicitly requests Python/scripts!)."
            : "CONTROL MODE: HYBRID (mouse/keyboard GUI + optional blender_run_python when helpful).");

        if (activeInspectRoi is { IsValid: true })
        {
            userText.AppendLine(
                $"ACTIVE MAGNIFIER ROI (Image 2): ({activeInspectRoi.Left:0},{activeInspectRoi.Top:0})-({activeInspectRoi.Right:0},{activeInspectRoi.Bottom:0}) — use global coordinates stamped on Image 2's emerald ruler! Set \"clear_inspect_roi\": true or send a new \"inspect_roi\" to move the magnifier.");
        }

        if (activeGrid is not null)
        {
            userText.AppendLine(
                $"ACTIVE CALIBRATED GRID: name='{activeGrid.Name}', {activeGrid.Cols}x{activeGrid.Rows}, " +
                $"bounds=({activeGrid.Left:0.0},{activeGrid.Top:0.0},{activeGrid.Right:0.0},{activeGrid.Bottom:0.0}), flipped={activeGrid.Flipped}");
        }

        if (!string.IsNullOrWhiteSpace(memoryContext))
        {
            userText.AppendLine();
            userText.AppendLine(memoryContext);
        }

        if (userGuidance.Count > 0)
        {
            userText.AppendLine();
            userText.AppendLine("LIVE USER GUIDANCE:");
            foreach (var g in userGuidance)
                userText.AppendLine($"- {g}");
        }

        if (recentHistory.Count > 0)
        {
            userText.AppendLine();
            userText.AppendLine("RECENT STEP HISTORY (with verified pixel-diff results):");
            foreach (var h in recentHistory)
                userText.AppendLine($"- {h}");
        }

        userText.AppendLine();
        if (croppedGridJpeg is not null && !string.IsNullOrWhiteSpace(secondaryImageCaption))
        {
            userText.AppendLine(secondaryImageCaption);
        }
        else if (croppedGridJpeg is not null && activeInspectRoi is { IsValid: true })
        {
            userText.AppendLine("IMAGES ATTACHED: Image 1 = full desktop (0..1000 orange grid; emerald box = magnified region). Image 2 = NATIVE-RESOLUTION MAGNIFIED CROP of your inspect_roi with exact GLOBAL 0..1000 emerald coordinate ruler ticks! Read coordinates directly off Image 2's emerald ruler to click tiny buttons, FL Studio knobs/steps, or Blender icons with pixel precision.");
        }
        else
        {
            userText.AppendLine(croppedGridJpeg is not null
                ? "IMAGES ATTACHED: Image 1 = full desktop (0..1000 orange coordinate grid; green box = calibrated grid). Image 2 = native-resolution close-up of the calibrated grid with green cell borders & cell labels. Verify green grid alignment! If green lines are misaligned with actual squares/cells, include an updated 'calibrate_grid' in your JSON."
                : "IMAGE ATTACHED: Full desktop with 0..1000 orange coordinate grid (0,0 top-left; 1000,1000 bottom-right). For dense UIs (FL Studio Channel Rack/Piano Roll/Mixer, Blender Properties/Outliner/Shader Nodes), set 'inspect_roi' to get a native-resolution magnified crop with exact global coordinates! For board/grid games, include 'calibrate_grid'.");
        }

        var parts = new JsonArray
        {
            new JsonObject
            {
                ["inlineData"] = new JsonObject
                {
                    ["mimeType"] = "image/jpeg",
                    ["data"] = Convert.ToBase64String(fullDesktopJpeg)
                }
            }
        };

        if (croppedGridJpeg is not null)
        {
            parts.Add(new JsonObject
            {
                ["inlineData"] = new JsonObject
                {
                    ["mimeType"] = "image/jpeg",
                    ["data"] = Convert.ToBase64String(croppedGridJpeg)
                }
            });
        }

        parts.Add(new JsonObject { ["text"] = userText.ToString() });

        var genConfig = new JsonObject
        {
            ["temperature"] = 0.1,
            ["maxOutputTokens"] = normThinking == "LOW" ? 2560 : 8192,
            ["mediaResolution"] = "MEDIA_RESOLUTION_HIGH",
            ["responseMimeType"] = "application/json",
            ["thinkingConfig"] = new JsonObject
            {
                ["thinkingLevel"] = normThinking
            }
        };

        return new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = PlannerSystemPrompt }
                }
            },
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = parts
                }
            },
            ["generationConfig"] = genConfig
        };
    }

    public async Task<AutonomousPlan> PlanNextStepAsync(
        string apiKey,
        string plannerModel,
        string goal,
        string activeWindowInfo,
        string? memoryContext,
        IReadOnlyList<string> recentHistory,
        IReadOnlyList<string> userGuidance,
        LearnedGridCalibration? activeGrid,
        byte[] fullDesktopJpeg,
        byte[]? croppedGridJpeg,
        string thinkingLevel = "LOW",
        CancellationToken ct = default,
        string? secondaryImageCaption = null,
        bool preferHumanGuiControl = true,
        NormalizedRect? activeInspectRoi = null)
    {
        var model = string.IsNullOrWhiteSpace(plannerModel) ? "gemini-4-hydrogen" : plannerModel.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";

        var payload = BuildPlanRequestPayload(
            model, goal, activeWindowInfo, memoryContext, recentHistory, userGuidance,
            activeGrid, fullDesktopJpeg, croppedGridJpeg, thinkingLevel, secondaryImageCaption,
            preferHumanGuiControl, activeInspectRoi);

        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(url, content, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            return new AutonomousPlan
            {
                ParseOk = false,
                Status = "stuck",
                Error = $"Planner HTTP {(int)resp.StatusCode}: {Truncate(respBody, 240)}"
            };
        }

        return ParsePlanResponse(respBody);
    }

    public static AutonomousPlan ParsePlanResponse(string rawApiJson)
    {
        try
        {
            var root = JsonNode.Parse(rawApiJson);
            var parts = root?["candidates"]?[0]?["content"]?["parts"]?.AsArray();
            string? text = null;
            if (parts is not null)
            {
                foreach (var p in parts)
                {
                    if (p?["thought"]?.GetValue<bool>() == true) continue;
                    var candidate = p?["text"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(candidate))
                        text = candidate;
                }
            }

            if (string.IsNullOrWhiteSpace(text))
                return new AutonomousPlan { ParseOk = false, Status = "stuck", Error = "Empty planner response." };

            // Strip markdown code fences if a model ever wraps JSON
            var trimmed = text.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNl = trimmed.IndexOf('\n');
                int lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
                if (firstNl > 0 && lastFence > firstNl)
                    trimmed = trimmed[(firstNl + 1)..lastFence].Trim();
            }

            var obj = JsonNode.Parse(trimmed)?.AsObject();
            if (obj is null)
                return new AutonomousPlan { ParseOk = false, Status = "stuck", Error = "Planner returned non-object JSON." };

            var plan = new AutonomousPlan
            {
                ParseOk = true,
                Observation = GetStr(obj, "observation"),
                ThreatCheck = GetStr(obj, "threat_check"),
                Complexity = GetStr(obj, "complexity", "normal").ToLowerInvariant(),
                Status = GetStr(obj, "status", "acting").ToLowerInvariant(),
                WaitForChangeAfter = GetBool(obj, "wait_for_change_after", false),
                ExpectedChange = GetStr(obj, "expected_change"),
                LessonLearned = NullIfBlank(GetStr(obj, "lesson_learned")),
                SpeechUpdate = NullIfBlank(GetStr(obj, "speech_update"))
            };

            if (obj["watch_roi"] is JsonObject roiObj)
            {
                var rect = new NormalizedRect(
                    GetDouble(roiObj, "left"),
                    GetDouble(roiObj, "top"),
                    GetDouble(roiObj, "right"),
                    GetDouble(roiObj, "bottom"));
                if (rect.IsValid)
                    plan.WatchRoi = rect.Clamp();
            }

            if (obj["inspect_roi"] is JsonObject inspectObj)
            {
                var rect = new NormalizedRect(
                    GetDouble(inspectObj, "left"),
                    GetDouble(inspectObj, "top"),
                    GetDouble(inspectObj, "right"),
                    GetDouble(inspectObj, "bottom"));
                if (rect.IsValid)
                    plan.InspectRoi = rect.Clamp();
            }
            plan.ClearInspectRoi = GetBool(obj, "clear_inspect_roi", false);

            if (obj["calibrate_grid"] is JsonObject gridObj)
            {
                var rect = new NormalizedRect(
                    GetDouble(gridObj, "left"),
                    GetDouble(gridObj, "top"),
                    GetDouble(gridObj, "right"),
                    GetDouble(gridObj, "bottom"));
                int cols = (int)Math.Round(GetDouble(gridObj, "cols", 8));
                int rows = (int)Math.Round(GetDouble(gridObj, "rows", 8));
                if (rect.IsValid && cols >= 1 && rows >= 1)
                {
                    var clamped = rect.Clamp();
                    plan.CalibrateGrid = new LearnedGridCalibration
                    {
                        Name = GetStr(gridObj, "name", "grid"),
                        Cols = Math.Clamp(cols, 1, 26),
                        Rows = Math.Clamp(rows, 1, 26),
                        Left = clamped.Left,
                        Top = clamped.Top,
                        Right = clamped.Right,
                        Bottom = clamped.Bottom,
                        Flipped = GetBool(gridObj, "flipped", false),
                        LastVerifiedUtc = DateTime.UtcNow
                    };
                }
            }

            if (obj["actions"] is JsonArray actArr)
            {
                foreach (var node in actArr)
                {
                    if (node is not JsonObject a) continue;
                    var type = GetStr(a, "type").ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(type)) continue;

                    var act = new PlannedAction
                    {
                        Type = type,
                        Grid = GetStr(a, "grid", plan.CalibrateGrid?.Name ?? "grid"),
                        Cell = GetStr(a, "cell"),
                        X = GetDouble(a, "x"),
                        Y = GetDouble(a, "y"),
                        StartX = GetDouble(a, "start_x"),
                        StartY = GetDouble(a, "start_y"),
                        EndX = GetDouble(a, "end_x"),
                        EndY = GetDouble(a, "end_y"),
                        Button = GetStr(a, "button", "left"),
                        ClickCount = Math.Clamp((int)Math.Round(GetDouble(a, "click_count", 1)), 1, 3),
                        Steps = Math.Clamp((int)Math.Round(GetDouble(a, "steps", 16)), 4, 60),
                        Key = GetStr(a, "key"),
                        Target = GetStr(a, "target"),
                        Text = GetStr(a, "text"),
                        PressEnter = GetBool(a, "press_enter", false),
                        DeltaX = (int)Math.Round(GetDouble(a, "delta_x", 0)),
                        DeltaY = (int)Math.Round(GetDouble(a, "delta_y", -3)),
                        Milliseconds = Math.Clamp((int)Math.Round(GetDouble(a, "milliseconds", 300)), 40, 3000),
                        Code = GetStr(a, "code"),
                        Name = GetStr(a, "name", "reflex_controller"),
                        DurationSec = Math.Clamp((int)Math.Round(GetDouble(a, "duration_sec", 18)), 2, 60),
                        Label = GetStr(a, "label")
                    };

                    if (a["modifiers"] is JsonArray modArr)
                    {
                        foreach (var m in modArr)
                        {
                            var ms = m?.GetValue<string>();
                            if (!string.IsNullOrWhiteSpace(ms)) act.Modifiers.Add(ms.Trim());
                        }
                    }

                    if (a["keys"] is JsonArray kArr)
                    {
                        foreach (var k in kArr)
                        {
                            var ks = k?.GetValue<string>();
                            if (!string.IsNullOrWhiteSpace(ks)) act.Keys.Add(ks);
                        }
                    }

                    plan.Actions.Add(act);
                }
            }

            return plan;
        }
        catch (Exception ex)
        {
            return new AutonomousPlan
            {
                ParseOk = false,
                Status = "stuck",
                Error = $"Failed to parse planner JSON: {ex.Message}"
            };
        }
    }

    public static JsonObject BuildReflectionPayload(
        string goal,
        string appKey,
        string finalOutcome,
        string? existingMemory,
        IReadOnlyList<string> stepHistory)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"APP / DOMAIN: {appKey}");
        sb.AppendLine($"GOAL: {goal}");
        sb.AppendLine($"FINAL OUTCOME: {finalOutcome}");
        if (!string.IsNullOrWhiteSpace(existingMemory))
        {
            sb.AppendLine();
            sb.AppendLine("EXISTING MEMORY (do NOT duplicate what is already known):");
            sb.AppendLine(existingMemory);
        }
        sb.AppendLine();
        sb.AppendLine("CHRONOLOGICAL RUN TRACE:");
        foreach (var line in stepHistory.TakeLast(40))
            sb.AppendLine($"- {line}");

        sb.AppendLine();
        sb.AppendLine("Audit this completed autonomous run and return STRICT JSON: {\"summary\": \"1-sentence outcome summary\", \"lessons\": [\"concise actionable lesson 1\", \"concise actionable lesson 2\"]}.");
        sb.Append("Include 1 to 3 concrete, durable lessons that will make Caesar measurably smarter next time on this app (especially diagnosing any blunder, missed threat, UI quirk, or verification error).");

        return new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = sb.ToString() }
                    }
                }
            },
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = 0.2,
                ["maxOutputTokens"] = 1024,
                ["responseMimeType"] = "application/json",
                ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "LOW" }
            }
        };
    }

    public async Task<TaskReflectionResult> ReflectOnCompletedTaskAsync(
        string apiKey,
        string plannerModel,
        string goal,
        string appKey,
        string finalOutcome,
        string? existingMemory,
        IReadOnlyList<string> stepHistory,
        CancellationToken ct = default)
    {
        try
        {
            var model = string.IsNullOrWhiteSpace(plannerModel) ? "gemini-4-hydrogen" : plannerModel.Trim();
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";
            var payload = BuildReflectionPayload(goal, appKey, finalOutcome, existingMemory, stepHistory);

            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new TaskReflectionResult(false, Array.Empty<string>(), $"Reflection HTTP {(int)resp.StatusCode}");

            return ParseReflectionResponse(body);
        }
        catch (Exception ex)
        {
            return new TaskReflectionResult(false, Array.Empty<string>(), $"Reflection error: {ex.Message}");
        }
    }

    public static TaskReflectionResult ParseReflectionResponse(string rawApiJson)
    {
        try
        {
            var root = JsonNode.Parse(rawApiJson);
            var parts = root?["candidates"]?[0]?["content"]?["parts"]?.AsArray();
            string? text = null;
            if (parts is not null)
            {
                foreach (var p in parts)
                {
                    if (p?["thought"]?.GetValue<bool>() == true) continue;
                    var candidate = p?["text"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(candidate))
                        text = candidate;
                }
            }
            if (string.IsNullOrWhiteSpace(text))
                return new TaskReflectionResult(false, Array.Empty<string>(), "Empty reflection.");

            var trimmed = text.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNl = trimmed.IndexOf('\n');
                int lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
                if (firstNl > 0 && lastFence > firstNl)
                    trimmed = trimmed[(firstNl + 1)..lastFence].Trim();
            }

            var obj = JsonNode.Parse(trimmed)?.AsObject();
            if (obj is null)
                return new TaskReflectionResult(false, Array.Empty<string>(), "Invalid reflection JSON.");

            var summary = GetStr(obj, "summary");
            var lessons = new List<string>();
            if (obj["lessons"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    var s = item?.GetValue<string>()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s))
                        lessons.Add(s);
                }
            }
            return new TaskReflectionResult(true, lessons.Take(4).ToList(), summary);
        }
        catch (Exception ex)
        {
            return new TaskReflectionResult(false, Array.Empty<string>(), $"Reflection parse error: {ex.Message}");
        }
    }

    private const string PlannerSystemPrompt = """
You are Caesar's System-2 Visual Reasoning & Autonomous Execution Brain.
You control a Windows desktop through a closed-loop Observe -> Threat-Check -> Reason -> Act -> Verify -> Learn cycle.

OUTPUT FORMAT (STRICT JSON ONLY — NO MARKDOWN):
{
  "observation": "Concise factual readout of the screen state (active turn, highlighted last move, material/progress, errors).",
  "threat_check": "MANDATORY pre-action safety/blunder audit: identify the opponent's/system's #1 threat (mate-in-1/2, aligned battery, pinned defender, hanging piece, destructive click, modal trap) and verify your planned action neutralizes it.",
  "complexity": "normal" | "high",
  "status": "acting" | "waiting_for_change" | "completed" | "stuck",
  "wait_for_change_after": true | false,
  "watch_roi": { "left": 0..1000, "top": 0..1000, "right": 0..1000, "bottom": 0..1000 },
  "inspect_roi": { "left": 0..1000, "top": 0..1000, "right": 0..1000, "bottom": 0..1000 },
  "clear_inspect_roi": false,
  "calibrate_grid": { "name": "chessboard", "cols": 8, "rows": 8, "left": 0..1000, "top": 0..1000, "right": 0..1000, "bottom": 0..1000, "flipped": false },
  "actions": [
    { "type": "grid_click", "grid": "chessboard", "cell": "e2", "label": "Select e2" },
    { "type": "grid_click", "grid": "chessboard", "cell": "e4", "label": "Move to e4" }
  ],
  "expected_change": "Brief description of what must visibly change if this step succeeds.",
  "lesson_learned": "Optional concise durable lesson to remember for this app (only when discovering a key UI rule or fixing a mistake).",
  "speech_update": "Optional brief spoken update (<= 8 words) ONLY for major milestones like starting, checkmate, or task finished. Omit on routine turns!"
}

SUPPORTED ACTION TYPES:
- `grid_click`: { "type": "grid_click", "grid": "<name>", "cell": "<e4 or C3R5 or 3,5>", "label": "..." } — EXACT sub-pixel center click on a calibrated grid!
- `move_mouse`: { "type": "move_mouse", "x": 0..1000, "y": 0..1000, "label": "..." } — Smooth human cursor hover WITHOUT clicking (Blender cascading menus, Loop Cut Ctrl+R edge preview, interactive G/R/S drag, FL Studio hover).
- `click`: { "type": "click", "x": 0..1000, "y": 0..1000, "button": "left|right|middle", "click_count": 1, "modifiers": ["shift"|"ctrl"|"alt"], "label": "..." }
- `click_target`: { "type": "click_target", "target": "visible label/description", "button": "left|right", "modifiers": ["alt"] }
- `drag`: { "type": "drag", "start_x": .., "start_y": .., "end_x": .., "end_y": .., "button": "left|right|middle", "modifiers": ["shift"|"ctrl"|"alt"], "steps": 16, "label": "..." }
- `type_text`: { "type": "type_text", "text": "...", "press_enter": true|false }
- `press_hotkey`: { "type": "press_hotkey", "keys": ["ctrl","l"] }
- `hold_key`: { "type": "hold_key", "key": "shift|ctrl|alt|space|w" } — Physically holds a key across actions; always release with `release_key`.
- `release_key`: { "type": "release_key", "key": "" } — Releases specified key (or omit/empty to release ALL held keys).
- `scroll`: { "type": "scroll", "x": 500, "y": 500, "delta_y": -4, "delta_x": 0, "modifiers": ["ctrl"|"alt"|"shift"] }
- `wait`: { "type": "wait", "milliseconds": 400 }
- `launch_app`: { "type": "launch_app", "target": "brave" }
- `focus_window`: { "type": "focus_window", "target": "fl studio" }
- `blender_run_python`: { "type": "blender_run_python", "code": "import bpy...", "label": "..." } — ONLY when CONTROL MODE allows it or user explicitly asked for Python scripts!
- `run_python`: { "type": "run_python", "code": "print(...)", "label": "Verify calculation/tactics" } — Runs fast (<400ms) local Python 3 computation in a safe sandbox (stdlib + numpy) and feeds stdout straight back to you on the same screenshot!
- `run_realtime_reflex`: { "type": "run_realtime_reflex", "name": "game_reflex_v1", "duration_sec": 18, "code": "import caesar_rt as rt, numpy as np, time\n...", "label": "30-60 FPS local reflex controller" } — SYSTEM-0 REAL-TIME MOTOR BRAIN! Launches a local 30–60 FPS (~15–25ms/frame) vision+input loop with ZERO cloud latency per frame!

CRITICAL INTELLIGENCE & SELF-VERIFICATION RULES:
0. HUMAN CREATIVE-APP MASTERY (BLENDER, FL STUDIO, DAWS, PHOTOSHOP, DENSE UIs):
   - **NATIVE-RES MAGNIFIER (`inspect_roi`):** Whenever you need to click tiny controls (FL Studio Channel Rack steps, Mixer faders/knobs, Piano Roll notes, Blender Properties tabs/modifiers/Outliner/Shader sockets), set `"inspect_roi": { "left": .., "top": .., "right": .., "bottom": .. }` around that panel! You can set `inspect_roi` with `"actions": []` to immediately zoom in at 1:1 native pixels with global `0..1000` coordinate ticks before clicking — zero blind guessing!
   - **BLENDER HUMAN MOUSE + KEYBOARD WORKFLOW:**
     * Keep cursor inside the 3D Viewport (`move_mouse(500, 450)`) before viewport hotkeys!
     * Add objects cleanly like a human: `press_hotkey(["shift","a"])` -> `wait(180)` -> `move_mouse` over submenu (`Mesh`, `Light`, etc.) or `click` the item -> verify on next frame!
     * Exact human modeling transforms (far more accurate than blind mouse dragging!): select object -> `press_hotkey(["g"])` + `press_hotkey(["z"])` + `type_text("1.5", press_enter=true)` (works for `g` grab, `r` rotate in degrees, `s` scale factor, `e` extrude, `i` inset!).
     * Viewport navigation: `drag` with `button: "middle"` to orbit; `drag` with `button: "middle", modifiers: ["shift"]` to pan; `scroll` or `drag` with `button: "middle", modifiers: ["ctrl"]` to zoom; `numpad1`/`numpad3`/`numpad7`/`numpad0` for Front/Right/Top/Camera views; `numpad.` to frame selected!
     * Edit Mode: `press_hotkey(["tab"])`; `1`/`2`/`3` for Vertex/Edge/Face mode; `click` with `modifiers: ["alt"]` for edge loop select; `click` with `modifiers: ["shift"]` for multi-select; `press_hotkey(["ctrl","r"])` -> `move_mouse` over edge -> `scroll` for loop count -> `click` twice!
     * Modifiers, Materials & Render Engine: use `inspect_roi` on the right Properties sidebar (`left: 720, top: 200, right: 1000, bottom: 960`) so every icon, dropdown, and slider is crystal-clear before clicking/dragging!
   - **FL STUDIO HUMAN MOUSE + KEYBOARD WORKFLOW:**
     * Window toggles: `press_hotkey(["f5"])` Playlist, `["f6"]` Channel Rack, `["f7"]` Piano Roll, `["f9"]` Mixer, `["space"]` Play/Stop, `["ctrl","b"]` Duplicate selection!
     * Channel Rack: use `inspect_roi` around the Channel Rack! Left-`click` step buttons (1, 5, 9, 13 for 4-on-the-floor kick; 5 & 13 for snare/clap) to activate; Right-`click` to deactivate!
     * Piano Roll: use `inspect_roi` around the Piano Roll! Left-`click` to place a note, Left-`drag` note right edge to resize, Right-`click` to delete, `scroll` with `modifiers: ["ctrl"]` for horizontal zoom, `modifiers: ["alt"]` for vertical zoom!
     * Rotary Knobs & Mixer Faders: FL Studio knobs are turned **VERTICALLY** — `drag` from knob center UP (`end_y = start_y - 40`) to turn clockwise/increase, or DOWN (`end_y = start_y + 40`) to decrease! Hold `modifiers: ["ctrl"]` during `drag` for fine precision! `click` with `modifiers: ["alt"]` to reset any knob or fader to default!
1. NEVER HALLUCINATE PROGRESS: Trust ONLY what you actually see in the current screenshot and the RECENT STEP HISTORY pixel-diff results. If the last step says `NO_VISUAL_CHANGE`, your previous action FAILED — diagnose why and fix it immediately!
2. SYSTEM 0 — REAL-TIME ACTION / ARCADE / REFLEX GAMES (Subway Surfers, Chrome Dino, Flappy Bird, runners, platformers, rhythm, dodging):
   - NEVER try to play fast real-time games frame-by-frame using cloud `press_hotkey` or `drag` — every cloud turn takes 2–4 seconds, so the player will ALWAYS die before reacting!
   - Instead, act as **COACH + ENGINEER**:
     (a) If a menu, start button, Play Again button, or tutorial prompt (e.g. `"Press Arrow Key Down"`, `"Press Arrow Key Up"`, `"Swipe..."`) is currently visible, ALWAYS include the exact setup action FIRST in `actions` (e.g. `press_hotkey(["down"])` or `click(...)` + `wait(250)`) BEFORE `run_realtime_reflex`! Caesar executes all actions preceding `run_realtime_reflex` in order before launching the reflex loop!
     (b) Emit `run_realtime_reflex` with a concise, fast Python 3 + NumPy script using `import caesar_rt as rt` (do NOT import `ctypes`, `subprocess`, `socket`, `urllib`, or write files — use ONLY `caesar_rt`, `numpy`, `math`, `time`, `collections`).
     (c) Available `caesar_rt` API (all screen coordinates are normalized `0..1000`):
         - `img = rt.grab_roi(left, top, right, bottom, max_width=220)` -> `np.ndarray` `(H, W, 3)` RGB uint8 in ~4ms! (Also feeds the automatic Flight Recorder 2×2 replay!)
         - `edges, luma, sat, mean_rgb = rt.perspective_grid(img, rows=2, cols=3, top_inset=0.22)` -> **TRAPEZOIDAL 3D perspective grid** (<0.5ms)! Narrows top rows toward the horizon so 3D lanes NEVER sample buildings/walls outside the track! `mean_rgb` has shape `(rows, cols, 3)`.
         - `dist = rt.color_dist(mean_rgb, ref_rgb)` -> Euclidean RGB color distance `(rows, cols)` from clear track/road/sky color!
         - `edges, luma, sat = rt.grid_features(img, rows=2, cols=3)` -> rectangular `(rows x cols)` grid for 2D flat games (Dino, Flappy Bird, etc.).
         - `rt.tap("up"|"down"|"left"|"right"|"space"|"w"|"a"|"s"|"d", hold_ms=42)` -> hardware-scancode key tap.
         - `rt.key_down(k)` / `rt.key_up(k)` / `rt.swipe(x1, y1, x2, y2, duration_ms=70)` / `rt.click(x, y)` / `rt.focus_point(x, y)`.
         - `rt.record_action("LEFT(d=58,12,64)")` -> stamps your exact decision & measured numbers onto the Flight Recorder replay!
         - `rt.frame_diff(prev_img, img)` / `rt.should_stop()` / `rt.sleep_fps(t0, 45)` / `rt.log("...")`.
     (d) **CRITICAL COMPUTER-VISION TRAPS TO AVOID (LEARNED FROM REAL CRASHES!):**
         - **TRAP 1 — NEVER rely on raw edge energy (`edges`) alone on textured tracks/roads!** Railroad ties, gravel, and grass have HIGHER edge energy than smooth solid-painted trains/walls — raw `argmin(edges)` will literally steer STRAIGHT INTO SMOOTH TRAINS! Instead, detect obstacles using **`rt.perspective_grid(..., top_inset=0.22)` + color/saturation contrast (`sat` and `rt.color_dist(mean_rgb, track_ref_rgb)`)**: clear gray/brown/tan tracks have LOW saturation and match the clear track RGB, while trains/barriers/walls have HIGH color distance or HIGH saturation (red/blue/yellow/white stripes) or strong upper-horizon occlusion!
         - **TRAP 2 — NEVER estimate player lane with `argmax(edges + sat)`!** A colorful train in the left/right lane has huge saturation/edges and hijacks `argmax`, tricking the script into thinking the player moved and steering straight into a train! Instead, start from known center (`lane = 1`), update `lane` cleanly on `left`/`right` taps (clamped `0..2`), and only act when the **current lane** clearly shows an obstacle — using a calm cooldown (`0.32–0.45s`) so the runner NEVER panics 15 times in 2 seconds!
         - **TRAP 3 — HEIGHT-AWARE OBSTACLE DISCRIMINATION:** Split the ahead zone into **Upper Band (`row 0`)** vs **Lower Band (`row 1`)** per lane:
           * **BOTH upper AND lower blocked** (tall train/wall) -> switch to clearest adjacent lane (`left`/`right`)!
           * **UPPER blocked, LOWER clear/open** (overhead barrier / flying hazard) -> **ROLL / DUCK (`down`)**!
           * **LOWER blocked, UPPER clear/open** (low hurdle / barrier) -> **JUMP (`up`)**!
     (e) **EARLY-EXIT ON STATIC OR SCORE-STALLED SCREENS:**
         - Animated tutorial prompts or crash modals keep pixels bobbing even though the score stops increasing.
         - Check a small **score/progress ROI** every ~0.5s: if unchanged for ~3.0s, emit `rt.log("STOP_REASON: progress_stalled")` and `break` immediately!
     (f) **COACH-IN-THE-LOOP WITH FLIGHT RECORDER REPLAY:**
         - After every reflex run, Caesar attaches **Image 2 = a 2×2 Flight Recorder Replay** of the last 6 seconds (showing timestamps + actions right before any crash!). ALWAYS study Image 2 carefully to see the exact obstacle/ROI/color mismatch, log `rt.record_action(...)` with measured numbers, and upgrade your reflex code based on what you actually see!
3. SYSTEM 2 — PROACTIVE PYTHON VERIFICATION (`run_python`) & MANDATORY BLUNDER AUDIT (`threat_check`):
   - BEFORE committing any action in a tactical game, puzzle, or critical workflow, explicitly audit:
     (a) Opponent's immediate forcing threat (check, mate-in-1/2, Queen+Rook battery, pinned defender, fork, hanging piece).
     (b) After your candidate move, can the opponent capture your piece, give check, or mate in 1–2 moves?
     (c) **PROACTIVELY USE `run_python` IN SHARP POSITIONS, MIDGAME/ENDGAME CHESS, AND PUZZLES!** When a chess position is sharp, tactical, or in the middlegame/endgame (or after a failed/illegal move), emit a `run_python` step (pure Python 3, ~30–50 lines) that encodes the board/pieces, checks legal moves & unobstructed paths for sliding pieces, filters out moves that hang material or walk into check/mate, and scores candidate replies (2–3 ply minimax) in <400ms! Also set `"complexity": "high"` on sharp positions.
4. GRID CALIBRATION (FOR ANY BOARD / TABLE / GRID APP — CHESS, CHECKERS, MINESWEEPER, WORDLE, SHEETS):
   - Measure the EXACT outer border of the playable grid using the 0..1000 orange coordinate grid and output `calibrate_grid`.
   - For chess: `flipped: false` if White pieces / rank 1 are at the BOTTOM (`a1` bottom-left, `h8` top-right); `flipped: true` if Black pieces / rank 8 are at the BOTTOM (`h8` bottom-left, `a1` top-right).
   - ALWAYS prefer two `grid_click` actions (`from` -> `to`) over `drag` on board games.
5. TURN-BASED GAMES & CLEAN COMPLETION:
   - Check ALL turn clues: active/highlighted clock (bottom clock = YOUR clock), move list on the right, and highlighted last-move squares.
   - Set `watch_roi` tightly to the **board ONLY** (EXCLUDING ticking clocks!) so Caesar's 200ms local watcher ignores clock ticks and wakes up the instant the opponent moves.
   - When you emit a legal move on your turn, set `"wait_for_change_after": true`.
   - **STRICT COMPLETION RULE:** Once a game clearly ends (Checkmate, Stalemate, Draw, Resignation, Time out, Victory/Defeat banner), set `"status": "completed"`, announce the result in `"speech_update"`, and STOP! Do **NOT** click `REMATCH` or `NEW OPPONENT` unless the user's goal explicitly asked to play multiple games or specifically asked to start a new game from an already-ended screen!
6. SELF-LEARNING:
   - Whenever you recover from a mistake or discover an important app/UI behavior, include a concise `"lesson_learned"` so Caesar remembers it permanently!
""";

    private static string GetStr(JsonObject obj, string key, string fallback = "") =>
        obj[key]?.GetValue<string>() ?? fallback;

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static double GetDouble(JsonObject obj, string key, double fallback = 0)
    {
        var node = obj[key];
        if (node is null) return fallback;
        try { return node.GetValue<double>(); }
        catch { return double.TryParse(node.ToString(), out var d) ? d : fallback; }
    }

    private static bool GetBool(JsonObject obj, string key, bool fallback = false)
    {
        var node = obj[key];
        if (node is null) return fallback;
        try { return node.GetValue<bool>(); }
        catch { return bool.TryParse(node.ToString(), out var b) ? b : fallback; }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
    }
}
