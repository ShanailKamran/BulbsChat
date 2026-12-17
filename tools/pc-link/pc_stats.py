"""Tiny stats server for the LLM PC: CPU, RAM and GPU/VRAM usage as JSON.

Listens on 127.0.0.1:11435 only; node2 reaches it through the reverse SSH tunnel
(llm-tunnel.ps1). Standard library only. Windows (ctypes) + nvidia-smi.
"""
import ctypes
import json
import subprocess
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = 11435
_stats = {}


class _MemStatus(ctypes.Structure):
    _fields_ = [("dwLength", ctypes.c_ulong), ("dwMemoryLoad", ctypes.c_ulong),
                ("ullTotalPhys", ctypes.c_ulonglong), ("ullAvailPhys", ctypes.c_ulonglong),
                ("ullTotalPageFile", ctypes.c_ulonglong), ("ullAvailPageFile", ctypes.c_ulonglong),
                ("ullTotalVirtual", ctypes.c_ulonglong), ("ullAvailVirtual", ctypes.c_ulonglong),
                ("ullAvailExtendedVirtual", ctypes.c_ulonglong)]


def _cpu_times():
    idle, kernel, user = (ctypes.c_ulonglong() for _ in range(3))
    ctypes.windll.kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user))
    return idle.value, kernel.value + user.value  # kernel time includes idle


def cpu_percent(before, after):
    idle = after[0] - before[0]
    total = after[1] - before[1]
    return 0.0 if total <= 0 else round(100.0 * (total - idle) / total, 1)


def parse_gpus(csv_text):
    gpus = []
    for line in csv_text.strip().splitlines():
        parts = [p.strip() for p in line.split(",")]
        if len(parts) == 4:
            name, used, total, util = parts
            gpus.append({"name": name, "vramUsedMb": int(used), "vramTotalMb": int(total), "utilPct": int(util)})
    return gpus


def _gpus():
    try:
        out = subprocess.run(
            ["nvidia-smi", "--query-gpu=name,memory.used,memory.total,utilization.gpu", "--format=csv,noheader,nounits"],
            capture_output=True, text=True, timeout=5, creationflags=0x08000000)  # CREATE_NO_WINDOW
        return parse_gpus(out.stdout)
    except (OSError, subprocess.SubprocessError, ValueError):
        return []


def _sample_forever():
    global _stats
    prev = _cpu_times()
    while True:
        time.sleep(1.5)
        now = _cpu_times()
        mem = _MemStatus(dwLength=ctypes.sizeof(_MemStatus))
        ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(mem))
        _stats = {
            "cpuPct": cpu_percent(prev, now),
            "ramUsedMb": (mem.ullTotalPhys - mem.ullAvailPhys) // 2**20,
            "ramTotalMb": mem.ullTotalPhys // 2**20,
            "gpus": _gpus(),
            "at": int(time.time()),
        }
        prev = now


class _Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "/stats" or not _stats:
            self.send_error(404 if self.path != "/stats" else 503)
            return
        body = json.dumps(_stats).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


if __name__ == "__main__":
    assert cpu_percent((100, 400), (150, 600)) == 75.0
    assert parse_gpus("RTX, 7160, 8188, 8\n") == [{"name": "RTX", "vramUsedMb": 7160, "vramTotalMb": 8188, "utilPct": 8}]
    threading.Thread(target=_sample_forever, daemon=True).start()
    try:
        ThreadingHTTPServer(("127.0.0.1", PORT), _Handler).serve_forever()
    except OSError:
        pass  # already running
