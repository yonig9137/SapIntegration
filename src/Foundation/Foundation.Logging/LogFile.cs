using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Foundation.Data;
using Foundation.Mail;

namespace Foundation.Logging
{
    /// <summary>Optional services for a <see cref="LogFile"/>.</summary>
    public sealed class LogFileServices
    {
        /// <summary>Needed only when <see cref="LogSettings.Table"/> is set. The application's single connection.</summary>
        public Db? Db { get; set; }

        /// <summary>Needed only for summary and critical mails.</summary>
        public IMailSender? Mail { get; set; }

        /// <summary>Clock, replaceable in tests.</summary>
        public Func<DateTime> Now { get; set; } = () => DateTime.Now;
    }

    /// <summary>
    /// The log. Calls return immediately: lines go to a background writer that writes them in batches to the file,
    /// table and console. Thread-safe; one instance can be shared by the whole process, and several instances may
    /// write to the same file.
    /// <para>Errors get a short code (#K7Q2MX#) on the main line; the error file has the same code with the full
    /// exception. Errors are collected and mailed in one summary mail (<see cref="Summary(string)"/> or on dispose),
    /// critical errors are mailed immediately with throttling.</para>
    /// </summary>
    public sealed class LogFile : IDisposable
    {
        private static readonly Regex Placeholder = new Regex(@"\{(\w+)\}", RegexOptions.Compiled);

        private readonly LogSettings _settings;
        private readonly LogFileServices _services;
        private readonly List<ILogSink> _sinks = new List<ILogSink>();
        private readonly FileSink? _fileSink;
        private readonly Channel<object> _channel = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task _writerTask;
        private readonly object _mailGate = new object();
        private readonly List<LogEntry> _pendingErrors = new List<LogEntry>();
        private readonly List<Task> _mailTasks = new List<Task>();
        private int _errorCount;
        private DateTime _lastCriticalMail = DateTime.MinValue;
        private int _disposed;

        public LogFile(LogSettings settings, LogFileServices? services = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _services = services ?? new LogFileServices();

            if (settings.WriteToFile)
            {
                _fileSink = new FileSink(settings);
                _sinks.Add(_fileSink);
            }
            if (settings.WriteToConsole) _sinks.Add(new ConsoleSink());
            if (!string.IsNullOrWhiteSpace(settings.Table))
            {
                if (_services.Db == null) ReportProblem($"Log table '{settings.Table}' is set but no database was given; table logging is off.");
                else _sinks.Add(new DbSink(_services.Db, settings.Table!, settings.ExtraColumns, ReportProblem));
            }

            _writerTask = Task.Run(WriterLoopAsync);
        }

        public string Name => _settings.Name;

        /// <summary>Errors since the last summary.</summary>
        public int ErrorCount => Volatile.Read(ref _errorCount);

        /// <summary>Path of today's main log file, or null when file logging is off.</summary>
        public string? CurrentFilePath => _fileSink?.MainFilePath(_services.Now());

        /// <summary>Path of today's error file, or null when file logging is off.</summary>
        public string? CurrentErrorFilePath => _fileSink?.ErrorFilePath(_services.Now());

        // ------------------------------------------------------------------ writing

        public void Start(string message) => Write(LogKind.Start, null, message);

        public void Header(string message) => Write(LogKind.Header, null, message);

        public void Header(string operation, string message) => Write(LogKind.Header, operation, message);

        public void Line(string message) => Write(LogKind.Line, null, message);

        public void Line(string operation, string message) => Write(LogKind.Line, operation, message);

        public void Warning(string message) => Write(LogKind.Warning, null, message);

        public void Warning(string operation, string message) => Write(LogKind.Warning, operation, message);

        /// <summary>Writes an error and returns its code.</summary>
        /// <param name="excludeFromMail">True when this error is reported elsewhere and must not appear in the summary mail.</param>
        public string Error(string message, Exception? exception = null, bool excludeFromMail = false) =>
            Write(LogKind.Error, null, message, exception, excludeFromMail)!;

        /// <inheritdoc cref="Error(string, Exception?, bool)"/>
        public string Error(string operation, string message, Exception? exception = null, bool excludeFromMail = false) =>
            Write(LogKind.Error, operation, message, exception, excludeFromMail)!;

        /// <summary>An error that is also mailed right away (at most once every <see cref="LogSettings.CriticalThrottleMinutes"/>).</summary>
        public string Critical(string operation, string message, Exception? exception = null)
        {
            var code = Write(LogKind.Critical, operation, message, exception, false)!;
            SendCriticalMail(operation, message, code);
            return code;
        }

        /// <summary>Writes the summary line and sends the summary mail according to <see cref="LogSettings.SendSummary"/>.</summary>
        public void Summary(string message)
        {
            Write(LogKind.Summary, null, message);
            SendSummaryMail(message);
        }

        /// <inheritdoc cref="Summary(string)"/>
        public void Summary(string operation, string message)
        {
            Write(LogKind.Summary, operation, message);
            SendSummaryMail(operation + " => " + message);
        }

        /// <summary>Adds context values to every line written in the current flow until disposed (same as <see cref="LogContext.Push(string, object?)"/>).</summary>
        public IDisposable BeginScope(string key, object? value) => LogContext.Push(key, value);

        /// <summary>Waits until everything written so far is in the sinks and pending mails are sent.</summary>
        public async Task FlushAsync()
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_channel.Writer.TryWrite(done)) await done.Task.ConfigureAwait(false);

            Task[] mails;
            lock (_mailGate) mails = _mailTasks.ToArray();
            await Task.WhenAll(mails).ConfigureAwait(false);
        }

        /// <summary>Sends a pending summary mail (if errors were not yet reported), flushes and stops the writer.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            bool pending;
            lock (_mailGate) pending = _pendingErrors.Count > 0;
            if (pending) SendSummaryMail("Run ended without a summary.");

            try { FlushAsync().GetAwaiter().GetResult(); } catch { /* never throw from dispose */ }
            _channel.Writer.TryComplete();
            try { _writerTask.GetAwaiter().GetResult(); } catch { }
        }

        internal bool IsWritten(LogKind kind)
        {
            switch (_settings.Level)
            {
                case LogLevelSetting.All: return true;
                case LogLevelSetting.WarningsAndErrors: return kind != LogKind.Header && kind != LogKind.Line;
                case LogLevelSetting.ErrorsOnly: return kind == LogKind.Start || kind == LogKind.Summary || kind == LogKind.Error || kind == LogKind.Critical;
                default: return false;
            }
        }

        private string? Write(LogKind kind, string? operation, string message, Exception? exception = null, bool excludeFromMail = false)
        {
            var isError = kind == LogKind.Error || kind == LogKind.Critical;
            var code = isError ? ErrorCodes.New() : null;
            var entry = new LogEntry(_services.Now(), _settings.Name, kind, operation, message ?? string.Empty, code,
                exception?.ToString(), LogContext.Snapshot, excludeFromMail);

            if (isError)
            {
                Interlocked.Increment(ref _errorCount);
                if (!excludeFromMail)
                    lock (_mailGate) _pendingErrors.Add(entry);
            }

            if (IsWritten(kind) && Volatile.Read(ref _disposed) == 0)
                _channel.Writer.TryWrite(entry);
            return code;
        }

        // ------------------------------------------------------------------ background writer

        private async Task WriterLoopAsync()
        {
            var batch = new List<LogEntry>(256);
            var waiters = new List<TaskCompletionSource<bool>>();
            var reader = _channel.Reader;

            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (batch.Count < 500 && reader.TryRead(out var item))
                {
                    if (item is LogEntry entry) batch.Add(entry);
                    else if (item is TaskCompletionSource<bool> waiter) waiters.Add(waiter);
                }

                if (batch.Count > 0)
                {
                    foreach (var sink in _sinks)
                    {
                        try
                        {
                            await sink.WriteAsync(batch, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            // A broken sink must not stop the others or the run.
                            if (!(sink is FileSink)) ReportProblem($"Log sink '{sink.Name}' failed: {ex.Message}");
                        }
                    }
                    batch.Clear();
                }

                foreach (var waiter in waiters) waiter.TrySetResult(true);
                waiters.Clear();
            }
        }

        /// <summary>Problems of the log itself (table missing, mail failed) go to the file and console, never to mail.</summary>
        private void ReportProblem(string message)
        {
            var entry = new LogEntry(_services.Now(), _settings.Name, LogKind.Warning, "Log", message, null, null, LogContext.Snapshot, true);
            var targets = _sinks.Where(s => s is FileSink || s is ConsoleSink).ToList();
            if (targets.Count == 0) return;
            foreach (var sink in targets)
            {
                try { sink.WriteAsync(new[] { entry }, CancellationToken.None).GetAwaiter().GetResult(); } catch { }
            }
        }

        // ------------------------------------------------------------------ mail

        private void SendSummaryMail(string summary)
        {
            List<LogEntry> errors;
            lock (_mailGate)
            {
                errors = _pendingErrors.ToList();
                _pendingErrors.Clear();
            }
            Interlocked.Exchange(ref _errorCount, 0);

            var send = _settings.SendSummary == SummaryMailMode.Always
                       || (_settings.SendSummary == SummaryMailMode.OnErrorOnly && errors.Count > 0);
            if (!send) return;

            var to = errors.Count > 0 ? (_settings.ErrorMailTo ?? _settings.MailTo) : _settings.MailTo;
            if (string.IsNullOrWhiteSpace(to) || _services.Mail == null) return;

            var body = new StringBuilder();
            body.AppendLine(summary).AppendLine();
            if (errors.Count == 0)
            {
                body.AppendLine("No errors.");
            }
            else
            {
                body.AppendLine($"Errors ({errors.Count}):");
                foreach (var e in errors)
                    body.AppendLine($"{e.Timestamp:dd-MM-yyyy HH:mm:ss}  #{e.ErrorCode}#  {(string.IsNullOrEmpty(e.Operation) ? string.Empty : e.Operation + " => ")}{e.Message}");
                body.AppendLine().AppendLine("Full details by code in: " + (CurrentErrorFilePath ?? "(file logging is off)"));
            }

            QueueMail(to!, BuildSubject(errors.Count), body.ToString());
        }

        private void SendCriticalMail(string operation, string message, string code)
        {
            var to = _settings.ErrorMailTo ?? _settings.MailTo;
            if (string.IsNullOrWhiteSpace(to) || _services.Mail == null) return;

            lock (_mailGate)
            {
                var now = _services.Now();
                if (now - _lastCriticalMail < TimeSpan.FromMinutes(Math.Max(0, _settings.CriticalThrottleMinutes))) return;
                _lastCriticalMail = now;
            }

            QueueMail(to!, BuildSubject(1, critical: true), $"{operation} => {message}{Environment.NewLine}#{code}#{Environment.NewLine}Details in: {CurrentErrorFilePath}");
        }

        private void QueueMail(string to, string subject, string body)
        {
            var mail = _services.Mail!;
            var task = Task.Run(async () =>
            {
                try
                {
                    await mail.SendAsync(new MailMessageData { To = to, Subject = subject, Body = body }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    ReportProblem($"Sending log mail to {to} failed: {ex.Message}");
                }
            });
            lock (_mailGate)
            {
                _mailTasks.RemoveAll(t => t.IsCompleted);
                _mailTasks.Add(task);
            }
        }

        internal string BuildSubject(int errorCount, bool critical = false)
        {
            var status = critical ? "CRITICAL" : errorCount == 0 ? "OK" : errorCount == 1 ? "1 error" : $"{errorCount} errors";
            var context = LogContext.Snapshot;
            return Placeholder.Replace(_settings.MailSubject, m =>
            {
                var key = m.Groups[1].Value;
                switch (key)
                {
                    case "LogName": return _settings.Name;
                    case "Status": return status;
                    case "ErrorCount": return errorCount.ToString(CultureInfo.InvariantCulture);
                    case "Machine": return Environment.MachineName;
                    case "Date": return _services.Now().ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
                    default: return context.TryGetValue(key, out var value) ? value : string.Empty;
                }
            });
        }
    }
}
