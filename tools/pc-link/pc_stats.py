"""Tiny stats server for the LLM PC: CPU, RAM and GPU/VRAM usage as JSON.

Listens on 127.0.0.1:11435 only; node2 reaches it through the reverse SSH tunnel
(llm-tunnel.ps1 on Windows, llm-tunnel.sh on Linux). Standard library only + nvidia-smi.
"""
import ctypes
import json
import subprocess
import sys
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


WINDOWS = sys.platform == "win32"


def parse_proc_stat(text):
    """(idle, total) jiffies from the aggregate 'cpu' line of /proc/stat; iowait counts as idle."""
    v = [int(x) for x in text.split("\n", 1)[0].split()[1:]]
    return v[3] + v[4], sum(v[:8])  # user nice system idle iowait irq softirq steal


def parse_meminfo(text):
    """(used MB, total MB) from /proc/meminfo; 'used' = total - MemAvailable, like Task Manager's in-use."""
    kb = {k: int(v.split()[0]) for k, v in (line.split(":", 1) for line in text.splitlines() if ":" in line)}
    return (kb["MemTotal"] - kb["MemAvailable"]) // 1024, kb["MemTotal"] // 1024


def _cpu_times():
    if not WINDOWS:
        with open("/proc/stat") as f:
            return parse_proc_stat(f.read())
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
            capture_output=True, text=True, timeout=5,
            creationflags=0x08000000 if WINDOWS else 0)  # CREATE_NO_WINDOW
        return parse_gpus(out.stdout)
    except (OSError, subprocess.SubprocessError, ValueError):
        return []


def _ram():
    if not WINDOWS:
        with open("/proc/meminfo") as f:
            return parse_meminfo(f.read())
    mem = _MemStatus(dwLength=ctypes.sizeof(_MemStatus))
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(mem))
    return (mem.ullTotalPhys - mem.ullAvailPhys) // 2**20, mem.ullTotalPhys // 2**20


def _sample_forever():
    global _stats
    prev = _cpu_times()
    while True:
        time.sleep(1.5)
        now = _cpu_times()
        _stats = {
            "cpuPct": cpu_percent(prev, now),
            **dict(zip(("ramUsedMb", "ramTotalMb"), _ram())),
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
    assert parse_proc_stat("cpu  10 0 10 70 10 0 0 0 0 0\ncpu0 1 2 3") == (80, 100)
    assert parse_meminfo("MemTotal: 2097152 kB\nMemFree: 1 kB\nMemAvailable: 1048576 kB\n") == (1024, 2048)
    assert parse_gpus("RTX, 7160, 8188, 8\n") == [{"name": "RTX", "vramUsedMb": 7160, "vramTotalMb": 8188, "utilPct": 8}]
    threading.Thread(target=_sample_forever, daemon=True).start()
    try:
        ThreadingHTTPServer(("127.0.0.1", PORT), _Handler).serve_forever()
    except OSError:
        pass  # already running
