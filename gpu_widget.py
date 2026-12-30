#!/usr/bin/env python3
"""
GPU Widget - a tiny always-on-top desktop widget for Windows.

Shows live NVIDIA GPU statistics (utilization, memory, temperature,
power draw, P-state, clocks, fan, PCIe link, encoder/decoder load),
overall CPU load, and the compute processes currently using the GPU
so you can see the *effective* GPU usage while running local LLMs.

Zero dependencies: Python 3.9+ standard library only (tkinter UI,
nvidia-smi for GPU data, Win32 API for CPU load).

Usage:
    python gpu_widget.py            # run the widget
    python gpu_widget.py --check    # print one data sample and exit

Right-click the widget for options (topmost, refresh rate, exit).
Drag the title bar to move it.
"""

from __future__ import annotations

import argparse
import ctypes
import re
import subprocess
import sys
import threading
import time
from collections import deque

try:
    import tkinter as tk
except ImportError:  # pragma: no cover
    sys.exit("tkinter is not available. Install Python from python.org "
             "with the 'tcl/tk' option enabled.")

# --------------------------------------------------------------------------
# Constants / theme
# --------------------------------------------------------------------------

APP_TITLE = "GPU Widget"

BG = "#1e1e2e"          # window background
FG = "#cdd6f4"          # main text
DIM = "#7f849c"         # secondary text
ACCENT = "#a6e3a1"      # healthy / active green
WARN = "#f9e2af"        # warning yellow
HOT = "#f38ba8"         # hot / critical red
BAR_BG = "#313244"      # meter background
OTHER = "#89b4fa"       # non-AI GPU apps (blue)

HISTORY_LEN = 120       # sparkline history samples
AI_SUMMARY_SECS = 120   # keep "last AI run" summary visible this long

# Under WDDM, nvidia-smi lists *every* GPU process (Explorer, browsers,
# ...). Only these substrings in the executable path mark a process as an
# AI/LLM workload for the "AI ACTIVE" indicator and session statistics.
AI_KEYWORDS = (
    "ollama", "llama", "llm", "vllm", "kobold", "oobabooga",
    "text-generation", "comfyui", "stable-diffusion", "lmstudio",
    "lm studio", "jan", "gpt4all", "cuda", "exllama", "ggml",
    "python", "conda", "tabby", "tgi", "whisper",
)

NVIDIA_FIELDS = ",".join([
    "index", "name",
    "utilization.gpu", "utilization.memory",
    "memory.used", "memory.total",
    "temperature.gpu",
    "power.draw", "power.limit",
    "clocks.current.graphics", "clocks.current.memory",
    "clocks.max.graphics", "clocks.max.memory",
    "pstate", "fan.speed",
    "pcie.link.gen.current",
    "utilization.encoder", "utilization.decoder",
])


# --------------------------------------------------------------------------
# Data collection
# --------------------------------------------------------------------------

def _no_window_flags() -> int:
    """CREATE_NO_WINDOW so nvidia-smi never flashes a console."""
    return 0x08000000 if sys.platform == "win32" else 0


def _find_nvidia_smi() -> str:
    for candidate in ("nvidia-smi", r"C:\Windows\System32\nvidia-smi.exe"):
        from shutil import which
        path = which(candidate)
        if path:
            return path
        try:
            import os
            if os.path.isfile(candidate):
                return candidate
        except OSError:
            pass
    raise FileNotFoundError(
        "nvidia-smi not found. This widget requires an NVIDIA GPU with "
        "drivers installed.")


def _to_float(text: str):
    text = text.strip()
    if not text or text.startswith("[") or text.lower() == "n/a":
        return None
    try:
        return float(text.replace(",", "."))
    except ValueError:
        return None


class CpuLoad:
    """Overall CPU busy percentage via GetSystemTimes (no dependencies)."""

    def __init__(self) -> None:
        self._last_idle = None
        self._last_total = None
        self._lib = ctypes.windll.kernel32 if sys.platform == "win32" else None

    @property
    def available(self) -> bool:
        return self._lib is not None

    def percent(self):
        if not self._lib:
            return None
        idle = ctypes.c_ulonglong()
        kernel = ctypes.c_ulonglong()
        user = ctypes.c_ulonglong()
        if not self._lib.GetSystemTimes(
                ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user)):
            return None
        # kernel includes idle time, so total = kernel + user
        i, k, u = idle.value, kernel.value, user.value
        total = k + u
        result = None
        if self._last_total is not None and total > self._last_total:
            dt = total - self._last_total
            di = i - self._last_idle
            result = max(0.0, min(100.0, 100.0 * (1.0 - di / dt)))
        self._last_idle, self._last_total = i, total
        return result


class ProcGpuMemory:
    """Per-process dedicated GPU memory on Windows.

    Under WDDM, nvidia-smi cannot report per-process VRAM, but the
    'GPU Process Memory\\Dedicated Usage' performance counters can -
    this is the same source Task Manager uses. We sample them with
    ``typeperf`` in a background thread (it re-enumerates counter
    instances on every run, so processes coming and going are picked
    up) and cache the latest {pid: MiB} snapshot for the UI.
    """

    COUNTER = r"\GPU Process Memory(*)\Dedicated Usage"
    REFRESH_SECS = 10

    def __init__(self) -> None:
        self.available = False
        self._per_pid: dict[tuple[int, str], float] = {}
        self._lock = threading.Lock()
        self._stop = threading.Event()
        if sys.platform == "win32":
            self._thread = threading.Thread(target=self._loop, daemon=True)
            self._thread.start()

    # -- background sampler ---------------------------------------------------

    def _loop(self) -> None:
        while not self._stop.is_set():
            try:
                snapshot = self._collect()
                with self._lock:
                    self._per_pid = snapshot
                    self.available = True
            except Exception:
                pass
            self._stop.wait(self.REFRESH_SECS)

    def _collect(self) -> dict[int, float]:
        import csv
        import io
        proc = subprocess.run(
            ["typeperf", self.COUNTER, "-sc", "1"],
            capture_output=True, text=True, timeout=30,
            creationflags=_no_window_flags(),
        )
        if proc.returncode != 0:
            raise RuntimeError(proc.stderr.strip() or "typeperf failed")
        # Keep only real CSV lines (header + one sample); typeperf may
        # print status messages around them.
        lines = [ln for ln in proc.stdout.splitlines()
                 if ln.startswith('"')]
        if len(lines) < 2:
            raise RuntimeError("no CSV data from typeperf")
        header = next(csv.reader(io.StringIO(lines[0])))
        values = next(csv.reader(io.StringIO(lines[1])))
        snapshot: dict[tuple[int, str], float] = {}
        for name, value in zip(header[1:], values[1:]):
            match = re.search(r"pid_(\d+)_luid_(\S+?)_phys_", name)
            if not match:
                continue
            try:
                mib = float(value) / (1024 * 1024)
            except ValueError:
                continue
            if mib > 0:
                key = (int(match.group(1)), match.group(2))
                snapshot[key] = snapshot.get(key, 0.0) + mib
        return snapshot

    # -- public API -----------------------------------------------------------

    def sample(self) -> dict[tuple[int, str], float]:
        """Latest {(pid, luid): dedicated MiB} snapshot.

        Empty until the first typeperf run completes. The LUID part
        distinguishes physical adapters, so multi-GPU systems do not
        get mixed up.
        """
        with self._lock:
            return dict(self._per_pid)


class GpuMonitor:
    """Collects GPU + CPU stats by shelling out to nvidia-smi."""

    def __init__(self) -> None:
        self.smi = _find_nvidia_smi()
        self.cpu = CpuLoad()
        self.proc_mem = ProcGpuMemory()
        # AI session tracking: "effective GPU usage while running LLMs"
        self.session: dict | None = None   # active: {start, samples: []}
        self.last_session: dict | None = None  # finished: {avg, duration}
        self.last_session_end = 0.0

    # -- nvidia-smi ------------------------------------------------------

    def _run(self, args) -> str:
        proc = subprocess.run(
            [self.smi, *args],
            capture_output=True, text=True, timeout=10,
            creationflags=_no_window_flags(),
        )
        if proc.returncode != 0:
            raise RuntimeError(proc.stderr.strip() or "nvidia-smi failed")
        return proc.stdout

    def _query_gpu(self) -> dict:
        raw = self._run([f"--query-gpu={NVIDIA_FIELDS}",
                         "--format=csv,noheader,nounits"])
        line = raw.strip().splitlines()[0]
        parts = [p.strip() for p in line.split(",")]
        keys = [f.strip() for f in NVIDIA_FIELDS.split(",")]
        data = dict(zip(keys, parts))
        return {
            "index": data.get("index", "0"),
            "name": data.get("name", "Unknown GPU"),
            "util": _to_float(data.get("utilization.gpu", "")),
            "mem_util": _to_float(data.get("utilization.memory", "")),
            "mem_used": _to_float(data.get("memory.used", "")),
            "mem_total": _to_float(data.get("memory.total", "")),
            "temp": _to_float(data.get("temperature.gpu", "")),
            "power_draw": _to_float(data.get("power.draw", "")),
            "power_limit": _to_float(data.get("power.limit", "")),
            "clock_gpu": _to_float(data.get("clocks.current.graphics", "")),
            "clock_mem": _to_float(data.get("clocks.current.memory", "")),
            "clock_gpu_max": _to_float(data.get("clocks.max.graphics", "")),
            "clock_mem_max": _to_float(data.get("clocks.max.memory", "")),
            "pstate": (data.get("pstate") or "").strip(),
            "fan": _to_float(data.get("fan.speed", "")),
            "pcie_gen": _to_float(data.get("pcie.link.gen.current", "")),
            "enc_util": _to_float(data.get("utilization.encoder", "")),
            "dec_util": _to_float(data.get("utilization.decoder", "")),
        }

    def _query_compute_apps(self) -> list[dict]:
        try:
            raw = self._run([
                "--query-compute-apps=pid,process_name,used_gpu_memory",
                "--format=csv,noheader,nounits"])
        except RuntimeError:
            return []
        apps = []
        for line in raw.strip().splitlines():
            parts = [p.strip() for p in line.split(",")]
            if len(parts) >= 3:
                apps.append({
                    "pid": parts[0],
                    "name": parts[1],
                    "mem": _to_float(parts[2]),
                })
        return apps

    @staticmethod
    def is_ai_process(name: str) -> bool:
        lowered = name.lower()
        return any(kw in lowered for kw in AI_KEYWORDS)

    # -- session bookkeeping ---------------------------------------------

    def _ollama_models(self):
        """Best-effort model list from a local Ollama server, if any."""
        try:
            import json
            import urllib.request
            req = urllib.request.Request(
                "http://127.0.0.1:11434/api/ps",
                headers={"Accept": "application/json"})
            with urllib.request.urlopen(req, timeout=1.0) as resp:
                models = json.load(resp).get("models", [])
            return [(m.get("name", "?"),
                     (m.get("size_vram") or m.get("size") or 0) / 1e6)
                    for m in models]
        except Exception:
            return None

    def sample(self) -> dict:
        data = self._query_gpu()
        all_apps = self._query_compute_apps()
        apps = [a for a in all_apps
                if self.is_ai_process(a.get("name", ""))]
        data["apps"] = apps
        data["cpu"] = self.cpu.percent()
        now = time.time()

        # Per-process dedicated VRAM from Windows GPU memory counters.
        # Keys are (pid, adapter LUID); group by adapter and keep the one
        # being monitored: the adapter hosting AI processes, or failing
        # that, the adapter with the most GPU memory in use.
        per = self.proc_mem.sample()
        ai_pids = {int(a["pid"]) for a in apps if a["pid"].isdigit()}
        groups: dict[str, dict[int, float]] = {}
        for (pid, luid), mib in per.items():
            groups.setdefault(luid, {})
            groups[luid][pid] = groups[luid].get(pid, 0.0) + mib

        def _adapter_score(luid):
            usage = groups[luid]
            ai = sum(v for p, v in usage.items() if p in ai_pids)
            return (ai, sum(usage.values()))

        target = (max(groups, key=_adapter_score) if groups else None)
        target_usage = groups.get(target, {}) if target else {}

        for app in apps:
            if app["pid"].isdigit():
                app["mem"] = target_usage.get(int(app["pid"]), app["mem"])
        ai_mem = sum(v for p, v in target_usage.items() if p in ai_pids)
        # "Other apps" is derived from the driver-reported total so the
        # bar segments always add up, even when a per-process counter
        # misbehaves (some apps report impossible dedicated usage).
        mem_used = data.get("mem_used")
        if mem_used:
            ai_mem = min(ai_mem, mem_used)
            data["ai_mem"] = ai_mem
            data["other_mem"] = max(0.0, mem_used - ai_mem)
        else:
            data["ai_mem"] = ai_mem
            data["other_mem"] = sum(target_usage.values()) - ai_mem

        # Optional Ollama enrichment: real model names + VRAM footprint
        data["ollama_models"] = (
            self._ollama_models()
            if any("ollama" in a["name"].lower() for a in apps) else None)

        if apps:
            if self.session is None:
                self.session = {"start": now, "samples": []}
            self.session["samples"].append(data["util"] or 0.0)
            # a finished session's summary is no longer interesting
            if now - self.last_session_end > AI_SUMMARY_SECS:
                self.last_session = None
        elif self.session is not None:
            samples = self.session["samples"]
            self.last_session = {
                "avg": sum(samples) / len(samples) if samples else 0.0,
                "duration": now - self.session["start"],
            }
            self.last_session_end = now
            self.session = None

        if (self.last_session is not None
                and now - self.last_session_end > AI_SUMMARY_SECS):
            self.last_session = None

        return data


# --------------------------------------------------------------------------
# Widget UI
# --------------------------------------------------------------------------

class Tooltip:
    """Small hover tooltip for tkinter widgets.

    Shows a dark, GPU-aware explanation after a short hover delay.
    The text is produced lazily by a getter so it can include live
    values (memory totals, power limits, max clocks, ...).
    """

    DELAY_MS = 350
    WIDTH = 340

    def __init__(self, widget: tk.Widget, getter) -> None:
        self.widget = widget
        self.getter = getter
        self.tip = None
        self._after_id = None
        widget.bind("<Enter>", self._schedule, add="+")
        widget.bind("<Leave>", self._hide, add="+")
        widget.bind("<ButtonPress>", self._hide, add="+")

    def _schedule(self, _event=None) -> None:
        self._cancel()
        self._after_id = self.widget.after(self.DELAY_MS, self._show)

    def _cancel(self) -> None:
        if self._after_id is not None:
            self.widget.after_cancel(self._after_id)
            self._after_id = None

    def _hide(self, _event=None) -> None:
        self._cancel()
        if self.tip is not None:
            self.tip.destroy()
            self.tip = None

    def _show(self) -> None:
        self._after_id = None
        if self.tip is not None:
            return
        try:
            text = self.getter()
        except Exception:
            return
        if not text:
            return
        self.tip = top = tk.Toplevel(self.widget)
        top.wm_overrideredirect(True)
        top.attributes("-topmost", True)
        label = tk.Label(
            top, text=text, justify="left",
            bg="#11111b", fg=FG, font=("Consolas", 9),
            wraplength=self.WIDTH, relief="solid", bd=1,
            padx=10, pady=7)
        label.pack()
        x = self.widget.winfo_rootx() + 12
        y = self.widget.winfo_rooty() + self.widget.winfo_height() + 6
        # keep the tooltip on screen
        screen_w = self.widget.winfo_screenwidth()
        if x + self.WIDTH + 30 > screen_w:
            x = max(0, screen_w - self.WIDTH - 30)
        top.wm_geometry(f"+{x}+{y}")


class GpuWidget:
    def __init__(self, root: tk.Tk, monitor: GpuMonitor) -> None:
        self.root = root
        self.monitor = monitor
        self.history_util: deque[float] = deque(maxlen=HISTORY_LEN)
        self.history_power: deque[float] = deque(maxlen=HISTORY_LEN)
        self.interval_ms = 1000
        self.topmost = True
        self.error_shown = False
        self.last_data: dict = {}

        root.title(APP_TITLE)
        root.configure(bg=BG)
        root.attributes("-alpha", 0.94)
        root.resizable(False, False)
        self._apply_topmost()

        self.f_title = ("Consolas", 11, "bold")
        self.f_big = ("Consolas", 22, "bold")
        self.f_small = ("Consolas", 8)

        self._build_ui()
        self._bind_events()
        self._tick()

    # -- layout -----------------------------------------------------------

    def _row(self, parent, row, label, initial="--"):
        lbl = tk.Label(parent, text=label, anchor="w", bg=BG, fg=DIM,
                       font=("Consolas", 9))
        val = tk.Label(parent, text=initial, anchor="e", bg=BG, fg=FG,
                       font=("Consolas", 10, "bold"))
        lbl.grid(row=row, column=0, sticky="w", padx=(12, 8), pady=1)
        val.grid(row=row, column=1, sticky="e", padx=(8, 12))
        return val

    def _build_ui(self) -> None:
        # Title bar (drag handle) --------------------------------------
        self.title_bar = tk.Frame(self.root, bg="#11111b")
        self.title_bar.grid(row=0, column=0, columnspan=2, sticky="ew")
        self.lbl_title = tk.Label(self.title_bar, text=APP_TITLE, bg="#11111b",
                                  fg=FG, font=self.f_title, anchor="w")
        self.lbl_title.pack(side="left", padx=10, pady=4)
        self.lbl_ai_dot = tk.Label(self.title_bar, text="AI", bg="#11111b",
                                   fg=DIM, font=("Consolas", 10, "bold"))
        self.lbl_ai_dot.pack(side="right", padx=10)

        body = tk.Frame(self.root, bg=BG)
        body.grid(row=1, column=0, columnspan=2, sticky="nsew")

        # Big utilization number + sparkline ----------------------------
        top = tk.Frame(body, bg=BG)
        top.pack(fill="x")
        self.lbl_util = tk.Label(top, text="-- %", bg=BG, fg=ACCENT,
                                 font=self.f_big)
        self.lbl_util.pack(side="left", padx=(12, 6), pady=(6, 0))
        self.lbl_util_note = tk.Label(top, text="GPU", bg=BG, fg=DIM,
                                      font=self.f_small)
        self.lbl_util_note.pack(side="left", pady=(16, 0))

        self.spark = tk.Canvas(top, width=150, height=44, bg=BAR_BG,
                               highlightthickness=0)
        self.spark.pack(side="right", padx=(6, 12), pady=8)

        # Memory meter ----------------------------------------------------
        self.mem_canvas = tk.Canvas(body, width=290, height=10,
                                    bg=BAR_BG, highlightthickness=0)
        self.mem_canvas.pack(fill="x", padx=12, pady=(2, 4))
        self.lbl_mem = tk.Label(body, text="VRAM -- / --", bg=BG, fg=DIM,
                                font=self.f_small, anchor="w")
        self.lbl_mem.pack(fill="x", padx=12)

        # Stat grid ---------------------------------------------------------
        grid = tk.Frame(body, bg=BG)
        grid.pack(fill="x", pady=(4, 0))
        self.v_temp = self._row(grid, 0, "Temp")
        self.v_power = self._row(grid, 1, "Power")
        self.v_pstate = self._row(grid, 2, "P-State")
        self.v_clocks = self._row(grid, 3, "Clocks")
        self.v_fan = self._row(grid, 4, "Fan")
        self.v_pcie = self._row(grid, 5, "PCIe")
        self.v_encdec = self._row(grid, 6, "Enc/Dec")
        self.v_cpu = self._row(grid, 7, "CPU")
        grid.columnconfigure(0, weight=1)

        # AI section ---------------------------------------------------------
        self.ai_frame = tk.Frame(body, bg=BG)
        self.ai_frame.pack(fill="x", pady=(4, 0))
        self.lbl_ai_title = tk.Label(self.ai_frame, text="GPU processes",
                                     bg=BG, fg=DIM, font=self.f_small,
                                     anchor="w")
        self.lbl_ai_title.pack(fill="x", padx=12)
        self.ai_lines: list[tk.Label] = []

        self.lbl_summary = tk.Label(body, text="", bg=BG, fg=DIM,
                                    font=self.f_small, anchor="w",
                                    justify="left")
        self.lbl_summary.pack(fill="x", padx=12, pady=(2, 0))

        # Footer ---------------------------------------------------------------
        self.lbl_footer = tk.Label(self.root, text="", bg=BG, fg=DIM,
                                   font=self.f_small, anchor="w")
        self.lbl_footer.grid(row=2, column=0, columnspan=2, sticky="ew",
                             padx=12, pady=(0, 6))
        self.root.columnconfigure(0, weight=1)

        # Hover tooltips ---------------------------------------------------
        self._tip(self.lbl_title, "gpu_name")
        self._tip(self.lbl_util, "gpu")
        self._tip(self.spark, "spark")
        self._tip(self.mem_canvas, "vram")
        self._tip(self.lbl_mem, "vram")
        self._tip(self.v_temp, "temp")
        self._tip(self.v_power, "power")
        self._tip(self.v_pstate, "pstate")
        self._tip(self.v_clocks, "clocks")
        self._tip(self.v_fan, "fan")
        self._tip(self.v_pcie, "pcie")
        self._tip(self.v_encdec, "encdec")
        self._tip(self.v_cpu, "cpu")
        self._tip(self.lbl_ai_dot, "ai")
        self._tip(self.lbl_summary, "summary")

    def _tip(self, widget: tk.Widget, key: str) -> None:
        Tooltip(widget, lambda k=key: self._tooltip_text(k))

    def _tooltip_text(self, key: str) -> str:
        d = self.last_data
        if not d:
            return ""
        name = d.get("name", "this GPU")
        mem_total = self._fmt(d.get("mem_total"))
        pwr_limit = self._fmt(d.get("power_limit"))
        gmax = self._fmt(d.get("clock_gpu_max"))
        mmax = self._fmt(d.get("clock_mem_max"))

        texts = {
            "gpu_name": (
                f"{name}\n"
                f"The GPU this widget monitors (index {d.get('index', '?')}). "
                "All ranges below are shown for this card."),
            "gpu": (
                "GPU Utilization\n"
                "Share of time the shader cores were busy (0-100%).\n"
                "Local LLMs: prompt processing spikes to 90-100%; token "
                "generation usually sits at 30-80% because it is limited by "
                "memory bandwidth, not compute."),
            "spark": (
                "Utilization history\n"
                "Rolling chart of GPU utilization over roughly the last "
                f"{HISTORY_LEN} samples (about {HISTORY_LEN * self.interval_ms / 60000:.0f} "
                "minutes at the current refresh rate).\n"
                "Color follows the latest value: green < 70%, yellow < 90%, "
                "red >= 90%."),
            "vram": (
                "VRAM Usage\n"
                f"Video memory in use vs. the total on this card "
                f"({mem_total} MiB).\n"
                "Bar segments: green = AI/LLM processes, blue = other GPU "
                "apps (browsers, desktop...), dark = free.\n"
                "Note: the split between model weights, KV cache and "
                "runtime overhead happens inside each inference engine and "
                "is not exported to external tools. With Ollama running, "
                "loaded model names and their footprint are shown in the "
                "AI panel."),
            "temp": (
                "GPU Temperature\n"
                "Graphics die temperature in degrees Celsius.\n"
                "Typical range on this card: ~30-50 C idle, 60-85 C under "
                "load. Modern NVIDIA cards start throttling around 83-91 C."),
            "power": (
                "Power Usage\n"
                f"Board power draw vs. the configured limit "
                f"({pwr_limit} W on this card).\n"
                "Idle: ~15-60 W. Prompt processing or training can push "
                "close to the limit; sustained draws near it may reduce "
                "boost clocks."),
            "pstate": (
                "P-State (power state)\n"
                "The GPU's idle/performance state: P0 = maximum "
                "performance, P8 = deepest idle.\n"
                "Idle desktop: P5-P8. A loaded LLM or inference burst "
                "usually holds P0-P2. Lower number = more performance."),
            "clocks": (
                "Clock Speeds\n"
                f"Current graphics / memory clocks vs. this card's "
                f"maxima (graphics up to {gmax} MHz, memory up to {mmax} "
                "MHz).\n"
                "Clocks drop in deep P-states and ramp up under load."),
            "fan": (
                "Fan Speed\n"
                "Cooling fan duty cycle (0-100%).\n"
                "Many cards keep fans stopped below a temperature "
                "threshold (0 dB / fan-stop mode), so 0% at low temps is "
                "normal, not a fault."),
            "pcie": (
                "PCIe Link Generation\n"
                "Current PCIe generation of the GPU link.\n"
                "Gen 4 x16 ~= 32 GB/s, Gen 3 x16 ~= 16 GB/s. The link may "
                "downshift when idle to save power - it ramps back up under "
                "load, which is normal."),
            "encdec": (
                "Encoder / Decoder Utilization\n"
                "Load of the dedicated NVENC / NVDEC media engines "
                "(0-100%).\n"
                "Expected to be 0% for LLM workloads; useful when streaming, "
                "recording or transcoding video."),
            "cpu": (
                "CPU Load\n"
                "Overall processor busy percentage (0-100%).\n"
                "Helps spot CPU-side bottlenecks such as prompt "
                "tokenization or layers offloaded to the CPU."),
            "ai": (
                "AI Activity\n"
                "Green when at least one recognized AI/LLM process "
                "(Ollama, llama.cpp, vLLM, CUDA/Python apps...) is using "
                "the GPU.\n"
                "Under Windows WDDM the driver lists every GPU process, so "
                "only known AI runtimes are highlighted here."),
            "summary": (
                "AI Session Average\n"
                "Average GPU utilization while AI processes were loaded - "
                "the effective compute your LLM actually got, averaged over "
                "the whole session, not just an instant snapshot."),
            "proc": (
                "GPU Process\n"
                "A process currently holding GPU resources, matched against "
                "known AI/LLM runtimes. Its dedicated VRAM is read from the "
                "Windows 'GPU Process Memory' counters - the same source "
                "Task Manager uses."),
            "ollama": (
                "Ollama Model\n"
                "A model currently loaded in Ollama, with its VRAM "
                "footprint as reported by the Ollama server itself. The "
                "weights vs. KV-cache split is internal to Ollama and not "
                "exposed externally."),
        }
        return texts.get(key, "")

    # -- events -------------------------------------------------------------

    def _bind_events(self) -> None:
        self.root.bind("<Button-1>", self._drag_start)
        self.root.bind("<B1-Motion>", self._drag_move)
        self.root.bind("<Button-3>", self._show_menu)
        self.root.bind("<Button-2>", self._show_menu)  # middle click too

    def _drag_start(self, event):
        self._drag_off = (event.x_root - self.root.winfo_x(),
                          event.y_root - self.root.winfo_y())

    def _drag_move(self, event):
        if getattr(self, "_drag_off", None):
            x = event.x_root - self._drag_off[0]
            y = event.y_root - self._drag_off[1]
            self.root.geometry(f"+{x}+{y}")

    def _apply_topmost(self) -> None:
        self.root.wm_attributes("-topmost", self.topmost)

    def _show_menu(self, event) -> None:
        menu = tk.Menu(self.root, tearoff=0, bg=BAR_BG, fg=FG,
                       activebackground=BG, activeforeground=ACCENT)
        menu.add_command(label="Toggle always-on-top",
                         command=self._toggle_topmost)
        rate = tk.Menu(menu, tearoff=0, bg=BAR_BG, fg=FG,
                       activebackground=BG, activeforeground=ACCENT)
        for secs in (0.5, 1, 2, 5):
            rate.add_command(
                label=f"{secs:g} s",
                command=lambda s=secs: self._set_interval(s))
        menu.add_cascade(label="Refresh interval", menu=rate)
        menu.add_command(label="Reset history", command=self._reset_history)
        menu.add_separator()
        menu.add_command(label="Exit", command=self.root.destroy)
        menu.tk_popup(event.x_root, event.y_root)

    def _toggle_topmost(self) -> None:
        self.topmost = not self.topmost
        self._apply_topmost()

    def _set_interval(self, secs: float) -> None:
        self.interval_ms = max(250, int(secs * 1000))

    def _reset_history(self) -> None:
        self.history_util.clear()
        self.history_power.clear()

    # -- rendering ------------------------------------------------------------

    def _color_for(self, value, warn, hot) -> str:
        if value is None:
            return DIM
        if value >= hot:
            return HOT
        if value >= warn:
            return WARN
        return ACCENT

    def _draw_sparkline(self) -> None:
        c = self.spark
        c.delete("all")
        w, h = int(c["width"]), int(c["height"])
        data = list(self.history_util)
        if not data:
            return
        step = w / max(1, HISTORY_LEN - 1)
        points = []
        for i, v in enumerate(data):
            x = i * step
            y = h - 2 - (max(0.0, min(100.0, v)) / 100.0) * (h - 4)
            points.extend((x, y))
        color = ACCENT if data[-1] < 70 else (WARN if data[-1] < 90 else HOT)
        c.create_line(*points, fill=color, width=2)
        c.create_line(0, h - 1, w, h - 1, fill=BAR_BG)

    def _draw_mem_meter(self, data: dict) -> None:
        """Segmented VRAM bar: AI processes | other apps | free."""
        c = self.mem_canvas
        c.delete("all")
        w = int(c.winfo_width()) or 290
        h = 10
        total = data.get("mem_total")
        used = data.get("mem_used")
        if not (total and total > 0):
            c.create_rectangle(0, 0, w, h, fill=BAR_BG, width=0)
            return

        ai = data.get("ai_mem") or 0.0
        other = data.get("other_mem") or 0.0
        segments = []
        if self.monitor.proc_mem.available and (ai + other) > 0:
            if ai > 0:
                segments.append((ai, ACCENT))
            if other > 0:
                segments.append((other, OTHER))
        elif used is not None:
            frac = max(0.0, min(1.0, used / total))
            color = (ACCENT if frac < 0.7 else
                     WARN if frac < 0.9 else HOT)
            segments.append((used, color))

        x = 0.0
        for value, color in segments:
            x2 = min(float(w), x + (value / total) * w)
            c.create_rectangle(x, 0, x2, h, fill=color, width=0)
            x = x2

    @staticmethod
    def _fmt_size(mib) -> str:
        if not mib:
            return "0 MiB"
        return f"{mib / 1024:.1f} GB" if mib >= 1024 else f"{mib:.0f} MiB"

    def _fmt(self, value, unit="", digits=0):
        if value is None:
            return "--"
        if digits:
            return f"{value:.{digits}f}{unit}"
        return f"{int(value)}{unit}"

    def _update_ai_section(self, data: dict) -> None:
        apps = data.get("apps", [])
        for line in self.ai_lines:
            line.destroy()
        self.ai_lines.clear()

        # Ollama reports actual model names + VRAM footprint
        models = data.get("ollama_models")
        if models:
            for mname, msize in models[:3]:
                lbl = tk.Label(self.ai_frame,
                               text=f"  ▸ {mname}  ({self._fmt_size(msize)})",
                               bg=BG, fg=ACCENT, font=("Consolas", 9),
                               anchor="w")
                lbl.pack(fill="x", padx=12)
                Tooltip(lbl, lambda: self._tooltip_text("ollama"))
                self.ai_lines.append(lbl)

        if apps:
            self.lbl_ai_dot.configure(fg=ACCENT, text="● AI ACTIVE")
            for app in apps[:4]:
                name = app["name"] or f"PID {app['pid']}"
                # shorten common runtime paths
                name = name.replace("\\", "/").split("/")[-1]
                mem = app.get("mem")
                suffix = f"  ({self._fmt(mem, ' MiB')})" if mem else ""
                lbl = tk.Label(self.ai_frame, text=f"  {name}{suffix}",
                               bg=BG, fg=FG, font=("Consolas", 9),
                               anchor="w")
                lbl.pack(fill="x", padx=12)
                Tooltip(lbl, lambda: self._tooltip_text("proc"))
                self.ai_lines.append(lbl)
            if len(apps) > 4:
                more = tk.Label(self.ai_frame,
                                text=f"  +{len(apps) - 4} more",
                                bg=BG, fg=DIM, font=self.f_small, anchor="w")
                more.pack(fill="x", padx=12)
                self.ai_lines.append(more)
        else:
            self.lbl_ai_dot.configure(fg=DIM, text="AI idle")

        # Session summary: effective usage while an LLM was loaded
        session = self.monitor.session
        last = self.monitor.last_session
        text = ""
        if session is not None and len(session["samples"]) >= 2:
            s = session["samples"]
            avg = sum(s) / len(s)
            mins = (time.time() - session["start"]) / 60
            text = (f"AI session: avg GPU {avg:.0f}% "
                    f"over {mins:.1f} min")
        elif last is not None:
            text = (f"Last AI run: avg GPU {last['avg']:.0f}% "
                    f"over {last['duration'] / 60:.1f} min")
        self.lbl_summary.configure(text=text)

    def _tick(self) -> None:
        try:
            data = self.monitor.sample()
            self._render(data)
            self.error_shown = False
        except Exception as exc:  # keep the widget alive on transient errors
            if not self.error_shown:
                self.lbl_footer.configure(
                    text=f"Error: {exc}", fg=HOT)
                self.error_shown = True
        self.root.after(self.interval_ms, self._tick)

    def _render(self, data: dict) -> None:
        self.last_data = data
        util = data["util"]
        self.history_util.append(util if util is not None else 0.0)
        if data["power_draw"] is not None:
            self.history_power.append(data["power_draw"])

        name = data["name"]
        self.lbl_title.configure(
            text=f"{APP_TITLE}  ·  GPU {data['index']}  ·  {name}")

        self.lbl_util.configure(
            text=self._fmt(util, " %"),
            fg=self._color_for(util, 70, 90))
        self._draw_sparkline()

        self._draw_mem_meter(data)
        breakdown = ""
        if self.monitor.proc_mem.available:
            breakdown = (f"   AI {self._fmt_size(data.get('ai_mem'))}"
                         f" · other {self._fmt_size(data.get('other_mem'))}")
        self.lbl_mem.configure(
            text=f"VRAM  {self._fmt(data['mem_used'])} / "
                 f"{self._fmt(data['mem_total'])} MiB{breakdown}")

        self.v_temp.configure(text=self._fmt(data["temp"], " °C"),
                              fg=self._color_for(data["temp"], 75, 85))
        self.v_power.configure(
            text=f"{self._fmt(data['power_draw'], '', 1)} / "
                 f"{self._fmt(data['power_limit'])} W",
            fg=self._color_for(
                None if data["power_draw"] is None or not data["power_limit"]
                else 100 * data["power_draw"] / data["power_limit"], 70, 90))
        pstate = data["pstate"] or "--"
        self.v_pstate.configure(
            text=pstate,
            fg=DIM if pstate.startswith("P") and int(pstate[1:] or 0) >= 5
            else ACCENT)
        self.v_clocks.configure(
            text=f"{self._fmt(data['clock_gpu'])} / "
                 f"{self._fmt(data['clock_mem'])} MHz")
        fan = data["fan"]
        self.v_fan.configure(
            text=self._fmt(fan, " %") if fan else "0 % (fanless/idle)",
            fg=self._color_for(fan, 70, 85))
        gen = data["pcie_gen"]
        self.v_pcie.configure(text=f"Gen {int(gen) if gen else '--'}")
        self.v_encdec.configure(
            text=f"{self._fmt(data['enc_util'], ' %')} / "
                 f"{self._fmt(data['dec_util'], ' %')}")
        self.v_cpu.configure(
            text=self._fmt(data["cpu"], " %"),
            fg=self._color_for(data["cpu"], 70, 90))

        self._update_ai_section(data)
        self.lbl_footer.configure(text=f"Updated {time.strftime('%H:%M:%S')}",
                                  fg=DIM)


# --------------------------------------------------------------------------
# Entry point
# --------------------------------------------------------------------------

def run_check() -> int:
    """Print a couple of samples of every metric - diagnostics."""
    monitor = GpuMonitor()
    monitor.sample()  # first CPU sample only establishes a baseline
    time.sleep(0.5)
    data = monitor.sample()
    for key, value in data.items():
        print(f"{key:>18}: {value}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=APP_TITLE)
    parser.add_argument("--check", action="store_true",
                        help="print one data sample and exit")
    args = parser.parse_args()

    try:
        monitor = GpuMonitor()
    except FileNotFoundError as exc:
        print(exc)
        return 1

    if args.check:
        return run_check()

    root = tk.Tk()
    GpuWidget(root, monitor)
    root.mainloop()
    return 0


if __name__ == "__main__":
    sys.exit(main())