using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Foundation.Config
{
    /// <summary>JSON options shared by the local file and the settings store.</summary>
    public static class ConfigJson
    {
        public static readonly JsonDocumentOptions DocumentOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        public static readonly JsonNodeOptions NodeOptions = new JsonNodeOptions { PropertyNameCaseInsensitive = true };

        /// <summary>Lenient options (unknown fields ignored). Used for the local file.</summary>
        public static JsonSerializerOptions Lenient { get; } = Create(strict: false);

        /// <summary>Strict options (unknown fields are an error). Used for settings rows, so a typo is reported.</summary>
        public static JsonSerializerOptions Strict { get; } = Create(strict: true);

        private static JsonSerializerOptions Create(bool strict)
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                WriteIndented = true,
                UnmappedMemberHandling = strict ? JsonUnmappedMemberHandling.Disallow : JsonUnmappedMemberHandling.Skip,
            };
            options.Converters.Add(new JsonStringEnumConverter());
            return options;
        }
    }

    /// <summary>
    /// The small local file each machine has (appsettings.json): database connection, log folder, what this EXE runs,
    /// SMTP, and the shared key for the settings table.
    /// On load, every [Encrypt] field that still holds a plain value is encrypted and the file is saved back, so whoever
    /// installs only types the plain value once. In memory the values are decrypted.
    /// </summary>
    public static class LocalConfig
    {
        /// <summary>Loads <paramref name="path"/> into <typeparamref name="T"/>, encrypting plain secrets in the file first.</summary>
        /// <param name="protector">Normally <see cref="DpapiSecretProtector"/>.</param>
        public static T Load<T>(string path, ISecretProtector protector) where T : class, new()
        {
            if (!File.Exists(path)) throw new FileNotFoundException($"Config file not found: {path}", path);

            var text = File.ReadAllText(path, Encoding.UTF8);
            var root = JsonNode.Parse(text, ConfigJson.NodeOptions, ConfigJson.DocumentOptions)
                       ?? throw new InvalidDataException($"Config file is empty: {path}");

            if (EncryptedJson.EncryptPlainValues(root, typeof(T), protector))
            {
                // Write to a temp file and swap, so a crash never leaves a half-written config.
                var temp = path + ".tmp";
                File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.Copy(temp, path, overwrite: true);
                File.Delete(temp);
            }

            var plain = root.DeepClone();
            EncryptedJson.DecryptValues(plain, typeof(T), protector);

            try
            {
                return plain.Deserialize<T>(ConfigJson.Lenient) ?? new T();
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Config file {path} is not valid: {ex.Message}", ex);
            }
        }
    }
}
