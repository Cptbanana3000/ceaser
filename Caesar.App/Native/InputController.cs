using System.Runtime.InteropServices;

namespace Caesar.App.Native;

public sealed record ClickOutcome(
    bool Success,
    int PixelX,
    int PixelY,
    int ActualCursorX,
    int ActualCursorY,
    string TargetWindowTitle,
    string TargetProcessName,
    string Message);

/// <summary>
/// DPI-aware Win32 SendInput controller mapping normalized [0..1000] coordinates
/// across single or multi-monitor virtual desktops, with post-click verification.
/// </summary>
public sealed class InputController
{
    public const long CaesarExtraInfoTag = 0x46524545; // 'FREE'

    public static (int PixelX, int PixelY) NormalizedToVirtualPixel(double normX, double normY, Win32Api.RECT virtualBounds)
    {
        var clampedX = Math.Clamp(normX, 0.0, 1000.0);
        var clampedY = Math.Clamp(normY, 0.0, 1000.0);

        int px = virtualBounds.Left + (int)Math.Round((clampedX / 1000.0) * Math.Max(1, virtualBounds.Width - 1));
        int py = virtualBounds.Top + (int)Math.Round((clampedY / 1000.0) * Math.Max(1, virtualBounds.Height - 1));
        return (px, py);
    }

    public static (int AbsX, int AbsY) VirtualPixelToAbsolute65535(int pixelX, int pixelY, Win32Api.RECT virtualBounds)
    {
        double nx = (double)(pixelX - virtualBounds.Left) / Math.Max(1, virtualBounds.Width - 1);
        double ny = (double)(pixelY - virtualBounds.Top) / Math.Max(1, virtualBounds.Height - 1);
        int absX = (int)Math.Round(Math.Clamp(nx, 0.0, 1.0) * 65535.0);
        int absY = (int)Math.Round(Math.Clamp(ny, 0.0, 1.0) * 65535.0);
        return (absX, absY);
    }

    public void MoveMouseNormalized(double normX, double normY)
    {
        var bounds = Win32Api.GetVirtualScreenBounds();
        var (px, py) = NormalizedToVirtualPixel(normX, normY, bounds);
        MoveMouseAbsolute(px, py, bounds);
    }

    public async Task<ClickOutcome> ClickNormalizedAsync(
        double normX,
        double normY,
        string button = "left",
        int clickCount = 1,
        Func<bool, Task>? setOwnUiClickThrough = null,
        CancellationToken ct = default)
    {
        var bounds = Win32Api.GetVirtualScreenBounds();
        var (px, py) = NormalizedToVirtualPixel(normX, normY, bounds);

        // If our own floating pill happens to overlap (px, py), temporarily make it click-through
        // so Caesar NEVER intercepts its own clicks!
        bool temporarilyPassedThrough = false;
        var ownPid = (uint)Environment.ProcessId;
        var rootAtPoint = Win32Api.GetRootWindowAtPoint(px, py);
        if (rootAtPoint != IntPtr.Zero)
        {
            Win32Api.GetWindowThreadProcessId(rootAtPoint, out uint hitPid);
            if (hitPid == ownPid && setOwnUiClickThrough is not null)
            {
                await setOwnUiClickThrough(true);
                temporarilyPassedThrough = true;
                await Task.Delay(15, ct);
                rootAtPoint = Win32Api.GetRootWindowAtPoint(px, py);
            }
        }

        try
        {
            // Activate target window under the click point if it isn't already foreground,
            // preventing the first click from being eaten as a focus-only click in browsers/Electron apps.
            string targetTitle = string.Empty;
            string targetProc = string.Empty;
            if (rootAtPoint != IntPtr.Zero)
            {
                targetTitle = Win32Api.GetWindowTitle(rootAtPoint);
                Win32Api.GetWindowThreadProcessId(rootAtPoint, out uint targetPid);
                targetProc = Win32Api.GetProcessNameSafe(targetPid);

                if (targetPid != ownPid && Win32Api.GetForegroundWindow() != rootAtPoint)
                {
                    Win32Api.ForceForegroundWindow(rootAtPoint);
                    await Task.Delay(25, ct);
                }
            }

            // Dual positioning (SetCursorPos + absolute SendInput) guarantees reliable hover in Chromium/WPF/Blender.
            Win32Api.SetCursorPos(px, py);
            uint moveSent = MoveMouseAbsolute(px, py, bounds);
            await Task.Delay(18, ct);

            var (downFlag, upFlag) = GetButtonFlags(button);
            int count = Math.Clamp(clickCount, 1, 3);
            uint totalSent = moveSent;

            for (int i = 0; i < count; i++)
            {
                totalSent += SendMouseFlagsAtAbsolute(downFlag, px, py, bounds);
                await Task.Delay(18, ct);
                totalSent += SendMouseFlagsAtAbsolute(upFlag, px, py, bounds);
                if (i + 1 < count)
                    await Task.Delay(45, ct);
            }

            Win32Api.GetCursorPos(out var actualPt);
            if (totalSent == 0)
            {
                return new ClickOutcome(
                    false, px, py, actualPt.X, actualPt.Y, targetTitle, targetProc,
                    $"Windows blocked SendInput at ({px},{py}) on '{targetTitle}' ({targetProc}). Target app may be running as Administrator (UIPI).");
            }

            return new ClickOutcome(
                true, px, py, actualPt.X, actualPt.Y, targetTitle, targetProc,
                $"Clicked ({normX:0},{normY:0}) [px {actualPt.X},{actualPt.Y}] {button} x{count} on '{targetTitle}' ({targetProc}).");
        }
        finally
        {
            if (temporarilyPassedThrough && setOwnUiClickThrough is not null)
            {
                await Task.Delay(15, ct);
                await setOwnUiClickThrough(false);
            }
        }
    }

    public async Task DragNormalizedAsync(
        double startX,
        double startY,
        double endX,
        double endY,
        string button = "left",
        int steps = 16,
        CancellationToken ct = default)
    {
        var bounds = Win32Api.GetVirtualScreenBounds();
        var (sx, sy) = NormalizedToVirtualPixel(startX, startY, bounds);
        var (ex, ey) = NormalizedToVirtualPixel(endX, endY, bounds);
        var (downFlag, upFlag) = GetButtonFlags(button);

        Win32Api.SetCursorPos(sx, sy);
        MoveMouseAbsolute(sx, sy, bounds);
        await Task.Delay(20, ct);
        SendMouseFlagsAtAbsolute(downFlag, sx, sy, bounds);
        await Task.Delay(25, ct);

        int clampedSteps = Math.Clamp(steps, 4, 60);
        for (int i = 1; i <= clampedSteps; i++)
        {
            double t = (double)i / clampedSteps;
            int cx = (int)Math.Round(sx + (ex - sx) * t);
            int cy = (int)Math.Round(sy + (ey - sy) * t);
            MoveMouseAbsolute(cx, cy, bounds);
            await Task.Delay(8, ct);
        }

        await Task.Delay(18, ct);
        SendMouseFlagsAtAbsolute(upFlag, ex, ey, bounds);
    }

    public async Task ScrollNormalizedAsync(
        double normX,
        double normY,
        int deltaX = 0,
        int deltaY = -3,
        CancellationToken ct = default)
    {
        var bounds = Win32Api.GetVirtualScreenBounds();
        var (px, py) = NormalizedToVirtualPixel(normX, normY, bounds);
        Win32Api.SetCursorPos(px, py);
        MoveMouseAbsolute(px, py, bounds);
        await Task.Delay(15, ct);

        if (deltaY != 0)
        {
            SendWheel(Win32Api.MOUSEEVENTF_WHEEL, deltaY * 120);
        }
        if (deltaX != 0)
        {
            SendWheel(Win32Api.MOUSEEVENTF_HWHEEL, deltaX * 120);
        }
    }

    public async Task TypeTextAsync(string text, bool pressEnter = false, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(text))
        {
            foreach (char ch in text)
            {
                ct.ThrowIfCancellationRequested();
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    SendVirtualKey(0x0D, false);
                    SendVirtualKey(0x0D, true);
                }
                else
                {
                    SendUnicodeChar(ch);
                }
                await Task.Delay(4, ct);
            }
        }

        if (pressEnter)
        {
            await Task.Delay(12, ct);
            SendVirtualKey(0x0D, false);
            await Task.Delay(10, ct);
            SendVirtualKey(0x0D, true);
        }
    }

    public async Task PressHotkeyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var vks = new List<ushort>();
        foreach (var key in keys)
        {
            if (TryParseVirtualKey(key, out var vk))
                vks.Add(vk);
            else
                throw new ArgumentException($"Unsupported key name: '{key}'");
        }

        if (vks.Count == 0)
            throw new ArgumentException("Hotkey list cannot be empty.");

        foreach (var vk in vks)
        {
            SendVirtualKey(vk, false);
            await Task.Delay(14, ct);
        }

        // 42ms hold ensures 30/60 FPS WebGL/Unity/DirectInput game loops reliably register the keydown frame.
        await Task.Delay(42, ct);

        for (int i = vks.Count - 1; i >= 0; i--)
        {
            SendVirtualKey(vks[i], true);
            await Task.Delay(12, ct);
        }
    }

    public static bool TryParseVirtualKey(string rawKey, out ushort vk)
    {
        vk = 0;
        if (string.IsNullOrWhiteSpace(rawKey)) return false;
        var k = rawKey.Trim().ToLowerInvariant();

        if (k.Length == 1)
        {
            char c = char.ToUpperInvariant(k[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
        }

        vk = k switch
        {
            "ctrl" or "control" or "lctrl" => 0x11,
            "rctrl" => 0xA3,
            "shift" or "lshift" => 0x10,
            "rshift" => 0xA1,
            "alt" or "menu" or "lalt" => 0x12,
            "ralt" => 0xA5,
            "win" or "lwin" or "super" or "meta" or "cmd" => 0x5B,
            "rwin" => 0x5C,
            "enter" or "return" => 0x0D,
            "esc" or "escape" => 0x1B,
            "tab" => 0x09,
            "space" or "spacebar" => 0x20,
            "backspace" or "back" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" or "ins" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "up" or "arrowup" => 0x26,
            "down" or "arrowdown" => 0x28,
            "left" or "arrowleft" => 0x25,
            "right" or "arrowright" => 0x27,
            "capslock" => 0x14,
            "printscreen" or "prtsc" => 0x2C,
            "f1" => 0x70,
            "f2" => 0x71,
            "f3" => 0x72,
            "f4" => 0x73,
            "f5" => 0x74,
            "f6" => 0x75,
            "f7" => 0x76,
            "f8" => 0x77,
            "f9" => 0x78,
            "f10" => 0x79,
            "f11" => 0x7A,
            "f12" => 0x7B,
            "numpad0" or "num0" => 0x60,
            "numpad1" or "num1" => 0x61,
            "numpad2" or "num2" => 0x62,
            "numpad3" or "num3" => 0x63,
            "numpad4" or "num4" => 0x64,
            "numpad5" or "num5" => 0x65,
            "numpad6" or "num6" => 0x66,
            "numpad7" or "num7" => 0x67,
            "numpad8" or "num8" => 0x68,
            "numpad9" or "num9" => 0x69,
            "numpad." or "numdecimal" => 0x6E,
            "numpad+" or "numadd" => 0x6B,
            "numpad-" or "numsub" => 0x6D,
            "numpad/" or "numdiv" => 0x6F,
            "numpad*" or "nummul" => 0x6A,
            "-" or "minus" => 0xBD,
            "=" or "plus" or "equal" => 0xBB,
            "[" => 0xDB,
            "]" => 0xDD,
            "\\" => 0xDC,
            ";" => 0xBA,
            "'" => 0xDE,
            "," => 0xBC,
            "." => 0xBE,
            "/" => 0xBF,
            "`" or "tilde" => 0xC0,
            _ => 0
        };

        return vk != 0;
    }

    private static (uint Down, uint Up) GetButtonFlags(string button) =>
        button.Trim().ToLowerInvariant() switch
        {
            "right" => (Win32Api.MOUSEEVENTF_RIGHTDOWN, Win32Api.MOUSEEVENTF_RIGHTUP),
            "middle" => (Win32Api.MOUSEEVENTF_MIDDLEDOWN, Win32Api.MOUSEEVENTF_MIDDLEUP),
            _ => (Win32Api.MOUSEEVENTF_LEFTDOWN, Win32Api.MOUSEEVENTF_LEFTUP)
        };

    private static uint MoveMouseAbsolute(int pixelX, int pixelY, Win32Api.RECT virtualBounds)
    {
        var (absX, absY) = VirtualPixelToAbsolute65535(pixelX, pixelY, virtualBounds);
        var input = new Win32Api.INPUT
        {
            type = Win32Api.INPUT_MOUSE,
            U = new Win32Api.InputUnion
            {
                mi = new Win32Api.MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    dwFlags = Win32Api.MOUSEEVENTF_MOVE | Win32Api.MOUSEEVENTF_ABSOLUTE | Win32Api.MOUSEEVENTF_VIRTUALDESK,
                    dwExtraInfo = (IntPtr)CaesarExtraInfoTag
                }
            }
        };
        return Win32Api.SendInput(1, new[] { input }, Marshal.SizeOf<Win32Api.INPUT>());
    }

    private static uint SendMouseFlagsAtAbsolute(uint buttonFlag, int pixelX, int pixelY, Win32Api.RECT virtualBounds)
    {
        var (absX, absY) = VirtualPixelToAbsolute65535(pixelX, pixelY, virtualBounds);
        var input = new Win32Api.INPUT
        {
            type = Win32Api.INPUT_MOUSE,
            U = new Win32Api.InputUnion
            {
                mi = new Win32Api.MOUSEINPUT
                {
                    dx = absX,
                    dy = absY,
                    dwFlags = buttonFlag | Win32Api.MOUSEEVENTF_ABSOLUTE | Win32Api.MOUSEEVENTF_VIRTUALDESK,
                    dwExtraInfo = (IntPtr)CaesarExtraInfoTag
                }
            }
        };
        return Win32Api.SendInput(1, new[] { input }, Marshal.SizeOf<Win32Api.INPUT>());
    }

    private static void SendWheel(uint flag, int delta)
    {
        var input = new Win32Api.INPUT
        {
            type = Win32Api.INPUT_MOUSE,
            U = new Win32Api.InputUnion
            {
                mi = new Win32Api.MOUSEINPUT
                {
                    mouseData = delta,
                    dwFlags = flag,
                    dwExtraInfo = (IntPtr)CaesarExtraInfoTag
                }
            }
        };
        Win32Api.SendInput(1, new[] { input }, Marshal.SizeOf<Win32Api.INPUT>());
    }

    private static void SendUnicodeChar(char c)
    {
        var inputs = new[]
        {
            new Win32Api.INPUT
            {
                type = Win32Api.INPUT_KEYBOARD,
                U = new Win32Api.InputUnion
                {
                    ki = new Win32Api.KEYBDINPUT { wVk = 0, wScan = c, dwFlags = Win32Api.KEYEVENTF_UNICODE }
                }
            },
            new Win32Api.INPUT
            {
                type = Win32Api.INPUT_KEYBOARD,
                U = new Win32Api.InputUnion
                {
                    ki = new Win32Api.KEYBDINPUT { wVk = 0, wScan = c, dwFlags = Win32Api.KEYEVENTF_UNICODE | Win32Api.KEYEVENTF_KEYUP }
                }
            }
        };
        Win32Api.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32Api.INPUT>());
    }

    private static void SendVirtualKey(ushort vk, bool keyUp)
    {
        uint flags = keyUp ? Win32Api.KEYEVENTF_KEYUP : 0;
        if (IsExtendedKey(vk))
            flags |= Win32Api.KEYEVENTF_EXTENDEDKEY;

        // Populate hardware scan code (wScan) + CaesarExtraInfoTag so HTML5/WebGL/Unity/DirectInput
        // games recognize arrow keys & WASD reliably and Caesar's safety hook identifies injected keys.
        ushort scanCode = (ushort)Win32Api.MapVirtualKeyW(vk, Win32Api.MAPVK_VK_TO_VSC);

        var input = new Win32Api.INPUT
        {
            type = Win32Api.INPUT_KEYBOARD,
            U = new Win32Api.InputUnion
            {
                ki = new Win32Api.KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scanCode,
                    dwFlags = flags,
                    dwExtraInfo = (IntPtr)CaesarExtraInfoTag
                }
            }
        };
        Win32Api.SendInput(1, new[] { input }, Marshal.SizeOf<Win32Api.INPUT>());
    }

    private static bool IsExtendedKey(ushort vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28
            or 0x2D or 0x2E or 0x5B or 0x5C or 0xA3 or 0xA5 or 0x6F;
}
