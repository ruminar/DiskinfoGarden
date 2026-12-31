using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

namespace DiskinfoGarden.App.Services;

public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    private readonly string _logsDirectory;
    private readonly int _retainedDays;
    private readonly object _writeLock = new();

    public RollingFileLoggerProvider(string logsDirectory, int retainedDays = 7)
    {
        _logsDirectory = logsDirectory;
        _retainedDays = Math.Max(1, retainedDays);

        try
        {
            Directory.CreateDirectory(_logsDirectory);
            CleanupOldLogs();
        }
        catch
        {
            // Logging setup must never crash the app.
        }
    }

    public ILogger CreateLogger(string categoryName) => new RollingFileLogger(this, categoryName);

    internal void WriteEntry(LogLevel level, string category, string message, Exception? exception)
    {
        var filePath = Path.Combine(_logsDirectory, $"app-{DateTime.Now:yyyyMMdd}.log");
        var sb = new StringBuilder(256);
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        sb.Append(" [").Append(level).Append("] ");
        sb.Append(category).Append(": ").AppendLine(message);
        if (exception is not null)
        {
            sb.AppendLine(exception.ToString());
        }

        lock (_writeLock)
        {
            try
            {
                Directory.CreateDirectory(_logsDirectory);
                File.AppendAllText(filePath, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // Ignore logging IO failures.
            }
        }
    }

    private void CleanupOldLogs()
    {
        try
        {
            var cutoff = DateTime.Now.Date.AddDays(-_retainedDays);
            foreach (var file in Directory.EnumerateFiles(_logsDirectory, "app-*.log"))
            {
                var info = new FileInfo(file);
                if (info.LastWriteTime.Date < cutoff)
                {
                    info.Delete();
                }
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    public void Dispose()
    {
    }

    private sealed class RollingFileLogger : ILogger
    {
        private readonly RollingFileLoggerProvider _provider;
        private readonly string _category;

        public RollingFileLogger(RollingFileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            _provider.WriteEntry(logLevel, _category, formatter(state, exception), exception);
        }
    }
}
