using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Foundation.Data
{
    /// <summary>
    /// Validation and quoting of SQL identifiers (table, column, schema names).
    /// Identifiers can never be passed as parameters, so every identifier that reaches SQL text goes through here.
    /// Only letters, digits and underscore are allowed, optionally as <c>schema.name</c>.
    /// </summary>
    public static class SqlIdentifier
    {
        private static readonly Regex Part = new Regex("^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>True when <paramref name="name"/> is a safe one- or two-part identifier.</summary>
        public static bool IsValid(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var parts = name!.Split('.');
            if (parts.Length > 2) return false;
            return parts.All(p => Part.IsMatch(p));
        }

        /// <summary>Validates and returns the identifier quoted with brackets, e.g. <c>[dbo].[GRN_ITN_Config]</c>.</summary>
        /// <exception cref="ArgumentException">The name contains anything other than letters, digits, underscore and one dot.</exception>
        public static string Quote(string name)
        {
            if (!IsValid(name))
                throw new ArgumentException($"Invalid SQL identifier '{name}'. Only letters, digits and underscore are allowed (optionally schema.name).", nameof(name));
            return string.Join(".", name.Split('.').Select(p => "[" + p + "]"));
        }
    }
}
