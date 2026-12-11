#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace GVFS.Common.Git
{
    internal sealed class GitConfigSnapshot
    {
        internal static readonly GitConfigSnapshot Empty = new GitConfigSnapshot(
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));

        private readonly Dictionary<string, IReadOnlyList<string?>> _values;

        internal GitConfigSnapshot(IEnumerable<KeyValuePair<string, string?>> values)
        {
            this._values = new Dictionary<string, IReadOnlyList<string?>>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string?> value in values)
            {
                this._values.Add(value.Key, Array.AsReadOnly(new[] { value.Value }));
            }
        }

        private GitConfigSnapshot(Dictionary<string, IReadOnlyList<string?>> values)
        {
            this._values = values;
        }

        internal static GitConfigSnapshot FromEntries(Dictionary<string, List<string>> entries)
        {
            Dictionary<string, IReadOnlyList<string?>> values =
                new Dictionary<string, IReadOnlyList<string?>>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<string>> entry in entries)
            {
                if (entry.Value.Count > 0)
                {
                    values.Add(entry.Key, Array.AsReadOnly(entry.Value.ToArray()));
                }
            }

            return new GitConfigSnapshot(values);
        }

        internal IReadOnlyList<string?> GetValues(string name)
        {
            return this._values.TryGetValue(name, out IReadOnlyList<string?>? values)
                ? values
                : Array.Empty<string?>();
        }

        internal bool TryGetValue(string name, out string? value)
        {
            if (this._values.TryGetValue(name, out IReadOnlyList<string?>? values))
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

        internal static string CreateGitPattern(IEnumerable<string> names)
        {
            string[] escaped = names.Select(name => NormalizeName(name).Replace(".", "\\.")).ToArray();
            return "^(" + string.Join("|", escaped) + ")$";
        }

        private static string NormalizeName(string name)
        {
            if (string.IsNullOrEmpty(name) || !System.Text.RegularExpressions.Regex.IsMatch(
                name, @"\A[A-Za-z0-9-]+\.[A-Za-z][A-Za-z0-9-]*\z",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            {
                throw new ArgumentException("Only two-part Git configuration keys are supported.", nameof(name));
            }

            return name.ToLowerInvariant();
        }
    }
}
