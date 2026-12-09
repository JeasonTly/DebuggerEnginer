using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TestEngineer.Adb;
using TestEngineer.Core.Abstractions;
using TestEngineer.Core.Settings;
using TestEngineer.Desktop.Services;
using TestEngineer.Desktop.ViewModels;
using TestEngineer.Infrastructure.Gnss;
using TestEngineer.Infrastructure.History;
using TestEngineer.Infrastructure.Paths;
using TestEngineer.Infrastructure.Settings;
using TestEngineer.Infrastructure.Tools;
using TestEngineer.Mirror;

namespace TestEngineer.Desktop;

public partial class App : Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var paths = AppPaths.Resolve();
        try
        {
            paths.EnsureDirectories();
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(ex.Message, "TestEngineer", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _host = BuildHost(paths);
        await _host.StartAsync();

        DispatcherUnhandledException += (_, args) =>
        {
            _host.Services.GetRequiredService<ILogger<App>>().LogError(args.Exception, Loc.T("未处理的 UI 线程异常"));
            args.Handled = true;
            if (IsAutomationElementGap(args.Exception))
            {
                return;
            }

            MessageBox.Show(args.Exception.Message, "TestEngineer", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        var appSettings = _host.Services.GetRequiredService<IAppSettings>();
        LocalizationService.Apply(appSettings.Current.Language);
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage(Loc.Language)));
        _host.Services.GetRequiredService<IThemeService>().Apply(ResolveTheme(appSettings.Current.Theme));

        // 静态弹窗入口（确认窗、错误窗、保存提示）需要设备上下文与提示条，先于主窗口准备好。
        var devices = _host.Services.GetRequiredService<IDeviceContext>();
        var identities = _host.Services.GetRequiredService<DeviceIdentityService>();
        DangerConfirm.Initialize(devices, identities);
        ErrorDialog.Initialize(devices, identities);
        _ = _host.Services.GetRequiredService<Notifier>();

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        // 设备枚举会拉起 adb，不能挡在窗口出现之前。
        _ = StartDevicesAsync();
    }

    private async Task StartDevicesAsync()
    {
        try
        {
            await _host!.Services.GetRequiredService<IDeviceContext>().StartAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _host!.Services.GetRequiredService<ILogger<App>>().LogWarning(ex, Loc.T("启动时枚举设备失败"));
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            try
            {
                _host.Services.GetRequiredService<IAppSettings>().Save();
            }
            catch (Exception ex)
            {
                _host.Services.GetRequiredService<ILogger<App>>().LogError(ex, Loc.T("退出时保存设置失败"));
            }

            try
            {
                // 关窗口时已经优雅停过。这里再扫一遍，避免异步退出没跑完就留下 scrcpy。
                _host.Services.GetService<IScreenRecorder>()?.ForceStop();
                _host.Services.GetService<IMirrorSession>()?.ForceStop();
            }
            catch (Exception ex)
            {
                _host.Services.GetRequiredService<ILogger<App>>().LogWarning(ex, Loc.T("退出时结束投屏失败"));
            }

            try
            {
                _host.StopAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _host.Services.GetRequiredService<ILogger<App>>().LogWarning(ex, Loc.T("退出时停止主机失败"));
            }

            _host.Dispose();
        }

        base.OnExit(e);
    }

    /// <summary>
    /// 辅助功能遍历碰到已卸下的元素时，WPF 会在 UI 线程抛出 Parameter 'el'。
    /// 这不是指令失败，弹模态框会把整个窗口卡住。
    /// </summary>
    private static bool IsAutomationElementGap(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is not ArgumentNullException { ParamName: "el" })
            {
                continue;
            }

            var site = current.TargetSite?.DeclaringType?.FullName ?? string.Empty;
            var stack = current.StackTrace ?? string.Empty;
            if (site.Contains("ElementUtil", StringComparison.Ordinal)
                || stack.Contains("ElementUtil", StringComparison.Ordinal)
                || stack.Contains("Automation", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static AppThemeMode ResolveTheme(AppThemeMode mode)
    {
        if (mode != AppThemeMode.System)
        {
            return mode;
        }

        try
        {
            // Prefer dark when system apps use dark (Windows personalization).
            var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme");
            return value is int i && i == 0 ? AppThemeMode.Dark : AppThemeMode.Light;
        }
        catch
        {
            return AppThemeMode.Dark;
        }
    }

    private static IHost BuildHost(AppPaths paths)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddDebug();

        var services = builder.Services;
        services.AddSingleton(paths);
        services.AddSingleton<ISettingsStore>(sp =>
            new JsonSettingsStore(paths.SettingsFilePath, sp.GetRequiredService<ILogger<JsonSettingsStore>>()));
        services.AddSingleton<IAppSettings, AppSettingsService>();
        services.AddSingleton(sp => sp.GetRequiredService<IAppSettings>().Current);

        services.AddSingleton<IToolLocator>(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            return new ToolLocator(
                startDirectories: [paths.ProgramDirectory, AppContext.BaseDirectory],
                overrides: () => settings.ToolPaths);
        });

        services.AddSingleton<IAdbProcessRunner, AdbProcessRunner>();
        services.AddSingleton<IDeviceTracker, DeviceTracker>();
        services.AddSingleton<IDeviceContext, DeviceContext>();
        services.AddSingleton<IDeviceInfoService, DeviceInfoService>();
        services.AddSingleton<IAppManagerService, AppManagerService>();
        services.AddSingleton<IFileManagerService, FileManagerService>();
        services.AddSingleton<IDebugCommandService, DebugCommandService>();
        services.AddSingleton<IPerformanceAnalysisService, PerformanceAnalysisService>();
        services.AddSingleton<IMonkeyPerfMonitor, MonkeyPerfMonitor>();
        services.AddSingleton<IConsoleHistory>(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            return new ConsoleHistoryStore(paths.ConsoleHistoryFilePath, () => settings.ConsoleHistoryLimit);
        });
        services.AddSingleton<IConsoleService>(sp =>
            new ConsoleService(
                sp.GetRequiredService<IAdbProcessRunner>(),
                sp.GetRequiredService<IConsoleHistory>()));
        services.AddSingleton<IDriverAnalysisService, DriverAnalysisService>();
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var driverHistory = new ConsoleHistoryStore(paths.DriverShellHistoryFilePath, () => settings.ConsoleHistoryLimit);
            return new DriverShellDrawerViewModel(
                sp.GetRequiredService<IDeviceContext>(),
                sp.GetRequiredService<IDriverAnalysisService>(),
                sp.GetRequiredService<IConsoleService>(),
                driverHistory,
                sp.GetRequiredService<DeviceIdentityService>());
        });
        services.AddSingleton<IMirrorSession, ScrcpyMirrorSession>();
        services.AddSingleton<IScreenRecorder, ScrcpyScreenRecorder>();

        services.AddSingleton<INmeaLogAnalyzer, NmeaLogAnalyzer>();
        services.AddSingleton<IKmlTrackWriter, KmlTrackWriter>();

        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<DeviceIdentityService>();
        services.AddSingleton<Notifier>();
        services.AddSingleton<INotifier>(sp => sp.GetRequiredService<Notifier>());
        services.AddSingleton<TaskCenter>();
        services.AddSingleton<EvidenceService>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<DevicePageViewModel>();
        services.AddSingleton<AppsPageViewModel>();
        services.AddSingleton<FilesPageViewModel>();
        services.AddSingleton<DebugPageViewModel>();
        services.AddSingleton<ConsolePageViewModel>();
        services.AddSingleton<CastPageViewModel>();
        services.AddSingleton<DeveloperPageViewModel>();
        services.AddSingleton<DriverPageViewModel>();
        services.AddSingleton<NmeaPageViewModel>();
        services.AddSingleton<AboutPageViewModel>();
        services.AddSingleton<TestEngineer.Adb.DeviceTests.DeviceTestDeployer>();
        services.AddSingleton<TestEngineer.Core.Abstractions.IDeviceTestDeployer>(sp => sp.GetRequiredService<TestEngineer.Adb.DeviceTests.DeviceTestDeployer>());
        services.AddSingleton<TestEngineer.Adb.DeviceTests.DeviceTestSync>();
        services.AddSingleton<TestEngineer.Core.Abstractions.IDeviceTestSync>(sp => sp.GetRequiredService<TestEngineer.Adb.DeviceTests.DeviceTestSync>());
        services.AddSingleton<TestEngineer.Core.Abstractions.IDeviceTestStore, DeviceTestStore>();
        services.AddSingleton<TestEngineer.Core.Abstractions.IDeviceTestAnalyzer, TestEngineer.Adb.DeviceTests.Analyzers.SampleOnlyAnalyzer>();
        services.AddSingleton<DeviceTestCenter>();
        services.AddSingleton<DeviceTestPageViewModel>();
        services.AddSingleton<MainWindow>();

        return builder.Build();
    }
}
