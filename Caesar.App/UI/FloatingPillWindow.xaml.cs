using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Caesar.App.Agent;
using Caesar.App.Models;
using Caesar.App.Native;

using MediaColor = System.Windows.Media.Color;

namespace Caesar.App.UI;

public partial class FloatingPillWindow : Window
{
    private readonly DesktopAgentOrchestrator _orchestrator;
    private readonly ObservableCollection<TranscriptEntry> _entries = new();
    private IntPtr _hwnd = IntPtr.Zero;
    private bool _isMiniMode;

    public FloatingPillWindow(DesktopAgentOrchestrator orchestrator)
    {
        InitializeComponent();
        _orchestrator = orchestrator;

        TranscriptList.ItemsSource = _entries;
        CommandBox.TextChanged += (_, _) =>
        {
            CommandPlaceholder.Visibility = string.IsNullOrEmpty(CommandBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        };

        UpdateModeButtons(_orchestrator.Mode);
        RefreshToggleLabels();

        _orchestrator.StateChanged += OnOrchestratorStateChanged;
        _orchestrator.AutonomousTaskStateChanged += OnAutonomousTaskStateChanged;
        _orchestrator.ActionStatusChanged += OnActionStatusChanged;
        _orchestrator.QuickSummonRequested += () => Dispatcher.BeginInvoke(RestoreFromTrayOrMinimize);
        _orchestrator.TranscriptAdded += OnTranscriptAdded;
        _orchestrator.MicLevelChanged += OnMicLevelChanged;
        _orchestrator.ConfirmationHandler = ShowConfirmationAsync;
        _orchestrator.OwnUiClickThroughHandler = SetTemporaryClickThroughAsync;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32Api.ApplyExcludeFromCapture(_hwnd);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionTopCenter();
        AddLocalSystemNote("Caesar ready. Click Go Live to start, or press Ctrl+Shift+Space anytime to summon.");
    }

    private void PositionTopCenter()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + Math.Max(12, (area.Width - ActualWidth) / 2.0);
        Top = area.Top + 12;
    }

    private Task SetTemporaryClickThroughAsync(bool enable)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            if (_hwnd == IntPtr.Zero) return;
            var style = Win32Api.GetWindowLong(_hwnd, Win32Api.GWL_EXSTYLE);
            if (enable)
                style |= Win32Api.WS_EX_TRANSPARENT | Win32Api.WS_EX_LAYERED;
            else
                style &= ~Win32Api.WS_EX_TRANSPARENT;
            Win32Api.SetWindowLong(_hwnd, Win32Api.GWL_EXSTYLE, style);
        }).Task;
    }

    private void OnSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnActionStatusChanged(string actionStatus)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = actionStatus;
            StatusText.ToolTip = actionStatus;
            MiniStatusText.Text = actionStatus;
            MiniStatusText.ToolTip = actionStatus;
        });
    }

    private void OnOrchestratorStateChanged(SessionState state, string status)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = status;
            StatusText.ToolTip = status;
            MiniStatusText.ToolTip = status;
            MiniStatusText.Text = state switch
            {
                SessionState.Live => "Caesar · Live",
                SessionState.Connecting => "Connecting...",
                SessionState.PausedByHuman => "Paused",
                SessionState.Error => "Error",
                _ => "Caesar"
            };

            switch (state)
            {
                case SessionState.Live:
                {
                    var liveDot = new SolidColorBrush(MediaColor.FromRgb(217, 119, 6));
                    var stopBg = new SolidColorBrush(MediaColor.FromRgb(185, 28, 28));
                    var stopFg = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250));
                    StatusDot.Fill = liveDot;
                    MiniStatusDot.Fill = liveDot;
                    ConnectBtn.Content = "Stop";
                    ConnectBtn.Background = stopBg;
                    ConnectBtn.Foreground = stopFg;
                    ConnectBtn.IsEnabled = true;
                    MiniConnectBtn.Content = "Stop";
                    MiniConnectBtn.Background = stopBg;
                    MiniConnectBtn.Foreground = stopFg;
                    MiniConnectBtn.IsEnabled = true;
                    ResumeBtn.Visibility = Visibility.Collapsed;
                    MiniResumeBtn.Visibility = Visibility.Collapsed;
                    break;
                }

                case SessionState.Connecting:
                {
                    var warnDot = new SolidColorBrush(MediaColor.FromRgb(245, 158, 11));
                    StatusDot.Fill = warnDot;
                    MiniStatusDot.Fill = warnDot;
                    ConnectBtn.Content = "...";
                    ConnectBtn.IsEnabled = false;
                    MiniConnectBtn.Content = "...";
                    MiniConnectBtn.IsEnabled = false;
                    ResumeBtn.Visibility = Visibility.Collapsed;
                    MiniResumeBtn.Visibility = Visibility.Collapsed;
                    break;
                }

                case SessionState.PausedByHuman:
                {
                    var pauseDot = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68));
                    StatusDot.Fill = pauseDot;
                    MiniStatusDot.Fill = pauseDot;
                    ConnectBtn.Content = "Stop";
                    ConnectBtn.IsEnabled = true;
                    MiniConnectBtn.Content = "Stop";
                    MiniConnectBtn.IsEnabled = true;
                    ResumeBtn.Visibility = Visibility.Visible;
                    MiniResumeBtn.Visibility = Visibility.Visible;
                    break;
                }

                case SessionState.Error:
                {
                    var errDot = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68));
                    var accentBg = new SolidColorBrush(MediaColor.FromRgb(217, 119, 6));
                    var darkFg = new SolidColorBrush(MediaColor.FromRgb(17, 17, 19));
                    StatusDot.Fill = errDot;
                    MiniStatusDot.Fill = errDot;
                    ConnectBtn.Content = "Go Live";
                    ConnectBtn.Background = accentBg;
                    ConnectBtn.Foreground = darkFg;
                    ConnectBtn.IsEnabled = true;
                    MiniConnectBtn.Content = "Live";
                    MiniConnectBtn.Background = accentBg;
                    MiniConnectBtn.Foreground = darkFg;
                    MiniConnectBtn.IsEnabled = true;
                    ResumeBtn.Visibility = Visibility.Collapsed;
                    MiniResumeBtn.Visibility = Visibility.Collapsed;

                    // Automatically expand the Log drawer on error so the full diagnostic message is always readable!
                    if (_isMiniMode)
                    {
                        _isMiniMode = false;
                        MiniChipPanel.Visibility = Visibility.Collapsed;
                        FullBarPanel.Visibility = Visibility.Visible;
                    }
                    DrawerPanel.Visibility = Visibility.Visible;
                    DrawerBtn.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68));
                    break;
                }

                default:
                {
                    var idleDot = new SolidColorBrush(MediaColor.FromRgb(113, 113, 122));
                    var accentBg = new SolidColorBrush(MediaColor.FromRgb(217, 119, 6));
                    var darkFg = new SolidColorBrush(MediaColor.FromRgb(17, 17, 19));
                    StatusDot.Fill = idleDot;
                    MiniStatusDot.Fill = idleDot;
                    ConnectBtn.Content = "Go Live";
                    ConnectBtn.Background = accentBg;
                    ConnectBtn.Foreground = darkFg;
                    ConnectBtn.IsEnabled = true;
                    MiniConnectBtn.Content = "Live";
                    MiniConnectBtn.Background = accentBg;
                    MiniConnectBtn.Foreground = darkFg;
                    MiniConnectBtn.IsEnabled = true;
                    ResumeBtn.Visibility = Visibility.Collapsed;
                    MiniResumeBtn.Visibility = Visibility.Collapsed;
                    break;
                }
            }
            RefreshToggleLabels();
        });
    }

    private void OnTranscriptAdded(TranscriptEntry entry)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            _entries.Add(entry);
            while (_entries.Count > 200)
                _entries.RemoveAt(0);
            if (TranscriptList.Items.Count > 0)
                TranscriptList.ScrollIntoView(TranscriptList.Items[^1]);
        });
    }

    private void OnMicLevelChanged(float level)
    {
        Dispatcher.BeginInvoke(() =>
        {
            MicLevelFill.Width = Math.Clamp(level, 0f, 1f) * 32.0;
        });
    }

    private Task<bool> ShowConfirmationAsync(string title, string detail, bool isRisky)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            var dlg = new ConfirmationDialog(title, detail, isRisky) { Owner = this };
            dlg.ShowDialog();
            return dlg.IsApproved;
        }).Task;
    }

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        if (_orchestrator.State is SessionState.Live or SessionState.PausedByHuman)
        {
            await _orchestrator.StopSessionAsync();
            return;
        }

        if (string.IsNullOrWhiteSpace(_orchestrator.Settings.EffectiveApiKey))
        {
            OpenSettingsDialog();
            if (string.IsNullOrWhiteSpace(_orchestrator.Settings.EffectiveApiKey))
                return;
        }

        await _orchestrator.StartSessionAsync();
    }

    private void OnAutonomousTaskStateChanged(bool running, string goal)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            var vis = running ? Visibility.Visible : Visibility.Collapsed;
            StopAutoBtn.Visibility = vis;
            MiniStopAutoBtn.Visibility = vis;
        });
    }

    private async void OnStopAutoClick(object sender, RoutedEventArgs e)
    {
        await _orchestrator.StopAutonomousTaskAsync();
    }

    private void OnResumeClick(object sender, RoutedEventArgs e) => _orchestrator.ResumeFromHumanPause();

    private void OnMicToggleClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.ToggleMicMute();
        RefreshToggleLabels();
    }

    private void OnScreenToggleClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.ToggleScreenSharing();
        RefreshToggleLabels();
    }

    private void OnModeButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag
            && Enum.TryParse<AgentMode>(tag, out var parsed))
        {
            _orchestrator.SetMode(parsed);
            UpdateModeButtons(parsed);
        }
    }

    private void OnToggleDrawerClick(object sender, RoutedEventArgs e)
    {
        bool opening = DrawerPanel.Visibility != Visibility.Visible;
        DrawerPanel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        DrawerBtn.BorderBrush = new SolidColorBrush(opening
            ? MediaColor.FromRgb(217, 119, 6)
            : MediaColor.FromRgb(39, 39, 42));
        if (opening)
            CommandBox.Focus();
    }

    private void OnToggleMiniModeClick(object sender, RoutedEventArgs e)
    {
        _isMiniMode = !_isMiniMode;
        if (_isMiniMode)
        {
            DrawerPanel.Visibility = Visibility.Collapsed;
            FullBarPanel.Visibility = Visibility.Collapsed;
            MiniChipPanel.Visibility = Visibility.Visible;
        }
        else
        {
            MiniChipPanel.Visibility = Visibility.Collapsed;
            FullBarPanel.Visibility = Visibility.Visible;
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    public void RestoreFromTrayOrMinimize()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsDialog();

    private void OpenSettingsDialog()
    {
        var dlg = new SettingsWindow(_orchestrator.Settings, _orchestrator.Memory) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _orchestrator.ApplySettings(dlg.ResultSettings);
            AddLocalSystemNote("Settings saved.");
        }
    }

    private async void OnSendCommandClick(object sender, RoutedEventArgs e) => await SubmitCommandAsync();

    private async void OnCommandBoxKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SubmitCommandAsync();
        }
    }

    private async Task SubmitCommandAsync()
    {
        var text = CommandBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        CommandBox.Clear();
        await _orchestrator.SendTextCommandAsync(text);
    }

    private void OnHideOrCloseClick(object sender, RoutedEventArgs e)
    {
        System.Windows.Application.Current.Shutdown();
    }

    private void UpdateModeButtons(AgentMode activeMode)
    {
        var activeBg = new SolidColorBrush(MediaColor.FromRgb(217, 119, 6));
        var activeFg = new SolidColorBrush(MediaColor.FromRgb(17, 17, 19));
        var idleBg = new SolidColorBrush(MediaColor.FromRgb(24, 24, 27));
        var idleFg = new SolidColorBrush(MediaColor.FromRgb(161, 161, 170));

        var pairs = new (System.Windows.Controls.Button Btn, AgentMode Mode)[]
        {
            (ModeDriveBtn, AgentMode.Drive),
            (ModeGuideBtn, AgentMode.Guide),
            (ModeDryBtn, AgentMode.DryRun),
            (ModeConfirmBtn, AgentMode.ConfirmAll)
        };

        foreach (var (btn, mode) in pairs)
        {
            bool isSelected = mode == activeMode;
            btn.Background = isSelected ? activeBg : idleBg;
            btn.Foreground = isSelected ? activeFg : idleFg;
            btn.FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void RefreshToggleLabels()
    {
        bool muted = _orchestrator.IsMicMuted;
        MicBtn.Content = muted ? "Mic Off" : "Mic On";
        MicBtn.Foreground = new SolidColorBrush(muted
            ? MediaColor.FromRgb(113, 113, 122)
            : MediaColor.FromRgb(228, 228, 231));

        bool vision = _orchestrator.IsScreenSharing;
        ScreenBtn.Content = vision ? "Vision On" : "Vision Off";
        ScreenBtn.Foreground = new SolidColorBrush(vision
            ? MediaColor.FromRgb(228, 228, 231)
            : MediaColor.FromRgb(113, 113, 122));
    }

    private void AddLocalSystemNote(string message)
    {
        _entries.Add(new TranscriptEntry { Source = TranscriptSource.System, Text = message });
    }
}
