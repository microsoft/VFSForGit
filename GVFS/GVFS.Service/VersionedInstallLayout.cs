using GVFS.Common;
using GVFS.Platform.Windows;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace GVFS.Service
{
    /// <summary>
    /// Applies the on-disk install layout described by
    /// <see cref="InstallLayout"/>: copies a legacy flat install into its own
    /// version directory, points <c>{app}\Current</c> at the installed version,
    /// and removes the flat copy after the service registration has moved off it.
    ///
    /// The installer calls in through <c>GVFS.Service.exe --set-current-version</c>
    /// and <c>--remove-flat-install</c>, because Inno Setup cannot issue the FSCTL
    /// that retargets a junction in place. The installer holds a machine-wide
    /// mutex for the whole installation, so these operations take no lock of
    /// their own.
    ///
    /// A flat install is copied, not moved. The service registration and the
    /// machine PATH point at the flat files until the installer moves them to the
    /// versioned layout, so the flat files must stay intact until then. An
    /// interrupted or failed run therefore always leaves a working install.
    /// </summary>
    public static class VersionedInstallLayout
    {
        /// <summary>
        /// Prefix of the directory that a flat install is copied into before it is
        /// renamed to its version directory. The rename is what makes a version
        /// directory appear, so a copy that is interrupted never looks complete.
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

        /// <summary>
        /// Runs the installer-side layout update: secure the layout directories,
        /// copy a flat install into its version directory, and activate
        /// <paramref name="version"/>. The flat install is left in place; see
        /// <see cref="RemoveFlatInstall"/>.
        /// </summary>
        public static bool TryApplyLayout(string installRoot, string version, Action<string> log, out string errorMessage)
        {
            if (!TrySecureLayoutDirectories(installRoot, out errorMessage))
            {
                return false;
            }

            if (!TryCopyFlatInstall(installRoot, log, out errorMessage))
            {
                return false;
            }

            return TryActivateVersion(installRoot, version, log, out errorMessage);
        }

        /// <summary>
        /// Points <c>{app}\Current</c> at <c>{app}\Versions\{version}</c>, creating
        /// the junction when it is absent and retargeting it in place when it is
        /// present. The version directory is validated first, so the junction never
        /// points at a directory without a payload. If the junction does not
        /// resolve afterwards, it is put back the way it was.
        /// </summary>
        public static bool TryActivateVersion(string installRoot, string version, Action<string> log, out string errorMessage)
        {
            errorMessage = null;

            string versionDirectory = InstallLayout.GetVersionDirectory(installRoot, version);
            if (versionDirectory == null)
            {
                errorMessage = $"'{version}' is not a valid version directory name";
                return false;
            }

            if (!InstallLayout.HasPayload(versionDirectory))
            {
                errorMessage = $"Version directory '{versionDirectory}' does not contain {InstallLayout.PayloadProbeFileName}";
                return false;
            }

            string junctionPath = InstallLayout.GetCurrentJunctionPath(installRoot);

            // Remember the current state. Retargeting is a single committed
            // operation, so a junction that fails its post-check would otherwise be
            // left pointing at the directory that just failed.
            bool junctionExisted = Directory.Exists(junctionPath);
            string previousTarget = null;
            if (junctionExisted &&
                DirectoryJunction.TryGetTarget(junctionPath, out string existingTarget, out _))
            {
                previousTarget = existingTarget;
            }

            log($"Pointing '{junctionPath}' at '{versionDirectory}'");

            if (!DirectoryJunction.TryCreateOrUpdate(junctionPath, versionDirectory, out errorMessage))
            {
                if (!junctionExisted)
                {
                    // The directory can be created before the reparse point fails to
                    // set. An empty directory named Current is not a junction, so
                    // every later activation would refuse to touch it.
                    RemoveJunction(junctionPath, log);
                }

                return false;
            }

            // Prove the junction resolves. A junction can be set successfully and
            // still be unusable, so re-probe through it rather than trusting the
            // return code.
            if (!InstallLayout.HasPayload(junctionPath))
            {
                errorMessage = $"'{junctionPath}' does not resolve to {InstallLayout.PayloadProbeFileName} after retargeting";
                if (junctionExisted)
                {
                    RestorePreviousTarget(junctionPath, previousTarget, log);
                }
                else
                {
                    RemoveJunction(junctionPath, log);
                }

                return false;
            }

            return true;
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
                // A version directory only appears through a completed copy or a
                // completed install, so a payload here is a complete one.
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

                int copied = 0;
                foreach (string source in EnumerateFlatPayloadFiles(installRoot, log))
                {
                    string target = Path.Combine(staging, Path.GetRelativePath(installRoot, source));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(source, target, overwrite: false);
                    copied++;
                }

                if (!InstallLayout.HasPayload(staging))
                {
                    errorMessage = $"The copy of the flat install in '{staging}' does not contain {InstallLayout.PayloadProbeFileName}";
                    return false;
                }

                Directory.Move(staging, destination);
                log($"Copied {copied} file(s)");
            }
            catch (Exception e)
            {
                errorMessage = $"Could not copy the flat install into '{destination}': {e.Message}";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Deletes the payload of a legacy flat install after it was copied into
        /// its version directory and <c>{app}\Current</c> resolves. The installer
        /// calls this only after the service registration and the machine PATH no
        /// longer point at the flat files.
        ///
        /// Deletion is best effort. A file that a running process still uses, such
        /// as the image of a mount that the upgrade kept running, stays behind.
        /// <c>GVFS.exe</c> is deleted last and only when everything else is gone,
        /// so that a later install sees the leftover flat install and tries again.
        /// </summary>
        public static void RemoveFlatInstall(string installRoot, Action<string> log)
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

            if (!InstallLayout.HasPayload(InstallLayout.GetCurrentJunctionPath(installRoot)))
            {
                log($"Not removing the flat install: '{InstallLayout.GetCurrentJunctionPath(installRoot)}' does not resolve");
                return;
            }

            string flatProbe = Path.Combine(installRoot, InstallLayout.PayloadProbeFileName);
            List<string> files = new List<string>(EnumerateFlatPayloadFiles(installRoot, log));

            int remaining = 0;
            foreach (string file in files)
            {
                if (string.Equals(file, flatProbe, StringComparison.OrdinalIgnoreCase) || IsRetainedAtFlatRoot(installRoot, file))
                {
                    continue;
                }

                try
                {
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
                log($"{remaining} flat file(s) are still in use. '{flatProbe}' stays, so that a later install removes them.");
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

            string version = GetFileVersion(flatProbe);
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
        /// Restricts <c>Versions\</c> to administrators and SYSTEM for write, and
        /// everyone else for read and execute.
        ///
        /// The LocalSystem service runs its own binary from a version directory,
        /// so anyone who can write to these directories controls what LocalSystem
        /// runs. The default install root carries a restrictive inherited ACL, but
        /// the layout must not depend on where it happens to be installed.
        /// </summary>
        private static bool TrySecureLayoutDirectories(string installRoot, out string errorMessage)
        {
            errorMessage = null;

            try
            {
                DirectorySecurity security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                WindowsFileSystem.AddUsersAccessRulesToDirectorySecurity(security, grantUsersModifyPermissions: false);
                WindowsFileSystem.AddAdminAccessRulesToDirectorySecurity(security);

                // Inheritance is switched off above, so SYSTEM has to be granted
                // explicitly or the service loses access to its own binaries.
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));

                string versionsDirectory = InstallLayout.GetVersionsDirectory(installRoot);
                Directory.CreateDirectory(versionsDirectory);
                new DirectoryInfo(versionsDirectory).SetAccessControl(security);

                // The junction is deliberately left alone. SetAccessControl
                // follows a reparse point, so securing 'Current' would write the
                // protected ACL onto whatever it points at. Every version directory
                // already inherits the ACL from Versions.
            }
            catch (Exception e)
            {
                errorMessage = $"Could not secure the install layout directories under '{installRoot}': {e.Message}";
                return false;
            }

            return true;
        }

        private static void RestorePreviousTarget(string junctionPath, string previousTarget, Action<string> log)
        {
            if (string.IsNullOrEmpty(previousTarget))
            {
                return;
            }

            if (DirectoryJunction.TryCreateOrUpdate(junctionPath, previousTarget, out string restoreError))
            {
                log($"Restored '{junctionPath}' to '{previousTarget}'");
            }
            else
            {
                log($"Could not restore '{junctionPath}' to '{previousTarget}': {restoreError}");
            }
        }

        private static void RemoveJunction(string junctionPath, Action<string> log)
        {
            try
            {
                // A non-recursive delete removes a junction or an empty directory
                // without touching the junction's target.
                if (Directory.Exists(junctionPath))
                {
                    Directory.Delete(junctionPath);
                    log($"Removed '{junctionPath}'");
                }
            }
            catch (Exception e)
            {
                log($"Could not remove '{junctionPath}': {e.Message}");
            }
        }

        private static IEnumerable<string> EnumerateFlatPayloadFiles(string installRoot, Action<string> log)
        {
            foreach (string file in Directory.GetFiles(installRoot))
            {
                if (!IsReservedRootFile(Path.GetFileName(file)))
                {
                    yield return file;
                }
            }

            foreach (string directory in Directory.GetDirectories(installRoot))
            {
                if (IsReservedRootDirectory(Path.GetFileName(directory)))
                {
                    continue;
                }

                foreach (string file in EnumerateFilesWithoutFollowingLinks(directory, log))
                {
                    yield return file;
                }
            }
        }

        /// <summary>
        /// Walks <paramref name="directory"/> without descending through reparse
        /// points. <see cref="SearchOption.AllDirectories"/> follows junctions and
        /// symbolic links, so an elevated migration would copy, and later delete,
        /// files in a linked directory's target — anywhere on the machine that the
        /// link points.
        /// </summary>
        private static IEnumerable<string> EnumerateFilesWithoutFollowingLinks(string directory, Action<string> log)
        {
            if (IsReparsePoint(directory, log))
            {
                log($"Not migrating '{directory}': it is a link, or its attributes cannot be read");
                yield break;
            }

            foreach (string file in Directory.GetFiles(directory))
            {
                yield return file;
            }

            foreach (string subdirectory in Directory.GetDirectories(directory))
            {
                foreach (string file in EnumerateFilesWithoutFollowingLinks(subdirectory, log))
                {
                    yield return file;
                }
            }
        }

        private static bool IsReparsePoint(string directory, Action<string> log)
        {
            try
            {
                return (new DirectoryInfo(directory).Attributes & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception e)
            {
                // Treat anything unreadable as a link. Skipping it leaves the files
                // in place, which is recoverable; deleting them may not be.
                log($"Could not read the attributes of '{directory}': {e.Message}");
                return true;
            }
        }

        private static void RemoveEmptyFlatDirectories(string installRoot, Action<string> log)
        {
            foreach (string directory in Directory.GetDirectories(installRoot))
            {
                if (IsReservedRootDirectory(Path.GetFileName(directory)) || IsReparsePoint(directory, log))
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

        private static string GetFileVersion(string path)
        {
            try
            {
                return FileVersionInfo.GetVersionInfo(path).FileVersion;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
