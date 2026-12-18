using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace GVFS.Common.Git
{
    public partial class LibGit2Repo
    {
        // GIT_CONFIG_LEVEL_LOCAL
        private const int LocalConfigLevel = 5;

        /// <summary>
        /// Lists the local config of the repository at <paramref name="repoPath"/>, like
        /// <c>git config --local --list</c>. In a linked worktree, this is the shared config.
        /// Entries from include files are not listed, because git does not list them.
        /// The keys of <paramref name="entries"/> are Git's normalized names, compared ordinally, and a
        /// key without a value has a null value.
        /// </summary>
        internal static bool TryListLocalConfig(
            ITracer tracer,
            string repoPath,
            out Dictionary<string, List<string>> entries,
            out string error)
        {
            const string Description = "local config";
            return TryListConfig(
                Description,
                () =>
                {
                    using (LibGit2Repo repo = new LibGit2Repo(tracer, repoPath))
                    {
                        return GitConfigReadRetry.InvokeCatching(
                            Description,
                            () =>
                            {
                                if (Native.Config.GetConfig(out IntPtr configHandle, repo.RepoHandle) != Native.ResultCode.Success)
                                {
                                    throw new LibGit2Exception($"Failed to get config handle: {Native.GetLastError()}");
                                }

                                try
                                {
                                    // A repository always has a local config, so NotFound is a failure too.
                                    Native.ResultCode result = Native.Config.OpenLevel(out IntPtr levelHandle, configHandle, LocalConfigLevel);
                                    if (result != Native.ResultCode.Success)
                                    {
                                        throw new LibGit2Exception($"Failed to open the {Description}: {Native.GetLastError()}");
                                    }

                                    try
                                    {
                                        return ListEntriesWithoutIncludes(levelHandle, Description);
                                    }
                                    finally
                                    {
                                        Native.Config.Free(levelHandle);
                                    }
                                }
                                finally
                                {
                                    Native.Config.Free(configHandle);
                                }
                            },
                            GitConfigReadRetry.IsTransientLibGit2Error,
                            tracer,
                            GitConfigReadRetry.Delay);
                    }
                },
                out entries,
                out error);
        }

        /// <summary>
        /// Lists the config file at <paramref name="path"/> like <c>git config --file &lt;path&gt; --list</c>,
        /// with the result format of <see cref="TryListConfigLevel"/>. A missing file lists as empty.
        /// </summary>
        internal static bool TryListConfigFile(
            ITracer tracer,
            string path,
            out Dictionary<string, List<string>> entries,
            out string error)
        {
            const string Description = "config file";
            return TryListConfig(
                Description,
                () => GitConfigReadRetry.InvokeCatching(
                    Description,
                    () =>
                    {
                        Native.ResultCode result = Native.Config.OpenOndisk(out IntPtr configHandle, path);
                        if (result != Native.ResultCode.Success)
                        {
                            throw new LibGit2Exception($"Failed to open config file '{path}': {Native.GetLastError()}");
                        }

                        try
                        {
                            return ListEntriesWithoutIncludes(configHandle, Description);
                        }
                        finally
                        {
                            Native.Config.Free(configHandle);
                        }
                    },
                    GitConfigReadRetry.IsTransientLibGit2Error,
                    tracer,
                    GitConfigReadRetry.Delay),
                out entries,
                out error);
        }

        private static bool TryListConfig(
            string description,
            Func<Dictionary<string, List<string>>> list,
            out Dictionary<string, List<string>> entries,
            out string error)
        {
            entries = null;
            error = null;
            Native.Init();
            try
            {
                entries = list();
                return true;
            }
            catch (Exception e) when (e is InvalidDataException || e is LibGit2Exception)
            {
                error = $"Error while listing the {description}: {e.Message}";
                return false;
            }
            finally
            {
                Native.Shutdown();
            }
        }

        /// <summary>
        /// Enumerates the entries in file order. libgit2 expands includes in a level or file config,
        /// but git's level and file listings do not, so entries with an include depth above zero are skipped.
        /// </summary>
        private static Dictionary<string, List<string>> ListEntriesWithoutIncludes(IntPtr configHandle, string description)
        {
            Dictionary<string, List<string>> entries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            string failure = null;
            Native.Config.GitConfigMultivarCallback callback = (entryPtr, payload) =>
            {
                try
                {
                    Native.Config.GitConfigEntry entry = Marshal.PtrToStructure<Native.Config.GitConfigEntry>(entryPtr);
                    if (entry.IncludeDepth == 0)
                    {
                        string name = entry.GetName();
                        if (!entries.TryGetValue(name, out List<string> values))
                        {
                            values = new List<string>();
                            entries.Add(name, values);
                        }

                        values.Add(entry.GetValue());
                    }

                    return Native.ResultCode.Success;
                }
                catch (Exception e)
                {
                    // An exception must not cross the native callback boundary.
                    failure = e.Message;
                    return Native.ResultCode.Failure;
                }
            };

            Native.ResultCode result = Native.Config.Foreach(configHandle, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            if (failure != null)
            {
                throw new LibGit2Exception($"Failed to read an entry of the {description}: {failure}");
            }

            if (result != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to enumerate the {description}: {Native.GetLastError()}");
            }

            return entries;
        }

        public static partial class Native
        {
            public static partial class Config
            {
                [DllImport(Git2NativeLibName, EntryPoint = "git_config_open_level")]
                public static extern ResultCode OpenLevel(out IntPtr levelConfigHandle, IntPtr parentConfigHandle, int level);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_open_ondisk")]
                public static extern ResultCode OpenOndisk(out IntPtr configHandle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_foreach")]
                public static extern ResultCode Foreach(IntPtr configHandle, GitConfigMultivarCallback callback, IntPtr payload);
            }
        }
    }
}
