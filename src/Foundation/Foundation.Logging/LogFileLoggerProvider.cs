using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Foundation.Logging
{
    /// <summary>
    /// Adapter so that code using the standard .NET <see cref="ILogger"/> (ASP.NET Core API, hosting, libraries)
    /// writes to the same <see cref="LogFile"/>. Register with <c>builder.Logging.AddProvider(new LogFileLoggerProvider(log))</c>.
    /// </summary>
    public sealed class LogFileLoggerProvider : ILoggerProvider
    {
        private readonly LogFile _log;
        private readonly LogLevel _minimumLevel;

        /// <param name="minimumLevel">Messages below this level are ignored (default Information).</param>
        public LogFileLoggerProvider(LogFile log, LogLevel minimumLevel = LogLevel.Information)
        {
            _log = log ?? throw new ArgumentNullException(nameof(log));
            _minimumLevel = minimumLevel;
        }

        public ILogger CreateLogger(string categoryName) => new Adapter(_log, ShortName(categoryName), _minimumLevel);

        public void Dispose()
        {
            // The LogFile is owned by the application, not by the provider.
        }

        private static string ShortName(string category)
        {
            var dot = category.LastIndexOf('.');
            return dot >= 0 && dot < category.Length - 1 ? category.Substring(dot + 1) : category;
        }

        private sealed class Adapter : ILogger
        {
            private readonly LogFile _log;
            private readonly string _category;
            private readonly LogLevel _minimumLevel;

            public Adapter(LogFile log, string category, LogLevel minimumLevel)
            {
                _log = log;
                _category = category;
                _minimumLevel = minimumLevel;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                    return LogContext.Push(pairs.Where(p => p.Key != "{OriginalFormat}"));
                return LogContext.Push("Scope", state?.ToString());
            }

            public bool IsEnabled(LogLevel logLevel) =>
                logLevel != LogLevel.None && logLevel >= _minimumLevel && _log.IsWritten(Map(logLevel));

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.None || logLevel < _minimumLevel) return;
                var message = formatter(state, exception);
                switch (Map(logLevel))
                {
                    case LogKind.Warning:
                        _log.Warning(_category, message);
                        break;
                    case LogKind.Error:
                        _log.Error(_category, message, exception);
                        break;
                    case LogKind.Critical:
                        _log.Critical(_category, message, exception);
                        break;
                    default:
                        _log.Line(_category, message);
                        break;
                }
            }

            private static LogKind Map(LogLevel level)
            {
                switch (level)
                {
                    case LogLevel.Warning: return LogKind.Warning;
                    case LogLevel.Error: return LogKind.Error;
                    case LogLevel.Critical: return LogKind.Critical;
                    default: return LogKind.Line;
                }
            }
        }
    }
}
