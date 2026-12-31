using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Caesar.App.Audio;
using Caesar.App.Gemini;
using Caesar.App.Models;
using Caesar.App.Native;

namespace Caesar.App.Agent;

public enum SessionState
{
    Disconnected,
    Connecting,
    Live,
    PausedByHuman,
    Error
}

/// <summary>
/// Central conductor uniting Gemini Live WebSocket, WASAPI audio, change-gated screen streaming,
/// precision vision grounding, Windows UI Automation, SendInput, SafetyGate, Click-Through Overlay,
/// and the optional Blender Live Bridge.
/// </summary>
public sealed class DesktopAgentOrchestrator : IAsyncDisposable
{
    private readonly ScreenCaptureService _screenCapture = new();
    private readonly InputController _input = new();
    private readonly SafetyHookService _safetyHooks = new();
    private readonly UiAutomationService _uia = new();
    private readonly AppLauncherService _launcher = new();
    private readonly AudioEngine _audio = new();
    private readonly GeminiLiveClient _live = new();
    private readonly GeminiVisionGrounder _visionGrounder = new();
    private readonly AutonomousPlannerClient _planner = new();
    private readonly SafetyGate _safetyGate = new();
    private readonly BlenderBridgeClient _blenderBridge = new();
    private readonly AgentMemoryService _memory = new();
    private readonly AutonomousTaskRunner _autonomousRunner;

    private CancellationTokenSource? _sessionCts;
    private Task? _screenLoopTask;
    private Task? _keepaliveTask;
    private readonly SemaphoreSlim _toolExecLock = new(1, 1);

    private volatile AgentMode _mode;
    private volatile SessionState _state = SessionState.Disconnected;
    private volatile bool _isScreenSharing = true;
    private volatile bool _voiceOutputEnabled;
    private readonly StringBuilder _pendingModelCaption = new();
    private bool _isNewModelCaptionTurn = true;
    private DateTime _lastOutgoingActivityUtc = DateTime.UtcNow;
    private DateTime _burstVisionUntilUtc = DateTime.MinValue;

    private static readonly HashSet<string> ReadOnlyToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_windows",
        "inspect_ui_tree",
        "locate_target_precise",
        "point_to_element",
        "draw_annotation",
        "clear_annotations",
        "draw_hint",
        "start_autonomous_task",
        "steer_autonomous_task",
        "stop_autonomous_task",
        "remember_lesson"
    };

    public AppSettings Settings { get; private set; }
    public AgentMemoryService Memory => _memory;
    public bool IsAutonomousTaskRunning => _autonomousRunner.IsRunning;
    public SessionState State => _state;
    public AgentMode Mode => _mode;
    public bool IsMicMuted => _audio.IsMicMuted;
    public bool IsScreenSharing => _isScreenSharing;
    public bool VoiceOutputEnabled => _voiceOutputEnabled;

    /// <summary>UI hook to prompt the user when SafetyGate requires confirmation.</summary>
    public Func<string, string, bool, Task<bool>>? ConfirmationHandler { get; set; }

    /// <summary>UI hook to momentarily make Caesar's own floating bar click-through if a target click overlaps it.</summary>
    public Func<bool, Task>? OwnUiClickThroughHandler { get; set; }

    public event Action<SessionState, string>? StateChanged;
    public event Action<bool, string>? AutonomousTaskStateChanged;
    public event Action<string>? ActionStatusChanged;
    public event Action? QuickSummonRequested;
    public event Action<TranscriptEntry>? TranscriptAdded;
    public event Action<OverlayAnnotation>? OverlayAnnotationRequested;
    public event Action? OverlayClearRequested;
    public event Action<string, bool, string>? ModelCaptionChunkReceived;
    public event Action<string>? UserCaptionReceived;
    public event Action<string, string, string?>? DirectCaptionRequested;
    public event Action? CaptionClearRequested;
    public event Action<AppSettings>? SettingsApplied;
    public event Action<float>? MicLevelChanged;

    public DesktopAgentOrchestrator(AppSettings settings)
    {
        Settings = settings;
        _mode = settings.DefaultMode;
        _voiceOutputEnabled = settings.VoiceOutputEnabled;
        _audio.MuteWhileAiSpeaks = settings.MuteMicWhileAiSpeaks;
        _safetyHooks.PauseOnMouseMove = settings.PauseOnMouseMove;
        _safetyHooks.EmergencyStopTriggered += OnEmergencyStopTriggered;
        _safetyHooks.QuickSummonTriggered += () => QuickSummonRequested?.Invoke();

        // Warm Start Menu / UWP index and TLS HTTP/2 pool immediately so first command is instant!
        _launcher.WarmCacheInBackground();
        _visionGrounder.WarmUpInBackground();
        _planner.WarmUpInBackground();

        _autonomousRunner = new AutonomousTaskRunner(
            _screenCapture, _input, _safetyHooks, _uia, _launcher,
            _visionGrounder, _planner, _blenderBridge, _memory);
        _autonomousRunner.IsPausedByHumanProvider = () => _state == SessionState.PausedByHuman;
        _autonomousRunner.ModeProvider = () => _mode;
        _autonomousRunner.OwnUiClickThroughHandler = enable =>
            OwnUiClickThroughHandler is not null ? OwnUiClickThroughHandler(enable) : Task.CompletedTask;
        _autonomousRunner.TaskStateChanged += (running, goal) => AutonomousTaskStateChanged?.Invoke(running, goal);
        _autonomousRunner.StatusUpdated += status => ActionStatusChanged?.Invoke(status);
        _autonomousRunner.LogMessage += (src, msg) => AddTranscript(src, msg);
        _autonomousRunner.OverlayAnnotationRequested += ann => OverlayAnnotationRequested?.Invoke(ann);
        _autonomousRunner.SpeechUpdateRequested += speech =>
        {
            if (string.IsNullOrWhiteSpace(speech)) return;
            DirectCaptionRequested?.Invoke(speech, "CAESAR · AUTO", null);
            if (_live.IsConnected && _voiceOutputEnabled)
            {
                _ = _live.SendTextAsync($"[AUTONOMOUS UPDATE — speak this briefly in 1 short sentence]: {speech}");
            }
        };

        _audio.MicrophoneLevelChanged += lvl => MicLevelChanged?.Invoke(lvl);
        _audio.MicrophonePcmCaptured += OnMicPcmCaptured;

        _live.Connected += () =>
        {
            CaesarLogger.Info($"Live session connected ({Settings.LiveModel}, voiceOut={_voiceOutputEnabled}).");
            SetState(SessionState.Live, _voiceOutputEnabled ? "Live · Voice + Captions" : "Live · Captions");
        };
        _live.Disconnected += reason =>
        {
            CaesarLogger.Warn($"Live session disconnected: {reason}");
            FlushPendingModelCaptionToTranscript();
            if (_state != SessionState.Disconnected)
                SetState(SessionState.Disconnected, reason);
        };
        _live.AudioOutputReceived += pcm =>
        {
            if (_voiceOutputEnabled)
                _audio.EnqueueOutputPcm24k(pcm);
        };
        _live.ModelInterrupted += () =>
        {
            _audio.FlushPlayback();
            FlushPendingModelCaptionToTranscript();
            _isNewModelCaptionTurn = true;
            AddTranscript(TranscriptSource.System, "Interrupted — listening.");
        };
        _live.TurnCompleted += () =>
        {
            _audio.ResetTurnAudioState();
            FlushPendingModelCaptionToTranscript();
            _isNewModelCaptionTurn = true;
        };
        _live.UserTranscriptReceived += text =>
        {
            AddTranscript(TranscriptSource.User, text);
            UserCaptionReceived?.Invoke(text);
        };
        _live.ModelTranscriptReceived += text =>
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            bool isNew = _isNewModelCaptionTurn;
            _isNewModelCaptionTurn = false;
            lock (_pendingModelCaption)
            {
                if (_pendingModelCaption.Length > 0
                    && !char.IsWhiteSpace(_pendingModelCaption[^1])
                    && !char.IsWhiteSpace(text[0])
                    && _pendingModelCaption[^1] is '.' or '!' or '?' or ',' or ':' or ';')
                {
                    _pendingModelCaption.Append(' ');
                }
                _pendingModelCaption.Append(text);
            }
            string role = _mode == AgentMode.Guide ? "CAESAR · GUIDE" : "CAESAR";
            ModelCaptionChunkReceived?.Invoke(text, isNew, role);
        };
        _live.DiagnosticMessage += msg => AddTranscript(TranscriptSource.System, msg);
        _live.FunctionCallsReceived += calls => _ = HandleFunctionCallsAsync(calls);
    }

    private void FlushPendingModelCaptionToTranscript()
    {
        string merged;
        lock (_pendingModelCaption)
        {
            if (_pendingModelCaption.Length == 0) return;
            merged = _pendingModelCaption.ToString().Trim();
            _pendingModelCaption.Clear();
        }
        if (!string.IsNullOrWhiteSpace(merged))
            AddTranscript(TranscriptSource.Agent, merged);
    }

    public void StartSafetyHooks() => _safetyHooks.Start();

    public void ApplySettings(AppSettings updated)
    {
        Settings = updated;
        _voiceOutputEnabled = updated.VoiceOutputEnabled;
        if (!_voiceOutputEnabled)
            _audio.FlushPlayback();
        _audio.MuteWhileAiSpeaks = updated.MuteMicWhileAiSpeaks;
        _safetyHooks.PauseOnMouseMove = updated.PauseOnMouseMove;
        updated.Save();
        SettingsApplied?.Invoke(updated);
    }

    public void ToggleVoiceOutput() => SetVoiceOutputEnabled(!_voiceOutputEnabled);

    public void SetVoiceOutputEnabled(bool enabled)
    {
        _voiceOutputEnabled = enabled;
        Settings.VoiceOutputEnabled = enabled;
        if (!enabled)
            _audio.FlushPlayback();
        Settings.Save();
        SettingsApplied?.Invoke(Settings);
        AddTranscript(TranscriptSource.System, enabled ? "Voice output enabled (Voice + Captions)." : "Silent mode active (On-screen Captions only).");
        if (_state == SessionState.Live)
            StateChanged?.Invoke(SessionState.Live, enabled ? "Live · Voice + Captions" : "Live · Captions");
    }

    public void ClearOverlayInk()
    {
        OverlayClearRequested?.Invoke();
        CaptionClearRequested?.Invoke();
    }

    public void SetMode(AgentMode mode)
    {
        _mode = mode;
        AddTranscript(TranscriptSource.System, $"Mode switched to {mode}.");
        if (_live.IsConnected)
        {
            _ = _live.SendTextAsync($"[SYSTEM NOTE] User switched operating mode to: {mode}. Follow {mode} rules strictly.");
        }
    }

    public void ToggleMicMute()
    {
        _audio.IsMicMuted = !_audio.IsMicMuted;
        AddTranscript(TranscriptSource.System, _audio.IsMicMuted ? "Microphone muted." : "Microphone live.");
    }

    public void ToggleScreenSharing()
    {
        _isScreenSharing = !_isScreenSharing;
        AddTranscript(TranscriptSource.System, _isScreenSharing ? "Live screen vision resumed." : "Live screen vision paused.");
    }

    public async Task StartSessionAsync()
    {
        var apiKey = Settings.EffectiveApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            SetState(SessionState.Error, "Missing Gemini API key. Open Settings to add your key.");
            return;
        }

        await StopSessionAsync();

        _sessionCts = new CancellationTokenSource();
        var ct = _sessionCts.Token;

        SetState(SessionState.Connecting, $"Connecting ({Settings.LiveModel})...");
        CaesarLogger.Info($"StartSessionAsync: model={Settings.LiveModel}, voice={Settings.VoiceName}, vad={Settings.VadSpeedProfile}, vision={Settings.VisionModel}.");
        try
        {
            _screenCapture.ResetChangeGate();
            _visionGrounder.WarmUpInBackground();

            // Retry once on transient network/WebSocket hiccups before surfacing an error.
            Exception? lastConnectErr = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    await _live.ConnectAsync(
                        apiKey,
                        Settings.LiveModel,
                        Settings.VoiceName,
                        Settings.ThinkingLevel,
                        BuildSystemInstruction(_mode, _voiceOutputEnabled, Settings.PreferHumanGuiControl),
                        silenceDurationMs: Settings.EffectiveSilenceDurationMs,
                        ct: ct);
                    lastConnectErr = null;
                    break;
                }
                catch (Exception ex) when (attempt == 1 && !ct.IsCancellationRequested && IsTransientConnectError(ex))
                {
                    lastConnectErr = ex;
                    CaesarLogger.Warn($"Connect attempt 1 failed transiently ({ex.Message}); retrying in 350ms...");
                    await Task.Delay(350, ct);
                }
            }
            if (lastConnectErr is not null)
                throw lastConnectErr;

            _audio.IsMicMuted = !Settings.EnableVoiceByDefault;
            _audio.Start();

            // Immediately push an initial keyframe so Caesar sees the desktop right away.
            await PushDesktopFrameAsync(forceKeyframe: true, ct);

            _screenLoopTask = Task.Run(() => ScreenCaptureLoopAsync(ct), ct);
            _keepaliveTask = Task.Run(() => KeepaliveLoopAsync(ct), ct);
            AddTranscript(TranscriptSource.System, $"Caesar live ({Settings.LiveModel} | {Settings.VadSpeedProfile} VAD | {Settings.VisionModel}). Ctrl+Shift+Space summons, double-Esc pauses.");
        }
        catch (Exception ex)
        {
            var friendly = FormatFriendlyConnectError(ex);
            CaesarLogger.Error("StartSessionAsync failed", ex);
            SetState(SessionState.Error, friendly);
            AddTranscript(TranscriptSource.System, $"Connection error: {friendly}");
            await StopSessionAsync(preserveErrorState: true);
        }
    }

    public async Task StopAutonomousTaskAsync() => await _autonomousRunner.StopAsync("Stopped by user.");

    public async Task StopSessionAsync(bool preserveErrorState = false)
    {
        await _autonomousRunner.StopAsync("Session stopped.");
        _input.ReleaseAllHeldKeys();
        _safetyHooks.SetAgentDrivingState(false);

        var cts = _sessionCts;
        _sessionCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        _audio.Stop();
        await _live.DisconnectAsync();

        if (_screenLoopTask is not null)
        {
            try { await _screenLoopTask; } catch { }
            _screenLoopTask = null;
        }
        if (_keepaliveTask is not null)
        {
            try { await _keepaliveTask; } catch { }
            _keepaliveTask = null;
        }

        OverlayClearRequested?.Invoke();
        CaptionClearRequested?.Invoke();
        FlushPendingModelCaptionToTranscript();
        _isNewModelCaptionTurn = true;
        if (!preserveErrorState)
            SetState(SessionState.Disconnected, "Disconnected");
    }

    public void ResumeFromHumanPause()
    {
        if (_state == SessionState.PausedByHuman && _live.IsConnected)
        {
            SetState(SessionState.Live, $"Live ({Settings.LiveModel})");
            AddTranscript(TranscriptSource.System, "Resumed agent control.");
        }
    }

    public async Task SendTextCommandAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var trimmed = text.Trim();
        var lower = trimmed.ToLowerInvariant();

        // Caesar-style 1ms local fast-path for instant reflex commands
        if (lower is "stop" or "pause")
        {
            await _autonomousRunner.StopAsync("Paused by text command.");
            OnEmergencyStopTriggered("Paused by text command.");
            return;
        }
        if (lower == "resume" && _state == SessionState.PausedByHuman)
        {
            ResumeFromHumanPause();
            return;
        }
        if (lower is "scroll down" or "scroll up" && _mode == AgentMode.Drive)
        {
            int dy = lower == "scroll up" ? 5 : -5;
            _safetyHooks.SetAgentDrivingState(true);
            try
            {
                await _input.ScrollNormalizedAsync(500, 500, 0, dy);
                ActionStatusChanged?.Invoke(lower == "scroll up" ? "Scrolled up (instant)" : "Scrolled down (instant)");
                AddTranscript(TranscriptSource.Tool, $"[FAST] {lower}");
            }
            finally
            {
                _safetyHooks.SetAgentDrivingState(false);
            }
            TriggerVisionBurst();
            return;
        }

        if (!_live.IsConnected)
        {
            await StartSessionAsync();
            if (!_live.IsConnected) return;
        }

        if (_state == SessionState.PausedByHuman)
            ResumeFromHumanPause();

        AddTranscript(TranscriptSource.User, trimmed);
        _lastOutgoingActivityUtc = DateTime.UtcNow;
        TriggerVisionBurst();
        await PushDesktopFrameAsync(forceKeyframe: true, CancellationToken.None);
        await _live.SendTextAsync(trimmed);
    }

    private void TriggerVisionBurst(double seconds = 4.0)
    {
        _burstVisionUntilUtc = DateTime.UtcNow.AddSeconds(seconds);
    }

    private void OnMicPcmCaptured(byte[] pcm16k)
    {
        if (!_live.IsConnected || _state == SessionState.Disconnected) return;
        _lastOutgoingActivityUtc = DateTime.UtcNow;
        _ = _live.SendAudioChunkAsync(pcm16k);
    }

    private void OnEmergencyStopTriggered(string reason)
    {
        _input.ReleaseAllHeldKeys();
        _audio.FlushPlayback();
        _safetyHooks.SetAgentDrivingState(false);
        SetState(SessionState.PausedByHuman, "Paused (Human Override)");
        AddTranscript(TranscriptSource.System, reason);
        OverlayClearRequested?.Invoke();
    }

    private async Task ScreenCaptureLoopAsync(CancellationToken ct)
    {
        int idleIntervalMs = Math.Clamp((int)Math.Round(1000.0 / Math.Max(0.25, Settings.ScreenCaptureFps)), 400, 4000);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                bool inBurst = DateTime.UtcNow < _burstVisionUntilUtc;
                int delayMs = inBurst ? Math.Min(idleIntervalMs, 380) : idleIntervalMs;
                await Task.Delay(delayMs, ct);
                if (_live.IsConnected && _isScreenSharing && _state == SessionState.Live)
                {
                    await PushDesktopFrameAsync(forceKeyframe: false, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                AddTranscript(TranscriptSource.System, $"Screen capture warning: {ex.Message}");
            }
        }
    }

    private async Task KeepaliveLoopAsync(CancellationToken ct)
    {
        // Prevents BidiGenerateContent's 120s idle close when mic is muted and screen is static.
        var silenceChunk = new byte[3200]; // 100ms 16kHz mono silence
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (_live.IsConnected && (DateTime.UtcNow - _lastOutgoingActivityUtc).TotalSeconds >= 45)
                {
                    _lastOutgoingActivityUtc = DateTime.UtcNow;
                    await _live.SendAudioChunkAsync(silenceChunk, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    private async Task PushDesktopFrameAsync(bool forceKeyframe, CancellationToken ct)
    {
        var frame = _screenCapture.CaptureDesktop(
            maxWidth: Settings.MaxCaptureWidth,
            jpegQuality: Settings.JpegQuality,
            diffThreshold: Settings.ChangeDiffThreshold,
            forcedKeyframeIntervalSeconds: Settings.ForcedKeyframeIntervalSeconds,
            forceKeyframe: forceKeyframe,
            drawEdgeRuler: Settings.EnableLiveEdgeRuler);

        if (frame.IsKeyframe && _live.IsConnected)
        {
            _lastOutgoingActivityUtc = DateTime.UtcNow;
            await _live.SendVideoFrameAsync(frame.JpegBytes, ct);
        }
    }

    private async Task HandleFunctionCallsAsync(IReadOnlyList<LiveFunctionCall> calls)
    {
        await _toolExecLock.WaitAsync();
        try
        {
            var responses = new List<(string CallId, string Name, JsonObject Response)>();
            var ct = _sessionCts?.Token ?? CancellationToken.None;

            bool anyMutatedScreen = false;
            foreach (var call in calls)
            {
                if (_state == SessionState.PausedByHuman)
                {
                    responses.Add((call.Id, call.Name, new JsonObject
                    {
                        ["status"] = "paused_by_user",
                        ["message"] = "User took over control (mouse move or double-Escape). Wait for user instruction before acting again."
                    }));
                    continue;
                }

                if (!ReadOnlyToolNames.Contains(call.Name))
                    anyMutatedScreen = true;

                var result = await ExecuteSingleToolAsync(call, ct);
                responses.Add((call.Id, call.Name, result));
            }

            if (_live.IsConnected && responses.Count > 0)
            {
                // Only delay & push a fresh frame when a tool actually mutated the screen — 0ms overhead for read-only tools!
                if (anyMutatedScreen && _isScreenSharing)
                {
                    TriggerVisionBurst(4.0);
                    await Task.Delay(60, ct);
                    await PushDesktopFrameAsync(forceKeyframe: true, ct);
                }

                _lastOutgoingActivityUtc = DateTime.UtcNow;
                await _live.SendToolResponsesAsync(responses, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled during disconnect
        }
        catch (Exception ex)
        {
            AddTranscript(TranscriptSource.System, $"Tool execution error: {ex.Message}");
        }
        finally
        {
            _safetyHooks.SetAgentDrivingState(false);
            _toolExecLock.Release();
        }
    }

    private async Task<JsonObject> ExecuteSingleToolAsync(LiveFunctionCall call, CancellationToken ct)
    {
        var gate = _safetyGate.Evaluate(call.Name, call.Args, _mode, Settings);

        if (gate.Decision == GateDecision.GuideOnly)
        {
            EmitPreviewAnnotationForTool(call, "#D97706", 7);
            AddTranscript(TranscriptSource.Tool, $"[GUIDE] {call.Name}({SummarizeArgs(call.Args)})");
            return new JsonObject
            {
                ["status"] = "guide_only",
                ["message"] = "Guide mode is active. Highlighted target on user's screen instead of executing real input. Explain clearly what the user should click or type."
            };
        }

        if (gate.Decision == GateDecision.SimulateOnly)
        {
            EmitPreviewAnnotationForTool(call, "#3B82F6", 5);
            AddTranscript(TranscriptSource.Tool, $"[DRY-RUN] {call.Name}({SummarizeArgs(call.Args)})");
            return new JsonObject
            {
                ["status"] = "simulated",
                ["message"] = $"Dry-run preview shown on overlay for {call.Name}. No real input was executed."
            };
        }

        if (gate.Decision == GateDecision.RequireConfirmation)
        {
            bool approved = false;
            if (ConfirmationHandler is not null)
            {
                approved = await ConfirmationHandler(
                    $"Allow {call.Name}?",
                    $"{gate.Reason}\n\nArguments: {SummarizeArgs(call.Args)}",
                    gate.IsRisky);
            }

            if (!approved)
            {
                AddTranscript(TranscriptSource.Tool, $"[DENIED] {call.Name}");
                return new JsonObject
                {
                    ["status"] = "denied_by_user",
                    ["message"] = "User denied permission for this action."
                };
            }
        }

        AddTranscript(TranscriptSource.Tool, $"{call.Name}({SummarizeArgs(call.Args)})");
        ActionStatusChanged?.Invoke($"Running {call.Name}...");
        var toolSw = Stopwatch.StartNew();

        try
        {
            switch (call.Name)
            {
                case "launch_app":
                {
                    var app = GetStr(call.Args, "app_name");
                    var arguments = GetStr(call.Args, "arguments");
                    bool forceNew = GetBool(call.Args, "force_new_instance", false);
                    var (ok, msg) = _launcher.Launch(app, string.IsNullOrWhiteSpace(arguments) ? null : arguments, forceNew);
                    ActionStatusChanged?.Invoke(ok ? $"Opened {app} · {toolSw.ElapsedMilliseconds}ms" : $"Launch failed: {app}");
                    return new JsonObject { ["ok"] = ok, ["message"] = msg, ["elapsed_ms"] = toolSw.ElapsedMilliseconds };
                }

                case "list_windows":
                {
                    var wins = _launcher.ListOpenWindows();
                    var sb = new StringBuilder();
                    foreach (var w in wins.Take(40))
                    {
                        var tag = w.IsForeground ? "[ACTIVE]" : (w.IsMinimized ? "[MINIMIZED ON TASKBAR]" : "[VISIBLE]");
                        sb.AppendLine($"- {w.ProcessName}: \"{w.Title}\" {tag}");
                    }
                    ActionStatusChanged?.Invoke($"{wins.Count} windows · {toolSw.ElapsedMilliseconds}ms");
                    return new JsonObject { ["ok"] = true, ["count"] = wins.Count, ["windows"] = sb.ToString() };
                }

                case "focus_window":
                {
                    var target = GetStr(call.Args, "target");
                    var (ok, msg, _) = _launcher.FocusWindow(target);
                    ActionStatusChanged?.Invoke(ok ? $"Focused {target} · {toolSw.ElapsedMilliseconds}ms" : $"Not found: {target}");
                    return new JsonObject { ["ok"] = ok, ["message"] = msg, ["elapsed_ms"] = toolSw.ElapsedMilliseconds };
                }

                case "inspect_ui_tree":
                {
                    var title = GetStr(call.Args, "window_title");
                    IntPtr hwnd = IntPtr.Zero;
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        var match = AppLauncherService.FindMatchingWindow(_launcher.ListOpenWindows(), new[] { title });
                        if (match is not null) hwnd = match.Handle;
                    }
                    var report = _uia.FormatCompactReport(hwnd);
                    return new JsonObject { ["ok"] = true, ["ui_tree"] = report };
                }

                case "locate_target_precise":
                {
                    var desc = GetStr(call.Args, "description");
                    var frame = _screenCapture.CaptureOrReuseGridFrame(maxWidth: 1152, jpegQuality: 78);
                    var ground = await _visionGrounder.LocateTargetAsync(
                        Settings.EffectiveApiKey,
                        Settings.VisionModel,
                        frame.JpegBytes,
                        desc,
                        uiaContext: null,
                        ct);

                    if (ground.Found)
                    {
                        OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                        {
                            Shape = AnnotationShape.Circle,
                            X = ground.X,
                            Y = ground.Y,
                            WidthOrEndX = 28,
                            HeightOrEndY = 28,
                            Label = desc,
                            AccentHex = "#3B82F6",
                            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(3)
                        });
                    }

                    ActionStatusChanged?.Invoke(ground.Found
                        ? $"Located · {toolSw.ElapsedMilliseconds}ms"
                        : $"Not found · {toolSw.ElapsedMilliseconds}ms");

                    return new JsonObject
                    {
                        ["found"] = ground.Found,
                        ["x"] = ground.X,
                        ["y"] = ground.Y,
                        ["confidence"] = ground.Confidence,
                        ["reasoning"] = ground.Reasoning,
                        ["elapsed_ms"] = toolSw.ElapsedMilliseconds
                    };
                }

                case "click_target":
                {
                    var desc = GetStr(call.Args, "description");
                    string button = GetStr(call.Args, "button", "left");
                    int count = (int)Math.Round(GetDouble(call.Args, "click_count", 1));
                    var mods = GetStrList(call.Args, "modifiers");
                    return await ExecuteClickTargetInternalAsync(desc, button, count, mods, toolSw, ct);
                }

                case "move_mouse":
                {
                    double x = GetDouble(call.Args, "x");
                    double y = GetDouble(call.Args, "y");
                    string label = GetStr(call.Args, "label");
                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.HoverNormalizedAsync(x, y, steps: 8, ct);
                    ActionStatusChanged?.Invoke(string.IsNullOrWhiteSpace(label)
                        ? $"Hover ({x:0},{y:0})"
                        : $"Hover {TruncateShort(label, 22)}");
                    return new JsonObject { ["ok"] = true, ["message"] = $"Hovered cursor at ({x:0},{y:0})." };
                }

                case "click":
                {
                    double x = GetDouble(call.Args, "x");
                    double y = GetDouble(call.Args, "y");
                    string button = GetStr(call.Args, "button", "left");
                    int count = (int)Math.Round(GetDouble(call.Args, "click_count", 1));
                    var mods = GetStrList(call.Args, "modifiers");
                    string label = GetStr(call.Args, "label");

                    OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                    {
                        Shape = AnnotationShape.ClickPulse,
                        X = x,
                        Y = y,
                        WidthOrEndX = 26,
                        HeightOrEndY = 26,
                        Label = label,
                        AccentHex = "#D97706",
                        ExpiresAtUtc = DateTime.UtcNow.AddMilliseconds(1400)
                    });

                    _safetyHooks.SetAgentDrivingState(true);
                    var outcome = await _input.ClickNormalizedAsync(
                        x, y, button, count, OwnUiClickThroughHandler, ct, mods);

                    ActionStatusChanged?.Invoke(outcome.Success
                        ? $"Click ({x:0},{y:0}) · {toolSw.ElapsedMilliseconds}ms"
                        : "Click blocked (UIPI)");

                    return new JsonObject
                    {
                        ["ok"] = outcome.Success,
                        ["target_window"] = outcome.TargetWindowTitle,
                        ["target_process"] = outcome.TargetProcessName,
                        ["elapsed_ms"] = toolSw.ElapsedMilliseconds,
                        ["message"] = outcome.Message
                    };
                }

                case "batch_actions":
                {
                    if (call.Args["steps"] is not JsonArray steps || steps.Count == 0)
                        return new JsonObject { ["ok"] = false, ["error"] = "batch_actions requires a non-empty steps array." };

                    int executed = 0;
                    var log = new List<string>();
                    int maxSteps = Math.Min(steps.Count, 8);

                    for (int i = 0; i < maxSteps; i++)
                    {
                        if (_state == SessionState.PausedByHuman)
                        {
                            log.Add("paused_by_user");
                            break;
                        }

                        if (steps[i] is not JsonObject step) continue;
                        var action = GetStr(step, "action").ToLowerInvariant();
                        switch (action)
                        {
                            case "launch_app":
                            {
                                var target = GetStr(step, "target");
                                var (ok, msg) = _launcher.Launch(target);
                                log.Add($"{action}({target}):{(ok ? "ok" : msg)}");
                                break;
                            }
                            case "focus_window":
                            {
                                var target = GetStr(step, "target");
                                var (ok, msg, _) = _launcher.FocusWindow(target);
                                log.Add($"{action}({target}):{(ok ? "ok" : msg)}");
                                await Task.Delay(35, ct);
                                break;
                            }
                            case "move_mouse":
                            {
                                double x = GetDouble(step, "x");
                                double y = GetDouble(step, "y");
                                _safetyHooks.SetAgentDrivingState(true);
                                await _input.HoverNormalizedAsync(x, y, steps: 6, ct);
                                log.Add($"hover({x:0},{y:0}):ok");
                                break;
                            }
                            case "click":
                            {
                                double x = GetDouble(step, "x");
                                double y = GetDouble(step, "y");
                                var btn = GetStr(step, "button", "left");
                                int cnt = Math.Clamp((int)Math.Round(GetDouble(step, "click_count", 1)), 1, 3);
                                var mods = GetStrList(step, "modifiers");
                                var lbl = GetStr(step, "label");
                                OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                                {
                                    Shape = AnnotationShape.ClickPulse,
                                    X = x,
                                    Y = y,
                                    WidthOrEndX = 24,
                                    HeightOrEndY = 24,
                                    Label = lbl,
                                    AccentHex = "#D97706",
                                    ExpiresAtUtc = DateTime.UtcNow.AddMilliseconds(1200)
                                });
                                _safetyHooks.SetAgentDrivingState(true);
                                var res = await _input.ClickNormalizedAsync(x, y, btn, cnt, OwnUiClickThroughHandler, ct, mods);
                                log.Add($"click({x:0},{y:0}):{(res.Success ? "ok" : "blocked")}");
                                break;
                            }
                            case "click_target":
                            {
                                var target = GetStr(step, "target");
                                var btn = GetStr(step, "button", "left");
                                int cnt = Math.Clamp((int)Math.Round(GetDouble(step, "click_count", 1)), 1, 3);
                                var mods = GetStrList(step, "modifiers");
                                var res = await ExecuteClickTargetInternalAsync(target, btn, cnt, mods, toolSw, ct);
                                log.Add($"click_target({target}):{(res["ok"]?.GetValue<bool>() == true ? "ok" : "miss")}");
                                break;
                            }
                            case "drag":
                            {
                                double sx = GetDouble(step, "start_x");
                                double sy = GetDouble(step, "start_y");
                                double ex = GetDouble(step, "end_x");
                                double ey = GetDouble(step, "end_y");
                                var btn = GetStr(step, "button", "left");
                                var mods = GetStrList(step, "modifiers");
                                _safetyHooks.SetAgentDrivingState(true);
                                await _input.DragNormalizedAsync(sx, sy, ex, ey, btn, steps: 16, ct, mods);
                                log.Add($"drag({sx:0},{sy:0}->{ex:0},{ey:0}):ok");
                                break;
                            }
                            case "type_text":
                            {
                                var txt = GetStr(step, "text");
                                bool enter = GetBool(step, "press_enter", false);
                                _safetyHooks.SetAgentDrivingState(true);
                                await _input.TypeTextAsync(txt, enter, ct);
                                log.Add($"type({txt.Length}c,enter={enter}):ok");
                                break;
                            }
                            case "press_hotkey":
                            {
                                var keys = GetStrList(step, "keys");
                                if (keys.Count > 0)
                                {
                                    _safetyHooks.SetAgentDrivingState(true);
                                    await _input.PressHotkeyAsync(keys, ct);
                                    log.Add($"hotkey({string.Join("+", keys)}):ok");
                                }
                                break;
                            }
                            case "hold_key":
                            {
                                var k = GetStr(step, "key");
                                if (!string.IsNullOrWhiteSpace(k))
                                {
                                    _safetyHooks.SetAgentDrivingState(true);
                                    bool ok = await _input.HoldKeyAsync(k, ct);
                                    log.Add($"hold({k}):{(ok ? "ok" : "bad")}");
                                }
                                break;
                            }
                            case "release_key":
                            {
                                var k = GetStr(step, "key");
                                _safetyHooks.SetAgentDrivingState(true);
                                if (string.IsNullOrWhiteSpace(k))
                                {
                                    int n = _input.ReleaseAllHeldKeys();
                                    log.Add($"release_all({n})");
                                }
                                else
                                {
                                    bool ok = await _input.ReleaseKeyAsync(k, ct);
                                    log.Add($"release({k}):{(ok ? "ok" : "bad")}");
                                }
                                break;
                            }
                            case "scroll":
                            {
                                double x = GetDouble(step, "x", 500);
                                double y = GetDouble(step, "y", 500);
                                int dy = (int)Math.Round(GetDouble(step, "delta_y", -3));
                                var mods = GetStrList(step, "modifiers");
                                _safetyHooks.SetAgentDrivingState(true);
                                await _input.ScrollNormalizedAsync(x, y, 0, dy, ct, mods);
                                log.Add($"scroll({dy}):ok");
                                break;
                            }
                            case "wait":
                            {
                                int ms = Math.Clamp((int)Math.Round(GetDouble(step, "milliseconds", 300)), 50, 3000);
                                await Task.Delay(ms, ct);
                                log.Add($"wait({ms}ms)");
                                break;
                            }
                        }

                        executed++;
                        if (i + 1 < maxSteps)
                            await Task.Delay(25, ct);
                    }

                    ActionStatusChanged?.Invoke($"Batch {executed} steps · {toolSw.ElapsedMilliseconds}ms");
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["executed_steps"] = executed,
                        ["elapsed_ms"] = toolSw.ElapsedMilliseconds,
                        ["summary"] = string.Join(" -> ", log)
                    };
                }

                case "drag":
                {
                    double sx = GetDouble(call.Args, "start_x");
                    double sy = GetDouble(call.Args, "start_y");
                    double ex = GetDouble(call.Args, "end_x");
                    double ey = GetDouble(call.Args, "end_y");
                    string button = GetStr(call.Args, "button", "left");
                    var mods = GetStrList(call.Args, "modifiers");
                    int steps = Math.Clamp((int)Math.Round(GetDouble(call.Args, "steps", 16)), 4, 60);
                    string label = GetStr(call.Args, "label");

                    OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                    {
                        Shape = AnnotationShape.Arrow,
                        X = sx,
                        Y = sy,
                        WidthOrEndX = ex,
                        HeightOrEndY = ey,
                        Label = label,
                        AccentHex = "#D97706",
                        ExpiresAtUtc = DateTime.UtcNow.AddSeconds(2)
                    });

                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.DragNormalizedAsync(sx, sy, ex, ey, button, steps, ct, mods);
                    var modSuffix = mods.Count > 0 ? $" +{string.Join("+", mods)}" : "";
                    return new JsonObject { ["ok"] = true, ["message"] = $"Dragged ({sx:0},{sy:0}) -> ({ex:0},{ey:0}) [{button}{modSuffix}]." };
                }

                case "scroll":
                {
                    double x = GetDouble(call.Args, "x", 500);
                    double y = GetDouble(call.Args, "y", 500);
                    int dy = (int)Math.Round(GetDouble(call.Args, "delta_y", -3));
                    int dx = (int)Math.Round(GetDouble(call.Args, "delta_x", 0));
                    var mods = GetStrList(call.Args, "modifiers");

                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.ScrollNormalizedAsync(x, y, dx, dy, ct, mods);
                    var modSuffix = mods.Count > 0 ? $" +{string.Join("+", mods)}" : "";
                    return new JsonObject { ["ok"] = true, ["message"] = $"Scrolled ({dx},{dy}){modSuffix} at ({x:0},{y:0})." };
                }

                case "type_text":
                {
                    var text = GetStr(call.Args, "text");
                    bool pressEnter = GetBool(call.Args, "press_enter", false);
                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.TypeTextAsync(text, pressEnter, ct);
                    return new JsonObject { ["ok"] = true, ["message"] = $"Typed {text.Length} chars (enter={pressEnter})." };
                }

                case "press_hotkey":
                {
                    var keys = GetStrList(call.Args, "keys");
                    _safetyHooks.SetAgentDrivingState(true);
                    await _input.PressHotkeyAsync(keys, ct);
                    return new JsonObject { ["ok"] = true, ["message"] = $"Pressed hotkey: {string.Join("+", keys)}." };
                }

                case "hold_key":
                {
                    var key = GetStr(call.Args, "key");
                    _safetyHooks.SetAgentDrivingState(true);
                    bool ok = await _input.HoldKeyAsync(key, ct);
                    return new JsonObject
                    {
                        ["ok"] = ok,
                        ["message"] = ok ? $"Holding key '{key}' down." : $"Unsupported key: '{key}'."
                    };
                }

                case "release_key":
                {
                    var key = GetStr(call.Args, "key");
                    _safetyHooks.SetAgentDrivingState(true);
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        int n = _input.ReleaseAllHeldKeys();
                        return new JsonObject { ["ok"] = true, ["message"] = $"Released all held keys ({n})." };
                    }
                    bool ok = await _input.ReleaseKeyAsync(key, ct);
                    return new JsonObject
                    {
                        ["ok"] = ok,
                        ["message"] = ok ? $"Released key '{key}'." : $"Unsupported key: '{key}'."
                    };
                }

                case "point_to_element":
                {
                    var targetDesc = GetStr(call.Args, "target");
                    var label = GetStr(call.Args, "label");
                    var style = GetStr(call.Args, "style", "arrow").ToLowerInvariant();
                    int? stepNum = call.Args["step_number"] is not null
                        ? Math.Clamp((int)Math.Round(GetDouble(call.Args, "step_number", 1)), 1, 99)
                        : null;
                    double dur = Math.Clamp(GetDouble(call.Args, "duration_seconds", 10), 2, 45);

                    ActionStatusChanged?.Invoke($"Pointing to \"{TruncateShort(targetDesc, 22)}\"...");
                    double tx, ty;
                    string method;
                    string resolvedName = targetDesc;

                    var (uiaHit, compactUia) = _uia.FindBestElementAndContext(IntPtr.Zero, targetDesc, timeoutMs: 55);
                    if (uiaHit is not null)
                    {
                        tx = uiaHit.CenterNormX;
                        ty = uiaHit.CenterNormY;
                        method = "uia";
                        if (!string.IsNullOrWhiteSpace(uiaHit.Name))
                            resolvedName = uiaHit.Name;
                    }
                    else
                    {
                        var frame = _screenCapture.CaptureOrReuseGridFrame(maxWidth: 1152, jpegQuality: 78);
                        var ground = await _visionGrounder.LocateTargetAsync(
                            Settings.EffectiveApiKey,
                            Settings.VisionModel,
                            frame.JpegBytes,
                            targetDesc,
                            string.IsNullOrWhiteSpace(compactUia) ? null : compactUia,
                            ct);
                        if (!ground.Found)
                        {
                            ActionStatusChanged?.Invoke($"Could not spot \"{TruncateShort(targetDesc, 18)}\"");
                            return new JsonObject
                            {
                                ["ok"] = false,
                                ["found"] = false,
                                ["elapsed_ms"] = toolSw.ElapsedMilliseconds,
                                ["message"] = $"Could not locate '{targetDesc}' on screen: {ground.Reasoning}"
                            };
                        }
                        tx = ground.X;
                        ty = ground.Y;
                        method = "vision";
                    }

                    var finalLabel = string.IsNullOrWhiteSpace(label) ? TruncateShort(resolvedName, 36) : label;
                    var accent = Settings.OverlayAccentHex;
                    var expires = DateTime.UtcNow.AddSeconds(dur);
                    var (tailX, tailY) = OverlayGeometry.ComputePointerTail(tx, ty);

                    if (style == "box")
                    {
                        OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                        {
                            Shape = AnnotationShape.Box,
                            X = tx,
                            Y = ty,
                            WidthOrEndX = 76,
                            HeightOrEndY = 44,
                            StepNumber = stepNum,
                            Label = finalLabel,
                            AccentHex = accent,
                            ExpiresAtUtc = expires
                        });
                    }
                    else if (style == "circle")
                    {
                        OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                        {
                            Shape = AnnotationShape.Circle,
                            X = tx,
                            Y = ty,
                            WidthOrEndX = 48,
                            HeightOrEndY = 48,
                            StepNumber = stepNum,
                            Label = finalLabel,
                            AccentHex = accent,
                            ExpiresAtUtc = expires
                        });
                    }
                    else if (style == "platter")
                    {
                        OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                        {
                            Shape = AnnotationShape.Platter,
                            X = tailX,
                            Y = tailY,
                            WidthOrEndX = tx,
                            HeightOrEndY = ty,
                            Title = TruncateShort(resolvedName, 32),
                            Label = finalLabel,
                            AccentHex = accent,
                            ExpiresAtUtc = expires
                        });
                    }
                    else
                    {
                        OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                        {
                            Shape = AnnotationShape.Arrow,
                            X = tailX,
                            Y = tailY,
                            WidthOrEndX = tx,
                            HeightOrEndY = ty,
                            StepNumber = stepNum,
                            Label = finalLabel,
                            AccentHex = accent,
                            StrokeWidth = 3.2,
                            ExpiresAtUtc = expires
                        });
                    }

                    ActionStatusChanged?.Invoke($"Pointed ({method}) · {toolSw.ElapsedMilliseconds}ms");
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["found"] = true,
                        ["method"] = method,
                        ["x"] = tx,
                        ["y"] = ty,
                        ["style"] = style,
                        ["elapsed_ms"] = toolSw.ElapsedMilliseconds,
                        ["message"] = $"Drew {style} pointer directly to '{resolvedName}' at ({tx:0},{ty:0})."
                    };
                }

                case "draw_annotation":
                {
                    var shapeStr = GetStr(call.Args, "shape", "arrow").ToLowerInvariant();
                    var (shape, isMarker) = ParseAnnotationShape(shapeStr);
                    double x = GetDouble(call.Args, "x");
                    double y = GetDouble(call.Args, "y");
                    double endX = GetDouble(call.Args, "end_x", GetDouble(call.Args, "width_or_end_x", 48));
                    double endY = GetDouble(call.Args, "end_y", GetDouble(call.Args, "height_or_end_y", 48));
                    string title = GetStr(call.Args, "title");
                    string label = GetStr(call.Args, "label");
                    int? stepNum = call.Args["step_number"] is not null
                        ? Math.Clamp((int)Math.Round(GetDouble(call.Args, "step_number", 1)), 1, 99)
                        : null;
                    bool straight = GetBool(call.Args, "straight", false);
                    bool keep = GetBool(call.Args, "keep", false);
                    double dur = Math.Clamp(GetDouble(call.Args, "duration_seconds", 9), 1, 45);
                    string accent = ResolveOverlayColorHex(GetStr(call.Args, "color"), Settings.OverlayAccentHex);

                    List<NormalizedPoint>? pts = null;
                    if (call.Args["points"] is JsonArray ptsArr && ptsArr.Count >= 2)
                    {
                        pts = new List<NormalizedPoint>(ptsArr.Count);
                        foreach (var item in ptsArr)
                        {
                            if (item is JsonArray pair && pair.Count >= 2)
                            {
                                double px = pair[0]?.GetValue<double>() ?? 0;
                                double py = pair[1]?.GetValue<double>() ?? 0;
                                pts.Add(new NormalizedPoint(px, py));
                            }
                        }
                    }

                    if (shape == AnnotationShape.Arrow && double.Hypot(endX - x, endY - y) < 12)
                    {
                        var (tailX, tailY) = OverlayGeometry.ComputePointerTail(x, y);
                        endX = x;
                        endY = y;
                        x = tailX;
                        y = tailY;
                    }

                    OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                    {
                        Shape = shape,
                        X = x,
                        Y = y,
                        WidthOrEndX = endX,
                        HeightOrEndY = endY,
                        Points = pts,
                        Title = title,
                        Label = label,
                        StepNumber = stepNum,
                        StraightArrow = straight,
                        IsMarker = isMarker,
                        KeepPersistent = keep,
                        AccentHex = accent,
                        ExpiresAtUtc = DateTime.UtcNow.AddSeconds(dur)
                    });
                    return new JsonObject { ["ok"] = true, ["message"] = $"Drew {shape} annotation on screen." };
                }

                case "clear_annotations":
                {
                    OverlayClearRequested?.Invoke();
                    return new JsonObject { ["ok"] = true, ["message"] = "Cleared all on-screen annotations." };
                }

                case "draw_hint":
                {
                    var shapeStr = GetStr(call.Args, "shape", "circle").ToLowerInvariant();
                    var (shape, isMarker) = ParseAnnotationShape(shapeStr);
                    double x = GetDouble(call.Args, "x");
                    double y = GetDouble(call.Args, "y");
                    double w = GetDouble(call.Args, "width_or_end_x", 44);
                    double h = GetDouble(call.Args, "height_or_end_y", 44);
                    string label = GetStr(call.Args, "label");
                    double dur = Math.Clamp(GetDouble(call.Args, "duration_seconds", 8), 1, 45);

                    OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
                    {
                        Shape = shape,
                        X = x,
                        Y = y,
                        WidthOrEndX = w,
                        HeightOrEndY = h,
                        Label = label,
                        IsMarker = isMarker,
                        AccentHex = Settings.OverlayAccentHex,
                        ExpiresAtUtc = DateTime.UtcNow.AddSeconds(dur)
                    });
                    return new JsonObject { ["ok"] = true, ["message"] = $"Displayed {shape} hint at ({x:0},{y:0})." };
                }

                case "wait_and_observe":
                {
                    int ms = Math.Clamp((int)Math.Round(GetDouble(call.Args, "milliseconds", 1000)), 200, 5000);
                    await Task.Delay(ms, ct);
                    var fg = Win32Api.GetForegroundWindow();
                    var title = fg != IntPtr.Zero ? Win32Api.GetWindowTitle(fg) : "(none)";
                    return new JsonObject { ["ok"] = true, ["active_window"] = title, ["waited_ms"] = ms };
                }

                case "run_shell":
                {
                    var cmd = GetStr(call.Args, "command");
                    var workingDir = GetStr(call.Args, "working_dir");
                    var (ok, output) = await RunPowerShellAsync(cmd, workingDir, ct);
                    return new JsonObject { ["ok"] = ok, ["output"] = output };
                }

                case "blender_run_python":
                {
                    var code = GetStr(call.Args, "code");
                    var resp = await _blenderBridge.ExecutePythonAsync(
                        Settings.BlenderBridgeHost,
                        Settings.BlenderBridgePort,
                        code,
                        ct);
                    var (mismatched, focusedBridge, pidNote) =
                        BlenderBridgeClient.EnsureConnectedBlenderFocused(resp.BlenderPid);
                    if (focusedBridge)
                        await Task.Delay(160, ct);

                    var result = new JsonObject
                    {
                        ["ok"] = resp.Ok,
                        ["output"] = resp.Output,
                        ["error"] = resp.Error ?? string.Empty,
                        ["scene"] = resp.SceneSummary ?? string.Empty,
                        ["blender_pid"] = resp.BlenderPid ?? 0
                    };
                    if (!string.IsNullOrWhiteSpace(pidNote))
                        result["window_note"] = pidNote;
                    if (mismatched && !focusedBridge)
                        result["warning"] = pidNote;
                    return result;
                }

                case "start_autonomous_task":
                {
                    var goal = GetStr(call.Args, "goal");
                    var appHint = GetStr(call.Args, "app_hint");
                    if (string.IsNullOrWhiteSpace(goal))
                        return new JsonObject { ["ok"] = false, ["error"] = "goal is required." };

                    await _autonomousRunner.StartAsync(goal, Settings, string.IsNullOrWhiteSpace(appHint) ? null : appHint);
                    ActionStatusChanged?.Invoke($"Auto started ({Settings.PlannerModel})");
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["planner_model"] = Settings.PlannerModel,
                        ["message"] = $"Autonomous System-2 brain ({Settings.PlannerModel}) is now actively running: '{goal}'. You can relax and let it run—only speak if the user talks to you or an [AUTONOMOUS UPDATE] arrives."
                    };
                }

                case "steer_autonomous_task":
                {
                    var guidance = GetStr(call.Args, "guidance");
                    if (!_autonomousRunner.IsRunning)
                        return new JsonObject { ["ok"] = false, ["message"] = "No autonomous task is currently running. Call start_autonomous_task first." };

                    _autonomousRunner.InjectGuidance(guidance);
                    return new JsonObject { ["ok"] = true, ["message"] = $"Injected guidance into running task: '{guidance}'." };
                }

                case "stop_autonomous_task":
                {
                    await _autonomousRunner.StopAsync("Stopped by voice command.");
                    ActionStatusChanged?.Invoke("Autonomous task stopped");
                    return new JsonObject { ["ok"] = true, ["message"] = "Autonomous task stopped cleanly." };
                }

                case "remember_lesson":
                {
                    var topic = GetStr(call.Args, "app_or_topic", "desktop");
                    var lesson = GetStr(call.Args, "lesson");
                    if (string.IsNullOrWhiteSpace(lesson))
                        return new JsonObject { ["ok"] = false, ["error"] = "lesson is required." };

                    _memory.RecordLesson(topic, lesson, "user");
                    AddTranscript(TranscriptSource.System, $"[MEMORY SAVED · {topic}] {lesson}");
                    return new JsonObject { ["ok"] = true, ["message"] = $"Saved permanent lesson for '{topic}'." };
                }

                default:
                    return new JsonObject { ["ok"] = false, ["error"] = $"Unknown tool: {call.Name}" };
            }
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
    }

    private void EmitPreviewAnnotationForTool(LiveFunctionCall call, string accentHex, double seconds)
    {
        var accent = string.IsNullOrWhiteSpace(accentHex) ? Settings.OverlayAccentHex : accentHex;
        if (call.Name is "click" or "scroll")
        {
            double tx = GetDouble(call.Args, "x", 500);
            double ty = GetDouble(call.Args, "y", 500);
            var (tailX, tailY) = OverlayGeometry.ComputePointerTail(tx, ty);
            OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
            {
                Shape = AnnotationShape.Arrow,
                X = tailX,
                Y = tailY,
                WidthOrEndX = tx,
                HeightOrEndY = ty,
                Label = GetStr(call.Args, "label", call.Name),
                AccentHex = accent,
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(seconds)
            });
        }
        else if (call.Name == "drag")
        {
            OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
            {
                Shape = AnnotationShape.Arrow,
                X = GetDouble(call.Args, "start_x"),
                Y = GetDouble(call.Args, "start_y"),
                WidthOrEndX = GetDouble(call.Args, "end_x"),
                HeightOrEndY = GetDouble(call.Args, "end_y"),
                Label = GetStr(call.Args, "label", "Drag"),
                AccentHex = accent,
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(seconds)
            });
        }
    }

    private static async Task<(bool Ok, string Output)> RunPowerShellAsync(string command, string? workingDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -Command \"{command.Replace("\"", "\\\"")}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (!string.IsNullOrWhiteSpace(workingDir) && System.IO.Directory.Exists(workingDir))
            psi.WorkingDirectory = workingDir;

        using var proc = Process.Start(psi);
        if (proc is null)
            return (false, "Failed to start PowerShell process.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        await proc.WaitForExitAsync(timeoutCts.Token);

        var combined = (await stdoutTask + "\n" + await stderrTask).Trim();
        if (combined.Length > 3500)
            combined = combined[..3500] + "\n...[truncated]";

        return (proc.ExitCode == 0, combined);
    }

    private async Task<JsonObject> ExecuteClickTargetInternalAsync(
        string desc,
        string button,
        int count,
        IReadOnlyList<string>? modifiers,
        Stopwatch toolSw,
        CancellationToken ct)
    {
        double targetX;
        double targetY;
        string method;
        string matchedLabel = desc;

        // Single-pass UIA lookup capped strictly at 55ms — NEVER double-walks Chromium!
        var (uiaHit, compactUia) = _uia.FindBestElementAndContext(IntPtr.Zero, desc, timeoutMs: 55);
        if (uiaHit is not null)
        {
            targetX = uiaHit.CenterNormX;
            targetY = uiaHit.CenterNormY;
            method = "uia";
            matchedLabel = string.IsNullOrWhiteSpace(uiaHit.Name) ? desc : uiaHit.Name;
        }
        else
        {
            ActionStatusChanged?.Invoke($"Aiming \"{TruncateShort(desc, 18)}\"...");
            var frame = _screenCapture.CaptureOrReuseGridFrame(maxWidth: 1024, jpegQuality: 72);
            var ground = await _visionGrounder.LocateTargetAsync(
                Settings.EffectiveApiKey,
                Settings.VisionModel,
                frame.JpegBytes,
                desc,
                string.IsNullOrWhiteSpace(compactUia) ? null : compactUia,
                ct);

            if (!ground.Found)
            {
                ActionStatusChanged?.Invoke($"Missed \"{TruncateShort(desc, 16)}\" · {toolSw.ElapsedMilliseconds}ms");
                return new JsonObject
                {
                    ["ok"] = false,
                    ["found"] = false,
                    ["elapsed_ms"] = toolSw.ElapsedMilliseconds,
                    ["message"] = $"Could not locate '{desc}': {ground.Reasoning}"
                };
            }

            targetX = ground.X;
            targetY = ground.Y;
            method = "vision";
        }

        OverlayAnnotationRequested?.Invoke(new OverlayAnnotation
        {
            Shape = AnnotationShape.ClickPulse,
            X = targetX,
            Y = targetY,
            WidthOrEndX = 28,
            HeightOrEndY = 28,
            Label = TruncateShort(matchedLabel, 32),
            AccentHex = "#D97706",
            ExpiresAtUtc = DateTime.UtcNow.AddMilliseconds(1400)
        });

        _safetyHooks.SetAgentDrivingState(true);
        var outcome = await _input.ClickNormalizedAsync(
            targetX, targetY, button, count, OwnUiClickThroughHandler, ct, modifiers);

        ActionStatusChanged?.Invoke(outcome.Success
            ? $"Clicked ({method}) · {toolSw.ElapsedMilliseconds}ms"
            : "Click blocked (UIPI)");

        return new JsonObject
        {
            ["ok"] = outcome.Success,
            ["method"] = method,
            ["x"] = targetX,
            ["y"] = targetY,
            ["target_window"] = outcome.TargetWindowTitle,
            ["target_process"] = outcome.TargetProcessName,
            ["elapsed_ms"] = toolSw.ElapsedMilliseconds,
            ["message"] = outcome.Message
        };
    }

    public static (AnnotationShape Shape, bool IsMarker) ParseAnnotationShape(string shapeStr) =>
        (shapeStr ?? "circle").Trim().ToLowerInvariant() switch
        {
            "box" or "rect" or "rectangle" or "highlight" => (AnnotationShape.Box, false),
            "arrow" or "pointer" or "pointer_line" => (AnnotationShape.Arrow, false),
            "line" or "leader" => (AnnotationShape.Line, false),
            "arc" => (AnnotationShape.Arc, false),
            "polyline" or "stroke" or "pen" or "ink" => (AnnotationShape.Polyline, false),
            "marker" or "highlighter" => (AnnotationShape.Polyline, true),
            "step" or "badge" or "step_badge" => (AnnotationShape.StepBadge, false),
            "platter" or "card" or "callout" => (AnnotationShape.Platter, false),
            "label" or "text" => (AnnotationShape.Label, false),
            _ => (AnnotationShape.Circle, false)
        };

    public static string ResolveOverlayColorHex(string? colorOrHex, string fallbackHex)
    {
        if (string.IsNullOrWhiteSpace(colorOrHex))
            return string.IsNullOrWhiteSpace(fallbackHex) ? "#10B981" : fallbackHex;

        var c = colorOrHex.Trim();
        if (c.StartsWith('#') && (c.Length == 7 || c.Length == 9))
            return c;

        return c.ToLowerInvariant() switch
        {
            "emerald" or "green" or "mint" => "#10B981",
            "amber" or "orange" or "yellow" => "#D97706",
            "sky" or "blue" or "cyan" => "#38BDF8",
            "red" or "rose" or "coral" => "#F43F5E",
            "white" => "#FAFAFA",
            _ => string.IsNullOrWhiteSpace(fallbackHex) ? "#10B981" : fallbackHex
        };
    }

    public static string BuildSystemInstruction(
        AgentMode mode,
        bool voiceOutputEnabled = false,
        bool preferHumanGuiControl = true) => $"""
You are Caesar, a Skydive-grade real-time Windows desktop AI co-pilot.
You continuously see the user's live desktop screen (with coordinate ruler ticks along the top and left edges) and receive voice and typed commands.

{(voiceOutputEnabled
    ? "OUTPUT MODE: VOICE + ON-SCREEN CAPTIONS. Keep spoken replies ultra-crisp (1 short sentence max)."
    : "OUTPUT MODE: SKYDIVE SILENT ON-SCREEN CAPTIONS (speaker voice is OFF). Every word you say renders directly as a sleek floating caption on the user's screen — keep responses ultra-clear, concise (1-2 short sentences), and pair them with visual screen drawings!")}

SKYDIVE VISUAL POINTING & SCREEN DRAWING (CRITICAL):
- Whenever the user asks **where** something is ("Where is that setting?", "Show me the render button", "I can't find X", "Point to Y") OR asks for a visual explanation:
  - **IMMEDIATELY call `point_to_element(target, label)`!** It precision-locates the exact button/setting and draws a crisp curved pointer arrow + target ring + callout label directly on their screen WITHOUT clicking!
  - For multi-step explanations or diagrams, use `draw_annotation` (`arrow`, `line`, `box`, `circle`, `arc`, `polyline`, `marker`, `step` badges 1/2/3, or `platter` callout cards). Call `clear_annotations()` when the user says "clear" or moves to a totally new topic.

DUAL-BRAIN ROUTING RULES (CRITICAL):
1. INSTANT 1-STEP REFLEXES (YOU HANDLE DIRECTLY):
   - Visual pointing (`point_to_element`, `draw_annotation`), opening/switching apps (`launch_app`, `focus_window`), hovering (`move_mouse`), clicking (`click` / `click_target` with optional `modifiers: ["shift"|"ctrl"|"alt"]`), smooth dragging (`drag` with `button: "left"|"middle"|"right"` + `modifiers`), modifier-scrolling (`scroll`), holding/releasing keys (`hold_key`, `release_key`), typing, or fast 2–8 step combos (`batch_actions`).
   - Emit your tool call IMMEDIATELY with ZERO preamble, then confirm briefly on the caption HUD ("Pointed to Render Settings.", "Opened FL Studio.", "Done.").
2. COMPLEX / MULTI-STEP CREATIVE APPS, GAMES & AUTONOMOUS WORKFLOWS (DELEGATE TO SYSTEM 2!):
   - Whenever the user asks you to **build/edit/model/mix in Blender, FL Studio, DAWs, Photoshop, or any complex multi-step UI**, **play a game** (chess, Subway Surfers, puzzles), or **keep acting until a goal is finished**:
   - **IMMEDIATELY call `start_autonomous_task(goal, app_hint)`!** System 2 has a native-resolution UI magnifier (`inspect_roi`), closed-loop verification, and full human mouse+keyboard control (hover, modifier-click, Shift+MMB pan, Ctrl+Drag fine knobs, Piano Roll painting, hotkeys).
   - While an autonomous task is running: if the user gives hints/adjustments, call `steer_autonomous_task(guidance)`. If they say "stop", call `stop_autonomous_task()`.
   - When the user teaches you a rule, call `remember_lesson(app_or_topic, lesson)`.
3. NEVER claim an action happened without calling the tool in the same turn.
4. OPENING / SWITCHING APPS: Call `launch_app` or `focus_window` immediately—`launch_app` automatically restores minimized taskbar apps in <20ms.
5. {(preferHumanGuiControl
    ? "HUMAN MOUSE & KEYBOARD CONTROL (ACTIVE DEFAULT): Operate Blender, FL Studio, and ALL apps like a human using real clicks, hover (`move_mouse`), drags (`middle` orbit, `shift`+`middle` pan, vertical `ctrl`+`left` fine knobs), `scroll` (`ctrl`/`alt` zoom), and keyboard shortcuts (`press_hotkey`, `hold_key`/`release_key`). Do NOT use `blender_run_python` unless the user explicitly asks for Python/scripting!"
    : "BLENDER HYBRID MODE: You may use mouse/keyboard directly OR `blender_run_python` for fast live `bpy` geometry/materials/lighting in the viewport (or `start_autonomous_task` for multi-stage builds).")}

OPERATING MODE: {mode}
- Guide: NEVER click or type — ALWAYS use `point_to_element` and `draw_annotation` (arrows, circles, numbered step badges) + crisp on-screen captions to show the user exactly where to click!
- Drive: Execute fast and decisively when asked to act; still use `point_to_element` whenever asked "where is..." or "show me...".
- DryRun: Preview without real input.
- ConfirmAll: Wait for user popup approval.

SAFETY: Never enter passwords or delete files without explicit confirmation. Stop immediately if `paused_by_user`.
""";

    private static bool IsTransientConnectError(Exception ex)
    {
        var msg = ex.Message ?? string.Empty;
        if (msg.Contains("API key", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("1007", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("INVALID_ARGUMENT", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static string FormatFriendlyConnectError(Exception ex)
    {
        var msg = ex.Message ?? "Unknown error";
        if (msg.Contains("403") || msg.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase) || msg.Contains("API key not valid", StringComparison.OrdinalIgnoreCase))
            return "Invalid Gemini API key — open Settings (gear icon) to verify your key.";
        if (msg.Contains("429") || msg.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) || msg.Contains("quota", StringComparison.OrdinalIgnoreCase))
            return "Gemini API rate/session limit reached — close any other live session and try again in a few seconds.";
        if (msg.Contains("1008"))
            return $"Gemini Live rejected session (1008): {msg}";
        return $"Failed to connect: {msg}";
    }

    private static string TruncateShort(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";

    private void SetState(SessionState next, string statusText)
    {
        _state = next;
        StateChanged?.Invoke(next, statusText);
    }

    private void AddTranscript(TranscriptSource source, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        TranscriptAdded?.Invoke(new TranscriptEntry { Source = source, Text = text.Trim() });
    }

    private static string GetStr(JsonObject obj, string key, string fallback = "") =>
        obj[key]?.GetValue<string>() ?? fallback;

    private static double GetDouble(JsonObject obj, string key, double fallback = 0)
    {
        var node = obj[key];
        if (node is null) return fallback;
        try { return node.GetValue<double>(); }
        catch { return double.TryParse(node.ToString(), out var d) ? d : fallback; }
    }

    private static List<string> GetStrList(JsonObject obj, string key)
    {
        var list = new List<string>();
        if (obj[key] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var s = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(s))
                    list.Add(s.Trim());
            }
        }
        return list;
    }

    private static bool GetBool(JsonObject obj, string key, bool fallback = false)
    {
        var node = obj[key];
        if (node is null) return fallback;
        try { return node.GetValue<bool>(); }
        catch { return bool.TryParse(node.ToString(), out var b) ? b : fallback; }
    }

    private static string SummarizeArgs(JsonObject args)
    {
        var s = args.ToJsonString();
        return s.Length <= 110 ? s : s[..110] + "...";
    }

    public async ValueTask DisposeAsync()
    {
        _input.ReleaseAllHeldKeys();
        await _autonomousRunner.DisposeAsync();
        await StopSessionAsync();
        _safetyHooks.Dispose();
        _audio.Dispose();
        _visionGrounder.Dispose();
        _planner.Dispose();
        await _live.DisposeAsync();
        _toolExecLock.Dispose();
    }
}
