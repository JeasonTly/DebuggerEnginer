using System.Security.Cryptography;
using TestEngineer.Core.Models;

namespace TestEngineer.Adb.Tests;

public sealed class BootloaderServiceTests
{
    [Theory]
    [InlineData("mtk-unlock", 1, false, false)]
    [InlineData("mtk-unlock", 0, true, false)]
    [InlineData("mtk-unlock", 0, false, true)]
    [InlineData("mtk-lock", 1, false, false)]
    [InlineData("mtk-lock", 0, true, false)]
    [InlineData("mtk-lock", 0, false, true)]
    [InlineData("sprd-lock", 1, false, false)]
    [InlineData("sprd-lock", 0, true, false)]
    [InlineData("sprd-lock", 0, false, true)]
    public async Task FailedOrInterruptedOperation_DoesNotReboot(string kind, int exitCode, bool timedOut, bool cancelled)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
        await File.WriteAllTextAsync(path, "");
        try
        {
            var calls = new List<string[]>();
            var failed = new AdbCommandResult(exitCode, "", "unlock rejected", TimedOut: timedOut, Cancelled: cancelled);
            var service = new BootloaderService((exe, args, output, token) =>
            {
                calls.Add(args.ToArray());
                if (args[0] == "devices") return Task.FromResult(new AdbCommandResult(0, "TARGET fastboot", ""));
                Assert.Equal(new[] { "-s", "TARGET", "flashing", kind == "mtk-unlock" ? "unlock" : "lock" }, args);
                return Task.FromResult(failed);
            });
            Assert.Same(failed, await service.RunAsync("TARGET", kind, path, null));
            Assert.Equal(2, calls.Count);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("mtk-unlock", false)]
    [InlineData("mtk-unlock", true)]
    [InlineData("mtk-lock", false)]
    [InlineData("mtk-lock", true)]
    [InlineData("sprd-lock", false)]
    [InlineData("sprd-lock", true)]
    public async Task RebootFailure_ReportsOperationAlreadyCompletedWithoutRetry(string kind, bool throws)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
        await File.WriteAllTextAsync(path, "");
        try
        {
            var calls = new List<string[]>();
            var service = new BootloaderService((exe, args, output, token) =>
            {
                calls.Add(args.ToArray());
                if (args[0] == "devices") return Task.FromResult(new AdbCommandResult(0, "TARGET fastboot", ""));
                if (args[2] == "flashing") return Task.FromResult(new AdbCommandResult(0, "unlock OKAY", ""));
                Assert.Equal(new[] { "-s", "TARGET", "reboot" }, args);
                if (throws) throw new System.ComponentModel.Win32Exception("USB disconnected");
                return Task.FromResult(AdbCommandResult.Failure("USB disconnected"));
            });
            var result = await service.RunAsync("TARGET", kind, path, null);
            Assert.False(result.Succeeded);
            Assert.Contains("unlock OKAY", result.StandardOutput);
            Assert.Contains(kind == "mtk-unlock" ? "解锁已完成" : "上锁已完成", result.StandardError);
            Assert.Contains("USB disconnected", result.StandardError);
            Assert.Equal(3, calls.Count);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("mtk-unlock")]
    [InlineData("mtk-lock")]
    [InlineData("sprd-lock")]
    public async Task CancellationAfterOperation_PreservesStageAndSkipsReboot(string kind)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
        await File.WriteAllTextAsync(path, "");
        using var cts = new CancellationTokenSource();
        try
        {
            var calls = 0;
            var service = new BootloaderService((exe, args, output, token) =>
            {
                calls++;
                if (args[0] == "devices") return Task.FromResult(new AdbCommandResult(0, "TARGET fastboot", ""));
                Assert.Equal(new[] { "-s", "TARGET", "flashing", kind == "mtk-unlock" ? "unlock" : "lock" }, args);
                cts.Cancel();
                return Task.FromResult(new AdbCommandResult(0, "unlock OKAY", ""));
            });
            var result = await service.RunAsync("TARGET", kind, path, null, cancellationToken: cts.Token);
            Assert.True(result.Cancelled);
            Assert.Contains(kind == "mtk-unlock" ? "解锁已完成" : "上锁已完成", result.StandardError);
            Assert.Equal(2, calls);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("SINGLE fastboot\n", true)]
    [InlineData("ONE fastboot\nTWO fastboot\n", false)]
    public async Task AutomaticTarget_RequiresExactlyOneFastbootDevice(string listing, bool expected)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
        await File.WriteAllTextAsync(path, "");
        try
        {
            var calls = 0;
            var service = new BootloaderService((exe, args, output, token) =>
            {
                calls++;
                if (args[0] == "devices") return Task.FromResult(new AdbCommandResult(0, listing, ""));
                Assert.Equal(calls == 2 ? new[] { "-s", "SINGLE", "flashing", "unlock" } : new[] { "-s", "SINGLE", "reboot" }, args);
                return Task.FromResult(new AdbCommandResult(0, "OKAY", ""));
            });
            var result = await service.RunAsync("", "mtk-unlock", path, null);
            Assert.Equal(expected, result.Succeeded);
            Assert.Equal(expected ? 3 : 1, calls);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ToolResolution_SeparatesPlatformsAndFindsParentBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), "te-tools-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var folder in new[] { "sprd-fastboot", "platform-tools" })
            {
                var directory = Path.Combine(root, "tools", "third-party", folder);
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "fastboot.exe"), "");
            }
            var nested = Path.Combine(root, "bin", "debug");
            Directory.CreateDirectory(nested);
            Assert.Equal(Path.Combine(root, "tools", "third-party", "sprd-fastboot", "fastboot.exe"), BootloaderService.FindFastboot(true, nested));
            Assert.Equal(Path.Combine(root, "tools", "third-party", "platform-tools", "fastboot.exe"), BootloaderService.FindFastboot(false, nested));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("(bootloader) Identifier token:\n(bootloader) 30313233\n343339\nOKAY [0.1s]", "30313233343339")]
    [InlineData("Identifier token: 0102\n(bootloader) aAbB\nFinished.", "0102AABB")]
    public void Token_CapturesAllFragments(string output, string expected) =>
        Assert.Equal(expected, Convert.ToHexString(BootloaderService.ParseIdentifierToken(output)));

    [Theory]
    [InlineData("OKAY")]
    [InlineData("Identifier token: 123")]
    [InlineData("Identifier token: xyz")]
    public void Token_RejectsMissingOrMalformed(string output) =>
        Assert.Throws<FormatException>(() => BootloaderService.ParseIdentifierToken(output));

    [Fact]
    public void Signature_MatchesFactoryScriptPaddingAndOpenSslAlgorithm()
    {
        using var key = RSA.Create(4096);
        byte[] token = [1, 2, 3, 4];
        var signature = BootloaderService.SignIdentifier(token, key);
        var expectedPayload = new byte[64];
        token.CopyTo(expectedPayload, 0);
        Assert.Equal(512, signature.Length);
        Assert.True(key.VerifyData(expectedPayload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.False(key.VerifyData(token, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        Assert.Throws<FormatException>(() => BootloaderService.ParseIdentifierToken("Identifier token: " + new string('a', 130)));
    }

    [Theory]
    [InlineData("sprd-unlock", "unlock_bootloader", "音量－")]
    [InlineData("mtk-unlock", "unlock", "音量＋")]
    [InlineData("sprd-lock", "lock", "上锁")]
    [InlineData("mtk-lock", "lock", "上锁")]
    public async Task Workflow_BindsSerialUsesCorrectProtocolAndCleansCertificate(string kind, string action, string hint)
    {
        var directory = Path.Combine(Path.GetTempPath(), "te-bootloader-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var executable = Path.Combine(directory, "fastboot 测试.exe");
            var pem = Path.Combine(directory, "机型.pem");
            await File.WriteAllTextAsync(executable, "");
            using var key = RSA.Create(4096);
            await File.WriteAllTextAsync(pem, key.ExportRSAPrivateKeyPem());
            var calls = new List<string[]>();
            var messages = new List<string>();
            string? certificate = null;
            var service = new BootloaderService(async (exe, args, output, token) =>
            {
                Assert.Equal(executable, exe);
                calls.Add(args.ToArray());
                if (args[0] == "devices") return new(0, "OTHER fastboot\nTARGET fastboot\n", "");
                Assert.Equal(new[] { "-s", "TARGET" }, args.Take(2));
                if (args.Contains("get_identifier_token")) return new(0, "", "(bootloader) Identifier token:\n(bootloader) 0102\n0304\nOKAY");
                if (args[2] == "reboot")
                {
                    Assert.Equal(3, args.Count);
                    return new(0, "rebooting", "");
                }
                Assert.Equal(action, args[3]);
                if (kind == "sprd-unlock")
                {
                    certificate = args[4];
                    var payload = new byte[64];
                    new byte[] { 1, 2, 3, 4 }.CopyTo(payload, 0);
                    Assert.True(key.VerifyData(payload, await File.ReadAllBytesAsync(certificate, token), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                }
                return new(0, "OKAY", "");
            });
            var result = await service.RunAsync("TARGET", kind, executable, pem, messages.Add);
            Assert.True(result.Succeeded);
            Assert.Equal(kind == "sprd-unlock" ? 4 : 3, calls.Count);
            Assert.Equal(new[] { "-s", "TARGET", "reboot" }, calls[^1]);
            Assert.Contains(messages, m => m.Contains(hint));
            if (certificate is not null) Assert.False(File.Exists(certificate));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task WrongDevice_StopsBeforeAnyMutation()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
        await File.WriteAllTextAsync(path, "");
        try
        {
            var calls = 0;
            var service = new BootloaderService((exe, args, output, token) =>
            {
                calls++;
                Assert.Equal(new[] { "devices" }, args);
                return Task.FromResult(new AdbCommandResult(0, "OTHER fastboot\n", ""));
            });
            var result = await service.RunAsync("TARGET", "mtk-unlock", path, null);
            Assert.False(result.Succeeded);
            Assert.Equal(1, calls);
        }
        finally { File.Delete(path); }
    }
}
