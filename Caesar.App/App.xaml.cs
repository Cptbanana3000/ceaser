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
        _orchestrator.OverlayAnnotationRequested += ann => _overlayWindow?.AddAnnotation(ann);
        _orchestrator.OverlayClearRequested += () => _overlayWindow?.ClearAnnotations();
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
            // Verify live overlay + pill initialization cleanly then exit with code 0.
            _overlayWindow.AddAnnotation(new OverlayAnnotation
            {
                Shape = AnnotationShape.Circle,
                X = 500,
                Y = 500,
                Label = "Smoke Test OK",
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(2)
            });

            var exitTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1200)
            };
            exitTimer.Tick += (_, _) =>
            {
                exitTimer.Stop();
                Shutdown(0);
            };
            exitTimer.Start();
        }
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
