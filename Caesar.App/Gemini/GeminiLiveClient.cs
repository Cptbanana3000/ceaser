using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Caesar.App.Gemini;

public sealed record LiveFunctionCall(string Id, string Name, JsonObject Args);

/// <summary>
/// Direct C# WebSocket client for the Gemini Live API (BidiGenerateContent v1beta).
/// Supports gemini-live-1 and gemini-4-live with 16kHz PCM audio input, 24kHz PCM audio output,
/// continuous JPEG screen frames, real-time transcripts, barge-in interruptions, tool calls,
/// sliding-window context compression, and automatic session resumption on GoAway.
/// </summary>
public sealed class GeminiLiveClient : IAsyncDisposable
{
    private const string EndpointBase =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    private ClientWebSocket? _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private TaskCompletionSource<bool>? _setupCompleteTcs;

    private string? _lastResumptionHandle;
    private string _apiKey = string.Empty;
    private string _model = "gemini-live-1";
    private string _voiceName = "Charon";
    private string _thinkingLevel = "MINIMAL";
    private string _systemInstruction = string.Empty;
    private int _silenceDurationMs = 320;

    public bool IsConnected => _ws is { State: WebSocketState.Open };

    public event Action? Connected;
    public event Action<string>? Disconnected;
    public event Action<byte[]>? AudioOutputReceived;
    public event Action<string>? UserTranscriptReceived;
    public event Action<string>? ModelTranscriptReceived;
    public event Action? ModelInterrupted;
    public event Action? TurnCompleted;
    public event Action<IReadOnlyList<LiveFunctionCall>>? FunctionCallsReceived;
    public event Action<string>? DiagnosticMessage;

    public async Task ConnectAsync(
        string apiKey,
        string model,
        string voiceName,
        string thinkingLevel,
        string systemInstruction,
        string? resumeHandle = null,
        int silenceDurationMs = 320,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Gemini API key is required.");

        await DisconnectAsync();

        _apiKey = apiKey.Trim();
        _model = string.IsNullOrWhiteSpace(model) ? "gemini-live-1" : model.Trim();
        _voiceName = string.IsNullOrWhiteSpace(voiceName) ? "Charon" : voiceName.Trim();
        _thinkingLevel = NormalizeThinkingLevel(thinkingLevel);
        _systemInstruction = systemInstruction;
        _silenceDurationMs = Math.Clamp(silenceDurationMs, 200, 1200);
        if (!string.IsNullOrWhiteSpace(resumeHandle))
            _lastResumptionHandle = resumeHandle;

        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        var uri = new Uri($"{EndpointBase}?key={Uri.EscapeDataString(_apiKey)}");
        await _ws.ConnectAsync(uri, ct);

        _setupCompleteTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _receiveCts = new CancellationTokenSource();
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_ws, _receiveCts.Token));

        var setupPayload = BuildSetupMessage(
            _model,
            _voiceName,
            _thinkingLevel,
            _systemInstruction,
            _lastResumptionHandle,
            _silenceDurationMs);

        await SendJsonAsync(setupPayload, ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        using (timeoutCts.Token.Register(() => _setupCompleteTcs.TrySetCanceled()))
        {
            await _setupCompleteTcs.Task;
        }

        Connected?.Invoke();
    }

    public static JsonObject BuildSetupMessage(
        string model,
        string voiceName,
        string thinkingLevel,
        string systemInstruction,
        string? resumeHandle = null,
        int silenceDurationMs = 320)
    {
        var normalizedModel = model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? model
            : $"models/{model}";

        var upperThinking = NormalizeThinkingLevel(thinkingLevel);
        bool requiresNonBlocking = upperThinking is "LOW" or "MEDIUM" or "HIGH";

        var genConfig = new JsonObject
        {
            ["responseModalities"] = new JsonArray("AUDIO"),
            ["speechConfig"] = new JsonObject
            {
                ["voiceConfig"] = new JsonObject
                {
                    ["prebuiltVoiceConfig"] = new JsonObject
                    {
                        ["voiceName"] = string.IsNullOrWhiteSpace(voiceName) ? "Charon" : voiceName
                    }
                }
            }
        };

        if (upperThinking != "MINIMAL")
        {
            genConfig["thinkingConfig"] = new JsonObject
            {
                ["thinkingLevel"] = upperThinking
            };
        }

        var sessionResumption = new JsonObject();
        if (!string.IsNullOrWhiteSpace(resumeHandle))
            sessionResumption["handle"] = resumeHandle;

        int clampedSilence = Math.Clamp(silenceDurationMs, 200, 1200);
        var setup = new JsonObject
        {
            ["model"] = normalizedModel,
            ["generationConfig"] = genConfig,
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = systemInstruction }
                }
            },
            ["tools"] = ToolRegistry.BuildToolsPayload(requiresNonBlocking),
            ["realtimeInputConfig"] = new JsonObject
            {
                ["automaticActivityDetection"] = new JsonObject
                {
                    ["startOfSpeechSensitivity"] = "START_SENSITIVITY_HIGH",
                    ["endOfSpeechSensitivity"] = "END_SENSITIVITY_HIGH",
                    ["prefixPaddingMs"] = 120,
                    ["silenceDurationMs"] = clampedSilence
                }
            },
            ["inputAudioTranscription"] = new JsonObject(),
            ["outputAudioTranscription"] = new JsonObject(),
            ["contextWindowCompression"] = new JsonObject
            {
                ["slidingWindow"] = new JsonObject()
            },
            ["sessionResumption"] = sessionResumption
        };

        return new JsonObject { ["setup"] = setup };
    }

    public static JsonObject BuildAudioChunkMessage(byte[] pcm16kBytes) => new()
    {
        ["realtimeInput"] = new JsonObject
        {
            ["audio"] = new JsonObject
            {
                ["data"] = Convert.ToBase64String(pcm16kBytes),
                ["mimeType"] = "audio/pcm;rate=16000"
            }
        }
    };

    public static JsonObject BuildVideoFrameMessage(byte[] jpegBytes) => new()
    {
        ["realtimeInput"] = new JsonObject
        {
            ["video"] = new JsonObject
            {
                ["data"] = Convert.ToBase64String(jpegBytes),
                ["mimeType"] = "image/jpeg"
            }
        }
    };

    public static JsonObject BuildTextMessage(string text) => new()
    {
        ["realtimeInput"] = new JsonObject
        {
            ["text"] = text
        }
    };

    public static JsonObject BuildToolResponseMessage(IEnumerable<(string CallId, string Name, JsonObject Response)> responses)
    {
        var arr = new JsonArray();
        foreach (var (callId, name, response) in responses)
        {
            arr.Add(new JsonObject
            {
                ["id"] = callId,
                ["name"] = name,
                ["response"] = response
            });
        }

        return new JsonObject
        {
            ["toolResponse"] = new JsonObject
            {
                ["functionResponses"] = arr
            }
        };
    }

    public Task SendAudioChunkAsync(byte[] pcm16kBytes, CancellationToken ct = default) =>
        SendJsonAsync(BuildAudioChunkMessage(pcm16kBytes), ct);

    public Task SendVideoFrameAsync(byte[] jpegBytes, CancellationToken ct = default) =>
        SendJsonAsync(BuildVideoFrameMessage(jpegBytes), ct);

    public Task SendTextAsync(string text, CancellationToken ct = default) =>
        SendJsonAsync(BuildTextMessage(text), ct);

    public Task SendToolResponsesAsync(
        IEnumerable<(string CallId, string Name, JsonObject Response)> responses,
        CancellationToken ct = default) =>
        SendJsonAsync(BuildToolResponseMessage(responses), ct);

    public async Task DisconnectAsync()
    {
        var cts = _receiveCts;
        _receiveCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        var ws = _ws;
        _ws = null;
        if (ws is not null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "User disconnected", closeCts.Token);
                }
            }
            catch { }
            finally
            {
                ws.Dispose();
            }
        }

        if (_receiveTask is not null)
        {
            try { await _receiveTask; } catch { }
            _receiveTask = null;
        }
    }

    private async Task SendJsonAsync(JsonObject payload, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open) return;

        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        var reason = $"Live session closed ({result.CloseStatus}): {result.CloseStatusDescription}";
                        _setupCompleteTcs?.TrySetException(new InvalidOperationException(reason));
                        Disconnected?.Invoke(reason);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType is WebSocketMessageType.Text or WebSocketMessageType.Binary)
                {
                    var jsonText = Encoding.UTF8.GetString(ms.ToArray());
                    ProcessServerJson(jsonText);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _setupCompleteTcs?.TrySetException(ex);
            Disconnected?.Invoke($"Connection error: {ex.Message}");
        }
    }

    public void ProcessServerJson(string jsonText)
    {
        if (string.IsNullOrWhiteSpace(jsonText)) return;

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(jsonText);
        }
        catch (Exception ex)
        {
            DiagnosticMessage?.Invoke($"Malformed JSON from Gemini: {ex.Message}");
            return;
        }

        if (rootNode is not JsonObject root) return;

        if (root["setupComplete"] is not null)
        {
            _setupCompleteTcs?.TrySetResult(true);
            return;
        }

        if (root["sessionResumptionUpdate"] is JsonObject resumeObj)
        {
            var newHandle = resumeObj["newHandle"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(newHandle))
                _lastResumptionHandle = newHandle;
        }

        if (root["goAway"] is JsonObject goAway)
        {
            var timeLeft = goAway["timeLeft"]?.GetValue<string>() ?? "soon";
            DiagnosticMessage?.Invoke($"Gemini Live server requested reconnect (timeLeft: {timeLeft}).");
            _ = Task.Run(async () =>
            {
                try
                {
                    await ConnectAsync(_apiKey, _model, _voiceName, _thinkingLevel, _systemInstruction, _lastResumptionHandle, _silenceDurationMs);
                }
                catch (Exception ex)
                {
                    Disconnected?.Invoke($"Auto-reconnect failed: {ex.Message}");
                }
            });
            return;
        }

        if (root["serverContent"] is JsonObject sc)
        {
            if (sc["interrupted"]?.GetValue<bool>() == true)
            {
                ModelInterrupted?.Invoke();
            }

            if (sc["modelTurn"]?["parts"] is JsonArray parts)
            {
                foreach (var partNode in parts)
                {
                    if (partNode is not JsonObject part) continue;

                    if (part["inlineData"] is JsonObject inlineData)
                    {
                        var dataB64 = inlineData["data"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(dataB64))
                        {
                            try
                            {
                                AudioOutputReceived?.Invoke(Convert.FromBase64String(dataB64));
                            }
                            catch { }
                        }
                    }
                }
            }

            var userTranscript = sc["inputTranscription"]?["text"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(userTranscript))
                UserTranscriptReceived?.Invoke(userTranscript);

            var modelTranscript = sc["outputTranscription"]?["text"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(modelTranscript))
                ModelTranscriptReceived?.Invoke(modelTranscript);

            var interactionStatus = sc["interactionStatus"]?.GetValue<string>();
            if (sc["turnComplete"]?.GetValue<bool>() == true
                && (interactionStatus is null || interactionStatus.Equals("IDLE", StringComparison.OrdinalIgnoreCase)))
            {
                TurnCompleted?.Invoke();
            }
        }

        if (root["toolCall"]?["functionCalls"] is JsonArray fcArray && fcArray.Count > 0)
        {
            var calls = new List<LiveFunctionCall>();
            foreach (var fcNode in fcArray)
            {
                if (fcNode is not JsonObject fc) continue;
                var id = fc["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
                var name = fc["name"]?.GetValue<string>() ?? string.Empty;
                var args = fc["args"] is JsonObject a ? (JsonObject)a.DeepClone() : new JsonObject();
                if (!string.IsNullOrEmpty(name))
                    calls.Add(new LiveFunctionCall(id, name, args));
            }

            if (calls.Count > 0)
                FunctionCallsReceived?.Invoke(calls);
        }
    }

    public static string NormalizeThinkingLevel(string? level) =>
        (level ?? "MINIMAL").Trim().ToUpperInvariant() switch
        {
            "LOW" => "LOW",
            "MEDIUM" => "MEDIUM",
            "HIGH" => "HIGH",
            _ => "MINIMAL"
        };

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _sendLock.Dispose();
    }
}
