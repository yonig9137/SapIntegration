using System;
using System.Collections.Generic;

namespace Foundation.Logging
{
    /// <summary>The kind of a log line.</summary>
    public enum LogKind
    {
        /// <summary>Start of a process.</summary>
        Start,
        /// <summary>Title of a section, e.g. the object type that is now running.</summary>
        Header,
        /// <summary>One item of the section, e.g. a single document.</summary>
        Line,
        Warning,
        Error,
        /// <summary>An error that is mailed immediately (with throttling), not only in the summary.</summary>
        Critical,
        /// <summary>End-of-run summary; may trigger the summary mail.</summary>
        Summary,
    }

    /// <summary>How much is written.</summary>
    public enum LogLevelSetting
    {
        /// <summary>Everything.</summary>
        All,
        /// <summary>Warnings and errors (plus Start and Summary, which frame every run).</summary>
        WarningsAndErrors,
        /// <summary>Errors only (plus Start and Summary).</summary>
        ErrorsOnly,
        /// <summary>Nothing is written. Errors are still collected for mail.</summary>
        Off,
    }

    /// <summary>When the summary mail is sent.</summary>
    public enum SummaryMailMode
    {
        OnErrorOnly,
        Always,
        Never,
    }

    /// <summary>
    /// Settings of one log. They come from config and support inheritance there (global → type → code); this class
    /// only holds the resolved values.
    /// </summary>
    public sealed class LogSettings
    {
        /// <summary>Log name; also the file name prefix: <c>{Name}-yyyyMMdd.log</c>.</summary>
        public string Name { get; set; } = "app";

        /// <summary>Folder for the log files. Relative paths are relative to the application folder.</summary>
        public string Folder { get; set; } = "logs";

        public bool WriteToFile { get; set; } = true;

        public bool WriteToConsole { get; set; }

        /// <summary>Table to write to (uses the application's single connection). Empty = no table.</summary>
        public string? Table { get; set; }

        /// <summary>
        /// Extra table columns filled from context values: key = context key (e.g. RunId), value = column name.
        /// Context keys without a column go into the Context text column.
        /// </summary>
        public Dictionary<string, string> ExtraColumns { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public LogLevelSetting Level { get; set; } = LogLevelSetting.All;

        /// <summary>Log files older than this are deleted. 0 = keep forever.</summary>
        public int RetentionDays { get; set; } = 30;

        /// <summary>Recipients of the summary mail when the run had no errors.</summary>
        public string? MailTo { get; set; }

        /// <summary>Recipients of the summary mail when the run had errors, and of critical mails. Falls back to <see cref="MailTo"/>.</summary>
        public string? ErrorMailTo { get; set; }

        /// <summary>
        /// Subject template. Placeholders: {LogName} {Status} {ErrorCount} {Machine} {Date} and any context key, e.g. {Company}.
        /// </summary>
        public string MailSubject { get; set; } = "{LogName} - {Status}";

        public SummaryMailMode SendSummary { get; set; } = SummaryMailMode.OnErrorOnly;

        /// <summary>Minimum minutes between two critical mails of the same log.</summary>
        public int CriticalThrottleMinutes { get; set; } = 15;
    }
}
