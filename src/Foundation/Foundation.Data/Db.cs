using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;

namespace Foundation.Data
{
    /// <summary>
    /// Thread-safe entry point for all SQL work. Create one instance per database and share it.
    /// <list type="bullet">
    /// <item>Outside a transaction every call opens a pooled connection and returns it immediately.</item>
    /// <item>Inside <see cref="BeginTransaction"/> / <see cref="InTransactionAsync"/> every call on this instance uses the
    /// transaction's connection automatically (ambient transaction, flows across <c>await</c>).</item>
    /// <item>Values are always passed as parameters (anonymous object or <see cref="DynamicParameters"/>).
    /// Identifiers (table / column names) go through <see cref="SqlIdentifier"/>.</item>
    /// <item>Transient errors (deadlock, timeout, dropped connection) are retried outside a transaction.
    /// Inside a transaction the whole unit has to be retried, which <see cref="InTransactionAsync"/> does.</item>
    /// </list>
    /// </summary>
    public sealed class Db
    {
        private readonly IDbConnectionFactory _factory;
        private readonly DbOptions _options;
        private readonly AsyncLocal<DbTransactionScope?> _ambient = new AsyncLocal<DbTransactionScope?>();

        public Db(DbOptions options) : this(new SqlConnectionFactory(options), options) { }

        public Db(IDbConnectionFactory factory, DbOptions options, string? database = null)
        {
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            Database = database;
        }

        /// <summary>The database this instance targets, or null for the one in the connection string.</summary>
        public string? Database { get; }

        /// <summary>Same server and credentials, another database (e.g. another company DB).</summary>
        public Db ForDatabase(string database) => new Db(_factory, _options, database);

        /// <summary>True when a transaction started on this instance is active in the current async flow.</summary>
        public bool InTransaction => _ambient.Value != null;

        // ------------------------------------------------------------------ transactions

        /// <summary>
        /// Starts a transaction that every call on this instance in the current flow joins automatically.
        /// Call <see cref="DbTransactionScope.Commit"/>; disposing without commit rolls back.
        /// A nested call joins the outer transaction; only the outer commit really commits.
        /// </summary>
        public DbTransactionScope BeginTransaction(IsolationLevel isolation = IsolationLevel.ReadCommitted)
        {
            var parent = _ambient.Value;
            DbTransactionScope scope;
            if (parent != null)
            {
                scope = DbTransactionScope.Nested(parent, s => _ambient.Value = s);
            }
            else
            {
                var connection = _factory.Create(Database);
                try
                {
                    connection.Open();
                    var tx = connection.BeginTransaction(isolation);
                    scope = DbTransactionScope.Root(connection, tx, s => _ambient.Value = s);
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            }
            _ambient.Value = scope;
            return scope;
        }

        /// <summary>
        /// Runs <paramref name="work"/> inside a transaction and commits when it completes.
        /// On a deadlock or other transient error the whole unit is rolled back and run again (up to <see cref="DbOptions.MaxRetries"/>).
        /// The work must therefore be safe to repeat (only database work inside, no e-mails or files).
        /// </summary>
        public async Task InTransactionAsync(Func<CancellationToken, Task> work, IsolationLevel isolation = IsolationLevel.ReadCommitted, CancellationToken cancellationToken = default)
        {
            await InTransactionAsync<object?>(async ct => { await work(ct).ConfigureAwait(false); return null; }, isolation, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc cref="InTransactionAsync(Func{CancellationToken, Task}, IsolationLevel, CancellationToken)"/>
        public async Task<T> InTransactionAsync<T>(Func<CancellationToken, Task<T>> work, IsolationLevel isolation = IsolationLevel.ReadCommitted, CancellationToken cancellationToken = default)
        {
            if (InTransaction)
            {
                // Already inside a transaction: just join it, the outer owner decides about commit and retry.
                return await work(cancellationToken).ConfigureAwait(false);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using (var tx = BeginTransaction(isolation))
                    {
                        var result = await work(cancellationToken).ConfigureAwait(false);
                        tx.Commit();
                        return result;
                    }
                }
                catch (Exception ex) when (attempt < _options.MaxRetries && TransientErrors.IsTransient(ex))
                {
                    await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // ------------------------------------------------------------------ queries

        public IReadOnlyList<T> Query<T>(string sql, object? param = null, int? timeoutSeconds = null) =>
            Run((c, t) => c.Query<T>(sql, param, t, buffered: true, commandTimeout: Timeout(timeoutSeconds)).AsList());

        public Task<IReadOnlyList<T>> QueryAsync<T>(string sql, object? param = null, int? timeoutSeconds = null, CancellationToken cancellationToken = default) =>
            RunAsync<IReadOnlyList<T>>(async (c, t) =>
                (await c.QueryAsync<T>(Command(sql, param, t, timeoutSeconds, cancellationToken)).ConfigureAwait(false)).AsList(), cancellationToken);

        public T? QueryFirstOrDefault<T>(string sql, object? param = null, int? timeoutSeconds = null) =>
            Run((c, t) => c.QueryFirstOrDefault<T>(sql, param, t, Timeout(timeoutSeconds)));

        public Task<T?> QueryFirstOrDefaultAsync<T>(string sql, object? param = null, int? timeoutSeconds = null, CancellationToken cancellationToken = default) =>
            RunAsync<T?>(async (c, t) => await c.QueryFirstOrDefaultAsync<T>(Command(sql, param, t, timeoutSeconds, cancellationToken)).ConfigureAwait(false), cancellationToken);

        /// <summary>Executes a command and returns the number of affected rows.</summary>
        public int Execute(string sql, object? param = null, int? timeoutSeconds = null) =>
            Run((c, t) => c.Execute(sql, param, t, Timeout(timeoutSeconds)));

        public Task<int> ExecuteAsync(string sql, object? param = null, int? timeoutSeconds = null, CancellationToken cancellationToken = default) =>
            RunAsync((c, t) => c.ExecuteAsync(Command(sql, param, t, timeoutSeconds, cancellationToken)), cancellationToken);

        /// <summary>Returns the first column of the first row (e.g. <c>INSERT ... ; SELECT SCOPE_IDENTITY()</c>).</summary>
        public T? ExecuteScalar<T>(string sql, object? param = null, int? timeoutSeconds = null) =>
            Run((c, t) => c.ExecuteScalar<T>(sql, param, t, Timeout(timeoutSeconds)));

        public Task<T?> ExecuteScalarAsync<T>(string sql, object? param = null, int? timeoutSeconds = null, CancellationToken cancellationToken = default) =>
            RunAsync<T?>(async (c, t) => await c.ExecuteScalarAsync<T>(Command(sql, param, t, timeoutSeconds, cancellationToken)).ConfigureAwait(false), cancellationToken);

        /// <summary>Runs a stored procedure and returns its rows.</summary>
        public Task<IReadOnlyList<T>> QueryProcedureAsync<T>(string procedure, object? param = null, int? timeoutSeconds = null, CancellationToken cancellationToken = default)
        {
            var name = SqlIdentifier.Quote(procedure);
            return RunAsync<IReadOnlyList<T>>(async (c, t) =>
                (await c.QueryAsync<T>(Command(name, param, t, timeoutSeconds, cancellationToken, CommandType.StoredProcedure)).ConfigureAwait(false)).AsList(), cancellationToken);
        }

        /// <summary>Runs a stored procedure and returns its RETURN value.</summary>
        public Task<int> ExecuteProcedureAsync(string procedure, object? param = null, int? timeoutSeconds = null, CancellationToken cancellationToken = default)
        {
            var name = SqlIdentifier.Quote(procedure);
            var parameters = new DynamicParameters(param);
            parameters.Add("@__return", dbType: DbType.Int32, direction: ParameterDirection.ReturnValue);
            return RunAsync(async (c, t) =>
            {
                await c.ExecuteAsync(Command(name, parameters, t, timeoutSeconds, cancellationToken, CommandType.StoredProcedure)).ConfigureAwait(false);
                return parameters.Get<int>("@__return");
            }, cancellationToken);
        }

        /// <summary>Gives direct access to a connection (and the ambient transaction, if any) for special cases such as bulk copy.</summary>
        public Task<T> WithConnectionAsync<T>(Func<DbConnection, DbTransaction?, Task<T>> action, CancellationToken cancellationToken = default) =>
            RunAsync(action, cancellationToken);

        // ------------------------------------------------------------------ short helpers

        /// <summary>
        /// <c>SELECT COUNT(*) FROM table WHERE ...</c>. <paramref name="where"/> is SQL text with @parameters only;
        /// never build it from user values.
        /// </summary>
        public Task<int> CountAsync(string table, string? where = null, object? param = null, CancellationToken cancellationToken = default) =>
            ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {SqlIdentifier.Quote(table)}{Where(where)}", param, cancellationToken: cancellationToken);

        /// <summary><c>EXISTS (SELECT 1 FROM table WHERE ...)</c>. Same rules for <paramref name="where"/> as <see cref="CountAsync"/>.</summary>
        public async Task<bool> ExistsAsync(string table, string? where = null, object? param = null, CancellationToken cancellationToken = default) =>
            await ExecuteScalarAsync<int>($"SELECT CASE WHEN EXISTS (SELECT 1 FROM {SqlIdentifier.Quote(table)}{Where(where)}) THEN 1 ELSE 0 END", param, cancellationToken: cancellationToken).ConfigureAwait(false) == 1;

        /// <summary>Returns one column of the first matching row (the old Dlookup), or default when there is no row.</summary>
        public Task<T?> LookupAsync<T>(string table, string column, string? where = null, object? param = null, string? orderByColumn = null, bool descending = false, CancellationToken cancellationToken = default)
        {
            var order = orderByColumn == null ? string.Empty : $" ORDER BY {SqlIdentifier.Quote(orderByColumn)}{(descending ? " DESC" : string.Empty)}";
            return QueryFirstOrDefaultAsync<T>($"SELECT TOP (1) {SqlIdentifier.Quote(column)} FROM {SqlIdentifier.Quote(table)}{Where(where)}{order}", param, cancellationToken: cancellationToken);
        }

        public async Task<bool> TableExistsAsync(string table, CancellationToken cancellationToken = default)
        {
            SqlIdentifier.Quote(table);
            return await ExecuteScalarAsync<int>("SELECT CASE WHEN OBJECT_ID(@table, 'U') IS NULL THEN 0 ELSE 1 END", new { table }, cancellationToken: cancellationToken).ConfigureAwait(false) == 1;
        }

        public async Task<bool> ColumnExistsAsync(string table, string column, CancellationToken cancellationToken = default)
        {
            SqlIdentifier.Quote(table);
            SqlIdentifier.Quote(column);
            return await ExecuteScalarAsync<int>("SELECT CASE WHEN COL_LENGTH(@table, @column) IS NULL THEN 0 ELSE 1 END", new { table, column }, cancellationToken: cancellationToken).ConfigureAwait(false) == 1;
        }

        /// <summary>Returns the subset of <paramref name="columns"/> that does not exist in <paramref name="table"/>.</summary>
        public async Task<IReadOnlyList<string>> MissingColumnsAsync(string table, IEnumerable<string> columns, CancellationToken cancellationToken = default)
        {
            SqlIdentifier.Quote(table);
            var wanted = columns.ToList();
            foreach (var c in wanted) SqlIdentifier.Quote(c);
            var existing = await QueryAsync<string>("SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@table)", new { table }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            return wanted.Where(c => !set.Contains(c)).ToList();
        }

        /// <summary>
        /// Runs a T-SQL script that may contain <c>GO</c> separators (DDL, procedures, views).
        /// Joins the ambient transaction when there is one.
        /// </summary>
        public async Task ExecuteScriptAsync(string script, int? timeoutSeconds = null, CancellationToken cancellationToken = default)
        {
            foreach (var batch in SqlScript.SplitBatches(script))
                await ExecuteAsync(batch, null, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------ app locks

        /// <summary>
        /// Takes a named exclusive lock (<c>sp_getapplock</c>) held on its own connection until the returned object is disposed.
        /// Returns null when the lock could not be taken within <paramref name="timeout"/>.
        /// Use it to keep one process at a time in a section (e.g. one approval flow per document).
        /// </summary>
        public Task<DbAppLock?> TryAcquireLockAsync(string resource, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            DbAppLock.TryAcquireAsync(_factory, Database, resource, timeout, cancellationToken);

        // ------------------------------------------------------------------ internals

        private T Run<T>(Func<DbConnection, DbTransaction?, T> action)
        {
            var scope = _ambient.Value;
            if (scope != null) return action(scope.Connection, scope.Transaction);

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using (var connection = _factory.Create(Database))
                    {
                        connection.Open();
                        return action(connection, null);
                    }
                }
                catch (Exception ex) when (attempt < _options.MaxRetries && TransientErrors.IsTransient(ex))
                {
                    Thread.Sleep(Backoff(attempt));
                }
            }
        }

        private async Task<T> RunAsync<T>(Func<DbConnection, DbTransaction?, Task<T>> action, CancellationToken cancellationToken)
        {
            var scope = _ambient.Value;
            if (scope != null) return await action(scope.Connection, scope.Transaction).ConfigureAwait(false);

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using (var connection = _factory.Create(Database))
                    {
                        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                        return await action(connection, null).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (attempt < _options.MaxRetries && TransientErrors.IsTransient(ex))
                {
                    await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private CommandDefinition Command(string sql, object? param, DbTransaction? tx, int? timeoutSeconds, CancellationToken ct, CommandType type = CommandType.Text) =>
            new CommandDefinition(sql, param, tx, Timeout(timeoutSeconds), type, CommandFlags.Buffered, ct);

        private int Timeout(int? timeoutSeconds) => timeoutSeconds ?? _options.CommandTimeoutSeconds;

        private static string Where(string? where) => string.IsNullOrWhiteSpace(where) ? string.Empty : " WHERE " + where;

        private TimeSpan Backoff(int attempt)
        {
            var baseMs = _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt);
            var jitter = ThreadSafeRandom.Next(0, (int)Math.Max(1, baseMs / 2));
            return TimeSpan.FromMilliseconds(baseMs + jitter);
        }
    }

    internal static class ThreadSafeRandom
    {
        private static readonly object Gate = new object();
        private static readonly Random Random = new Random();

        public static int Next(int min, int max)
        {
            lock (Gate) return Random.Next(min, max);
        }
    }
}
