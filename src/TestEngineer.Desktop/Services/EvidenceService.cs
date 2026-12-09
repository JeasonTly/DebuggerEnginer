using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;
using TestEngineer.Core.Settings;

namespace TestEngineer.Desktop.Services;

/// <summary>
/// 一键证据：截屏 → 最近 N 分钟 logcat → 栈顶 Activity → 设备信息（可选 dmesg / ANR / 所选 dumpsys 服务），打成一个 zip。
/// 全程不弹窗，作为一个任务进入任务中心；某一项失败不影响其他项，原因写进 summary.txt。
/// </summary>
public sealed class EvidenceService
{
    private const int FallbackLogcatLines = 5000;
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DumpsysTimeout = TimeSpan.FromSeconds(120);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IDeviceContext _devices;
    private readonly IAdbProcessRunner _adb;
    private readonly IDebugCommandService _debug;
    private readonly IDeviceInfoService _info;
    private readonly IAppSettings _settings;
    private readonly DeviceIdentityService _identities;
    private readonly TaskCenter _tasks;
    private readonly INotifier _notifier;
    private int _running;

    public EvidenceService(
        IDeviceContext devices,
        IAdbProcessRunner adb,
        IDebugCommandService debug,
        IDeviceInfoService info,
        IAppSettings settings,
        DeviceIdentityService identities,
        TaskCenter tasks,
        INotifier notifier)
    {
        _devices = devices;
        _adb = adb;
        _debug = debug;
        _info = info;
        _settings = settings;
        _identities = identities;
        _tasks = tasks;
        _notifier = notifier;
    }

    public EvidenceOptions Options => _settings.Current.Evidence ??= new EvidenceOptions();

    public string Directory => string.IsNullOrWhiteSpace(Options.Directory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "TestEngineer", "Evidence")
        : Options.Directory;

    public void SaveOptions()
    {
        try
        {
            _settings.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notifier.Warn(Loc.T("取证设置没能保存，本次运行内仍然有效。"));
        }
    }

    public void OpenDirectory()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorDialog.Show(Loc.T("打开证据目录失败"), ex.Message);
            return;
        }

        ShellReveal.Reveal(Directory);
    }

    /// <summary>采集一次证据，返回 zip 路径；未采集（无设备、正在采集、取消、全部失败）时返回 null。</summary>
    public async Task<string?> CaptureAsync(CancellationToken cancellationToken = default)
    {
        var device = _devices.Current;
        if (device is null || !device.IsOnline)
        {
            _notifier.Warn(Loc.T("需要一台在线设备才能取证。"));
            return null;
        }

        var serial = device.Serial;
        var identity = _identities.Get(device);
        var options = Options;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var zipPath = Path.Combine(Directory, $"{SafeName(identity.Model)}_{SafeName(identity.SerialTail)}_{stamp}.zip");
        var staging = Path.Combine(Path.GetTempPath(), "TestEngineer", "evidence-" + Guid.NewGuid().ToString("N"));
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            _notifier.Info(Loc.T("正在取证，请稍候。"), Loc.T("查看"), () => _tasks.IsOpen = true);
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var task = _tasks.Start(Loc.T("一键证据"), serial, cts);
        var token = cts.Token;
        var lines = new List<string>();
        var succeeded = 0;
        var failed = 0;

        void Record(bool ok, string name, string? detail = null)
        {
            if (ok)
            {
                succeeded++;
                lines.Add("OK   " + name);
            }
            else
            {
                failed++;
                lines.Add("FAIL " + name + (string.IsNullOrWhiteSpace(detail) ? string.Empty : " — " + detail.ReplaceLineEndings(" ").Trim()));
            }
        }

        void Step(double progress, string message) =>
            task.Report(RunningTaskState.Begin(Loc.T("一键证据")).Update(progress, message));

        try
        {
            System.IO.Directory.CreateDirectory(staging);
            System.IO.Directory.CreateDirectory(Directory);

            // 先截屏：画面要是按下按钮那一刻的状态。
            Step(0.05, Loc.T("截屏…"));
            var shotPath = Path.Combine(staging, "screenshot.png");
            var shot = await _debug.CaptureScreenshotAsync(serial, shotPath, token).ConfigureAwait(false);
            Record(shot.Succeeded && File.Exists(shotPath), "screenshot.png", shot.FailureMessage);

            Step(0.25, Loc.T("导出 logcat…"));
            var (logcatOk, logcatDetail) = await CaptureLogcatAsync(serial, options.LogcatMinutes, Path.Combine(staging, "logcat.txt"), token).ConfigureAwait(false);
            Record(logcatOk, "logcat.txt", logcatDetail);

            Step(0.55, Loc.T("读取栈顶 Activity…"));
            var activity = await RunTextAsync(serial, ["shell", "dumpsys", "activity", "activities"], token).ConfigureAwait(false);
            var topLines = activity.Ok
                ? activity.Text.Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => l.Contains("ResumedActivity", StringComparison.Ordinal) || l.StartsWith("mFocusedApp", StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal)
                    .Take(10)
                    .ToList()
                : new List<string>();
            if (topLines.Count > 0)
            {
                await File.WriteAllLinesAsync(Path.Combine(staging, "activity.txt"), topLines, new UTF8Encoding(false), token).ConfigureAwait(false);
            }

            Record(topLines.Count > 0, "activity.txt", activity.Ok ? Loc.T("没有找到栈顶 Activity") : activity.Text);

            Step(0.7, Loc.T("采集设备信息…"));
            try
            {
                var snapshot = await _info.GetSnapshotAsync(serial, token).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(staging, "device.json"), JsonSerializer.Serialize(snapshot, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
                Record(true, "device.json");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Record(false, "device.json", ex.Message);
            }

            if (options.IncludeDmesg)
            {
                Step(0.8, "dmesg…");
                var dmesg = await RunTextAsync(serial, ["shell", "dmesg"], token).ConfigureAwait(false);
                if (!dmesg.Ok || dmesg.Text.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
                {
                    dmesg = await RunTextAsync(serial, ["shell", "su", "-c", "dmesg"], token).ConfigureAwait(false);
                }

                if (dmesg.Ok)
                {
                    await File.WriteAllTextAsync(Path.Combine(staging, "dmesg.txt"), dmesg.Text, new UTF8Encoding(false), token).ConfigureAwait(false);
                }

                Record(dmesg.Ok, "dmesg.txt", dmesg.Ok ? null : dmesg.Text);
            }

            if (options.IncludeAnr)
            {
                Step(0.85, "ANR…");
                var (anrOk, anrDetail) = await CaptureAnrAsync(serial, Path.Combine(staging, "anr"), token).ConfigureAwait(false);
                Record(anrOk, "anr/", anrDetail);
            }

            var dumpsys = (options.DumpsysServices ?? [])
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (dumpsys.Count > 0)
            {
                var dumpDir = Path.Combine(staging, "dumpsys");
                System.IO.Directory.CreateDirectory(dumpDir);
                for (var i = 0; i < dumpsys.Count; i++)
                {
                    var service = dumpsys[i];
                    Step(0.86 + (0.06 * i / dumpsys.Count), "dumpsys " + service + "…");
                    var dump = await RunTextAsync(serial, ["shell", "dumpsys", service], token, DumpsysTimeout).ConfigureAwait(false);
                    var empty = dump.Ok && (string.IsNullOrWhiteSpace(dump.Text) || dump.Text.TrimStart().StartsWith("Can't find service", StringComparison.OrdinalIgnoreCase));
                    if (dump.Ok && !empty)
                    {
                        await File.WriteAllTextAsync(Path.Combine(dumpDir, SafeName(service) + ".txt"), dump.Text, new UTF8Encoding(false), token).ConfigureAwait(false);
                    }

                    Record(dump.Ok && !empty, "dumpsys/" + SafeName(service) + ".txt", empty ? Loc.T("设备上没有这个服务或输出为空") : (dump.Ok ? null : dump.Text));
                }
            }

            Step(0.92, Loc.T("打包…"));
            var summary = new StringBuilder();
            summary.AppendLine(Loc.T("TestEngineer 一键证据"));
            var capturedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            summary.AppendLine(Loc.F($"采集时间：{capturedAt}"));
            summary.AppendLine(Loc.F($"设备：{identity.Model}  序列号：{serial}"));
            summary.AppendLine(Loc.F($"logcat 范围：最近 {options.LogcatMinutes} 分钟"));
            if (dumpsys.Count > 0)
            {
                summary.AppendLine("dumpsys: " + string.Join(", ", dumpsys));
            }
            if (topLines.Count > 0)
            {
                summary.AppendLine(Loc.F($"栈顶：{topLines[0]}"));
            }

            summary.AppendLine();
            foreach (var line in lines)
            {
                summary.AppendLine(line);
            }

            summary.AppendLine();
            summary.AppendLine(Loc.T("提醒：logcat 可能包含账号、位置等敏感信息，分享前请自行检查。"));
            await File.WriteAllTextAsync(Path.Combine(staging, "summary.txt"), summary.ToString(), new UTF8Encoding(false), token).ConfigureAwait(false);

            if (succeeded == 0)
            {
                task.Complete(RunningTaskStatus.Failed, Loc.T("所有项目都没有采集成功"));
                ErrorDialog.Show(Loc.T("一键证据失败"), string.Join(Environment.NewLine, lines), serial: serial);
                return null;
            }

            await Task.Run(() => ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false), token).ConfigureAwait(false);
            task.Complete(
                RunningTaskStatus.Succeeded,
                failed > 0 ? Loc.F($"{failed} 项没有采集到，详见 summary.txt") : Path.GetFileName(zipPath),
                zipPath);
            return zipPath;
        }
        catch (OperationCanceledException)
        {
            task.Complete(RunningTaskStatus.Cancelled);
            TryDeleteFile(zipPath);
            return null;
        }
        catch (Exception ex)
        {
            // 任何意外都要让任务结束，避免任务中心里一直显示「进行中」。
            task.Complete(RunningTaskStatus.Failed, ex.Message);
            TryDeleteFile(zipPath);
            ErrorDialog.Show(Loc.T("一键证据失败"), ex.Message, serial: serial);
            return null;
        }
        finally
        {
            TryDeleteDirectory(staging);
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task<(bool Ok, string? Detail)> CaptureLogcatAsync(string serial, int minutes, string path, CancellationToken token)
    {
        minutes = Math.Clamp(minutes, 1, 60);

        // 以设备时间为准（-T 接受 epoch 秒），取不到时退回最后 N 行。
        var epoch = await RunTextAsync(serial, ["shell", "date", "+%s"], token).ConfigureAwait(false);
        (bool Ok, string Text) log = (false, string.Empty);
        if (epoch.Ok && long.TryParse(epoch.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var now))
        {
            var since = (now - (minutes * 60L)).ToString(CultureInfo.InvariantCulture) + ".000";
            log = await RunTextAsync(serial, ["logcat", "-d", "-v", "threadtime", "-T", since], token).ConfigureAwait(false);
        }

        var fallback = false;
        if (!log.Ok || string.IsNullOrWhiteSpace(log.Text))
        {
            fallback = true;
            log = await RunTextAsync(serial, ["logcat", "-d", "-v", "threadtime", "-t", FallbackLogcatLines.ToString(CultureInfo.InvariantCulture)], token).ConfigureAwait(false);
        }

        if (!log.Ok)
        {
            return (false, log.Text);
        }

        await File.WriteAllTextAsync(path, log.Text, new UTF8Encoding(false), token).ConfigureAwait(false);
        return (true, fallback ? Loc.F($"设备时间不可用，改为最后 {FallbackLogcatLines} 行") : null);
    }

    private async Task<(bool Ok, string? Detail)> CaptureAnrAsync(string serial, string directory, CancellationToken token)
    {
        var list = await RunTextAsync(serial, ["shell", "su", "-c", "ls -t /data/anr"], token).ConfigureAwait(false);
        var newest = list.Ok
            ? list.Text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.Contains(' ', StringComparison.Ordinal) && !l.Contains('/', StringComparison.Ordinal))
            : null;
        if (newest is null)
        {
            return (false, list.Ok ? Loc.T("没有 ANR 文件") : list.Text);
        }

        var content = await RunTextAsync(serial, ["shell", "su", "-c", "cat /data/anr/" + newest], token).ConfigureAwait(false);
        if (!content.Ok)
        {
            return (false, content.Text);
        }

        System.IO.Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, SafeName(newest)), content.Text, new UTF8Encoding(false), token).ConfigureAwait(false);
        return (true, null);
    }

    /// <summary>执行 adb 并返回 (成功, 文本)：成功时为 stdout，失败时为失败原因。</summary>
    private async Task<(bool Ok, string Text)> RunTextAsync(string serial, IReadOnlyList<string> arguments, CancellationToken token, TimeSpan? timeout = null)
    {
        var result = await _adb.RunAsync(arguments, serial, timeout ?? StepTimeout, cancellationToken: token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result.Succeeded
            ? (true, result.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal))
            : (false, result.FailureMessage);
    }

    private static string SafeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray();
        var name = new string(chars).Trim('_', '.');
        return name.Length == 0 ? "device" : name;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (System.IO.Directory.Exists(path))
            {
                System.IO.Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
