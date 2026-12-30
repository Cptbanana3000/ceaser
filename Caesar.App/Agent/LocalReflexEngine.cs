using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Caesar.App.Models;

namespace Caesar.App.Agent;

public sealed record ReflexRunResult(
    bool Ok,
    long ElapsedMs,
    double AvgFps,
    int ActionCount,
    string StopReason,
    IReadOnlyList<string> TelemetryTail,
    string? Error,
    byte[]? FlightRecorderJpeg = null);

/// <summary>
/// Caesar's System-0 Real-Time Local Reflex Engine (30-60 FPS, ~15-25ms loop latency, ZERO cloud calls per frame).
/// System 2 (Coach) writes & tunes a short pure-Python+NumPy reflex script using the built-in `caesar_rt` module
/// (fast Win32 BitBlt/StretchBlt ROI capture + hardware-scancode SendInput keys/swipes + instant kill switch).
/// </summary>
public sealed class LocalReflexEngine
{
    private readonly string _reflexDir;
    private readonly LocalPythonSandbox _pythonLocator;

    public LocalReflexEngine(LocalPythonSandbox? pythonLocator = null)
    {
        _reflexDir = Path.Combine(Path.GetTempPath(), "CaesarReflex");
        _pythonLocator = pythonLocator ?? new LocalPythonSandbox();
    }

    public static (bool IsSafe, string? Violation) ValidateReflexCode(string code)
    {
        // Reuse the strict computation sandbox guard: reflex scripts CANNOT import ctypes, subprocess,
        // socket, urllib, shutil, write files, or call eval/exec. All screen capture & input MUST go
        // through the trusted `caesar_rt` bridge module.
        return LocalPythonSandbox.ValidateCodeSafety(code);
    }

    public async Task<ReflexRunResult> RunAsync(
        string name,
        string code,
        int durationSec = 18,
        Func<bool>? isPausedByHuman = null,
        Action<string>? onLiveStatus = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var (isSafe, violation) = ValidateReflexCode(code);
        if (!isSafe)
        {
            sw.Stop();
            return new ReflexRunResult(false, sw.ElapsedMilliseconds, 0, 0, "blocked_unsafe", Array.Empty<string>(), violation);
        }

        var pythonExe = _pythonLocator.ResolvePythonExecutable();
        if (string.IsNullOrWhiteSpace(pythonExe))
        {
            sw.Stop();
            return new ReflexRunResult(false, sw.ElapsedMilliseconds, 0, 0, "no_python", Array.Empty<string>(), "Python 3 executable not found.");
        }

        Directory.CreateDirectory(_reflexDir);
        await EnsureRuntimeBridgeWrittenAsync(ct);

        int clampedDuration = Math.Clamp(durationSec, 2, 60);
        var runId = Guid.NewGuid().ToString("N")[..10];
        var stopFile = Path.Combine(_reflexDir, $"stop_{runId}.flag");
        var replayFile = Path.Combine(_reflexDir, $"replay_{runId}.jpg");
        var scriptPath = Path.Combine(_reflexDir, $"reflex_{runId}.py");

        // Trusted bootstrap: keeps Python -I -B isolation while allowing ONLY `caesar_rt` from _reflexDir.
        var wrapped = new StringBuilder();
        wrapped.AppendLine("import sys");
        wrapped.AppendLine($"sys.path.insert(0, r'''{_reflexDir}''')");
        wrapped.AppendLine("import caesar_rt as _crt");
        wrapped.AppendLine($"_crt._configure(duration_sec={clampedDuration}, stop_file=r'''{stopFile}''', replay_file=r'''{replayFile}''')");
        wrapped.AppendLine();
        wrapped.AppendLine(code);

        var telemetry = new List<string>();
        var telemetryLock = new object();
        double lastFps = 0;
        int totalActions = 0;
        string stopReason = "completed";

        try
        {
            await File.WriteAllTextAsync(scriptPath, wrapped.ToString(), new UTF8Encoding(false), ct);

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = $"-I -B -u \"{scriptPath}\"",
                WorkingDirectory = _reflexDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                sw.Stop();
                return new ReflexRunResult(false, sw.ElapsedMilliseconds, 0, 0, "start_failed", Array.Empty<string>(), "Failed to launch reflex process.");
            }

            var stderrBuf = new StringBuilder();
            var statRegex = new Regex(@"fps=([0-9.]+)\s+actions=(\d+)", RegexOptions.Compiled);

            var stdoutTask = Task.Run(async () =>
            {
                try
                {
                    while (await proc.StandardOutput.ReadLineAsync() is { } line)
                    {
                        var trimmed = line.Trim();
                        if (string.IsNullOrEmpty(trimmed)) continue;

                        if (trimmed.StartsWith("[RT_STAT]", StringComparison.Ordinal))
                        {
                            var m = statRegex.Match(trimmed);
                            if (m.Success)
                            {
                                double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out lastFps);
                                int.TryParse(m.Groups[2].Value, out totalActions);
                                onLiveStatus?.Invoke($"Reflex · {name} · {lastFps:0} FPS · {totalActions} acts");
                            }
                        }
                        else if (trimmed.StartsWith("STOP_REASON:", StringComparison.OrdinalIgnoreCase))
                        {
                            stopReason = trimmed["STOP_REASON:".Length..].Trim();
                        }

                        lock (telemetryLock)
                        {
                            telemetry.Add(trimmed);
                            if (telemetry.Count > 24) telemetry.RemoveAt(0);
                        }
                    }
                }
                catch { }
            });

            var stderrTask = Task.Run(async () =>
            {
                try
                {
                    var err = await proc.StandardError.ReadToEndAsync();
                    if (!string.IsNullOrWhiteSpace(err))
                        stderrBuf.Append(err.Trim());
                }
                catch { }
            });

            // Hard safety watchdog: duration + 4s grace, plus 50ms check for cancellation or human override!
            int hardTimeoutMs = (clampedDuration + 4) * 1000;
            bool killedForOverride = false;
            bool killedForCancel = false;

            while (!proc.HasExited)
            {
                if (ct.IsCancellationRequested)
                {
                    killedForCancel = true;
                    stopReason = "cancelled";
                    SignalAndKill(proc, stopFile);
                    break;
                }

                if (isPausedByHuman?.Invoke() == true)
                {
                    killedForOverride = true;
                    stopReason = "human_override";
                    SignalAndKill(proc, stopFile);
                    break;
                }

                if (sw.ElapsedMilliseconds > hardTimeoutMs)
                {
                    stopReason = "timeout";
                    SignalAndKill(proc, stopFile);
                    break;
                }

                await Task.Delay(50);
            }

            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(1.5)); } catch { }
            sw.Stop();

            var stderr = stderrBuf.ToString();
            if (stderr.Length > 1200) stderr = stderr[..1200] + "\n...[truncated]";

            bool ok = !killedForCancel && !killedForOverride && proc.ExitCode == 0;
            if (!ok && string.IsNullOrWhiteSpace(stderr) && !killedForCancel && !killedForOverride)
                stderr = $"Reflex exited with code {proc.ExitCode}";

            List<string> tail;
            lock (telemetryLock) { tail = telemetry.TakeLast(16).ToList(); }

            byte[]? replayJpeg = null;
            try
            {
                if (File.Exists(replayFile))
                    replayJpeg = await File.ReadAllBytesAsync(replayFile, CancellationToken.None);
            }
            catch { }

            CaesarLogger.Info($"ReflexEngine '{name}': ok={ok} ms={sw.ElapsedMilliseconds} fps={lastFps:0.0} actions={totalActions} reason={stopReason} replayBytes={replayJpeg?.Length ?? 0}");
            return new ReflexRunResult(ok, sw.ElapsedMilliseconds, lastFps, totalActions, stopReason, tail, ok ? null : stderr, replayJpeg);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ReflexRunResult(false, sw.ElapsedMilliseconds, lastFps, totalActions, "exception", telemetry, ex.Message);
        }
        finally
        {
            try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { }
            try { if (File.Exists(stopFile)) File.Delete(stopFile); } catch { }
            try { if (File.Exists(replayFile)) File.Delete(replayFile); } catch { }
        }
    }

    private static void SignalAndKill(Process proc, string stopFile)
    {
        try { File.WriteAllText(stopFile, "stop"); } catch { }
        try
        {
            if (!proc.WaitForExit(180))
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private async Task EnsureRuntimeBridgeWrittenAsync(CancellationToken ct)
    {
        var bridgePath = Path.Combine(_reflexDir, "caesar_rt.py");
        await File.WriteAllTextAsync(bridgePath, CaesarRtPythonBridge, new UTF8Encoding(false), ct);
    }

    /// <summary>
    /// Trusted native Win32/GDI + SendInput real-time runtime library exposed to System-0 reflex scripts.
    /// Achieves 30-100+ FPS ROI capture (~3-8ms/frame via StretchBlt+GetDIBits) and <1ms hardware-scancode input,
    /// tagged with CaesarExtraInfoTag (0x46524545) so Caesar's safety hook distinguishes agent vs human input.
    /// </summary>
    public const string CaesarRtPythonBridge = """"
import atexit
import collections
import ctypes
from ctypes import wintypes
import os
import time
import numpy as np

# Enable Per-Monitor V2 DPI awareness so virtual desktop coordinates match Caesar 1:1 on scaled displays.
try:
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        pass

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32

CAESAR_EXTRA_INFO = 0x46524545
INPUT_MOUSE = 0
INPUT_KEYBOARD = 1

MOUSEEVENTF_MOVE = 0x0001
MOUSEEVENTF_LEFTDOWN = 0x0002
MOUSEEVENTF_LEFTUP = 0x0004
MOUSEEVENTF_RIGHTDOWN = 0x0008
MOUSEEVENTF_RIGHTUP = 0x0010
MOUSEEVENTF_VIRTUALDESK = 0x4000
MOUSEEVENTF_ABSOLUTE = 0x8000

KEYEVENTF_EXTENDEDKEY = 0x0001
KEYEVENTF_KEYUP = 0x0002
MAPVK_VK_TO_VSC = 0

SM_XVIRTUALSCREEN = 76
SM_YVIRTUALSCREEN = 77
SM_CXVIRTUALSCREEN = 78
SM_CYVIRTUALSCREEN = 79

SRCCOPY = 0x00CC0020
COLORONCOLOR = 3
DIB_RGB_COLORS = 0
BI_RGB = 0

ULONG_PTR = ctypes.c_uint64 if ctypes.sizeof(ctypes.c_void_p) == 8 else ctypes.c_uint32


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [
        ("dx", wintypes.LONG),
        ("dy", wintypes.LONG),
        ("mouseData", wintypes.DWORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ULONG_PTR),
    ]


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [
        ("wVk", wintypes.WORD),
        ("wScan", wintypes.WORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ULONG_PTR),
    ]


class HARDWAREINPUT(ctypes.Structure):
    _fields_ = [
        ("uMsg", wintypes.DWORD),
        ("wParamL", wintypes.WORD),
        ("wParamH", wintypes.WORD),
    ]


class _INPUTUNION(ctypes.Union):
    _fields_ = [("mi", MOUSEINPUT), ("ki", KEYBDINPUT), ("hi", HARDWAREINPUT)]


class INPUT(ctypes.Structure):
    _fields_ = [("type", wintypes.DWORD), ("union", _INPUTUNION)]


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [
        ("biSize", wintypes.DWORD),
        ("biWidth", wintypes.LONG),
        ("biHeight", wintypes.LONG),
        ("biPlanes", wintypes.WORD),
        ("biBitCount", wintypes.WORD),
        ("biCompression", wintypes.DWORD),
        ("biSizeImage", wintypes.DWORD),
        ("biXPelsPerMeter", wintypes.LONG),
        ("biYPelsPerMeter", wintypes.LONG),
        ("biClrUsed", wintypes.DWORD),
        ("biClrImportant", wintypes.DWORD),
    ]


class BITMAPINFO(ctypes.Structure):
    _fields_ = [("bmiHeader", BITMAPINFOHEADER), ("bmiColors", wintypes.DWORD * 3)]


user32.SendInput.argtypes = (wintypes.UINT, ctypes.POINTER(INPUT), ctypes.c_int)
user32.SendInput.restype = wintypes.UINT
user32.MapVirtualKeyW.argtypes = (wintypes.UINT, wintypes.UINT)
user32.MapVirtualKeyW.restype = wintypes.UINT
user32.GetAsyncKeyState.argtypes = (ctypes.c_int,)
user32.GetAsyncKeyState.restype = ctypes.c_short
user32.GetDC.argtypes = (wintypes.HWND,)
user32.GetDC.restype = wintypes.HDC
user32.ReleaseDC.argtypes = (wintypes.HWND, wintypes.HDC)
user32.ReleaseDC.restype = ctypes.c_int

gdi32.CreateCompatibleDC.argtypes = (wintypes.HDC,)
gdi32.CreateCompatibleDC.restype = wintypes.HDC
gdi32.CreateCompatibleBitmap.argtypes = (wintypes.HDC, ctypes.c_int, ctypes.c_int)
gdi32.CreateCompatibleBitmap.restype = wintypes.HBITMAP
gdi32.SelectObject.argtypes = (wintypes.HDC, wintypes.HGDIOBJ)
gdi32.SelectObject.restype = wintypes.HGDIOBJ
gdi32.DeleteObject.argtypes = (wintypes.HGDIOBJ,)
gdi32.DeleteObject.restype = wintypes.BOOL
gdi32.DeleteDC.argtypes = (wintypes.HDC,)
gdi32.DeleteDC.restype = wintypes.BOOL
gdi32.SetStretchBltMode.argtypes = (wintypes.HDC, ctypes.c_int)
gdi32.SetStretchBltMode.restype = ctypes.c_int
gdi32.StretchBlt.argtypes = (
    wintypes.HDC, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int,
    wintypes.HDC, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.DWORD
)
gdi32.StretchBlt.restype = wintypes.BOOL
gdi32.GetDIBits.argtypes = (
    wintypes.HDC, wintypes.HBITMAP, wintypes.UINT, wintypes.UINT,
    ctypes.c_void_p, ctypes.POINTER(BITMAPINFO), wintypes.UINT
)
gdi32.GetDIBits.restype = ctypes.c_int

_VK_MAP = {
    "up": 0x26, "arrowup": 0x26,
    "down": 0x28, "arrowdown": 0x28,
    "left": 0x25, "arrowleft": 0x25,
    "right": 0x27, "arrowright": 0x27,
    "space": 0x20, "spacebar": 0x20,
    "enter": 0x0D, "return": 0x0D,
    "esc": 0x1B, "escape": 0x1B,
    "tab": 0x09, "shift": 0x10, "ctrl": 0x11, "alt": 0x12,
    "backspace": 0x08, "delete": 0x2E,
}
_EXTENDED_VKS = {0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0xA3, 0xA5, 0x6F}

_start_time = time.perf_counter()
_deadline = _start_time + 15.0
_stop_file = None
_replay_file = None
_held_vks = set()
_action_count = 0
_frame_count = 0
_last_stat_time = _start_time
_gdi_cache = {}
_ring = collections.deque(maxlen=120)
_last_ring_t = 0.0
_last_action_label = "init"
_primary_roi_area = 0


def _configure(duration_sec=18, stop_file=None, replay_file=None):
    global _start_time, _deadline, _stop_file, _replay_file, _last_stat_time
    _start_time = time.perf_counter()
    _deadline = _start_time + max(1.0, float(duration_sec))
    _stop_file = stop_file
    _replay_file = replay_file
    _last_stat_time = _start_time


def _virtual_bounds():
    l = user32.GetSystemMetrics(SM_XVIRTUALSCREEN)
    t = user32.GetSystemMetrics(SM_YVIRTUALSCREEN)
    w = user32.GetSystemMetrics(SM_CXVIRTUALSCREEN)
    h = user32.GetSystemMetrics(SM_CYVIRTUALSCREEN)
    if w <= 0 or h <= 0:
        return (0, 0, 1920, 1080)
    return (l, t, w, h)


def _norm_to_px(nx, ny):
    vl, vt, vw, vh = _virtual_bounds()
    px = vl + int(round(max(0.0, min(1000.0, float(nx))) / 1000.0 * max(1, vw - 1)))
    py = vt + int(round(max(0.0, min(1000.0, float(ny))) / 1000.0 * max(1, vh - 1)))
    return px, py


def _px_to_abs65535(px, py):
    vl, vt, vw, vh = _virtual_bounds()
    ax = int(round(max(0.0, min(1.0, (px - vl) / max(1, vw - 1))) * 65535.0))
    ay = int(round(max(0.0, min(1.0, (py - vt) / max(1, vh - 1))) * 65535.0))
    return ax, ay


def _resolve_vk(key):
    k = str(key).strip().lower()
    if k in _VK_MAP:
        return _VK_MAP[k]
    if len(k) == 1:
        c = k.upper()
        if ("A" <= c <= "Z") or ("0" <= c <= "9"):
            return ord(c)
    raise ValueError(f"Unsupported key: {key}")


def _send_vk(vk, key_up=False):
    flags = KEYEVENTF_KEYUP if key_up else 0
    if vk in _EXTENDED_VKS:
        flags |= KEYEVENTF_EXTENDEDKEY
    scan = user32.MapVirtualKeyW(vk, MAPVK_VK_TO_VSC) & 0xFFFF
    inp = INPUT(
        type=INPUT_KEYBOARD,
        union=_INPUTUNION(
            ki=KEYBDINPUT(wVk=vk, wScan=scan, dwFlags=flags, time=0, dwExtraInfo=CAESAR_EXTRA_INFO)
        ),
    )
    user32.SendInput(1, ctypes.byref(inp), ctypes.sizeof(INPUT))


def _send_mouse(flags, px, py):
    ax, ay = _px_to_abs65535(px, py)
    inp = INPUT(
        type=INPUT_MOUSE,
        union=_INPUTUNION(
            mi=MOUSEINPUT(
                dx=ax,
                dy=ay,
                mouseData=0,
                dwFlags=flags | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                time=0,
                dwExtraInfo=CAESAR_EXTRA_INFO,
            )
        ),
    )
    user32.SendInput(1, ctypes.byref(inp), ctypes.sizeof(INPUT))


def key_down(key):
    global _action_count
    vk = _resolve_vk(key)
    _held_vks.add(vk)
    _send_vk(vk, False)
    _action_count += 1


def key_up(key):
    vk = _resolve_vk(key)
    _held_vks.discard(vk)
    _send_vk(vk, True)


def tap(key, hold_ms=42):
    """Press and release a key with hardware scan code (works in WebGL/Unity/DirectInput games)."""
    global _action_count, _last_action_label
    vk = _resolve_vk(key)
    _held_vks.add(vk)
    _send_vk(vk, False)
    time.sleep(max(0.015, min(0.25, hold_ms / 1000.0)))
    _send_vk(vk, True)
    _held_vks.discard(vk)
    _action_count += 1
    _last_action_label = f"tap({key})"


def click(nx, ny, button="left"):
    global _action_count, _last_action_label
    px, py = _norm_to_px(nx, ny)
    user32.SetCursorPos(px, py)
    _send_mouse(MOUSEEVENTF_MOVE, px, py)
    time.sleep(0.008)
    down = MOUSEEVENTF_RIGHTDOWN if button == "right" else MOUSEEVENTF_LEFTDOWN
    up = MOUSEEVENTF_RIGHTUP if button == "right" else MOUSEEVENTF_LEFTUP
    _send_mouse(down, px, py)
    time.sleep(0.018)
    _send_mouse(up, px, py)
    _action_count += 1
    _last_action_label = f"click({int(nx)},{int(ny)})"


def focus_point(nx, ny):
    click(nx, ny, "left")
    time.sleep(0.04)


def swipe(x1, y1, x2, y2, duration_ms=70, steps=6):
    """Fast normalized mouse swipe (ideal for HTML5/mobile-port games like Subway Surfers)."""
    global _action_count, _last_action_label
    sx, sy = _norm_to_px(x1, y1)
    ex, ey = _norm_to_px(x2, y2)
    user32.SetCursorPos(sx, sy)
    _send_mouse(MOUSEEVENTF_MOVE, sx, sy)
    _send_mouse(MOUSEEVENTF_LEFTDOWN, sx, sy)
    n = max(3, min(20, int(steps)))
    dt = max(0.004, (duration_ms / 1000.0) / n)
    for i in range(1, n + 1):
        t = i / n
        cx = int(round(sx + (ex - sx) * t))
        cy = int(round(sy + (ey - sy) * t))
        _send_mouse(MOUSEEVENTF_MOVE, cx, cy)
        time.sleep(dt)
    _send_mouse(MOUSEEVENTF_LEFTUP, ex, ey)
    _action_count += 1
    _last_action_label = f"swipe({int(x1)},{int(y1)}->{int(x2)},{int(y2)})"


def record_action(label):
    """Stamp a diagnostic label onto the Flight Recorder replay timeline and print telemetry."""
    global _last_action_label
    _last_action_label = str(label)[:44]
    log(f"ACT@{time.perf_counter() - _start_time:.2f}s: {_last_action_label}")


def grab_roi(left, top, right, bottom, max_width=240):
    """
    Ultra-fast Win32 StretchBlt ROI capture (~3-8ms/frame -> 60-120 FPS).
    Coordinates are normalized [0..1000]. Returns numpy uint8 array of shape (H, W, 3) in RGB order.
    """
    x1, y1 = _norm_to_px(left, top)
    x2, y2 = _norm_to_px(right, bottom)
    sw = max(8, x2 - x1)
    sh = max(8, y2 - y1)

    if max_width and sw > max_width:
        dw = int(max_width)
        dh = max(8, int(round(sh * (dw / sw))))
    else:
        dw, dh = sw, sh

    key = (dw, dh)
    entry = _gdi_cache.get(key)
    if entry is None:
        _cleanup_gdi()
        hdc_screen = user32.GetDC(None)
        hdc_mem = gdi32.CreateCompatibleDC(hdc_screen)
        hbm = gdi32.CreateCompatibleBitmap(hdc_screen, dw, dh)
        old_obj = gdi32.SelectObject(hdc_mem, hbm)
        gdi32.SetStretchBltMode(hdc_mem, COLORONCOLOR)
        bmi = BITMAPINFO()
        bmi.bmiHeader.biSize = ctypes.sizeof(BITMAPINFOHEADER)
        bmi.bmiHeader.biWidth = dw
        bmi.bmiHeader.biHeight = -dh  # top-down DIB
        bmi.bmiHeader.biPlanes = 1
        bmi.bmiHeader.biBitCount = 32
        bmi.bmiHeader.biCompression = BI_RGB
        buf = (ctypes.c_ubyte * (dw * dh * 4))()
        entry = (hdc_screen, hdc_mem, hbm, old_obj, bmi, buf)
        _gdi_cache[key] = entry

    hdc_screen, hdc_mem, hbm, _old, bmi, buf = entry
    gdi32.StretchBlt(hdc_mem, 0, 0, dw, dh, hdc_screen, x1, y1, sw, sh, SRCCOPY)
    gdi32.GetDIBits(hdc_mem, hbm, 0, dh, buf, ctypes.byref(bmi), DIB_RGB_COLORS)

    arr = np.frombuffer(buf, dtype=np.uint8).reshape((dh, dw, 4))
    # BGRA -> RGB copy (detached from reusable buffer so caller can compare previous vs current frames!)
    rgb = arr[:, :, 2::-1].copy()

    # Black-box Flight Recorder ring buffer: record primary gameplay ROI at ~10 Hz in RAM (zero disk I/O during run!)
    global _last_ring_t, _primary_roi_area
    area = dw * dh
    if area >= _primary_roi_area * 0.75 and dw >= 130:
        if area > _primary_roi_area:
            _primary_roi_area = area
        now = time.perf_counter()
        if now - _last_ring_t >= 0.10:
            _last_ring_t = now
            _ring.append((now - _start_time, rgb, _last_action_label))

    return rgb


def frame_diff(img_a, img_b):
    """Fast mean absolute pixel difference (0..255) between two RGB frames of equal shape."""
    if img_a is None or img_b is None or img_a.shape != img_b.shape:
        return 255.0
    return float(np.abs(img_a.astype(np.int16) - img_b.astype(np.int16)).mean())


def grid_features(img, rows=2, cols=3):
    """
    Splits an RGB image into an (rows x cols) grid and returns (edges, luma, sat) numpy arrays
    of shape (rows, cols) in <0.4ms. Enables height-aware obstacle discrimination (e.g., upper band
    overhead barrier -> roll/duck, lower band ground obstacle -> jump, full height -> lane switch).
    """
    h, w, _ = img.shape
    r = max(1, int(rows))
    c = max(1, int(cols))
    gray = img.mean(axis=2)
    cmax = img.max(axis=2).astype(np.float32)
    cmin = img.min(axis=2).astype(np.float32)
    sat_map = cmax - cmin

    edges = np.zeros((r, c), dtype=np.float32)
    luma = np.zeros((r, c), dtype=np.float32)
    sat = np.zeros((r, c), dtype=np.float32)

    rh = max(2, h // r)
    cw = max(2, w // c)
    for ri in range(r):
        y0 = ri * rh
        y1 = h if ri == r - 1 else (ri + 1) * rh
        for ci in range(c):
            x0 = ci * cw
            x1 = w if ci == c - 1 else (ci + 1) * cw
            patch = gray[y0:y1, x0:x1]
            dx = np.abs(np.diff(patch, axis=1)).mean() if patch.shape[1] > 1 else 0.0
            dy = np.abs(np.diff(patch, axis=0)).mean() if patch.shape[0] > 1 else 0.0
            edges[ri, ci] = float(dx + dy)
            luma[ri, ci] = float(patch.mean())
            sat[ri, ci] = float(sat_map[y0:y1, x0:x1].mean())
    return edges, luma, sat


def perspective_grid(img, rows=2, cols=3, top_inset=0.22):
    """
    Trapezoidal perspective-aware grid feature extractor (<0.5ms).
    Narrows top rows by `top_inset` on each side so 3D converging lanes/roads NEVER sample
    outside buildings/walls. Returns (edges, luma, sat, mean_rgb) where mean_rgb is (rows, cols, 3).
    """
    h, w, _ = img.shape
    r = max(1, int(rows))
    c = max(1, int(cols))
    inset = max(0.0, min(0.42, float(top_inset)))

    gray = img.mean(axis=2)
    sat_map = img.max(axis=2).astype(np.float32) - img.min(axis=2).astype(np.float32)

    edges = np.zeros((r, c), dtype=np.float32)
    luma = np.zeros((r, c), dtype=np.float32)
    sat = np.zeros((r, c), dtype=np.float32)
    mean_rgb = np.zeros((r, c, 3), dtype=np.float32)

    rh = max(2, h // r)
    for ri in range(r):
        y0 = ri * rh
        y1 = h if ri == r - 1 else (ri + 1) * rh
        # Row center fraction: 0.0 at top (most inset), 1.0 at bottom (full width)
        frac = (ri + 0.5) / r
        cur_inset = inset * (1.0 - frac)
        left_x = int(round(w * cur_inset))
        right_x = max(left_x + c * 2, int(round(w * (1.0 - cur_inset))))
        span = right_x - left_x
        cw = max(2, span // c)
        for ci in range(c):
            x0 = left_x + ci * cw
            x1 = right_x if ci == c - 1 else x0 + cw
            patch_rgb = img[y0:y1, x0:x1]
            patch = gray[y0:y1, x0:x1]
            dx = np.abs(np.diff(patch, axis=1)).mean() if patch.shape[1] > 1 else 0.0
            dy = np.abs(np.diff(patch, axis=0)).mean() if patch.shape[0] > 1 else 0.0
            edges[ri, ci] = float(dx + dy)
            luma[ri, ci] = float(patch.mean())
            sat[ri, ci] = float(sat_map[y0:y1, x0:x1].mean())
            mean_rgb[ri, ci] = patch_rgb.mean(axis=(0, 1))
    return edges, luma, sat, mean_rgb


def color_dist(mean_rgb, ref_rgb):
    """Euclidean RGB distance per grid cell from a reference track/background color [R, G, B]."""
    ref = np.asarray(ref_rgb, dtype=np.float32).reshape((1, 1, 3))
    diff = mean_rgb.astype(np.float32) - ref
    return np.sqrt(np.sum(diff * diff, axis=2))


def log(msg):
    print(str(msg), flush=True)


def should_stop():
    now = time.perf_counter()
    if now >= _deadline:
        return True
    if _stop_file and os.path.exists(_stop_file):
        return True
    # Instant emergency stop: Ctrl+Shift+Esc
    if (
        (user32.GetAsyncKeyState(0x11) & 0x8000)
        and (user32.GetAsyncKeyState(0x10) & 0x8000)
        and (user32.GetAsyncKeyState(0x1B) & 0x8000)
    ):
        log("STOP_REASON: hotkey_kill")
        return True
    return False


def sleep_fps(loop_start, target_fps=45):
    """Maintains target FPS and emits a live [RT_STAT] telemetry heartbeat every 1.5s."""
    global _frame_count, _last_stat_time
    _frame_count += 1
    now = time.perf_counter()
    if now - _last_stat_time >= 1.5:
        elapsed = max(0.001, now - _start_time)
        fps = _frame_count / elapsed
        print(f"[RT_STAT] fps={fps:.1f} actions={_action_count} frames={_frame_count}", flush=True)
        _last_stat_time = now
    budget = 1.0 / max(5.0, float(target_fps))
    rem = budget - (time.perf_counter() - loop_start)
    if rem > 0.001:
        time.sleep(rem)


def release_all_keys():
    for vk in list(_held_vks):
        try:
            _send_vk(vk, True)
        except Exception:
            pass
    _held_vks.clear()


def _cleanup_gdi():
    for _k, (hdc_screen, hdc_mem, hbm, old_obj, _bmi, _buf) in list(_gdi_cache.items()):
        try:
            gdi32.SelectObject(hdc_mem, old_obj)
            gdi32.DeleteObject(hbm)
            gdi32.DeleteDC(hdc_mem)
            user32.ReleaseDC(None, hdc_screen)
        except Exception:
            pass
    _gdi_cache.clear()


def _save_flight_recorder():
    if not _replay_file or len(_ring) < 2:
        return
    try:
        from PIL import Image, ImageDraw
        frames = list(_ring)
        # Pick 4 keyframes spanning the last ~6.5 seconds (captures pre-crash even after a 3.5s stall timer!)
        t_end = frames[-1][0]
        window = [f for f in frames if f[0] >= max(0.0, t_end - 6.5)]
        if len(window) < 4:
            window = frames
        n = len(window)
        idxs = [0, n // 3, (2 * n) // 3, n - 1]
        picked = [window[min(n - 1, i)] for i in idxs]

        pw, ph = 240, 165
        header = 22
        canvas = Image.new("RGB", (pw * 2 + 6, (ph + header) * 2 + 6), (20, 20, 24))
        draw = ImageDraw.Draw(canvas)

        for idx, (ts, arr, act) in enumerate(picked):
            gx = (idx % 2) * (pw + 6)
            gy = (idx // 2) * (ph + header + 6)
            pil = Image.fromarray(arr).resize((pw, ph), Image.BILINEAR)
            canvas.paste(pil, (gx, gy + header))
            label = f"t={ts:.1f}s | {act}"[:34]
            draw.rectangle([gx, gy, gx + pw, gy + header], fill=(32, 32, 38))
            draw.text((gx + 5, gy + 4), label, fill=(245, 200, 90))

        canvas.save(_replay_file, format="JPEG", quality=80)
    except Exception:
        pass


def _on_exit():
    release_all_keys()
    _cleanup_gdi()
    _save_flight_recorder()
    elapsed = max(0.001, time.perf_counter() - _start_time)
    if _frame_count > 0:
        print(f"[RT_STAT] fps={_frame_count / elapsed:.1f} actions={_action_count} frames={_frame_count}", flush=True)


atexit.register(_on_exit)
"""";
}
