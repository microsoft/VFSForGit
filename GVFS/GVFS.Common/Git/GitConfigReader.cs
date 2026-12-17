#nullable enable

using GVFS.Common.Tracing;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Threading;

namespace GVFS.Common.Git
{
    /// <summary>
    /// Reads merged Git configuration values as git.exe would. It reads in process with libgit2,
    /// and it uses git.exe only when libgit2 cannot give the value that git.exe gives:
    /// <list type="bullet">
    /// <item>The environment supplies or selects configuration that libgit2 ignores
    /// (<see cref="LibGit2Repo.EnvironmentChangesGitConfig(IDictionary)"/>).</item>
    /// <item>libgit2 fails, for example because it cannot open the repository, because an include
    /// is one that libgit2 evaluates differently from git.exe, or because libgit2 finds a different
    /// global or XDG file.</item>
    /// </list>
    /// After a transient file access failure, the reader does not read again with git.exe, because
    /// libgit2 already used the <see cref="GitConfigReadRetry"/> budget for that failure.
    /// </summary>
    /// <remarks>
    /// This file does not depend on <see cref="GitProcess"/> or <see cref="Enlistment"/>, so that
    /// projects that link individual files (GVFS.Hooks) can supply their own backends.
    /// </remarks>
    public sealed partial class GitConfigReader
    {
        private const int MaxTracedErrorLength = 2048;
        private const string EtwArea = nameof(GitConfigReader);

        private readonly ITracer tracer;
        private readonly TryReadConfigEntries readWithLibGit2;
        private readonly TryReadConfigEntries readWithGit;
        private readonly IDictionary? environment;
        private readonly Action<Exception>? reportDiagnosticFailure;
        private readonly Lock fallbackTraceLock = new Lock();
        private string? lastTracedFallback;

        /// <param name="readWithLibGit2">Reads the names in process. Applies the include and user-file checks.</param>
        /// <param name="readWithGit">Reads the names with git.exe.</param>
        /// <param name="environment">The environment to test. Null selects the process environment at each read.</param>
        /// <param name="reportDiagnosticFailure">
        /// Receives an exception from the fallback trace. Null lets the exception propagate.
        /// </param>
        internal GitConfigReader(
            ITracer? tracer,
            TryReadConfigEntries readWithLibGit2,
            TryReadConfigEntries readWithGit,
            IDictionary? environment = null,
            Action<Exception>? reportDiagnosticFailure = null)
        {
            this.tracer = tracer ?? NullTracer.Instance;
            this.readWithLibGit2 = readWithLibGit2 ?? throw new ArgumentNullException(nameof(readWithLibGit2));
            this.readWithGit = readWithGit ?? throw new ArgumentNullException(nameof(readWithGit));
            this.environment = environment;
            this.reportDiagnosticFailure = reportDiagnosticFailure;
        }

        /// <summary>
        /// Reads every value of each name. On success, <paramref name="entries"/> contains each name
        /// that has at least one value, with its values in Git order.
        /// </summary>
        internal delegate bool TryReadConfigEntries(
            string[] names,
            CancellationToken cancellation,
            out Dictionary<string, List<string>>? entries,
            out string? error);

        /// <summary>
        /// Reads every value of each name in one libgit2 snapshot or one git.exe process.
        /// Throws <see cref="ArgumentException"/> for a name that is not a valid Git configuration key.
        /// </summary>
        internal bool TryRead(string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error)
        {
            string[] normalized = GitConfigSnapshot.NormalizeNames(names);
            snapshot = null!;
            Dictionary<string, List<string>>? entries;
            if (LibGit2Repo.EnvironmentChangesGitConfig(this.environment ?? Environment.GetEnvironmentVariables()))
            {
                this.TraceFallback(normalized, "Environment", libGit2Error: null);
            }
            else
            {
                if (this.readWithLibGit2(normalized, cancellation, out entries, out error))
                {
                    snapshot = GitConfigSnapshot.FromEntries(entries!);
                    return true;
                }

                if (GitConfigReadRetry.IsTransientFileAccessError(error))
                {
                    return false;
                }

                this.TraceFallback(normalized, "LibGit2Failure", error);
            }

            cancellation.ThrowIfCancellationRequested();
            if (!this.readWithGit(normalized, cancellation, out entries, out error))
            {
                return false;
            }

            snapshot = GitConfigSnapshot.FromEntries(entries!);
            error = null;
            return true;
        }

        /// <summary>
        /// Reads the value that <c>git config &lt;name&gt;</c> prints. <paramref name="value"/> is
        /// null when the key is unset, and empty for a key without a value.
        /// </summary>
        public bool TryGetString(string name, out string? value, out string? error)
        {
            value = null;
            if (!this.TryReadOne(name, out GitConfigSnapshot? snapshot, out error))
            {
                return false;
            }

            if (snapshot!.TryGetValue(name, out string? raw))
            {
                value = raw ?? string.Empty;
            }

            return true;
        }

        /// <summary>
        /// Reads a boolean with libgit2's rules for both backends. <paramref name="value"/> is null
        /// when the key is unset. A key without a value is true, and an empty value is false.
        /// </summary>
        public bool TryGetBool(string name, out bool? value, out string? error)
        {
            value = null;
            if (!this.TryReadOne(name, out GitConfigSnapshot? snapshot, out error))
            {
                return false;
            }

            return snapshot!.TryGetBool(name, out value, out error);
        }

        /// <summary>
        /// Returns <paramref name="defaultValue"/> when the key is unset, and also when the read
        /// fails or the value is not a boolean. A failure is traced as a warning.
        /// </summary>
        public bool GetBoolOrDefault(string name, bool defaultValue)
        {
            try
            {
                if (this.TryGetBool(name, out bool? value, out string? error))
                {
                    return value ?? defaultValue;
                }

                this.tracer.RelatedWarning(10142, $"Failed to read {name} config, using default: {error}");
            }
            catch (Exception e)
            {
                this.tracer.RelatedWarning(10143, $"Failed to read {name} config, using default: {e}");
            }

            return defaultValue;
        }

        /// <summary>
        /// Reads a decimal 32-bit integer. <paramref name="value"/> is null when the key is unset.
        /// A key without a value, an empty value, or a value with a unit suffix such as "10k" is an error.
        /// </summary>
        public bool TryGetInt(string name, out int? value, out string? error)
        {
            value = null;
            if (!this.TryGetString(name, out string? raw, out error))
            {
                return false;
            }

            if (raw == null)
            {
                return true;
            }

            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                error = $"Invalid integer value for '{name}'.";
                return false;
            }

            value = parsed;
            return true;
        }

        /// <summary>
        /// Reads one name. A failure to start or read git.exe, or a file access failure, is an error.
        /// </summary>
        private bool TryReadOne(string name, out GitConfigSnapshot? snapshot, out string? error)
        {
            try
            {
                return this.TryRead(new[] { name }, CancellationToken.None, out snapshot, out error);
            }
            catch (Exception e) when (e is IOException || e is Win32Exception || e is GitConfigProcessException)
            {
                snapshot = null;
                string detail = e.InnerException == null ? e.Message : e.Message + " " + e.InnerException.Message;
                error = $"Error while reading '{name}' from config: {detail}";
                return false;
            }
        }

        private void TraceFallback(string[] names, string reason, string? libGit2Error)
        {
            string? boundedError = libGit2Error != null && libGit2Error.Length > MaxTracedErrorLength
                ? libGit2Error.Substring(0, MaxTracedErrorLength)
                : libGit2Error;
            string configNames = string.Join(", ", Array.ConvertAll(names, GitConfigReadRetry.GetTraceableConfigName));
            string identity = reason + "\n" + configNames + "\n" + boundedError;
            lock (this.fallbackTraceLock)
            {
                if (string.Equals(this.lastTracedFallback, identity, StringComparison.Ordinal))
                {
                    return;
                }

                this.lastTracedFallback = identity;
            }

            EventMetadata metadata = new EventMetadata
            {
                { "Area", EtwArea },
                { "ConfigName", configNames },
                { "Reason", reason },
            };
            if (boundedError != null)
            {
                metadata.Add("LibGit2Error", boundedError);
            }

            try
            {
                this.tracer.RelatedEvent(10322, EventLevel.Informational, "GitConfigReader_ReadWithGit", metadata);
            }
            catch (Exception e) when (this.reportDiagnosticFailure != null)
            {
                this.reportDiagnosticFailure(e);
            }
        }
    }
}
