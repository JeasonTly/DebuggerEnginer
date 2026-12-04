using TestEngineer.Core.Errors;
using TestEngineer.Core.Models;

namespace TestEngineer.Core.Tests;

public sealed class AdbErrorExplainerTests
{
    [Fact]
    public void Success_ReturnsNone()
    {
        var explanation = AdbErrorExplainer.Explain("Success", 0);

        Assert.Equal(AdbErrorKind.None, explanation.Kind);
        Assert.Equal(string.Empty, explanation.Summary);
        Assert.Equal(string.Empty, explanation.Hint);
        Assert.False(explanation.ShowRawByDefault);
    }

    [Fact]
    public void Timeout_ReturnsTimeout()
    {
        var explanation = AdbErrorExplainer.Explain(null, 0, timedOut: true);

        Assert.Equal(AdbErrorKind.Timeout, explanation.Kind);
        Assert.False(explanation.ShowRawByDefault);
    }

    [Fact]
    public void Cancelled_ReturnsCancelled()
    {
        var explanation = AdbErrorExplainer.Explain("", -1, cancelled: true);

        Assert.Equal(AdbErrorKind.Cancelled, explanation.Kind);
        Assert.False(explanation.ShowRawByDefault);
    }

    [Theory]
    [InlineData("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: Package com.x signatures do not match]", AdbErrorKind.InstallIncompatibleSignature)]
    [InlineData("Failure [INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES]", AdbErrorKind.InstallIncompatibleSignature)]
    [InlineData("Failure [INSTALL_FAILED_INSUFFICIENT_STORAGE]", AdbErrorKind.InstallInsufficientStorage)]
    [InlineData("Failure [INSTALL_FAILED_VERSION_DOWNGRADE]", AdbErrorKind.InstallVersionDowngrade)]
    [InlineData("Failure [INSTALL_PARSE_FAILED_NOT_APK: Failed to parse /data/local/tmp/x.apk]", AdbErrorKind.InstallInvalidApk)]
    [InlineData("Failure [INSTALL_FAILED_INVALID_APK: bad]", AdbErrorKind.InstallInvalidApk)]
    public void InstallFailures_AreClassified(string output, AdbErrorKind expected)
    {
        var explanation = AdbErrorExplainer.Explain(output, 1);

        Assert.Equal(expected, explanation.Kind);
        Assert.False(explanation.ShowRawByDefault);
    }

    [Theory]
    [InlineData("error: no devices/emulators found", AdbErrorKind.NoDevice)]
    [InlineData("error: device 'abc123' not found", AdbErrorKind.NoDevice)]
    [InlineData("error: device unauthorized.", AdbErrorKind.Unauthorized)]
    [InlineData("error: device offline", AdbErrorKind.Offline)]
    [InlineData("rm: /system/x: Read-only file system", AdbErrorKind.ReadOnlyFileSystem)]
    [InlineData("mkdir: '/data/x': Permission denied", AdbErrorKind.PermissionDenied)]
    [InlineData("adb: not found", AdbErrorKind.AdbNotFound)]
    public void CommonFailures_AreClassified(string output, AdbErrorKind expected)
    {
        var explanation = AdbErrorExplainer.Explain(output, 1);

        Assert.Equal(expected, explanation.Kind);
        Assert.False(explanation.ShowRawByDefault);
    }

    [Fact]
    public void UnknownFailure_ShowsRawByDefault()
    {
        var explanation = AdbErrorExplainer.Explain("something strange happened", 7);

        Assert.Equal(AdbErrorKind.Unknown, explanation.Kind);
        Assert.True(explanation.ShowRawByDefault);
    }

    [Fact]
    public void Matching_IsCaseInsensitive()
    {
        Assert.Equal(AdbErrorKind.Offline, AdbErrorExplainer.Explain("ERROR: DEVICE OFFLINE", 1).Kind);
        Assert.Equal(AdbErrorKind.InstallInsufficientStorage, AdbErrorExplainer.Explain("failure [install_failed_insufficient_storage]", 1).Kind);
    }

    [Fact]
    public void FailureMarkerWithZeroExitCode_IsNotSuccess()
    {
        var explanation = AdbErrorExplainer.Explain("Failure [INSTALL_FAILED_INSUFFICIENT_STORAGE]", 0);

        Assert.Equal(AdbErrorKind.InstallInsufficientStorage, explanation.Kind);
    }

    [Fact]
    public void ResultOverload_UsesCombinedOutput()
    {
        var explanation = AdbErrorExplainer.Explain(new AdbCommandResult(1, string.Empty, "error: device offline"));

        Assert.Equal(AdbErrorKind.Offline, explanation.Kind);
    }

    [Fact]
    public void ResultOverload_SuccessAndFlags()
    {
        Assert.Equal(AdbErrorKind.None, AdbErrorExplainer.Explain(new AdbCommandResult(0, "ok", string.Empty)).Kind);
        Assert.Equal(AdbErrorKind.Timeout, AdbErrorExplainer.Explain(new AdbCommandResult(-1, string.Empty, string.Empty, TimedOut: true)).Kind);
        Assert.Equal(AdbErrorKind.Cancelled, AdbErrorExplainer.Explain(new AdbCommandResult(-1, string.Empty, string.Empty, Cancelled: true)).Kind);
    }
}
