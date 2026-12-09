using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TestEngineer.Core.Abstractions;

namespace TestEngineer.Mirror;

public enum ScreenRecorderState
{
    Idle = 0,

    /// <summary>scrcpy 已拉起，还没打出「Recording started」。</summary>
    Starting,

    Recording,
}

/// <summary>一次录屏的结果：文件路径、是否写出了可用文件、失败原因。</summary>
public sealed record ScreenRecordResult(string Path, bool Saved, string? Error, TimeSpan Duration);

/// <summary>
/// 独立录屏：另起一个无窗口的 scrcpy（--no-window --record），与投屏会话互不影响。
/// 投屏因旋转、拖动分隔条、重连而重建时录屏照常进行。
/// </summary>
public interface IScreenRecorder
{
    ScreenRecorderState State { get; }

    string? Serial { get; }

    string? Path { get; }

    /// <summary>真正开始写文件的时间（UTC）；未开始时为 null。</summary>
    DateTime? StartedUtc { get; }

    /// <summary>状态变化（可能在后台线程触发）。</summary>
    event EventHandler? StateChanged;

    /// <summary>录屏进程自己退出（设备断开等）时触发，带上结果；主动 StopAsync 不触发。</summary>
    event EventHandler<ScreenRecordResult>? Interrupted;

    /// <summary>启动录屏，等到 scrcpy 确认开始写文件（或失败）再返回。</summary>
    Task StartAsync(string serial, string path, ScreenRecordOptions options, CancellationToken cancellationToken = default);

    /// <summary>结束录屏并等文件写完。</summary>
    Task<ScreenRecordResult?> StopAsync();

    /// <summary>进程退出前同步结束。</summary>
    void ForceStop();
}

public sealed class ScreenRecordOptions
{
    public int MaxSize { get; init; }

    public int BitRate { get; init; } = 8_000_000;

    public int MaxFps { get; init; } = 30;
}

public sealed class ScrcpyScreenRecorder : IScreenRecorder
{
    /// <summary>录屏进程的窗口标题前缀不存在（无窗口），用 PID 记下，避免投屏清理残留时误杀。</summary>
    private static readonly HashSet<int> RecorderPids = [];

    private readonly IToolLocator _tools;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Process? _process;
    private ScreenRecorderState _state;
    private string? _serial;
    private string? _path;
    private DateTime? _startedUtc;
    private DateTime _launchedUtc;
    private bool _stopping;
    private TaskCompletionSource<bool>? _started;
    private string? _lastError;

    public ScrcpyScreenRecorder(IToolLocator tools, ILogger<ScrcpyScreenRecorder>? logger = null)
    {
        _tools = tools;
        _logger = logger ?? NullLogger<ScrcpyScreenRecorder>.Instance;
    }

    public ScreenRecorderState State
    {
        get { lock (_gate) return _state; }
    }

    public string? Serial
    {
        get { lock (_gate) return _serial; }
    }

    public string? Path
    {
        get { lock (_gate) return _path; }
    }

    public DateTime? StartedUtc
    {
        get { lock (_gate) return _startedUtc; }
    }

    public event EventHandler? StateChanged;

    public event EventHandler<ScreenRecordResult>? Interrupted;

    /// <summary>该 PID 是不是本程序拉起的录屏进程。</summary>
    internal static bool IsRecorderProcess(int pid)
    {
        lock (RecorderPids) return RecorderPids.Contains(pid);
    }

    public async Task StartAsync(string serial, string path, ScreenRecordOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        options ??= new ScreenRecordOptions();

        if (State != ScreenRecorderState.Idle)
        {
            throw new InvalidOperationException("已经在录屏。");
        }

        var scrcpy = _tools.FindScrcpy();
        if (string.IsNullOrWhiteSpace(scrcpy) || !File.Exists(scrcpy))
        {
            throw new FileNotFoundException("未找到 scrcpy.exe。请确认 tools/third-party 已解压或在设置中指定路径。");
        }

        var psi = new ProcessStartInfo
        {
            FileName = scrcpy,
            WorkingDirectory = System.IO.Path.GetDirectoryName(scrcpy) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        psi.ArgumentList.Add("--serial");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("--no-window");
        psi.ArgumentList.Add("--no-control");
        psi.ArgumentList.Add("--no-audio");
        psi.ArgumentList.Add("--video-codec=h264");
        if (options.MaxSize > 0)
        {
            psi.ArgumentList.Add("--max-size");
            psi.ArgumentList.Add(options.MaxSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        psi.ArgumentList.Add("--video-bit-rate");
        psi.ArgumentList.Add(options.BitRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--max-fps");
        psi.ArgumentList.Add(Math.Clamp(options.MaxFps, 1, 120).ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--record");
        psi.ArgumentList.Add(path);

        var adb = _tools.FindAdb();
        if (!string.IsNullOrWhiteSpace(adb))
        {
            psi.Environment["ADB"] = adb;
        }

        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        lock (_gate)
        {
            _process = process;
            _serial = serial;
            _path = path;
            _startedUtc = null;
            _stopping = false;
            _lastError = null;
            _started = started;
            _state = ScreenRecorderState.Starting;
        }

        RaiseStateChanged();
        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        process.Exited += (_, _) => OnExited(process);

        try
        {
            bool launched;
            lock (ConsoleGate)
            {
                // 若本进程继承了「忽略 Ctrl+C」（如被以新进程组方式拉起），子进程也会继承，结束录屏时 Ctrl+C 就无效。
                SetConsoleCtrlHandler(IntPtr.Zero, false);
                launched = process.Start();
            }

            if (!launched)
            {
                throw new InvalidOperationException("无法启动 scrcpy 录屏进程。");
            }

            lock (RecorderPids) RecorderPids.Add(process.Id);
            _launchedUtc = DateTime.UtcNow;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var ok = await started.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (!ok)
            {
                throw new InvalidOperationException(_lastError ?? "scrcpy 录屏进程已退出。");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "启动录屏失败");
            KillAndReset(process);
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("等待 scrcpy 开始录制超时。");
            }

            throw;
        }
    }

    public async Task<ScreenRecordResult?> StopAsync()
    {
        Process? process;
        string? path;
        DateTime? startedUtc;
        lock (_gate)
        {
            process = _process;
            path = _path;
            startedUtc = _startedUtc;
            if (process is null || path is null)
            {
                return null;
            }

            _stopping = true;
        }

        var duration = startedUtc is { } s ? DateTime.UtcNow - s : TimeSpan.Zero;
        try
        {
            if (!process.HasExited)
            {
                // Ctrl+C 让 scrcpy 正常收尾写 mp4 的 moov；直接 Kill 会留下无法播放的文件。
                SendCtrlC(process.Id);
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try
                {
                    await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogWarning("scrcpy 录屏没有响应 Ctrl+C，强制结束");
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "停止录屏失败");
        }

        var error = _lastError;
        Reset(process);
        var saved = File.Exists(path) && new FileInfo(path).Length > 0;
        return new ScreenRecordResult(path, saved, saved ? null : error, duration);
    }

    public void ForceStop()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _stopping = true;
        }

        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                SendCtrlC(process.Id);
                if (!process.WaitForExit(3000))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2000);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "强制结束录屏失败");
        }

        Reset(process);
    }

    private void OnLine(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }

        _logger.LogInformation("scrcpy-record {Line}", line);
        TaskCompletionSource<bool>? started = null;
        lock (_gate)
        {
            if (line.Contains("Recording started", StringComparison.OrdinalIgnoreCase) && _state == ScreenRecorderState.Starting)
            {
                _state = ScreenRecorderState.Recording;
                _startedUtc = DateTime.UtcNow;
                started = _started;
            }
            else if (line.StartsWith("ERROR:", StringComparison.Ordinal))
            {
                _lastError = line["ERROR:".Length..].Trim();
            }
        }

        if (started is not null)
        {
            started.TrySetResult(true);
            RaiseStateChanged();
        }
    }

    private void OnExited(Process process)
    {
        bool stopping;
        string? path;
        DateTime? startedUtc;
        TaskCompletionSource<bool>? started;
        lock (_gate)
        {
            if (!ReferenceEquals(process, _process))
            {
                return;
            }

            stopping = _stopping;
            path = _path;
            startedUtc = _startedUtc;
            started = _started;
            if (!stopping)
            {
                _lastError ??= $"scrcpy 录屏进程已退出（code={SafeExitCode(process)}）";
            }
        }

        // 还在等启动：交给 StartAsync 去处理。
        if (started is not null && !started.Task.IsCompleted)
        {
            started.TrySetResult(false);
            return;
        }

        if (stopping || path is null)
        {
            return;
        }

        var error = _lastError;
        Reset(process);
        var saved = File.Exists(path) && new FileInfo(path).Length > 0;
        var duration = startedUtc is { } s ? DateTime.UtcNow - s : TimeSpan.Zero;
        Interrupted?.Invoke(this, new ScreenRecordResult(path, saved, error, duration));
    }

    private void KillAndReset(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 进程没起来或已退出。
        }

        Reset(process);
    }

    private void Reset(Process process)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(process, _process))
            {
                return;
            }

            _process = null;
            _serial = null;
            _path = null;
            _startedUtc = null;
            _started = null;
            _stopping = false;
            _state = ScreenRecorderState.Idle;
        }

        try
        {
            lock (RecorderPids) RecorderPids.Remove(process.Id);
        }
        catch (InvalidOperationException)
        {
            // 进程从未启动，没有 Id。
        }

        try { process.Dispose(); } catch (InvalidOperationException) { /* 已释放 */ }
        RaiseStateChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch (InvalidOperationException) { return -1; }
    }

    private static readonly object ConsoleGate = new();

    /// <summary>向 scrcpy 的隐藏控制台发送 Ctrl+C。本进程是 GUI 程序，没有自己的控制台，可以临时附加。</summary>
    private static void SendCtrlC(int pid)
    {
        lock (ConsoleGate)
        {
            FreeConsole();
            if (!AttachConsole((uint)pid))
            {
                return;
            }

            SetConsoleCtrlHandler(IntPtr.Zero, true);
            try
            {
                GenerateConsoleCtrlEvent(CtrlCEvent, 0);
                // 事件异步投递，立刻恢复会让本进程收到 Ctrl+C 而退出。
                Thread.Sleep(300);
            }
            finally
            {
                FreeConsole();
                SetConsoleCtrlHandler(IntPtr.Zero, false);
            }
        }
    }

    private const uint CtrlCEvent = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handlerRoutine, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);
}
