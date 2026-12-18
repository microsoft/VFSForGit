#nullable enable

using System;
using System.Collections.Generic;

namespace GVFS.Common.Git
{
    internal abstract class GitConfigOptionsRegistration : IDisposable
    {
        internal abstract IReadOnlyList<string> Names { get; }
        internal abstract Type OptionsType { get; }

        internal abstract void Initialize(
            GitConfigSnapshot? snapshot,
            string? error,
            Action<Type, string, string> reportFailure,
            Action<Type> clearFailure);

        internal abstract void Prepare(GitConfigSnapshot snapshot);

        /// <summary>
        /// Prepares the value to publish when a refresh cannot read the configuration.
        /// By default, the last accepted value remains.
        /// </summary>
        internal virtual void PrepareReadFailure(string error)
        {
        }

        internal abstract bool Commit();
        internal abstract void NotifyChanges();
        public abstract void Dispose();
    }
}
