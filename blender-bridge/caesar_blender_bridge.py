bl_info = {
    "name": "Caesar Live Bridge",
    "author": "Caesar Windows",
    "version": (1, 1, 0),
    "blender": (3, 6, 0),
    "location": "View3D > Sidebar > Caesar",
    "description": "Local TCP bridge (127.0.0.1:9876) enabling the Caesar Windows Gemini Live desktop agent to create and edit 3D models live in the viewport.",
    "category": "Interface",
}

import bpy
import io
import json
import os
import queue
import socket
import threading
import traceback
from contextlib import redirect_stdout, redirect_stderr

HOST = "127.0.0.1"
PORT = 9876

_server_socket = None
_server_thread = None
_running = False
_bind_error = ""
_work_queue = queue.Queue()


def _summarize_scene():
    scene = bpy.context.scene
    if scene is None:
        return "No active scene"
    objs = [
        f"{o.name}({o.type}, loc={[round(v, 2) for v in o.location]})"
        for o in list(scene.objects)[:30]
    ]
    active = bpy.context.active_object.name if bpy.context.active_object else "None"
    return f"Active={active} | Objects({len(scene.objects)}): " + ", ".join(objs)


def _base_meta():
    return {
        "pid": os.getpid(),
        "blend_file": getattr(bpy.data, "filepath", "") or "",
    }


def _execute_on_main_thread():
    while not _work_queue.empty():
        try:
            req, done_event, result_box = _work_queue.get_nowait()
        except queue.Empty:
            break

        try:
            cmd = req.get("cmd", "")
            meta = _base_meta()
            if cmd == "ping":
                result_box["resp"] = {
                    **meta,
                    "ok": True,
                    "output": "pong",
                    "scene": _summarize_scene(),
                }
            elif cmd == "scene_info":
                summary = _summarize_scene()
                result_box["resp"] = {
                    **meta,
                    "ok": True,
                    "output": summary,
                    "scene": summary,
                }
            elif cmd == "exec":
                code = req.get("code", "")
                stdout_buf = io.StringIO()
                stderr_buf = io.StringIO()
                exec_globals = {"bpy": bpy, "__builtins__": __builtins__}
                with redirect_stdout(stdout_buf), redirect_stderr(stderr_buf):
                    exec(code, exec_globals)
                if bpy.context.view_layer is not None:
                    bpy.context.view_layer.update()
                wm = getattr(bpy.context, "window_manager", None)
                if wm is not None:
                    for window in wm.windows:
                        for area in window.screen.areas:
                            area.tag_redraw()
                out = (stdout_buf.getvalue() + stderr_buf.getvalue()).strip()
                result_box["resp"] = {
                    **meta,
                    "ok": True,
                    "output": out or "Executed successfully.",
                    "scene": _summarize_scene(),
                }
            else:
                result_box["resp"] = {
                    **meta,
                    "ok": False,
                    "error": f"Unknown command: {cmd}",
                }
        except Exception:
            result_box["resp"] = {
                **_base_meta(),
                "ok": False,
                "error": traceback.format_exc(),
                "scene": _summarize_scene(),
            }
        finally:
            done_event.set()

    return 0.05 if _running else None


def _handle_client(conn):
    try:
        conn.settimeout(12.0)
        data = b""
        while b"\n" not in data:
            chunk = conn.recv(65536)
            if not chunk:
                break
            data += chunk
        line = data.decode("utf-8", errors="replace").strip()
        if not line:
            return
        req = json.loads(line)
        done = threading.Event()
        result_box = {}
        _work_queue.put((req, done, result_box))
        if done.wait(timeout=12.0):
            resp = result_box.get(
                "resp",
                {**_base_meta(), "ok": False, "error": "No response from main thread."},
            )
        else:
            resp = {
                **_base_meta(),
                "ok": False,
                "error": "Timed out waiting for Blender main thread.",
            }
        conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))
    except Exception as exc:
        try:
            conn.sendall(
                (json.dumps({**_base_meta(), "ok": False, "error": str(exc)}) + "\n").encode("utf-8")
            )
        except Exception:
            pass
    finally:
        try:
            conn.close()
        except Exception:
            pass


def _server_loop():
    global _server_socket, _running, _bind_error
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        srv.bind((HOST, PORT))
        srv.listen(8)
        srv.settimeout(0.5)
        _server_socket = srv
        _bind_error = ""
    except OSError as exc:
        _bind_error = f"Port {PORT} busy (another Blender instance may own it): {exc}"
        _running = False
        try:
            srv.close()
        except Exception:
            pass
        return

    while _running:
        try:
            conn, _ = srv.accept()
            threading.Thread(target=_handle_client, args=(conn,), daemon=True).start()
        except socket.timeout:
            continue
        except OSError:
            break


def start_bridge():
    global _running, _server_thread, _bind_error
    if _running:
        if not bpy.app.timers.is_registered(_execute_on_main_thread):
            bpy.app.timers.register(_execute_on_main_thread, first_interval=0.05, persistent=True)
        return
    _bind_error = ""
    _running = True
    _server_thread = threading.Thread(target=_server_loop, daemon=True)
    _server_thread.start()
    if not bpy.app.timers.is_registered(_execute_on_main_thread):
        bpy.app.timers.register(_execute_on_main_thread, first_interval=0.05, persistent=True)


def stop_bridge():
    global _running, _server_socket
    _running = False
    if _server_socket is not None:
        try:
            _server_socket.close()
        except Exception:
            pass
        _server_socket = None
    try:
        if bpy.app.timers.is_registered(_execute_on_main_thread):
            bpy.app.timers.unregister(_execute_on_main_thread)
    except Exception:
        pass


class CAESAR_OT_toggle_bridge(bpy.types.Operator):
    bl_idname = "caesar.toggle_bridge"
    bl_label = "Toggle Caesar Bridge"

    def execute(self, context):
        if _running:
            stop_bridge()
            self.report({"INFO"}, "Caesar Live Bridge stopped.")
        else:
            start_bridge()
            if _bind_error:
                self.report({"WARNING"}, _bind_error)
            else:
                self.report({"INFO"}, f"Caesar Live Bridge listening on {HOST}:{PORT} (PID {os.getpid()}).")
        return {"FINISHED"}


class CAESAR_PT_panel(bpy.types.Panel):
    bl_label = "Caesar Live Bridge"
    bl_idname = "CAESAR_PT_panel"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Caesar"

    def draw(self, context):
        layout = self.layout
        if _running:
            layout.label(text=f"Status: Listening on {HOST}:{PORT}")
            layout.label(text=f"PID: {os.getpid()} (persistent)")
        elif _bind_error:
            layout.label(text="Status: Port 9876 busy")
            layout.label(text="Close extra Blender window")
        else:
            layout.label(text="Status: Stopped")
        layout.operator(
            "caesar.toggle_bridge",
            text="Stop Bridge" if _running else "Start Bridge",
        )


def register():
    bpy.utils.register_class(CAESAR_OT_toggle_bridge)
    bpy.utils.register_class(CAESAR_PT_panel)
    start_bridge()


def unregister():
    stop_bridge()
    bpy.utils.unregister_class(CAESAR_PT_panel)
    bpy.utils.unregister_class(CAESAR_OT_toggle_bridge)


if __name__ == "__main__":
    register()
