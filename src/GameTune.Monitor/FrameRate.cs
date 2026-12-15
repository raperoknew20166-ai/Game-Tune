using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace GameTune.Monitor;

public sealed record FrameStats(double Fps, double FrameTimeMs, double? Low1Fps);

/// <summary>
/// Счётчик кадров по данным PresentMon. Хранит последние 10 секунд кадров для каждого процесса и цепочки показа.
/// Чистая логика без Windows — покрыта тестами.
/// </summary>
public sealed class FrameTracker
{
    private const double Window = 10;
    private readonly object _gate = new();
    private readonly Dictionary<(int Pid, string Chain), Queue<(double Time, double Ms)>> _frames = [];
    private readonly Dictionary<int, string> _names = [];
    private int _app = -1, _pid = -1, _chain = -1, _time = -1, _ms = -1;
    private long _lines;

    /// <summary>Строка вывода PresentMon. Первая строка — заголовок, по нему находим нужные столбцы.</summary>
    public void Accept(string line)
    {
        if (line.Length == 0)
            return;
        var cells = line.Split(',');
        cells[0] = cells[0].TrimStart('\uFEFF');
        if (Array.IndexOf(cells, "ProcessID") >= 0 && Array.IndexOf(cells, "msBetweenPresents") >= 0)
        {
            _app = Array.IndexOf(cells, "Application");
            _pid = Array.IndexOf(cells, "ProcessID");
            _chain = Array.IndexOf(cells, "SwapChainAddress");
            _time = Array.IndexOf(cells, "TimeInSeconds");
            _ms = Array.IndexOf(cells, "msBetweenPresents");
            return;
        }
        if (_pid < 0 || _time < 0 || _ms < 0 || cells.Length <= Math.Max(_pid, Math.Max(_time, _ms)))
            return;
        if (!int.TryParse(cells[_pid], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ||
            !double.TryParse(cells[_time], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) ||
            !double.TryParse(cells[_ms], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ||
            ms <= 0 || ms > 5000 || !double.IsFinite(ms))
            return;
        var chain = _chain >= 0 && _chain < cells.Length ? cells[_chain] : "";
        lock (_gate)
        {
            if (!_frames.TryGetValue((pid, chain), out var queue))
                _frames[(pid, chain)] = queue = new Queue<(double, double)>();
            queue.Enqueue((time, ms));
            while (queue.Count > 0 && queue.Peek().Time < time - Window)
                queue.Dequeue();
            if (_app >= 0 && _app < cells.Length)
                _names[pid] = cells[_app];
        }
        if (++_lines % 5000 == 0)
            Trim(time);
    }

    public string? NameOf(int pid)
    {
        lock (_gate)
            return _names.GetValueOrDefault(pid);
    }

    /// <summary>Статистика процесса. Если у него несколько цепочек показа (игра + оверлей Steam/Discord), берём самую активную.</summary>
    public FrameStats? Stats(int pid)
    {
        (double Time, double Ms)[] frames;
        lock (_gate)
        {
            var busiest = _frames.Where(f => f.Key.Pid == pid && f.Value.Count > 0).OrderByDescending(f => f.Value.Count).FirstOrDefault();
            if (busiest.Value is null)
                return null;
            frames = busiest.Value.ToArray();
        }
        return Compute(frames);
    }

    public static FrameStats? Compute(IReadOnlyList<(double Time, double Ms)> frames)
    {
        if (frames.Count == 0)
            return null;
        var last = frames[^1].Time;
        var recent = frames.Where(f => f.Time > last - 1).Select(f => f.Ms).ToArray();
        if (recent.Length == 0)
            return null;
        var average = recent.Average();
        // 1% low: кадровая частота худшего 1 % кадров за последние 10 секунд (99-й перцентиль времени кадра).
        double? low = null;
        if (frames.Count >= 100)
        {
            var sorted = frames.Select(f => f.Ms).OrderBy(x => x).ToArray();
            var p99 = sorted[(int)Math.Ceiling(sorted.Length * 0.99) - 1];
            low = 1000 / p99;
        }
        return new FrameStats(1000 / average, average, low);
    }

    /// <summary>Забыть процессы, которые давно не показывали кадры.</summary>
    public void Trim(double now)
    {
        lock (_gate)
            foreach (var key in _frames.Where(f => f.Value.Count == 0 || f.Value.Last().Time < now - 30).Select(f => f.Key).ToArray())
            {
                _frames.Remove(key);
                if (!_frames.Keys.Any(k => k.Pid == key.Pid))
                    _names.Remove(key.Pid);
            }
    }
}

/// <summary>
/// Постоянный сеанс PresentMon (ETW) для всех процессов. FPS показывается для окна, которое сейчас активно.
/// В игру ничего не внедряется — это безопасно для античитов. Нужны права администратора.
/// </summary>
public sealed class LiveFrameMonitor : IDisposable
{
    private const string FileName = "PresentMon-2.6.0-x64.exe";
    private const string Sha256 = "B2A706BC6AD475749E3B7E3409263AA1E6906D45BDCF993F6DBC0F660188F1AF";
    private const string Session = "GameTuneLive";
    private Process? _process;
    private readonly int _self = Environment.ProcessId;

    public FrameTracker Tracker { get; } = new();
    public string? Error { get; private set; }
    public bool Running => _process is { HasExited: false };

    private static string Executable => Path.Combine(AppContext.BaseDirectory, "PresentMon", FileName);

    public bool Start()
    {
        if (Running)
            return true;
        Error = null;
        if (!File.Exists(Executable))
        {
            Error = "missing";
            return false;
        }
        using (var file = File.OpenRead(Executable))
        {
            if (Convert.ToHexString(SHA256.HashData(file)) != Sha256)
            {
                Error = "hash";
                return false;
            }
        }
        RunQuietly("--terminate_existing_session", "--session_name", Session);
        var start = Command("--output_stdout", "--no_console_stats", "--v1_metrics", "--no_track_display", "--no_track_input",
            "--no_track_gpu", "--session_name", Session);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Tracker.Accept(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Error = e.Data.Trim(); };
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
            return true;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            Error = error.Message;
            process.Dispose();
            return false;
        }
    }

    public void Stop()
    {
        if (_process is null)
            return;
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        _process.Dispose();
        _process = null;
        RunQuietly("--terminate_existing_session", "--session_name", Session);
    }

    /// <summary>FPS активного окна. Если на переднем плане сам GameTune или рабочий стол — null.</summary>
    public (FrameStats? Stats, string? Target) ForegroundStats()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out var pid) == 0 || pid == _self)
            return (null, null);
        return (Tracker.Stats((int)pid), Tracker.NameOf((int)pid));
    }

    public void Dispose() => Stop();

    private static void RunQuietly(params string[] arguments)
    {
        try
        {
            using var process = Process.Start(Command(arguments));
            process?.WaitForExit(5000);
        }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static ProcessStartInfo Command(params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = Executable,
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
