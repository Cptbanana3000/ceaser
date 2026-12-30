using System.Text.Json.Nodes;
using Caesar.App.Gemini;

namespace Caesar.Tests;

public class ProtocolTests
{
    [Fact]
    public void BuildSetupMessage_UsesValidV1BetaBidiSchema_MinimalThinking()
    {
        var msg = GeminiLiveClient.BuildSetupMessage(
            model: "gemini-live-1",
            voiceName: "Fola",
            thinkingLevel: "minimal",
            systemInstruction: "Test prompt");

        var setup = msg["setup"]!.AsObject();
        Assert.Equal("models/gemini-live-1", setup["model"]!.GetValue<string>());
        Assert.Equal("AUDIO", setup["generationConfig"]!["responseModalities"]![0]!.GetValue<string>());
        Assert.Equal("Fola", setup["generationConfig"]!["speechConfig"]!["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]!.GetValue<string>());
        Assert.Null(setup["generationConfig"]!["thinkingConfig"]);
        Assert.NotNull(setup["contextWindowCompression"]!["slidingWindow"]);
        Assert.NotNull(setup["inputAudioTranscription"]);
        Assert.NotNull(setup["outputAudioTranscription"]);

        var decls = setup["tools"]![0]!["functionDeclarations"]!.AsArray();
        Assert.True(decls.Count >= 15);
        Assert.Contains(decls, d => d!["name"]!.GetValue<string>() == "launch_app");
        Assert.Contains(decls, d => d!["name"]!.GetValue<string>() == "click_target");
        Assert.Contains(decls, d => d!["name"]!.GetValue<string>() == "batch_actions");
        Assert.Contains(decls, d => d!["name"]!.GetValue<string>() == "locate_target_precise");
        Assert.Contains(decls, d => d!["name"]!.GetValue<string>() == "blender_run_python");
        Assert.Null(decls[0]!["behavior"]);

        var vad = setup["realtimeInputConfig"]!["automaticActivityDetection"]!.AsObject();
        Assert.Equal("START_SENSITIVITY_HIGH", vad["startOfSpeechSensitivity"]!.GetValue<string>());
        Assert.Equal("END_SENSITIVITY_HIGH", vad["endOfSpeechSensitivity"]!.GetValue<string>());
        Assert.Equal(320, vad["silenceDurationMs"]!.GetValue<int>());
    }

    [Fact]
    public void BuildSetupMessage_SetsUppercaseThinkingAndNonBlockingTools()
    {
        var msg = GeminiLiveClient.BuildSetupMessage(
            model: "gemini-live-1",
            voiceName: "Kore",
            thinkingLevel: "medium",
            systemInstruction: "Test",
            resumeHandle: "handle-123");

        var setup = msg["setup"]!.AsObject();
        Assert.Equal("MEDIUM", setup["generationConfig"]!["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>());
        Assert.Equal("handle-123", setup["sessionResumption"]!["handle"]!.GetValue<string>());

        var decls = setup["tools"]![0]!["functionDeclarations"]!.AsArray();
        Assert.All(decls, d => Assert.Equal("NON_BLOCKING", d!["behavior"]!.GetValue<string>()));
    }

    [Fact]
    public void BuildMediaAndToolPayloads_MatchOfficialWireFormat()
    {
        var audioMsg = GeminiLiveClient.BuildAudioChunkMessage(new byte[] { 1, 2, 3, 4 });
        Assert.Equal("audio/pcm;rate=16000", audioMsg["realtimeInput"]!["audio"]!["mimeType"]!.GetValue<string>());

        var videoMsg = GeminiLiveClient.BuildVideoFrameMessage(new byte[] { 0xFF, 0xD8, 0xFF });
        Assert.Equal("image/jpeg", videoMsg["realtimeInput"]!["video"]!["mimeType"]!.GetValue<string>());

        var textMsg = GeminiLiveClient.BuildTextMessage("Open Blender");
        Assert.Equal("Open Blender", textMsg["realtimeInput"]!["text"]!.GetValue<string>());

        var toolMsg = GeminiLiveClient.BuildToolResponseMessage(new[]
        {
            ("call-1", "launch_app", new JsonObject { ["ok"] = true })
        });
        var fnResp = toolMsg["toolResponse"]!["functionResponses"]![0]!.AsObject();
        Assert.Equal("call-1", fnResp["id"]!.GetValue<string>());
        Assert.Equal("launch_app", fnResp["name"]!.GetValue<string>());
        Assert.True(fnResp["response"]!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void ProcessServerJson_DispatchesAudioTranscriptInterruptAndToolCalls()
    {
        var client = new GeminiLiveClient();
        byte[]? capturedAudio = null;
        string? capturedModelText = null;
        string? capturedUserText = null;
        bool interrupted = false;
        IReadOnlyList<LiveFunctionCall>? capturedCalls = null;

        client.AudioOutputReceived += b => capturedAudio = b;
        client.ModelTranscriptReceived += t => capturedModelText = t;
        client.UserTranscriptReceived += t => capturedUserText = t;
        client.ModelInterrupted += () => interrupted = true;
        client.FunctionCallsReceived += c => capturedCalls = c;

        var sampleAudioB64 = Convert.ToBase64String(new byte[] { 10, 20, 30, 40, 50, 60 });
        client.ProcessServerJson($$"""
        {
          "serverContent": {
            "interrupted": true,
            "inputTranscription": { "text": "Open Blender" },
            "outputTranscription": { "text": "Opening Blender now." },
            "modelTurn": {
              "parts": [
                { "inlineData": { "mimeType": "audio/pcm;rate=24000", "data": "{{sampleAudioB64}}" } }
              ]
            }
          }
        }
        """);

        Assert.True(interrupted);
        Assert.Equal("Open Blender", capturedUserText);
        Assert.Equal("Opening Blender now.", capturedModelText);
        Assert.Equal(new byte[] { 10, 20, 30, 40, 50, 60 }, capturedAudio);

        client.ProcessServerJson("""
        {
          "toolCall": {
            "functionCalls": [
              { "id": "fc_42", "name": "click", "args": { "x": 512, "y": 320, "label": "Add Menu" } }
            ]
          }
        }
        """);

        Assert.NotNull(capturedCalls);
        Assert.Single(capturedCalls!);
        Assert.Equal("fc_42", capturedCalls![0].Id);
        Assert.Equal("click", capturedCalls[0].Name);
        Assert.Equal(512, capturedCalls[0].Args["x"]!.GetValue<int>());
    }

    [Fact]
    public void ParseGroundingResponse_ExtractsAndClampsCoordinates()
    {
        var raw = """
        {
          "candidates": [
            {
              "content": {
                "parts": [
                  { "text": "{\"found\": true, \"x\": 425.5, \"y\": 1025, \"confidence\": 0.94, \"reasoning\": \"Located Blender Add menu\"}" }
                ]
              }
            }
          ]
        }
        """;

        var result = GeminiVisionGrounder.ParseGroundingResponse(raw);
        Assert.True(result.Found);
        Assert.Equal(425.5, result.X);
        Assert.Equal(1000.0, result.Y);
        Assert.Equal(0.94, result.Confidence);
    }

    [Fact]
    public void VisionGrounder_UsesFastMediumResolutionForFlashLiteAndSafeThinkingForFlash()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };

        var litePayload = GeminiVisionGrounder.BuildGenerateContentPayload("gemini-3.5-flash-lite", jpeg, "MrBeast video");
        var liteGen = litePayload["generationConfig"]!.AsObject();
        Assert.Equal("MEDIA_RESOLUTION_MEDIUM", liteGen["mediaResolution"]!.GetValue<string>());
        Assert.Null(liteGen["thinkingConfig"]);
        Assert.True(liteGen["maxOutputTokens"]!.GetValue<int>() >= 256);

        var flashPayload = GeminiVisionGrounder.BuildGenerateContentPayload("gemini-3.8-flash", jpeg, "MrBeast video");
        var flashGen = flashPayload["generationConfig"]!.AsObject();
        Assert.Equal("MEDIA_RESOLUTION_MEDIUM", flashGen["mediaResolution"]!.GetValue<string>());
        Assert.Equal("LOW", flashGen["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>());
        Assert.True(flashGen["maxOutputTokens"]!.GetValue<int>() >= 512);
    }
}
