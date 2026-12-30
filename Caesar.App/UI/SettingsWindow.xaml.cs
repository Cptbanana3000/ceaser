using System.IO;
using System.Windows;
using System.Windows.Interop;
using Caesar.App.Agent;
using Caesar.App.Models;
using Caesar.App.Native;

namespace Caesar.App.UI;

public partial class SettingsWindow : Window
{
    private readonly AgentMemoryService? _memory;
    public AppSettings ResultSettings { get; private set; }

    public SettingsWindow(AppSettings current, AgentMemoryService? memory = null)
    {
        InitializeComponent();
        ResultSettings = current;
        _memory = memory;

        ApiKeyBox.Password = current.GeminiApiKey;
        var hasEnv = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                                                ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY"));
        EnvKeyHintText.Text = hasEnv
            ? "Environment variable GEMINI_API_KEY detected (used automatically if field is left blank)."
            : "Stored locally in %APPDATA%\\Caesar\\settings.json (auto-migrated from Freefall if present).";

        LiveModelBox.Text = current.LiveModel;
        VisionModelBox.Text = current.VisionModel;
        PlannerModelBox.Text = string.IsNullOrWhiteSpace(current.PlannerModel) ? "gemini-4-hydrogen" : current.PlannerModel;
        PlannerThinkingBox.Text = string.IsNullOrWhiteSpace(current.PlannerThinkingProfile) ? "Adaptive" : current.PlannerThinkingProfile;
        PythonSandboxCheck.IsChecked = current.EnablePythonSandbox;
        VoiceBox.Text = current.VoiceName;
        VadSpeedBox.Text = current.VadSpeedProfile;
        ThinkingBox.Text = current.ThinkingLevel;
        RefreshMemorySummary();

        FpsBox.Text = current.ScreenCaptureFps.ToString("0.##");
        WidthBox.Text = current.MaxCaptureWidth.ToString();

        EdgeRulerCheck.IsChecked = current.EnableLiveEdgeRuler;
        VoiceDefaultCheck.IsChecked = current.EnableVoiceByDefault;
        SpeakerAntiEchoCheck.IsChecked = current.MuteMicWhileAiSpeaks;
        MouseOverrideCheck.IsChecked = current.PauseOnMouseMove;
        ConfirmShellCheck.IsChecked = current.RequireConfirmForShell;
        ConfirmRiskyCheck.IsChecked = current.RequireConfirmForRiskyActions;
        ConfirmBlenderCheck.IsChecked = current.RequireConfirmForBlenderCode;

        SourceInitialized += (_, _) =>
        {
            Win32Api.ApplyExcludeFromCapture(new WindowInteropHelper(this).Handle);
        };
    }

    private void OnInstallBlenderClick(object sender, RoutedEventArgs e)
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "blender-bridge", "caesar_blender_bridge.py"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "blender-bridge", "caesar_blender_bridge.py")),
            @"J:\Projects\Caesar\blender-bridge\caesar_blender_bridge.py"
        };
        var scriptPath = candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        var (_, msg) = BlenderBridgeClient.InstallAddonToDetectedBlenders(scriptPath);
        BlenderStatusText.Text = msg;
    }

    private async void OnTestBlenderClick(object sender, RoutedEventArgs e)
    {
        TestBlenderBtn.IsEnabled = false;
        BlenderStatusText.Text = "Pinging Blender Live Bridge...";
        try
        {
            var client = new BlenderBridgeClient();
            bool ok = await client.PingAsync(ResultSettings.BlenderBridgeHost, ResultSettings.BlenderBridgePort);
            BlenderStatusText.Text = ok
                ? $"Connected! Blender Live Bridge is active on {ResultSettings.BlenderBridgeHost}:{ResultSettings.BlenderBridgePort}."
                : $"Not reachable on {ResultSettings.BlenderBridgeHost}:{ResultSettings.BlenderBridgePort}. Open Blender and enable 'Caesar Live Bridge'.";
        }
        finally
        {
            TestBlenderBtn.IsEnabled = true;
        }
    }

    private void RefreshMemorySummary()
    {
        if (_memory is null)
        {
            MemorySummaryText.Text = "Self-learning memory stored in %APPDATA%\\Caesar\\memory.json";
            ClearMemoryBtn.IsEnabled = false;
            return;
        }
        MemorySummaryText.Text =
            $"Self-learning memory: {_memory.TotalLessonCount} learned lesson(s) across {_memory.TotalProfileCount} app(s).";
    }

    private void OnClearMemoryClick(object sender, RoutedEventArgs e)
    {
        _memory?.ClearAll();
        RefreshMemorySummary();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        ResultSettings.GeminiApiKey = ApiKeyBox.Password.Trim();
        ResultSettings.LiveModel = string.IsNullOrWhiteSpace(LiveModelBox.Text) ? "gemini-live-1" : LiveModelBox.Text.Trim();
        ResultSettings.VisionModel = string.IsNullOrWhiteSpace(VisionModelBox.Text) ? "gemini-3.5-flash-lite" : VisionModelBox.Text.Trim();
        ResultSettings.PlannerModel = string.IsNullOrWhiteSpace(PlannerModelBox.Text) ? "gemini-4-hydrogen" : PlannerModelBox.Text.Trim();
        ResultSettings.PlannerThinkingProfile = string.IsNullOrWhiteSpace(PlannerThinkingBox.Text) ? "Adaptive" : PlannerThinkingBox.Text.Trim();
        ResultSettings.EnablePythonSandbox = PythonSandboxCheck.IsChecked == true;
        ResultSettings.VoiceName = string.IsNullOrWhiteSpace(VoiceBox.Text) ? "Charon" : VoiceBox.Text.Trim();
        ResultSettings.VadSpeedProfile = string.IsNullOrWhiteSpace(VadSpeedBox.Text) ? "Snappy" : VadSpeedBox.Text.Trim();
        ResultSettings.ThinkingLevel = string.IsNullOrWhiteSpace(ThinkingBox.Text) ? "MINIMAL" : ThinkingBox.Text.Trim().ToUpperInvariant();

        if (double.TryParse(FpsBox.Text, out var fps))
            ResultSettings.ScreenCaptureFps = Math.Clamp(fps, 0.25, 2.0);
        if (int.TryParse(WidthBox.Text, out var maxW))
            ResultSettings.MaxCaptureWidth = Math.Clamp(maxW, 640, 2560);

        ResultSettings.EnableLiveEdgeRuler = EdgeRulerCheck.IsChecked == true;
        ResultSettings.EnableVoiceByDefault = VoiceDefaultCheck.IsChecked == true;
        ResultSettings.MuteMicWhileAiSpeaks = SpeakerAntiEchoCheck.IsChecked == true;
        ResultSettings.PauseOnMouseMove = MouseOverrideCheck.IsChecked == true;
        ResultSettings.RequireConfirmForShell = ConfirmShellCheck.IsChecked == true;
        ResultSettings.RequireConfirmForRiskyActions = ConfirmRiskyCheck.IsChecked == true;
        ResultSettings.RequireConfirmForBlenderCode = ConfirmBlenderCheck.IsChecked == true;

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
