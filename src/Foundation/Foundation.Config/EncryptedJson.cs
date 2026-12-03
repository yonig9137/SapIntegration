using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Foundation.Config
{
    /// <summary>
    /// Walks a JSON tree side by side with a .NET type and applies a function to every string value whose property has
    /// <see cref="EncryptAttribute"/>. Nested objects, lists/arrays and string-keyed dictionaries are followed.
    /// </summary>
    internal static class EncryptedJson
    {
        private static readonly ConcurrentDictionary<Type, PropertyMap[]> Maps = new ConcurrentDictionary<Type, PropertyMap[]>();

        /// <summary>Encrypts every plain value of an [Encrypt] property. Returns true when anything changed.</summary>
        public static bool EncryptPlainValues(JsonNode? root, Type type, ISecretProtector protector) =>
            Walk(root, type, value => SecretFormat.IsProtected(value) ? null : protector.Protect(value));

        /// <summary>Decrypts every encrypted value of an [Encrypt] property in place.</summary>
        public static void DecryptValues(JsonNode? root, Type type, ISecretProtector protector) =>
            Walk(root, type, value => SecretFormat.IsProtected(value) ? protector.Unprotect(value) : null);

        /// <param name="transform">Returns the new value, or null to leave the value as is.</param>
        private static bool Walk(JsonNode? node, Type type, Func<string, string?> transform)
        {
            if (node == null) return false;
            var changed = false;

            if (node is JsonArray array)
            {
                var element = ElementType(type);
                if (element == null) return false;
                foreach (var item in array) changed |= Walk(item, element, transform);
                return changed;
            }

            if (!(node is JsonObject obj)) return false;

            var dictionaryValue = DictionaryValueType(type);
            if (dictionaryValue != null)
            {
                foreach (var key in obj.Select(p => p.Key).ToList()) changed |= Walk(obj[key], dictionaryValue, transform);
                return changed;
            }

            foreach (var map in MapOf(type))
            {
                var key = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, map.JsonName, StringComparison.OrdinalIgnoreCase));
                if (key == null) continue;
                var child = obj[key];

                if (map.Encrypt)
                {
                    if (child is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text))
                    {
                        var replacement = transform(text);
                        if (replacement != null)
                        {
                            obj[key] = replacement;
                            changed = true;
                        }
                    }
                }
                else if (IsComplex(map.Type))
                {
                    changed |= Walk(child, map.Type, transform);
                }
            }

            return changed;
        }

        private static PropertyMap[] MapOf(Type type) => Maps.GetOrAdd(type, t =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetIndexParameters().Length == 0 && p.GetCustomAttribute<JsonIgnoreAttribute>() == null)
                .Select(p => new PropertyMap(
                    p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name,
                    p.PropertyType,
                    p.GetCustomAttribute<EncryptAttribute>() != null && p.PropertyType == typeof(string)))
                .ToArray());

        private static bool IsComplex(Type type)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            return !(t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime)
                     || t == typeof(DateTimeOffset) || t == typeof(TimeSpan) || t == typeof(Guid));
        }

        private static Type? ElementType(Type type)
        {
            if (type.IsArray) return type.GetElementType();
            var enumerable = type.GetInterfaces().Concat(new[] { type })
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return enumerable?.GetGenericArguments()[0];
        }

        private static Type? DictionaryValueType(Type type)
        {
            var dictionary = type.GetInterfaces().Concat(new[] { type })
                .FirstOrDefault(i => i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)));
            if (dictionary == null || dictionary.GetGenericArguments()[0] != typeof(string)) return null;
            return dictionary.GetGenericArguments()[1];
        }

        private sealed class PropertyMap
        {
            public PropertyMap(string jsonName, Type type, bool encrypt)
            {
                JsonName = jsonName;
                Type = type;
                Encrypt = encrypt;
            }

            public string JsonName { get; }

            public Type Type { get; }

            public bool Encrypt { get; }
        }
    }
}
