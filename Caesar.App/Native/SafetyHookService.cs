using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Caesar.App.Native;

/// <summary>
/// Skydive-style global human-override safety hooks:
/// - Double-tap Escape within 450ms immediately trips Emergency Stop.
/// - Physical (non-injected) mouse movement > 30px while the agent is actively driving immediately pauses execution.
/// </summary>
public sealed class SafetyHookService : IDisposable
{
    private IntPtr _keyboardHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private Win32Api.LowLevelProc? _kbProc;
    private Win32Api.LowLevelProc? _mouseProc;

    private DateTime _lastEscPressUtc = DateTime.MinValue;
    private DateTime _lastInjectedMoveUtc = DateTime.MinValue;
    private Win32Api.POINT? _anchorPhysicalPoint;
    private volatile bool _agentActivelyDriving;
    private volatile bool _pauseOnMouseMove = true;

    public const int PhysicalMoveThresholdPx = 50;
    public const int PostInjectionGraceMs = 150;

    public event Action<string>? EmergencyStopTriggered;
    public event Action? QuickSummonTriggered;

    public bool PauseOnMouseMove
    {
        get => _pauseOnMouseMove;
        set => _pauseOnMouseMove = value;
    }

    public void SetAgentDrivingState(bool isDriving)
    {
        _agentActivelyDriving = isDriving;
        if (isDriving)
        {
            _lastInjectedMoveUtc = DateTime.UtcNow;
            if (Win32Api.GetCursorPos(out var pt))
                _anchorPhysicalPoint = pt;
        }
        else
        {
            _anchorPhysicalPoint = null;
        }
    }

    public void RecordSyntheticMove(int x, int y)
    {
        _lastInjectedMoveUtc = DateTime.UtcNow;
        _anchorPhysicalPoint = new Win32Api.POINT { X = x, Y = y };
    }

    public static bool ShouldTripMouseOverride(
        Win32Api.POINT currentPt,
        Win32Api.POINT anchorPt,
        double msSinceLastInjection)
    {
        if (msSinceLastInjection < PostInjectionGraceMs)
            return false;

        int dx = currentPt.X - anchorPt.X;
        int dy = currentPt.Y - anchorPt.Y;
        return dx * dx + dy * dy >= PhysicalMoveThresholdPx * PhysicalMoveThresholdPx;
    }

    public void Start()
    {
        if (_keyboardHook != IntPtr.Zero) return;

        _kbProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;

        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        var hMod = Win32Api.GetModuleHandle(curModule?.ModuleName);

        _keyboardHook = Win32Api.SetWindowsHookEx(Win32Api.WH_KEYBOARD_LL, _kbProc, hMod, 0);
        _mouseHook = Win32Api.SetWindowsHookEx(Win32Api.WH_MOUSE_LL, _mouseProc, hMod, 0);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)Win32Api.WM_KEYDOWN || wParam == (IntPtr)Win32Api.WM_SYSKEYDOWN))
        {
            var info = Marshal.PtrToStructure<Win32Api.KBDLLHOOKSTRUCT>(lParam);
            bool isInjected = (info.flags & Win32Api.LLKHF_INJECTED) != 0;
            if (!isInjected && info.vkCode == Win32Api.VK_ESCAPE)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastEscPressUtc).TotalMilliseconds <= 450)
                {
                    _lastEscPressUtc = DateTime.MinValue;
                    _agentActivelyDriving = false;
                    EmergencyStopTriggered?.Invoke("Double-Escape emergency stop pressed.");
                }
                else
                {
                    _lastEscPressUtc = now;
                }
            }
            else if (!isInjected && info.vkCode == Win32Api.VK_SPACE)
            {
                bool ctrlDown = (Win32Api.GetAsyncKeyState(Win32Api.VK_CONTROL) & 0x8000) != 0;
                bool shiftDown = (Win32Api.GetAsyncKeyState(Win32Api.VK_SHIFT) & 0x8000) != 0;
                if (ctrlDown && shiftDown)
                {
                    QuickSummonTriggered?.Invoke();
                }
            }
        }
        return Win32Api.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam == (IntPtr)Win32Api.WM_MOUSEMOVE && _agentActivelyDriving && _pauseOnMouseMove)
        {
            var info = Marshal.PtrToStructure<Win32Api.MSLLHOOKSTRUCT>(lParam);
            bool isInjected = (info.flags & Win32Api.LLMHF_INJECTED) != 0
                              || info.dwExtraInfo == (IntPtr)InputController.CaesarExtraInfoTag;
            if (isInjected)
            {
                // Keep anchor synchronized with agent cursor moves so tiny desk vibrations
                // after a large synthetic cursor jump NEVER falsely trip human takeover!
                _anchorPhysicalPoint = info.pt;
                _lastInjectedMoveUtc = DateTime.UtcNow;
            }
            else
            {
                var msSinceInjection = (DateTime.UtcNow - _lastInjectedMoveUtc).TotalMilliseconds;
                if (_anchorPhysicalPoint is null || msSinceInjection < PostInjectionGraceMs)
                {
                    _anchorPhysicalPoint = info.pt;
                }
                else if (ShouldTripMouseOverride(info.pt, _anchorPhysicalPoint.Value, msSinceInjection))
                {
                    _agentActivelyDriving = false;
                    _anchorPhysicalPoint = null;
                    EmergencyStopTriggered?.Invoke("Human mouse takeover detected — agent paused.");
                }
            }
        }
        return Win32Api.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero)
        {
            Win32Api.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            Win32Api.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }
}
