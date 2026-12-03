using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Dapper;

namespace Foundation.Data
{
    /// <summary>
    /// A named exclusive lock taken with <c>sp_getapplock</c> (session owner). The lock lives on its own connection
    /// and is released when this object is disposed, or automatically by SQL Server if the process dies.
    /// </summary>
    public sealed class DbAppLock : IDisposable, IAsyncDisposable
    {
        private readonly DbConnection _connection;
        private int _released;

        private DbAppLock(DbConnection connection, string resource)
        {
            _connection = connection;
            Resource = resource;
        }

        /// <summary>The lock name.</summary>
        public string Resource { get; }

        internal static async Task<DbAppLock?> TryAcquireAsync(IDbConnectionFactory factory, string? database, string resource, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(resource)) throw new ArgumentException("Lock name is empty.", nameof(resource));
            if (resource.Length > 255) throw new ArgumentException("Lock name is longer than 255 characters.", nameof(resource));

            var connection = factory.Create(database);
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                var p = new DynamicParameters();
                p.Add("@Resource", resource);
                p.Add("@LockMode", "Exclusive");
                p.Add("@LockOwner", "Session");
                p.Add("@LockTimeout", (int)Math.Min(int.MaxValue, Math.Max(0, timeout.TotalMilliseconds)));
                p.Add("@Result", dbType: DbType.Int32, direction: ParameterDirection.ReturnValue);

                var commandTimeout = (int)Math.Max(30, timeout.TotalSeconds + 30);
                await connection.ExecuteAsync(new CommandDefinition("sp_getapplock", p, commandTimeout: commandTimeout, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken)).ConfigureAwait(false);

                // 0 = granted, 1 = granted after waiting, negative = timeout / cancelled / deadlock / error
                if (p.Get<int>("@Result") >= 0) return new DbAppLock(connection, resource);

                connection.Dispose();
                return null;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1) return;
            try
            {
                _connection.Execute("sp_releaseapplock", new { Resource, LockOwner = "Session" }, commandType: CommandType.StoredProcedure);
            }
            catch
            {
                // Closing the connection releases a session lock anyway.
            }
            finally
            {
                _connection.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1) return;
            try
            {
                await _connection.ExecuteAsync("sp_releaseapplock", new { Resource, LockOwner = "Session" }, commandType: CommandType.StoredProcedure).ConfigureAwait(false);
            }
            catch
            {
                // Closing the connection releases a session lock anyway.
            }
            finally
            {
                _connection.Dispose();
            }
        }
    }
}
