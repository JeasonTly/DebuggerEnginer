using System.Text;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.DeviceTests;

/// <summary>
/// adb pull/push 先落到纯 ASCII 临时目录。本地路径含中文时，直接把该路径传给 adb 会失败。
/// 做法与 <c>FileManagerService</c> 的暂存目录相同。
/// </summary>
internal static class DeviceTestTransfer
{
    public static async Task<string?> PushTextAsync(
        IAdbProcessRunner runner,
        string serial,
        string remotePath,
        string content,
        CancellationToken cancellationToken)
    {
        var stage = CreateStage();
        try
        {
            var local = Path.Combine(stage, "file");
            var payload = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            await File.WriteAllTextAsync(local, payload, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
                .ConfigureAwait(false);
            var result = await runner.RunAsync(
                ["push", local, remotePath],
                serial,
                TimeSpan.FromMinutes(2),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return result.Succeeded ? null : result.FailureMessage;
        }
        finally
        {
            TryDelete(stage);
        }
    }

    internal static string CreateStage()
    {
        var dir = Path.Combine(AsciiStageRoot(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string AsciiStageRoot()
    {
        var temp = Path.Combine(Path.GetTempPath(), "TestEngineer", "pull");
        if (!ContainsNonAscii(temp))
        {
            return temp;
        }

        var system = Environment.GetEnvironmentVariable("SystemDrive");
        if (string.IsNullOrWhiteSpace(system) || ContainsNonAscii(system))
        {
            system = "C:";
        }

        return Path.Combine(system + "\\", "ProgramData", "TestEngineer", "pull");
    }

    private static bool ContainsNonAscii(string path)
    {
        foreach (var ch in path)
        {
            if (ch > 127)
            {
                return true;
            }
        }

        return false;
    }

    internal static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
