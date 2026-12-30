bl_info = {
    "name": "Caesar Live Bridge",
    "author": "Caesar Windows",
    "version": (1, 0, 0),
    "blender": (3, 6, 0),
    "location": "View3D > Sidebar > Caesar",
    "description": "Local TCP bridge (127.0.0.1:9876) enabling the Caesar Windows Gemini Live desktop agent to create and edit 3D models live in the viewport.",
    "category": "Interface",
}

import bpy
import io
import json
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
_work_queue = queue.Queue()


def _summarize_scene():
    scene = bpy.context.scene
    objs = [
        f"{o.name}({o.type}, loc={[round(v, 2) for v in o.location]})"
        for o in list(scene.objects)[:30]
    ]
    active = bpy.context.active_object.name if bpy.context.active_object else "None"
    return f"Active={active} | Objects({len(scene.objects)}): " + ", ".join(objs)


def _execute_on_main_thread():
    while not _work_queue.empty():
        try:
            req, done_event, result_box = _work_queue.get_nowait()
        except queue.Empty:
            break

        try:
            cmd = req.get("cmd", "")
            if cmd == "ping":
                result_box["resp"] = {"ok": True, "output": "pong", "scene": _summarize_scene()}
            elif cmd == "scene_info":
                result_box["resp"] = {"ok": True, "output": _summarize_scene(), "scene": _summarize_scene()}
            elif cmd == "exec":
                code = req.get("code", "")
                stdout_buf = io.StringIO()
                stderr_buf = io.StringIO()
                exec_globals = {"bpy": bpy, "__builtins__": __builtins__}
                with redirect_stdout(stdout_buf), redirect_stderr(stderr_buf):
                    exec(code, exec_globals)
                bpy.context.view_layer.update()
                for window in bpy.context.window_manager.windows:
                    for area in window.screen.areas:
                        area.tag_redraw()
                out = (stdout_buf.getvalue() + stderr_buf.getvalue()).strip()
                result_box["resp"] = {
                    "ok": True,
                    "output": out or "Executed successfully.",
                    "scene": _summarize_scene(),
                }
            else:
                result_box["resp"] = {"ok": False, "error": f"Unknown command: {cmd}"}
        except Exception:
            result_box["resp"] = {"ok": False, "error": traceback.format_exc()}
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
            resp = result_box.get("resp", {"ok": False, "error": "No response from main thread."})
        else:
            resp = {"ok": False, "error": "Timed out waiting for Blender main thread."}
        conn.sendall((json.dumps(resp) + "\n").encode("utf-8"))
    except Exception as exc:
        try:
            conn.sendall((json.dumps({"ok": False, "error": str(exc)}) + "\n").encode("utf-8"))
        except Exception:
            pass
    finally:
        try:
            conn.close()
        except Exception:
            pass


def _server_loop():
    global _server_socket, _running
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind((HOST, PORT))
    srv.listen(8)
    srv.settimeout(0.5)
    _server_socket = srv
    while _running:
        try:
            conn, _ = srv.accept()
            threading.Thread(target=_handle_client, args=(conn,), daemon=True).start()
        except socket.timeout:
            continue
        except OSError:
            break


def start_bridge():
    global _running, _server_thread
    if _running:
        return
    _running = True
    _server_thread = threading.Thread(target=_server_loop, daemon=True)
    _server_thread.start()
    bpy.app.timers.register(_execute_on_main_thread, first_interval=0.05)


def stop_bridge():
    global _running, _server_socket
    _running = False
    if _server_socket is not None:
        try:
            _server_socket.close()
        except Exception:
            pass
        _server_socket = None


class Caesar_OT_toggle_bridge(bpy.types.Operator):
    bl_idname = "Caesar.toggle_bridge"
    bl_label = "Toggle Caesar Bridge"

    def execute(self, context):
        if _running:
            stop_bridge()
            self.report({"INFO"}, "Caesar Live Bridge stopped.")
        else:
            start_bridge()
            self.report({"INFO"}, f"Caesar Live Bridge listening on {HOST}:{PORT}.")
        return {"FINISHED"}


class Caesar_PT_panel(bpy.types.Panel):
    bl_label = "Caesar Live Bridge"
    bl_idname = "Caesar_PT_panel"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Caesar"

    def draw(self, context):
        layout = self.layout
        status = f"Listening on {HOST}:{PORT}" if _running else "Stopped"
        layout.label(text=f"Status: {status}")
        layout.operator(
            "Caesar.toggle_bridge",
            text="Stop Bridge" if _running else "Start Bridge",
        )


def register():
    bpy.utils.register_class(Caesar_OT_toggle_bridge)
    bpy.utils.register_class(Caesar_PT_panel)
    start_bridge()


def unregister():
    stop_bridge()
    bpy.utils.unregister_class(Caesar_PT_panel)
    bpy.utils.unregister_class(Caesar_OT_toggle_bridge)


if __name__ == "__main__":
    register()
