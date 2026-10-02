#!/usr/bin/env python3
"""Scripted OpenAI-compatible chat-completions server for offline rehearsals (stdlib only).

The Nth ``POST .../chat/completions`` is answered with the Nth response of a JSON script as a server-sent event
stream (``data: <chunk>`` lines, then ``data: [DONE]``). Every request body is appended to a JSONL file. When the
script is exhausted the server answers HTTP 500. The chosen port is printed on stdout as the first line.

Script format: a JSON list of responses, or an object ``{"responses": [...]}``. Each response is an object with
  delay       optional seconds to wait before answering (to rehearse a hanging turn)
  chunks      explicit list of chunk objects, each sent as one ``data:`` event (overrides the fields below), or
  reasoning   optional text streamed as ``delta.reasoning_content``
  content     optional text streamed as ``delta.content``
  tool_calls  optional list of {"name", "arguments" (object or JSON string), "id" (optional)}
  usage       optional usage object sent in a final chunk

Usage: fake_provider.py --script SCRIPT.json --requests REQUESTS.jsonl [--host 127.0.0.1] [--port 0]
"""
import argparse
import json
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


def load_script(path):
    with open(path, encoding="utf-8") as f:
        script = json.load(f)
    if isinstance(script, dict):
        script = script.get("responses", [])
    if not isinstance(script, list):
        raise ValueError("script must be a list of responses or an object with a 'responses' list")
    return script


def _chunk(delta, finish_reason=None, model="fake-model"):
    choice = {"index": 0, "delta": delta}
    if finish_reason is not None:
        choice["finish_reason"] = finish_reason
    return {"id": "chatcmpl-fake", "object": "chat.completion.chunk", "model": model, "choices": [choice]}


def build_chunks(response, index):
    """Turns one scripted response into the list of chunk objects to stream."""
    if "chunks" in response:
        return list(response["chunks"])

    chunks = []
    if response.get("reasoning"):
        chunks.append(_chunk({"role": "assistant", "reasoning_content": response["reasoning"]}))
    if response.get("content"):
        chunks.append(_chunk({"content": response["content"]}))
    tool_calls = response.get("tool_calls") or []
    if tool_calls:
        calls = []
        for i, call in enumerate(tool_calls):
            arguments = call.get("arguments", {})
            if not isinstance(arguments, str):
                arguments = json.dumps(arguments)
            calls.append({
                "index": i,
                "id": call.get("id") or f"call_{index}_{i}",
                "type": "function",
                "function": {"name": call["name"], "arguments": arguments},
            })
        chunks.append(_chunk({"tool_calls": calls}, finish_reason="tool_calls"))
    else:
        chunks.append(_chunk({}, finish_reason="stop"))
    if response.get("usage"):
        chunks.append({"id": "chatcmpl-fake", "object": "chat.completion.chunk", "model": "fake-model",
                       "choices": [], "usage": response["usage"]})
    return chunks


class FakeProvider:
    def __init__(self, script, requests_path):
        self.script = script
        self.requests_path = requests_path
        self.count = 0
        self.lock = threading.Lock()

    def next_index(self, path, body_text):
        with self.lock:
            index = self.count
            self.count += 1
            try:
                body = json.loads(body_text)
            except json.JSONDecodeError:
                body = body_text
            with open(self.requests_path, "a", encoding="utf-8") as f:
                f.write(json.dumps({"index": index, "path": path, "body": body}) + "\n")
            return index


def make_handler(provider):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, format, *args):  # noqa: A002 - keep stdout clean (it carries the port)
            sys.stderr.write("fake_provider: " + (format % args) + "\n")

        def _send_json(self, status, payload):
            data = json.dumps(payload).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):  # noqa: N802
            self._send_json(404, {"error": {"message": "only POST .../chat/completions is served"}})

        def do_POST(self):  # noqa: N802
            length = int(self.headers.get("Content-Length") or 0)
            body_text = self.rfile.read(length).decode("utf-8", errors="replace") if length else ""
            if not self.path.rstrip("/").endswith("/chat/completions"):
                self._send_json(404, {"error": {"message": f"unknown path {self.path}"}})
                return

            index = provider.next_index(self.path, body_text)
            if index >= len(provider.script):
                self._send_json(500, {"error": {"message": f"fake script exhausted at request {index + 1}"}})
                return

            response = provider.script[index]
            delay = float(response.get("delay") or 0)
            if delay > 0:
                time.sleep(delay)

            try:
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("Cache-Control", "no-cache")
                self.send_header("Connection", "close")
                self.end_headers()
                for chunk in build_chunks(response, index):
                    self.wfile.write(f"data: {json.dumps(chunk)}\n\n".encode("utf-8"))
                    self.wfile.flush()
                self.wfile.write(b"data: [DONE]\n\n")
                self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError):
                pass
            self.close_connection = True

    return Handler


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--script", required=True, help="JSON script of responses")
    parser.add_argument("--requests", required=True, help="JSONL file every request body is appended to")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=0, help="0 picks a free port")
    args = parser.parse_args(argv)

    provider = FakeProvider(load_script(args.script), args.requests)
    open(args.requests, "a", encoding="utf-8").close()
    server = ThreadingHTTPServer((args.host, args.port), make_handler(provider))
    server.daemon_threads = True
    print(server.server_address[1], flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
