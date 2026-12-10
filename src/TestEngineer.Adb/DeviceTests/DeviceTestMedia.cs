using TestEngineer.Core.Abstractions;
using TestEngineer.Core.DeviceTests;
using TestEngineer.Core.Localization;

namespace TestEngineer.Adb.DeviceTests;

/// <summary>导出时拉回的手机端照片和录像。</summary>
public sealed record DeviceTestMediaResult(int Photos, int Videos, long Bytes, string? Error);

/// <summary>
/// 把测试应用目录下的 photos/ 和 rec/ 拉到电脑上。
/// 先拉到纯 ASCII 暂存目录再移动，目标路径可以含中文。
/// </summary>
public static class DeviceTestMedia
{
    private static readonly string[] Folders = ["photos", "rec"];

    public static async Task<DeviceTestMediaResult> PullAsync(
        IAdbProcessRunner runner,
        string serial,
        string runId,
        string destination,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runner);
        if (!DeviceTestKinds.IsValidRunId(runId))
        {
            return new DeviceTestMediaResult(0, 0, 0, Loc.T("测试编号无效。"));
        }

        string? error = null;
        foreach (var folder in Folders)
        {
            var stage = DeviceTestTransfer.CreateStage();
            try
            {
                var remote = DeviceTestPaths.AgentRunsRoot + "/" + runId + "/" + folder;
                var result = await runner.RunAsync(
                    ["pull", remote, stage],
                    serial,
                    TimeSpan.FromMinutes(30),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                var pulled = Path.Combine(stage, folder);
                if (!result.Succeeded || !Directory.Exists(pulled))
                {
                    // 没选拍照或录像时手机上就没有这个目录，不算错误。
                    if (!result.Succeeded && !IsMissing(result.StandardError + result.StandardOutput))
                    {
                        error ??= result.FailureMessage;
                    }

                    continue;
                }

                var target = Path.Combine(destination, folder);
                Directory.CreateDirectory(target);
                foreach (var file in Directory.EnumerateFiles(pulled))
                {
                    File.Move(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
                }
            }
            finally
            {
                DeviceTestTransfer.TryDelete(stage);
            }
        }

        var photos = Count(Path.Combine(destination, "photos"), "*.jpg");
        var videos = Count(Path.Combine(destination, "rec"), "*.mp4");
        var bytes = Folders
            .Select(folder => Path.Combine(destination, folder))
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir))
            .Sum(file => new FileInfo(file).Length);
        return new DeviceTestMediaResult(photos, videos, bytes, error);
    }

    private static bool IsMissing(string? text) =>
        text is not null && text.Contains("does not exist", StringComparison.OrdinalIgnoreCase);

    private static int Count(string dir, string pattern) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern).Count() : 0;
}
