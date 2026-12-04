using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb;

public sealed class BootloaderService
{
    public delegate Task<AdbCommandResult> FastbootRunner(string executable, IReadOnlyList<string> arguments, Action<string>? output, CancellationToken cancellationToken);
    private readonly FastbootRunner _run;
    public BootloaderService(FastbootRunner? run = null) => _run = run ?? RunProcessAsync;

    public async Task<AdbCommandResult> RunAsync(string serial, string kind, string executable, string? pem,
        Action<string>? output = null, CancellationToken cancellationToken = default, bool waitForDevice = false)
    {
        if (serial.Any(char.IsWhiteSpace))
            return AdbCommandResult.Failure(Loc.T("请输入 fastboot devices 中目标设备的完整序列号。"));
        if (kind is not ("sprd-unlock" or "sprd-lock" or "mtk-unlock" or "mtk-lock" or "qcom-unlock" or "qcom-lock"))
            return AdbCommandResult.Failure(Loc.T("未知的 Bootloader 操作。"));
        if (!File.Exists(executable) || !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase))
            return AdbCommandResult.Failure(Loc.T("未找到 fastboot.exe，请重新选择工具文件。"));

        // 在任何设备操作前校验私钥，避免切到 fastboot 后才发现配置不可用。
        using var rsa = RSA.Create();
        if (kind == "sprd-unlock")
        {
            try { rsa.ImportFromPem(await File.ReadAllTextAsync(pem ?? "", cancellationToken)); }
            catch (Exception ex) when (ex is IOException or ArgumentException or CryptographicException or UnauthorizedAccessException)
            { return AdbCommandResult.Failure(Loc.T("无法读取 RSA PEM 私钥，请选择该机型对应的未加密私钥。") + ex.Message); }
            if (rsa.KeySize != 4096) return AdbCommandResult.Failure(Loc.T("展讯手册要求 RSA 4096 位私钥，请核对 PEM 与机型。"));
            try { rsa.ExportParameters(true); }
            catch (CryptographicException) { return AdbCommandResult.Failure(Loc.T("所选 PEM 不含 RSA 私钥，请重新选择。")); }
        }

        var wait = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var devices = await _run(executable, ["devices"], output, cancellationToken);
            if (!devices.Succeeded) return devices;
            var available = devices.StandardOutput.Split('\n')
                .Select(line => Regex.Match(line.Trim(), @"^(\S+)\s+fastboot(?:\s|$)"))
                .Where(match => match.Success).Select(match => match.Groups[1].Value).Distinct().ToArray();
            if (string.IsNullOrEmpty(serial))
            {
                if (available.Length > 1)
                    return AdbCommandResult.Failure(Loc.T("检测到多台 fastboot 设备，请只连接目标设备后重试。"));
                if (available.Length == 1) serial = available[0];
            }
            if (devices.StandardOutput.Split('\n').Any(line =>
                Regex.IsMatch(line.Trim(), "^" + Regex.Escape(serial) + @"\s+fastboot(?:\s|$)"))) break;
            if (!waitForDevice || wait.Elapsed >= TimeSpan.FromSeconds(30))
                return AdbCommandResult.Failure(Loc.T("目标序列号未出现在 fastboot devices 中。请确认设备已进入 Bootloader、驱动正常，并核对序列号后重试。"));
            await Task.Delay(1000, cancellationToken);
        }

        output?.Invoke("fastboot -s " + serial);
        Task<AdbCommandResult> Run(params string[] args)
        {
            output?.Invoke("$ fastboot -s " + serial + " " + string.Join(' ', args));
            return _run(executable, ["-s", serial, .. args], output, cancellationToken);
        }
        var unlocking = kind.EndsWith("-unlock", StringComparison.Ordinal);
        async Task<AdbCommandResult> CompleteOperationAsync(AdbCommandResult operation)
        {
            if (!operation.Succeeded) return operation;
            var recovery = unlocking
                ? Loc.T("解锁已完成，但自动重启未完成。请勿重复解锁；请检查设备状态，重新执行 fastboot reboot 或手动重启。")
                : Loc.T("上锁已完成，但自动重启未完成。请勿重复上锁；请检查设备状态，重新执行 fastboot reboot 或手动重启。");
            AdbCommandResult reboot;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                output?.Invoke(unlocking ? Loc.T("解锁已完成，正在重启设备…") : Loc.T("上锁已完成，正在重启设备…"));
                reboot = await Run("reboot");
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                output?.Invoke(recovery);
                return new AdbCommandResult(-1, operation.CombinedOutput, recovery + Environment.NewLine + ex.Message,
                    Cancelled: ex is OperationCanceledException);
            }
            if (!reboot.Succeeded)
            {
                output?.Invoke(recovery);
                return reboot with
                {
                    StandardOutput = operation.CombinedOutput + Environment.NewLine + reboot.StandardOutput,
                    StandardError = recovery + Environment.NewLine + reboot.StandardError,
                };
            }
            var completed = unlocking
                ? Loc.T("解锁已完成，已发送重启指令，请等待系统启动。")
                : Loc.T("上锁已完成，已发送重启指令，请等待系统启动。");
            output?.Invoke(completed);
            return reboot with { StandardOutput = operation.CombinedOutput + Environment.NewLine + reboot.CombinedOutput + Environment.NewLine + completed };
        }
        string? temporaryDirectory = null;
        try
        {
            if (kind is "qcom-unlock" or "qcom-lock")
            {
                output?.Invoke(Loc.T("高通：请用音量＋/－选择是否确认解锁或上锁，再按电源键确认；确认后设备会自行重启。"));
                var operation = await Run("flashing", unlocking ? "unlock" : "lock");
                if (!operation.Succeeded) return operation;
                var completed = Loc.T("高通：命令已完成，请核对设备确认结果；确认后设备会自行重启。");
                output?.Invoke(completed);
                return operation with { StandardOutput = operation.StandardOutput + Environment.NewLine + completed };
            }
            if (kind == "sprd-unlock")
            {
                var tokenResult = await Run("oem", "get_identifier_token");
                if (!tokenResult.Succeeded) return tokenResult;
                var token = ParseIdentifierToken(tokenResult.CombinedOutput);
                var certificate = SignIdentifier(token, rsa);
                temporaryDirectory = Path.Combine(Path.GetTempPath(), "TestEngineer-unlock-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temporaryDirectory);
                var certificatePath = Path.Combine(temporaryDirectory, "certificate.bin");
                await File.WriteAllBytesAsync(certificatePath, certificate, cancellationToken);
                output?.Invoke(Loc.T("展讯：请在设备上按音量－确认解锁，音量＋取消。状态变化会擦除用户数据。"));
                return await CompleteOperationAsync(await Run("flashing", "unlock_bootloader", certificatePath));
            }
            if (kind == "mtk-unlock")
                output?.Invoke(Loc.T("MTK：请在设备上按音量＋确认解锁，并以设备屏幕提示为准。状态变化会擦除用户数据。"));
            else
                output?.Invoke(Loc.T("正在请求上锁，请按设备屏幕提示确认。上锁后将启用启动验证。"));
            var result = await Run("flashing", kind.EndsWith("-unlock", StringComparison.Ordinal) ? "unlock" : "lock");
            return await CompleteOperationAsync(result);
        }
        finally
        {
            if (temporaryDirectory is not null)
            {
                try { Directory.Delete(temporaryDirectory, true); }
                catch (IOException) { output?.Invoke(Loc.T("临时凭证未能删除：") + temporaryDirectory); }
                catch (UnauthorizedAccessException) { output?.Invoke(Loc.T("临时凭证未能删除：") + temporaryDirectory); }
            }
        }
    }

    public static string? FindFastboot(bool sprd, string? baseDirectory = null)
    {
        var root = new DirectoryInfo(baseDirectory ?? AppContext.BaseDirectory);
        for (var depth = 0; root is not null && depth < 9; depth++, root = root.Parent)
        {
            var path = Path.Combine(root.FullName, "tools", "third-party", sprd ? "sprd-fastboot" : "platform-tools", "fastboot.exe");
            if (File.Exists(path)) return path;
        }
        if (!sprd)
        {
            foreach (var name in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            {
                var sdk = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrWhiteSpace(sdk)) continue;
                var path = Path.Combine(sdk, "platform-tools", "fastboot.exe");
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    public static byte[] ParseIdentifierToken(string output)
    {
        var token = new StringBuilder();
        var started = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = Regex.Replace(raw.Trim(), @"^\(bootloader\)\s*", "");
            var marker = line.IndexOf("Identifier token:", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0) { started = true; line = line[(marker + "Identifier token:".Length)..].Trim(); }
            if (!started || line.Length == 0) continue;
            if (!Regex.IsMatch(line, @"^[0-9a-fA-F ]+$")) break;
            token.Append(line.Replace(" ", ""));
        }
        if (token.Length == 0 || token.Length % 2 != 0 || token.Length > 128)
            throw new FormatException(Loc.T("设备 token 缺失或格式无效（应为不超过 64 字节的十六进制）。请核对展讯 fastboot 工具版本后重试。"));
        return Convert.FromHexString(token.ToString());
    }

    public static byte[] SignIdentifier(byte[] token, RSA privateKey)
    {
        if (token.Length is 0 or > 64) throw new ArgumentException(Loc.T("Token 必须为 1–64 字节。"), nameof(token));
        // 与原厂脚本一致：十六进制解码、尾部补零至 64 字节、SHA256 / RSA PKCS#1 v1.5。
        var padded = new byte[64];
        token.CopyTo(padded, 0);
        return privateKey.SignData(padded, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static async Task<AdbCommandResult> RunProcessAsync(string executable, IReadOnlyList<string> arguments,
        Action<string>? output, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!,
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        using var timeout = new CancellationTokenSource(arguments[0] == "devices" ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(3));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outputLock = new object();
        process.Start();
        async Task Drain(StreamReader reader, StringBuilder buffer)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                buffer.AppendLine(line);
                lock (outputLock) output?.Invoke(line);
            }
        }
        var reads = Task.WhenAll(Drain(process.StandardOutput, stdout), Drain(process.StandardError, stderr));
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            await reads;
            output?.Invoke(Loc.T("PC 端等待已停止；设备可能已经改变状态，请检查设备屏幕后再操作。"));
            return new(-1, stdout.ToString(), stderr.ToString(), TimedOut: !cancellationToken.IsCancellationRequested, Cancelled: cancellationToken.IsCancellationRequested);
        }
        await reads;
        return new(process.ExitCode, stdout.ToString(), stderr.ToString());
    }
}
