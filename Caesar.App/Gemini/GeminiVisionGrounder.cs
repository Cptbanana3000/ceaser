using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Caesar.App.Gemini;

public sealed record GroundingResult(bool Found, double X, double Y, double Confidence, string Reasoning);

/// <summary>
/// Ultra-fast HTTP/2 visual grounding worker (default: gemini-3.5-flash-lite with MINIMAL thinking ~250-400ms;
/// also supports gemini-3.8-flash and gemini-4-hydrogen with safe non-truncating token budgets).
/// </summary>
public sealed class GeminiVisionGrounder : IDisposable
{
    private readonly SocketsHttpHandler _handler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        EnableMultipleHttp2Connections = true,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    };

    private readonly HttpClient _http;

    public GeminiVisionGrounder()
    {
        _http = new HttpClient(_handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromSeconds(18),
            DefaultRequestVersion = HttpVersion.Version20
        };
    }

    /// <summary>Pre-warms TLS + HTTP/2 connection pool on session start to eliminate first-click handshake delay.</summary>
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

    public static JsonObject BuildGenerateContentPayload(
        string visionModel,
        byte[] gridScreenshotJpeg,
        string targetDescription,
        string? uiaContext = null)
    {
        var model = string.IsNullOrWhiteSpace(visionModel) ? "gemini-3.5-flash-lite" : visionModel.Trim();

        var prompt = new StringBuilder();
        prompt.AppendLine("Locate the exact pixel center on this 0..1000 orange-grid screenshot (0,0 top-left; 1000,1000 bottom-right).");
        prompt.AppendLine($"Target: \"{targetDescription}\"");
        if (!string.IsNullOrWhiteSpace(uiaContext))
        {
            prompt.AppendLine("UIA hints:");
            prompt.AppendLine(uiaContext);
        }
        prompt.Append("Return compact JSON only: {\"found\":true|false,\"x\":0..1000,\"y\":0..1000,\"confidence\":0..1}.");

        bool isLite = model.Contains("lite", StringComparison.OrdinalIgnoreCase);

        // MEDIA_RESOLUTION_MEDIUM cuts image-token latency by ~45% while preserving crisp 0..1000 grid readability.
        var genConfig = new JsonObject
        {
            ["temperature"] = 0.0,
            ["maxOutputTokens"] = isLite ? 256 : 512,
            ["mediaResolution"] = "MEDIA_RESOLUTION_MEDIUM",
            ["responseMimeType"] = "application/json"
        };

        // 3.8-flash and Gemini 4 require LOW thinking minimum; Flash-Lite runs fastest without thinking overhead.
        if (!isLite)
        {
            genConfig["thinkingConfig"] = new JsonObject
            {
                ["thinkingLevel"] = "LOW"
            };
        }

        return new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["inlineData"] = new JsonObject
                            {
                                ["mimeType"] = "image/jpeg",
                                ["data"] = Convert.ToBase64String(gridScreenshotJpeg)
                            }
                        },
                        new JsonObject { ["text"] = prompt.ToString() }
                    }
                }
            },
            ["generationConfig"] = genConfig
        };
    }

    public async Task<GroundingResult> LocateTargetAsync(
        string apiKey,
        string visionModel,
        byte[] gridScreenshotJpeg,
        string targetDescription,
        string? uiaContext = null,
        CancellationToken ct = default)
    {
        var model = string.IsNullOrWhiteSpace(visionModel) ? "gemini-3.5-flash-lite" : visionModel.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";

        var requestBody = BuildGenerateContentPayload(model, gridScreenshotJpeg, targetDescription, uiaContext);

        using var content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(url, content, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            return new GroundingResult(false, 0, 0, 0, $"Vision model HTTP {(int)resp.StatusCode}: {Truncate(respBody, 200)}");

        return ParseGroundingResponse(respBody);
    }

    public static GroundingResult ParseGroundingResponse(string rawApiJson)
    {
        try
        {
            var root = JsonNode.Parse(rawApiJson);
            var parts = root?["candidates"]?[0]?["content"]?["parts"]?.AsArray();
            string? text = null;
            if (parts is not null)
            {
                // Skip thought parts if any, grab the final JSON text part.
                foreach (var p in parts)
                {
                    if (p?["thought"]?.GetValue<bool>() == true) continue;
                    var candidate = p?["text"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(candidate))
                        text = candidate;
                }
            }

            if (string.IsNullOrWhiteSpace(text))
                return new GroundingResult(false, 0, 0, 0, "Empty response from vision model.");

            var parsed = JsonNode.Parse(text)?.AsObject();
            if (parsed is null)
                return new GroundingResult(false, 0, 0, 0, "Non-JSON response from vision model.");

            bool found = parsed["found"]?.GetValue<bool>() ?? false;
            double x = Math.Clamp(parsed["x"]?.GetValue<double>() ?? 0, 0, 1000);
            double y = Math.Clamp(parsed["y"]?.GetValue<double>() ?? 0, 0, 1000);
            double conf = Math.Clamp(parsed["confidence"]?.GetValue<double>() ?? 0, 0, 1);
            string reasoning = parsed["reasoning"]?.GetValue<string>() ?? string.Empty;

            return new GroundingResult(found, Math.Round(x, 1), Math.Round(y, 1), Math.Round(conf, 2), reasoning);
        }
        catch (Exception ex)
        {
            return new GroundingResult(false, 0, 0, 0, $"Failed to parse vision grounding response: {ex.Message}");
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
    }
}
