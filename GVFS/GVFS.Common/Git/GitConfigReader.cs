#nullable enable

using GVFS.Common.Tracing;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace GVFS.Common.Git
{
    /// <summary>
    /// Reads merged Git configuration values as git.exe would. It reads in process with libgit2,
    /// and it uses git.exe only when libgit2 cannot give the value that git.exe gives:
    /// <list type="bullet">
    /// <item>The environment selects configuration that libgit2 cannot select
    /// (<see cref="LibGit2Repo.EnvironmentChangesGitConfig(IDictionary)"/>), such as GIT_CONFIG.</item>
    /// <item>libgit2 fails, for example because it cannot open the repository, because an include
    /// is one that libgit2 evaluates differently from git.exe, or because libgit2 finds a different
    /// global or XDG file.</item>
    /// </list>
    /// With libgit2, the reader adds the configuration of GIT_CONFIG_COUNT and GIT_CONFIG_PARAMETERS
    /// after the file values (<see cref="GitConfigEnvironment"/>).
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
        private const int MaxTracedFallbacks = 64;
        private const string EtwArea = nameof(GitConfigReader);

        /// <summary>
        /// Bounds each read, including every git.exe attempt and retry delay. A config read normally
        /// takes less than 100 ms. libgit2 reads cannot be cancelled.
        /// </summary>
        private static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(10);

        private static readonly Regex UrlUserInfo = new Regex(@"://[^/\s@'""]+@", RegexOptions.CultureInvariant);

        private readonly ITracer tracer;
        private readonly TryReadConfigEntries readWithLibGit2;
        private readonly TryReadConfigEntries readWithGit;
        private readonly IDictionary? environment;
        private readonly Action<Exception>? reportDiagnosticFailure;
        private readonly Lock fallbackTraceLock = new Lock();
        private readonly HashSet<string> tracedFallbacks = new HashSet<string>(StringComparer.Ordinal);

        /// <param name="readWithLibGit2">Reads the names in process. Applies the include and user-file checks.</param>
        /// <param name="readWithGit">Reads the names with git.exe.</param>
        /// <param name="environment">
        /// The environment that selects the backend and supplies GIT_CONFIG_COUNT and GIT_CONFIG_PARAMETERS
        /// configuration. Null selects the process environment at each read. libgit2 selects config files
        /// from the process environment in all cases.
        /// </param>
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
        /// Bounds <see cref="TryReadWithDeadline"/> and the typed reads.
        /// </summary>
        internal TimeSpan ReadTimeout { get; set; } = DefaultReadTimeout;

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
            IDictionary environment = this.environment ?? Environment.GetEnvironmentVariables();
            List<KeyValuePair<string, string?>> overlay = new List<KeyValuePair<string, string?>>();
            bool readWithGit = LibGit2Repo.EnvironmentChangesGitConfig(environment);
            if (!readWithGit)
            {
                // git.exe fails the whole read when it cannot parse this configuration.
                if (!GitConfigEnvironment.TryGetEntries(environment, out overlay, out error))
                {
                    return false;
                }

                readWithGit = GitConfigEnvironment.HasInclude(overlay);
            }

            if (readWithGit)
            {
                this.TraceFallback(normalized, "Environment", libGit2Error: null);
            }
            else
            {
                if (this.readWithLibGit2(normalized, cancellation, out entries, out error))
                {
                    // A fallback that recurs after a successful read is traced again.
                    lock (this.fallbackTraceLock)
                    {
                        this.tracedFallbacks.Clear();
                    }

                    snapshot = GitConfigSnapshot.FromEntries(GitConfigEnvironment.Append(entries!, overlay, normalized));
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
        /// Calls <see cref="TryRead"/> within <see cref="ReadTimeout"/>. A timeout is an error.
        /// Other exceptions propagate.
        /// </summary>
        internal bool TryReadWithDeadline(string[] names, out GitConfigSnapshot snapshot, out string? error)
        {
            using (CancellationTokenSource deadline = new CancellationTokenSource(this.ReadTimeout))
            {
                try
                {
                    return this.TryRead(names, deadline.Token, out snapshot, out error);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    snapshot = null!;
                    error = $"The Git configuration read for '{string.Join(", ", Array.ConvertAll(names, GitConfigReadRetry.GetTraceableConfigName))}' did not finish within {this.ReadTimeout.TotalSeconds} seconds.";
                    return false;
                }
            }
        }

        /// <summary>
        /// True for an exception that a backend throws when it cannot start or read git.exe, or
        /// cannot access a file. Callers report these as read failures.
        /// </summary>
        internal static bool IsReadFailure(Exception exception)
        {
            return exception is IOException || exception is Win32Exception || exception is GitConfigProcessException;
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
        /// Reads one name within <see cref="ReadTimeout"/>. A timeout or an exception that
        /// <see cref="IsReadFailure"/> accepts is an error that contains the full exception.
        /// </summary>
        private bool TryReadOne(string name, out GitConfigSnapshot? snapshot, out string? error)
        {
            try
            {
                return this.TryReadWithDeadline(new[] { name }, out snapshot, out error);
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                snapshot = null;
                error = $"Error while reading '{name}' from config: {e}";
                return false;
            }
        }

        /// <summary>
        /// Traces each distinct fallback (reason, names, and error) once, until a libgit2 read succeeds.
        /// </summary>
        private void TraceFallback(string[] names, string reason, string? libGit2Error)
        {
            libGit2Error = RedactCredentials(libGit2Error, names);
            string? boundedError = libGit2Error != null && libGit2Error.Length > MaxTracedErrorLength
                ? libGit2Error.Substring(0, MaxTracedErrorLength)
                : libGit2Error;
            string configNames = string.Join(", ", Array.ConvertAll(names, GitConfigReadRetry.GetTraceableConfigName));
            string identity = reason + "\n" + configNames + "\n" + boundedError;
            lock (this.fallbackTraceLock)
            {
                if (this.tracedFallbacks.Count >= MaxTracedFallbacks)
                {
                    this.tracedFallbacks.Clear();
                }

                if (!this.tracedFallbacks.Add(identity))
                {
                    return;
                }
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

        /// <summary>
        /// Removes credentials from an error that libgit2 reports: each name that
        /// <see cref="GitConfigReadRetry.GetTraceableConfigName"/> redacts, such as a key that contains
        /// a repository URL, and the user information of any URL, such as one in an include condition.
        /// </summary>
        private static string? RedactCredentials(string? error, string[] names)
        {
            if (error == null)
            {
                return null;
            }

            // Longer names first, so that a name that contains another name is replaced whole.
            foreach (string name in names.OrderByDescending(name => name.Length))
            {
                if (!string.Equals(GitConfigReadRetry.GetTraceableConfigName(name), name, StringComparison.Ordinal))
                {
                    error = error.Replace(name, "<redacted>", StringComparison.OrdinalIgnoreCase);
                }
            }

            return UrlUserInfo.Replace(error, "://<redacted>@");
        }
    }
}
