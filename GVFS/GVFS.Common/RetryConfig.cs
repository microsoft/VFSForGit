using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;

namespace GVFS.Common
{
    public class RetryConfig
    {
        public const int DefaultMaxRetries = 6;
        public const int DefaultTimeoutSeconds = 30;
        public const int DefaultReadTimeoutSeconds = 60;
        public const int FetchAndCloneTimeoutMinutes = 10;

        private const string EtwArea = nameof(RetryConfig);
        // HttpClient and the response stream accept signed millisecond deadlines.
        private const int MaxTimeoutSeconds = int.MaxValue / 1000;
        // Leave room for the initial attempt and two endpoint-routing attempts.
        private const int MaxConfiguredRetries = int.MaxValue - 3;

        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(DefaultTimeoutSeconds);
        private static readonly IntSetting MaxRetriesSetting =
            new IntSetting(GVFSConstants.GitConfig.MaxRetriesConfig, DefaultMaxRetries, 0, MaxConfiguredRetries);
        private static readonly IntSetting TimeoutSetting =
            new IntSetting(GVFSConstants.GitConfig.TimeoutSecondsConfig, DefaultTimeoutSeconds, 1, MaxTimeoutSeconds);
        private static readonly IntSetting ReadTimeoutSetting =
            new IntSetting(GVFSConstants.GitConfig.ReadTimeoutSecondsConfig, DefaultReadTimeoutSeconds, 0, MaxTimeoutSeconds);
        private static readonly string[] ConfigNames = { MaxRetriesSetting.Name, TimeoutSetting.Name, ReadTimeoutSetting.Name };
        private const string ConfigPattern = @"^gvfs\.(max-retries|timeout-seconds|read-timeout-seconds)$";

        internal delegate bool ConfigStringReader(string name, out string value, out string error);

        public RetryConfig(int maxRetries = DefaultMaxRetries)
            : this(maxRetries, DefaultTimeout)
        {
        }

        public RetryConfig(int maxRetries, TimeSpan timeout)
        {
            this.MaxRetries = maxRetries;
            this.Timeout = timeout;
        }

        public int MaxRetries { get; set; }
        public int MaxAttempts
        {
            get { return this.MaxRetries + 1; }
        }

        public TimeSpan Timeout { get; set; }

        public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(DefaultReadTimeoutSeconds);

        public static RetryConfig LoadFromGitConfig(ITracer tracer, Enlistment enlistment)
        {
            ArgumentNullException.ThrowIfNull(enlistment);
            return LoadFromGitConfig(tracer, CreateConfigReader(tracer, enlistment, Environment.GetEnvironmentVariables()));
        }

        /// <summary>
        /// Reads the settings with git.exe. Invalid or unreadable retry settings use defaults and
        /// emit warnings.
        /// </summary>
        public static RetryConfig LoadFromGitConfig(ITracer tracer, GitProcess git)
        {
            ArgumentNullException.ThrowIfNull(git);
            return LoadFromGitConfig(
                tracer,
                (string name, out string value, out string error) => git.GetFromConfig(name).TryParseAsString(out value, out error));
        }

        /// <summary>
        /// Reads the settings in process with libgit2, and with git.exe when libgit2 cannot give
        /// the value that git.exe would give.
        /// </summary>
        internal static ConfigStringReader CreateConfigReader(ITracer tracer, Enlistment enlistment, IDictionary environment)
        {
            GitProcess git = null;
            ConfigStringReader readWithGit = (string name, out string value, out string error) =>
            {
                git = git ?? enlistment.CreateGitProcess(tracer);
                return git.GetFromConfig(name).TryParseAsString(out value, out error);
            };

            return LibGit2Repo.EnvironmentChangesGitConfig(environment)
                ? readWithGit
                : WithGitFallback(tracer, CreateLibGit2Reader(tracer, enlistment.WorkingDirectoryBackingRoot), readWithGit);
        }

        internal static ConfigStringReader CreateLibGit2Reader(ITracer tracer, string workingDirectoryRoot)
        {
            // When the working directory does not exist, for example before clone creates it,
            // read only the global and system config. See LibGit2Repo for why GIT_DIR is ignored.
            string repoPath = Directory.Exists(workingDirectoryRoot) ? workingDirectoryRoot : null;
            return (string name, out string value, out string error) =>
                LibGit2Repo.TryGetConfigString(tracer, repoPath, name, out value, out error);
        }

        /// <summary>
        /// Reads with git.exe when libgit2 fails, for example because it rejects the repository's
        /// ownership or evaluates an include differently from git.exe. A transient file access
        /// failure is not read again, because libgit2 already used the GitConfigReadRetry budget for it.
        /// </summary>
        internal static ConfigStringReader WithGitFallback(ITracer tracer, ConfigStringReader readWithLibGit2, ConfigStringReader readWithGit)
        {
            return (string name, out string value, out string error) =>
            {
                if (readWithLibGit2(name, out value, out error))
                {
                    return true;
                }

                if (GitConfigReadRetry.IsTransientFileAccessError(error))
                {
                    return false;
                }

                TraceGitFallback(tracer, name, error);

                return readWithGit(name, out value, out error);
            };
        }

        internal static RetryConfig LoadFromGitConfig(ITracer tracer, ConfigStringReader readConfig)
        {
            RetryConfig retryConfig = Create(
                LoadIntOrDefault(tracer, readConfig, MaxRetriesSetting),
                LoadIntOrDefault(tracer, readConfig, TimeoutSetting),
                LoadIntOrDefault(tracer, readConfig, ReadTimeoutSetting));
            TraceLoaded(tracer, retryConfig);
            return retryConfig;
        }

        private static void TraceLoaded(ITracer tracer, RetryConfig retryConfig)
        {
            if (tracer != null)
            {
                tracer.RelatedEvent(10323,
                    EventLevel.Informational,
                    "RetryConfig_LoadedRetryConfig",
                    new EventMetadata
                    {
                        { "Area", EtwArea },
                        { "Timeout", retryConfig.Timeout },
                        { "ReadTimeout", retryConfig.ReadTimeout },
                        { "MaxRetries", retryConfig.MaxRetries },
                        { TracingConstants.MessageKey.InfoMessage, "RetryConfigLoaded" }
                    });
            }

        }

        public static GitConfigOptionsMonitor<RetryConfig> CreateOptionsMonitor(ITracer tracer, Enlistment enlistment)
        {
            return CreateOptionsMonitor(tracer, enlistment, TimeSpan.FromSeconds(10));
        }

        internal static GitConfigOptionsMonitor<RetryConfig> CreateOptionsMonitor(
            ITracer tracer,
            Enlistment enlistment,
            TimeSpan refreshInterval)
        {
            RetryConfig initialValue = LoadFromGitConfig(tracer, enlistment);
            string lastFallbackError = null;
            return new GitConfigOptionsMonitor<RetryConfig>(
                tracer,
                initialValue,
                (CancellationToken cancellation, out RetryConfig options, out string error) =>
                {
                    options = null;
                    error = null;
                    Dictionary<string, string> values;
                    if (!LibGit2Repo.EnvironmentChangesGitConfig())
                    {
                        string root = enlistment.WorkingDirectoryBackingRoot;
                        if (LibGit2Repo.TryGetConfigStrings(
                            NullTracer.Instance, Directory.Exists(root) ? root : null, ConfigNames, out values, out error))
                        {
                            lastFallbackError = null;
                            return TryLoadValues(values, out options, out error);
                        }

                        if (GitConfigReadRetry.IsTransientFileAccessError(error))
                        {
                            return false;
                        }

                        string fallbackError = error != null && error.Length > 2048 ? error.Substring(0, 2048) : error;
                        if (!string.Equals(lastFallbackError, fallbackError, StringComparison.Ordinal))
                        {
                            lastFallbackError = fallbackError;
                            TraceGitFallback(tracer, nameof(RetryConfig), fallbackError);
                        }
                    }

                    if (!enlistment.CreateGitProcess(NullTracer.Instance).TryGetConfigEntries(
                        ConfigPattern, cancellation, out Dictionary<string, List<string>> entries, out error))
                    {
                        return false;
                    }

                    values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<string, List<string>> entry in entries)
                    {
                        values.Add(entry.Key, entry.Value[entry.Value.Count - 1]);
                    }

                    return TryLoadValues(values, out options, out error);
                },
                (left, right) => left.MaxRetries == right.MaxRetries &&
                    left.Timeout == right.Timeout && left.ReadTimeout == right.ReadTimeout,
                refreshInterval,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                value => TraceLoaded(tracer, value));
        }

        private static bool TryLoadValues(Dictionary<string, string> values, out RetryConfig config, out string error)
        {
            return TryLoadFromGitConfig(
                (string name, out string value, out string readError) =>
                {
                    values.TryGetValue(name, out value);
                    readError = null;
                    return true;
                },
                out config,
                out error);
        }

        internal static bool TryLoadFromGitConfig(ConfigStringReader readConfig, out RetryConfig config, out string error)
        {
            config = null;
            if (!TryLoadInt(readConfig, MaxRetriesSetting, out int maxRetries, out error, out Exception readException) ||
                !TryLoadInt(readConfig, TimeoutSetting, out int timeoutSeconds, out error, out readException) ||
                !TryLoadInt(readConfig, ReadTimeoutSetting, out int readTimeoutSeconds, out error, out readException))
            {
                error = readException?.ToString() ?? error;
                return false;
            }

            config = Create(maxRetries, timeoutSeconds, readTimeoutSeconds);
            return true;
        }

        private static RetryConfig Create(int maxRetries, int timeoutSeconds, int readTimeoutSeconds)
        {
            return new RetryConfig(maxRetries, TimeSpan.FromSeconds(timeoutSeconds))
            {
                ReadTimeout = readTimeoutSeconds == 0
                    ? System.Threading.Timeout.InfiniteTimeSpan
                    : TimeSpan.FromSeconds(readTimeoutSeconds),
            };
        }

        private static int LoadIntOrDefault(ITracer tracer, ConfigStringReader readConfig, IntSetting setting)
        {
            if (TryLoadInt(readConfig, setting,
                out int value, out string error, out Exception readException))
            {
                return value;
            }

            EventMetadata metadata = new EventMetadata
            {
                { "Area", EtwArea },
                { "ConfigName", setting.Name },
                { "DefaultValue", setting.DefaultValue },
                { "Error", error },
            };
            if (readException != null)
            {
                metadata.Add("Exception", readException.ToString());
            }

            tracer?.RelatedWarning(10324, metadata, "The retry setting is invalid or unavailable. VFS for Git uses the default value.", Keywords.Telemetry);
            return setting.DefaultValue;
        }

        private static bool TryLoadInt(
            ConfigStringReader readConfig,
            IntSetting setting,
            out int value,
            out string error,
            out Exception readException)
        {
            value = setting.DefaultValue;
            readException = null;
            try
            {
                if (readConfig(setting.Name, out string valueString, out error) &&
                    GitConfigHelper.TryParseIntSetting(setting.Name, valueString, setting.DefaultValue, setting.MinValue, out value, out error))
                {
                    if (value <= setting.MaxValue)
                    {
                        return true;
                    }

                    error = $"Invalid value {value} for setting {setting.Name}, value must be between {setting.MinValue} and {setting.MaxValue}";
                }
            }
            catch (Exception e) when (e is IOException || e is Win32Exception || e is GitConfigProcessException)
            {
                readException = e;
                error = e.Message;
            }

            return false;
        }

        private static void TraceGitFallback(ITracer tracer, string name, string error)
        {
            tracer?.RelatedEvent(10322,
                EventLevel.Informational,
                "RetryConfig_ReadWithGit",
                new EventMetadata
                {
                    { "Area", EtwArea },
                    { "ConfigName", name },
                    { "LibGit2Error", error },
                });
        }

        private readonly record struct IntSetting(string Name, int DefaultValue, int MinValue, int MaxValue);
    }
}
