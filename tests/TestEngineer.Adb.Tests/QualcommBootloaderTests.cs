using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Tests;

public sealed class QualcommBootloaderTests
{
    [Theory]
    [InlineData("qcom-unlock", 0, false, false)]
    [InlineData("qcom-unlock", 1, false, false)]
    [InlineData("qcom-unlock", 0, true, false)]
    [InlineData("qcom-unlock", 0, false, true)]
    [InlineData("qcom-lock", 0, false, false)]
    [InlineData("qcom-lock", 1, false, false)]
    [InlineData("qcom-lock", 0, true, false)]
    [InlineData("qcom-lock", 0, false, true)]
    public async Task Qualcomm_UsesConfirmationFlowWithoutCertificateOrReboot(string kind, int exitCode, bool timedOut, bool cancelled)
    {
        var executable = Path.Combine(Path.GetTempPath(), "te-sdk-" + Guid.NewGuid().ToString("N") + ".exe");
        await File.WriteAllTextAsync(executable, "");
        try
        {
            var calls = new List<string[]>();
            var messages = new List<string>();
            var expected = new AdbCommandResult(exitCode, "device response", "", TimedOut: timedOut, Cancelled: cancelled);
            var service = new BootloaderService((tool, arguments, output, token) =>
            {
                Assert.Equal(executable, tool);
                calls.Add(arguments.ToArray());
                if (arguments[0] == "devices") return Task.FromResult(new AdbCommandResult(0, "TARGET fastboot\nOTHER fastboot", ""));
                Assert.Equal(new[] { "-s", "TARGET", "flashing", kind == "qcom-unlock" ? "unlock" : "lock" }, arguments);
                return Task.FromResult(expected);
            });
            var result = await service.RunAsync("TARGET", kind, executable, "no-pem-required.pem", messages.Add);
            Assert.Equal(expected.Succeeded, result.Succeeded);
            Assert.Equal(expected.TimedOut, result.TimedOut);
            Assert.Equal(expected.Cancelled, result.Cancelled);
            Assert.Equal(2, calls.Count);
            Assert.Contains(messages, line => line.Contains("音量＋/－") && line.Contains("电源键"));
            if (result.Succeeded) Assert.Contains("设备会自行重启", result.StandardOutput);
            else Assert.Same(expected, result);
        }
        finally { File.Delete(executable); }
    }
}
