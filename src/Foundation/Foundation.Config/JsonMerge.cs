using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace Foundation.Config
{
    /// <summary>
    /// Layered inheritance for settings: each layer only states what differs from the layer below.
    /// Objects merge property by property (recursively); values and arrays replace; <c>null</c> in an upper layer means
    /// "not set here" and is ignored.
    /// </summary>
    public static class JsonMerge
    {
        /// <summary>Returns a new object: <paramref name="lower"/> overridden by <paramref name="upper"/>. Inputs are not changed.</summary>
        public static JsonObject Merge(JsonObject? lower, JsonObject? upper)
        {
            var result = lower == null ? new JsonObject(ConfigJson.NodeOptions) : (JsonObject)lower.DeepClone();
            if (upper != null) MergeInto(result, upper);
            return result;
        }

        private static void MergeInto(JsonObject target, JsonObject upper)
        {
            foreach (var pair in upper)
            {
                if (pair.Value == null) continue;

                // Property names compare case-insensitively, like the deserializer.
                var existingKey = target.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, pair.Key, StringComparison.OrdinalIgnoreCase));

                if (pair.Value is JsonObject upperObject && existingKey != null && target[existingKey] is JsonObject lowerObject)
                {
                    MergeInto(lowerObject, upperObject);
                    continue;
                }

                if (existingKey != null) target.Remove(existingKey);
                target[pair.Key] = pair.Value.DeepClone();
            }
        }
    }
}
