# Caesar — Native Windows Dual-Brain Gemini Desktop AI Agent

A native **C# (.NET 8 + WPF/Win32)** real-time voice + vision desktop AI co-pilot inspired by OpenAI Skydive, powered directly by your **Gemini API** key with a **Dual-Brain Architecture** and **Self-Learning Episodic Memory**.

## Architecture (Dual-Brain + Closed-Loop Verification)

- **System 1 — Instant Voice & Reflex Brain (`gemini-live-1`, `BidiGenerateContent v1beta`):**
  - Streams 16 kHz WASAPI microphone audio and change-gated desktop JPEG frames with a subtle `0..1000` orange edge ruler for ~45 ms direct clicking.
  - Speaks back in 24 kHz PCM (`Charon` default voice) with Snappy VAD, speaker anti-echo guard, sliding-window context compression, and automatic session resumption.
  - Executes instant 1-step desktop reflexes (`launch_app`, `focus_window`, `click`, `scroll`, `batch_actions`) and delegates complex, turn-based, or ongoing goals to System 2.
- **System 2 — Autonomous Visual Reasoning Brain (`gemini-4-hydrogen` / `gemini-3.8-flash`):**
  - Runs a persistent **Observe → Think → Act → Verify → Watch → Learn** loop (`start_autonomous_task`, `steer_autonomous_task`, `stop_autonomous_task`).
  - **Self-Calibrating Grids & Native-Resolution ROI Cropping:** Calibrates grid layouts (chess/checkers boards, Minesweeper, Wordle, spreadsheets), renders high-res labeled crops (`a1..h8` or `C,R`), and clicks exact sub-pixel cell centers (`grid_click`).
  - **200 ms Local ROI Change Watcher:** Polls the target region locally (0 API cost) to wake up the instant an opponent moves or a screen updates, ignoring ticking clocks outside the ROI.
  - **Closed-Loop Post-Action Verification:** Compares before/after ROI pixel diffs after every action, automatically escalating thinking (`LOW` → `MEDIUM`) and self-correcting if an action causes no visual change.
- **Precision Grounding Fallback (`gemini-3.5-flash-lite` + Windows UI Automation):**
  - Single-pass Windows UIA lookup (capped at 55 ms) with `MEDIA_RESOLUTION_MEDIUM` Flash-Lite vision grounding for tiny unlabeled icons and dense toolbars.
- **Persistent Self-Learning Memory (`%APPDATA%\Caesar\memory.json`):**
  - Stores app-specific lessons, failure corrections, user-taught rules (`remember_lesson`), and calibrated grid coordinates across sessions.
- **Universal Windows Control & Safety:**
  - Restores minimized taskbar apps (`Antigravity`, `Brave`, `Blender`, `VS Code`, Store/UWP apps) via fuzzy title/process matching.
  - Click-through fullscreen ink overlay (`WS_EX_TRANSPARENT` + `WDA_EXCLUDEFROMCAPTURE`) that never intercepts clicks or appears in Gemini's vision feed.
  - Four operating modes (**Drive**, **Guide**, **DryRun**, **ConfirmAll**), instant human mouse-takeover pause, double-`Esc` emergency stop, and `Ctrl+Shift+Space` global summon hotkey.
- **Optional Blender Live Bridge (`blender-bridge/caesar_blender_bridge.py`):**
  - One-click installable Blender add-on (Settings -> *Install Add-on to Blender*) for live `bpy` 3D mesh, material, modifier, camera, and lighting construction directly in the viewport.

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
2. Click the **Settings** gear icon on the floating control bar and enter your **Gemini API key** (or set `GEMINI_API_KEY` in your environment).
3. Click **Go Live** and speak naturally:
   - *"Open Brave and search MrBeast on YouTube."*
   - *"Play this full chess game on Lichess for me."*
   - *"Open Blender and build a low-poly watchtower with a stone material."*
   - *"Remember that on Lichess you should click source then destination square."*

## Running Tests

```powershell
dotnet test Caesar.sln -c Release
```

## Notes on Windows Administrator Windows (UIPI)

Windows User Interface Privilege Isolation (UIPI) prevents standard-privilege processes from injecting mouse/keyboard input into elevated (Administrator) windows. Normal apps work out of the box; to control elevated windows, launch `Caesar.exe` as Administrator.
