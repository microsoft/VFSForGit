#nullable enable

using GVFS.Common.Git;
using System;
using System.Diagnostics.CodeAnalysis;

namespace GVFS.Common
{
    /// <summary>
    /// A boolean Git configuration setting that the mount reloads while it runs. When the value is
    /// not a boolean, or the configuration cannot be read, <see cref="Value"/> is the safe value
    /// (the setting's off state) and <see cref="Error"/> holds the reason. The options provider
    /// reports invalid values and read failures (tracepoints 11301 and 11302).
    /// </summary>
    public abstract class GitConfigFlag
    {
        protected GitConfigFlag(bool value, string? error)
        {
            this.Value = value;
            this.Error = error;
        }

        public bool Value { get; }

        public string? Error { get; }

        internal static GitConfigOptionsMonitor<TFlag> CreateFlagRegistration<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TFlag>(
            string name,
            bool defaultValue,
            bool safeValue,
            Func<bool, string?, TFlag> create)
            where TFlag : GitConfigFlag
        {
            return new GitConfigOptionsMonitor<TFlag>(
                new[] { name },
                create(safeValue, $"'{name}' has not been read."),
                loadInitial: null,
                (GitConfigSnapshot snapshot, out TFlag options, out string? error) =>
                {
                    options = null!;
                    if (!snapshot.TryGetBool(name, out bool? value, out error))
                    {
                        return false;
                    }

                    options = create(value ?? defaultValue, null);
                    return true;
                },
                (left, right) => left.Value == right.Value && string.Equals(left.Error, right.Error, StringComparison.Ordinal),
                onReload: null,
                createFailureValue: error => create(safeValue, error));
        }
    }
}
