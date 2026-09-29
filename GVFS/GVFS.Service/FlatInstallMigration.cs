using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.Service
{
    /// <summary>
    /// Moves a legacy flat install, which has its binaries directly in the
    /// install root, into <c>Versions\{its version}\</c>.
    ///
    /// A flat install is copied, not moved. The service registration and the
    /// machine PATH point at the flat files until the installer moves them to the
    /// versioned layout, so the flat files stay intact until then. The installer
    /// removes them afterwards through <c>--remove-flat-install</c>. The installer
    /// holds a machine-wide mutex and secures the install directory before it
    /// runs either step, so this class takes no lock and sets no ACL.
    /// </summary>
    public static class FlatInstallMigration
    {
        /// <summary>
        /// Prefix of the directory that a flat install is copied into before it is
        /// renamed to its version directory. The rename is what makes the copy
        /// appear under its version name, so an interrupted copy never does.
        /// </summary>
        private const string MigrationStagingPrefix = ".migrating-";

        /// <summary>
        /// Root names that belong to the install root itself and are never part of
        /// a version's payload.
        /// </summary>
        private static readonly string[] ReservedRootDirectories = new[]
        {
            InstallLayout.VersionsDirectoryName,
            InstallLayout.CurrentDirectoryName,
            "ProgramData",

            // The legacy non-inbox ProjFS package is probed at {app}\Filter by
            // UninstallProjFSIfNecessary. Moving it under a version directory
            // makes that cleanup unreachable.
            "Filter",
        };

        /// <summary>
        /// Files that stay at the flat install root when the flat copy is removed.
        ///
        /// Every enlistment's <c>.git\hooks\*.hooks</c> file holds the absolute
        /// path of <c>GVFS.Hooks.exe</c> as it was when the enlistment was cloned
        /// or last mounted. An enlistment that a flat install mounted still points
        /// at the flat path until it is mounted again, and an upgrade that keeps
        /// mounts running does not remount it.
        /// </summary>
        private static readonly string[] FilesRetainedAtFlatRoot = new[]
        {
            "GVFS.Hooks.exe",
        };

        private enum EntryKind
        {
            Plain,
            Link,
            Unreadable,
        }

        /// <summary>
        /// Copies a legacy flat install into <c>Versions\{its version}\</c>. The
        /// files are copied into a staging directory, and the staging directory is
        /// renamed to the version directory only after every file is in place. The
        /// flat install is not changed.
        /// </summary>
        public static bool TryCopyFlatInstall(string installRoot, Action<string> log, out string errorMessage)
        {
            errorMessage = null;

            if (!TryGetFlatInstall(installRoot, out string flatVersion, out string destination, out errorMessage))
            {
                return false;
            }

            if (flatVersion == null)
            {
                return true;
            }

            if (InstallLayout.HasPayload(destination))
            {
                // RemoveFlatInstall deletes a flat file only when this directory
                // holds a matching copy of it, so an incomplete directory here
                // costs nothing but the files that it lacks.
                log($"'{destination}' already holds version {flatVersion}");
                return true;
            }

            string staging = Path.Combine(InstallLayout.GetVersionsDirectory(installRoot), MigrationStagingPrefix + flatVersion);
            log($"Copying flat install {flatVersion} into '{destination}'");

            try
            {
                if (Directory.Exists(staging))
                {
                    log($"Removing the incomplete copy at '{staging}'");
                    Directory.Delete(staging, recursive: true);
                }

                if (Directory.Exists(destination))
                {
                    // A version directory without a payload is not one that this
                    // code created. Remove it only if it is empty; the non-recursive
                    // delete fails on anything else, and the migration stops.
                    Directory.Delete(destination);
                }

                List<string> files = CollectFlatPayloadFiles(installRoot, log, out int unreadable);
                if (unreadable > 0)
                {
                    errorMessage = $"{unreadable} entries of the flat install in '{installRoot}' cannot be read";
                    return false;
                }

                foreach (string source in files)
                {
                    string target = Path.Combine(staging, Path.GetRelativePath(installRoot, source));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(source, target, overwrite: false);
                }

                if (!InstallLayout.HasPayload(staging))
                {
                    errorMessage = $"The copy of the flat install in '{staging}' does not contain {InstallLayout.PayloadProbeFileName}";
                    return false;
                }

                Directory.Move(staging, destination);
                log($"Copied {files.Count} file(s)");
            }
            catch (Exception e)
            {
                errorMessage = $"Could not copy the flat install into '{destination}': {e}";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Deletes the payload of a legacy flat install after it was copied into
        /// its version directory. The installer calls this after the service
        /// registration and the machine PATH no longer point at the flat files.
        ///
        /// A flat file is deleted only when its version directory holds a copy of
        /// the same length. A file without a copy, a file that a running process
        /// still uses, and a directory that cannot be read all stay behind.
        /// <c>GVFS.exe</c> is deleted last and only when nothing else stays, so a
        /// later install sees the leftover flat install and tries again.
        /// </summary>
        /// <param name="serviceImagePath">
        /// The registered binary of the GVFS service. Removal refuses to run while
        /// it is outside <c>Versions\</c>, because the flat binary is then still
        /// the one the service starts.
        /// </param>
        public static void RemoveFlatInstall(string installRoot, string serviceImagePath, Action<string> log)
        {
            if (!TryGetFlatInstall(installRoot, out string flatVersion, out string destination, out string errorMessage))
            {
                log($"Not removing the flat install: {errorMessage}");
                return;
            }

            if (flatVersion == null)
            {
                return;
            }

            if (!InstallLayout.HasPayload(destination))
            {
                log($"Not removing the flat install: '{destination}' does not hold a copy of it");
                return;
            }

            string junctionPath = InstallLayout.GetCurrentJunctionPath(installRoot);
            if (!InstallLayout.HasPayload(junctionPath))
            {
                log($"Not removing the flat install: '{junctionPath}' does not resolve");
                return;
            }

            if (!InstallLayout.IsUnderDirectory(serviceImagePath, InstallLayout.GetVersionsDirectory(installRoot)))
            {
                log($"Not removing the flat install: the service is registered as '{serviceImagePath}'");
                return;
            }

            string flatProbe = Path.Combine(installRoot, InstallLayout.PayloadProbeFileName);
            List<string> files = CollectFlatPayloadFiles(installRoot, log, out int remaining);

            foreach (string file in files)
            {
                if (string.Equals(file, flatProbe, StringComparison.OrdinalIgnoreCase) || IsRetainedAtFlatRoot(installRoot, file))
                {
                    continue;
                }

                string copy = Path.Combine(destination, Path.GetRelativePath(installRoot, file));

                try
                {
                    if (!File.Exists(copy) || new FileInfo(copy).Length != new FileInfo(file).Length)
                    {
                        remaining++;
                        log($"Keeping '{file}': '{destination}' holds no copy of it");
                        continue;
                    }

                    File.Delete(file);
                }
                catch (Exception e)
                {
                    remaining++;
                    log($"Could not delete '{file}': {e.Message}");
                }
            }

            RemoveEmptyFlatDirectories(installRoot, log);

            if (remaining > 0)
            {
                log($"{remaining} flat entries stay. '{flatProbe}' stays too, so that a later install removes them.");
                return;
            }

            try
            {
                File.Delete(flatProbe);
                log("Removed the flat install");
            }
            catch (Exception e)
            {
                log($"Could not delete '{flatProbe}': {e.Message}");
            }
        }

        /// <summary>
        /// Finds a legacy flat install. Returns <c>true</c> with a <c>null</c>
        /// <paramref name="flatVersion"/> when there is none.
        /// </summary>
        private static bool TryGetFlatInstall(string installRoot, out string flatVersion, out string destination, out string errorMessage)
        {
            flatVersion = null;
            destination = null;
            errorMessage = null;

            string flatProbe = Path.Combine(installRoot, InstallLayout.PayloadProbeFileName);
            if (!File.Exists(flatProbe))
            {
                return true;
            }

            string version = InstallLayout.GetBinaryVersion(flatProbe);
            if (string.IsNullOrEmpty(version))
            {
                errorMessage = $"Could not read the file version of '{flatProbe}'";
                return false;
            }

            destination = InstallLayout.GetVersionDirectory(installRoot, version);
            if (destination == null)
            {
                errorMessage = $"'{flatProbe}' reports file version '{version}', which cannot name a version directory";
                return false;
            }

            flatVersion = version;
            return true;
        }

        /// <summary>
        /// Lists the files of a flat install without following links.
        /// <see cref="SearchOption.AllDirectories"/> follows junctions and symbolic
        /// links, so an elevated migration would copy, and later delete, files at
        /// a link's target — anywhere on the machine that the link points. Links
        /// are skipped. Entries whose attributes cannot be read are counted in
        /// <paramref name="unreadable"/>, so that the caller does not take an
        /// incomplete list as the whole install.
        /// </summary>
        private static List<string> CollectFlatPayloadFiles(string installRoot, Action<string> log, out int unreadable)
        {
            List<string> files = new List<string>();
            unreadable = 0;

            foreach (string file in Directory.GetFiles(installRoot))
            {
                if (!IsReservedRootFile(Path.GetFileName(file)))
                {
                    AddFile(file, files, log, ref unreadable);
                }
            }

            foreach (string directory in Directory.GetDirectories(installRoot))
            {
                if (!IsReservedRootDirectory(Path.GetFileName(directory)))
                {
                    CollectFilesWithoutFollowingLinks(directory, files, log, ref unreadable);
                }
            }

            return files;
        }

        private static void CollectFilesWithoutFollowingLinks(string directory, List<string> files, Action<string> log, ref int unreadable)
        {
            switch (GetEntryKind(directory, log))
            {
                case EntryKind.Link:
                    log($"Not migrating '{directory}': it is a link");
                    return;
                case EntryKind.Unreadable:
                    unreadable++;
                    return;
            }

            try
            {
                foreach (string file in Directory.GetFiles(directory))
                {
                    AddFile(file, files, log, ref unreadable);
                }

                foreach (string subdirectory in Directory.GetDirectories(directory))
                {
                    CollectFilesWithoutFollowingLinks(subdirectory, files, log, ref unreadable);
                }
            }
            catch (Exception e)
            {
                unreadable++;
                log($"Could not list '{directory}': {e.Message}");
            }
        }

        private static void AddFile(string file, List<string> files, Action<string> log, ref int unreadable)
        {
            switch (GetEntryKind(file, log))
            {
                case EntryKind.Plain:
                    files.Add(file);
                    break;
                case EntryKind.Link:
                    log($"Not migrating '{file}': it is a link");
                    break;
                default:
                    unreadable++;
                    break;
            }
        }

        private static EntryKind GetEntryKind(string path, Action<string> log)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ? EntryKind.Link : EntryKind.Plain;
            }
            catch (Exception e)
            {
                log($"Could not read the attributes of '{path}': {e.Message}");
                return EntryKind.Unreadable;
            }
        }

        private static void RemoveEmptyFlatDirectories(string installRoot, Action<string> log)
        {
            foreach (string directory in Directory.GetDirectories(installRoot))
            {
                if (IsReservedRootDirectory(Path.GetFileName(directory)) || GetEntryKind(directory, log) != EntryKind.Plain)
                {
                    continue;
                }

                try
                {
                    if (Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories).Length == 0)
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                }
                catch (Exception e)
                {
                    log($"Could not remove '{directory}': {e.Message}");
                }
            }
        }

        private static bool IsReservedRootDirectory(string name)
        {
            foreach (string reserved in ReservedRootDirectories)
            {
                if (string.Equals(name, reserved, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsRetainedAtFlatRoot(string installRoot, string file)
        {
            if (!string.Equals(Path.GetDirectoryName(file), installRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string name = Path.GetFileName(file);
            foreach (string retained in FilesRetainedAtFlatRoot)
            {
                if (string.Equals(name, retained, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsReservedRootFile(string name)
        {
            // The uninstaller and its data belong to the install root, not to any
            // single version.
            return name.StartsWith("unins", StringComparison.OrdinalIgnoreCase);
        }
    }
}
