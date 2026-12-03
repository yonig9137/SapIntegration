using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Foundation.Config
{
    /// <summary>Marks a string property whose value is stored encrypted (in the local file or in the settings JSON).</summary>
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class EncryptAttribute : Attribute
    {
    }

    /// <summary>Encrypts and decrypts secret values. Encrypted values start with <see cref="SecretFormat.Prefix"/>.</summary>
    public interface ISecretProtector
    {
        string Protect(string plainText);

        string Unprotect(string protectedText);
    }

    public static class SecretFormat
    {
        /// <summary>Marker that says a value is already encrypted.</summary>
        public const string Prefix = "enc:";

        public static bool IsProtected(string? value) => value != null && value.StartsWith(Prefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Windows DPAPI, machine scope: only this machine can decrypt. Used for the local appsettings file.
    /// Copying the file to another server requires typing the secrets again (agreed).
    /// </summary>
#if NET5_0_OR_GREATER
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
    public sealed class DpapiSecretProtector : ISecretProtector
    {
        private readonly byte[] _entropy;

        /// <param name="entropy">Optional application-specific value mixed into the encryption.</param>
        public DpapiSecretProtector(string entropy = "Grn.Foundation.Config")
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new PlatformNotSupportedException("DPAPI is available on Windows only.");
            _entropy = Encoding.UTF8.GetBytes(entropy);
        }

        public string Protect(string plainText)
        {
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), _entropy, DataProtectionScope.LocalMachine);
            return SecretFormat.Prefix + Convert.ToBase64String(bytes);
        }

        public string Unprotect(string protectedText)
        {
            if (!SecretFormat.IsProtected(protectedText)) return protectedText;
            try
            {
                var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedText.Substring(SecretFormat.Prefix.Length)), _entropy, DataProtectionScope.LocalMachine);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is FormatException)
            {
                throw new CryptographicException("Cannot decrypt a value with DPAPI. It was probably encrypted on another machine; enter the plain value again.", ex);
            }
        }
    }

    /// <summary>
    /// AES-256-CBC with HMAC-SHA256 (encrypt-then-MAC) using one shared key. Used for secrets inside the settings table,
    /// so that every machine that has the key (UI clients and servers) can decrypt. The key itself sits in each machine's
    /// local file, protected by DPAPI.
    /// </summary>
    public sealed class AesSecretProtector : ISecretProtector
    {
        private const byte Version = 1;
        private readonly byte[] _encKey;
        private readonly byte[] _macKey;

        /// <param name="masterKey">32 random bytes (see <see cref="GenerateKey"/>).</param>
        public AesSecretProtector(byte[] masterKey)
        {
            if (masterKey == null || masterKey.Length != 32) throw new ArgumentException("The key must be exactly 32 bytes.", nameof(masterKey));
            _encKey = Derive(masterKey, "enc");
            _macKey = Derive(masterKey, "mac");
        }

        /// <summary>Creates a key from its Base64 form, as stored in the local file.</summary>
        public static AesSecretProtector FromBase64(string base64Key) => new AesSecretProtector(Convert.FromBase64String(base64Key));

        /// <summary>A new random key, Base64 encoded.</summary>
        public static string GenerateKey()
        {
            var key = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
            return Convert.ToBase64String(key);
        }

        public string Protect(string plainText)
        {
            using (var aes = Aes.Create())
            {
                aes.Key = _encKey;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.GenerateIV();
                byte[] cipher;
                using (var encryptor = aes.CreateEncryptor())
                {
                    var plain = Encoding.UTF8.GetBytes(plainText);
                    cipher = encryptor.TransformFinalBlock(plain, 0, plain.Length);
                }

                var body = new byte[1 + aes.IV.Length + cipher.Length];
                body[0] = Version;
                Buffer.BlockCopy(aes.IV, 0, body, 1, aes.IV.Length);
                Buffer.BlockCopy(cipher, 0, body, 1 + aes.IV.Length, cipher.Length);

                byte[] tag;
                using (var hmac = new HMACSHA256(_macKey)) tag = hmac.ComputeHash(body);

                return SecretFormat.Prefix + Convert.ToBase64String(body.Concat(tag).ToArray());
            }
        }

        public string Unprotect(string protectedText)
        {
            if (!SecretFormat.IsProtected(protectedText)) return protectedText;

            byte[] data;
            try { data = Convert.FromBase64String(protectedText.Substring(SecretFormat.Prefix.Length)); }
            catch (FormatException ex) { throw new CryptographicException("Encrypted value is not valid Base64.", ex); }

            const int ivLength = 16, tagLength = 32;
            if (data.Length < 1 + ivLength + 16 + tagLength || data[0] != Version)
                throw new CryptographicException("Encrypted value has an unknown format.");

            var bodyLength = data.Length - tagLength;
            byte[] expected;
            using (var hmac = new HMACSHA256(_macKey)) expected = hmac.ComputeHash(data, 0, bodyLength);
            if (!FixedTimeEquals(expected, data, bodyLength))
                throw new CryptographicException("Encrypted value was changed or was encrypted with another key.");

            using (var aes = Aes.Create())
            {
                aes.Key = _encKey;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                var iv = new byte[ivLength];
                Buffer.BlockCopy(data, 1, iv, 0, ivLength);
                aes.IV = iv;
                using (var decryptor = aes.CreateDecryptor())
                {
                    var plain = decryptor.TransformFinalBlock(data, 1 + ivLength, bodyLength - 1 - ivLength);
                    return Encoding.UTF8.GetString(plain);
                }
            }
        }

        private static byte[] Derive(byte[] master, string purpose)
        {
            using (var hmac = new HMACSHA256(master)) return hmac.ComputeHash(Encoding.UTF8.GetBytes("Grn.Foundation.Config/" + purpose));
        }

        private static bool FixedTimeEquals(byte[] expected, byte[] data, int offset)
        {
            var diff = 0;
            for (var i = 0; i < expected.Length; i++) diff |= expected[i] ^ data[offset + i];
            return diff == 0;
        }
    }
}
