using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Foundation.Data;

namespace Foundation.Logging
{
    /// <summary>A destination for log lines. Called from the single background writer, never concurrently.</summary>
    internal interface ILogSink
    {
        string Name { get; }

        Task WriteAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Writes <c>{Name}-yyyyMMdd.log</c> and <c>{Name}-Errors-yyyyMMdd.log</c>.
    /// Several log instances (or processes) may write to the same file: writes are per batch, appended with
    /// shared access and a per-path lock inside the process, and retried briefly if another process holds the file.
    /// </summary>
    internal sealed class FileSink : ILogSink
    {
        private static readonly ConcurrentDictionary<string, object> PathLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _folder;
        private readonly string _name;
        private readonly int _retentionDays;
        private readonly string _machine;
        private readonly string _user;
        private DateTime _lastCleanupDay = DateTime.MinValue;

        public FileSink(LogSettings settings)
        {
            _folder = Path.IsPathRooted(settings.Folder) ? settings.Folder : Path.Combine(AppContext.BaseDirectory, settings.Folder);
            _name = SafeFileName(settings.Name);
            _retentionDays = settings.RetentionDays;
            _machine = Environment.MachineName;
            _user = Environment.UserName;
            Directory.CreateDirectory(_folder);
        }

        public string Name => "file";

        public string MainFilePath(DateTime day) => Path.Combine(_folder, $"{_name}-{day:yyyyMMdd}.log");

        public string ErrorFilePath(DateTime day) => Path.Combine(_folder, $"{_name}-Errors-{day:yyyyMMdd}.log");

        public Task WriteAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken)
        {
            foreach (var day in batch.GroupBy(e => e.Timestamp.Date))
            {
                var main = new StringBuilder();
                var errors = new StringBuilder();
                foreach (var entry in day)
                {
                    main.Append(entry.FormatLine()).Append(Environment.NewLine);
                    if (entry.ErrorCode != null) AppendErrorBlock(errors, entry);
                }

                Append(MainFilePath(day.Key), main.ToString());
                if (errors.Length > 0) Append(ErrorFilePath(day.Key), errors.ToString());
                Cleanup(day.Key);
            }
            return Task.CompletedTask;
        }

        private void AppendErrorBlock(StringBuilder sb, LogEntry entry)
        {
            sb.Append('#').Append(entry.ErrorCode).Append("# ")
              .Append(entry.Timestamp.ToString("dd-MM-yyyy HH:mm:ss"))
              .Append("  Machine=").Append(_machine)
              .Append("  User=").Append(_user);
            foreach (var pair in entry.Context) sb.Append("  ").Append(pair.Key).Append('=').Append(pair.Value);
            sb.Append(Environment.NewLine);
            if (!string.IsNullOrEmpty(entry.Operation)) sb.Append(entry.Operation).Append(" => ");
            sb.Append(entry.Message).Append(Environment.NewLine);
            if (!string.IsNullOrEmpty(entry.Details)) sb.Append(entry.Details).Append(Environment.NewLine);
            sb.Append(new string('*', 100)).Append(Environment.NewLine);
        }

        private static void Append(string path, string text)
        {
            var gate = PathLocks.GetOrAdd(path, _ => new object());
            lock (gate)
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                        using (var writer = new StreamWriter(stream, Utf8NoBom))
                        {
                            writer.Write(text);
                        }
                        return;
                    }
                    catch (IOException) when (attempt < 5)
                    {
                        Thread.Sleep(50 * (attempt + 1)); // another process is writing right now
                    }
                }
            }
        }

        private void Cleanup(DateTime today)
        {
            if (_retentionDays <= 0 || _lastCleanupDay == today) return;
            _lastCleanupDay = today;
            var limit = DateTime.Now.AddDays(-_retentionDays);
            try
            {
                foreach (var file in Directory.EnumerateFiles(_folder, _name + "-*.log"))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < limit) File.Delete(file);
                    }
                    catch (IOException) { /* in use, try again tomorrow */ }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (DirectoryNotFoundException) { }
        }

        private static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
            return clean.Length == 0 ? "app" : clean;
        }
    }

    /// <summary>Coloured console output (for console runs of the worker or Runner).</summary>
    internal sealed class ConsoleSink : ILogSink
    {
        private static readonly object ConsoleLock = new object();

        public string Name => "console";

        public Task WriteAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken)
        {
            lock (ConsoleLock)
            {
                foreach (var entry in batch)
                {
                    var (fore, back) = Colors(entry.Kind);
                    try
                    {
                        Console.ForegroundColor = fore;
                        Console.BackgroundColor = back;
                        Console.WriteLine(entry.FormatLine());
                    }
                    finally
                    {
                        Console.ResetColor();
                    }
                }
            }
            return Task.CompletedTask;
        }

        private static (ConsoleColor, ConsoleColor) Colors(LogKind kind)
        {
            switch (kind)
            {
                case LogKind.Warning: return (ConsoleColor.Yellow, ConsoleColor.Black);
                case LogKind.Error:
                case LogKind.Critical: return (ConsoleColor.White, ConsoleColor.DarkRed);
                case LogKind.Summary: return (ConsoleColor.Green, ConsoleColor.Black);
                case LogKind.Start:
                case LogKind.Header: return (ConsoleColor.Cyan, ConsoleColor.Black);
                default: return (ConsoleColor.Gray, ConsoleColor.Black);
            }
        }
    }

    /// <summary>
    /// Writes to a table through the application's single <see cref="Db"/>. Before the first write it checks that the
    /// table and columns exist; if the table is missing the sink switches itself off. Names are validated identifiers
    /// and every value is a parameter.
    /// Fixed columns: LoggedAt, LogName, Kind, Operation, Message, ErrorCode, Details, Machine, UserName, Context.
    /// </summary>
    internal sealed class DbSink : ILogSink
    {
        internal static readonly string[] FixedColumns = { "LoggedAt", "LogName", "Kind", "Operation", "Message", "ErrorCode", "Details", "Machine", "UserName", "Context" };

        private readonly Db _db;
        private readonly string _table;
        private readonly Dictionary<string, string> _extraColumns;
        private readonly Action<string> _reportProblem;
        private readonly string _machine = Environment.MachineName;
        private readonly string _user = Environment.UserName;
        private string? _insertSql;
        private bool _disabled;
        private DateTime _lastFailureReport = DateTime.MinValue;

        public DbSink(Db db, string table, IDictionary<string, string> extraColumns, Action<string> reportProblem)
        {
            _db = db;
            _table = table;
            _extraColumns = new Dictionary<string, string>(extraColumns, StringComparer.OrdinalIgnoreCase);
            _reportProblem = reportProblem;
        }

        public string Name => "table";

        public async Task WriteAsync(IReadOnlyList<LogEntry> batch, CancellationToken cancellationToken)
        {
            if (_disabled) return;
            try
            {
                if (_insertSql == null && !await InitializeAsync(cancellationToken).ConfigureAwait(false)) return;

                var rows = batch.Select(ToParameters).ToList();
                await _db.ExecuteAsync(_insertSql!, rows, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // Never let the log table break the run; report at most every 10 minutes.
                if (DateTime.UtcNow - _lastFailureReport > TimeSpan.FromMinutes(10))
                {
                    _lastFailureReport = DateTime.UtcNow;
                    _reportProblem($"Writing to log table {_table} failed: {ex.Message}");
                }
            }
        }

        private async Task<bool> InitializeAsync(CancellationToken cancellationToken)
        {
            if (!SqlIdentifier.IsValid(_table))
            {
                Disable($"Log table name '{_table}' is not a valid identifier; table logging is off.");
                return false;
            }

            if (!await _db.TableExistsAsync(_table, cancellationToken).ConfigureAwait(false))
            {
                Disable($"Log table '{_table}' does not exist; table logging is off.");
                return false;
            }

            var missingFixed = await _db.MissingColumnsAsync(_table, FixedColumns, cancellationToken).ConfigureAwait(false);
            if (missingFixed.Count > 0)
            {
                Disable($"Log table '{_table}' is missing columns {string.Join(", ", missingFixed)}; table logging is off.");
                return false;
            }

            foreach (var pair in _extraColumns.Where(p => !SqlIdentifier.IsValid(p.Value)).ToList())
            {
                _reportProblem($"Extra log column '{pair.Value}' is not a valid identifier and is ignored.");
                _extraColumns.Remove(pair.Key);
            }

            var missingExtra = await _db.MissingColumnsAsync(_table, _extraColumns.Values, cancellationToken).ConfigureAwait(false);
            foreach (var column in missingExtra)
            {
                _reportProblem($"Extra log column '{column}' does not exist in '{_table}'; its value goes to the Context column.");
                foreach (var key in _extraColumns.Where(p => string.Equals(p.Value, column, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList())
                    _extraColumns.Remove(key);
            }

            var columns = FixedColumns.Concat(_extraColumns.Values).ToList();
            var values = FixedColumns.Select(c => "@" + c).Concat(_extraColumns.Keys.Select((_, i) => "@x" + i)).ToList();
            _insertSql = $"INSERT INTO {SqlIdentifier.Quote(_table)} ({string.Join(", ", columns.Select(SqlIdentifier.Quote))}) VALUES ({string.Join(", ", values)})";
            return true;
        }

        private DynamicParameters ToParameters(LogEntry entry)
        {
            var p = new DynamicParameters();
            p.Add("@LoggedAt", entry.Timestamp);
            p.Add("@LogName", entry.LogName);
            p.Add("@Kind", LogEntry.Tag(entry.Kind));
            p.Add("@Operation", entry.Operation);
            p.Add("@Message", entry.Message);
            p.Add("@ErrorCode", entry.ErrorCode);
            p.Add("@Details", entry.Details);
            p.Add("@Machine", _machine);
            p.Add("@UserName", _user);

            var leftover = entry.Context.Where(c => !_extraColumns.ContainsKey(c.Key)).ToList();
            p.Add("@Context", leftover.Count == 0 ? null : string.Join("; ", leftover.Select(c => c.Key + "=" + c.Value)));

            var i = 0;
            foreach (var key in _extraColumns.Keys)
            {
                entry.Context.TryGetValue(key, out var value);
                p.Add("@x" + i++, value);
            }
            return p;
        }

        private void Disable(string reason)
        {
            _disabled = true;
            _reportProblem(reason);
        }
    }
}
