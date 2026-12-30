using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Caesar.App.Models;

namespace Caesar.App.Gemini;

public sealed class PlannedAction
{
    public string Type { get; set; } = string.Empty; // grid_click | click | click_target | drag | type_text | press_hotkey | scroll | wait | launch_app | focus_window | blender_run_python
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
    public string Target { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public bool PressEnter { get; set; }
    public List<string> Keys { get; set; } = new();
    public int DeltaY { get; set; }
    public int Milliseconds { get; set; } = 300;
    public string Code { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

public sealed class AutonomousPlan
{
    public bool ParseOk { get; set; }
    public string? Error { get; set; }
    public string Observation { get; set; } = string.Empty;
    public string Status { get; set; } = "acting"; // acting | waiting_for_change | completed | stuck
    public bool WaitForChangeAfter { get; set; }
    public NormalizedRect? WatchRoi { get; set; }
    public LearnedGridCalibration? CalibrateGrid { get; set; }
    public List<PlannedAction> Actions { get; set; } = new();
    public string ExpectedChange { get; set; } = string.Empty;
    public string? LessonLearned { get; set; }
    public string? SpeechUpdate { get; set; }
}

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
        string thinkingLevel = "LOW")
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
        userText.AppendLine(croppedGridJpeg is not null
            ? "IMAGES ATTACHED: Image 1 = full desktop (0..1000 orange coordinate grid; green box = calibrated grid). Image 2 = native-resolution close-up of the calibrated grid with green cell borders & cell labels. Verify green grid alignment! If green lines are misaligned with actual squares/cells, include an updated 'calibrate_grid' in your JSON."
            : "IMAGE ATTACHED: Full desktop with 0..1000 orange coordinate grid (0,0 top-left; 1000,1000 bottom-right). If the task involves a grid/board (chess, checkers, Minesweeper, spreadsheet, etc.), include 'calibrate_grid' with exact outer bounds of the playable grid so Caesar can overlay cell labels and click sub-pixel centers accurately!");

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
            ["maxOutputTokens"] = 2048,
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
        CancellationToken ct = default)
    {
        var model = string.IsNullOrWhiteSpace(plannerModel) ? "gemini-4-hydrogen" : plannerModel.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";

        var payload = BuildPlanRequestPayload(
            model, goal, activeWindowInfo, memoryContext, recentHistory, userGuidance,
            activeGrid, fullDesktopJpeg, croppedGridJpeg, thinkingLevel);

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
                        Target = GetStr(a, "target"),
                        Text = GetStr(a, "text"),
                        PressEnter = GetBool(a, "press_enter", false),
                        DeltaY = (int)Math.Round(GetDouble(a, "delta_y", -3)),
                        Milliseconds = Math.Clamp((int)Math.Round(GetDouble(a, "milliseconds", 300)), 40, 3000),
                        Code = GetStr(a, "code"),
                        Label = GetStr(a, "label")
                    };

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

    private const string PlannerSystemPrompt = """
You are Caesar's System-2 Visual Reasoning & Autonomous Execution Brain.
You control a Windows desktop through a closed-loop Observe -> Reason -> Act -> Verify -> Learn cycle.

OUTPUT FORMAT (STRICT JSON ONLY — NO MARKDOWN):
{
  "observation": "Concise factual readout of the screen state (active turn, highlighted last move, errors, progress).",
  "status": "acting" | "waiting_for_change" | "completed" | "stuck",
  "wait_for_change_after": true | false,
  "watch_roi": { "left": 0..1000, "top": 0..1000, "right": 0..1000, "bottom": 0..1000 },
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
- `click`: { "type": "click", "x": 0..1000, "y": 0..1000, "button": "left|right|middle", "click_count": 1, "label": "..." }
- `click_target`: { "type": "click_target", "target": "visible label/description" }
- `drag`: { "type": "drag", "start_x": .., "start_y": .., "end_x": .., "end_y": .., "button": "left", "label": "..." }
- `type_text`: { "type": "type_text", "text": "...", "press_enter": true|false }
- `press_hotkey`: { "type": "press_hotkey", "keys": ["ctrl","l"] }
- `scroll`: { "type": "scroll", "x": 500, "y": 500, "delta_y": -4 }
- `wait`: { "type": "wait", "milliseconds": 400 }
- `launch_app`: { "type": "launch_app", "target": "brave" }
- `focus_window`: { "type": "focus_window", "target": "lichess" }
- `blender_run_python`: { "type": "blender_run_python", "code": "import bpy...", "label": "..." }

CRITICAL INTELLIGENCE & SELF-VERIFICATION RULES:
1. NEVER HALLUCINATE PROGRESS: Trust ONLY what you actually see in the current screenshot and the RECENT STEP HISTORY pixel-diff results. If the last step says `NO_VISUAL_CHANGE`, your previous click/move FAILED — diagnose why (misaligned grid, illegal move, piece already selected, wrong side, popup blocking, unfocused window) and fix it immediately!
2. GRID CALIBRATION (FOR ANY BOARD / TABLE / GRID APP — CHESS, CHECKERS, MINESWEEPER, WORDLE, SHEETS):
   - On the first step (or whenever no calibrated grid exists yet or the green overlay lines don't sit squarely on the real grid borders): measure the EXACT outer border of the 8x8 (or NxM) grid using the 0..1000 orange coordinate grid and output `calibrate_grid`.
   - For chess: `flipped: false` if White pieces / rank 1 are at the BOTTOM (a1 bottom-left, h8 top-right); `flipped: true` if Black pieces / rank 8 are at the BOTTOM (h8 bottom-left, a1 top-right). Look at the tiny rank/file numbers on the board edges!
   - When Image 2 (cropped green-overlaid grid) is provided: ALWAYS inspect whether the green grid lines sit right on the square edges! If shifted, output a refined `calibrate_grid` immediately.
   - ALWAYS prefer two `grid_click` actions (`from` cell -> `to` cell) over `drag` on board games like Lichess/Chess.com — clicking source then destination is 100% deterministic and never drops pieces halfway!
3. TURN-BASED GAMES (E.G. CHESS ON LICHESS / CHESS.COM):
   - Determine YOUR side carefully (the side at the BOTTOM of the board, unless the user explicitly told you otherwise).
   - Determine WHOSE TURN IT IS with 100% precision by checking ALL clues:
     (a) Active/highlighted clock (on Lichess, the active player's clock has a green/highlighted background and ticks down; the bottom clock is YOUR clock!).
     (b) Move list on the right (if White just played move N without a Black reply yet, it is Black's turn; if both White and Black played move N, it is White's turn!).
     (c) Highlighted last-move squares on the board (if an opponent piece just landed on a highlighted square, it is YOUR turn!).
   - NEVER claim "waiting for opponent" if the move list or bottom clock shows it is YOUR turn!
   - Before choosing a chess move, double-check EVERY legality rule on the cropped board:
     (1) Your piece is actually on the `from` square!
     (2) The move follows the piece's legal movement and has no pieces blocking its path (except Knights)!
     (3) Your King is NOT left in check (if your King is currently in check, you MUST resolve check via capture, block, or King move)!
     (4) If a pawn reaches the last rank and a promotion picker appears, click the Queen icon on the next step!
   - Set `watch_roi` tightly to the **board ONLY** (same bounds as `calibrate_grid`, EXCLUDING the ticking clocks!) so Caesar's 200ms local watcher ignores clock ticks and wakes up the INSTANT the opponent moves a piece!
   - When you emit a legal move on your turn, set `"wait_for_change_after": true` so once Caesar verifies your move changed the board, it immediately watches for the opponent's reply without wasting an extra API call.
   - If the game has ended (Checkmate, Stalemate, Draw, Resignation, Time out, Victory/Defeat banner), set `"status": "completed"`, give a concise `"speech_update"` announcing the result, and stop!
4. SELF-LEARNING:
   - Whenever you recover from a `NO_VISUAL_CHANGE` error or discover an important UI behavior (e.g. "Click source then destination square on Lichess", "Promotion popup appears vertically from promotion square"), include a short, reusable `"lesson_learned"` so Caesar remembers it permanently!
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
