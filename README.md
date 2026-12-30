# GPU Widget

A tiny, always-on-top desktop widget for Windows that shows live NVIDIA GPU
statistics — built for keeping an eye on the **effective GPU usage when
running local LLMs**.

Zero dependencies: pure Python 3 standard library (tkinter UI, `nvidia-smi`
for GPU data, Win32 API for CPU load). One file, no pip installs, no build
step.

![Widget showing GPU utilization, VRAM, temperature, power, P-state and
active GPU processes](docs/screenshot.png)

> *Add your own screenshot to `docs/screenshot.png` — the widget is small
> and easy to capture.*

## Features

- **GPU utilization** as a big number plus a rolling sparkline (last ~2 min)
- **VRAM usage** as a segmented meter: green = AI/LLM processes, blue =
  other GPU apps, dark = free. Per-process VRAM comes from the Windows
  GPU memory counters (the same source Task Manager uses), because
  nvidia-smi cannot report it under WDDM. When Ollama is running, loaded
  model names and their VRAM footprint are shown too.
- **Temperature**, **fan speed**, **PCIe link generation**
- **Power draw vs. power limit** in watts
- **P-State** — the GPU's idle/power state (P0 = max performance,
  P8 = deepest idle). A local LLM keeps the card at P0 while it is loaded
  and serving.
- **Graphics / memory clocks**
- **Encoder / decoder utilization** (useful for video workloads)
- **Overall CPU load** for comparison
- **AI panel**: lists the compute processes currently holding GPU memory
  (e.g. `ollama.exe`, `python.exe` running llama.cpp) with their VRAM, and
  tracks the **average GPU utilization of the current AI session** — so you
  can see how much compute your LLM actually gets, not just the instant
  number.
- Always-on-top, semi-transparent, draggable, right-click menu to change
  refresh rate or exit

## Requirements

- Windows 10/11
- An **NVIDIA GPU** with drivers installed (`nvidia-smi` must be available —
  it ships with the driver and normally lives in `C:\Windows\System32`)
- **Python 3.9+** with tkinter (the standard installer from
  [python.org](https://www.python.org/downloads/) includes it)

## Native build (recommended)

The C# source (`gpu_widget.cs`) is a 1:1 port of the Python widget and
compiles with the C# compiler built into Windows — no SDK, no runtime
install, no dependencies. The result is a single ~50 KB `.exe`:

```
build_native.bat
```

(or manually:)

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe ^
  /codepage:65001 /out:dist_native\GpuWidget.exe gpu_widget.cs ^
  /reference:System.dll /reference:System.Core.dll ^
  /reference:System.Windows.Forms.dll /reference:System.Drawing.dll ^
  /reference:"C:\Windows\Microsoft.NET\assembly\GAC_MSIL\System.Net.Http\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Net.Http.dll"
```

Check a one-shot data sample with `GpuWidget.exe --check` (also written
to `dist_native\gpu_check_last.txt`).

### Python version (alternative)

`gpu_widget.py` is the original implementation (Python 3.8+, tkinter,
zero dependencies) and stays feature-identical. To bundle it as a
single-file exe (~11 MB), use [PyInstaller](https://pyinstaller.org):

```
pip install pyinstaller
pyinstaller --onefile --noconsole --name GpuWidget gpu_widget.py
```

## Usage

```bat
python gpu_widget.py
```

or double-click **`launch_gpu_widget.bat`** (runs without a console window).

Diagnostics — print one sample of every metric and exit:

```bat
python gpu_widget.py --check
```

### Controls

| Action | Effect |
| --- | --- |
| Drag the title bar | Move the widget |
| Right-click | Menu: always-on-top, refresh interval, reset history, exit |

### Start without a console window

`launch_gpu_widget.bat` uses `pythonw.exe`, so no black console window
appears behind the widget. Run it directly or create a desktop shortcut to
it.

### Auto-start at login

1. Press `Win + R`, type `shell:startup` and press Enter.
2. Place a shortcut to `launch_gpu_widget.bat` in that folder.

The widget will then start (console-free) every time you log in. To stop
it from starting automatically, delete the shortcut from the Startup folder.

## What the metrics mean

| Metric | Meaning |
| --- | --- |
| GPU | 3D/compute utilization — how busy the shader cores are |
| VRAM | Allocated vs. total video memory, segmented by AI processes vs. other GPU apps. A loaded LLM reserves most of it |
| Temp | GPU die temperature (°C) |
| Power | Current draw vs. configured power limit |
| P-State | Performance state; P0 is max performance, higher numbers are deeper idle. This is the GPU equivalent of a CPU idle state |
| Clocks | Current graphics / memory clock speeds |
| Enc/Dec | Hardware video encode/decode engine load |
| CPU | Overall processor load |
| AI ACTIVE | At least one compute process is using the GPU |
| AI session | Average GPU utilization since a compute process appeared — the number that tells you how hard your LLM is actually working |

### A note on "C-States"

C-States are a **CPU** power concept and are not exposed per-core by Windows
to ordinary userspace APIs, so this widget shows the GPU's own idle states
(**P-States**) plus overall CPU load instead.

## Tips for LLM monitoring

- If **VRAM is nearly full but GPU % is low**, you are memory-bandwidth
  bound — typical for token generation with small batches.
- If **GPU % is high during prompt processing** and drops while generating,
  that is normal for llama.cpp/Ollama-style inference.
- A model staying resident shows up in the AI panel even while idle; the
  "AI session" average covers the whole time it was loaded.
- The split between **model weights, KV cache and runtime overhead**
  happens inside each inference engine and is not exported to external
  tools — no third-party widget can show it. With Ollama, the loaded
  model names and their total footprint appear in the AI panel.

## Project layout

```
gpu-widget/
├── gpu_widget.py           # the whole widget (single file)
├── launch_gpu_widget.bat   # start without a console window
├── README.md
├── LICENSE                 # MIT
└── .gitignore
```

## License

[MIT](LICENSE)