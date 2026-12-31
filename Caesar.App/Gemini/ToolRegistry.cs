using System.Text.Json.Nodes;

namespace Caesar.App.Gemini;

/// <summary>
/// Builds the Gemini Live API function declarations covering universal Windows desktop control,
/// precision vision grounding, click-through screen teaching hints, and the optional Blender Live Bridge.
/// </summary>
public static class ToolRegistry
{
    public static JsonArray BuildToolsPayload(bool useNonBlockingBehavior)
    {
        var declarations = new JsonArray
        {
            Fn("launch_app",
               "Open or switch to any Windows application, Start Menu app, executable, folder, or URL (e.g. 'antigravity', 'brave', 'blender', 'chrome', 'vscode', 'notepad', 'https://youtube.com'). If the app is already open (even minimized on the taskbar), this immediately restores and focuses it!",
               new JsonObject
               {
                   ["app_name"] = Prop("string", "App name, executable name, full file path, folder path, or URL to open."),
                   ["arguments"] = Prop("string", "Optional command-line arguments or file path to pass to the application."),
                   ["force_new_instance"] = Prop("boolean", "Set true only if you explicitly want a brand new second window instead of focusing an already-open window.")
               },
               new[] { "app_name" },
               useNonBlockingBehavior),

            Fn("list_windows",
               "List ALL currently open Windows applications—including BOTH visible AND minimized taskbar windows—with their window titles, process names, active/minimized state, and bounds.",
               new JsonObject(),
               Array.Empty<string>(),
               useNonBlockingBehavior),

            Fn("focus_window",
               "Restore (if minimized on taskbar) and bring an open application window to the foreground by partial window title or process name (e.g. 'Antigravity', 'Brave', 'Blender', 'Code').",
               new JsonObject
               {
                   ["target"] = Prop("string", "Partial window title or process name (e.g. 'Antigravity', 'Blender', 'Brave', 'Chrome', 'Code').")
               },
               new[] { "target" },
               useNonBlockingBehavior),

            Fn("inspect_ui_tree",
               "Read the Windows UI Automation accessibility tree of the active (or named) window to get exact [0..1000] coordinates and names of interactive buttons, menus, tabs, and inputs.",
               new JsonObject
               {
                   ["window_title"] = Prop("string", "Optional partial title of the window to inspect. Omit to inspect the active foreground window.")
               },
               Array.Empty<string>(),
               useNonBlockingBehavior),

            Fn("locate_target_precise",
               "Capture a high-resolution grid-overlaid screenshot and use Gemini high-precision vision to find the exact normalized [0..1000] (x, y) coordinates of a specific button, icon, menu item, slider, or viewport element.",
               new JsonObject
               {
                   ["description"] = Prop("string", "Detailed description of the UI element or viewport point to locate (e.g. 'Blender Add menu at top-left of 3D viewport' or 'YouTube search input box').")
               },
               new[] { "description" },
               useNonBlockingBehavior),

            Fn("click",
               "INSTANT 0ms-overhead click at normalized screen coordinates (x: 0..1000, y: 0..1000). Supports optional held modifiers (e.g. ['alt'] for Blender edge-loop select or FL Studio knob reset, ['shift'] for multi-select, ['ctrl'] for solo/select).",
               new JsonObject
               {
                   ["x"] = Prop("number", "Horizontal coordinate from 0 (left edge) to 1000 (right edge), aligned to the top ruler ticks."),
                   ["y"] = Prop("number", "Vertical coordinate from 0 (top edge) to 1000 (bottom edge), aligned to the left ruler ticks."),
                   ["button"] = Prop("string", "Mouse button: 'left' (default), 'right', or 'middle'."),
                   ["click_count"] = Prop("integer", "1 for single click (default), 2 for double click."),
                   ["modifiers"] = new JsonObject
                   {
                       ["type"] = "array",
                       ["items"] = new JsonObject { ["type"] = "string" },
                       ["description"] = "Optional modifier keys held during the click (e.g. ['shift'], ['ctrl'], ['alt'], ['shift','alt'])."
                   },
                   ["label"] = Prop("string", "Short human-readable label of what is being clicked (shown briefly on overlay).")
               },
               new[] { "x", "y" },
               useNonBlockingBehavior),

            Fn("click_target",
               "Precision fallback click by name/description (local Windows UIA ~15ms or fast Flash-Lite vision ~300ms). Supports optional modifiers (['alt'], ['shift'], ['ctrl']).",
               new JsonObject
               {
                   ["description"] = Prop("string", "Clear description or visible text of the small/tricky UI element to click."),
                   ["button"] = Prop("string", "Mouse button: 'left' (default), 'right', or 'middle'."),
                   ["click_count"] = Prop("integer", "1 for single click (default), 2 for double click."),
                   ["modifiers"] = new JsonObject
                   {
                       ["type"] = "array",
                       ["items"] = new JsonObject { ["type"] = "string" },
                       ["description"] = "Optional modifier keys held during the click (e.g. ['shift'], ['ctrl'], ['alt'])."
                   }
               },
               new[] { "description" },
               useNonBlockingBehavior),

            Fn("move_mouse",
               "Smoothly move/hover the mouse cursor to normalized (0..1000) coordinates WITHOUT clicking. Essential for hovering Blender cascading menus (Shift+A), Loop Cut (Ctrl+R) edge preview, interactive G/R/S mouse transforms, and FL Studio hover tooltips/menus.",
               new JsonObject
               {
                   ["x"] = Prop("number", "Target X coordinate (0..1000)."),
                   ["y"] = Prop("number", "Target Y coordinate (0..1000)."),
                   ["label"] = Prop("string", "Optional short label of what is being hovered.")
               },
               new[] { "x", "y" },
               useNonBlockingBehavior),

            Fn("batch_actions",
               "ULTRA-FAST multi-step execution! Chain 2 to 8 sequential actions in ONE single round-trip (zero network delay between steps). Example: Shift+A -> move_mouse to Mesh -> click Cylinder, or click FL Studio Channel Rack steps back-to-back.",
               new JsonObject
               {
                   ["steps"] = new JsonObject
                   {
                       ["type"] = "array",
                       ["description"] = "Ordered list of action objects to execute back-to-back.",
                       ["items"] = new JsonObject
                       {
                           ["type"] = "object",
                           ["properties"] = new JsonObject
                           {
                               ["action"] = Prop("string", "One of: 'launch_app', 'focus_window', 'move_mouse', 'click', 'click_target', 'drag', 'type_text', 'press_hotkey', 'hold_key', 'release_key', 'scroll', 'wait'."),
                               ["target"] = Prop("string", "App name, window name, or target description (for launch_app, focus_window, click_target)."),
                               ["x"] = Prop("number", "Normalized X (0..1000) for move_mouse/click/scroll."),
                               ["y"] = Prop("number", "Normalized Y (0..1000) for move_mouse/click/scroll."),
                               ["start_x"] = Prop("number", "Start X (0..1000) for drag."),
                               ["start_y"] = Prop("number", "Start Y (0..1000) for drag."),
                               ["end_x"] = Prop("number", "End X (0..1000) for drag."),
                               ["end_y"] = Prop("number", "End Y (0..1000) for drag."),
                               ["button"] = Prop("string", "Mouse button for click/drag: 'left' (default), 'right', or 'middle'."),
                               ["click_count"] = Prop("integer", "1 or 2 for click."),
                               ["modifiers"] = new JsonObject
                               {
                                   ["type"] = "array",
                                   ["items"] = new JsonObject { ["type"] = "string" },
                                   ["description"] = "Optional held modifiers for click/drag/scroll (e.g. ['shift'], ['ctrl'], ['alt'])."
                               },
                               ["text"] = Prop("string", "Text to type (for type_text)."),
                               ["press_enter"] = Prop("boolean", "Press Enter after typing (for type_text)."),
                               ["key"] = Prop("string", "Key name for hold_key or release_key (omit on release_key to release all)."),
                               ["keys"] = new JsonObject
                               {
                                   ["type"] = "array",
                                   ["items"] = new JsonObject { ["type"] = "string" },
                                   ["description"] = "Key list for press_hotkey (e.g. ['ctrl','l'] or ['shift','a'])."
                               },
                               ["delta_y"] = Prop("integer", "Scroll wheel notches (for scroll)."),
                               ["milliseconds"] = Prop("integer", "Delay in ms (50..3000) for wait."),
                               ["label"] = Prop("string", "Optional short label.")
                           },
                           ["required"] = new JsonArray("action")
                       }
                   }
               },
               new[] { "steps" },
               useNonBlockingBehavior),

            Fn("drag",
               "Click and smoothly drag from (start_x, start_y) to (end_x, end_y) in normalized [0..1000] coordinates. Supports modifiers! Use middle-drag to orbit Blender viewport, ['shift']+middle-drag to pan Blender, ['ctrl']+middle-drag to zoom Blender, vertical left-drag (with optional ['ctrl'] for fine tuning) to turn FL Studio knobs/faders, left-drag to paint/resize Piano Roll notes, and ['shift']+drag to clone clips.",
               new JsonObject
               {
                   ["start_x"] = Prop("number", "Start X coordinate (0..1000)."),
                   ["start_y"] = Prop("number", "Start Y coordinate (0..1000)."),
                   ["end_x"] = Prop("number", "End X coordinate (0..1000)."),
                   ["end_y"] = Prop("number", "End Y coordinate (0..1000)."),
                   ["button"] = Prop("string", "Mouse button: 'left' (default), 'right', or 'middle'."),
                   ["modifiers"] = new JsonObject
                   {
                       ["type"] = "array",
                       ["items"] = new JsonObject { ["type"] = "string" },
                       ["description"] = "Optional modifier keys held during drag (e.g. ['shift'] for Blender pan or FL Studio clone, ['ctrl'] for FL Studio fine knob drag or selection)."
                   },
                   ["steps"] = Prop("integer", "Optional interpolation steps (4..60, default 16; use 24-36 for smooth knobs/orbit/drawing)."),
                   ["label"] = Prop("string", "Short label describing the drag.")
               },
               new[] { "start_x", "start_y", "end_x", "end_y" },
               useNonBlockingBehavior),

            Fn("scroll",
               "Scroll the mouse wheel at normalized [0..1000] coordinates with optional held modifiers (e.g. ['ctrl'] for FL Studio horizontal zoom, ['alt'] for FL Studio vertical zoom, ['shift'] for horizontal pan). Positive delta_y scrolls up/zooms in; negative scrolls down/zooms out.",
               new JsonObject
               {
                   ["x"] = Prop("number", "Horizontal coordinate (0..1000)."),
                   ["y"] = Prop("number", "Vertical coordinate (0..1000)."),
                   ["delta_y"] = Prop("integer", "Vertical wheel notches (e.g. -5 scroll down, +5 scroll up)."),
                   ["delta_x"] = Prop("integer", "Optional horizontal wheel notches."),
                   ["modifiers"] = new JsonObject
                   {
                       ["type"] = "array",
                       ["items"] = new JsonObject { ["type"] = "string" },
                       ["description"] = "Optional modifier keys held while scrolling (e.g. ['ctrl'], ['alt'], ['shift'])."
                   }
               },
               new[] { "x", "y", "delta_y" },
               useNonBlockingBehavior),

            Fn("type_text",
               "Type text into the currently focused field using Unicode input.",
               new JsonObject
               {
                   ["text"] = Prop("string", "Text to type."),
                   ["press_enter"] = Prop("boolean", "Whether to press Enter immediately after typing.")
               },
               new[] { "text" },
               useNonBlockingBehavior),

            Fn("press_hotkey",
               "Press a keyboard key or shortcut combination (e.g. ['ctrl','s'], ['shift','a'], ['alt','tab'], ['f6'], ['f7'], ['f9'], ['space'], ['g'], ['s'], ['r']).",
               new JsonObject
               {
                   ["keys"] = new JsonObject
                   {
                       ["type"] = "array",
                       ["description"] = "Ordered list of key names held together then released.",
                       ["items"] = new JsonObject { ["type"] = "string" }
                   }
               },
               new[] { "keys" },
               useNonBlockingBehavior),

            Fn("hold_key",
               "Physically hold a key down across subsequent mouse/keyboard actions (like Skydive's computer.hold). Always pair with release_key when finished (auto-released on pause/stop).",
               new JsonObject
               {
                   ["key"] = Prop("string", "Key name to hold down (e.g. 'shift', 'ctrl', 'alt', 'space', 'w').")
               },
               new[] { "key" },
               useNonBlockingBehavior),

            Fn("release_key",
               "Release a previously held key, or omit 'key' to release ALL currently held keys (like Skydive's computer.release).",
               new JsonObject
               {
                   ["key"] = Prop("string", "Optional specific key to release; omit to release all held keys.")
               },
               Array.Empty<string>(),
               useNonBlockingBehavior),

            Fn("point_to_element",
               "SKYDIVE VISUAL POINTER: Precision-locate any button, setting, menu item, toggle, icon, or region on screen (via UIA + Flash-Lite vision) and draw a crisp curved pointer arrow/line + target highlight + callout label directly to it — WITHOUT clicking! ALWAYS call this whenever the user asks 'Where is...', 'Show me...', 'Point to...', or cannot find a setting or button.",
               new JsonObject
               {
                   ["target"] = Prop("string", "Exact description or visible text of the setting, button, tab, icon, or menu item to point to (e.g. 'Render Properties icon on right sidebar', 'Hardware Acceleration toggle', 'File menu')."),
                   ["label"] = Prop("string", "Short helpful callout label displayed at the tail of the pointer arrow (e.g. 'Click here for Render Settings')."),
                   ["style"] = Prop("string", "Visual style: 'arrow' (default curved leader arrow + target ring), 'box', 'circle', or 'platter' (floating explanation card with leader line)."),
                   ["step_number"] = Prop("integer", "Optional step badge number (1..99) when showing a multi-step walkthrough."),
                   ["duration_seconds"] = Prop("number", "How long to keep the pointer visible (default 10 seconds, max 45).")
               },
               new[] { "target" },
               useNonBlockingBehavior),

            Fn("draw_annotation",
               "Draw Skydive-grade click-through vector ink on the user's screen without interfering with clicks: curved/straight arrows, leader lines, boxes, circles, arcs, freehand polylines/highlighter strokes, numbered step badges, or floating platter callout cards.",
               new JsonObject
               {
                   ["shape"] = Prop("string", "One of: 'arrow', 'line', 'box', 'circle', 'arc', 'polyline', 'marker', 'step', 'platter', 'label'."),
                   ["x"] = Prop("number", "Start or center X coordinate (0..1000)."),
                   ["y"] = Prop("number", "Start or center Y coordinate (0..1000)."),
                   ["end_x"] = Prop("number", "Target end X (0..1000) for arrow/line/platter connector, or width/diameter for box/circle/arc."),
                   ["end_y"] = Prop("number", "Target end Y (0..1000) for arrow/line/platter connector, or height for box/arc."),
                   ["points"] = new JsonObject
                   {
                       ["type"] = "array",
                       ["description"] = "List of [x, y] normalized 0..1000 coordinates for 'polyline' or 'marker' strokes.",
                       ["items"] = new JsonObject
                       {
                           ["type"] = "array",
                           ["items"] = new JsonObject { ["type"] = "number" }
                       }
                   },
                   ["title"] = Prop("string", "Optional short title header (for 'platter' info cards)."),
                   ["label"] = Prop("string", "Callout text or caption next to the annotation."),
                   ["step_number"] = Prop("integer", "Step number (1..99) for 'step' badges or numbered arrows."),
                   ["color"] = Prop("string", "Optional color name or #RRGGBB hex (e.g. 'emerald', 'amber', 'sky', 'red', 'white', '#10B981')."),
                   ["straight"] = Prop("boolean", "Set true for a straight arrow instead of a gentle curve."),
                   ["keep"] = Prop("boolean", "Set true to keep the drawing on screen until clear_annotations is called."),
                   ["duration_seconds"] = Prop("number", "Display duration in seconds (default 9, max 45).")
               },
               new[] { "shape", "x", "y" },
               useNonBlockingBehavior),

            Fn("clear_annotations",
               "Immediately erase all active visual pointers, arrows, boxes, circles, and ink drawings from the user's screen.",
               new JsonObject(),
               Array.Empty<string>(),
               useNonBlockingBehavior),

            Fn("draw_hint",
               "Legacy alias for draw_annotation: draw a quick circle, box, arrow, line, or label directly over the user's screen without clicking.",
               new JsonObject
               {
                   ["shape"] = Prop("string", "One of: 'circle', 'box', 'arrow', 'line', 'step', 'platter', 'label'."),
                   ["x"] = Prop("number", "X coordinate (0..1000)."),
                   ["y"] = Prop("number", "Y coordinate (0..1000)."),
                   ["width_or_end_x"] = Prop("number", "Width/diameter (0..1000) for box/circle, or end X for arrow."),
                   ["height_or_end_y"] = Prop("number", "Height (0..1000) for box, or end Y for arrow."),
                   ["label"] = Prop("string", "Short text caption next to the annotation."),
                   ["duration_seconds"] = Prop("number", "How long to display the hint (default 8 seconds).")
               },
               new[] { "shape", "x", "y" },
               useNonBlockingBehavior),

            Fn("wait_and_observe",
               "Pause briefly (e.g. while an app opens or renders) and push a fresh screen capture plus active window title immediately.",
               new JsonObject
               {
                   ["milliseconds"] = Prop("integer", "Wait duration between 200 and 5000 ms.")
               },
               new[] { "milliseconds" },
               useNonBlockingBehavior),

            Fn("run_shell",
               "Execute a Windows PowerShell command for fast file operations, directory inspection, installing tools, or automation tasks. Safety-gated for user confirmation.",
               new JsonObject
               {
                   ["command"] = Prop("string", "PowerShell command to execute."),
                   ["working_dir"] = Prop("string", "Optional working directory.")
               },
               new[] { "command" },
               useNonBlockingBehavior),

            Fn("blender_run_python",
               "OPTIONAL script shortcut: execute Blender Python (bpy) code via the Blender Live Bridge (127.0.0.1:9876). ONLY use this when the user explicitly asks for Python/scripts OR when 'Human Mouse & Keyboard First' mode is disabled in Settings; otherwise operate Blender directly like a human with mouse, hover, drags, and shortcuts!",
               new JsonObject
               {
                   ["code"] = Prop("string", "Valid Blender Python script using bpy/bmesh/mathutils to execute on Blender's main thread."),
                   ["description"] = Prop("string", "Short human-readable summary of what this modeling step creates or modifies.")
               },
               new[] { "code", "description" },
               useNonBlockingBehavior),

            Fn("start_autonomous_task",
               "Hand off any multi-step, ongoing, creative-app, strategic, turn-based, or high-precision task to Caesar's System-2 Autonomous Visual Reasoning Brain (gemini-4-hydrogen) with continuous closed-loop verification, native-resolution UI magnifier (inspect_roi) for dense apps like Blender & FL Studio, self-calibrating grids, 200ms screen change watching, and self-learning memory. ALWAYS use this for multi-step Blender modeling, FL Studio beatmaking/mixing, games (chess, puzzles), or complex multi-step workflows!",
               new JsonObject
               {
                   ["goal"] = Prop("string", "Clear description of the complete autonomous goal (e.g. 'Play this full game of chess on Lichess to checkmate/completion as the bottom player')."),
                   ["app_hint"] = Prop("string", "Optional app or website name for recalling self-learning memory (e.g. 'lichess.org', 'blender', 'youtube').")
               },
               new[] { "goal" },
               useNonBlockingBehavior),

            Fn("steer_autonomous_task",
               "Send live spoken user guidance, hints, or strategy adjustments into the currently running autonomous task without restarting it (e.g. 'castle kingside', 'play more aggressively', 'click the rematch button').",
               new JsonObject
               {
                   ["guidance"] = Prop("string", "Concise instruction or strategy hint to inject into the autonomous planner.")
               },
               new[] { "guidance" },
               useNonBlockingBehavior),

            Fn("stop_autonomous_task",
               "Immediately stop the currently running System-2 autonomous task loop and return to normal voice control.",
               new JsonObject(),
               Array.Empty<string>(),
               useNonBlockingBehavior),

            Fn("remember_lesson",
               "Permanently save a user-taught tip, rule, or preference into Caesar's self-learning episodic memory for a specific app, website, or workflow so Caesar applies it automatically in future sessions.",
               new JsonObject
               {
                   ["app_or_topic"] = Prop("string", "App name, website domain, or workflow topic (e.g. 'lichess.org', 'blender', 'youtube')."),
                   ["lesson"] = Prop("string", "Concise reusable rule or correction to remember permanently.")
               },
               new[] { "app_or_topic", "lesson" },
               useNonBlockingBehavior)
        };

        return new JsonArray
        {
            new JsonObject
            {
                ["functionDeclarations"] = declarations
            }
        };
    }

    private static JsonObject Fn(
        string name,
        string description,
        JsonObject properties,
        string[] required,
        bool nonBlocking)
    {
        var reqArr = new JsonArray();
        foreach (var r in required) reqArr.Add(r);

        var fn = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = reqArr
            }
        };

        if (nonBlocking)
            fn["behavior"] = "NON_BLOCKING";

        return fn;
    }

    private static JsonObject Prop(string type, string description) => new()
    {
        ["type"] = type,
        ["description"] = description
    };
}
