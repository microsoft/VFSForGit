#nullable enable

using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GVFS.Common
{
    public sealed class BlockedProcessConfig
    {
        private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();
        private readonly FrozenSet<string> _names;

        public BlockedProcessConfig()
            : this(Array.Empty<string>())
        {
        }

        private BlockedProcessConfig(IEnumerable<string> names)
        {
            this._names = names.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        }

        public static BlockedProcessConfig Default { get; } = new BlockedProcessConfig();

        public bool IsBlocked(string executableName)
        {
            return !string.IsNullOrEmpty(executableName) && this._names.Contains(executableName);
        }

        internal static GitConfigOptionsMonitor<BlockedProcessConfig> CreateOptionsRegistration(ITracer tracer)
        {
            return new GitConfigOptionsMonitor<BlockedProcessConfig>(
                new[] { GVFSConstants.GitConfig.BlockedProcesses },
                Default,
                (snapshot, error) =>
                {
                    if (snapshot == null)
                    {
                        tracer?.RelatedWarning(11322,
                            new EventMetadata { { "ConfigName", GVFSConstants.GitConfig.BlockedProcesses } },
                            "The initial Git configuration read failed. Process blocking is disabled until a valid configuration refresh.");
                        return Default;
                    }

                    if (TryParse(snapshot, out BlockedProcessConfig options, out string? parseError))
                    {
                        return options;
                    }

                    tracer?.RelatedWarning(11320,
                        new EventMetadata
                        {
                            { "ConfigName", GVFSConstants.GitConfig.BlockedProcesses },
                            { "Error", parseError },
                        },
                        "The initial process blocklist is invalid. Process blocking is disabled until a valid configuration refresh.");
                    return Default;
                },
                TryParse,
                (left, right) => left._names.SetEquals(right._names));
        }

        private static bool TryParse(GitConfigSnapshot snapshot, out BlockedProcessConfig options, out string? error)
        {
            IReadOnlyList<string?> values = snapshot.GetValues(GVFSConstants.GitConfig.BlockedProcesses);
            int firstEffective = 0;
            for (int i = values.Count - 1; i >= 0; --i)
            {
                string? value = values[i];
                if (value != null && value.All(character => character == ';' || char.IsWhiteSpace(character)))
                {
                    firstEffective = i + 1;
                    break;
                }
            }

            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = firstEffective; i < values.Count; ++i)
            {
                string? value = values[i];
                if (value == null)
                {
                    options = Default;
                    error = GVFSConstants.GitConfig.BlockedProcesses +
                        " requires an explicit value. Use an empty value to reset the process blocklist.";
                    return false;
                }

                foreach (string part in value.Split(';'))
                {
                    string name = part.Trim();
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    if (name == "." || name == ".." || name.IndexOfAny(InvalidNameChars) >= 0 ||
                        name.Contains('\\') || name.Contains('/') || name.Contains('*') || name.Contains('?'))
                    {
                        options = Default;
                        error = GVFSConstants.GitConfig.BlockedProcesses +
                            " accepts only executable basenames, without paths, wildcards, or invalid filename characters.";
                        return false;
                    }

                    names.Add(name);
                }
            }

            options = names.Count == 0 ? Default : new BlockedProcessConfig(names);
            error = null;
            return true;
        }
    }
}
