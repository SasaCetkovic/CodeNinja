"""One local Herdr App window, without a desktop. The terminal and layout document live in real Core."""
import json
import socketserver
import threading


class Control(socketserver.StreamRequestHandler):
    def handle(self):
        self.connection.settimeout(5)
        line = self.rfile.readline(65536)
        if line:
            reply = self.server.dispatch(json.loads(line))
            self.wfile.write((json.dumps(reply) + "\n").encode())


class FakeApp(socketserver.UnixStreamServer):
    def __init__(self, home, project, terminal):
        super().__init__(str(home / "herdr-app.sock"), Control)
        self.commands = []
        self.focus = "p7"
        pane = {"id": "p7", "type": "block", "content": {"terminal": terminal}}
        root = {"id": "tb", "type": "row", "children": [pane]}
        space = {"id": "sp", "name": "Scratch", "folder": str(project)}
        self.document = {"spaces": [{**space, "tabs": [{"id": "tb", "name": "Work", "root": root}]}]}
        # `ls` only includes terminal panes, not the mod pane added by `pane.split`.
        tab = {"id": "tb", "name": "Work", "active": True, "settled": False,
               "terminals": [{"pane": "p7", "terminal": terminal, "sub_agents": []}]}
        self.world = {"spaces": [{**space, "machine": None, "active": True, "tabs": [tab]}], "recent": []}
        self.thread = threading.Thread(target=self.serve_forever, args=(0.05,), daemon=True)
        self.thread.start()

    def close(self):
        self.shutdown()
        self.thread.join()
        self.server_close()

    def dispatch(self, request):
        if request == {"ls": True}:
            return self.world
        if request == {"status": True}:
            return {"space": "sp", "tab": "tb", "focused_pane": self.focus, "overlays": [], "errors": []}
        self.commands.append(request)
        if request.get("do") == "pane.split":
            self.focus = "p8"
            return {"pane": self.focus}
        if request == {"do": "pane.focus", "args": {"pane": "p7"}}:
            self.focus = "p7"
            return {"ok": True}
        return {"error": "unexpected window command"}
