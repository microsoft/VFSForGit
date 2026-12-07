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

            int index = 0;
            while (index < raw.Length && " \t\r\n\v\f".Contains(raw[index]))
            {
                ++index;
            }

            bool negative = index < raw.Length && raw[index] == '-';
            if (index < raw.Length && (raw[index] == '+' || raw[index] == '-'))
            {
                ++index;
            }

            int radix = 10;
            if (index < raw.Length && raw[index] == '0')
            {
                radix = 8;
                if (index + 1 < raw.Length && (raw[index + 1] == 'x' || raw[index + 1] == 'X'))
                {
                    radix = 16;
                    index += 2;
                }
            }

            int firstDigit = index;
            long number = 0;
            long limit = negative ? 2147483648L : int.MaxValue;
            while (index < raw.Length)
            {
                char character = raw[index];
                int digit = character >= '0' && character <= '9' ? character - '0' :
                    character >= 'a' && character <= 'f' ? character - 'a' + 10 :
                    character >= 'A' && character <= 'F' ? character - 'A' + 10 : -1;
                if (digit < 0 || digit >= radix)
                {
                    break;
                }

                if (number > (limit - digit) / radix)
                {
                    break;
                }

                number = (number * radix) + digit;
                ++index;
            }

            bool hasDigits = index > firstDigit;
            long scale = 1;
            if (index == raw.Length - 1)
            {
                switch (raw[index])
                {
                    case 'k':
                    case 'K':
                        scale = 1024;
                        ++index;
                        break;
                    case 'm':
                    case 'M':
                        scale = 1024 * 1024;
                        ++index;
                        break;
                    case 'g':
                    case 'G':
                        scale = 1024 * 1024 * 1024;
                        ++index;
                        break;
                }
            }

            if (hasDigits && index == raw.Length && number <= limit / scale)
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
