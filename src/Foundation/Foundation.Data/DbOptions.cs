using System;

namespace Foundation.Data
{
    /// <summary>
    /// Connection settings for <see cref="Db"/>. There is exactly one place that holds the connection string;
    /// every other component (logging, settings store, repositories) receives the same <see cref="Db"/>.
    /// </summary>
    public sealed class DbOptions
    {
        /// <summary>Full SQL Server connection string.</summary>
        public string ConnectionString { get; set; } = string.Empty;

        /// <summary>Default command timeout in seconds.</summary>
        public int CommandTimeoutSeconds { get; set; } = 30;

        /// <summary>How many times a transient failure (deadlock, timeout, connection drop) is retried outside a transaction.</summary>
        public int MaxRetries { get; set; } = 3;

        /// <summary>Base delay for the exponential back-off between retries.</summary>
        public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(200);

        internal void Validate()
        {
            if (string.IsNullOrWhiteSpace(ConnectionString))
                throw new InvalidOperationException("DbOptions.ConnectionString is empty.");
            if (CommandTimeoutSeconds <= 0)
                throw new InvalidOperationException("DbOptions.CommandTimeoutSeconds must be positive.");
            if (MaxRetries < 0)
                throw new InvalidOperationException("DbOptions.MaxRetries cannot be negative.");
        }
    }
}
