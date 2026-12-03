using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Foundation.Data
{
    /// <summary>One numbered schema script, e.g. <c>0003_AddPriorityToQueue.sql</c>.</summary>
    public sealed class SchemaScript
    {
        private static readonly Regex FileName = new Regex(@"(?<id>\d{1,9})_(?<name>[^.\\/]+)\.sql$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public SchemaScript(int id, string name, string sql)
        {
            if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id), "Script id must be positive.");
            Id = id;
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Sql = sql ?? throw new ArgumentNullException(nameof(sql));
            Checksum = ComputeChecksum(sql);
        }

        public int Id { get; }

        public string Name { get; }

        public string Sql { get; }

        /// <summary>SHA-256 of the script text (line endings normalised), used to detect edits to an applied script.</summary>
        public string Checksum { get; }

        /// <summary>
        /// Loads every embedded <c>.sql</c> resource whose name starts with <paramref name="resourcePrefix"/> and ends with
        /// <c>NNNN_Name.sql</c>. Mark the files as EmbeddedResource in the project.
        /// </summary>
        public static IReadOnlyList<SchemaScript> FromEmbeddedResources(Assembly assembly, string resourcePrefix)
        {
            var scripts = new List<SchemaScript>();
            foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(resourcePrefix, StringComparison.Ordinal)))
            {
                // Resource names use dots as folder separators: Prefix.Scripts.0001_CreateQueue.sql
                var fileName = resource.Substring(resourcePrefix.Length).TrimStart('.');
                var match = FileName.Match(fileName);
                if (!match.Success) continue;

                using (var stream = assembly.GetManifestResourceStream(resource)!)
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    scripts.Add(new SchemaScript(int.Parse(match.Groups["id"].Value), match.Groups["name"].Value, reader.ReadToEnd()));
                }
            }

            var duplicate = scripts.GroupBy(s => s.Id).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null) throw new InvalidOperationException($"Two schema scripts share id {duplicate.Key}.");
            return scripts.OrderBy(s => s.Id).ToList();
        }

        internal static string ComputeChecksum(string sql)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sql.Replace("\r\n", "\n").Trim()));
                return string.Concat(bytes.Select(b => b.ToString("x2")));
            }
        }
    }

    /// <summary>What <see cref="SchemaMigrator.MigrateAsync"/> did.</summary>
    public sealed class MigrationResult
    {
        internal MigrationResult(IReadOnlyList<SchemaScript> applied, IReadOnlyList<string> warnings)
        {
            Applied = applied;
            Warnings = warnings;
        }

        public IReadOnlyList<SchemaScript> Applied { get; }

        /// <summary>For example: an already-applied script whose text was changed afterwards.</summary>
        public IReadOnlyList<string> Warnings { get; }
    }

    /// <summary>
    /// Applies numbered scripts once per database and records them in a version table.
    /// Safe to run from several processes at startup: an app lock lets only one migrate at a time.
    /// Each script runs in its own transaction together with its version row.
    /// </summary>
    public sealed class SchemaMigrator
    {
        private readonly Db _db;
        private readonly string _versionTable;
        private readonly string _quotedTable;

        /// <param name="db">Target database.</param>
        /// <param name="versionTable">Name of the version table; chosen by the project (e.g. <c>GRN_ITN_SchemaVersion</c>).</param>
        public SchemaMigrator(Db db, string versionTable)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _quotedTable = SqlIdentifier.Quote(versionTable);
            _versionTable = versionTable;
        }

        public async Task<MigrationResult> MigrateAsync(IEnumerable<SchemaScript> scripts, TimeSpan? lockTimeout = null, CancellationToken cancellationToken = default)
        {
            var ordered = scripts.OrderBy(s => s.Id).ToList();
            var applied = new List<SchemaScript>();
            var warnings = new List<string>();

            var appLock = await _db.TryAcquireLockAsync("SchemaMigrator:" + _versionTable, lockTimeout ?? TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
            if (appLock == null) throw new TimeoutException($"Another process is migrating '{_versionTable}'.");

            await using (appLock.ConfigureAwait(false))
            {
                await _db.ExecuteAsync(
                    $@"IF OBJECT_ID(@table, 'U') IS NULL
CREATE TABLE {_quotedTable} (
    Id INT NOT NULL CONSTRAINT PK_{_versionTable.Replace(".", "_")} PRIMARY KEY,
    Name NVARCHAR(200) NOT NULL,
    Checksum CHAR(64) NOT NULL,
    AppliedAt DATETIME2(0) NOT NULL DEFAULT SYSUTCDATETIME()
)", new { table = _versionTable }, cancellationToken: cancellationToken).ConfigureAwait(false);

                var done = (await _db.QueryAsync<AppliedRow>($"SELECT Id, Checksum FROM {_quotedTable}", cancellationToken: cancellationToken).ConfigureAwait(false))
                    .ToDictionary(r => r.Id, r => r.Checksum);

                foreach (var script in ordered)
                {
                    if (done.TryGetValue(script.Id, out var checksum))
                    {
                        if (!string.Equals(checksum, script.Checksum, StringComparison.OrdinalIgnoreCase))
                            warnings.Add($"Script {script.Id:D4}_{script.Name} was changed after it was applied. Changes to applied scripts are not re-run; add a new script instead.");
                        continue;
                    }

                    await _db.InTransactionAsync(async ct =>
                    {
                        await _db.ExecuteScriptAsync(script.Sql, timeoutSeconds: 600, cancellationToken: ct).ConfigureAwait(false);
                        await _db.ExecuteAsync($"INSERT INTO {_quotedTable} (Id, Name, Checksum) VALUES (@Id, @Name, @Checksum)",
                            new { script.Id, script.Name, script.Checksum }, cancellationToken: ct).ConfigureAwait(false);
                    }, cancellationToken: cancellationToken).ConfigureAwait(false);

                    applied.Add(script);
                }
            }

            return new MigrationResult(applied, warnings);
        }

        private sealed class AppliedRow
        {
            public int Id { get; set; }

            public string Checksum { get; set; } = string.Empty;
        }
    }
}
