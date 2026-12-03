using System;
using System.Data.Common;
using System.Threading.Tasks;

namespace Foundation.Data
{
    /// <summary>
    /// An ambient transaction started by <see cref="Db.BeginTransaction"/>.
    /// Disposing without <see cref="Commit"/> rolls back. A nested scope joins the outer one; if a nested scope is
    /// disposed without commit, the whole transaction is marked for rollback and the outer commit throws.
    /// </summary>
    public sealed class DbTransactionScope : IDisposable, IAsyncDisposable
    {
        private readonly DbTransactionScope? _parent;
        private readonly Action<DbTransactionScope?> _setAmbient;
        private bool _committed;
        private bool _disposed;
        private bool _rollbackOnly;

        private DbTransactionScope(DbConnection connection, DbTransaction transaction, DbTransactionScope? parent, Action<DbTransactionScope?> setAmbient)
        {
            Connection = connection;
            Transaction = transaction;
            _parent = parent;
            _setAmbient = setAmbient;
        }

        internal static DbTransactionScope Root(DbConnection connection, DbTransaction transaction, Action<DbTransactionScope?> setAmbient) =>
            new DbTransactionScope(connection, transaction, null, setAmbient);

        internal static DbTransactionScope Nested(DbTransactionScope parent, Action<DbTransactionScope?> setAmbient) =>
            new DbTransactionScope(parent.Connection, parent.Transaction, parent, setAmbient);

        internal DbConnection Connection { get; }

        internal DbTransaction Transaction { get; }

        private DbTransactionScope RootScope => _parent?.RootScope ?? this;

        /// <summary>Commits (outer scope) or marks this nested part as successful.</summary>
        public void Commit()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(DbTransactionScope));
            if (_committed) return;
            if (_parent == null)
            {
                if (_rollbackOnly) throw new InvalidOperationException("A nested transaction scope was not committed; the transaction can only be rolled back.");
                Transaction.Commit();
            }
            _committed = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_parent == null)
                {
                    if (!_committed)
                    {
                        try { Transaction.Rollback(); } catch { /* connection may already be broken */ }
                    }
                    Transaction.Dispose();
                    Connection.Dispose();
                }
                else if (!_committed)
                {
                    RootScope._rollbackOnly = true;
                }
            }
            finally
            {
                _setAmbient(_parent);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}
