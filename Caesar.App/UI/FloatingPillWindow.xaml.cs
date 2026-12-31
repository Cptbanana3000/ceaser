using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Caesar.App.Agent;
using Caesar.App.Models;
using Caesar.App.Native;

using MediaColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace Caesar.App.UI;

/// <summary>
/// Single minimal floating top icon that expands smoothly into a Skydive-grade command popover.
/// Keeps the icon visually anchored in place when expanding/collapsing and supports drag-to-move
/// with horizontal center-snap and double-click-to-reset.
/// </summary>
public partial class FloatingPillWindow : Window
{
    private const double OrbWidth = 46.0;
    private const double PopoverWidth = 368.0;
    private const double DragThresholdPx = 5.0;

    private readonly DesktopAgentOrchestrator _orchestrator;
    private readonly ObservableCollection<TranscriptEntry> _entries = new();
    private IntPtr _hwnd = IntPtr.Zero;

    private bool _isExpanded;
    private bool _isActivityOpen;
    private bool _isPointerDown;
    private bool _isDragging;
    private WpfPoint _pointerDownScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private double _orbCenterX;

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
        _orchestrator.QuickSummonRequested += () => Dispatcher.BeginInvoke(SummonAndExpand);
        _orchestrator.TranscriptAdded += OnTranscriptAdded;
        _orchestrator.MicLevelChanged += OnMicLevelChanged;
        _orchestrator.SettingsApplied += s => Dispatcher.BeginInvoke(() => OnSettingsApplied(s));
        _orchestrator.ConfirmationHandler = ShowConfirmationAsync;
        _orchestrator.OwnUiClickThroughHandler = SetTemporaryClickThroughAsync;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyCaptureAffinity(_orchestrator.Settings.HideFromScreenCapture);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RestoreOrCenterOrbPosition();
        AddLocalSystemNote("Caesar v7 ready. Click icon to open, or press Ctrl+Shift+Space anytime.");
    }

    private void OnSettingsApplied(AppSettings settings)
    {
        ApplyCaptureAffinity(settings.HideFromScreenCapture);
        RefreshToggleLabels();
        if (!settings.SavedOrbLeft.HasValue && !settings.SavedOrbTop.HasValue)
            PositionOrbTopCenter();
    }

    private void ApplyCaptureAffinity(bool hideFromCapture)
    {
        if (_hwnd == IntPtr.Zero) return;
        Win32Api.SetWindowDisplayAffinity(
            _hwnd,
            hideFromCapture ? Win32Api.WDA_EXCLUDEFROMCAPTURE : Win32Api.WDA_NONE);
    }

    private void RestoreOrCenterOrbPosition()
    {
        var area = SystemParameters.WorkArea;
        if (_orchestrator.Settings.SavedOrbLeft is double savedLeft
            && _orchestrator.Settings.SavedOrbTop is double savedTop)
        {
            double clampedLeft = Math.Clamp(savedLeft, area.Left + 8, Math.Max(area.Left + 8, area.Right - OrbWidth - 8));
            double clampedTop = Math.Clamp(savedTop, area.Top + 4, Math.Max(area.Top + 4, area.Bottom - OrbWidth - 8));
            Left = clampedLeft;
            Top = clampedTop;
            _orbCenterX = Left + OrbWidth / 2.0;
        }
        else
        {
            PositionOrbTopCenter();
        }
    }

    public void PositionOrbTopCenter()
    {
        var area = SystemParameters.WorkArea;
        double currentW = _isExpanded ? PopoverWidth : OrbWidth;
        _orbCenterX = area.Left + area.Width / 2.0;
        Left = _orbCenterX - currentW / 2.0;
        Top = area.Top + 10;
    }

    public void SetExpanded(bool expand)
    {
        if (_isExpanded == expand) return;

        // Remember current center of the floating icon BEFORE changing PopoverPanel visibility
        double oldWidth = _isExpanded ? PopoverWidth : OrbWidth;
        _orbCenterX = Left + oldWidth / 2.0;

        _isExpanded = expand;
        PopoverPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;

        // Re-align Left so the single icon stays visually anchored at the exact same spot!
        var area = SystemParameters.WorkArea;
        double newWidth = expand ? PopoverWidth : OrbWidth;
        double desiredLeft = _orbCenterX - newWidth / 2.0;
        Left = Math.Clamp(desiredLeft, area.Left + 8, Math.Max(area.Left + 8, area.Right - newWidth - 8));

        if (expand)
        {
            Activate();
            CommandBox.Focus();
        }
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

    // --- Single Top Floating Icon Pointer Handling (Click = Toggle, Drag = Reposition, Double-Click = Center) ---

    private void OnOrbMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _isPointerDown = false;
            _isDragging = false;
            PositionOrbTopCenter();
            _orchestrator.Settings.SavedOrbLeft = null;
            _orchestrator.Settings.SavedOrbTop = null;
            _orchestrator.Settings.Save();
            e.Handled = true;
            return;
        }

        _isPointerDown = true;
        _isDragging = false;
        _pointerDownScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        OrbContainer.CaptureMouse();
        e.Handled = true;
    }

    private void OnOrbMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPointerDown || e.LeftButton != MouseButtonState.Pressed) return;

        var curScreen = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        double dx = (curScreen.X - _pointerDownScreen.X) / Math.Max(0.5, dpi.DpiScaleX);
        double dy = (curScreen.Y - _pointerDownScreen.Y) / Math.Max(0.5, dpi.DpiScaleY);

        if (!_isDragging && double.Hypot(dx, dy) >= DragThresholdPx)
            _isDragging = true;

        if (_isDragging)
        {
            var area = SystemParameters.WorkArea;
            double w = _isExpanded ? PopoverWidth : OrbWidth;
            double newLeft = _dragStartLeft + dx;
            double newTop = _dragStartTop + dy;

            // Gentle magnetic snap to horizontal screen center (within 12 DIPs, matching openSkydive spec)
            double centerSnapLeft = area.Left + (area.Width - w) / 2.0;
            if (Math.Abs(newLeft - centerSnapLeft) <= 12.0)
                newLeft = centerSnapLeft;

            Left = Math.Clamp(newLeft, area.Left + 4, Math.Max(area.Left + 4, area.Right - w - 4));
            Top = Math.Clamp(newTop, area.Top + 4, Math.Max(area.Top + 4, area.Bottom - OrbWidth - 4));
            _orbCenterX = Left + w / 2.0;
        }
    }

    private void OnOrbMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPointerDown) return;
        _isPointerDown = false;
        if (OrbContainer.IsMouseCaptured)
            OrbContainer.ReleaseMouseCapture();

        if (_isDragging)
        {
            _isDragging = false;
            double w = _isExpanded ? PopoverWidth : OrbWidth;
            double orbLeft = (Left + w / 2.0) - OrbWidth / 2.0;
            _orchestrator.Settings.SavedOrbLeft = orbLeft;
            _orchestrator.Settings.SavedOrbTop = Top;
            _orchestrator.Settings.Save();
        }
        else
        {
            SetExpanded(!_isExpanded);
        }
        e.Handled = true;
    }

    private void OnOrbRightClick(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        var toggleLive = new MenuItem
        {
            Header = _orchestrator.State is SessionState.Live or SessionState.PausedByHuman ? "Stop Live Session" : "Start Live Session"
        };
        toggleLive.Click += (_, _) => OnConnectClick(this, new RoutedEventArgs());
        menu.Items.Add(toggleLive);

        var togglePanel = new MenuItem { Header = _isExpanded ? "Collapse Panel" : "Open Controls" };
        togglePanel.Click += (_, _) => SetExpanded(!_isExpanded);
        menu.Items.Add(togglePanel);

        var clearItem = new MenuItem { Header = "Clear Screen Drawings" };
        clearItem.Click += (_, _) => _orchestrator.ClearOverlayInk();
        menu.Items.Add(clearItem);

        var centerItem = new MenuItem { Header = "Snap Icon to Top-Center" };
        centerItem.Click += (_, _) =>
        {
            PositionOrbTopCenter();
            _orchestrator.Settings.SavedOrbLeft = null;
            _orchestrator.Settings.SavedOrbTop = null;
            _orchestrator.Settings.Save();
        };
        menu.Items.Add(centerItem);

        menu.Items.Add(new Separator());
        var settingsItem = new MenuItem { Header = "Settings..." };
        settingsItem.Click += (_, _) => OpenSettingsDialog();
        menu.Items.Add(settingsItem);

        var quitItem = new MenuItem { Header = "Quit Caesar" };
        quitItem.Click += (_, _) => System.Windows.Application.Current.Shutdown();
        menu.Items.Add(quitItem);

        menu.IsOpen = true;
        e.Handled = true;
    }

    // --- Orchestrator Live Event Sync ---

    private void OnActionStatusChanged(string actionStatus)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = actionStatus;
            StatusText.ToolTip = actionStatus;
            OrbContainer.ToolTip = $"Caesar · {actionStatus}";
        });
    }

    private void OnOrchestratorStateChanged(SessionState state, string status)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = status;
            StatusText.ToolTip = status;
            OrbContainer.ToolTip = $"Caesar · {status} (click to toggle)";

            ErrorBanner.Visibility = Visibility.Collapsed;
            ResumeBtn.Visibility = Visibility.Collapsed;

            switch (state)
            {
                case SessionState.Live:
                {
                    var emerald = new SolidColorBrush(MediaColor.FromRgb(16, 185, 129));
                    OrbStatusDot.Fill = emerald;
                    HeaderStatusDot.Fill = emerald;
                    OrbBorder.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(39, 39, 42));
                    ConnectBtn.Content = "Stop";
                    ConnectBtn.Background = new SolidColorBrush(MediaColor.FromRgb(220, 38, 38));
                    ConnectBtn.Foreground = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250));
                    ConnectBtn.IsEnabled = true;
                    break;
                }

                case SessionState.Connecting:
                {
                    var amber = new SolidColorBrush(MediaColor.FromRgb(245, 158, 11));
                    OrbStatusDot.Fill = amber;
                    HeaderStatusDot.Fill = amber;
                    ConnectBtn.Content = "Connecting";
                    ConnectBtn.IsEnabled = false;
                    break;
                }

                case SessionState.PausedByHuman:
                {
                    var red = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68));
                    OrbStatusDot.Fill = red;
                    HeaderStatusDot.Fill = red;
                    ConnectBtn.Content = "Stop";
                    ConnectBtn.IsEnabled = true;
                    ResumeBtn.Visibility = Visibility.Visible;
                    break;
                }

                case SessionState.Error:
                {
                    var red = new SolidColorBrush(MediaColor.FromRgb(239, 68, 68));
                    OrbStatusDot.Fill = red;
                    HeaderStatusDot.Fill = red;
                    ConnectBtn.Content = "Start";
                    ConnectBtn.Background = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250));
                    ConnectBtn.Foreground = new SolidColorBrush(MediaColor.FromRgb(9, 9, 11));
                    ConnectBtn.IsEnabled = true;
                    ErrorBannerText.Text = status;
                    ErrorBanner.Visibility = Visibility.Visible;
                    SetExpanded(true);
                    break;
                }

                default:
                {
                    var zinc = new SolidColorBrush(MediaColor.FromRgb(113, 113, 122));
                    OrbStatusDot.Fill = zinc;
                    HeaderStatusDot.Fill = zinc;
                    OrbMicRing.Opacity = 0;
                    ConnectBtn.Content = "Start";
                    ConnectBtn.Background = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250));
                    ConnectBtn.Foreground = new SolidColorBrush(MediaColor.FromRgb(9, 9, 11));
                    ConnectBtn.IsEnabled = true;
                    break;
                }
            }

            UpdateAlertContainerVisibility();
            RefreshToggleLabels();
        });
    }

    private void OnAutonomousTaskStateChanged(bool running, string goal)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            AutoRunningBanner.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            AutoGoalText.Text = string.IsNullOrWhiteSpace(goal) ? "Autonomous task running..." : goal;
            UpdateAlertContainerVisibility();
        });
    }

    private void UpdateAlertContainerVisibility()
    {
        bool anyVisible = ResumeBtn.Visibility == Visibility.Visible
                          || AutoRunningBanner.Visibility == Visibility.Visible
                          || ErrorBanner.Visibility == Visibility.Visible;
        AlertContainer.Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTranscriptAdded(TranscriptEntry entry)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            _entries.Add(entry);
            while (_entries.Count > 200)
                _entries.RemoveAt(0);
            ActivityHeaderText.Text = $"Activity ({_entries.Count})";
            if (_isActivityOpen && TranscriptList.Items.Count > 0)
                TranscriptList.ScrollIntoView(TranscriptList.Items[^1]);
        });
    }

    private void OnMicLevelChanged(float level)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            double clamped = Math.Clamp(level, 0f, 1f);
            MicLevelFill.Width = clamped * 68.0;
            OrbMicRing.Opacity = _orchestrator.State == SessionState.Live && !_orchestrator.IsMicMuted
                ? Math.Clamp(clamped * 0.85, 0, 0.85)
                : 0;
        });
    }

    private Task<bool> ShowConfirmationAsync(string title, string detail, bool isRisky)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            var dlg = new ConfirmationDialog(title, detail, isRisky) { Owner = this };
            dlg.ShowDialog();
            return dlg.IsApproved;
        }).Task;
    }

    // --- Popover Control Actions ---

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

    private async void OnStopAutoClick(object sender, RoutedEventArgs e) =>
        await _orchestrator.StopAutonomousTaskAsync();

    private void OnResumeClick(object sender, RoutedEventArgs e) =>
        _orchestrator.ResumeFromHumanPause();

    private void OnMicToggleClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.ToggleMicMute();
        RefreshToggleLabels();
    }

    private void OnVoiceOutputToggleClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.ToggleVoiceOutput();
        RefreshToggleLabels();
    }

    private void OnScreenToggleClick(object sender, RoutedEventArgs e)
    {
        _orchestrator.ToggleScreenSharing();
        RefreshToggleLabels();
    }

    private void OnClearInkClick(object sender, RoutedEventArgs e) =>
        _orchestrator.ClearOverlayInk();

    private void OnModeButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag
            && Enum.TryParse<AgentMode>(tag, out var parsed))
        {
            _orchestrator.SetMode(parsed);
            UpdateModeButtons(parsed);
        }
    }

    private void OnToggleActivityClick(object sender, RoutedEventArgs e)
    {
        _isActivityOpen = !_isActivityOpen;
        ActivityPanel.Visibility = _isActivityOpen ? Visibility.Visible : Visibility.Collapsed;
        ActivityChevron.Text = _isActivityOpen ? "\u25B4" : "\u25BE";
        if (_isActivityOpen && TranscriptList.Items.Count > 0)
            TranscriptList.ScrollIntoView(TranscriptList.Items[^1]);
    }

    public void RestoreFromTrayOrMinimize() => SummonAndExpand();

    public void SummonAndExpand()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        SetExpanded(true);
        Activate();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsDialog();

    private void OpenSettingsDialog()
    {
        var dlg = new SettingsWindow(_orchestrator.Settings, _orchestrator.Memory) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _orchestrator.ApplySettings(dlg.ResultSettings);
            UpdateModeButtons(_orchestrator.Mode);
            RefreshToggleLabels();
            AddLocalSystemNote("Settings updated.");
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
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SetExpanded(false);
        }
    }

    private async Task SubmitCommandAsync()
    {
        var text = CommandBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        CommandBox.Clear();
        await _orchestrator.SendTextCommandAsync(text);
    }

    private void OnHideOrCloseClick(object sender, RoutedEventArgs e) =>
        System.Windows.Application.Current.Shutdown();

    private void UpdateModeButtons(AgentMode activeMode)
    {
        var activeBg = new SolidColorBrush(MediaColor.FromRgb(39, 39, 42));
        var activeFg = new SolidColorBrush(MediaColor.FromRgb(250, 250, 250));
        var idleBg = System.Windows.Media.Brushes.Transparent;
        var idleFg = new SolidColorBrush(MediaColor.FromRgb(161, 161, 170));

        var pairs = new (System.Windows.Controls.Button Btn, AgentMode Mode)[]
        {
            (ModeGuideBtn, AgentMode.Guide),
            (ModeDriveBtn, AgentMode.Drive),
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
            : MediaColor.FromRgb(250, 250, 250));

        bool voiceOut = _orchestrator.VoiceOutputEnabled;
        VoiceOutBtn.Content = voiceOut ? "Voice" : "Silent";
        VoiceOutBtn.Foreground = new SolidColorBrush(voiceOut
            ? MediaColor.FromRgb(16, 185, 129)
            : MediaColor.FromRgb(228, 228, 231));
        VoiceOutBtn.BorderBrush = new SolidColorBrush(voiceOut
            ? MediaColor.FromRgb(16, 185, 129)
            : MediaColor.FromRgb(39, 39, 42));

        bool vision = _orchestrator.IsScreenSharing;
        ScreenBtn.Content = vision ? "Vision" : "Blind";
        ScreenBtn.Foreground = new SolidColorBrush(vision
            ? MediaColor.FromRgb(250, 250, 250)
            : MediaColor.FromRgb(113, 113, 122));
    }

    private void AddLocalSystemNote(string message)
    {
        _entries.Add(new TranscriptEntry { Source = TranscriptSource.System, Text = message });
        ActivityHeaderText.Text = $"Activity ({_entries.Count})";
    }
}
