using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Foundation.Data;

namespace Foundation.Config
{
    /// <summary>One settings row: a code of a given type with its JSON.</summary>
    public sealed class SettingsRow
    {
        public int Id { get; set; }

        /// <summary>For example DI, Imp, Run, Print, Task, Global.</summary>
        public string Type { get; set; } = string.Empty;

        /// <summary>For example di.order or imp.BankLeumi.</summary>
        public string Code { get; set; } = string.Empty;

        /// <summary>The settings JSON.</summary>
        public string Settings { get; set; } = "{}";
    }

    /// <summary>Where settings rows come from (the settings table, or a file in tests).</summary>
    public interface ISettingsSource
    {
        Task<IReadOnlyList<SettingsRow>> LoadAsync(CancellationToken cancellationToken);

        /// <summary>A cheap value that changes whenever any row changes; used to skip reloading.</summary>
        Task<string> GetVersionAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// Reads settings from a SQL table with columns <c>Id, Type, Code, Settings, UpdatedAt</c>.
    /// The table name comes from the local config (in this project <c>GRN_ITN_Config</c>).
    /// <c>UpdatedAt</c> must change whenever a row changes, so the store notices edits without a restart.
    /// </summary>
    public sealed class SqlSettingsSource : ISettingsSource
    {
        private readonly Db _db;
        private readonly string _table;

        public SqlSettingsSource(Db db, string tableName)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _table = SqlIdentifier.Quote(tableName);
        }

        public Task<IReadOnlyList<SettingsRow>> LoadAsync(CancellationToken cancellationToken) =>
            _db.QueryAsync<SettingsRow>($"SELECT Id, Type, Code, Settings FROM {_table}", cancellationToken: cancellationToken);

        public async Task<string> GetVersionAsync(CancellationToken cancellationToken) =>
            await _db.ExecuteScalarAsync<string>(
                $"SELECT CONCAT(COUNT(*), '|', CONVERT(VARCHAR(33), MAX(UpdatedAt), 126), '|', SUM(CAST(Id AS BIGINT))) FROM {_table}",
                cancellationToken: cancellationToken).ConfigureAwait(false) ?? string.Empty;
    }

    /// <summary>One layer in a settings chain: a row by type and code, or inline JSON (e.g. a step override inside a RUN).</summary>
    public sealed class SettingsLayer
    {
        private SettingsLayer(string description, string? type, string? code, JsonObject? json, bool required)
        {
            Description = description;
            Type = type;
            Code = code;
            Json = json;
            Required = required;
        }

        internal string Description { get; }

        internal string? Type { get; }

        internal string? Code { get; }

        internal JsonObject? Json { get; }

        internal bool Required { get; }

        /// <summary>The row with this type and code. If <paramref name="required"/> is false a missing row is skipped.</summary>
        public static SettingsLayer Row(string type, string code, bool required = true) =>
            new SettingsLayer($"{type}/{code}", type, code, null, required);

        /// <summary>Inline JSON, e.g. the override of one step inside a RUN.</summary>
        public static SettingsLayer Inline(JsonObject? json, string description) =>
            new SettingsLayer(description, null, null, json, false);
    }

    /// <summary>Settings JSON that could not be read into the expected class.</summary>
    public sealed class SettingsException : Exception
    {
        public SettingsException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// Caches all settings rows and resolves a typed settings object from a chain of layers
    /// (lowest first, e.g. Global → code → RUN → step). Every layer only holds what differs.
    /// [Encrypt] fields are stored encrypted with the shared key and decrypted after the merge.
    /// The cache checks for changes at most every <c>refreshInterval</c>, so edits apply without a restart.
    /// Thread-safe.
    /// </summary>
    public sealed class SettingsStore
    {
        private readonly ISettingsSource _source;
        private readonly ISecretProtector? _protector;
        private readonly TimeSpan _refreshInterval;
        private readonly SemaphoreSlim _reloadGate = new SemaphoreSlim(1, 1);
        private volatile Snapshot? _snapshot;

        /// <param name="source">Usually <see cref="SqlSettingsSource"/>.</param>
        /// <param name="protector">Shared-key protector (<see cref="AesSecretProtector"/>); null when no settings have secrets.</param>
        /// <param name="refreshInterval">How often to check for changes. Default 30 seconds.</param>
        public SettingsStore(ISettingsSource source, ISecretProtector? protector, TimeSpan? refreshInterval = null)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _protector = protector;
            _refreshInterval = refreshInterval ?? TimeSpan.FromSeconds(30);
        }

        /// <summary>The raw JSON of one row, or null when the row does not exist.</summary>
        public async Task<JsonObject?> GetRawAsync(string type, string code, CancellationToken cancellationToken = default)
        {
            var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return snapshot.Find(type, code)?.DeepClone() as JsonObject;
        }

        /// <summary>All codes of one type, e.g. every Run, for a scheduler.</summary>
        public async Task<IReadOnlyList<string>> GetCodesAsync(string type, CancellationToken cancellationToken = default)
        {
            var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return snapshot.Codes(type);
        }

        /// <summary>
        /// Merges the layers (first = lowest) and reads the result into <typeparamref name="T"/>.
        /// Unknown fields or wrong types throw <see cref="SettingsException"/> naming the layers.
        /// </summary>
        public async Task<T> ResolveAsync<T>(IEnumerable<SettingsLayer> layers, CancellationToken cancellationToken = default) where T : class, new()
        {
            var snapshot = await GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var list = layers.ToList();
            JsonObject? merged = null;

            foreach (var layer in list)
            {
                JsonObject? json;
                if (layer.Json != null || layer.Type == null)
                {
                    json = layer.Json;
                }
                else
                {
                    json = snapshot.Find(layer.Type, layer.Code!);
                    if (json == null && layer.Required)
                        throw new SettingsException($"Settings row '{layer.Description}' does not exist.");
                }

                merged = JsonMerge.Merge(merged, json);
            }

            merged ??= new JsonObject(ConfigJson.NodeOptions);
            var chain = string.Join(" → ", list.Select(l => l.Description));

            try
            {
                if (_protector != null) EncryptedJson.DecryptValues(merged, typeof(T), _protector);
                return merged.Deserialize<T>(ConfigJson.Strict) ?? new T();
            }
            catch (JsonException ex)
            {
                throw new SettingsException($"Settings [{chain}] are not valid for {typeof(T).Name}: {ex.Message}", ex);
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                throw new SettingsException($"Settings [{chain}] contain a secret that cannot be decrypted: {ex.Message}", ex);
            }
        }

        /// <inheritdoc cref="ResolveAsync{T}(IEnumerable{SettingsLayer}, CancellationToken)"/>
        public Task<T> ResolveAsync<T>(params SettingsLayer[] layers) where T : class, new() => ResolveAsync<T>(layers, CancellationToken.None);

        /// <summary>
        /// Encrypts the [Encrypt] fields of <paramref name="json"/> for type <typeparamref name="T"/> before it is saved
        /// (used by the settings screen). Already encrypted values are left as they are.
        /// </summary>
        public string ProtectForSave<T>(string json)
        {
            if (_protector == null) return json;
            var node = JsonNode.Parse(json, ConfigJson.NodeOptions, ConfigJson.DocumentOptions);
            EncryptedJson.EncryptPlainValues(node, typeof(T), _protector);
            return node?.ToJsonString(ConfigJson.Lenient) ?? "{}";
        }

        /// <summary>Forces the next call to reload.</summary>
        public void Invalidate() => _snapshot = null;

        private async Task<Snapshot> GetSnapshotAsync(CancellationToken cancellationToken)
        {
            var current = _snapshot;
            if (current != null && current.IsFresh(_refreshInterval)) return current;

            await _reloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                current = _snapshot;
                if (current != null && current.IsFresh(_refreshInterval)) return current;

                var version = await _source.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                if (current != null && current.Version == version)
                {
                    current.MarkChecked();
                    return current;
                }

                var rows = await _source.LoadAsync(cancellationToken).ConfigureAwait(false);
                var fresh = new Snapshot(version, rows);
                _snapshot = fresh;
                return fresh;
            }
            finally
            {
                _reloadGate.Release();
            }
        }

        private sealed class Snapshot
        {
            private readonly Dictionary<string, JsonObject> _rows = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, List<string>> _codesByType = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            public Snapshot(string version, IEnumerable<SettingsRow> rows)
            {
                Version = version;
                MarkChecked();
                foreach (var row in rows)
                {
                    JsonObject json;
                    try
                    {
                        json = JsonNode.Parse(string.IsNullOrWhiteSpace(row.Settings) ? "{}" : row.Settings, ConfigJson.NodeOptions, ConfigJson.DocumentOptions) as JsonObject
                               ?? throw new SettingsException($"Settings row {row.Type}/{row.Code} must contain a JSON object.");
                    }
                    catch (JsonException ex)
                    {
                        throw new SettingsException($"Settings row {row.Type}/{row.Code} (Id {row.Id}) is not valid JSON: {ex.Message}", ex);
                    }

                    _rows[Key(row.Type, row.Code)] = json;
                    if (!_codesByType.TryGetValue(row.Type, out var codes)) _codesByType[row.Type] = codes = new List<string>();
                    codes.Add(row.Code);
                }
            }

            public string Version { get; }

            // Ticks as long + Interlocked, so the value never tears on 32-bit (the SAP add-on may run as x86).
            private long _checkedAtTicks;

            public void MarkChecked() => Interlocked.Exchange(ref _checkedAtTicks, DateTime.UtcNow.Ticks);

            public bool IsFresh(TimeSpan interval) => DateTime.UtcNow.Ticks - Interlocked.Read(ref _checkedAtTicks) < interval.Ticks;

            public JsonObject? Find(string type, string code) => _rows.TryGetValue(Key(type, code), out var json) ? json : null;

            public IReadOnlyList<string> Codes(string type) => _codesByType.TryGetValue(type, out var codes) ? codes.ToList() : new List<string>();

            private static string Key(string type, string code) => type + "\u001f" + code;
        }
    }
}
