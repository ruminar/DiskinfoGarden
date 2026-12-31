using System.Windows;
using System.Windows.Threading;
using DiskinfoGarden.App.Services;
using DiskinfoGarden.App.ViewModels;
using DiskinfoGarden.App.Views;
using DiskinfoGarden.Core.Settings;
using Microsoft.Extensions.Logging;

namespace DiskinfoGarden.App;

public partial class App : Application
{
    private ILoggerFactory? _loggerFactory;
    private ILogger<App>? _logger;
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var settingsStore = new SettingsStore();
        _loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(new RollingFileLoggerProvider(settingsStore.LogsDirectoryPath, retainedDays: 7));
        });
        _logger = _loggerFactory.CreateLogger<App>();

        RegisterGlobalExceptionHandlers();

        _logger.LogInformation("Starting DiskinfoGarden v0.1.0");

        var dialogService = new DialogService();
        var clipboardService = new ClipboardService();
        _mainViewModel = new MainViewModel(settingsStore, dialogService, clipboardService, _loggerFactory);

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainViewModel?.SaveSettings();
        _logger?.LogInformation("Exiting DiskinfoGarden");
        _loggerFactory?.Dispose();
        base.OnExit(e);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogCritical(e.Exception, "Unhandled UI exception");
        MessageBox.Show(
            $"予期しないエラーが発生しました。詳細はログファイルを確認してください。\n\n{e.Exception.Message}",
            "DiskinfoGarden エラー",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _logger?.LogCritical(ex, "Unhandled AppDomain exception (IsTerminating={IsTerminating})", e.IsTerminating);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unobserved background task exception");
        e.SetObserved();
    }
}
