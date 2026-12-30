using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Caesar.App.Gemini;
using Caesar.App.Models;
using Caesar.App.Native;

namespace Caesar.App.Agent;

/// <summary>
/// Caesar's persistent System-2 Closed-Loop Autonomous Agent:
/// Observe (full + native-res cropped grid) -> Reason (gemini-4-hydrogen) -> Act -> Verify (ROI pixel diff)
/// -> Watch (0ms-API 200ms local ROI watcher) -> Learn (AgentMemoryService).
/// </summary>
public sealed class AutonomousTaskRunner : IAsyncDisposable
{
    private readonly ScreenCaptureService _screenCapture;
    private readonly InputController _input;
    private readonly SafetyHookService _safetyHooks;
    private readonly UiAutomationService _uia;
    private readonly AppLauncherService _launcher;
    private readonly GeminiVisionGrounder _visionGrounder;
    private readonly AutonomousPlannerClient _planner;
    private readonly BlenderBridgeClient _blenderBridge;
    private readonly AgentMemoryService _memory;

    private CancellationTokenSource? _taskCts;
    private Task? _loopTask;
    private readonly ConcurrentQueue<string> _guidanceQueue = new();
    private volatile bool _isRunning;
    private string _currentGoal = string.Empty;

    public bool IsRunning => _isRunning;
    public string CurrentGoal => _currentGoal;

    public event Action<bool, string>? TaskStateChanged;
    public event Action<string>? StatusUpdated;
    public event Action<TranscriptSource, string>? LogMessage;
    public event Action<OverlayAnnotation>? OverlayAnnotationRequested;
    public event Action<string>? SpeechUpdateRequested;

    public Func<bool, Task>? OwnUiClickThroughHandler { get; set; }
    public Func<bool>? IsPausedByHumanProvider { get; set; }
    public Func<AgentMode>? ModeProvider { get; set; }

    public AutonomousTaskRunner(
        ScreenCaptureService screenCapture,
        InputController input,
        SafetyHookService safetyHooks,
        UiAutomationService uia,
        AppLauncherService launcher,
        GeminiVisionGrounder visionGrounder,
        AutonomousPlannerClient planner,
        BlenderBridgeClient blenderBridge,
        AgentMemoryService memory)
    {
        _screenCapture = screenCapture;
        _input = input;
        _safetyHooks = safetyHooks;
        _uia = uia;
        _launcher = launcher;
        _visionGrounder = visionGrounder;
        _planner = planner;
        _blenderBridge = blenderBridge;
        _memory = memory;
    }

    public async Task StartAsync(string goal, AppSettings settings, string? appHint = null)
    {
        await StopAsync("Replaced by new autonomous goal.");

        _currentGoal = goal.Trim();
        while (_guidanceQueue.TryDequeue(out _)) { }

        _taskCts = new CancellationTokenSource();
        _isRunning = true;
        TaskStateChanged?.Invoke(true, _currentGoal);
        CaesarLogger.Info($"AutonomousTaskRunner started: goal='{_currentGoal}' planner={settings.PlannerModel}");
        LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS] Started ({settings.PlannerModel}): {_currentGoal}");

        _planner.WarmUpInBackground();
        _loopTask = Task.Run(() => RunLoopAsync(_currentGoal, settings, appHint, _taskCts.Token));
    }

    public void InjectGuidance(string guidance)
    {
        if (string.IsNullOrWhiteSpace(guidance)) return;
        _guidanceQueue.Enqueue(guidance.Trim());
        LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS GUIDANCE] {guidance.Trim()}");
    }

    public async Task StopAsync(string reason = "Stopped by user.")
    {
        var cts = _taskCts;
        _taskCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (_loopTask is not null)
        {
            try { await _loopTask; } catch { }
            _loopTask = null;
        }

        if (_isRunning)
        {
            _isRunning = false;
            _safetyHooks.SetAgentDrivingState(false);
            TaskStateChanged?.Invoke(false, string.Empty);
            CaesarLogger.Info($"AutonomousTaskRunner stopped: {reason}");
            LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS] {reason}");
        }
    }

    private async Task RunLoopAsync(string goal, AppSettings settings, string? appHint, CancellationToken ct)
    {
        var history = new List<string>();
        var activeGuidance = new List<string>();
        var activeGrids = new Dictionary<string, LearnedGridCalibration>(StringComparer.OrdinalIgnoreCase);
        NormalizedRect? watchRoi = null;
        LearnedGridCalibration? primaryGrid = null;

        int stepNum = 0;
        int consecutiveFailures = 0;
        int consecutiveWaitHeartbeats = 0;
        const int maxSteps = 250; // Supports full 80+ move chess games or long Blender builds!

        var (initialTitle, initialProc) = GetActiveWindowDescriptor();
        var initialAppKey = !string.IsNullOrWhiteSpace(appHint)
            ? AgentMemoryService.ResolveAppKey(appHint, initialProc)
            : AgentMemoryService.ResolveAppKey(initialTitle, initialProc);

        _memory.RecordAutonomousRunStart(initialAppKey);

        // Pre-load any previously learned calibrated grids for this app!
        foreach (var savedGrid in _memory.GetGridsForApp(initialAppKey))
        {
            activeGrids[savedGrid.Name] = savedGrid;
            primaryGrid ??= savedGrid;
            watchRoi ??= savedGrid.Bounds;
        }

        try
        {
            while (!ct.IsCancellationRequested && stepNum < maxSteps)
            {
                // Respect human takeover / pause cleanly without aborting the goal!
                if (IsPausedByHumanProvider?.Invoke() == true)
                {
                    StatusUpdated?.Invoke("Auto · Paused (Human Override)");
                    await Task.Delay(350, ct);
                    continue;
                }

                // Drain any live user spoken guidance
                while (_guidanceQueue.TryDequeue(out var g))
                {
                    activeGuidance.Add(g);
                    if (activeGuidance.Count > 6) activeGuidance.RemoveAt(0);
                }

                stepNum++;
                var (winTitle, procName) = GetActiveWindowDescriptor();
                var appKey = AgentMemoryService.ResolveAppKey(winTitle, procName);
                var memoryCtx = _memory.FormatRecallContext(appKey);

                // Adaptive thinking escalation: LOW normally, MEDIUM automatically when retrying a failed verification!
                string thinkingLevel = consecutiveFailures >= 1 ? "MEDIUM" : "LOW";
                StatusUpdated?.Invoke(consecutiveFailures >= 1
                    ? $"Auto #{stepNum} · Self-correcting ({thinkingLevel})..."
                    : $"Auto #{stepNum} · Thinking...");

                // 1) OBSERVE: Full desktop grid + razor-sharp native-res cropped grid (if calibrated)
                var obs = _screenCapture.CapturePlannerObservation(
                    activeGrid: primaryGrid,
                    watchRoi: watchRoi);

                var planSw = Stopwatch.StartNew();
                var plan = await _planner.PlanNextStepAsync(
                    settings.EffectiveApiKey,
                    settings.PlannerModel,
                    goal,
                    $"\"{winTitle}\" (process: {procName}, appKey: {appKey})",
                    memoryCtx,
                    history.TakeLast(10).ToList(),
                    activeGuidance,
                    primaryGrid,
                    obs.FullDesktopJpeg,
                    obs.CroppedGridJpeg,
                    thinkingLevel,
                    ct);
                planSw.Stop();

                if (!plan.ParseOk)
                {
                    consecutiveFailures++;
                    var errText = $"Step {stepNum} planner error ({planSw.ElapsedMilliseconds}ms): {plan.Error}";
                    CaesarLogger.Warn(errText);
                    LogMessage?.Invoke(TranscriptSource.System, $"[AUTO] {errText}");
                    history.Add(errText);
                    if (consecutiveFailures >= 4)
                    {
                        SpeechUpdateRequested?.Invoke("I hit repeated planning errors and paused the task.");
                        break;
                    }
                    await Task.Delay(700, ct);
                    continue;
                }

                CaesarLogger.Info($"Auto #{stepNum} ({planSw.ElapsedMilliseconds}ms, {thinkingLevel}): status={plan.Status} actions={plan.Actions.Count} obs='{Truncate(plan.Observation, 120)}'");
                LogMessage?.Invoke(TranscriptSource.Tool, $"[AUTO #{stepNum} · {planSw.ElapsedMilliseconds}ms] {plan.Observation}");

                // 2) APPLY CALIBRATION / WATCH ROI / SELF-LEARNING LESSONS
                if (plan.CalibrateGrid is not null && plan.CalibrateGrid.Bounds.IsValid)
                {
                    activeGrids[plan.CalibrateGrid.Name] = plan.CalibrateGrid;
                    primaryGrid = plan.CalibrateGrid;
                    watchRoi = plan.CalibrateGrid.Bounds;
                    _memory.SaveGridCalibration(appKey, plan.CalibrateGrid);
                    LogMessage?.Invoke(TranscriptSource.System,
                        $"[CALIBRATED] '{plan.CalibrateGrid.Name}' {plan.CalibrateGrid.Cols}x{plan.CalibrateGrid.Rows} " +
                        $"({plan.CalibrateGrid.Left:0},{plan.CalibrateGrid.Top:0})-({plan.CalibrateGrid.Right:0},{plan.CalibrateGrid.Bottom:0}) flipped={plan.CalibrateGrid.Flipped}");
                }
                else if (plan.WatchRoi is not null && plan.WatchRoi.IsValid)
                {
                    watchRoi = plan.WatchRoi;
                }

                if (!string.IsNullOrWhiteSpace(plan.LessonLearned))
                {
                    _memory.RecordLesson(appKey, plan.LessonLearned, consecutiveFailures > 0 ? "correction" : "strategy");
                    LogMessage?.Invoke(TranscriptSource.System, $"[LEARNED] {plan.LessonLearned}");
                }

                if (!string.IsNullOrWhiteSpace(plan.SpeechUpdate))
                {
                    SpeechUpdateRequested?.Invoke(plan.SpeechUpdate);
                }

                // 3) CHECK TERMINAL OR WAIT STATES
                if (plan.Status == "completed")
                {
                    StatusUpdated?.Invoke("Auto · Completed!");
                    LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS] Completed: {plan.Observation}");
                    if (string.IsNullOrWhiteSpace(plan.SpeechUpdate))
                        SpeechUpdateRequested?.Invoke("Task completed.");
                    break;
                }

                if (plan.Status == "stuck")
                {
                    StatusUpdated?.Invoke("Auto · Needs your help");
                    LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS] Stuck: {plan.Observation}");
                    if (string.IsNullOrWhiteSpace(plan.SpeechUpdate))
                        SpeechUpdateRequested?.Invoke($"I'm stuck: {Truncate(plan.Observation, 80)}");
                    break;
                }

                if (plan.Status == "waiting_for_change" && plan.Actions.Count == 0)
                {
                    consecutiveWaitHeartbeats++;
                    var roiToWatch = watchRoi ?? primaryGrid?.Bounds;
                    StatusUpdated?.Invoke($"Auto #{stepNum} · Watching for move...");

                    var (changed, diff) = await WaitForVisualChangeAsync(
                        roiToWatch,
                        baselineLuma: obs.RegionLuma,
                        changeThreshold: roiToWatch is not null ? 0.0014 : 0.0030,
                        maxWaitMs: consecutiveWaitHeartbeats <= 2 ? 9000 : 12000,
                        ct);

                    if (changed)
                    {
                        consecutiveWaitHeartbeats = 0;
                        // Give opponent piece animation 180ms to finish settling cleanly
                        await Task.Delay(180, ct);
                        history.Add($"Step {stepNum}: Watched region -> CHANGE DETECTED (diff={diff:0.0000})! Opponent/screen updated.");
                    }
                    else
                    {
                        history.Add($"Step {stepNum}: Watched region for timeout with no board pixel change; re-checking state.");
                    }
                    continue;
                }

                consecutiveWaitHeartbeats = 0;

                // 4) ACT + CLOSED-LOOP VERIFICATION!
                var mode = ModeProvider?.Invoke() ?? AgentMode.Drive;
                if (mode is AgentMode.Guide or AgentMode.DryRun)
                {
                    EmitPreviewForPlannedActions(plan.Actions, activeGrids);
                    history.Add($"Step {stepNum}: Previewed {plan.Actions.Count} action(s) in {mode} mode.");
                    await Task.Delay(1200, ct);
                    continue;
                }

                var effectiveVerifyRoi = watchRoi ?? primaryGrid?.Bounds;
                var beforeLuma = _screenCapture.CaptureRegionLuma(effectiveVerifyRoi);

                var (execSummary, anyMutated, execFailed) = await ExecutePlannedActionsAsync(
                    plan.Actions, activeGrids, settings, stepNum, ct);

                if (!anyMutated)
                {
                    history.Add($"Step {stepNum}: {execSummary}");
                    continue;
                }

                // Wait for UI/browser paint, then VERIFY pixel change inside the ROI!
                await Task.Delay(260, ct);
                var afterLuma = _screenCapture.CaptureRegionLuma(effectiveVerifyRoi);
                double actionDiff = ScreenCaptureService.ComputeLumaDiffRatio(beforeLuma, afterLuma, pixelDeltaThreshold: 12);
                double verifyThreshold = effectiveVerifyRoi is not null ? 0.0010 : 0.0015;
                bool verifiedChanged = !execFailed && actionDiff >= verifyThreshold;

                if (!verifiedChanged)
                {
                    consecutiveFailures++;
                    _memory.RecordActionOutcome(appKey, verifiedChanged: false);
                    StatusUpdated?.Invoke($"Auto #{stepNum} · Missed — self-correcting...");
                    var failEntry = $"Step {stepNum}: Executed [{execSummary}] -> NO_VISUAL_CHANGE (diff={actionDiff:0.0000} < {verifyThreshold:0.0000})! " +
                                    "Action failed, clicked wrong/empty square, move was illegal, or window wasn't focused. Inspect carefully and correct!";
                    history.Add(failEntry);
                    LogMessage?.Invoke(TranscriptSource.System, $"[VERIFY FAIL] {execSummary} (diff={actionDiff:0.0000}) — retrying with deeper thinking.");
                    CaesarLogger.Warn($"Auto #{stepNum} verification failed: {execSummary} diff={actionDiff:0.0000}");

                    // Clear any accidental piece selection on board games before retrying if needed?
                    // No — let the planner SEE the selected square highlight on the next frame so it knows exactly where its click landed!
                    continue;
                }

                // VERIFIED!
                bool wasCorrection = consecutiveFailures > 0;
                consecutiveFailures = 0;
                _memory.RecordActionOutcome(appKey, verifiedChanged: true, wasRetryCorrection: wasCorrection);
                StatusUpdated?.Invoke($"Auto #{stepNum} · {Truncate(execSummary, 24)} ✓");
                history.Add($"Step {stepNum}: Executed [{execSummary}] -> VERIFIED_CHANGE (diff={actionDiff:0.0000}).");
                CaesarLogger.Info($"Auto #{stepNum} VERIFIED: {execSummary} diff={actionDiff:0.0000}");

                // If this was a turn-based move (e.g. our chess move), wait 300ms for animation to settle,
                // then immediately enter 200ms local ROI watch so we wake up the INSTANT the opponent replies!
                if (plan.WaitForChangeAfter)
                {
                    await Task.Delay(300, ct);
                    var postMoveBaseline = _screenCapture.CaptureRegionLuma(effectiveVerifyRoi);
                    StatusUpdated?.Invoke($"Auto #{stepNum} · Waiting for opponent...");
                    var (oppChanged, oppDiff) = await WaitForVisualChangeAsync(
                        effectiveVerifyRoi,
                        postMoveBaseline,
                        changeThreshold: effectiveVerifyRoi is not null ? 0.0014 : 0.0030,
                        maxWaitMs: 10000,
                        ct);

                    if (oppChanged)
                    {
                        await Task.Delay(180, ct);
                        history.Add($"Post-step {stepNum} watch: OPPONENT/SCREEN CHANGED (diff={oppDiff:0.0000}) — ready to act!");
                    }
                    else
                    {
                        history.Add($"Post-step {stepNum} watch: 10s heartbeat check (no ROI change yet).");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean stop
        }
        catch (Exception ex)
        {
            CaesarLogger.Error("AutonomousTaskRunner crashed", ex);
            LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS ERROR] {ex.Message}");
            StatusUpdated?.Invoke("Auto · Error");
        }
        finally
        {
            _safetyHooks.SetAgentDrivingState(false);
            if (_isRunning)
            {
                _isRunning = false;
                TaskStateChanged?.Invoke(false, string.Empty);
            }
        }
    }

    private async Task<(bool Changed, double DiffRatio)> WaitForVisualChangeAsync(
        NormalizedRect? roi,
        byte[] baselineLuma,
        double changeThreshold,
        int maxWaitMs,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < maxWaitMs)
        {
            await Task.Delay(200, ct);
            if (IsPausedByHumanProvider?.Invoke() == true)
                continue;

            var current = _screenCapture.CaptureRegionLuma(roi);
            double diff = ScreenCaptureService.ComputeLumaDiffRatio(baselineLuma, current, pixelDeltaThreshold: 12);
            if (diff >= changeThreshold)
                return (true, diff);
        }
        return (false, 0.0);
    }

    private async Task<(string Summary, bool AnyMutated, bool Failed)> ExecutePlannedActionsAsync(
        IReadOnlyList<PlannedAction> actions,
        Dictionary<string, LearnedGridCalibration> grids,
        AppSettings settings,
        int stepNum,
        CancellationToken ct)
    {
        var log = new List<string>();
        bool anyMutated = false;
        bool failed = false;

        int limit = Math.Min(actions.Count, 6);
        for (int i = 0; i < limit; i++)
        {
            if (ct.IsCancellationRequested || IsPausedByHumanProvider?.Invoke() == true)
                break;

            var a = actions[i];
            switch (a.Type)
            {
                case "grid_click":
                {
                    var gridName = string.IsNullOrWhiteSpace(a.Grid) ? grids.Keys.FirstOrDefault() ?? "grid" : a.Grid;
                    if (!grids.TryGetValue(gridName, out var grid))
                    {
                        grid = grids.Values.FirstOrDefault();
                    }

                    if (grid is null || !grid.TryResolveCellCenter(a.Cell, out double gx, out double gy))
                    {
                        log.Add($"grid_click({a.Cell}):UNRESOLVED");
                        failed = true;
                        break;
                    }

                    anyMutated = true;
                    EmitClickPulse(gx, gy, string.IsNullOrWhiteSpace(a.Label) ? a.Cell : a.Label);
                    _safetyHooks.SetAgentDrivingState(true);
                    var res = await _input.ClickNormalizedAsync(gx, gy, a.Button, a.ClickCount, OwnUiClickThroughHandler, ct);
                    log.Add($"grid_click({a.Cell}@{gx:0},{gy:0}):{(res.Success ? "ok" : "blocked")}");
                    if (!res.Success) failed = true;
                    break;
                }

                case "click":
                {
                    anyMutated = true;
                    EmitClickPulse(a.X, a.Y, a.Label);
                    _safetyHooks.SetAgentDrivingState(true);
                    var res = await _input.ClickNormalizedAsync(a.X, a.Y, a.Button, a.ClickCount, OwnUiClickThroughHandler, ct);
                    log.Add($"click({a.X:0},{a.Y:0}):{(res.Success ? "ok" : "blocked")}");
                    if (!res.Success) failed = true;
                    break;
                }

                case "click_target":
                {
                    anyMutated = true;
                    var (uiaHit, compactUia) = _uia.FindBestElementAndContext(IntPtr.Zero, a.Target, timeoutMs: 55);
                    double tx, ty;
                    if (uiaHit is not null)
                    {
                        tx = uiaHit.CenterNormX;
                        ty = uiaHit.CenterNormY;
                    }
                    else
                    {
                        var frame = _screenCapture.CaptureOrReuseGridFrame(maxWidth: 1024, jpegQuality: 72);
                        var ground = await _visionGrounder.LocateTargetAsync(
                            settings.EffectiveApiKey, settings.VisionModel, frame.JpegBytes, a.Target,
                            string.IsNullOrWhiteSpace(compactUia) ? null : compactUia, ct);
                        if (!ground.Found)
                        {
                            log.Add($"click_target({a.Target}):miss");
                            failed = true;
                            break;
                        }
                        tx = ground.X;
                        ty = ground.Y;
                    }

                    EmitClickPulse(tx, ty, a.Target);
                    _safetyHooks.SetAgentDrivingState(true);
                    var res = await _input.ClickNormalizedAsync(tx, ty, a.Button, a.ClickCount, OwnUiClickThroughHandler, ct);
                    log.Add($"click_target({a.Target}):{(res.Success ? "ok" : "blocked")}");
                    if (!res.Success) failed = true;
                    break;
                }

                case "drag":
                {
                    anyMutated = true;
                    OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                    {
                        Shape = AnnotationShape.Arrow,
                        X = a.StartX,
                        Y = a.StartY,
                        WidthOrEndX = a.EndX,
                        HeightOrEndY = a.EndY,
                        Label = a.Label,
                        AccentHex = "#D97706",
                        ExpiresAtUtc = DateTime.UtcNow.AddMilliseconds(1600)
                    });
                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.DragNormalizedAsync(a.StartX, a.StartY, a.EndX, a.EndY, a.Button, ct: ct);
                    log.Add($"drag({a.StartX:0},{a.StartY:0}->{a.EndX:0},{a.EndY:0})");
                    break;
                }

                case "type_text":
                {
                    anyMutated = true;
                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.TypeTextAsync(a.Text, a.PressEnter, ct);
                    log.Add($"type({a.Text.Length}c,enter={a.PressEnter})");
                    break;
                }

                case "press_hotkey":
                {
                    if (a.Keys.Count > 0)
                    {
                        anyMutated = true;
                        _safetyHooks.SetAgentDrivingState(true);
                        await _input.PressHotkeyAsync(a.Keys, ct);
                        log.Add($"hotkey({string.Join("+", a.Keys)})");
                    }
                    break;
                }

                case "scroll":
                {
                    anyMutated = true;
                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.ScrollNormalizedAsync(a.X > 0 ? a.X : 500, a.Y > 0 ? a.Y : 500, 0, a.DeltaY, ct);
                    log.Add($"scroll({a.DeltaY})");
                    break;
                }

                case "launch_app":
                {
                    anyMutated = true;
                    var (ok, _) = _launcher.Launch(a.Target);
                    log.Add($"launch({a.Target}):{(ok ? "ok" : "fail")}");
                    if (!ok) failed = true;
                    break;
                }

                case "focus_window":
                {
                    anyMutated = true;
                    var (ok, _, _) = _launcher.FocusWindow(a.Target);
                    log.Add($"focus({a.Target}):{(ok ? "ok" : "fail")}");
                    if (!ok) failed = true;
                    break;
                }

                case "blender_run_python":
                {
                    anyMutated = true;
                    var resp = await _blenderBridge.ExecutePythonAsync(
                        settings.BlenderBridgeHost, settings.BlenderBridgePort, a.Code, ct);
                    log.Add($"blender({a.Label}):{(resp.Ok ? "ok" : resp.Error)}");
                    if (!resp.Ok) failed = true;
                    break;
                }

                case "wait":
                {
                    await Task.Delay(a.Milliseconds, ct);
                    log.Add($"wait({a.Milliseconds}ms)");
                    break;
                }
            }

            // Crisp inter-action rhythm (85ms between pair clicks like from-square -> to-square)
            if (i + 1 < limit)
                await Task.Delay(85, ct);
        }

        _safetyHooks.SetAgentDrivingState(false);
        return (string.Join(" -> ", log), anyMutated, failed);
    }

    private void EmitPreviewForPlannedActions(
        IReadOnlyList<PlannedAction> actions,
        Dictionary<string, LearnedGridCalibration> grids)
    {
        foreach (var a in actions)
        {
            if (a.Type == "grid_click")
            {
                var grid = grids.Values.FirstOrDefault();
                if (grid is not null && grid.TryResolveCellCenter(a.Cell, out double gx, out double gy))
                    EmitClickPulse(gx, gy, a.Cell);
            }
            else if (a.Type == "click")
            {
                EmitClickPulse(a.X, a.Y, a.Label);
            }
        }
    }

    private void EmitClickPulse(double x, double y, string label)
    {
        OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
        {
            Shape = AnnotationShape.ClickPulse,
            X = x,
            Y = y,
            WidthOrEndX = 24,
            HeightOrEndY = 24,
            Label = label,
            AccentHex = "#D97706",
            ExpiresAtUtc = DateTime.UtcNow.AddMilliseconds(1300)
        });
    }

    private static (string Title, string ProcessName) GetActiveWindowDescriptor()
    {
        var fg = Win32Api.GetForegroundWindow();
        if (fg == IntPtr.Zero) return ("Desktop", "explorer");
        var title = Win32Api.GetWindowTitle(fg);
        Win32Api.GetWindowThreadProcessId(fg, out uint pid);
        var proc = Win32Api.GetProcessNameSafe(pid);
        return (title, proc);
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";

    public async ValueTask DisposeAsync()
    {
        await StopAsync("Disposing autonomous runner.");
    }
}
