namespace TestEngineer.Adb.DeviceTests;

public class DeviceTestTiming
{
    public static DeviceTestTiming System { get; } = new();

    public virtual DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public virtual Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        Task.Delay(delay, cancellationToken);
}
