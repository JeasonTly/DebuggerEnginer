namespace TestEngineer.Adb.Tests;

public sealed class BootloaderSerialTests
{
    [Fact]
    public async Task AdbQuestionMark_UsesBootSerialWithoutRebooting()
    {
        var runner = new FakeAdbRunner().When(args => args.SequenceEqual(new[] { "shell", "getprop", "ro.boot.serialno" }),
            _ => new(0, "94969721950349\n", ""));
        var service = new DebugCommandService(runner);
        Assert.Equal("94969721950349", await service.ResolveFastbootSerialAsync("?"));
        var call = Assert.Single(runner.Calls);
        Assert.Equal("?", call.Serial);
    }

    [Fact]
    public async Task MissingBootSerial_UsesSystemSerial()
    {
        var runner = new FakeAdbRunner().When(args => args.SequenceEqual(new[] { "shell", "getprop", "ro.serialno" }),
            _ => new(0, "REAL-SERIAL\n", ""));
        Assert.Equal("REAL-SERIAL", await new DebugCommandService(runner).ResolveFastbootSerialAsync("?"));
        Assert.All(runner.Calls, call => Assert.Equal("shell", call.Args[0]));
    }

    [Theory]
    [InlineData("?")]
    [InlineData("unknown")]
    public async Task UnresolvedPlaceholder_StopsBeforeReboot(string serial)
    {
        var runner = new FakeAdbRunner();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DebugCommandService(runner).ResolveFastbootSerialAsync(serial));
        Assert.All(runner.Calls, call => Assert.Equal("shell", call.Args[0]));
    }
}
