using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.Linq;

namespace GVFS.Common.Http
{
    public class CacheServerResolver
    {
        private ITracer tracer;
        private Enlistment enlistment;

        public CacheServerResolver(
            ITracer tracer,
            Enlistment enlistment)
        {
            this.tracer = tracer;
            this.enlistment = enlistment;
        }

        public static CacheServerInfo GetCacheServerFromConfig(Enlistment enlistment, ITracer tracer = null)
        {
            GitConfigSnapshot localConfig = ReadLocalConfig(enlistment, tracer);
            string url = GetUrlFromConfig(enlistment, tracer, localConfig);
            string prefetchCacheServerUrl = GetEndpointUrlFromConfig(localConfig, GVFSConstants.GitConfig.PrefetchCacheServer);
            string getCacheServerUrl = GetEndpointUrlFromConfig(localConfig, GVFSConstants.GitConfig.GetCacheServer);
            string postCacheServerUrl = GetEndpointUrlFromConfig(localConfig, GVFSConstants.GitConfig.PostCacheServer);
            string sizesCacheServerUrl = GetEndpointUrlFromConfig(localConfig, GVFSConstants.GitConfig.SizesCacheServer);
            return new CacheServerInfo(
                url,
                url == enlistment.RepoUrl ? CacheServerInfo.ReservedNames.None : null,
                globalDefault: false,
                prefetchCacheServerUrl,
                getCacheServerUrl,
                postCacheServerUrl,
                sizesCacheServerUrl);
        }

        public static string GetUrlFromConfig(Enlistment enlistment, ITracer tracer = null)
        {
            return GetUrlFromConfig(enlistment, tracer, ReadLocalConfig(enlistment, tracer));
        }

        public bool TryResolveUrlFromRemote(
            string cacheServerName,
            ServerGVFSConfig serverGVFSConfig,
            out CacheServerInfo cacheServer,
            out string error)
        {
            if (string.IsNullOrWhiteSpace(cacheServerName))
            {
                throw new InvalidOperationException("An empty name is not supported");
            }

            cacheServer = null;
            error = null;

            if (cacheServerName.Equals(CacheServerInfo.ReservedNames.Default, StringComparison.OrdinalIgnoreCase))
            {
                cacheServer =
                    serverGVFSConfig?.CacheServers.FirstOrDefault(cache => cache.GlobalDefault)
                    ?? this.CreateNone();
            }
            else
            {
                cacheServer = serverGVFSConfig?.CacheServers.FirstOrDefault(cache =>
                    cache.Name.Equals(cacheServerName, StringComparison.OrdinalIgnoreCase));

                if (cacheServer == null)
                {
                    error = "No cache server found with name " + cacheServerName;
                    return false;
                }
            }

            return true;
        }

        public CacheServerInfo ResolveNameFromRemote(
            string cacheServerUrl,
            ServerGVFSConfig serverGVFSConfig)
        {
            if (string.IsNullOrWhiteSpace(cacheServerUrl))
            {
                throw new InvalidOperationException("An empty url is not supported");
            }

            if (this.InputMatchesEnlistmentUrl(cacheServerUrl))
            {
                return this.CreateNone();
            }

            return
                serverGVFSConfig?.CacheServers.FirstOrDefault(cache => cache.Url.Equals(cacheServerUrl, StringComparison.OrdinalIgnoreCase))
                ?? new CacheServerInfo(cacheServerUrl, CacheServerInfo.ReservedNames.UserDefined);
        }

        public CacheServerInfo ParseUrlOrFriendlyName(string userInput)
        {
            if (userInput == null)
            {
                return new CacheServerInfo(null, CacheServerInfo.ReservedNames.Default);
            }

            if (string.IsNullOrWhiteSpace(userInput))
            {
                throw new InvalidOperationException("A missing input (null) is fine, but an empty input (empty string) is not supported");
            }

            if (this.InputMatchesEnlistmentUrl(userInput) ||
                userInput.Equals(CacheServerInfo.ReservedNames.None, StringComparison.OrdinalIgnoreCase))
            {
                return this.CreateNone();
            }

            Uri uri;
            if (Uri.TryCreate(userInput, UriKind.Absolute, out uri))
            {
                return new CacheServerInfo(userInput, CacheServerInfo.ReservedNames.UserDefined);
            }
            else
            {
                return new CacheServerInfo(null, userInput);
            }
        }

        public bool TrySaveUrlToLocalConfig(CacheServerInfo cache, out string error)
        {
            GitProcess git = this.enlistment.CreateGitProcess();
            GitProcess.Result result = git.SetInLocalConfig(GVFSConstants.GitConfig.CacheServer, cache.Url, replaceAll: true);

            error = result.Errors;
            return result.ExitCodeIsSuccess;
        }

        public bool TrySaveEndpointUrlsToLocalConfig(CacheServerInfo cache, out string error)
        {
            GitProcess git = this.enlistment.CreateGitProcess();

            if (!TrySaveEndpointUrl(git, GVFSConstants.GitConfig.PrefetchCacheServer, cache.PrefetchCacheServerUrl, out error) ||
                !TrySaveEndpointUrl(git, GVFSConstants.GitConfig.GetCacheServer, cache.GetCacheServerUrl, out error) ||
                !TrySaveEndpointUrl(git, GVFSConstants.GitConfig.PostCacheServer, cache.PostCacheServerUrl, out error) ||
                !TrySaveEndpointUrl(git, GVFSConstants.GitConfig.SizesCacheServer, cache.SizesCacheServerUrl, out error))
            {
                return false;
            }

            error = null;
            return true;
        }

        private static string GetMergedValueFromConfig(Enlistment enlistment, ITracer tracer, string configName)
        {
            string value;
            string error;
            try
            {
                if (enlistment.CreateConfigReader(tracer).TryGetString(configName, out value, out error))
                {
                    return value;
                }
            }
            catch (ArgumentException e)
            {
                error = $"Error while reading '{configName}' from config: {e.Message}";
            }

            // The name contains the repository URL, which can contain credentials, and the error
            // can contain an exception stack. Users see the message.
            string message = (error ?? string.Empty).Replace(
                configName, GitConfigReadRetry.GetTraceableConfigName(configName), StringComparison.OrdinalIgnoreCase);
            int lineEnd = message.IndexOfAny(new[] { '\r', '\n' });
            throw new InvalidRepoException(lineEnd < 0 ? message : message.Substring(0, lineEnd));
        }

        /// <summary>
        /// Lists the local config like <c>git config --local --list</c>, so that one read serves every key.
        /// </summary>
        private static GitConfigSnapshot ReadLocalConfig(Enlistment enlistment, ITracer tracer)
        {
            if (!enlistment.CreateConfigReader(tracer).TryList(GitConfigScope.Local, out GitConfigSnapshot snapshot, out string error))
            {
                throw new InvalidRepoException("Error while reading the local config: " + error);
            }

            return snapshot;
        }

        private static string GetUrlFromConfig(Enlistment enlistment, ITracer tracer, GitConfigSnapshot localConfig)
        {
            // TODO 1057500: Remove support for encoded-repo-url cache config setting
            return
                GetLocalValue(localConfig, GVFSConstants.GitConfig.CacheServer)
                ?? GetMergedValueFromConfig(enlistment, tracer, GetDeprecatedCacheConfigSettingName(enlistment))
                ?? enlistment.RepoUrl;
        }

        /// <summary>
        /// Returns the value that <c>git config --local &lt;name&gt;</c> prints, without trailing line feeds.
        /// </summary>
        private static string GetLocalValue(GitConfigSnapshot localConfig, string configName)
        {
            return localConfig.TryGetValue(configName, out string value)
                ? (value ?? string.Empty).TrimEnd('\n')
                : null;
        }

        private static string GetEndpointUrlFromConfig(GitConfigSnapshot localConfig, string configName)
        {
            string url = GetLocalValue(localConfig, configName);
            if (url != null && !CacheServerInfo.IsValidUrl(url))
            {
                throw new InvalidRepoException($"Invalid value for {configName}: '{url}' is not an absolute URL.");
            }

            return url;
        }

        private static bool TrySaveEndpointUrl(GitProcess git, string configName, string url, out string error)
        {
            error = null;
            if (url == null)
            {
                return true;
            }

            GitProcess.Result result = git.SetInLocalConfig(configName, url, replaceAll: true);
            error = result.Errors;
            return result.ExitCodeIsSuccess;
        }

        private static string GetDeprecatedCacheConfigSettingName(Enlistment enlistment)
        {
            string sectionUrl =
                enlistment.RepoUrl.ToLowerInvariant()
                .Replace("https://", string.Empty)
                .Replace("http://", string.Empty)
                .Replace('/', '.');

            return GVFSConstants.GitConfig.GVFSPrefix + sectionUrl + GVFSConstants.GitConfig.DeprecatedCacheEndpointSuffix;
        }

        private CacheServerInfo CreateNone()
        {
            return new CacheServerInfo(this.enlistment.RepoUrl, CacheServerInfo.ReservedNames.None);
        }

        private bool InputMatchesEnlistmentUrl(string userInput)
        {
            return this.enlistment.RepoUrl.TrimEnd('/').Equals(userInput.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        }
    }
}
