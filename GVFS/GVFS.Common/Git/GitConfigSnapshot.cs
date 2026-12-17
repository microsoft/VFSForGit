#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace GVFS.Common.Git
{
    /// <summary>
    /// The values of a set of Git configuration keys, in Git order. A key without a value
    /// (a line without '=') has a null value. Keys follow Git's rules: the section and the
    /// variable name are case-insensitive, and the subsection is case-sensitive.
    /// </summary>
    internal sealed class GitConfigSnapshot
    {
        internal static readonly GitConfigSnapshot Empty = new GitConfigSnapshot(
            new Dictionary<string, string?>(StringComparer.Ordinal));

        private readonly Dictionary<string, IReadOnlyList<string?>> _values;

        internal GitConfigSnapshot(IEnumerable<KeyValuePair<string, string?>> values)
        {
            this._values = new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string?> value in values)
            {
                this._values.Add(NormalizeName(value.Key), Array.AsReadOnly(new[] { value.Value }));
            }
        }

        private GitConfigSnapshot(Dictionary<string, IReadOnlyList<string?>> values)
        {
            this._values = values;
        }

        /// <summary>The normalized names of the keys that have at least one value.</summary>
        internal IEnumerable<string> Names => this._values.Keys;

        internal static GitConfigSnapshot FromEntries(Dictionary<string, List<string>> entries)
        {
            Dictionary<string, IReadOnlyList<string?>> values =
                new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<string>> entry in entries)
            {
                if (entry.Value.Count > 0)
                {
                    values.Add(NormalizeName(entry.Key), Array.AsReadOnly(entry.Value.ToArray()));
                }
            }

            return new GitConfigSnapshot(values);
        }

        /// <summary>
        /// Creates a snapshot from a level or file listing, whose names Git already normalized. Git
        /// accepts some names that <see cref="NormalizeName"/> rejects, for example ".foo.z" from a
        /// "[.foo]" section. Such a name stays as listed, so that it cannot fail the listing. A lookup
        /// cannot match it.
        /// </summary>
        internal static GitConfigSnapshot FromListing(Dictionary<string, List<string>> entries)
        {
            Dictionary<string, List<string?>> merged = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<string>> entry in entries)
            {
                string name = TryNormalizeName(entry.Key, out string normalized) ? normalized : entry.Key;
                if (!merged.TryGetValue(name, out List<string?>? values))
                {
                    values = new List<string?>();
                    merged.Add(name, values);
                }

                values.AddRange(entry.Value);
            }

            Dictionary<string, IReadOnlyList<string?>> snapshot = new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<string?>> entry in merged)
            {
                if (entry.Value.Count > 0)
                {
                    snapshot.Add(entry.Key, entry.Value.AsReadOnly());
                }
            }

            return new GitConfigSnapshot(snapshot);
        }

        internal IReadOnlyList<string?> GetValues(string name)
        {
            return TryNormalizeName(name, out string normalized) &&
                this._values.TryGetValue(normalized, out IReadOnlyList<string?>? values)
                ? values
                : Array.Empty<string?>();
        }

        internal bool TryGetValue(string name, out string? value)
        {
            if (TryNormalizeName(name, out string normalized) &&
                this._values.TryGetValue(normalized, out IReadOnlyList<string?>? values))
            {
                value = values[values.Count - 1];
                return true;
            }

            value = null;
            return false;
        }

        internal bool ReadString(string name, out string? value, out string? error)
        {
            this.TryGetValue(name, out value);
            error = null;
            return true;
        }

        internal bool TryGetBool(string name, out bool? value, out string? error)
        {
            value = null;
            error = null;
            if (!this.TryGetValue(name, out string? raw))
            {
                return true;
            }

            if (raw == null ||
                raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("on", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }

            if (raw.Length == 0 ||
                raw.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("no", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }

            if (GitConfigHelper.TryParseInt64(raw, out long number) && number >= int.MinValue && number <= int.MaxValue)
            {
                value = number != 0;
                return true;
            }

            error = $"Invalid boolean value for '{name}'.";
            return false;
        }

        /// <summary>
        /// Returns the normalized, distinct names. Throws <see cref="ArgumentException"/> for a
        /// name that is not a valid Git configuration key.
        /// </summary>
        internal static string[] NormalizeNames(IEnumerable<string> names)
        {
            ArgumentNullException.ThrowIfNull(names);
            return names.Select(NormalizeName).Distinct(StringComparer.Ordinal).ToArray();
        }

        /// <summary>
        /// Creates the POSIX extended regular expression that <c>git config --get-regexp</c>
        /// matches against Git's normalized key names.
        /// </summary>
        internal static string CreateGitPattern(IEnumerable<string> names)
        {
            string[] escaped = names.Select(name => EscapeExtendedRegex(NormalizeName(name))).ToArray();
            return "^(" + string.Join("|", escaped) + ")$";
        }

        /// <summary>
        /// Normalizes a key as Git does: "section.key" or "section.subsection.key". The section and
        /// the key are lowercase. The subsection keeps its case, can be empty, and can contain any
        /// character except a line feed or NUL.
        /// </summary>
        internal static string NormalizeName(string name)
        {
            if (!TryNormalizeName(name, out string normalized))
            {
                throw new ArgumentException("The name is not a valid Git configuration key.", nameof(name));
            }

            return normalized;
        }

        private static bool TryNormalizeName(string name, out string normalized)
        {
            normalized = string.Empty;
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            int firstDot = name.IndexOf('.');
            int lastDot = name.LastIndexOf('.');
            if (firstDot <= 0 || lastDot == name.Length - 1)
            {
                return false;
            }

            string section = name.Substring(0, firstDot);
            string key = name.Substring(lastDot + 1);
            if (!IsSectionName(section) || !IsKeyName(key))
            {
                return false;
            }

            if (firstDot == lastDot)
            {
                normalized = section.ToLowerInvariant() + "." + key.ToLowerInvariant();
                return true;
            }

            string subsection = name.Substring(firstDot + 1, lastDot - firstDot - 1);
            if (subsection.IndexOfAny(new[] { '\n', '\0' }) >= 0)
            {
                return false;
            }

            normalized = section.ToLowerInvariant() + "." + subsection + "." + key.ToLowerInvariant();
            return true;
        }

        private static bool IsSectionName(string section)
        {
            return section.All(character => IsAsciiLetterOrDigit(character) || character == '-');
        }

        /// <summary>
        /// True for a non-empty config variable name: an ASCII letter, then ASCII letters, digits, or '-'.
        /// </summary>
        internal static bool IsKeyName(string key)
        {
            return key.Length > 0 && char.IsAsciiLetter(key[0]) && key.All(character => IsAsciiLetterOrDigit(character) || character == '-');
        }

        private static bool IsAsciiLetterOrDigit(char character)
        {
            return char.IsAsciiLetter(character) || char.IsAsciiDigit(character);
        }

        private static string EscapeExtendedRegex(string text)
        {
            System.Text.StringBuilder escaped = new System.Text.StringBuilder(text.Length * 2);
            foreach (char character in text)
            {
                if ("\\.^$|()[]{}*+?".IndexOf(character) >= 0)
                {
                    escaped.Append('\\');
                }

                escaped.Append(character);
            }

            return escaped.ToString();
        }
    }
}
