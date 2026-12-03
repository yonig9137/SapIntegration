using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Foundation.Logging
{
    /// <summary>One log line, with everything every sink needs.</summary>
    public sealed class LogEntry
    {
        internal LogEntry(DateTime timestamp, string logName, LogKind kind, string? operation, string message,
            string? errorCode, string? details, IReadOnlyDictionary<string, string> context, bool excludeFromMail)
        {
            Timestamp = timestamp;
            LogName = logName;
            Kind = kind;
            Operation = operation;
            Message = message;
            ErrorCode = errorCode;
            Details = details;
            Context = context;
            ExcludeFromMail = excludeFromMail;
        }

        public DateTime Timestamp { get; }

        public string LogName { get; }

        public LogKind Kind { get; }

        public string? Operation { get; }

        public string Message { get; }

        /// <summary>Short code that links the main line to the full entry in the error file (shown as #CODE#).</summary>
        public string? ErrorCode { get; }

        /// <summary>Full exception text (type, message, stack, inner exceptions).</summary>
        public string? Details { get; }

        public IReadOnlyDictionary<string, string> Context { get; }

        public bool ExcludeFromMail { get; }

        public bool IsError => Kind == LogKind.Error || Kind == LogKind.Critical;

        /// <summary>The main line as written to the file and console.</summary>
        public string FormatLine()
        {
            var sb = new StringBuilder(128);
            sb.Append(Timestamp.ToString("dd-MM-yyyy HH:mm:ss")).Append(' ');
            sb.Append(Tag(Kind).PadRight(8));
            if (Context.Count > 0)
                sb.Append('[').Append(string.Join(" ", Context.Select(p => p.Key + "=" + p.Value))).Append("] ");
            if (ErrorCode != null) sb.Append('#').Append(ErrorCode).Append("# ");
            if (!string.IsNullOrEmpty(Operation)) sb.Append(Operation).Append(" => ");
            sb.Append(Message);
            return sb.ToString();
        }

        internal static string Tag(LogKind kind)
        {
            switch (kind)
            {
                case LogKind.Start: return "START";
                case LogKind.Header: return "HEADER";
                case LogKind.Line: return "LINE";
                case LogKind.Warning: return "WARNING";
                case LogKind.Error: return "ERROR";
                case LogKind.Critical: return "CRITICAL";
                case LogKind.Summary: return "SUMMARY";
                default: return kind.ToString().ToUpperInvariant();
            }
        }
    }

    /// <summary>Generates the short error codes, e.g. K7Q2MX (no 0/O/1/I to avoid confusion).</summary>
    internal static class ErrorCodes
    {
        private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        private static readonly ThreadLocal<RandomNumberGenerator> Rng = new ThreadLocal<RandomNumberGenerator>(RandomNumberGenerator.Create);

        public static string New()
        {
            var bytes = new byte[6];
            Rng.Value!.GetBytes(bytes);
            var chars = new char[6];
            for (var i = 0; i < chars.Length; i++) chars[i] = Alphabet[bytes[i] % Alphabet.Length];
            return new string(chars);
        }
    }

    /// <summary>
    /// Context values attached to every line written in the current async flow (e.g. RunId, Company).
    /// The library does not know what they mean; the project decides which keys to push.
    /// </summary>
    public static class LogContext
    {
        private static readonly AsyncLocal<IReadOnlyDictionary<string, string>?> Current = new AsyncLocal<IReadOnlyDictionary<string, string>?>();
        private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

        /// <summary>The values active right now.</summary>
        public static IReadOnlyDictionary<string, string> Snapshot => Current.Value ?? Empty;

        /// <summary>Adds (or replaces) one value until the returned object is disposed.</summary>
        public static IDisposable Push(string key, object? value) => Push(new[] { new KeyValuePair<string, object?>(key, value) });

        /// <summary>Adds several values until the returned object is disposed.</summary>
        public static IDisposable Push(IEnumerable<KeyValuePair<string, object?>> values)
        {
            var previous = Current.Value;
            var next = previous == null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(previous.ToDictionary(p => p.Key, p => p.Value), StringComparer.OrdinalIgnoreCase);
            foreach (var pair in values)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)) continue;
                if (pair.Value == null) next.Remove(pair.Key);
                else next[pair.Key] = Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            }
            Current.Value = next;
            return new Restore(previous);
        }

        private sealed class Restore : IDisposable
        {
            private readonly IReadOnlyDictionary<string, string>? _previous;
            private bool _done;

            public Restore(IReadOnlyDictionary<string, string>? previous) => _previous = previous;

            public void Dispose()
            {
                if (_done) return;
                _done = true;
                Current.Value = _previous;
            }
        }
    }
}
