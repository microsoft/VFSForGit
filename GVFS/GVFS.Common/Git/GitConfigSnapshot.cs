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

        internal static string[] GetNames(IEnumerable<GitConfigOptionsRegistration> registrations)
        {
            return registrations.SelectMany(registration => registration.Names)
                .Select(NormalizeName)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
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
        /// the key are lowercase. The subsection keeps its case and can contain any character except
        /// a line break or NUL.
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
            if (firstDot <= 0 || lastDot == name.Length - 1 || lastDot - firstDot == 1)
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
            if (subsection.IndexOfAny(new[] { '\n', '\r', '\0' }) >= 0)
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

        private static bool IsKeyName(string key)
        {
            return char.IsAsciiLetter(key[0]) && key.All(character => IsAsciiLetterOrDigit(character) || character == '-');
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
