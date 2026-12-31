using System.Diagnostics;
using System.Threading;
using System.Windows;
using Caesar.App.Agent;
using Caesar.App.Models;
using Caesar.App.Native;
using Caesar.App.UI;

namespace Caesar.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private DesktopAgentOrchestrator? _orchestrator;
    private OverlayWindow? _overlayWindow;
    private FloatingPillWindow? _pillWindow;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private bool _isShuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            CaesarLogger.Error("Unhandled UI exception", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            CaesarLogger.Error("Unhandled domain exception", args.ExceptionObject as Exception);
        };

        bool smokeTest = e.Args.Any(a => a.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase));
        CaesarLogger.Info($"Caesar starting (smokeTest={smokeTest}, pid={Environment.ProcessId}).");

        if (!smokeTest)
        {
            _singleInstanceMutex = new Mutex(true, @"Global\Caesar_SingleInstance", out bool createdNew);
            _ownsMutex = createdNew;
            if (!createdNew)
            {
                CaesarLogger.Warn("Second Caesar instance detected; attempting to focus existing instance.");
                TryFocusExistingCaesarInstance();
                Shutdown(0);
                return;
            }
        }

        var settings = AppSettings.Load();
        CaesarLogger.Info(
            $"Settings loaded: hasKey={!string.IsNullOrWhiteSpace(settings.EffectiveApiKey)}, " +
            $"live={settings.LiveModel}, vision={settings.VisionModel}, voice={settings.VoiceName}, vad={settings.VadSpeedProfile}.");

        _orchestrator = new DesktopAgentOrchestrator(settings);
        if (!smokeTest)
            _orchestrator.StartSafetyHooks();

        _overlayWindow = new OverlayWindow();
        _overlayWindow.ApplySettings(settings);
        _orchestrator.OverlayAnnotationRequested += ann => _overlayWindow?.AddAnnotation(ann);
        _orchestrator.OverlayClearRequested += () => _overlayWindow?.ClearAnnotations();
        _orchestrator.ModelCaptionChunkReceived += (chunk, isNew, role) =>
            _overlayWindow?.ShowStreamingModelCaption(chunk, isNew, role);
        _orchestrator.UserCaptionReceived += userText => _overlayWindow?.ShowUserEcho(userText);
        _orchestrator.DirectCaptionRequested += (text, role, meta) =>
            _overlayWindow?.ShowDirectCaption(text, role, meta);
        _orchestrator.CaptionClearRequested += () => _overlayWindow?.ClearCaption();
        _orchestrator.SettingsApplied += updated => _overlayWindow?.ApplySettings(updated);
        _overlayWindow.Show();

        _pillWindow = new FloatingPillWindow(_orchestrator);
        _pillWindow.Closed += (_, _) =>
        {
            if (!_isShuttingDown)
                Shutdown(0);
        };
        MainWindow = _pillWindow;
        _pillWindow.Show();

        if (!smokeTest)
        {
            SetupTrayIcon();
        }
        else
        {
            // Verify live Skydive pointer arrow + caption HUD + single-icon pill + SettingsWindow cleanly, then exit with code 0.
            _overlayWindow.AddAnnotation(new OverlayAnnotation
            {
                Shape = AnnotationShape.Arrow,
                X = 360,
                Y = 380,
                WidthOrEndX = 500,
                HeightOrEndY = 500,
                Label = "Render Engine",
                StepNumber = 1,
                AccentHex = settings.OverlayAccentHex,
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(3)
            });
            _overlayWindow.AddAnnotation(new OverlayAnnotation
            {
                Shape = AnnotationShape.Box,
                X = 445,
                Y = 483,
                WidthOrEndX = 110,
                HeightOrEndY = 34,
                AccentHex = settings.OverlayAccentHex,
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(3)
            });
            _overlayWindow.ShowDirectCaption("Click Render Engine on the right to switch from EEVEE to Cycles.", "CAESAR", "Silent captions", 3.0);

            var snapshotDir = Environment.GetEnvironmentVariable("CAESAR_UI_SNAPSHOT_DIR");
            var exitTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(450)
            };
            exitTimer.Tick += (_, _) =>
            {
                exitTimer.Stop();
                try
                {
                    if (!string.IsNullOrWhiteSpace(snapshotDir))
                    {
                        System.IO.Directory.CreateDirectory(snapshotDir);
                        SaveWindowSnapshot(_pillWindow, System.IO.Path.Combine(snapshotDir, "pill_collapsed.png"));
                        _pillWindow.SetExpanded(true);
                        _pillWindow.UpdateLayout();
                        SaveWindowSnapshot(_pillWindow, System.IO.Path.Combine(snapshotDir, "pill_expanded.png"));
                        SaveWindowSnapshot(_overlayWindow, System.IO.Path.Combine(snapshotDir, "overlay_hud.png"));
                    }

                    // Verify SettingsWindow and ConfirmationDialog instantiate and lay out cleanly (using blank dummy key).
                    var previewSettings = new AppSettings();
                    var settingsWin = new SettingsWindow(previewSettings);
                    settingsWin.ShowActivated = false;
                    settingsWin.Show();
                    settingsWin.UpdateLayout();
                    if (!string.IsNullOrWhiteSpace(snapshotDir))
                    {
                        SaveWindowSnapshot(settingsWin, System.IO.Path.Combine(snapshotDir, "settings_general.png"));
                    }
                    settingsWin.Close();

                    var confirmWin = new ConfirmationDialog("Delete Mesh?", "This is a smoke-test preview.", isRisky: false);
                    confirmWin.UpdateLayout();
                    confirmWin.Close();
                }
                catch (Exception ex)
                {
                    CaesarLogger.Error("Smoke-test UI verification failed", ex);
                    Shutdown(1);
                    return;
                }
                Shutdown(0);
            };
            exitTimer.Start();
        }
    }

    private static void SaveWindowSnapshot(Window win, string path)
    {
        win.UpdateLayout();
        int w = Math.Max(1, (int)Math.Ceiling(win.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(win.ActualHeight));
        if (w <= 1 || h <= 1) return;

        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
            w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var vb = new System.Windows.Media.VisualBrush(win);
            dc.DrawRectangle(vb, null, new Rect(0, 0, w, h));
        }
        rtb.Render(dv);

        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var fs = System.IO.File.Create(path);
        encoder.Save(fs);
    }

    private static void TryFocusExistingCaesarInstance()
    {
        try
        {
            int ownPid = Environment.ProcessId;
            foreach (var proc in Process.GetProcessesByName("Caesar"))
            {
                if (proc.Id == ownPid) continue;
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    Win32Api.ForceForegroundWindow(proc.MainWindowHandle);
                    return;
                }
            }
        }
        catch { }

        System.Windows.MessageBox.Show(
            "Caesar is already running (check your system tray or press Ctrl+Shift+Space).",
            "Caesar",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "Caesar — Real-Time Desktop AI Co-Pilot",
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true
        };

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Show / Restore Control Bar", null, (_, _) =>
        {
            Dispatcher.BeginInvoke(() => _pillWindow?.RestoreFromTrayOrMinimize());
        });
        menu.Items.Add("Minimize Control Bar", null, (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_pillWindow is not null)
                    _pillWindow.WindowState = WindowState.Minimized;
            });
        });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit Caesar", null, (_, _) =>
        {
            Dispatcher.BeginInvoke(() => Shutdown(0));
        });

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_pillWindow is null) return;
                if (_pillWindow.IsVisible && _pillWindow.WindowState != WindowState.Minimized)
                    _pillWindow.WindowState = WindowState.Minimized;
                else
                    _pillWindow.RestoreFromTrayOrMinimize();
            });
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isShuttingDown = true;
        CaesarLogger.Info($"Caesar exiting (pid={Environment.ProcessId}).");

        if (_trayIcon is not null)
        {
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            catch { }
            _trayIcon = null;
        }

        try { _overlayWindow?.Close(); } catch { }
        _overlayWindow = null;

        var orch = _orchestrator;
        _orchestrator = null;
        if (orch is not null)
        {
            // Run async disposal off the WPF UI thread with a hard timeout so shutdown can NEVER deadlock!
            try
            {
                Task.Run(async () =>
                {
                    try { await orch.DisposeAsync(); } catch { }
                }).Wait(TimeSpan.FromMilliseconds(1500));
            }
            catch { }
        }

        if (_singleInstanceMutex is not null)
        {
            if (_ownsMutex)
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }
}
