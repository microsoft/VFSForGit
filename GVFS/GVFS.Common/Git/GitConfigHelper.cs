using System;
using System.Collections.Generic;

namespace GVFS.Common.Git
{
    /// <summary>
    /// Helper methods for reading Git config files and parsing config values.
    /// </summary>
    public static class GitConfigHelper
    {
        internal static bool TryParseInt64(string raw, out long value)
        {
            value = 0;
            if (string.IsNullOrEmpty(raw))
            {
                return false;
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
            ulong number = 0;
            ulong limit = negative ? (ulong)long.MaxValue + 1 : long.MaxValue;
            while (index < raw.Length)
            {
                char character = raw[index];
                int digit = character >= '0' && character <= '9' ? character - '0' :
                    character >= 'a' && character <= 'f' ? character - 'a' + 10 :
                    character >= 'A' && character <= 'F' ? character - 'A' + 10 : -1;
                if (digit < 0 || digit >= radix || number > (limit - (ulong)digit) / (ulong)radix)
                {
                    break;
                }

                number = (number * (ulong)radix) + (ulong)digit;
                ++index;
            }

            bool hasDigits = index > firstDigit;
            ulong scale = 1;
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

            if (!hasDigits || index != raw.Length || number > limit / scale)
            {
                return false;
            }

            number *= scale;
            value = negative
                ? (number == (ulong)long.MaxValue + 1 ? long.MinValue : -(long)number)
                : (long)number;
            return true;
        }

        /// <summary>
        /// Sanitizes lines read from Git config files:
        /// - Removes leading and trailing whitespace
        /// - Removes comments
        /// </summary>
        /// <param name="fileLine">Input line from config file</param>
        /// <param name="sanitizedLine">Sanitized config file line</param>
        /// <returns>true if sanitizedLine has content, false if there is no content left after sanitizing</returns>
        public static bool TrySanitizeConfigFileLine(string fileLine, out string sanitizedLine)
        {
            sanitizedLine = fileLine;
            int commentIndex = sanitizedLine.IndexOf(GVFSConstants.GitCommentSign);
            if (commentIndex >= 0)
            {
                sanitizedLine = sanitizedLine.Substring(0, commentIndex);
            }

            sanitizedLine = sanitizedLine.Trim();

            return !string.IsNullOrWhiteSpace(sanitizedLine);
        }

        /// <summary>
        /// Parses an integer setting. A null or blank value selects <paramref name="defaultValue"/>.
        /// </summary>
        public static bool TryParseIntSetting(string configName, string valueString, int defaultValue, int minValue, out int value, out string error)
        {
            value = defaultValue;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(valueString))
            {
                return true;
            }

            if (!int.TryParse(valueString, out value))
            {
                error = string.Format("Misconfigured config setting {0}, could not parse value `{1}` as an int", configName, valueString);
                return false;
            }

            if (value < minValue)
            {
                error = string.Format("Invalid value {0} for setting {1}, value must be greater than or equal to {2}", value, configName, minValue);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Get the settings for a section in a given config file.
        /// </summary>
        /// <param name="configLines">The contents of a config file, one line per entry.</param>
        /// <param name="sectionName">The name of the section to grab the settings from.</param>
        /// <returns>A dictionary of settings, keyed off the setting name.</returns>
        public static Dictionary<string, GitConfigSetting> GetSettings(string[] configLines, string sectionName)
        {
            List<string> linesToParse = new List<string>();

            int currentLineIndex = 0;
            string sectionTag = "[" + sectionName + "]";

            // There can be multiple occurrences of the same section in a config file.
            while (currentLineIndex < configLines.Length)
            {
                while (currentLineIndex < configLines.Length && !string.Equals(configLines[currentLineIndex].Trim(), sectionTag, StringComparison.OrdinalIgnoreCase))
                {
                    currentLineIndex++;
                }

                if (currentLineIndex < configLines.Length)
                {
                    // skip [sectionName] line
                    currentLineIndex++;

                    while (currentLineIndex < configLines.Length && !configLines[currentLineIndex].StartsWith("["))
                    {
                        string currentLineValue = configLines[currentLineIndex].Trim();
                        if (!string.IsNullOrEmpty(currentLineValue))
                        {
                            linesToParse.Add(currentLineValue);
                        }

                        currentLineIndex++;
                    }
                }
            }

            return ParseKeyValues(linesToParse);
        }

        /// <summary>
        /// Returns a list of settings based on a collection of lines of text in the form:
        ///     settingName = settingValue
        /// or
        ///     section.settingName=settingValue
        /// </summary>
        /// <param name="input">The lines of text with the settings to parse.</param>
        /// <param name="delimiter">The delimiter char, separating key from value</param>
        /// <returns>A dictionary of settings, keyed off the setting name representing the settings parsed from input.</returns>
        public static Dictionary<string, GitConfigSetting> ParseKeyValues(IEnumerable<string> input, char delimiter = '=')
        {
            Dictionary<string, GitConfigSetting> configSettings = new Dictionary<string, GitConfigSetting>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in input)
            {
                string[] fields = line.Split(new[] { delimiter }, 2, StringSplitOptions.None);

                if (fields.Length > 0)
                {
                    string key = fields[0].Trim();
                    string value = string.Empty;

                    if (fields.Length > 1)
                    {
                        value = fields[1].Trim();
                    }

                    if (!string.IsNullOrEmpty(key))
                    {
                        if (!configSettings.ContainsKey(key) && fields.Length == 2)
                        {
                            GitConfigSetting setting = new GitConfigSetting(key, value);
                            configSettings.Add(key, setting);
                        }
                        else if (fields.Length == 2)
                        {
                            configSettings[key].Add(value);
                        }
                    }
                }
            }

            return configSettings;
        }

        /// <summary>
        /// Returns a list of settings based on input of the form:
        ///     settingName1 = settingValue1
        ///     settingName2 = settingValue2
        ///     settingName3 = settingValue3
        ///     settingNameN = settingValueN
        /// or
        ///     section.settingName1=settingValue1
        ///     section.settingName2=settingValue2
        ///     section.settingName3=settingValue3
        ///     section.settingNameN=settingValueN
        /// </summary>
        /// <param name="input">The settings as text.</param>
        /// <param name="delimiter">The delimiter char, separating key from value</param>
        /// <returns>A dictionary of settings, keyed off the setting name representing the settings parsed from input.</returns>
        public static Dictionary<string, GitConfigSetting> ParseKeyValues(string input, char delimiter = '=')
        {
            return ParseKeyValues(input.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), delimiter);
        }
    }
}
