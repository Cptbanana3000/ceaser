using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Caesar.App.Models;

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string GeminiApiKey { get; set; } = string.Empty;
    public string LiveModel { get; set; } = "gemini-live-1";
    public string VisionModel { get; set; } = "gemini-3.5-flash-lite";
    public string PlannerModel { get; set; } = "gemini-4-hydrogen";
    public string PlannerThinkingProfile { get; set; } = "Adaptive"; // Fast | Adaptive | Deep
    public bool EnablePythonSandbox { get; set; } = true;
    public string VoiceName { get; set; } = "Charon";
    public string ThinkingLevel { get; set; } = "MINIMAL";
    public string VadSpeedProfile { get; set; } = "Snappy";
    public AgentMode DefaultMode { get; set; } = AgentMode.Drive;

    // Skydive v7: Caption-First Silent Mode & Visual Screen Ink
    /// <summary>
    /// When false (Skydive default), Caesar listens to voice/text and displays streaming on-screen captions
    /// + draws pointer lines/annotations directly on screen without speaking aloud.
    /// </summary>
    public bool VoiceOutputEnabled { get; set; } = false;
    public bool ShowCaptionsHud { get; set; } = true;
    public string CaptionPosition { get; set; } = "Bottom"; // Bottom | Top
    public bool EnableScreenDrawings { get; set; } = true;
    public string OverlayAccentHex { get; set; } = "#10B981";
    public bool HideFromScreenCapture { get; set; } = true;

    public double? SavedOrbLeft { get; set; }
    public double? SavedOrbTop { get; set; }

    public double ScreenCaptureFps { get; set; } = 1.0;
    public int MaxCaptureWidth { get; set; } = 1280;
    public int JpegQuality { get; set; } = 72;
    public double ChangeDiffThreshold { get; set; } = 0.008;
    public int ForcedKeyframeIntervalSeconds { get; set; } = 6;
    public bool EnableLiveEdgeRuler { get; set; } = true;

    public bool EnableVoiceByDefault { get; set; } = true;
    public bool MuteMicWhileAiSpeaks { get; set; } = true;
    public bool PauseOnMouseMove { get; set; } = true;
    public bool RequireConfirmForShell { get; set; } = true;
    public bool RequireConfirmForRiskyActions { get; set; } = true;
    public bool RequireConfirmForBlenderCode { get; set; } = false;

    /// <summary>
    /// When true (Skydive Human Mode, default), Caesar drives Blender, FL Studio, and all desktop apps
    /// directly using real mouse clicks, hovers, drags, modifiers, and keyboard shortcuts instead of Python scripts.
    /// </summary>
    public bool PreferHumanGuiControl { get; set; } = true;

    public string BlenderBridgeHost { get; set; } = "127.0.0.1";
    public int BlenderBridgePort { get; set; } = 9876;

    [JsonIgnore]
    public string EffectiveApiKey =>
        !string.IsNullOrWhiteSpace(GeminiApiKey)
            ? GeminiApiKey.Trim()
            : (Environment.GetEnvironmentVariable("GEMINI_API_KEY")
               ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
               ?? string.Empty).Trim();

    [JsonIgnore]
    public int EffectiveSilenceDurationMs =>
        VadSpeedProfile.Equals("Balanced", StringComparison.OrdinalIgnoreCase) ? 620 : 320;

    public static string SettingsPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Caesar",
            "settings.json");

    public static string LegacyFreefallSettingsPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FreefallWindows",
            "settings.json");

    public static AppSettings Load() => LoadFromPaths(SettingsPath, LegacyFreefallSettingsPath);

    public static AppSettings LoadFromPaths(string primaryPath, string legacyPath)
    {
        try
        {
            if (File.Exists(primaryPath))
            {
                var json = File.ReadAllText(primaryPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.PlannerModel))
                        loaded.PlannerModel = "gemini-4-hydrogen";
                    if (string.IsNullOrWhiteSpace(loaded.PlannerThinkingProfile))
                        loaded.PlannerThinkingProfile = "Adaptive";
                    if (string.IsNullOrWhiteSpace(loaded.OverlayAccentHex))
                        loaded.OverlayAccentHex = "#10B981";
                    if (string.IsNullOrWhiteSpace(loaded.CaptionPosition))
                        loaded.CaptionPosition = "Bottom";
                    return loaded;
                }
            }
            else if (File.Exists(legacyPath))
            {
                var json = File.ReadAllText(legacyPath);
                var migrated = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (migrated is not null)
                {
                    migrated.VoiceName = "Charon";
                    migrated.VisionModel = "gemini-3.5-flash-lite";
                    migrated.VadSpeedProfile = "Snappy";
                    migrated.EnableLiveEdgeRuler = true;
                    migrated.MuteMicWhileAiSpeaks = true;
                    migrated.VoiceOutputEnabled = false;
                    migrated.ShowCaptionsHud = true;
                    migrated.EnableScreenDrawings = true;
                    migrated.OverlayAccentHex = "#10B981";
                    migrated.SaveToPath(primaryPath);
                    return migrated;
                }
            }
        }
        catch
        {
            // Fall back to defaults if file is unreadable.
        }
        return new AppSettings();
    }

    public void Save() => SaveToPath(SettingsPath);

    public void SaveToPath(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, JsonOpts);
        File.WriteAllText(path, json);
    }
}
