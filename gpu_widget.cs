// ---------------------------------------------------------------------------
// GPU Widget - native C# WinForms port of gpu_widget.py
//
// A tiny always-on-top desktop widget for Windows. Shows live NVIDIA GPU
// statistics (utilization, memory, temperature, power draw, P-state, clocks,
// fan, PCIe link, encoder/decoder load), overall CPU load, and the compute
// processes currently using the GPU so you can see the *effective* GPU usage
// while running local LLMs.
//
// Zero external dependencies: .NET Framework 4 + WinForms, nvidia-smi for
// GPU data, Win32 API for CPU load, typeperf for per-process VRAM.
//
// Usage:
//     GpuWidget.exe            run the widget
//     GpuWidget.exe --check    print one data sample and exit
//
// Right-click the widget for options (topmost, refresh rate, exit).
// Drag anywhere to move it.
//
// NOTE: written in strict C# 5 (the built-in csc.exe at
// C:\Windows\Microsoft.NET\Framework64\v4.0.30319 does not support string
// interpolation, null-conditional operators, nameof, etc.).
// ---------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Runtime.InteropServices;

// ---------------------------------------------------------------------------
// Constants / theme
// ---------------------------------------------------------------------------

static class Theme
{
    public static Color Hex(string hex)
    {
        return Color.FromArgb(
            Convert.ToInt32(hex.Substring(1, 2), 16),
            Convert.ToInt32(hex.Substring(3, 2), 16),
            Convert.ToInt32(hex.Substring(5, 2), 16));
    }

    public static readonly Color Bg     = Hex("#1e1e2e"); // window background
    public static readonly Color Fg     = Hex("#cdd6f4"); // main text
    public static readonly Color Dim    = Hex("#7f849c"); // secondary text
    public static readonly Color Accent = Hex("#a6e3a1"); // healthy / active green
    public static readonly Color Warn   = Hex("#f9e2af"); // warning yellow
    public static readonly Color Hot    = Hex("#f38ba8"); // hot / critical red
    public static readonly Color BarBg  = Hex("#313244"); // meter background
    public static readonly Color Other  = Hex("#89b4fa"); // non-AI GPU apps (blue)
    public static readonly Color TitleBg = Hex("#11111b"); // title bar / tooltip bg
}

static class Consts
{
    public const string AppTitle = "GPU Widget";

    public const int HistoryLen = 120;        // sparkline history samples
    public const int AiSummarySecs = 120;     // keep "last AI run" summary visible this long

    // Under WDDM, nvidia-smi lists *every* GPU process (Explorer, browsers,
    // ...). Only these substrings in the executable path mark a process as an
    // AI/LLM workload for the "AI ACTIVE" indicator and session statistics.
    public static readonly string[] AiKeywords = new string[] {
        "ollama", "llama", "llm", "vllm", "kobold", "oobabooga",
        "text-generation", "comfyui", "stable-diffusion", "lmstudio",
        "lm studio", "jan", "gpt4all", "cuda", "exllama", "ggml",
        "python", "conda", "tabby", "tgi", "whisper",
    };

    public const string NvidiaFields =
        "index,name," +
        "utilization.gpu,utilization.memory," +
        "memory.used,memory.total," +
        "temperature.gpu," +
        "power.draw,power.limit," +
        "clocks.current.graphics,clocks.current.memory," +
        "clocks.max.graphics,clocks.max.memory," +
        "pstate,fan.speed," +
        "pcie.link.gen.current," +
        "utilization.encoder,utilization.decoder";
}

// ---------------------------------------------------------------------------
// Small helpers
// ---------------------------------------------------------------------------

static class Helpers
{
    // Locate nvidia-smi like shutil.which would: PATH first, then System32.
    public static string FindNvidiaSmi()
    {
        string pathEnv = Environment.GetEnvironmentVariable("Path") ?? "";
        string[] dirs = pathEnv.Split(';');
        for (int i = 0; i < dirs.Length; i++)
        {
            string dir = dirs[i].Trim().Trim('"');
            if (dir.Length == 0) continue;
            foreach (string name in new string[] { "nvidia-smi.exe", "nvidia-smi" })
            {
                string candidate = Path.Combine(dir, name);
                try
                {
                    if (File.Exists(candidate)) return candidate;
                }
                catch (Exception) { }
            }
        }
        string sys32 = @"C:\Windows\System32\nvidia-smi.exe";
        if (File.Exists(sys32)) return sys32;
        throw new FileNotFoundException(
            "nvidia-smi not found. This widget requires an NVIDIA GPU with drivers installed.");
    }

    // Parse an nvidia-smi numeric field; "[N/A]" / "N/A" / empty -> null.
    public static double? ToFloat(string text)
    {
        if (text == null) return null;
        text = text.Trim();
        if (text.Length == 0 || text.StartsWith("[") ||
            text.ToLowerInvariant() == "n/a")
            return null;
        double value;
        if (double.TryParse(text.Replace(",", "."), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value))
            return value;
        return null;
    }

    // Run a process with CREATE_NO_WINDOW, capture output, enforce a timeout.
    public static string RunCaptured(string fileName, string arguments, int timeoutMs)
    {
        using (Process p = new Process())
        {
            p.StartInfo.FileName = fileName;
            p.StartInfo.Arguments = arguments;
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.CreateNoWindow = true; // never flash a console
            p.StartInfo.RedirectStandardOutput = true;
            p.StartInfo.RedirectStandardError = true;
            p.Start();

            StringBuilder err = new StringBuilder();
            Thread errThread = new Thread(delegate()
            {
                try { err.Append(p.StandardError.ReadToEnd()); }
                catch (Exception) { }
            });
            errThread.IsBackground = true;
            errThread.Start();

            string stdout = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch (Exception) { }
                throw new Exception("process timed out: " + fileName);
            }
            errThread.Join(2000);
            if (p.ExitCode != 0)
            {
                string msg = err.ToString().Trim();
                throw new Exception(msg.Length > 0 ? msg : fileName + " failed");
            }
            return stdout;
        }
    }

    // Split one CSV line honouring quoted fields (typeperf output).
    public static List<string> SplitCsv(string line)
    {
        List<string> result = new List<string>();
        StringBuilder sb = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"') inQuotes = !inQuotes;
            else if (c == ',' && !inQuotes) { result.Add(sb.ToString()); sb.Length = 0; }
            else sb.Append(c);
        }
        result.Add(sb.ToString());
        return result;
    }
}

// ---------------------------------------------------------------------------
// CPU load via GetSystemTimes (no dependencies)
// ---------------------------------------------------------------------------

class CpuLoad
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private bool _haveLast = false;
    private long _lastIdle = 0;
    private long _lastTotal = 0;

    public double? Percent()
    {
        long idle, kernel, user;
        if (!GetSystemTimes(out idle, out kernel, out user)) return null;
        // kernel includes idle time, so total = kernel + user
        long total = kernel + user;
        double? result = null;
        if (_haveLast && total > _lastTotal)
        {
            double dt = (double)(total - _lastTotal);
            double di = (double)(idle - _lastIdle);
            result = 100.0 * (1.0 - di / dt);
            if (result < 0.0) result = 0.0;
            if (result > 100.0) result = 100.0;
        }
        _lastIdle = idle;
        _lastTotal = total;
        _haveLast = true;
        return result;
    }
}

// ---------------------------------------------------------------------------
// Per-process dedicated GPU memory via the "GPU Process Memory" counters
// ---------------------------------------------------------------------------

class ProcGpuMemory
{
    private const string Counter = "\\GPU Process Memory(*)\\Dedicated Usage";
    private const int RefreshSecs = 10;

    public volatile bool Available = false;

    private Dictionary<string, double> _perPid = new Dictionary<string, double>();
    private readonly object _lock = new object();
    private readonly ManualResetEvent _stop = new ManualResetEvent(false);
    private readonly Thread _thread;

    public ProcGpuMemory()
    {
        _thread = new Thread(new ThreadStart(ThreadLoop));
        _thread.IsBackground = true;
        _thread.Start();
    }

    private void ThreadLoop()
    {
        while (true)
        {
            try
            {
                Dictionary<string, double> snapshot = Collect();
                lock (_lock)
                {
                    _perPid = snapshot;
                    Available = true;
                }
            }
            catch (Exception) { /* keep the sampler alive on transient errors */ }
            if (_stop.WaitOne(RefreshSecs * 1000)) break;
        }
    }

    private Dictionary<string, double> Collect()
    {
        string stdout = Helpers.RunCaptured(
            "typeperf", "\"" + Counter + "\" -sc 1", 30000);

        // Keep only real CSV lines (header + one sample); typeperf may
        // print status messages around them.
        List<string> lines = new List<string>();
        foreach (string ln in stdout.Replace("\r\n", "\n").Split('\n'))
        {
            if (ln.StartsWith("\"")) lines.Add(ln);
        }
        if (lines.Count < 2) throw new Exception("no CSV data from typeperf");

        List<string> header = Helpers.SplitCsv(lines[0]);
        List<string> values = Helpers.SplitCsv(lines[1]);
        Regex pidRe = new Regex(@"pid_(\d+)_luid_(\S+?)_phys_");
        Dictionary<string, double> snapshot = new Dictionary<string, double>();
        for (int i = 1; i < header.Count && i < values.Count; i++)
        {
            Match m = pidRe.Match(header[i]);
            if (!m.Success) continue;
            double bytes;
            if (!double.TryParse(values[i].Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out bytes))
                continue;
            double mib = bytes / (1024.0 * 1024.0);
            if (mib > 0)
            {
                string key = m.Groups[1].Value + "|" + m.Groups[2].Value;
                double cur;
                snapshot.TryGetValue(key, out cur);
                snapshot[key] = cur + mib;
            }
        }
        return snapshot;
    }

    // Latest {("pid|luid"): dedicated MiB} snapshot. Empty until the first
    // typeperf run completes. The LUID part distinguishes physical adapters.
    public Dictionary<string, double> Sample()
    {
        lock (_lock)
        {
            return new Dictionary<string, double>(_perPid);
        }
    }
}

// ---------------------------------------------------------------------------
// Data model
// ---------------------------------------------------------------------------

class ProcApp
{
    public string Pid = "";
    public string Name = "";
    public double? Mem = null;
}

class OllamaModel
{
    public string Name = "?";
    public double SizeMib = 0.0;
}

class GpuData
{
    public string Index = "0";
    public string Name = "Unknown GPU";
    public string Pstate = "";
    public double? Util;
    public double? MemUtil;
    public double? MemUsed;
    public double? MemTotal;
    public double? Temp;
    public double? PowerDraw;
    public double? PowerLimit;
    public double? ClockGpu;
    public double? ClockMem;
    public double? ClockGpuMax;
    public double? ClockMemMax;
    public double? Fan;
    public double? PcieGen;
    public double? EncUtil;
    public double? DecUtil;
    public double? Cpu;
    public double? AiMem;
    public double? OtherMem;
    public List<ProcApp> Apps = new List<ProcApp>();
    public List<OllamaModel> OllamaModels = null;
}

class AiSession
{
    public double Start;
    public List<double> Samples = new List<double>();
}

class LastSession
{
    public double Avg;
    public double DurationSecs;
}

// ---------------------------------------------------------------------------
// Monitor: collects GPU + CPU stats by shelling out to nvidia-smi
// ---------------------------------------------------------------------------

class GpuMonitor
{
    private static readonly DateTime Epoch =
        new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static double NowSecs()
    {
        return (DateTime.UtcNow - Epoch).TotalSeconds;
    }

    private readonly string _smi;
    private readonly CpuLoad _cpu = new CpuLoad();
    public readonly ProcGpuMemory ProcMem = new ProcGpuMemory();

    // AI session tracking: "effective GPU usage while running LLMs"
    private AiSession _session = null;       // active session
    private LastSession _lastSession = null; // finished session summary
    private double _lastSessionEnd = 0.0;

    private static readonly HttpClient _http = new HttpClient();

    public GpuMonitor()
    {
        _smi = Helpers.FindNvidiaSmi();
    }

    public AiSession Session { get { return _session; } }
    public LastSession LastSession { get { return _lastSession; } }

    private static bool IsAiProcess(string name)
    {
        string lowered = (name ?? "").ToLowerInvariant();
        foreach (string kw in Consts.AiKeywords)
        {
            if (lowered.Contains(kw)) return true;
        }
        return false;
    }

    private string QueryGpuRaw(string args)
    {
        return Helpers.RunCaptured(_smi, args, 10000);
    }

    private GpuData QueryGpu()
    {
        string raw = QueryGpuRaw(
            "--query-gpu=" + Consts.NvidiaFields +
            " --format=csv,noheader,nounits");
        string line = raw.Trim().Split('\n')[0].TrimEnd('\r');
        string[] parts = line.Split(',');
        string[] keys = Consts.NvidiaFields.Split(',');
        Dictionary<string, string> data = new Dictionary<string, string>();
        for (int i = 0; i < keys.Length && i < parts.Length; i++)
        {
            data[keys[i].Trim()] = parts[i].Trim();
        }

        GpuData d = new GpuData();
        string v;
        d.Index = data.TryGetValue("index", out v) ? v : "0";
        d.Name = data.TryGetValue("name", out v) ? v : "Unknown GPU";
        d.Util = Helpers.ToFloat(data.TryGetValue("utilization.gpu", out v) ? v : "");
        d.MemUtil = Helpers.ToFloat(data.TryGetValue("utilization.memory", out v) ? v : "");
        d.MemUsed = Helpers.ToFloat(data.TryGetValue("memory.used", out v) ? v : "");
        d.MemTotal = Helpers.ToFloat(data.TryGetValue("memory.total", out v) ? v : "");
        d.Temp = Helpers.ToFloat(data.TryGetValue("temperature.gpu", out v) ? v : "");
        d.PowerDraw = Helpers.ToFloat(data.TryGetValue("power.draw", out v) ? v : "");
        d.PowerLimit = Helpers.ToFloat(data.TryGetValue("power.limit", out v) ? v : "");
        d.ClockGpu = Helpers.ToFloat(data.TryGetValue("clocks.current.graphics", out v) ? v : "");
        d.ClockMem = Helpers.ToFloat(data.TryGetValue("clocks.current.memory", out v) ? v : "");
        d.ClockGpuMax = Helpers.ToFloat(data.TryGetValue("clocks.max.graphics", out v) ? v : "");
        d.ClockMemMax = Helpers.ToFloat(data.TryGetValue("clocks.max.memory", out v) ? v : "");
        d.Pstate = data.TryGetValue("pstate", out v) ? v.Trim() : "";
        d.Fan = Helpers.ToFloat(data.TryGetValue("fan.speed", out v) ? v : "");
        d.PcieGen = Helpers.ToFloat(data.TryGetValue("pcie.link.gen.current", out v) ? v : "");
        d.EncUtil = Helpers.ToFloat(data.TryGetValue("utilization.encoder", out v) ? v : "");
        d.DecUtil = Helpers.ToFloat(data.TryGetValue("utilization.decoder", out v) ? v : "");
        return d;
    }

    private List<ProcApp> QueryComputeApps()
    {
        List<ProcApp> apps = new List<ProcApp>();
        string raw;
        try
        {
            raw = QueryGpuRaw(
                "--query-compute-apps=pid,process_name,used_gpu_memory" +
                " --format=csv,noheader,nounits");
        }
        catch (Exception)
        {
            return apps;
        }
        foreach (string line in raw.Trim().Split('\n'))
        {
            string ln = line.TrimEnd('\r');
            if (ln.Trim().Length == 0) continue;
            string[] parts = ln.Split(',');
            if (parts.Length >= 3)
            {
                ProcApp a = new ProcApp();
                a.Pid = parts[0].Trim();
                a.Name = parts[1].Trim();
                a.Mem = Helpers.ToFloat(parts[2]);
                apps.Add(a);
            }
        }
        return apps;
    }

    // Best-effort model list from a local Ollama server, if any.
    private List<OllamaModel> QueryOllamaModels()
    {
        try
        {
            _http.Timeout = TimeSpan.FromSeconds(1.0);
            using (HttpRequestMessage req = new HttpRequestMessage(
                HttpMethod.Get, "http://127.0.0.1:11434/api/ps"))
            {
                req.Headers.Accept.Add(
                    new MediaTypeWithQualityHeaderValue("application/json"));
                using (HttpResponseMessage resp = _http.SendAsync(req).Result)
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    string body = resp.Content.ReadAsStringAsync().Result;
                    return ParseOllamaModels(body);
                }
            }
        }
        catch (Exception)
        {
            return null; // Ollama absent -> fail silently
        }
    }

    // Minimal JSON parsing for {"models":[{"name":"...","size_vram":123,...}]}
    private static List<OllamaModel> ParseOllamaModels(string body)
    {
        List<OllamaModel> models = new List<OllamaModel>();
        Match arr = Regex.Match(body, "\"models\"\\s*:\\s*\\[(.*?)\\]",
            RegexOptions.Singleline);
        if (!arr.Success) return models;
        MatchCollection objs = Regex.Matches(arr.Groups[1].Value, @"\{[^{}]*\}");
        Regex nameRe = new Regex("\"name\"\\s*:\\s*\"([^\"]*)\"");
        Regex sizeRe = new Regex("\"size_vram\"\\s*:\\s*([0-9]+(?:\\.[0-9]+)?)");
        Regex sizeAltRe = new Regex("\"size\"\\s*:\\s*([0-9]+(?:\\.[0-9]+)?)");
        foreach (Match obj in objs)
        {
            string text = obj.Value;
            OllamaModel m = new OllamaModel();
            Match nm = nameRe.Match(text);
            if (nm.Success) m.Name = nm.Groups[1].Value;
            double bytes = 0.0;
            Match sz = sizeRe.Match(text);
            if (!sz.Success) sz = sizeAltRe.Match(text);
            if (sz.Success)
            {
                double.TryParse(sz.Groups[1].Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out bytes);
            }
            m.SizeMib = bytes / 1e6;
            models.Add(m);
        }
        return models;
    }

    private static bool IsDigits(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s)
        {
            if (c < '0' || c > '9') return false;
        }
        return true;
    }

    public GpuData Sample()
    {
        GpuData data = QueryGpu();
        List<ProcApp> allApps = QueryComputeApps();
        List<ProcApp> apps = new List<ProcApp>();
        foreach (ProcApp a in allApps)
        {
            if (IsAiProcess(a.Name)) apps.Add(a);
        }
        data.Apps = apps;
        data.Cpu = _cpu.Percent();
        double now = NowSecs();

        // Per-process dedicated VRAM from Windows GPU memory counters.
        // Keys are "pid|adapter LUID"; group by adapter and keep the one
        // being monitored: the adapter hosting AI processes, or failing
        // that, the adapter with the most GPU memory in use.
        Dictionary<string, double> per = ProcMem.Sample();
        HashSet<int> aiPids = new HashSet<int>();
        foreach (ProcApp a in apps)
        {
            if (IsDigits(a.Pid)) aiPids.Add(int.Parse(a.Pid, CultureInfo.InvariantCulture));
        }

        Dictionary<string, Dictionary<int, double>> groups =
            new Dictionary<string, Dictionary<int, double>>();
        foreach (KeyValuePair<string, double> kv in per)
        {
            int sep = kv.Key.IndexOf('|');
            int pid = int.Parse(kv.Key.Substring(0, sep), CultureInfo.InvariantCulture);
            string luid = kv.Key.Substring(sep + 1);
            Dictionary<int, double> usage;
            if (!groups.TryGetValue(luid, out usage))
            {
                usage = new Dictionary<int, double>();
                groups[luid] = usage;
            }
            double cur;
            usage.TryGetValue(pid, out cur);
            usage[pid] = cur + kv.Value;
        }

        // Adapter score: (AI memory, total memory); pick the max.
        string target = null;
        double bestAi = double.MinValue, bestTotal = double.MinValue;
        foreach (KeyValuePair<string, Dictionary<int, double>> g in groups)
        {
            double ai = 0.0, total = 0.0;
            foreach (KeyValuePair<int, double> u in g.Value)
            {
                total += u.Value;
                if (aiPids.Contains(u.Key)) ai += u.Value;
            }
            if (ai > bestAi || (ai == bestAi && total > bestTotal))
            {
                bestAi = ai;
                bestTotal = total;
                target = g.Key;
            }
        }

        Dictionary<int, double> targetUsage = null;
        if (target != null) targetUsage = groups[target];
        if (targetUsage == null) targetUsage = new Dictionary<int, double>();

        foreach (ProcApp app in apps)
        {
            if (IsDigits(app.Pid))
            {
                int pid = int.Parse(app.Pid, CultureInfo.InvariantCulture);
                double mib;
                if (targetUsage.TryGetValue(pid, out mib)) app.Mem = mib;
            }
        }
        double aiMem = 0.0;
        foreach (KeyValuePair<int, double> u in targetUsage)
        {
            if (aiPids.Contains(u.Key)) aiMem += u.Value;
        }
        // "Other apps" is derived from the driver-reported total so the
        // bar segments always add up, even when a per-process counter
        // misbehaves (some apps report impossible dedicated usage).
        if (data.MemUsed.HasValue && data.MemUsed.Value != 0)
        {
            double memUsed = data.MemUsed.Value;
            if (aiMem > memUsed) aiMem = memUsed;
            data.AiMem = aiMem;
            double other = memUsed - aiMem;
            if (other < 0.0) other = 0.0;
            data.OtherMem = other;
        }
        else
        {
            data.AiMem = aiMem;
            double totalUsage = 0.0;
            foreach (KeyValuePair<int, double> u in targetUsage) totalUsage += u.Value;
            data.OtherMem = totalUsage - aiMem;
        }

        // Optional Ollama enrichment: real model names + VRAM footprint
        bool hasOllama = false;
        foreach (ProcApp a in apps)
        {
            if (a.Name.ToLowerInvariant().Contains("ollama")) hasOllama = true;
        }
        data.OllamaModels = hasOllama ? QueryOllamaModels() : null;

        if (apps.Count > 0)
        {
            if (_session == null)
            {
                _session = new AiSession();
                _session.Start = now;
            }
            _session.Samples.Add(data.Util.HasValue ? data.Util.Value : 0.0);
            // a finished session's summary is no longer interesting
            if (now - _lastSessionEnd > Consts.AiSummarySecs)
            {
                _lastSession = null;
            }
        }
        else if (_session != null)
        {
            LastSession last = new LastSession();
            if (_session.Samples.Count > 0)
            {
                double sum = 0.0;
                foreach (double s in _session.Samples) sum += s;
                last.Avg = sum / _session.Samples.Count;
            }
            last.DurationSecs = now - _session.Start;
            _lastSession = last;
            _lastSessionEnd = now;
            _session = null;
        }

        if (_lastSession != null && now - _lastSessionEnd > Consts.AiSummarySecs)
        {
            _lastSession = null;
        }

        return data;
    }
}

// ---------------------------------------------------------------------------
// Custom tooltip: dark, borderless, word-wrapped popup shown after a delay
// ---------------------------------------------------------------------------

class TooltipForm : Form
{
    private readonly string _text;
    private readonly Font _font = new Font("Consolas", 9f);

    public TooltipForm(string text)
    {
        _text = text;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.TitleBg;
        ForeColor = Theme.Fg;
        Size measured = TextRenderer.MeasureText(
            text, _font, new Size(320, 6000),
            TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top);
        ClientSize = new Size(measured.Width + 20, measured.Height + 14);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        TextRenderer.DrawText(e.Graphics, _text, _font,
            new Rectangle(10, 7, ClientSize.Width - 20, ClientSize.Height - 14),
            Theme.Fg,
            TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top);
        // solid 1px border (tkinter relief="solid" bd=1)
        Rectangle r = new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        Color border = Theme.Hex("#45475a");
        using (Pen pen = new Pen(border, 1))
        {
            e.Graphics.DrawRectangle(pen, r);
        }
    }
}

// ---------------------------------------------------------------------------
// Sparkline control
// ---------------------------------------------------------------------------

class SparkControl : Control
{
    public readonly List<double> Data = new List<double>();

    public SparkControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Bg;
        Size = new Size(140, 34);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Theme.Bg);
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (Data.Count == 0) return;

        // GDI+ rejects point arrays shorter than two and NaN/Infinity
        // coordinates ("Parameter is not valid"), which used to crash the
        // widget on the very first sample. Sanitize and bail out early.
        double step = (double)w / Math.Max(1, Consts.HistoryLen - 1);
        List<PointF> pts = new List<PointF>();
        double last = 0.0;
        for (int i = 0; i < Data.Count; i++)
        {
            double v = Data[i];
            if (double.IsNaN(v) || double.IsInfinity(v)) continue;
            if (v < 0.0) v = 0.0;
            if (v > 100.0) v = 100.0;
            float x = (float)(i * step);
            float y = (float)(h - 2 - (v / 100.0) * (h - 5));
            pts.Add(new PointF(x, y));
            last = v;
        }
        using (Pen basePen = new Pen(Theme.BarBg, 1))
        {
            g.DrawLine(basePen, 0, h - 1, w, h - 1);
        }
        if (pts.Count < 2) return;
        PointF[] points = pts.ToArray();
        Color color = last < 70 ? Theme.Accent : (last < 90 ? Theme.Warn : Theme.Hot);

        // soft translucent fill under the curve
        if (Data.Count > 1)
        {
            List<PointF> poly = new List<PointF>(points);
            poly.Add(new PointF(points[points.Length - 1].X, h - 1));
            poly.Add(new PointF(points[0].X, h - 1));
            Color fill = Color.FromArgb(38, color);
            using (SolidBrush brush = new SolidBrush(fill))
            {
                g.FillPolygon(brush, poly.ToArray());
            }
        }
        using (Pen pen = new Pen(color, 1.6f))
        {
            pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
            pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            g.DrawLines(pen, points);
        }
    }
}

// ---------------------------------------------------------------------------
// Segmented VRAM meter: AI processes | other apps | free
// ---------------------------------------------------------------------------

class MemBarControl : Control
{
    private struct Seg { public double Value; public Color Color; }

    public bool Segmented = false; // true when per-process counters are available
    public double? Total;
    public double? Used;
    public double? AiMem;
    public double? OtherMem;

    public MemBarControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Bg;
        Size = new Size(296, 5);
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2.0f;
        GraphicsPath p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Theme.Bg);
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        if (w <= 0 || h <= 0) return;
        if (!Total.HasValue || Total.Value <= 0) return;

        double ai = AiMem.HasValue ? AiMem.Value : 0.0;
        double other = OtherMem.HasValue ? OtherMem.Value : 0.0;
        List<Seg> segments = new List<Seg>();
        if (Segmented && (ai + other) > 0)
        {
            if (ai > 0) { Seg s1; s1.Value = ai; s1.Color = Theme.Accent; segments.Add(s1); }
            if (other > 0) { Seg s2; s2.Value = other; s2.Color = Theme.Other; segments.Add(s2); }
        }
        else if (Used.HasValue)
        {
            double frac = Used.Value / Total.Value;
            if (frac < 0.0) frac = 0.0;
            if (frac > 1.0) frac = 1.0;
            Color color = frac < 0.7 ? Theme.Accent : (frac < 0.9 ? Theme.Warn : Theme.Hot);
            Seg s; s.Value = Used.Value; s.Color = color; segments.Add(s);
        }

        float radius = h / 2.0f;
        // track
        using (GraphicsPath track = RoundedRect(
                   new RectangleF(0, 0, w, h), radius))
        using (SolidBrush brush = new SolidBrush(Theme.BarBg))
        {
            g.FillPath(brush, track);
        }
        // segments clipped to the rounded track
        Region old = g.Clip;
        using (GraphicsPath track = RoundedRect(
                   new RectangleF(0, 0, w, h), radius))
        {
            g.SetClip(track, System.Drawing.Drawing2D.CombineMode.Replace);
            double x = 0.0;
            foreach (Seg seg in segments)
            {
                double x2 = x + (seg.Value / Total.Value) * w;
                if (x2 > w) x2 = w;
                using (SolidBrush brush = new SolidBrush(seg.Color))
                {
                    g.FillRectangle(brush, (float)x, 0, (float)(x2 - x), h);
                }
                x = x2;
            }
        }
        g.Clip = old;
    }
}

// ---------------------------------------------------------------------------
// One label/value stat row
// ---------------------------------------------------------------------------

class StatRow : Panel
{
    public readonly Label Lbl;
    public readonly Label Val;

    public StatRow(string label, int width)
    {
        BackColor = Theme.Bg;
        Height = 19;
        Width = width;
        Lbl = new Label();
        Lbl.AutoSize = true;
        Lbl.Text = label;
        Lbl.ForeColor = Theme.Dim;
        Lbl.BackColor = Theme.Bg;
        Lbl.Font = new Font("Consolas", 8.5f);
        Lbl.Left = 12;
        Lbl.Top = 2;
        Val = new Label();
        Val.AutoSize = false;
        Val.Text = "--";
        Val.ForeColor = Theme.Fg;
        Val.BackColor = Theme.Bg;
        Val.Font = new Font("Consolas", 9.5f, FontStyle.Bold);
        Val.Left = 12;
        Val.Top = 0;
        Val.Width = width - 24;
        Val.Height = 19;
        Val.TextAlign = ContentAlignment.MiddleRight;
        Controls.Add(Lbl);
        Controls.Add(Val);
    }
}

// ---------------------------------------------------------------------------
// The widget form
// ---------------------------------------------------------------------------

class GpuWidgetForm : Form
{
    private const int FormWidth = 320;
    private const int Pad = 12;

    private readonly GpuMonitor _monitor;
    private readonly List<double> _historyUtil = new List<double>();
    private readonly List<double> _historyPower = new List<double>();
    private int _intervalMs = 1000;
    private bool _topmost = true;
    private bool _errorShown = false;
    private GpuData _lastData = null;

    // shared fonts
    private readonly Font _fontMicro = new Font("Consolas", 8f);
    private readonly Font _fontSmall = new Font("Consolas", 8.5f);
    private readonly Font _fontName = new Font("Consolas", 10.5f, FontStyle.Bold);
    private readonly Font _fontUtil = new Font("Consolas", 20f, FontStyle.Bold);

    // controls
    private Label _lblIdx;
    private Label _lblName;
    private Label _lblAiDot;
    private Label _lblUtil;
    private Label _lblUtilNote;
    private SparkControl _spark;
    private Panel _sep1;
    private Panel _sep2;
    private MemBarControl _memBar;
    private Label _lblMemCap;
    private Label _lblMemVal;
    private Label _lblLegAi;
    private Label _lblLegOther;
    private StatRow _vTemp, _vPower, _vPState, _vClocks, _vFan, _vPcie, _vEncDec, _vCpu;
    private Label _lblAiTitle;
    private readonly List<Control> _aiLines = new List<Control>();
    private Label _lblSummary;
    private Label _lblFooter;

    // tooltip state
    private readonly System.Windows.Forms.Timer _tipTimer =
        new System.Windows.Forms.Timer();
    private Control _tipPending = null;
    private string _tipPendingKey = "";
    private string _tipPendingExtra = "";
    private TooltipForm _tipForm = null;

    // drag state
    private bool _dragging = false;
    private Point _dragOffset = new Point(0, 0);

    // refresh timer
    private readonly System.Windows.Forms.Timer _tickTimer =
        new System.Windows.Forms.Timer();

    public GpuWidgetForm(GpuMonitor monitor)
    {
        _monitor = monitor;
        BuildUi();
        ApplyTopmost();
        HookEvents();
        DoLayout();
        _tickTimer.Interval = _intervalMs;
        _tickTimer.Tick += new EventHandler(OnTick);
        _tickTimer.Start();
        OnTick(this, EventArgs.Empty);
    }

    // -- construction ------------------------------------------------------

    private void BuildUi()
    {
        Text = Consts.AppTitle;
        BackColor = Theme.Bg;
        ForeColor = Theme.Fg;
        FormBorderStyle = FormBorderStyle.None;
        Opacity = 0.94;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        Font = new Font("Consolas", 9f);

        // Header: GPU index + short name + AI indicator
        _lblIdx = new Label();
        _lblIdx.AutoSize = true;
        _lblIdx.Text = "GPU 0";
        _lblIdx.BackColor = Theme.Bg;
        _lblIdx.ForeColor = Theme.Dim;
        _lblIdx.Font = _fontMicro;
        _lblIdx.Left = Pad;
        Controls.Add(_lblIdx);

        _lblName = new Label();
        _lblName.AutoSize = false;
        _lblName.Text = "Unknown GPU";
        _lblName.BackColor = Theme.Bg;
        _lblName.ForeColor = Theme.Fg;
        _lblName.Font = _fontName;
        _lblName.Height = 20;
        _lblName.Left = Pad;
        Controls.Add(_lblName);

        _lblAiDot = new Label();
        _lblAiDot.AutoSize = true;
        _lblAiDot.Text = "AI idle";
        _lblAiDot.BackColor = Theme.Bg;
        _lblAiDot.ForeColor = Theme.Dim;
        _lblAiDot.Font = new Font("Consolas", 9f, FontStyle.Bold);
        Controls.Add(_lblAiDot);

        // Big utilization number + sparkline
        _lblUtil = new Label();
        _lblUtil.AutoSize = true;
        _lblUtil.Text = "-- %";
        _lblUtil.BackColor = Theme.Bg;
        _lblUtil.ForeColor = Theme.Accent;
        _lblUtil.Font = _fontUtil;
        _lblUtil.Location = new Point(Pad, 30);
        Controls.Add(_lblUtil);

        _lblUtilNote = new Label();
        _lblUtilNote.AutoSize = true;
        _lblUtilNote.Text = "GPU";
        _lblUtilNote.BackColor = Theme.Bg;
        _lblUtilNote.ForeColor = Theme.Dim;
        _lblUtilNote.Font = _fontMicro;
        Controls.Add(_lblUtilNote);

        _spark = new SparkControl();
        Controls.Add(_spark);

        // separator under the header block
        _sep1 = new Panel();
        _sep1.BackColor = Theme.BarBg;
        _sep1.Height = 1;
        Controls.Add(_sep1);

        // Memory meter: thin rounded segmented bar + caption + legend
        _memBar = new MemBarControl();
        _memBar.Width = FormWidth - Pad * 2;
        _memBar.Left = Pad;
        Controls.Add(_memBar);

        _lblMemCap = new Label();
        _lblMemCap.AutoSize = true;
        _lblMemCap.Text = "VRAM";
        _lblMemCap.BackColor = Theme.Bg;
        _lblMemCap.ForeColor = Theme.Dim;
        _lblMemCap.Font = _fontMicro;
        _lblMemCap.Left = Pad;
        Controls.Add(_lblMemCap);

        _lblMemVal = new Label();
        _lblMemVal.AutoSize = false;
        _lblMemVal.Text = "-- / -- GB";
        _lblMemVal.BackColor = Theme.Bg;
        _lblMemVal.ForeColor = Theme.Fg;
        _lblMemVal.Font = _fontSmall;
        _lblMemVal.Width = 170;
        _lblMemVal.Height = 15;
        _lblMemVal.TextAlign = ContentAlignment.MiddleRight;
        Controls.Add(_lblMemVal);

        _lblLegAi = new Label();
        _lblLegAi.AutoSize = true;
        _lblLegAi.Text = "\u25cf AI --";
        _lblLegAi.BackColor = Theme.Bg;
        _lblLegAi.ForeColor = Theme.Accent;
        _lblLegAi.Font = _fontMicro;
        _lblLegAi.Left = Pad;
        Controls.Add(_lblLegAi);

        _lblLegOther = new Label();
        _lblLegOther.AutoSize = true;
        _lblLegOther.Text = "\u25cf other --";
        _lblLegOther.BackColor = Theme.Bg;
        _lblLegOther.ForeColor = Theme.Other;
        _lblLegOther.Font = _fontMicro;
        Controls.Add(_lblLegOther);

        // separator above the process section
        _sep2 = new Panel();
        _sep2.BackColor = Theme.BarBg;
        _sep2.Height = 1;
        Controls.Add(_sep2);

        // Stat grid
        _vTemp = new StatRow("Temp", FormWidth);
        _vPower = new StatRow("Power", FormWidth);
        _vPState = new StatRow("P-State", FormWidth);
        _vClocks = new StatRow("Clocks", FormWidth);
        _vFan = new StatRow("Fan", FormWidth);
        _vPcie = new StatRow("PCIe", FormWidth);
        _vEncDec = new StatRow("Enc/Dec", FormWidth);
        _vCpu = new StatRow("CPU", FormWidth);
        Controls.Add(_vTemp);
        Controls.Add(_vPower);
        Controls.Add(_vPState);
        Controls.Add(_vClocks);
        Controls.Add(_vFan);
        Controls.Add(_vPcie);
        Controls.Add(_vEncDec);
        Controls.Add(_vCpu);

        // AI section
        _lblAiTitle = new Label();
        _lblAiTitle.AutoSize = true;
        _lblAiTitle.Text = "GPU PROCESSES";
        _lblAiTitle.BackColor = Theme.Bg;
        _lblAiTitle.ForeColor = Theme.Dim;
        _lblAiTitle.Font = _fontMicro;
        Controls.Add(_lblAiTitle);

        _lblSummary = new Label();
        _lblSummary.AutoSize = true;
        _lblSummary.Text = "";
        _lblSummary.BackColor = Theme.Bg;
        _lblSummary.ForeColor = Theme.Dim;
        _lblSummary.Font = _fontMicro;
        Controls.Add(_lblSummary);

        // Footer
        _lblFooter = new Label();
        _lblFooter.AutoSize = true;
        _lblFooter.Text = "";
        _lblFooter.BackColor = Theme.Bg;
        _lblFooter.ForeColor = Theme.Dim;
        _lblFooter.Font = _fontMicro;
        Controls.Add(_lblFooter);

        // Hover tooltips
        AttachTip(_lblName, "gpu_name");
        AttachTip(_lblUtil, "gpu");
        AttachTip(_spark, "spark");
        AttachTip(_memBar, "vram");
        AttachTip(_lblMemCap, "vram");
        AttachTip(_lblMemVal, "vram");
        AttachTip(_lblLegAi, "vram");
        AttachTip(_lblLegOther, "vram");
        AttachTip(_vTemp.Val, "temp");
        AttachTip(_vPower.Val, "power");
        AttachTip(_vPState.Val, "pstate");
        AttachTip(_vClocks.Val, "clocks");
        AttachTip(_vFan.Val, "fan");
        AttachTip(_vPcie.Val, "pcie");
        AttachTip(_vEncDec.Val, "encdec");
        AttachTip(_vCpu.Val, "cpu");
        AttachTip(_lblAiDot, "ai");
        AttachTip(_lblSummary, "summary");

        // Tooltip timer (350 ms delay)
        _tipTimer.Interval = 350;
        _tipTimer.Tick += new EventHandler(OnTipTimer);
    }

    private void HookEvents()
    {
        AttachDrag(this);
        foreach (Control c in Controls) AttachDragRecursive(c);
    }

    private void AttachDragRecursive(Control c)
    {
        AttachDrag(c);
        foreach (Control child in c.Controls) AttachDragRecursive(child);
    }

    // -- dragging / context menu -------------------------------------------

    private void AttachDrag(Control c)
    {
        c.MouseDown += delegate(object s, MouseEventArgs e)
        {
            _dragging = true;
            _dragOffset = new Point(
                Control.MousePosition.X - Left,
                Control.MousePosition.Y - Top);
        };
        c.MouseMove += delegate(object s, MouseEventArgs e)
        {
            if (_dragging)
            {
                Left = Control.MousePosition.X - _dragOffset.X;
                Top = Control.MousePosition.Y - _dragOffset.Y;
            }
        };
        c.MouseUp += delegate(object s, MouseEventArgs e)
        {
            _dragging = false;
            if (e.Button == MouseButtons.Right || e.Button == MouseButtons.Middle)
            {
                ShowMenu();
            }
        };
    }

    private void ShowMenu()
    {
        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Items.Add("Toggle always-on-top", null, delegate(object s, EventArgs e)
        {
            _topmost = !_topmost;
            ApplyTopmost();
        });
        ToolStripMenuItem rate = new ToolStripMenuItem("Refresh interval");
        double[] secs = new double[] { 0.5, 1, 2, 5 };
        foreach (double sec in secs)
        {
            string label = sec.ToString(CultureInfo.InvariantCulture) + " s";
            double captured = sec;
            rate.DropDownItems.Add(label, null, delegate(object s, EventArgs e)
            {
                SetInterval(captured);
            });
        }
        menu.Items.Add(rate);
        menu.Items.Add("Reset history", null, delegate(object s, EventArgs e)
        {
            _historyUtil.Clear();
            _historyPower.Clear();
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, delegate(object s, EventArgs e)
        {
            Application.Exit();
        });
        menu.Show(Cursor.Position);
    }

    private void ApplyTopmost()
    {
        TopMost = _topmost;
    }

    private void SetInterval(double secs)
    {
        _intervalMs = Math.Max(250, (int)(secs * 1000));
        _tickTimer.Interval = _intervalMs;
    }

    // -- tooltips ------------------------------------------------------------

    private void AttachTip(Control c, string key)
    {
        AttachTipEx(c, key, "");
    }

    private void AttachTipEx(Control c, string key, string extra)
    {
        c.MouseEnter += delegate(object s, EventArgs e)
        {
            _tipPending = c;
            _tipPendingKey = key;
            _tipPendingExtra = extra;
            _tipTimer.Stop();
            _tipTimer.Start();
        };
        c.MouseLeave += delegate(object s, EventArgs e)
        {
            if (_tipPending == c) HideTip();
        };
        c.MouseDown += delegate(object s, MouseEventArgs e)
        {
            HideTip();
        };
    }

    private void OnTipTimer(object sender, EventArgs e)
    {
        _tipTimer.Stop();
        if (_tipPending == null) return;
        string text = TooltipText(_tipPendingKey);
        if (!string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(_tipPendingExtra))
        {
            text = text + "\n\n" + _tipPendingExtra;
        }
        if (string.IsNullOrEmpty(text)) return;
        TooltipForm tip = new TooltipForm(text);
        Point screen = _tipPending.PointToScreen(
            new Point(12, _tipPending.Height + 6));
        // keep the tooltip on screen
        int screenRight = Screen.FromControl(this).Bounds.Right;
        if (screen.X + 340 + 30 > screenRight)
        {
            screen.X = Math.Max(0, screenRight - 340 - 30);
        }
        tip.Location = screen;
        tip.Show();
        _tipForm = tip;
    }

    private void HideTip()
    {
        _tipTimer.Stop();
        _tipPending = null;
        if (_tipForm != null)
        {
            try { _tipForm.Close(); _tipForm.Dispose(); }
            catch (Exception) { }
            _tipForm = null;
        }
    }

    // -- formatting -------------------------------------------------------------

    private static Color ColorFor(double? value, double warn, double hot)
    {
        if (!value.HasValue) return Theme.Dim;
        if (value.Value >= hot) return Theme.Hot;
        if (value.Value >= warn) return Theme.Warn;
        return Theme.Accent;
    }

    private static string FmtSize(double? mib)
    {
        if (!mib.HasValue || mib.Value == 0) return "0 MiB";
        if (mib.Value >= 1024)
            return (mib.Value / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        return ((long)mib.Value).ToString(CultureInfo.InvariantCulture) + " MiB";
    }

    private static string Fmt(double? value, string unit, int digits)
    {
        if (!value.HasValue) return "--";
        if (digits > 0)
        {
            return value.Value.ToString("F" + digits.ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture) + unit;
        }
        return ((long)value.Value).ToString(CultureInfo.InvariantCulture) + unit;
    }

    private static string Fmt(double? value, string unit)
    {
        return Fmt(value, unit, 0);
    }

    private static string Fmt(double? value)
    {
        return Fmt(value, "", 0);
    }

    // -- tooltip texts (ported 1:1 from gpu_widget.py) -------------------------

    private string TooltipText(string key)
    {
        GpuData d = _lastData;
        if (d == null) return "";
        string name = d.Name;
        if (string.IsNullOrEmpty(name)) name = "this GPU";
        string memTotal = Fmt(d.MemTotal);
        string pwrLimit = Fmt(d.PowerLimit);
        string gmax = Fmt(d.ClockGpuMax);
        string mmax = Fmt(d.ClockMemMax);
        int sparkMinutes = (int)Math.Round(
            Consts.HistoryLen * _intervalMs / 60000.0, MidpointRounding.AwayFromZero);

        if (key == "gpu_name")
        {
            return name + "\n" +
                "The GPU this widget monitors (index " + d.Index + "). " +
                "All ranges below are shown for this card.";
        }
        if (key == "gpu")
        {
            return "GPU Utilization\n" +
                "Share of time the shader cores were busy (0-100%).\n" +
                "Local LLMs: prompt processing spikes to 90-100%; token " +
                "generation usually sits at 30-80% because it is limited by " +
                "memory bandwidth, not compute.";
        }
        if (key == "spark")
        {
            return "Utilization history\n" +
                "Rolling chart of GPU utilization over roughly the last " +
                Consts.HistoryLen.ToString(CultureInfo.InvariantCulture) + " samples (about " +
                sparkMinutes.ToString(CultureInfo.InvariantCulture) +
                " minutes at the current refresh rate).\n" +
                "Color follows the latest value: green < 70%, yellow < 90%, " +
                "red >= 90%.";
        }
        if (key == "vram")
        {
            return "VRAM Usage\n" +
                "Video memory in use vs. the total on this card " +
                "(" + memTotal + " MiB).\n" +
                "Bar segments: green = AI/LLM processes, blue = other GPU " +
                "apps (browsers, desktop...), dark = free.\n" +
                "Note: the split between model weights, KV cache and " +
                "runtime overhead happens inside each inference engine and " +
                "is not exported to external tools. With Ollama running, " +
                "loaded model names and their footprint are shown in the " +
                "AI panel.";
        }
        if (key == "temp")
        {
            return "GPU Temperature\n" +
                "Graphics die temperature in degrees Celsius.\n" +
                "Typical range on this card: ~30-50 C idle, 60-85 C under " +
                "load. Modern NVIDIA cards start throttling around 83-91 C.";
        }
        if (key == "power")
        {
            return "Power Usage\n" +
                "Board power draw vs. the configured limit " +
                "(" + pwrLimit + " W on this card).\n" +
                "Idle: ~15-60 W. Prompt processing or training can push " +
                "close to the limit; sustained draws near it may reduce " +
                "boost clocks.";
        }
        if (key == "pstate")
        {
            return "P-State (power state)\n" +
                "The GPU's idle/performance state: P0 = maximum " +
                "performance, P8 = deepest idle.\n" +
                "Idle desktop: P5-P8. A loaded LLM or inference burst " +
                "usually holds P0-P2. Lower number = more performance.";
        }
        if (key == "clocks")
        {
            return "Clock Speeds\n" +
                "Current graphics / memory clocks vs. this card's " +
                "maxima (graphics up to " + gmax + " MHz, memory up to " + mmax +
                " MHz).\n" +
                "Clocks drop in deep P-states and ramp up under load.";
        }
        if (key == "fan")
        {
            return "Fan Speed\n" +
                "Cooling fan duty cycle (0-100%).\n" +
                "Many cards keep fans stopped below a temperature " +
                "threshold (0 dB / fan-stop mode), so 0% at low temps is " +
                "normal, not a fault.";
        }
        if (key == "pcie")
        {
            return "PCIe Link Generation\n" +
                "Current PCIe generation of the GPU link.\n" +
                "Gen 4 x16 ~= 32 GB/s, Gen 3 x16 ~= 16 GB/s. The link may " +
                "downshift when idle to save power - it ramps back up under " +
                "load, which is normal.";
        }
        if (key == "encdec")
        {
            return "Encoder / Decoder Utilization\n" +
                "Load of the dedicated NVENC / NVDEC media engines " +
                "(0-100%).\n" +
                "Expected to be 0% for LLM workloads; useful when streaming, " +
                "recording or transcoding video.";
        }
        if (key == "cpu")
        {
            return "CPU Load\n" +
                "Overall processor busy percentage (0-100%).\n" +
                "Helps spot CPU-side bottlenecks such as prompt " +
                "tokenization or layers offloaded to the CPU.";
        }
        if (key == "ai")
        {
            return "AI Activity\n" +
                "Green when at least one recognized AI/LLM process " +
                "(Ollama, llama.cpp, vLLM, CUDA/Python apps...) is using " +
                "the GPU.\n" +
                "Under Windows WDDM the driver lists every GPU process, so " +
                "only known AI runtimes are highlighted here.";
        }
        if (key == "summary")
        {
            return "AI Session Average\n" +
                "Average GPU utilization while AI processes were loaded - " +
                "the effective compute your LLM actually got, averaged over " +
                "the whole session, not just an instant snapshot.";
        }
        if (key == "proc")
        {
            return "GPU Process\n" +
                "A process currently holding GPU resources, matched against " +
                "known AI/LLM runtimes. Its dedicated VRAM is read from the " +
                "Windows 'GPU Process Memory' counters - the same source " +
                "Task Manager uses.";
        }
        if (key == "ollama")
        {
            return "Ollama Model\n" +
                "A model currently loaded in Ollama, with its VRAM " +
                "footprint as reported by the Ollama server itself. The " +
                "weights vs. KV-cache split is internal to Ollama and not " +
                "exposed externally.";
        }
        return "";
    }

    // -- layout -----------------------------------------------------------------

    // Strip the vendor prefix so long card names fit the header; the full
    // name stays available through the tooltip.
    private static string ShortName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "Unknown GPU";
        if (name.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase))
            return name.Substring(7);
        return name;
    }

    // Truncate with an ellipsis only when the text cannot fit (last resort).
    private static string Elide(string text, Font font, int maxWidth)
    {
        if (text == null) return "";
        if (maxWidth < 8) return "";
        Size full = TextRenderer.MeasureText(text, font);
        if (full.Width <= maxWidth) return text;
        const string ell = "\u2026";
        string s = text;
        while (s.Length > 0 &&
               TextRenderer.MeasureText(s + ell, font).Width > maxWidth)
        {
            s = s.Substring(0, s.Length - 1);
        }
        return s.TrimEnd() + ell;
    }

    private static string FmtGiB(double? mib)
    {
        if (!mib.HasValue) return "--";
        return (mib.Value / 1024.0).ToString("0.0",
            CultureInfo.InvariantCulture) + " GB";
    }

    private void DoLayout()
    {
        int content = FormWidth - Pad * 2;

        // header row: idx + name (ellipsized to what is left) + AI dot
        _lblAiDot.Left = FormWidth - Pad - _lblAiDot.PreferredWidth;
        _lblName.Left = _lblIdx.Left + _lblIdx.PreferredWidth + 8;
        int nameW = _lblAiDot.Left - 10 - _lblName.Left;
        if (nameW < 60) nameW = 60;
        _lblName.Width = nameW;
        if (_lastData != null)
        {
            _lblName.Text = Elide(ShortName(_lastData.Name), _fontName, nameW);
        }

        _lblUtilNote.Left = _lblUtil.Left + _lblUtil.PreferredWidth + 6;
        _spark.Left = FormWidth - Pad - _spark.Width;

        _sep1.Width = content;
        _sep1.Left = Pad;
        _sep2.Width = content;
        _sep2.Left = Pad;
        _memBar.Width = content;

        _lblMemVal.Left = FormWidth - Pad - _lblMemVal.Width;
        _lblLegOther.Left = FormWidth - Pad - _lblLegOther.PreferredWidth;

        StatRow[] rows = new StatRow[] { _vTemp, _vPower, _vPState, _vClocks,
            _vFan, _vPcie, _vEncDec, _vCpu };
        foreach (StatRow row in rows)
        {
            row.Width = FormWidth;
            row.Val.Width = FormWidth - Pad * 2;
        }

        int y = 8;
        _lblIdx.Top = y + 3;
        _lblName.Top = y;
        _lblAiDot.Top = y + 2;
        y += 26;

        _lblUtil.Top = y - 2;
        _lblUtilNote.Top = y + 17;
        _spark.Top = y;
        y += 34 + 10;

        _sep1.Top = y;
        y += 1 + 9;

        _memBar.Top = y;
        y += 5 + 6;

        _lblMemCap.Top = y + 1;
        _lblMemVal.Top = y;
        y += 15 + 1;

        _lblLegAi.Top = y;
        _lblLegOther.Top = y;
        y += 14 + 7;

        foreach (StatRow row in rows)
        {
            row.Top = y;
            y += 19;
        }
        y += 5;

        _sep2.Top = y;
        y += 1 + 7;

        _lblAiTitle.Left = Pad;
        _lblAiTitle.Top = y;
        y += 16;
        foreach (Control c in _aiLines)
        {
            c.Top = y;
            y += 16;
        }
        _lblSummary.Left = Pad;
        _lblSummary.Top = y;
        y += _lblSummary.PreferredHeight + 2;
        _lblFooter.Left = Pad;
        _lblFooter.Top = y;
        ClientSize = new Size(FormWidth, y + _lblFooter.PreferredHeight + 8);
    }

    // -- tick / render -------------------------------------------------------------

    private void OnTick(object sender, EventArgs e)
    {
        try
        {
            GpuData data = _monitor.Sample();
            Render(data);
            _errorShown = false;
        }
        catch (Exception exc) // keep the widget alive on transient errors
        {
            if (!_errorShown)
            {
                _lblFooter.Text = "Error: " + exc.Message;
                _lblFooter.ForeColor = Theme.Hot;
                _errorShown = true;
            }
        }
    }

    private void Render(GpuData data)
    {
        _lastData = data;
        double? util = data.Util;
        _historyUtil.Add(util.HasValue ? util.Value : 0.0);
        while (_historyUtil.Count > Consts.HistoryLen) _historyUtil.RemoveAt(0);
        if (data.PowerDraw.HasValue)
        {
            _historyPower.Add(data.PowerDraw.Value);
            while (_historyPower.Count > Consts.HistoryLen) _historyPower.RemoveAt(0);
        }
        // Feed the sparkline control with the utilization history.
        _spark.Data.Clear();
        _spark.Data.AddRange(_historyUtil);
        _spark.Invalidate();

        _lblIdx.Text = "GPU " + data.Index;
        // name text is (re)ellipsized in DoLayout against the current width

        _lblUtil.Text = Fmt(util, " %");
        _lblUtil.ForeColor = ColorFor(util, 70, 90);

        // Memory meter
        _memBar.Segmented = _monitor.ProcMem.Available;
        _memBar.Total = data.MemTotal;
        _memBar.Used = data.MemUsed;
        _memBar.AiMem = data.AiMem;
        _memBar.OtherMem = data.OtherMem;
        _memBar.Invalidate();
        _lblMemVal.Text = FmtGiB(data.MemUsed) + " / " + FmtGiB(data.MemTotal);
        if (_monitor.ProcMem.Available)
        {
            _lblLegAi.Visible = true;
            _lblLegOther.Visible = true;
            _lblLegAi.Text = "\u25cf AI " + FmtGiB(data.AiMem);
            _lblLegOther.Text = "\u25cf other " + FmtGiB(data.OtherMem);
        }
        else
        {
            _lblLegAi.Visible = false;
            _lblLegOther.Visible = false;
        }

        // Stat rows
        _vTemp.Val.Text = Fmt(data.Temp, " \u00b0C");
        _vTemp.Val.ForeColor = ColorFor(data.Temp, 75, 85);

        double? powerPct = null;
        if (data.PowerDraw.HasValue && data.PowerLimit.HasValue &&
            data.PowerLimit.Value != 0)
        {
            powerPct = 100 * data.PowerDraw.Value / data.PowerLimit.Value;
        }
        _vPower.Val.Text = Fmt(data.PowerDraw, "", 1) + " / " +
            Fmt(data.PowerLimit) + " W";
        _vPower.Val.ForeColor = ColorFor(powerPct, 70, 90);

        string pstate = string.IsNullOrEmpty(data.Pstate) ? "--" : data.Pstate;
        _vPState.Val.Text = pstate;
        bool pstateDim = false;
        if (pstate.StartsWith("P") && pstate.Length > 1)
        {
            int pnum;
            if (int.TryParse(pstate.Substring(1), out pnum) && pnum >= 5) pstateDim = true;
        }
        _vPState.Val.ForeColor = pstateDim ? Theme.Dim : Theme.Accent;

        _vClocks.Val.Text = Fmt(data.ClockGpu) + " / " + Fmt(data.ClockMem) + " MHz";

        double? fan = data.Fan;
        if (fan.HasValue && fan.Value != 0)
        {
            _vFan.Val.Text = Fmt(fan, " %");
        }
        else
        {
            _vFan.Val.Text = "0 % (fanless/idle)";
        }
        _vFan.Val.ForeColor = ColorFor(fan, 70, 85);

        double? gen = data.PcieGen;
        _vPcie.Val.Text = "Gen " + (gen.HasValue && gen.Value != 0
            ? ((long)gen.Value).ToString(CultureInfo.InvariantCulture)
            : "--");

        _vEncDec.Val.Text = Fmt(data.EncUtil, " %") + " / " + Fmt(data.DecUtil, " %");

        _vCpu.Val.Text = Fmt(data.Cpu, " %");
        _vCpu.Val.ForeColor = ColorFor(data.Cpu, 70, 90);

        UpdateAiSection(data);

        _lblFooter.Text = "Updated " + DateTime.Now.ToString("HH:mm:ss");
        _lblFooter.ForeColor = Theme.Dim;
        DoLayout();
    }

    private void UpdateAiSection(GpuData data)
    {
        // remove previous dynamic lines
        foreach (Control c in _aiLines)
        {
            Controls.Remove(c);
            c.Dispose();
        }
        _aiLines.Clear();

        Font fontAi = new Font("Consolas", 8.5f);

        // Ollama reports actual model names + VRAM footprint
        List<OllamaModel> models = data.OllamaModels;
        if (models != null && models.Count > 0)
        {
            int n = Math.Min(3, models.Count);
            for (int i = 0; i < n; i++)
            {
                OllamaModel m = models[i];
                string memText = FmtSize(m.SizeMib);
                string extra = m.Name + "  (" + memText + ")";
                AddAiRow(fontAi,
                    "\u25b8 " + m.Name, Theme.Accent, memText, Theme.Dim,
                    "ollama", extra);
            }
        }

        List<ProcApp> apps = data.Apps;
        if (apps.Count > 0)
        {
            _lblAiDot.ForeColor = Theme.Accent;
            _lblAiDot.Text = "\u25cf AI ACTIVE";
            int n = Math.Min(4, apps.Count);
            for (int i = 0; i < n; i++)
            {
                ProcApp app = apps[i];
                string name = app.Name;
                if (string.IsNullOrEmpty(name)) name = "PID " + app.Pid;
                // shorten common runtime paths
                name = name.Replace("\\", "/");
                int slash = name.LastIndexOf('/');
                if (slash >= 0) name = name.Substring(slash + 1);
                string memText = "";
                if (app.Mem.HasValue && app.Mem.Value != 0)
                {
                    memText = Fmt(app.Mem, " MiB");
                }
                string extra = name +
                    (memText.Length > 0 ? "  (" + memText + ")" : "");
                AddAiRow(fontAi, name, Theme.Fg, memText, Theme.Dim,
                    "proc", extra);
            }
            if (apps.Count > 4)
            {
                _aiLines.Add(MakeAiLine(
                    "  +" + (apps.Count - 4).ToString(CultureInfo.InvariantCulture) + " more",
                    Theme.Dim, new Font("Consolas", 8f)));
            }
        }
        else
        {
            _lblAiDot.ForeColor = Theme.Dim;
            _lblAiDot.Text = "AI idle";
        }

        // Session summary: effective usage while an LLM was loaded
        AiSession session = _monitor.Session;
        LastSession last = _monitor.LastSession;
        string text = "";
        if (session != null && session.Samples.Count >= 2)
        {
            double sum = 0.0;
            foreach (double s in session.Samples) sum += s;
            double avg = sum / session.Samples.Count;
            double mins = (GpuMonitorNow() - session.Start) / 60.0;
            text = "AI session: avg GPU " +
                avg.ToString("0", CultureInfo.InvariantCulture) +
                "% over " +
                mins.ToString("0.0", CultureInfo.InvariantCulture) + " min";
        }
        else if (last != null)
        {
            text = "Last AI run: avg GPU " +
                last.Avg.ToString("0", CultureInfo.InvariantCulture) +
                "% over " +
                (last.DurationSecs / 60.0).ToString("0.0", CultureInfo.InvariantCulture) +
                " min";
        }
        _lblSummary.Text = text;
    }

    // Current time in seconds (same clock the monitor uses for sessions).
    private static double GpuMonitorNow()
    {
        return (DateTime.UtcNow - new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))
            .TotalSeconds;
    }

    // Compact process/model line: name on the left (ellipsized only if it
    // must be), value right-aligned. Full text stays in the tooltip.
    private void AddAiRow(Font font, string text, Color fg,
        string memText, Color memColor, string tipKey, string tipExtra)
    {
        Panel row = new Panel();
        row.BackColor = Theme.Bg;
        row.Height = 16;
        row.Width = FormWidth;
        int memW = memText.Length > 0 ? 90 : 0;

        Label name = new Label();
        name.AutoSize = false;
        name.BackColor = Theme.Bg;
        name.ForeColor = fg;
        name.Font = font;
        name.Height = 16;
        name.Left = Pad;
        name.Width = FormWidth - Pad * 2 - memW - (memW > 0 ? 8 : 0);
        name.Text = Elide(text, font, name.Width);

        Label mem = new Label();
        mem.AutoSize = false;
        mem.BackColor = Theme.Bg;
        mem.ForeColor = memColor;
        mem.Font = font;
        mem.Height = 16;
        mem.Width = memW;
        mem.Left = FormWidth - Pad - memW;
        mem.TextAlign = ContentAlignment.MiddleRight;
        mem.Text = memText;

        row.Controls.Add(name);
        row.Controls.Add(mem);
        AttachDrag(row);
        AttachDrag(name);
        AttachDrag(mem);
        if (tipKey != null)
        {
            AttachTipEx(name, tipKey, tipExtra);
            AttachTipEx(mem, tipKey, tipExtra);
        }
        Controls.Add(row);
        _aiLines.Add(row);
    }

    private Label MakeAiLine(string text, Color fg, Font font)
    {
        Label lbl = new Label();
        lbl.AutoSize = true;
        lbl.Text = text;
        lbl.BackColor = Theme.Bg;
        lbl.ForeColor = fg;
        lbl.Font = font;
        lbl.Left = 12;
        Controls.Add(lbl);
        AttachDrag(lbl);
        return lbl;
    }
}

// ---------------------------------------------------------------------------
// --check mode: print one data sample and exit
// ---------------------------------------------------------------------------

static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int pid);

    private const int AttachParentProcess = -1;

    [STAThread]
    static int Main(string[] args)
    {
        bool check = false;
        foreach (string a in args)
        {
            if (a == "--check" || a == "/check") check = true;
        }

        GpuMonitor monitor;
        try
        {
            monitor = new GpuMonitor();
        }
        catch (Exception exc)
        {
            if (check)
            {
                Emit(exc.Message);
            }
            else
            {
                MessageBox.Show(exc.Message, "GPU Widget",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }

        if (check) return RunCheck(monitor);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // Log unexpected UI-thread errors to gpu_crash.log instead of
        // showing the raw .NET dialog, and keep the widget alive.
        Application.SetUnhandledExceptionMode(
            UnhandledExceptionMode.CatchException);
        Application.ThreadException += new ThreadExceptionEventHandler(OnThreadException);
        AppDomain.CurrentDomain.UnhandledException +=
            new UnhandledExceptionEventHandler(OnDomainException);
        Application.Run(new GpuWidgetForm(monitor));
        return 0;
    }

    private static void OnThreadException(object sender,
        ThreadExceptionEventArgs e)
    {
        LogCrash(e.Exception);
    }

    private static void OnDomainException(object sender,
        UnhandledExceptionEventArgs e)
    {
        LogCrash(e.ExceptionObject as Exception);
    }

    private static void LogCrash(Exception exc)
    {
        try
        {
            string path = Path.Combine(
                Path.GetDirectoryName(Application.ExecutablePath) ?? ".",
                "gpu_crash.log");
            string text = exc == null
                ? "unknown"
                : exc.GetType().Name + ": " + exc.Message +
                  Environment.NewLine + exc.StackTrace;
            File.AppendAllText(path, DateTime.Now.ToString("s") + "  " +
                text + Environment.NewLine);
        }
        catch (Exception) { }
    }

    // Write a line to the parent console if there is one, and always keep a
    // copy next to the exe so --check output is never lost.
    private static void Emit(string line)
    {
        try
        {
            if (AttachConsole(AttachParentProcess))
            {
                StreamWriter w = new StreamWriter(Console.OpenStandardOutput());
                w.AutoFlush = true;
                Console.SetOut(w);
                Console.WriteLine(line);
            }
        }
        catch (Exception) { }
        try
        {
            string path = Path.Combine(
                Path.GetDirectoryName(Application.ExecutablePath) ?? ".",
                "gpu_check_last.txt");
            File.AppendAllText(path, line + Environment.NewLine);
        }
        catch (Exception) { }
    }

    private static string Val(object value)
    {
        if (value == null) return "None";
        if (value is double)
        {
            return ((double)value).ToString(CultureInfo.InvariantCulture);
        }
        return value.ToString();
    }

    private static int RunCheck(GpuMonitor monitor)
    {
        try
        {
            string path = Path.Combine(
                Path.GetDirectoryName(Application.ExecutablePath) ?? ".",
                "gpu_check_last.txt");
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception) { }

        monitor.Sample(); // first CPU sample only establishes a baseline
        // Wait for the first per-process VRAM snapshot so the AI/other
        // breakdown is populated (typeperf takes a second or two).
        for (int i = 0; i < 30 && !monitor.ProcMem.Available; i++)
            Thread.Sleep(500);
        Thread.Sleep(500);
        GpuData d = monitor.Sample();

        Emit("             index: " + d.Index);
        Emit("             name: " + d.Name);
        Emit("             util: " + Val(d.Util));
        Emit("         mem_util: " + Val(d.MemUtil));
        Emit("         mem_used: " + Val(d.MemUsed));
        Emit("        mem_total: " + Val(d.MemTotal));
        Emit("             temp: " + Val(d.Temp));
        Emit("       power_draw: " + Val(d.PowerDraw));
        Emit("      power_limit: " + Val(d.PowerLimit));
        Emit("        clock_gpu: " + Val(d.ClockGpu));
        Emit("        clock_mem: " + Val(d.ClockMem));
        Emit("    clock_gpu_max: " + Val(d.ClockGpuMax));
        Emit("    clock_mem_max: " + Val(d.ClockMemMax));
        Emit("           pstate: " + d.Pstate);
        Emit("              fan: " + Val(d.Fan));
        Emit("         pcie_gen: " + Val(d.PcieGen));
        Emit("         enc_util: " + Val(d.EncUtil));
        Emit("         dec_util: " + Val(d.DecUtil));
        Emit("              cpu: " + Val(d.Cpu));
        Emit("           ai_mem: " + Val(d.AiMem));
        Emit("        other_mem: " + Val(d.OtherMem));
        StringBuilder apps = new StringBuilder();
        foreach (ProcApp a in d.Apps)
        {
            if (apps.Length > 0) apps.Append(", ");
            apps.Append("{pid: " + a.Pid + ", name: " + a.Name +
                ", mem: " + Val(a.Mem) + "}");
        }
        Emit("             apps: [" + apps.ToString() + "]");
        string ollama = "None";
        if (d.OllamaModels != null)
        {
            StringBuilder sb = new StringBuilder();
            foreach (OllamaModel m in d.OllamaModels)
            {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(m.Name + " (" +
                    m.SizeMib.ToString("0.0", CultureInfo.InvariantCulture) + " MiB)");
            }
            ollama = "[" + sb.ToString() + "]";
        }
        Emit("   ollama_models: " + ollama);
        return 0;
    }
}