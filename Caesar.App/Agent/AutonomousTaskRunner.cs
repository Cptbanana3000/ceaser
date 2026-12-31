using System.Collections.Concurrent;
using System.Diagnostics;
using Caesar.App.Gemini;
using Caesar.App.Models;
using Caesar.App.Native;

namespace Caesar.App.Agent;

/// <summary>
/// Caesar's persistent System-2 Closed-Loop Autonomous Agent:
/// Observe (full + native-res cropped grid) -> Threat-Check & Reason (gemini-4-hydrogen)
/// -> Compute (safe local Python sandbox) -> Act -> Smart Verify (ROI vs Full-Screen)
/// -> Watch (0ms-API 45s local ROI watcher) -> Post-Task Reflection & Self-Learning (AgentMemoryService).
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
    private readonly LocalPythonSandbox _pythonSandbox = new();
    private readonly LocalReflexEngine _reflexEngine;

    private CancellationTokenSource? _taskCts;
    private Task? _loopTask;
    private readonly ConcurrentQueue<string> _guidanceQueue = new();
    private volatile bool _isRunning;
    private string _currentGoal = string.Empty;

    private string _lastExternalTitle = "Desktop";
    private string _lastExternalProc = "explorer";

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
        _reflexEngine = new LocalReflexEngine(_pythonSandbox);
    }

    public async Task StartAsync(string goal, AppSettings settings, string? appHint = null)
    {
        await StopAsync("Replaced by new autonomous goal.");

        _currentGoal = goal.Trim();
        while (_guidanceQueue.TryDequeue(out _)) { }

        _taskCts = new CancellationTokenSource();
        _isRunning = true;
        TaskStateChanged?.Invoke(true, _currentGoal);
        CaesarLogger.Info($"AutonomousTaskRunner started: goal='{_currentGoal}' planner={settings.PlannerModel} profile={settings.PlannerThinkingProfile} python={settings.EnablePythonSandbox}");
        LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS] Started ({settings.PlannerModel} · {settings.PlannerThinkingProfile}): {_currentGoal}");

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
            _input.ReleaseAllHeldKeys();
            _safetyHooks.SetAgentDrivingState(false);
            TaskStateChanged?.Invoke(false, string.Empty);
            CaesarLogger.Info($"AutonomousTaskRunner stopped: {reason}");
            LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS] {reason}");
        }
    }

    public static string ResolveThinkingLevel(
        string profile,
        string lastComplexity,
        int consecutiveFailures,
        int verifiedMovesCount)
    {
        var p = (profile ?? "Adaptive").Trim().ToLowerInvariant();
        bool isSharp = lastComplexity.Equals("high", StringComparison.OrdinalIgnoreCase);

        if (p == "deep")
        {
            return (consecutiveFailures >= 1 || isSharp) ? "HIGH" : "MEDIUM";
        }
        if (p == "fast")
        {
            return consecutiveFailures >= 1 ? "MEDIUM" : "LOW";
        }

        // Default "Adaptive":
        // - 2+ consecutive failures -> HIGH
        // - 1st retry OR sharp/complex position OR mid/late game (>= 10 moves) -> MEDIUM
        // - Opening / routine steps -> LOW
        if (consecutiveFailures >= 2) return "HIGH";
        if (consecutiveFailures >= 1 || isSharp || verifiedMovesCount >= 10) return "MEDIUM";
        return "LOW";
    }

    /// <summary>
    /// Determines whether post-action verification should inspect the tight ROI (e.g. chessboard)
    /// or the full screen (e.g. when clicking buttons outside the board like NEW OPPONENT or navigating).
    /// </summary>
    public static bool ShouldVerifyInsideRoi(IReadOnlyList<PlannedAction> actions, NormalizedRect? roi)
    {
        if (roi is null || !roi.IsValid || actions.Count == 0)
            return false;

        foreach (var a in actions)
        {
            if (a.Type is "launch_app" or "focus_window" or "press_hotkey" or "type_text" or "scroll" or "click_target" or "move_mouse" or "hold_key" or "release_key")
                return false;

            if (a.Type == "click")
            {
                bool inside = a.X >= roi.Left - 10 && a.X <= roi.Right + 10
                           && a.Y >= roi.Top - 10 && a.Y <= roi.Bottom + 10;
                if (!inside) return false;
            }
            else if (a.Type == "drag")
            {
                bool inside = a.StartX >= roi.Left - 10 && a.StartX <= roi.Right + 10
                           && a.StartY >= roi.Top - 10 && a.StartY <= roi.Bottom + 10;
                if (!inside) return false;
            }
        }
        return true;
    }

    private async Task RunLoopAsync(string goal, AppSettings settings, string? appHint, CancellationToken ct)
    {
        var history = new List<string>();
        var activeGuidance = new List<string>();
        var activeGrids = new Dictionary<string, LearnedGridCalibration>(StringComparer.OrdinalIgnoreCase);
        NormalizedRect? watchRoi = null;
        NormalizedRect? inspectRoi = null;
        LearnedGridCalibration? primaryGrid = null;

        int stepNum = 0;
        int verifiedMovesCount = 0;
        int consecutiveFailures = 0;
        int consecutivePythonCalls = 0;
        string lastComplexity = "normal";
        string finalOutcome = "Stopped by user";
        PlannerObservationFrames? reusableObs = null;
        byte[]? pendingReplayJpeg = null;
        string? pendingReplayCaption = null;

        const int maxSteps = 250;

        var (initialTitle, initialProc) = GetActiveExternalWindowDescriptor();
        var activeAppKey = !string.IsNullOrWhiteSpace(appHint)
            ? AgentMemoryService.ResolveAppKey(appHint, initialProc)
            : AgentMemoryService.ResolveAppKey(initialTitle, initialProc);

        // Track dominant non-shell app key across the entire run so clicking the taskbar/Stop button
        // never hijacks post-task reflection into a bogus 'explorer' profile.
        var appKeyStepCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!AgentMemoryService.IsIgnoredInternalAppKey(activeAppKey) && !AgentMemoryService.IsShellFallbackAppKey(activeAppKey))
            appKeyStepCounts[activeAppKey] = 1;

        _memory.RecordAutonomousRunStart(activeAppKey);

        foreach (var savedGrid in _memory.GetGridsForApp(activeAppKey))
        {
            activeGrids[savedGrid.Name] = savedGrid;
            primaryGrid ??= savedGrid;
            watchRoi ??= savedGrid.Bounds;
        }

        try
        {
            while (!ct.IsCancellationRequested && stepNum < maxSteps)
            {
                if (IsPausedByHumanProvider?.Invoke() == true)
                {
                    _input.ReleaseAllHeldKeys();
                    StatusUpdated?.Invoke("Auto · Paused (Human Override)");
                    await Task.Delay(350, ct);
                    continue;
                }

                while (_guidanceQueue.TryDequeue(out var g))
                {
                    activeGuidance.Add(g);
                    if (activeGuidance.Count > 6) activeGuidance.RemoveAt(0);
                }

                stepNum++;
                var (winTitle, procName) = GetActiveExternalWindowDescriptor();
                var resolvedKey = AgentMemoryService.ResolveAppKey(winTitle, procName);
                if (!AgentMemoryService.IsIgnoredInternalAppKey(resolvedKey))
                {
                    bool isShell = AgentMemoryService.IsShellFallbackAppKey(resolvedKey);
                    bool currentIsShell = AgentMemoryService.IsShellFallbackAppKey(activeAppKey);
                    if (!isShell || currentIsShell)
                        activeAppKey = resolvedKey;

                    if (!isShell)
                    {
                        appKeyStepCounts[resolvedKey] = appKeyStepCounts.TryGetValue(resolvedKey, out int c) ? c + 1 : 1;
                    }
                }

                var memoryCtx = _memory.FormatRecallContext(activeAppKey);

                string thinkingLevel = ResolveThinkingLevel(
                    settings.PlannerThinkingProfile,
                    lastComplexity,
                    consecutiveFailures,
                    verifiedMovesCount);

                StatusUpdated?.Invoke(consecutiveFailures >= 1
                    ? $"Auto #{stepNum} · Self-correcting ({thinkingLevel})..."
                    : $"Auto #{stepNum} · Thinking ({thinkingLevel})...");

                // 1) OBSERVE (reuse screenshot immediately after pure-computation run_python step!)
                var obsForegroundHwnd = Win32Api.GetForegroundWindow();
                var obs = reusableObs ?? _screenCapture.CapturePlannerObservation(
                    activeGrid: primaryGrid,
                    watchRoi: watchRoi,
                    inspectRoi: inspectRoi);
                reusableObs = null;

                var secondaryJpeg = pendingReplayJpeg ?? obs.CroppedGridJpeg;
                var secondaryCaption = pendingReplayJpeg is not null ? pendingReplayCaption : null;
                pendingReplayJpeg = null;
                pendingReplayCaption = null;

                var planSw = Stopwatch.StartNew();
                var plan = await _planner.PlanNextStepAsync(
                    settings.EffectiveApiKey,
                    settings.PlannerModel,
                    goal,
                    $"\"{winTitle}\" (process: {procName}, appKey: {activeAppKey})",
                    memoryCtx,
                    history.TakeLast(14).ToList(),
                    activeGuidance,
                    primaryGrid,
                    obs.FullDesktopJpeg,
                    secondaryJpeg,
                    thinkingLevel,
                    ct,
                    secondaryCaption,
                    settings.PreferHumanGuiControl,
                    inspectRoi);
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
                        finalOutcome = $"Stopped after repeated planner errors: {plan.Error}";
                        SpeechUpdateRequested?.Invoke("I hit repeated planning errors and paused the task.");
                        break;
                    }
                    await Task.Delay(700, ct);
                    continue;
                }

                lastComplexity = plan.Complexity;
                CaesarLogger.Info(
                    $"Auto #{stepNum} ({planSw.ElapsedMilliseconds}ms, {thinkingLevel}, cx={plan.Complexity}): " +
                    $"status={plan.Status} actions={plan.Actions.Count} obs='{Truncate(plan.Observation, 110)}' threat='{Truncate(plan.ThreatCheck, 90)}'");
                LogMessage?.Invoke(TranscriptSource.Tool,
                    $"[AUTO #{stepNum} · {thinkingLevel} · {planSw.ElapsedMilliseconds}ms] {plan.Observation}");

                // 2) APPLY CALIBRATION / INSPECT MAGNIFIER / WATCH ROI / MID-RUN SELF-LEARNING LESSONS
                bool inspectRoiUpdated = false;
                if (plan.ClearInspectRoi)
                {
                    inspectRoi = null;
                }
                else if (plan.InspectRoi is { IsValid: true })
                {
                    inspectRoi = plan.InspectRoi.Clamp();
                    inspectRoiUpdated = true;
                    LogMessage?.Invoke(TranscriptSource.System,
                        $"[MAGNIFY ROI] ({inspectRoi.Left:0},{inspectRoi.Top:0})-({inspectRoi.Right:0},{inspectRoi.Bottom:0})");
                }

                if (plan.CalibrateGrid is not null && plan.CalibrateGrid.Bounds.IsValid)
                {
                    activeGrids[plan.CalibrateGrid.Name] = plan.CalibrateGrid;
                    primaryGrid = plan.CalibrateGrid;
                    watchRoi = plan.CalibrateGrid.Bounds;
                    _memory.SaveGridCalibration(activeAppKey, plan.CalibrateGrid);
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
                    _memory.RecordLesson(activeAppKey, plan.LessonLearned, consecutiveFailures > 0 ? "correction" : "strategy");
                    LogMessage?.Invoke(TranscriptSource.System, $"[LEARNED] {plan.LessonLearned}");
                }

                if (!string.IsNullOrWhiteSpace(plan.SpeechUpdate))
                {
                    SpeechUpdateRequested?.Invoke(plan.SpeechUpdate);
                }

                // 3) CHECK TERMINAL OR WAIT STATES
                if (plan.Status == "completed")
                {
                    finalOutcome = $"Completed: {plan.Observation}";
                    StatusUpdated?.Invoke("Auto · Completed!");
                    LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS] {finalOutcome}");
                    if (string.IsNullOrWhiteSpace(plan.SpeechUpdate))
                        SpeechUpdateRequested?.Invoke("Task completed.");
                    break;
                }

                if (plan.Status == "stuck")
                {
                    finalOutcome = $"Stuck: {plan.Observation}";
                    StatusUpdated?.Invoke("Auto · Needs your help");
                    LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS] {finalOutcome}");
                    if (string.IsNullOrWhiteSpace(plan.SpeechUpdate))
                        SpeechUpdateRequested?.Invoke($"I'm stuck: {Truncate(plan.Observation, 80)}");
                    break;
                }

                if (plan.Status == "waiting_for_change" && plan.Actions.Count == 0)
                {
                    var roiToWatch = watchRoi ?? primaryGrid?.Bounds;
                    StatusUpdated?.Invoke($"Auto #{stepNum} · Watching (0-API)...");

                    // 45s zero-API local watch cuts wasted heartbeat calls by ~75% while still waking in <250ms!
                    var (changed, diff) = await WaitForVisualChangeAsync(
                        roiToWatch,
                        baselineLuma: obs.RegionLuma,
                        changeThreshold: roiToWatch is not null ? 0.0014 : 0.0030,
                        maxWaitMs: 45000,
                        ct);

                    if (changed)
                    {
                        await Task.Delay(180, ct);
                        history.Add($"Step {stepNum}: Watched region -> CHANGE DETECTED (diff={diff:0.0000})! Opponent/screen updated.");
                    }
                    else
                    {
                        history.Add($"Step {stepNum}: Watched 45s heartbeat with no ROI change; re-checking state.");
                    }
                    continue;
                }

                // Pure-magnify fast-path: planner requested a closer look via inspect_roi before acting!
                if (inspectRoiUpdated && plan.Actions.Count == 0)
                {
                    history.Add($"Step {stepNum}: Magnified ROI ({inspectRoi!.Left:0},{inspectRoi.Top:0})-({inspectRoi.Right:0},{inspectRoi.Bottom:0}) -> native-res Image 2 attached next.");
                    continue;
                }

                // 4) PURE COMPUTATION FAST-PATH (`run_python` without UI mutation -> instant re-plan on same frame!)
                if (plan.Actions.Count > 0 && plan.Actions.All(a => a.Type == "run_python"))
                {
                    if (!settings.EnablePythonSandbox)
                    {
                        history.Add($"Step {stepNum}: run_python disabled in Settings. Choose a direct desktop action instead.");
                        reusableObs = obs;
                        continue;
                    }

                    consecutivePythonCalls++;
                    if (consecutivePythonCalls > 2)
                    {
                        history.Add($"Step {stepNum}: Python step budget reached for this turn — now execute your desktop action!");
                        reusableObs = obs;
                        continue;
                    }

                    var pyAction = plan.Actions[0];
                    StatusUpdated?.Invoke($"Auto #{stepNum} · Computing (Python)...");
                    var pyRes = await _pythonSandbox.ExecuteAsync(pyAction.Code, timeoutMs: 8000, ct: ct);
                    var pySummary = pyRes.Ok
                        ? $"PYTHON_OK ({pyRes.ElapsedMs}ms): {pyRes.Output}"
                        : $"PYTHON_ERR ({pyRes.ElapsedMs}ms): {pyRes.Error}";

                    LogMessage?.Invoke(TranscriptSource.Tool, $"[PYTHON · {pyRes.ElapsedMs}ms] {Truncate(pyRes.Ok ? pyRes.Output : (pyRes.Error ?? "err"), 160)}");
                    history.Add($"Step {stepNum} ({pyAction.Label}): {pySummary}");
                    reusableObs = obs; // Reuse exact same frame so decision happens immediately!
                    continue;
                }

                // 4b) SYSTEM-0 REAL-TIME LOCAL REFLEX ENGINE (`run_realtime_reflex`, 30-60 FPS zero-cloud loop!)
                int reflexIdx = plan.Actions.FindIndex(a => a.Type == "run_realtime_reflex");
                if (reflexIdx >= 0)
                {
                    if (!settings.EnablePythonSandbox)
                    {
                        history.Add($"Step {stepNum}: run_realtime_reflex disabled because Python Sandbox is off in Settings.");
                        continue;
                    }

                    var modeReflex = ModeProvider?.Invoke() ?? AgentMode.Drive;
                    if (modeReflex is AgentMode.Guide or AgentMode.DryRun)
                    {
                        history.Add($"Step {stepNum}: Skipped reflex '{plan.Actions[reflexIdx].Name}' in {modeReflex} mode.");
                        await Task.Delay(1000, ct);
                        continue;
                    }

                    // CRITICAL: Execute any setup actions BEFORE the reflex loop (e.g. clicking PRESS TO PLAY,
                    // dismissing a tutorial prompt like Press Arrow Key Down, or clicking Play Again)!
                    string preExecNote = string.Empty;
                    if (reflexIdx > 0)
                    {
                        var setupActions = plan.Actions.Take(reflexIdx).ToList();
                        var (setupSummary, _, _) = await ExecutePlannedActionsAsync(
                            setupActions, activeGrids, settings, stepNum, ct);
                        preExecNote = $"Setup=[{setupSummary}] -> ";
                        CaesarLogger.Info($"Auto #{stepNum} pre-reflex setup: {setupSummary}");
                    }

                    var reflexAction = plan.Actions[reflexIdx];
                    consecutivePythonCalls = 0;
                    var rName = string.IsNullOrWhiteSpace(reflexAction.Name) ? "reflex_v1" : reflexAction.Name;
                    StatusUpdated?.Invoke($"Auto #{stepNum} · Reflex ({rName})...");
                    LogMessage?.Invoke(TranscriptSource.Tool,
                        $"[REFLEX START · {rName} · {reflexAction.DurationSec}s] {preExecNote}{reflexAction.Label}");

                    ReflexRunResult reflexRes;
                    try
                    {
                        _safetyHooks.SetAgentDrivingState(true);
                        reflexRes = await _reflexEngine.RunAsync(
                            rName,
                            reflexAction.Code,
                            reflexAction.DurationSec,
                            isPausedByHuman: IsPausedByHumanProvider,
                            onLiveStatus: status => StatusUpdated?.Invoke($"Auto #{stepNum} · {status}"),
                            ct: ct);
                    }
                    finally
                    {
                        _safetyHooks.SetAgentDrivingState(false);
                    }

                    var tailStr = reflexRes.TelemetryTail.Count > 0
                        ? string.Join(" | ", reflexRes.TelemetryTail.TakeLast(6))
                        : "(no telemetry)";

                    if (reflexRes.Ok)
                    {
                        consecutiveFailures = 0;
                        // Escalate Coach's next post-reflex review to MEDIUM thinking so Coach actually
                        // inspects telemetry & upgrades obstacle handling instead of blindly re-running an old script!
                        lastComplexity = "high";

                        if (reflexRes.ActionCount > 0)
                        {
                            verifiedMovesCount++;
                            _memory.RecordActionOutcome(activeAppKey, verifiedChanged: true);
                        }

                        if (reflexRes.ElapsedMs >= 4500 && reflexRes.ActionCount > 0)
                        {
                            _memory.SaveReflexScript(
                                activeAppKey,
                                rName,
                                reflexAction.Code,
                                $"{reflexAction.Label} ({reflexRes.AvgFps:0} FPS, {reflexRes.ActionCount} acts, reason={reflexRes.StopReason})",
                                reflexRes.AvgFps);
                        }

                        LogMessage?.Invoke(TranscriptSource.System,
                            $"[REFLEX DONE · {rName}] {reflexRes.ElapsedMs}ms · {reflexRes.AvgFps:0} FPS · {reflexRes.ActionCount} acts · reason={reflexRes.StopReason}");
                        history.Add(
                            $"Step {stepNum} {preExecNote}REFLEX_OK '{rName}' ({reflexRes.ElapsedMs}ms, {reflexRes.AvgFps:0.0} FPS, {reflexRes.ActionCount} actions, stop={reflexRes.StopReason}): {Truncate(tailStr, 320)}");
                    }
                    else
                    {
                        consecutiveFailures++;
                        lastComplexity = "high";
                        LogMessage?.Invoke(TranscriptSource.System,
                            $"[REFLEX ERR · {rName}] reason={reflexRes.StopReason} err={Truncate(reflexRes.Error ?? "failed", 160)}");
                        history.Add(
                            $"Step {stepNum} {preExecNote}REFLEX_ERR '{rName}' ({reflexRes.ElapsedMs}ms, reason={reflexRes.StopReason}): {Truncate(reflexRes.Error ?? "failed", 220)} | telemetry: {Truncate(tailStr, 180)}");
                    }

                    // Attach the black-box Flight Recorder 2x2 replay image to Coach's very next turn!
                    if (reflexRes.FlightRecorderJpeg is { Length: > 100 })
                    {
                        pendingReplayJpeg = reflexRes.FlightRecorderJpeg;
                        pendingReplayCaption =
                            $"IMAGES ATTACHED: Image 1 = current full desktop (0..1000 orange grid). " +
                            $"Image 2 = FLIGHT RECORDER 2x2 REPLAY of the last ~6s of '{rName}' ({reflexRes.AvgFps:0} FPS, {reflexRes.ActionCount} acts, stop={reflexRes.StopReason}) with timestamps & actions. " +
                            $"Study Image 2 carefully to see WHY the run stalled/crashed (ROI placement, obstacle color vs track, timing, lane logic) and fix the root cause in your next reflex version!";
                    }

                    // Immediately capture a fresh screenshot on the next iteration so Coach can inspect outcome & tune!
                    await Task.Delay(120, ct);
                    continue;
                }

                consecutivePythonCalls = 0;

                // 5) ACT + SKYDIVE ACTION FRESHNESS CHECK + SMART CLOSED-LOOP VERIFICATION (ROI vs Full-Screen!)
                var mode = ModeProvider?.Invoke() ?? AgentMode.Drive;
                if (mode is AgentMode.Guide or AgentMode.DryRun)
                {
                    EmitPreviewForPlannedActions(plan.Actions, activeGrids);
                    history.Add($"Step {stepNum}: Previewed {plan.Actions.Count} action(s) in {mode} mode.");
                    await Task.Delay(1200, ct);
                    continue;
                }

                // Skydive freshness guard: if the user switched active external windows while the planner was thinking
                // and the plan didn't start with launch_app/focus_window, reject stale clicks cleanly and re-observe!
                if (plan.Actions.Count > 0 && plan.Actions[0].Type is not ("launch_app" or "focus_window" or "wait"))
                {
                    var nowFg = Win32Api.GetForegroundWindow();
                    if (obsForegroundHwnd != IntPtr.Zero && nowFg != IntPtr.Zero && nowFg != obsForegroundHwnd)
                    {
                        Win32Api.GetWindowThreadProcessId(nowFg, out uint nowPid);
                        if (nowPid != (uint)Environment.ProcessId)
                        {
                            var switchedTitle = Win32Api.GetWindowTitle(nowFg);
                            history.Add($"Step {stepNum}: STALE_WINDOW_CHANGED — active window switched to '{switchedTitle}' during planning; skipped stale actions and re-observing.");
                            LogMessage?.Invoke(TranscriptSource.System, $"[FRESHNESS] Active window changed to '{switchedTitle}' — re-observing.");
                            continue;
                        }
                    }
                }

                bool nonVisualPrepOnly = plan.Actions.Count > 0
                    && plan.Actions.All(a => a.Type is "move_mouse" or "hold_key" or "release_key" or "wait");

                var tightRoi = inspectRoi ?? watchRoi ?? primaryGrid?.Bounds;
                bool verifyInRoi = ShouldVerifyInsideRoi(plan.Actions, tightRoi);
                var verifyRegion = verifyInRoi ? tightRoi : null;
                var beforeLuma = _screenCapture.CaptureRegionLuma(verifyRegion);

                var (execSummary, anyMutated, execFailed) = await ExecutePlannedActionsAsync(
                    plan.Actions, activeGrids, settings, stepNum, ct);

                if (!anyMutated || nonVisualPrepOnly)
                {
                    history.Add($"Step {stepNum}: Executed [{execSummary}] (hover/key-state updated).");
                    continue;
                }

                // Slightly longer paint grace (420ms) when clicking navigation buttons outside the board ROI.
                await Task.Delay(verifyInRoi ? 260 : 420, ct);
                var afterLuma = _screenCapture.CaptureRegionLuma(verifyRegion);
                double actionDiff = ScreenCaptureService.ComputeLumaDiffRatio(beforeLuma, afterLuma, pixelDeltaThreshold: 12);
                double verifyThreshold = verifyInRoi ? 0.0010 : 0.0012;
                bool verifiedChanged = !execFailed && actionDiff >= verifyThreshold;

                if (!verifiedChanged)
                {
                    consecutiveFailures++;
                    _memory.RecordActionOutcome(activeAppKey, verifiedChanged: false);
                    StatusUpdated?.Invoke($"Auto #{stepNum} · Missed — self-correcting...");
                    var scopeLabel = verifyInRoi ? "ROI" : "full-screen";
                    var failEntry = $"Step {stepNum}: Executed [{execSummary}] -> NO_VISUAL_CHANGE ({scopeLabel} diff={actionDiff:0.0000})! " +
                                    "Action failed, clicked wrong/empty square, move was illegal, or window wasn't focused. Diagnose and correct!";
                    history.Add(failEntry);
                    LogMessage?.Invoke(TranscriptSource.System, $"[VERIFY FAIL · {scopeLabel}] {execSummary} (diff={actionDiff:0.0000})");
                    CaesarLogger.Warn($"Auto #{stepNum} verification failed ({scopeLabel}): {execSummary} diff={actionDiff:0.0000}");
                    continue;
                }

                // VERIFIED!
                bool wasCorrection = consecutiveFailures > 0;
                consecutiveFailures = 0;
                verifiedMovesCount++;
                _memory.RecordActionOutcome(activeAppKey, verifiedChanged: true, wasRetryCorrection: wasCorrection);
                StatusUpdated?.Invoke($"Auto #{stepNum} · {Truncate(execSummary, 24)} ✓");
                history.Add($"Step {stepNum} [obs: {Truncate(plan.Observation, 70)} | threat: {Truncate(plan.ThreatCheck, 70)}]: Executed [{execSummary}] -> VERIFIED (diff={actionDiff:0.0000}).");
                CaesarLogger.Info($"Auto #{stepNum} VERIFIED: {execSummary} diff={actionDiff:0.0000}");

                if (plan.WaitForChangeAfter)
                {
                    await Task.Delay(300, ct);
                    var postMoveBaseline = _screenCapture.CaptureRegionLuma(tightRoi);
                    StatusUpdated?.Invoke($"Auto #{stepNum} · Waiting for opponent...");
                    var (oppChanged, oppDiff) = await WaitForVisualChangeAsync(
                        tightRoi,
                        postMoveBaseline,
                        changeThreshold: tightRoi is not null ? 0.0014 : 0.0030,
                        maxWaitMs: 45000,
                        ct);

                    if (oppChanged)
                    {
                        await Task.Delay(180, ct);
                        history.Add($"Post-step {stepNum} watch: OPPONENT/SCREEN CHANGED (diff={oppDiff:0.0000}) — ready to act!");
                    }
                    else
                    {
                        history.Add($"Post-step {stepNum} watch: 45s heartbeat check (no ROI change yet).");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            finalOutcome = "Stopped by user";
        }
        catch (Exception ex)
        {
            finalOutcome = $"Error: {ex.Message}";
            CaesarLogger.Error("AutonomousTaskRunner crashed", ex);
            LogMessage?.Invoke(TranscriptSource.System, $"[AUTONOMOUS ERROR] {ex.Message}");
            StatusUpdated?.Invoke("Auto · Error");
        }
        finally
        {
            _input.ReleaseAllHeldKeys();
            _safetyHooks.SetAgentDrivingState(false);

            // Automatic Post-Task Self-Learning Reflection whenever a meaningful run (>= 4 steps) finishes!
            // Always attribute reflection to the dominant non-shell app key so stopping via taskbar never writes to 'explorer'.
            var reflectionAppKey = appKeyStepCounts.Count > 0
                ? appKeyStepCounts.OrderByDescending(kv => kv.Value).First().Key
                : activeAppKey;

            if (history.Count >= 4
                && !string.IsNullOrWhiteSpace(settings.EffectiveApiKey)
                && !AgentMemoryService.IsIgnoredInternalAppKey(reflectionAppKey)
                && !AgentMemoryService.IsShellFallbackAppKey(reflectionAppKey))
            {
                await RunPostTaskReflectionSafeAsync(settings, goal, reflectionAppKey, finalOutcome, history);
            }

            if (_isRunning)
            {
                _isRunning = false;
                TaskStateChanged?.Invoke(false, string.Empty);
            }
        }
    }

    private async Task RunPostTaskReflectionSafeAsync(
        AppSettings settings,
        string goal,
        string appKey,
        string finalOutcome,
        IReadOnlyList<string> history)
    {
        try
        {
            StatusUpdated?.Invoke("Auto · Reflecting & learning...");
            using var reflectCts = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            var existingMem = _memory.FormatRecallContext(appKey);
            var reflection = await _planner.ReflectOnCompletedTaskAsync(
                settings.EffectiveApiKey,
                settings.PlannerModel,
                goal,
                appKey,
                finalOutcome,
                existingMem,
                history,
                reflectCts.Token);

            if (reflection.Ok && reflection.Lessons.Count > 0)
            {
                foreach (var lesson in reflection.Lessons)
                {
                    _memory.RecordLesson(appKey, lesson, "reflection");
                    LogMessage?.Invoke(TranscriptSource.System, $"[SELF-LEARNED · {appKey}] {lesson}");
                }
                CaesarLogger.Info($"Post-task reflection saved {reflection.Lessons.Count} lesson(s) for '{appKey}': {reflection.Summary}");
            }
        }
        catch (Exception ex)
        {
            CaesarLogger.Warn($"Post-task reflection skipped: {ex.Message}");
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
                case "run_python":
                {
                    if (!settings.EnablePythonSandbox)
                    {
                        log.Add("run_python:disabled");
                        break;
                    }
                    var pyRes = await _pythonSandbox.ExecuteAsync(a.Code, timeoutMs: 6000, ct: ct);
                    log.Add($"python({pyRes.ElapsedMs}ms):{(pyRes.Ok ? Truncate(pyRes.Output, 80) : pyRes.Error)}");
                    break;
                }

                case "grid_click":
                {
                    var gridName = string.IsNullOrWhiteSpace(a.Grid) ? grids.Keys.FirstOrDefault() ?? "grid" : a.Grid;
                    if (!grids.TryGetValue(gridName, out var grid))
                        grid = grids.Values.FirstOrDefault();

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

                case "move_mouse":
                {
                    anyMutated = true;
                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.HoverNormalizedAsync(a.X, a.Y, steps: 8, ct);
                    log.Add($"hover({a.X:0},{a.Y:0})");
                    break;
                }

                case "click":
                {
                    anyMutated = true;
                    EmitClickPulse(a.X, a.Y, a.Label);
                    _safetyHooks.SetAgentDrivingState(true);
                    var res = await _input.ClickNormalizedAsync(a.X, a.Y, a.Button, a.ClickCount, OwnUiClickThroughHandler, ct, a.Modifiers);
                    var modSuffix = a.Modifiers.Count > 0 ? $"+{string.Join("+", a.Modifiers)}" : "";
                    log.Add($"click({a.X:0},{a.Y:0},{a.Button}{modSuffix}):{(res.Success ? "ok" : "blocked")}");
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
                    var res = await _input.ClickNormalizedAsync(tx, ty, a.Button, a.ClickCount, OwnUiClickThroughHandler, ct, a.Modifiers);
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
                    await _input.DragNormalizedAsync(a.StartX, a.StartY, a.EndX, a.EndY, a.Button, a.Steps, ct, a.Modifiers);
                    var modSuffix = a.Modifiers.Count > 0 ? $"+{string.Join("+", a.Modifiers)}" : "";
                    log.Add($"drag({a.StartX:0},{a.StartY:0}->{a.EndX:0},{a.EndY:0},{a.Button}{modSuffix})");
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

                case "hold_key":
                {
                    if (!string.IsNullOrWhiteSpace(a.Key))
                    {
                        anyMutated = true;
                        _safetyHooks.SetAgentDrivingState(true);
                        bool ok = await _input.HoldKeyAsync(a.Key, ct);
                        log.Add($"hold({a.Key}):{(ok ? "ok" : "bad")}");
                        if (!ok) failed = true;
                    }
                    break;
                }

                case "release_key":
                {
                    anyMutated = true;
                    _safetyHooks.SetAgentDrivingState(true);
                    if (string.IsNullOrWhiteSpace(a.Key))
                    {
                        int n = _input.ReleaseAllHeldKeys();
                        log.Add($"release_all({n})");
                    }
                    else
                    {
                        bool ok = await _input.ReleaseKeyAsync(a.Key, ct);
                        log.Add($"release({a.Key}):{(ok ? "ok" : "bad")}");
                    }
                    break;
                }

                case "scroll":
                {
                    anyMutated = true;
                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.ScrollNormalizedAsync(a.X > 0 ? a.X : 500, a.Y > 0 ? a.Y : 500, a.DeltaX, a.DeltaY, ct, a.Modifiers);
                    var modSuffix = a.Modifiers.Count > 0 ? $"+{string.Join("+", a.Modifiers)}" : "";
                    log.Add($"scroll({a.DeltaX},{a.DeltaY}{modSuffix})");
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
                    var (mismatched, focusedBridge, pidNote) =
                        BlenderBridgeClient.EnsureConnectedBlenderFocused(resp.BlenderPid);
                    if (focusedBridge)
                        await Task.Delay(180, ct);

                    if (resp.Ok)
                    {
                        var outPart = string.IsNullOrWhiteSpace(resp.Output) ? "" : $" | out={Truncate(resp.Output.Replace('\n', ' '), 140)}";
                        var scenePart = string.IsNullOrWhiteSpace(resp.SceneSummary) ? "" : $" | scene={Truncate(resp.SceneSummary, 220)}";
                        var pidPart = string.IsNullOrWhiteSpace(pidNote) ? "" : $" | {pidNote}";
                        log.Add($"blender({a.Label}):OK{outPart}{scenePart}{pidPart}");
                    }
                    else
                    {
                        var errPart = Truncate((resp.Error ?? "unknown error").Replace('\n', ' '), 240);
                        var scenePart = string.IsNullOrWhiteSpace(resp.SceneSummary) ? "" : $" | scene={Truncate(resp.SceneSummary, 160)}";
                        log.Add($"blender({a.Label}):ERR={errPart}{scenePart}");
                        failed = true;
                    }
                    if (mismatched && !focusedBridge)
                        failed = true;
                    break;
                }

                case "wait":
                {
                    await Task.Delay(a.Milliseconds, ct);
                    log.Add($"wait({a.Milliseconds}ms)");
                    break;
                }
            }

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

    /// <summary>
    /// Returns the active external window (ignoring Caesar's own floating bar so clicking
    /// our own toolbar never pollutes episodic memory with a bogus 'caesar' app profile!).
    /// </summary>
    private (string Title, string ProcessName) GetActiveExternalWindowDescriptor()
    {
        var fg = Win32Api.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            Win32Api.GetWindowThreadProcessId(fg, out uint pid);
            if (pid != (uint)Environment.ProcessId)
            {
                var title = Win32Api.GetWindowTitle(fg);
                var proc = Win32Api.GetProcessNameSafe(pid);
                if (!AgentMemoryService.IsIgnoredInternalAppKey(proc))
                {
                    _lastExternalTitle = string.IsNullOrWhiteSpace(title) ? proc : title;
                    _lastExternalProc = string.IsNullOrWhiteSpace(proc) ? "desktop" : proc;
                }
            }
        }
        return (_lastExternalTitle, _lastExternalProc);
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";

    public async ValueTask DisposeAsync()
    {
        await StopAsync("Disposing autonomous runner.");
    }
}
