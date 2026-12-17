#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;

namespace GVFS.Common.Git
{
    /// <summary>
    /// Applies the Git configuration that the environment supplies or selects, as git.exe does.
    /// <list type="bullet">
    /// <item>libgit2 opens the repository with GIT_REPOSITORY_OPEN_FROM_ENV, so it reads the files that
    /// GIT_CONFIG_GLOBAL, GIT_CONFIG_SYSTEM, and GIT_CONFIG_NOSYSTEM select.
    /// <see cref="GetLevelsGitDoesNotRead"/> removes the files that libgit2 still reads and git.exe does not.</item>
    /// <item><see cref="TryGetEntries"/> parses GIT_CONFIG_COUNT, GIT_CONFIG_KEY_n, GIT_CONFIG_VALUE_n,
    /// and GIT_CONFIG_PARAMETERS, which libgit2 ignores. These entries come after the entries of all files.</item>
    /// <item><see cref="RequiresGit"/> identifies the environments that only git.exe can read.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// This file does not depend on <see cref="GitProcess"/>, so that GVFS.Hooks can link it.
    /// <para>
    /// libgit2 also ignores GIT_DIR, but GIT_DIR does not select git.exe. Git exports GIT_DIR to hooks
    /// in linked worktrees, so GVFS processes that hooks start often inherit it. GVFS reads a
    /// repository through an explicit path, which GIT_DIR does not change. Without a repository
    /// path, git.exe can read the local config of the repository that GIT_DIR names. That repository
    /// is not related to the read, so libgit2 reads only the global and system config.
    /// </para>
    /// </remarks>
    internal static class GitConfigEnvironment
    {
        internal const string ConfigVariable = "GIT_CONFIG";
        internal const string CountVariable = "GIT_CONFIG_COUNT";
        internal const string ParametersVariable = "GIT_CONFIG_PARAMETERS";
        internal const string GlobalVariable = "GIT_CONFIG_GLOBAL";
        internal const string SystemVariable = "GIT_CONFIG_SYSTEM";
        internal const string NoSystemVariable = "GIT_CONFIG_NOSYSTEM";
        internal const string CommonDirVariable = "GIT_COMMON_DIR";

        // libgit2 config levels (git_config_level_t).
        internal const int ProgramDataLevel = 1;
        internal const int SystemLevel = 2;
        internal const int XdgLevel = 3;
        internal const int GlobalLevel = 4;

        // git.exe on Windows opens "/dev/null" as the NUL device. libgit2 opens it as a path on the
        // current drive.
        internal const string NullDevice = "/dev/null";

        /// <summary>
        /// True when libgit2 cannot select the config files that git.exe reads:
        /// <list type="bullet">
        /// <item>GIT_CONFIG is set. <c>git config</c> then reads only that file.</item>
        /// <item>GIT_CONFIG_GLOBAL or GIT_CONFIG_SYSTEM is empty, is a relative path, or names a
        /// directory. git.exe resolves a relative path from the top of the working tree, and libgit2
        /// from the current directory. git.exe fails for a directory, and libgit2 ignores it.</item>
        /// <item>GIT_CONFIG_NOSYSTEM is not a boolean. git.exe fails, and libgit2 reads the system file.</item>
        /// <item>GIT_COMMON_DIR is a relative path, for the same reason as a relative config path.</item>
        /// </list>
        /// </summary>
        internal static bool RequiresGit(IDictionary environment)
        {
            Dictionary<string, string> variables = GetConfigVariables(environment);
            if (variables.ContainsKey(ConfigVariable))
            {
                return true;
            }

            if (variables.TryGetValue(GlobalVariable, out string? global) && !LibGit2CanSelectPath(global))
            {
                return true;
            }

            if (variables.TryGetValue(CommonDirVariable, out string? commonDir) && !System.IO.Path.IsPathFullyQualified(commonDir))
            {
                return true;
            }

            bool noSystem = false;
            if (variables.TryGetValue(NoSystemVariable, out string? noSystemValue) && !TryParseBool(noSystemValue, out noSystem))
            {
                return true;
            }

            return !noSystem && variables.TryGetValue(SystemVariable, out string? system) && !LibGit2CanSelectPath(system);
        }

        /// <summary>
        /// True when <paramref name="entries"/> has an include directive. git.exe reads the file that
        /// it names, or fails for a relative path. libgit2 cannot read it.
        /// </summary>
        internal static bool HasInclude(IReadOnlyList<KeyValuePair<string, string?>> entries)
        {
            foreach (KeyValuePair<string, string?> entry in entries)
            {
                if (entry.Key == "include.path" ||
                    (entry.Key.StartsWith("includeif.", StringComparison.Ordinal) && entry.Key.EndsWith(".path", StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Returns a bit for each libgit2 config level (1 &lt;&lt; level) that libgit2 reads and git.exe
        /// does not, when libgit2 opens the repository with GIT_REPOSITORY_OPEN_FROM_ENV:
        /// <list type="bullet">
        /// <item>ProgramData. Git for Windows 2.24 and later does not read C:\ProgramData\Git\config.</item>
        /// <item>XDG when GIT_CONFIG_GLOBAL is set. git.exe then reads only that file as global config.</item>
        /// <item>Global or system when its variable is /dev/null.</item>
        /// </list>
        /// Includes have the level of the file that includes them.
        /// </summary>
        internal static int GetLevelsGitDoesNotRead(IDictionary environment)
        {
            Dictionary<string, string> variables = GetConfigVariables(environment);
            int levels = 1 << ProgramDataLevel;
            if (variables.TryGetValue(GlobalVariable, out string? global))
            {
                levels |= 1 << XdgLevel;
                if (global == NullDevice)
                {
                    levels |= 1 << GlobalLevel;
                }
            }

            if (variables.TryGetValue(SystemVariable, out string? system) && system == NullDevice)
            {
                levels |= 1 << SystemLevel;
            }

            return levels;
        }

        /// <summary>
        /// Reads the GIT_CONFIG_GLOBAL, GIT_CONFIG_SYSTEM, and GIT_CONFIG_NOSYSTEM variables that select files.
        /// <paramref name="global"/> and <paramref name="system"/> are null when their variable is not set.
        /// </summary>
        internal static void GetFileSelection(IDictionary environment, out string? global, out string? system, out bool noSystem)
        {
            Dictionary<string, string> variables = GetConfigVariables(environment);
            variables.TryGetValue(GlobalVariable, out global);
            variables.TryGetValue(SystemVariable, out system);
            noSystem = variables.TryGetValue(NoSystemVariable, out string? noSystemValue) &&
                TryParseBool(noSystemValue, out bool parsed) &&
                parsed;
        }

        /// <summary>
        /// Parses the configuration that git.exe reads from GIT_CONFIG_COUNT, GIT_CONFIG_KEY_n,
        /// GIT_CONFIG_VALUE_n, and GIT_CONFIG_PARAMETERS, in git.exe order. Each name is normalized
        /// as Git does. A null value is a key without a value. Returns false with git.exe's error
        /// when git.exe fails to parse the configuration.
        /// </summary>
        internal static bool TryGetEntries(IDictionary environment, out List<KeyValuePair<string, string?>> entries, out string? error)
        {
            entries = new List<KeyValuePair<string, string?>>();
            Dictionary<string, string> variables = GetConfigVariables(environment);
            if ((variables.TryGetValue(CountVariable, out string? count) && !TryAddCountEntries(variables, count, entries, out error)) ||
                (variables.TryGetValue(ParametersVariable, out string? parameters) && !TryAddParameterEntries(parameters, entries, out error)))
            {
                error = "Unable to parse command-line config: " + error;
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Adds the values of <paramref name="overlay"/> to <paramref name="entries"/> for each of
        /// <paramref name="names"/>. <paramref name="names"/> must be normalized.
        /// </summary>
        internal static Dictionary<string, List<string>> Append(
            Dictionary<string, List<string>> entries,
            IReadOnlyList<KeyValuePair<string, string?>> overlay,
            string[] names)
        {
            if (overlay.Count == 0)
            {
                return entries;
            }

            HashSet<string> requested = new HashSet<string>(names, StringComparer.Ordinal);
            foreach (KeyValuePair<string, string?> entry in overlay)
            {
                if (!requested.Contains(entry.Key))
                {
                    continue;
                }

                if (!entries.TryGetValue(entry.Key, out List<string>? values))
                {
                    values = new List<string>();
                    entries.Add(entry.Key, values);
                }

                values.Add(entry.Value!);
            }

            return entries;
        }

        /// <summary>
        /// Parses a boolean environment value as git.exe and libgit2 do. Both accept true, yes, on,
        /// false, no, off, an empty value, and an integer.
        /// </summary>
        internal static bool TryParseBool(string value, out bool result)
        {
            result = false;
            if (value.Length == 0 ||
                value.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("no", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("on", StringComparison.OrdinalIgnoreCase))
            {
                result = true;
                return true;
            }

            if (GitConfigHelper.TryParseInt64(value, out long number) && number >= int.MinValue && number <= int.MaxValue)
            {
                result = number != 0;
                return true;
            }

            return false;
        }

        /// <summary>
        /// True for a path that libgit2 opens as git.exe does: /dev/null, or a fully qualified path
        /// that is not a directory or a DOS device. git.exe fails for a directory and a device such as
        /// C:\NUL, and libgit2 reads neither as a file.
        /// </summary>
        private static bool LibGit2CanSelectPath(string path)
        {
            return path == NullDevice ||
                (path.Length > 0 &&
                 System.IO.Path.IsPathFullyQualified(path) &&
                 !path.StartsWith(@"\\.\", StringComparison.Ordinal) &&
                 !path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                 !IsDosDeviceName(System.IO.Path.GetFileName(path)) &&
                 !System.IO.Directory.Exists(path));
        }

        private static bool IsDosDeviceName(string fileName)
        {
            int extension = fileName.IndexOf('.');
            string name = (extension < 0 ? fileName : fileName.Substring(0, extension)).TrimEnd(' ');
            switch (name.ToUpperInvariant())
            {
                case "CON":
                case "PRN":
                case "AUX":
                case "NUL":
                    return true;
            }

            return name.Length == 4 &&
                (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                name[3] >= '1' && name[3] <= '9';
        }

        /// <summary>
        /// Returns the GIT_CONFIG* variables and GIT_COMMON_DIR. Windows compares variable names
        /// without regard to case.
        /// </summary>
        private static Dictionary<string, string> GetConfigVariables(IDictionary environment)
        {
            ArgumentNullException.ThrowIfNull(environment);
            Dictionary<string, string> variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry variable in environment)
            {
                if (variable.Key is string name &&
                    (name.StartsWith(ConfigVariable, StringComparison.OrdinalIgnoreCase) ||
                     name.Equals(CommonDirVariable, StringComparison.OrdinalIgnoreCase)) &&
                    !variables.ContainsKey(name))
                {
                    variables.Add(name, variable.Value as string ?? string.Empty);
                }
            }

            return variables;
        }

        /// <summary>
        /// Mirrors the GIT_CONFIG_COUNT loop of git_config_from_parameters. Git parses the count
        /// with strtoul, whose unsigned long has 32 bits on Windows.
        /// </summary>
        private static bool TryAddCountEntries(
            Dictionary<string, string> variables,
            string countText,
            List<KeyValuePair<string, string?>> entries,
            out string? error)
        {
            if (!TryParseUnsignedLong(countText, out uint count))
            {
                error = "bogus count in " + CountVariable;
                return false;
            }

            if (count > int.MaxValue)
            {
                error = "too many entries in " + CountVariable;
                return false;
            }

            for (uint i = 0; i < count; ++i)
            {
                string keyVariable = "GIT_CONFIG_KEY_" + i;
                if (!variables.TryGetValue(keyVariable, out string? key))
                {
                    error = "missing config key " + keyVariable;
                    return false;
                }

                string valueVariable = "GIT_CONFIG_VALUE_" + i;
                if (!variables.TryGetValue(valueVariable, out string? value))
                {
                    error = "missing config value " + valueVariable;
                    return false;
                }

                if (!TryAddPair(key, value, entries, out error))
                {
                    return false;
                }
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Mirrors strtoul(text, &amp;end, 10) followed by a check that <c>*end</c> is the end of the
        /// text. Leading white space and a sign are allowed. An empty text is zero.
        /// </summary>
        private static bool TryParseUnsignedLong(string text, out uint value)
        {
            value = 0;
            int index = 0;
            while (index < text.Length && IsCSpace(text[index]))
            {
                ++index;
            }

            bool negative = false;
            if (index < text.Length && (text[index] == '+' || text[index] == '-'))
            {
                negative = text[index] == '-';
                ++index;
            }

            int firstDigit = index;
            ulong number = 0;
            bool overflow = false;
            while (index < text.Length && text[index] >= '0' && text[index] <= '9')
            {
                number = (number * 10) + (ulong)(text[index] - '0');
                if (number > uint.MaxValue)
                {
                    overflow = true;
                    number = uint.MaxValue;
                }

                ++index;
            }

            if (index == firstDigit)
            {
                // strtoul sets end to the start of the text when it finds no digits.
                return text.Length == 0;
            }

            if (index != text.Length)
            {
                return false;
            }

            value = overflow ? uint.MaxValue : negative ? unchecked((uint)-(long)number) : (uint)number;
            return true;
        }

        /// <summary>
        /// Mirrors parse_config_env_list in Git's config.c. Entries are separated by white space.
        /// Each entry is "'key'='value'", "'key'=" (no value), or the old form "'key=value'" or "'key'".
        /// </summary>
        private static bool TryAddParameterEntries(string parameters, List<KeyValuePair<string, string?>> entries, out string? error)
        {
            const string BogusFormat = "bogus format in " + ParametersVariable;

            // -1 is the end of the text after a quoted string, like Git's NULL "next" pointer.
            int position = 0;
            while (position >= 0 && position < parameters.Length)
            {
                if (!TrySqDequoteStep(parameters, ref position, out string key))
                {
                    error = BogusFormat;
                    return false;
                }

                if (position < 0 || IsSpace(parameters[position]))
                {
                    if (!TryAddParameter(key, entries, out error))
                    {
                        return false;
                    }
                }
                else if (parameters[position] == '=')
                {
                    ++position;
                    string? value;
                    if (position < parameters.Length && parameters[position] == '\'')
                    {
                        if (!TrySqDequoteStep(parameters, ref position, out string quotedValue) ||
                            (position >= 0 && !IsSpace(parameters[position])))
                        {
                            error = BogusFormat;
                            return false;
                        }

                        value = quotedValue;
                    }
                    else if (position >= parameters.Length || IsSpace(parameters[position]))
                    {
                        value = null;
                    }
                    else
                    {
                        error = BogusFormat;
                        return false;
                    }

                    if (!TryAddPair(key, value, entries, out error))
                    {
                        return false;
                    }
                }
                else
                {
                    error = BogusFormat;
                    return false;
                }

                if (position >= 0)
                {
                    while (position < parameters.Length && IsSpace(parameters[position]))
                    {
                        ++position;
                    }
                }
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Mirrors git_config_parse_parameter: the text before the first '=' is the key, and a text
        /// without '=' is a key without a value.
        /// </summary>
        private static bool TryAddParameter(string text, List<KeyValuePair<string, string?>> entries, out string? error)
        {
            int separator = text.IndexOf('=');
            string key = separator < 0 ? text : text.Substring(0, separator);
            string? value = separator < 0 ? null : text.Substring(separator + 1);
            if (key.Length == 0)
            {
                // git.exe also prints the value. The value can be a secret, so this error omits it.
                error = "bogus config parameter without a key";
                return false;
            }

            return TryAddPair(key, value, entries, out error);
        }

        /// <summary>
        /// Mirrors config_parse_pair and git_config_parse_key in Git's config.c. The section and the
        /// variable name contain ASCII letters, digits, and '-', and the variable name starts with a
        /// letter. Git lowercases both. The subsection keeps its case and cannot contain a line break.
        /// </summary>
        private static bool TryAddPair(string key, string? value, List<KeyValuePair<string, string?>> entries, out string? error)
        {
            if (key.Length == 0)
            {
                error = "empty config key";
                return false;
            }

            int lastDot = key.LastIndexOf('.');
            if (lastDot <= 0)
            {
                error = "key does not contain a section: " + GitConfigReadRetry.GetTraceableConfigName(key);
                return false;
            }

            if (lastDot == key.Length - 1)
            {
                error = "key does not contain variable name: " + GitConfigReadRetry.GetTraceableConfigName(key);
                return false;
            }

            StringBuilder normalized = new StringBuilder(key.Length);
            bool afterFirstDot = false;
            for (int i = 0; i < key.Length; ++i)
            {
                char character = key[i];
                if (character == '.')
                {
                    afterFirstDot = true;
                }

                if (!afterFirstDot || i > lastDot)
                {
                    if (!IsKeyCharacter(character) || (i == lastDot + 1 && !char.IsAsciiLetter(character)))
                    {
                        error = "invalid key: " + GitConfigReadRetry.GetTraceableConfigName(key);
                        return false;
                    }

                    character = char.ToLowerInvariant(character);
                }
                else if (character == '\n')
                {
                    error = "invalid key (newline): " + GitConfigReadRetry.GetTraceableConfigName(key);
                    return false;
                }

                normalized.Append(character);
            }

            entries.Add(new KeyValuePair<string, string?>(normalized.ToString(), value));
            error = null;
            return true;
        }

        /// <summary>
        /// Mirrors sq_dequote_step in Git's quote.c. Reads one single-quoted string at
        /// <paramref name="position"/>. Outside the quotes, \' and \! are allowed only between two
        /// quoted parts. On return, <paramref name="position"/> is the index after the string, or -1
        /// when the string ends the text.
        /// </summary>
        private static bool TrySqDequoteStep(string text, ref int position, out string value)
        {
            value = string.Empty;
            if (position >= text.Length || text[position] != '\'')
            {
                return false;
            }

            StringBuilder dequoted = new StringBuilder();
            int source = position;
            while (true)
            {
                ++source;
                if (source >= text.Length)
                {
                    return false;
                }

                char character = text[source];
                if (character != '\'')
                {
                    dequoted.Append(character);
                    continue;
                }

                ++source;
                if (source >= text.Length)
                {
                    position = -1;
                    value = dequoted.ToString();
                    return true;
                }

                if (text[source] == '\\' &&
                    source + 2 < text.Length &&
                    (text[source + 1] == '\'' || text[source + 1] == '!') &&
                    text[source + 2] == '\'')
                {
                    dequoted.Append(text[source + 1]);
                    source += 2;
                    continue;
                }

                position = source;
                value = dequoted.ToString();
                return true;
            }
        }

        private static bool IsKeyCharacter(char character)
        {
            return char.IsAsciiLetterOrDigit(character) || character == '-';
        }

        // Git replaces isspace with its own table: space, \t, \n, and \r.
        private static bool IsSpace(char character)
        {
            return character == ' ' || character == '\t' || character == '\n' || character == '\r';
        }

        // The C library isspace that strtoul uses also accepts \v and \f.
        private static bool IsCSpace(char character)
        {
            return character == ' ' || (character >= '\t' && character <= '\r');
        }
    }
}
