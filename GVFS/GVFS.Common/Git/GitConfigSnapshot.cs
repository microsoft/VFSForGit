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

        private readonly Dictionary<string, string?> _values;

        internal GitConfigSnapshot(IEnumerable<KeyValuePair<string, string?>> values)
        {
            this._values = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
        }

        internal bool TryGetValue(string name, out string? value)
        {
            return this._values.TryGetValue(name, out value);
        }

        internal bool ReadString(string name, out string? value, out string? error)
        {
            this.TryGetValue(name, out value);
            error = null;
            return true;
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
