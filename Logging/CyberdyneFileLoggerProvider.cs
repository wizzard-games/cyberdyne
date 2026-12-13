using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Cyberdyne.Logging;

public sealed class CyberdyneFileLoggerProvider : ILoggerProvider
{
    private readonly object _lock = new();
    private readonly string _logDirectory;
    private readonly TimeProvider _timeProvider;

    public CyberdyneFileLoggerProvider(string logDirectory, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(logDirectory))
        {
            throw new ArgumentException("Log directory is required.", nameof(logDirectory));
        }

        _logDirectory = Path.GetFullPath(logDirectory.Trim());
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new CyberdyneFileLogger(categoryName, this);
    }

    public void Dispose()
    {
    }

    private void Write(
        string categoryName,
        LogLevel logLevel,
        EventId eventId,
        string message,
        Exception? exception)
    {
        if (logLevel == LogLevel.None)
        {
            return;
        }

        Directory.CreateDirectory(_logDirectory);

        var now = _timeProvider.GetUtcNow();
        var file = Path.Combine(_logDirectory, $"cyberdyne-{now:yyyyMMdd}.log");
        var entry = new StringBuilder()
            .Append(now.ToString("O", CultureInfo.InvariantCulture))
            .Append(" [")
            .Append(logLevel)
            .Append("] ")
            .Append(categoryName);

        if (eventId.Id != 0 || !string.IsNullOrWhiteSpace(eventId.Name))
        {
            entry.Append(" (")
                .Append(eventId.Id);

            if (!string.IsNullOrWhiteSpace(eventId.Name))
            {
                entry.Append(": ")
                    .Append(eventId.Name);
            }

            entry.Append(')');
        }

        entry.Append(": ")
            .AppendLine(message);

        if (exception is not null)
        {
            entry.AppendLine(exception.ToString());
        }

        lock (_lock)
        {
            File.AppendAllText(file, entry.ToString());
        }
    }

    private sealed class CyberdyneFileLogger(string categoryName, CyberdyneFileLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel != LogLevel.None;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            if (string.IsNullOrWhiteSpace(message) && exception is null)
            {
                return;
            }

            provider.Write(categoryName, logLevel, eventId, message, exception);
        }
    }
}
