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
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        internal static string CreateGitPattern(IEnumerable<string> names)
        {
            string[] escaped = names.Select(name =>
                System.Text.RegularExpressions.Regex.Escape(name)).ToArray();
            return "^(" + string.Join("|", escaped) + ")$";
        }
    }
}
