# Caesar — Native Windows Dual-Brain Gemini Desktop AI Agent

A native **C# (.NET 8 + WPF/Win32)** real-time voice + vision desktop AI co-pilot inspired by OpenAI Skydive, powered directly by your **Gemini API** key with a **Skydive-Grade On-Screen Caption & Pointing HUD**, **Dual-Brain Architecture**, and **Self-Learning Episodic Memory**.

## What's New in Caesar v7 (Skydive Overhaul)

- **Single Top Floating Icon + Expandable Popover:**
  - Rests unobtrusively as a single `46×46px` monochrome icon anchored at the top-center of your screen (draggable with edge-snapping, double-click to reset).
  - Clicking the icon expands a compact popover with Start/Stop, Ask composer, operating modes (**Guide**, **Drive**, **Dry**, **Confirm**), quick toggles (**Mic**, **Silent/Voice**, **Vision**, **Clear Ink**), collapsible Activity Log, and Settings.
- **Skydive-Style Silent Captions HUD (Default) & On-Screen Visual Pointing:**
  - Voice input stays active while spoken audio is muted by default (1-click toggle for Voice replies); streaming replies appear cleanly on a click-through floating Caption HUD platter at the bottom or top of your screen.
  - Full Skydive drawing grammar rendered directly on screen with dark contrast halos: curved pointer arrows (`point_to_element`), leader lines, callout boxes, circles, arcs, polylines/markers, numbered step badges, and anchored info platters (`draw_annotation`, `clear_annotations`).
- **Redesigned Settings Window:**
  - Sidebar-driven obsidian Settings UI (`General`, `Voice & Captions`, `Models & Brain`, `Screen & Overlay`, `Safety`, `Integrations`) with custom dark switches, overlay accent presets, icon position reset, memory manager, and live Blender Bridge diagnostics.
- **Full Human Mouse & Keyboard Control for Blender, FL Studio & Dense Creative Apps:**
  - Defaults to **Human GUI-First Mode** (`PreferHumanGuiControl = true`) with smooth hover (`move_mouse`), modifier+click/drag/scroll combos (`Shift+MMB` Blender pan, `Alt+Click` edge loops & FL Studio knob reset, `Ctrl+Drag` fine FL Studio rotary knobs, `Ctrl/Alt+Scroll` DAW timeline zoom), and persistent `hold_key`/`release_key` (with automatic safety key-release on pause/stop).
  - **Native-Resolution UI Magnifier (`inspect_roi`):** System 2 can zoom into dense panels (FL Studio Channel Rack, Piano Roll, Mixer, Blender Properties/Outliner/Shader Nodes) at native pixels with an exact global `0..1000` emerald coordinate ruler stamped onto Image 2, plus Skydive-style stale-window freshness protection before clicking.
- **Blender 5.2 Live Bridge v1.1 (`blender-bridge/caesar_blender_bridge.py`):**
  - Uses `bpy.app.timers.register(..., persistent=True)` so `File → New` / `read_homefile()` never disconnects the bridge.
  - Returns Blender's `pid`, `blend_file`, and scene summary on every response, automatically focusing the connected Blender instance when multiple Blender windows are open and feeding execution output + scene state directly back into the autonomous planner.

## Architecture (Dual-Brain + Closed-Loop Verification)

- **System 1 — Instant Voice & Reflex Brain (`gemini-live-1`, `BidiGenerateContent v1beta`):**
  - Streams 16 kHz WASAPI microphone audio and change-gated desktop JPEG frames with a subtle `0..1000` edge ruler for ~45 ms direct clicking.
  - Renders streaming live captions silently by default (or optional 24 kHz PCM voice replies with Snappy VAD and anti-echo guard), with sliding-window context compression and automatic session resumption.
  - Executes instant 1-step desktop reflexes (`point_to_element`, `draw_annotation`, `launch_app`, `focus_window`, `click`, `scroll`, `batch_actions`) and delegates complex, turn-based, or ongoing goals to System 2.
- **System 2 — Autonomous Visual Reasoning Brain (`gemini-4-hydrogen` / `gemini-3.8-flash`):**
  - Runs a persistent **Observe → Think → Act → Verify → Watch → Learn** loop (`start_autonomous_task`, `steer_autonomous_task`, `stop_autonomous_task`).
  - **Self-Calibrating Grids & Native-Resolution ROI Cropping:** Calibrates grid layouts (chess/checkers boards, Minesweeper, Wordle, spreadsheets), renders high-res labeled crops (`a1..h8` or `C,R`), and clicks exact sub-pixel cell centers (`grid_click`).
  - **200 ms Local ROI Change Watcher:** Polls the target region locally (0 API cost) to wake up the instant an opponent moves or a screen updates, ignoring ticking clocks outside the ROI.
  - **Closed-Loop Post-Action Verification:** Compares before/after ROI pixel diffs after every action, automatically escalating thinking (`LOW` → `MEDIUM`) and self-correcting if an action causes no visual change.
- **System 0 — Local Real-Time Reflex Sandbox:**
  - Runs isolated local Python/pixel-sampling reflex loops (`run_realtime_reflex`) for low-latency timing tasks when needed.
- **Precision Grounding Fallback (`gemini-3.5-flash-lite` + Windows UI Automation):**
  - Single-pass Windows UIA lookup (capped at 55 ms) with `MEDIA_RESOLUTION_MEDIUM` Flash-Lite vision grounding for tiny unlabeled icons and dense toolbars.
- **Persistent Self-Learning Memory (`%APPDATA%\Caesar\memory.json`):**
  - Stores app-specific lessons, failure corrections, user-taught rules (`remember_lesson`), and calibrated grid coordinates across sessions.
- **Universal Windows Control & Safety:**
  - Restores minimized taskbar apps (`Antigravity`, `Brave`, `Blender`, `VS Code`, Store/UWP apps) via fuzzy title/process matching.
  - Click-through fullscreen ink overlay (`WS_EX_TRANSPARENT` + `WDA_EXCLUDEFROMCAPTURE`) that never intercepts clicks or appears in Gemini's vision feed.
  - Four operating modes (**Drive**, **Guide**, **DryRun**, **ConfirmAll**), instant human mouse-takeover pause, double-`Esc` emergency stop, and `Ctrl+Shift+Space` global summon hotkey.

## Quick Start

1. Build and run from source (requires **.NET 8 SDK** on Windows):
   ```powershell
   dotnet run --project Caesar.App -c Release
   ```
   Or publish a standalone release folder into `dist\`:
   ```powershell
   .\Publish-Release.ps1
   .\Run-Caesar.bat
   ```
2. Click the floating **Caesar icon** at the top of your screen, open **Settings**, and enter your **Gemini API key** (or set `GEMINI_API_KEY` in your environment).
3. Click **Start** and speak or type naturally:
   - *"Where is the Render Engine setting in Blender? Point to it."*
   - *"Open Blender and build a low-poly watchtower with a stone material."*
   - *"Open Brave and search MrBeast on YouTube."*
   - *"Play this full chess game on Lichess for me."*

## Running Tests

```powershell
dotnet test Caesar.sln -c Release
```

## Notes on Windows Administrator Windows (UIPI)

Windows User Interface Privilege Isolation (UIPI) prevents standard-privilege processes from injecting mouse/keyboard input into elevated (Administrator) windows. Normal apps work out of the box; to control elevated windows, launch `Caesar.exe` as Administrator.
