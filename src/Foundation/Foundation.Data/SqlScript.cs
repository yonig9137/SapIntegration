using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Foundation.Data
{
    /// <summary>Helpers for T-SQL scripts.</summary>
    public static class SqlScript
    {
        // A line that contains only GO (optionally with a repeat count, which is not supported and rejected).
        private static readonly Regex GoLine = new Regex(@"^\s*GO\s*(\d+)?\s*(--.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// Splits a script on <c>GO</c> lines, the way SSMS does. Lines inside block comments or string literals are not
        /// treated as separators. Empty batches are dropped.
        /// </summary>
        public static IReadOnlyList<string> SplitBatches(string script)
        {
            var batches = new List<string>();
            if (string.IsNullOrWhiteSpace(script)) return batches;

            var current = new StringBuilder();
            var inBlockComment = false;
            var inString = false;

            foreach (var rawLine in script.Replace("\r\n", "\n").Split('\n'))
            {
                if (!inBlockComment && !inString)
                {
                    var match = GoLine.Match(rawLine);
                    if (match.Success)
                    {
                        if (match.Groups[1].Success)
                            throw new NotSupportedException("'GO <count>' is not supported in scripts.");
                        Flush(current, batches);
                        continue;
                    }
                }

                TrackState(rawLine, ref inBlockComment, ref inString);
                current.Append(rawLine).Append('\n');
            }

            Flush(current, batches);
            return batches;
        }

        private static void Flush(StringBuilder current, List<string> batches)
        {
            var text = current.ToString().Trim();
            if (text.Length > 0) batches.Add(text);
            current.Clear();
        }

        // Tracks whether the end of the line is inside a /* */ comment or a '...' string literal.
        private static void TrackState(string line, ref bool inBlockComment, ref bool inString)
        {
            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                var next = i + 1 < line.Length ? line[i + 1] : '\0';

                if (inBlockComment)
                {
                    if (c == '*' && next == '/') { inBlockComment = false; i++; }
                    continue;
                }

                if (inString)
                {
                    if (c == '\'')
                    {
                        if (next == '\'') i++;        // escaped quote
                        else inString = false;
                    }
                    continue;
                }

                if (c == '-' && next == '-') return;  // rest of line is a comment
                if (c == '/' && next == '*') { inBlockComment = true; i++; continue; }
                if (c == '\'') inString = true;
            }
        }
    }
}
