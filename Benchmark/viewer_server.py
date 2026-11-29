import json
import sys
import webbrowser
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Lock
from urllib.error import URLError
from urllib.parse import parse_qs, urlparse

from run_tev1_clarity_v2 import main as run_benchmark

ROOT = Path(__file__).resolve().parent.parent
DATA = ROOT / "Benchmark" / "data"
DIRECTORIES = {"cases": ("cases", ".json"), "expected": ("expected", ".json"), "runs": ("runs", ".jsonl")}
RUN_LOCK = Lock()
RUN_PROGRESS = None
MOSCOW_TIME = timezone(timedelta(hours=3))

def update_progress(completed, total):
    global RUN_PROGRESS
    RUN_PROGRESS = {"completed": completed, "total": total}


class Handler(BaseHTTPRequestHandler):
    def send_content(self, data, content_type, status=200):
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(data)

    def send_json(self, data, status=200):
        self.send_content(json.dumps(data, ensure_ascii=False).encode("utf-8"), "application/json; charset=utf-8", status)

    def do_POST(self):
        global RUN_PROGRESS
        if self.path != "/api/run":
            self.send_error(404)
            return
        origin = f"http://127.0.0.1:{self.server.server_port}"
        if self.headers.get("Origin") != origin or self.headers.get("Content-Type") != "application/json":
            self.send_json({"error": "Запустите прогон со страницы просмотрщика."}, 403)
            return
        if not RUN_LOCK.acquire(blocking=False):
            self.send_json({"error": "Прогон уже идёт."}, 409)
            return
        try:
            timestamp = datetime.now(MOSCOW_TIME).strftime("%Y-%m-%d_%H-%M-%S_%f")
            name = f"{timestamp}_tev1-clarity-v2"
            filename = name + "-requests.jsonl"
            with TemporaryDirectory(dir=DATA) as temporary:
                output = Path(temporary) / filename
                report = Path(temporary) / (name + "-results.md")
                run_benchmark(output=output, report=report, on_progress=update_progress)
                report.rename(ROOT / "Benchmark" / report.name)
                output.rename(DATA / "runs" / filename)
        except URLError as error:
            self.send_json({"error": f"Ошибка Ollama. Проверьте сервер и наличие модели tev1:4b-q4_K_M. {error}"}, 502)
            return
        except Exception as error:
            self.send_json({"error": f"Прогон завершился ошибкой. {error}"}, 500)
            return
        finally:
            RUN_PROGRESS = None
            RUN_LOCK.release()
        self.send_json({"run": filename})

    def do_GET(self):
        path = urlparse(self.path)
        if path.path == "/api/run/progress":
            self.send_json({"progress": RUN_PROGRESS})
            return
        if path.path == "/":
            self.send_content((ROOT / "benchmark.html").read_bytes(), "text/html; charset=utf-8")
            return
        if path.path == "/api/files":
            listing = {}
            for kind, (folder, suffix) in DIRECTORIES.items():
                names = [file.name for file in (DATA / folder).glob("*" + suffix) if file.is_file()]
                listing[kind] = sorted(names, key=lambda name: (name[:4].isdigit(), name), reverse=True) if kind == "runs" else sorted(names)
            self.send_content(json.dumps(listing, ensure_ascii=False).encode("utf-8"), "application/json; charset=utf-8")
            return
        if path.path == "/api/file":
            query = parse_qs(path.query)
            kind = query.get("kind", [""])[0]
            name = query.get("name", [""])[0]
            if kind not in DIRECTORIES or not name or Path(name).name != name or "/" in name or "\\" in name:
                self.send_error(400)
                return
            folder, suffix = DIRECTORIES[kind]
            file = DATA / folder / name
            if file.suffix.lower() != suffix or not file.is_file() or file.resolve().parent != (DATA / folder).resolve():
                self.send_error(404)
                return
            self.send_content(file.read_bytes(), "text/plain; charset=utf-8")
            return
        self.send_error(404)


if __name__ == "__main__":
    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    address = f"http://127.0.0.1:{server.server_port}/"
    print(f"Просмотрщик доступен по адресу {address}. Для завершения нажмите Ctrl+C.", flush=True)
    if "--no-browser" not in sys.argv:
        webbrowser.open(address)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
