using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.ExceptionServices;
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
            return LoadFromGitConfig(tracer, new GitConfigReader(tracer, enlistment));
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
        /// Reads all settings in one <see cref="GitConfigReader.TryRead"/>. Invalid or unreadable
        /// retry settings use defaults and emit warnings.
        /// </summary>
        internal static RetryConfig LoadFromGitConfig(ITracer tracer, GitConfigReader configReader)
        {
            ArgumentNullException.ThrowIfNull(configReader);
            GitConfigSnapshot snapshot = null;
            string readError = null;
            ExceptionDispatchInfo readException = null;
            try
            {
                if (!configReader.TryRead(ConfigNames, CancellationToken.None, out snapshot, out readError))
                {
                    snapshot = null;
                }
            }
            catch (Exception e) when (e is IOException || e is Win32Exception || e is GitConfigProcessException)
            {
                readException = ExceptionDispatchInfo.Capture(e);
            }

            return LoadFromGitConfig(tracer, (string name, out string value, out string error) =>
            {
                readException?.Throw();
                if (snapshot == null)
                {
                    value = null;
                    error = readError;
                    return false;
                }

                return snapshot.ReadString(name, out value, out error);
            });
        }

        internal static RetryConfig LoadFromGitConfig(ITracer tracer, ConfigStringReader readConfig, bool safeDiagnostics = false)
        {
            RetryConfig retryConfig = Create(
                LoadIntOrDefault(tracer, readConfig, MaxRetriesSetting, safeDiagnostics),
                LoadIntOrDefault(tracer, readConfig, TimeoutSetting, safeDiagnostics),
                LoadIntOrDefault(tracer, readConfig, ReadTimeoutSetting, safeDiagnostics));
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

        internal static GitConfigOptionsMonitor<RetryConfig> CreateOptionsRegistration(ITracer tracer)
        {
            return new GitConfigOptionsMonitor<RetryConfig>(
                ConfigNames,
                new RetryConfig(),
                (snapshot, error) =>
                {
                    return LoadFromGitConfig(tracer, (string name, out string value, out string readError) =>
                    {
                        if (snapshot == null)
                        {
                            value = null;
                            readError = error;
                            return false;
                        }

                        return snapshot.ReadString(name, out value, out readError);
                    }, safeDiagnostics: true);
                },
                (GitConfigSnapshot snapshot, out RetryConfig options, out string error) =>
                    TryLoadFromGitConfig(snapshot.ReadString, out options, out error),
                (left, right) => left.MaxRetries == right.MaxRetries &&
                    left.Timeout == right.Timeout && left.ReadTimeout == right.ReadTimeout,
                value => TraceLoaded(tracer, value));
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

        private static int LoadIntOrDefault(ITracer tracer, ConfigStringReader readConfig, IntSetting setting, bool safeDiagnostics)
        {
            if (TryLoadInt(readConfig, setting,
                out int value, out string error, out Exception readException))
            {
                return value;
            }

            if (safeDiagnostics)
            {
                string detail = readException != null ? GitConfigOptionsProvider.DescribeException(readException) : error;
                tracer?.RelatedEvent(11303,
                    EventLevel.Warning,
                    "RetryConfig_InvalidInitialSetting",
                    new EventMetadata
                    {
                        { "ConfigName", setting.Name },
                        { "Error", detail != null && detail.Length > 2048 ? detail.Substring(0, 2048) : detail },
                    },
                    Keywords.None);
                error = "InvalidOrUnavailable";
                readException = null;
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

        private readonly record struct IntSetting(string Name, int DefaultValue, int MinValue, int MaxValue);
    }
}
