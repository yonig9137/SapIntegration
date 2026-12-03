using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Foundation.Data
{
    /// <summary>Creates (unopened) connections. One implementation per application; the connection string lives only here.</summary>
    public interface IDbConnectionFactory
    {
        /// <summary>Creates a connection to the configured database, or to <paramref name="database"/> on the same server.</summary>
        DbConnection Create(string? database = null);
    }

    /// <summary>SQL Server connection factory. Relies on ADO.NET's built-in connection pool.</summary>
    public sealed class SqlConnectionFactory : IDbConnectionFactory
    {
        private readonly string _connectionString;

        public SqlConnectionFactory(DbOptions options)
        {
            options.Validate();
            _connectionString = options.ConnectionString;
        }

        public DbConnection Create(string? database = null)
        {
            if (string.IsNullOrEmpty(database)) return new SqlConnection(_connectionString);

            // Same server and credentials, different database (e.g. another SAP company on the same SQL Server).
            var builder = new SqlConnectionStringBuilder(_connectionString) { InitialCatalog = database };
            return new SqlConnection(builder.ConnectionString);
        }
    }
}
