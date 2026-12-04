using System.IO;
using System.Windows;

namespace TestEngineer.Desktop.Services;

/// <summary>截屏/录屏/导出完成后的反馈：成功走提示条（可打开所在位置），没生成文件时走错误窗。</summary>
internal static class SavedFileNotice
{
    public static void Show(string kind, string path, bool failed = false, string? detail = null)
    {
        var exists = !failed && File.Exists(path) && new FileInfo(path).Length > 0;
        if (!exists)
        {
            var reason = string.IsNullOrWhiteSpace(detail) ? Loc.T("没有生成可播放的文件。") : detail;
            ErrorDialog.Show(Loc.F($"{kind}失败"), reason + Environment.NewLine + path);
            return;
        }

        var message = Loc.F($"{kind}已保存：{Path.GetFileName(path)}");
        if (Notifier.Current is { } notifier)
        {
            notifier.Success(message, Loc.T("打开所在位置"), () => ShellReveal.Reveal(path));
            return;
        }

        ModalSession.Alert(message + Environment.NewLine + path, kind, MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
