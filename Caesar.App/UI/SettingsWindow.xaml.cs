using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Caesar.App.Agent;
using Caesar.App.Models;
using Caesar.App.Native;

using MediaColor = System.Windows.Media.Color;

namespace Caesar.App.UI;

public partial class SettingsWindow : Window
{
    private readonly AgentMemoryService? _memory;
    private string _selectedAccentHex;
    public AppSettings ResultSettings { get; private set; }

    public SettingsWindow(AppSettings current, AgentMemoryService? memory = null)
    {
        InitializeComponent();
        ResultSettings = current;
        _memory = memory;
        _selectedAccentHex = string.IsNullOrWhiteSpace(current.OverlayAccentHex) ? "#10B981" : current.OverlayAccentHex;

        // Pane 1: General
        ApiKeyBox.Password = current.GeminiApiKey;
        var hasEnv = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                                                ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY"));
        EnvKeyHintText.Text = hasEnv
            ? "Environment variable GEMINI_API_KEY detected (used automatically if field is left blank)."
            : "Stored locally in %APPDATA%\\Caesar\\settings.json — never shared except with Gemini API.";
        SelectComboItem(DefaultModeBox, current.DefaultMode.ToString());
        PreferHumanGuiCheck.IsChecked = current.PreferHumanGuiControl;

        // Pane 2: Voice & Captions
        ShowCaptionsHudCheck.IsChecked = current.ShowCaptionsHud;
        VoiceOutputCheck.IsChecked = current.VoiceOutputEnabled;
        SelectComboItem(CaptionPositionBox, string.IsNullOrWhiteSpace(current.CaptionPosition) ? "Bottom" : current.CaptionPosition);
        VoiceBox.Text = current.VoiceName;
        SelectComboItem(VadSpeedBox, current.VadSpeedProfile);
        VoiceDefaultCheck.IsChecked = current.EnableVoiceByDefault;
        SpeakerAntiEchoCheck.IsChecked = current.MuteMicWhileAiSpeaks;

        // Pane 3: Models & Brain
        LiveModelBox.Text = current.LiveModel;
        VisionModelBox.Text = current.VisionModel;
        PlannerModelBox.Text = string.IsNullOrWhiteSpace(current.PlannerModel) ? "gemini-4-hydrogen" : current.PlannerModel;
        SelectComboItem(PlannerThinkingBox, string.IsNullOrWhiteSpace(current.PlannerThinkingProfile) ? "Adaptive" : current.PlannerThinkingProfile);
        SelectComboItem(ThinkingBox, current.ThinkingLevel);
        PythonSandboxCheck.IsChecked = current.EnablePythonSandbox;

        // Pane 4: Screen & Overlay
        EnableDrawingsCheck.IsChecked = current.EnableScreenDrawings;
        HideFromCaptureCheck.IsChecked = current.HideFromScreenCapture;
        FpsBox.Text = current.ScreenCaptureFps.ToString("0.##");
        WidthBox.Text = current.MaxCaptureWidth.ToString();
        EdgeRulerCheck.IsChecked = current.EnableLiveEdgeRuler;
        RefreshAccentSwatches();

        // Pane 5: Safety
        MouseOverrideCheck.IsChecked = current.PauseOnMouseMove;
        ConfirmRiskyCheck.IsChecked = current.RequireConfirmForRiskyActions;
        ConfirmShellCheck.IsChecked = current.RequireConfirmForShell;
        ConfirmBlenderCheck.IsChecked = current.RequireConfirmForBlenderCode;

        // Pane 6: Integrations & Memory
        BlenderHostBox.Text = string.IsNullOrWhiteSpace(current.BlenderBridgeHost) ? "127.0.0.1" : current.BlenderBridgeHost;
        BlenderPortBox.Text = current.BlenderBridgePort.ToString();
        RefreshMemorySummary();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Api.SetWindowDisplayAffinity(
                hwnd,
                current.HideFromScreenCapture ? Win32Api.WDA_EXCLUDEFROMCAPTURE : Win32Api.WDA_NONE);
        };
    }

    private static void SelectComboItem(System.Windows.Controls.ComboBox box, string value)
    {
        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem cbi
                && string.Equals(cbi.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = cbi;
                return;
            }
        }
        if (box.Items.Count > 0)
            box.SelectedIndex = 0;
    }

    private static string GetComboText(System.Windows.Controls.ComboBox box, string fallback)
    {
        if (box.SelectedItem is ComboBoxItem cbi && cbi.Content is string s && !string.IsNullOrWhiteSpace(s))
            return s.Trim();
        return string.IsNullOrWhiteSpace(box.Text) ? fallback : box.Text.Trim();
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (PaneGeneral is null) return;
        if (sender is not System.Windows.Controls.RadioButton rb || rb.Tag is not string tag) return;

        PaneGeneral.Visibility = tag == "General" ? Visibility.Visible : Visibility.Collapsed;
        PaneVoice.Visibility = tag == "Voice" ? Visibility.Visible : Visibility.Collapsed;
        PaneModels.Visibility = tag == "Models" ? Visibility.Visible : Visibility.Collapsed;
        PaneOverlay.Visibility = tag == "Overlay" ? Visibility.Visible : Visibility.Collapsed;
        PaneSafety.Visibility = tag == "Safety" ? Visibility.Visible : Visibility.Collapsed;
        PaneIntegrations.Visibility = tag == "Integrations" ? Visibility.Visible : Visibility.Collapsed;

        SectionHeaderTitle.Text = tag switch
        {
            "Voice" => "Voice & Captions",
            "Models" => "Models & Brain",
            "Overlay" => "Screen & Overlay",
            "Safety" => "Safety & Shortcuts",
            "Integrations" => "Integrations & Memory",
            _ => "General"
        };
    }

    private void OnAccentSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            _selectedAccentHex = hex;
            RefreshAccentSwatches();
        }
    }

    private void RefreshAccentSwatches()
    {
        var selectedBorder = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250));
        var idleBorder = System.Windows.Media.Brushes.Transparent;
        var swatches = new[] { SwatchEmerald, SwatchAmber, SwatchSky, SwatchRose, SwatchWhite };
        foreach (var sw in swatches)
        {
            bool match = string.Equals(sw.Tag as string, _selectedAccentHex, StringComparison.OrdinalIgnoreCase);
            sw.BorderBrush = match ? selectedBorder : idleBorder;
        }
    }

    private void OnResetOrbClick(object sender, RoutedEventArgs e)
    {
        ResultSettings.SavedOrbLeft = null;
        ResultSettings.SavedOrbTop = null;
        OrbPosHintText.Text = "Top icon will snap to top-center when you click Save Changes.";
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
        BlenderStatusText.Foreground = new SolidColorBrush(MediaColor.FromRgb(16, 185, 129));
        BlenderStatusText.Text = msg;
    }

    private async void OnTestBlenderClick(object sender, RoutedEventArgs e)
    {
        TestBlenderBtn.IsEnabled = false;
        BlenderStatusText.Foreground = new SolidColorBrush(MediaColor.FromRgb(161, 161, 170));
        BlenderStatusText.Text = "Pinging Blender Live Bridge...";
        try
        {
            var host = string.IsNullOrWhiteSpace(BlenderHostBox.Text) ? "127.0.0.1" : BlenderHostBox.Text.Trim();
            int port = int.TryParse(BlenderPortBox.Text, out var parsedPort) ? Math.Clamp(parsedPort, 1024, 65535) : 9876;

            var client = new BlenderBridgeClient();
            var res = await client.PingDetailedAsync(host, port);
            if (res.Ok)
            {
                var pidText = res.BlenderPid.HasValue ? $" (PID {res.BlenderPid.Value})" : "";
                var sceneText = string.IsNullOrWhiteSpace(res.SceneSummary) ? "" : $" — {res.SceneSummary}";
                BlenderStatusText.Foreground = new SolidColorBrush(MediaColor.FromRgb(16, 185, 129));
                BlenderStatusText.Text = $"Connected on {host}:{port}{pidText}{sceneText}";
            }
            else
            {
                BlenderStatusText.Foreground = new SolidColorBrush(MediaColor.FromRgb(248, 113, 113));
                BlenderStatusText.Text = res.Error ?? $"Not reachable on {host}:{port}. Open Blender and enable 'Caesar Live Bridge'.";
            }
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
            MemorySummaryText.Text = "Stored in %APPDATA%\\Caesar\\memory.json";
            ClearMemoryBtn.IsEnabled = false;
            return;
        }
        MemorySummaryText.Text =
            $"{_memory.TotalLessonCount} learned lesson(s) across {_memory.TotalProfileCount} app profile(s).";
    }

    private void OnClearMemoryClick(object sender, RoutedEventArgs e)
    {
        _memory?.ClearAll();
        RefreshMemorySummary();
    }

    private void OnOpenLogsFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Caesar");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch { }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        ResultSettings.GeminiApiKey = ApiKeyBox.Password.Trim();
        if (Enum.TryParse<AgentMode>(GetComboText(DefaultModeBox, "Drive"), true, out var parsedMode))
            ResultSettings.DefaultMode = parsedMode;
        ResultSettings.PreferHumanGuiControl = PreferHumanGuiCheck.IsChecked == true;

        ResultSettings.ShowCaptionsHud = ShowCaptionsHudCheck.IsChecked == true;
        ResultSettings.VoiceOutputEnabled = VoiceOutputCheck.IsChecked == true;
        ResultSettings.CaptionPosition = GetComboText(CaptionPositionBox, "Bottom");
        ResultSettings.VoiceName = string.IsNullOrWhiteSpace(VoiceBox.Text) ? "Charon" : VoiceBox.Text.Trim();
        ResultSettings.VadSpeedProfile = GetComboText(VadSpeedBox, "Snappy");
        ResultSettings.EnableVoiceByDefault = VoiceDefaultCheck.IsChecked == true;
        ResultSettings.MuteMicWhileAiSpeaks = SpeakerAntiEchoCheck.IsChecked == true;

        ResultSettings.LiveModel = string.IsNullOrWhiteSpace(LiveModelBox.Text) ? "gemini-live-1" : LiveModelBox.Text.Trim();
        ResultSettings.VisionModel = string.IsNullOrWhiteSpace(VisionModelBox.Text) ? "gemini-3.5-flash-lite" : VisionModelBox.Text.Trim();
        ResultSettings.PlannerModel = string.IsNullOrWhiteSpace(PlannerModelBox.Text) ? "gemini-4-hydrogen" : PlannerModelBox.Text.Trim();
        ResultSettings.PlannerThinkingProfile = GetComboText(PlannerThinkingBox, "Adaptive");
        ResultSettings.ThinkingLevel = GetComboText(ThinkingBox, "MINIMAL").ToUpperInvariant();
        ResultSettings.EnablePythonSandbox = PythonSandboxCheck.IsChecked == true;

        ResultSettings.EnableScreenDrawings = EnableDrawingsCheck.IsChecked == true;
        ResultSettings.OverlayAccentHex = _selectedAccentHex;
        ResultSettings.HideFromScreenCapture = HideFromCaptureCheck.IsChecked == true;
        if (double.TryParse(FpsBox.Text, out var fps))
            ResultSettings.ScreenCaptureFps = Math.Clamp(fps, 0.25, 2.0);
        if (int.TryParse(WidthBox.Text, out var maxW))
            ResultSettings.MaxCaptureWidth = Math.Clamp(maxW, 640, 2560);
        ResultSettings.EnableLiveEdgeRuler = EdgeRulerCheck.IsChecked == true;

        ResultSettings.PauseOnMouseMove = MouseOverrideCheck.IsChecked == true;
        ResultSettings.RequireConfirmForRiskyActions = ConfirmRiskyCheck.IsChecked == true;
        ResultSettings.RequireConfirmForShell = ConfirmShellCheck.IsChecked == true;
        ResultSettings.RequireConfirmForBlenderCode = ConfirmBlenderCheck.IsChecked == true;

        ResultSettings.BlenderBridgeHost = string.IsNullOrWhiteSpace(BlenderHostBox.Text) ? "127.0.0.1" : BlenderHostBox.Text.Trim();
        if (int.TryParse(BlenderPortBox.Text, out var bPort))
            ResultSettings.BlenderBridgePort = Math.Clamp(bPort, 1024, 65535);

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
