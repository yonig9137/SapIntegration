using System;

namespace Foundation.Data
{
    /// <summary>
    /// Base class for a model's repository. Each model (queue, profile, run result...) has its own repository
    /// with the SQL for that model; this base only holds the shared <see cref="Db"/> and the validated table name.
    /// </summary>
    public abstract class RepositoryBase
    {
        protected RepositoryBase(Db db, string tableName)
        {
            Db = db ?? throw new ArgumentNullException(nameof(db));
            TableName = tableName;
            Table = SqlIdentifier.Quote(tableName);
        }

        protected Db Db { get; }

        /// <summary>Plain table name, e.g. <c>GRN_DIQ_Queue</c>.</summary>
        protected string TableName { get; }

        /// <summary>Quoted table name, safe to put in SQL text, e.g. <c>[GRN_DIQ_Queue]</c>.</summary>
        protected string Table { get; }
    }
}
