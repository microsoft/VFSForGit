using GVFS.Platform.Windows;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace GVFS.Service
{
    /// <summary>
    /// The on-disk shape of an installation, and activation of a version in it:
    ///
    ///   {app}\Current              junction to the active version
    ///   {app}\Versions\{version}\  one directory per installed version
    ///
    /// The machine PATH entry points at <c>{app}\Current</c>, so a new release
    /// adds a version directory and retargets the junction. The service
    /// registration points directly at its version directory, because only the
    /// service control manager starts the service and every install stops it and
    /// registers the new binary.
    ///
    /// Processes resolve their own siblings through the junction-resolved image
    /// path (see <see cref="GVFS.Common.ProcessHelper.GetCurrentProcessLocation"/>),
    /// so a running mount and the hooks it installs keep using the version the
    /// mount was loaded from after <c>Current</c> is retargeted.
    /// </summary>
    public static class InstallLayout
    {
        public const string VersionsDirectoryName = "Versions";
        public const string CurrentDirectoryName = "Current";

        /// <summary>
        /// Payload file used to prove that a version directory, or the junction
        /// that points at one, actually resolves to installed binaries. Probing
        /// the directory is not enough: a junction whose target is missing still
        /// reports <see cref="Directory.Exists(string)"/> as <c>true</c>.
        /// </summary>
        public const string PayloadProbeFileName = "GVFS.exe";

        /// <summary>
        /// Returns the install root for a binary running from
        /// <paramref name="binaryDirectory"/>. Handles both the versioned layout
        /// ({app}\Versions\{version} and {app}\Current) and the legacy flat layout,
        /// where the binaries sit directly in the install root.
        /// </summary>
        public static string GetInstallRoot(string binaryDirectory)
        {
            string trimmed = binaryDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(trimmed);

            if (!string.IsNullOrEmpty(parent) &&
                string.Equals(Path.GetFileName(parent), VersionsDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                // {app}\Versions\{version} -> {app}
                return Path.GetDirectoryName(parent);
            }

            if (string.Equals(Path.GetFileName(trimmed), CurrentDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(parent))
            {
                // {app}\Current -> {app}
                return parent;
            }

            return trimmed;
        }

        public static string GetCurrentJunctionPath(string installRoot)
        {
            return Path.Combine(installRoot, CurrentDirectoryName);
        }

        public static string GetVersionsDirectory(string installRoot)
        {
            return Path.Combine(installRoot, VersionsDirectoryName);
        }

        /// <summary>
        /// Returns the directory for <paramref name="version"/> under
        /// <paramref name="installRoot"/>, or <c>null</c> when
        /// <paramref name="version"/> is not a valid version name. A valid name
        /// holds only digits and dots, so the result is always an immediate child
        /// of <c>Versions\</c>.
        /// </summary>
        public static string GetVersionDirectory(string installRoot, string version)
        {
            if (!IsValidVersionDirectoryName(version))
            {
                return null;
            }

            return Path.GetFullPath(Path.Combine(GetVersionsDirectory(installRoot), version));
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="version"/> is a canonical
        /// version: two to four dot-separated decimal components, each without a
        /// sign, whitespace, or leading zero, and each no larger than
        /// <see cref="int.MaxValue"/>.
        ///
        /// The name becomes a directory under <c>Versions\</c> and an installer
        /// argument, so it must be a single path segment. It must also be the only
        /// spelling of its version. <see cref="Version.TryParse(string, out Version)"/>
        /// accepts "+1.0", "1 .0", and "01.0", which would give one version more
        /// than one directory.
        /// </summary>
        public static bool IsValidVersionDirectoryName(string version)
        {
            if (string.IsNullOrEmpty(version))
            {
                return false;
            }

            string[] components = version.Split('.');
            if (components.Length < 2 || components.Length > 4)
            {
                return false;
            }

            foreach (string component in components)
            {
                if (component.Length == 0 || (component.Length > 1 && component[0] == '0'))
                {
                    return false;
                }

                foreach (char c in component)
                {
                    if (c < '0' || c > '9')
                    {
                        return false;
                    }
                }

                if (!int.TryParse(component, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Returns the version that names the version directory of the binary at
        /// <paramref name="path"/>, or <c>null</c> when the binary has no version.
        /// This is the fixed file version, "major.minor.build.private", which is
        /// also what the installer names its version directory after. The
        /// FileVersion string resource can differ from it: Inno Setup, for
        /// example, pads it with spaces.
        /// </summary>
        public static string GetBinaryVersion(string path)
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                if (info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0 && info.FilePrivatePart == 0)
                {
                    return null;
                }

                return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Returns <c>true</c> if the given directory holds installed binaries.
        /// </summary>
        public static bool HasPayload(string directory)
        {
            return !string.IsNullOrEmpty(directory) &&
                File.Exists(Path.Combine(directory, PayloadProbeFileName));
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="path"/> is inside
        /// <paramref name="directory"/>, at any depth.
        /// </summary>
        public static bool IsUnderDirectory(string path, string directory)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(path);
                string fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return fullPath.StartsWith(fullDirectory, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Resolves the directory that holds the active version's binaries for an
        /// installation that contains <paramref name="binaryDirectory"/>.
        ///
        /// With the versioned layout that is <c>{app}\Current</c>. Without a
        /// <c>Current</c> junction it is the install root itself, which holds a
        /// legacy flat install or a development build. A version directory is
        /// never the answer on its own: a binary under <c>Versions\</c> is not
        /// proof that its version is the active one, and an install root with
        /// <c>Versions\</c> but no <c>Current</c> is broken.
        /// </summary>
        public static bool TryGetActivePayloadDirectory(string binaryDirectory, out string payloadDirectory, out string errorMessage)
        {
            payloadDirectory = null;
            errorMessage = null;

            string installRoot = GetInstallRoot(binaryDirectory);
            string currentDir = GetCurrentJunctionPath(installRoot);

            if (HasPayload(currentDir))
            {
                payloadDirectory = currentDir;
                return true;
            }

            if (Directory.Exists(currentDir))
            {
                errorMessage =
                    $"'{currentDir}' exists but does not contain {PayloadProbeFileName}. " +
                    "The junction to the active version is broken; reinstall VFS for Git.";
                return false;
            }

            if (HasPayload(installRoot))
            {
                payloadDirectory = installRoot;
                return true;
            }

            errorMessage =
                $"Could not find {PayloadProbeFileName} in '{currentDir}' or '{installRoot}'. " +
                "The installation is incomplete; reinstall VFS for Git.";
            return false;
        }

        /// <summary>
        /// Runs the installer-side layout update: copy a flat install into its
        /// version directory, then activate <paramref name="version"/>. The flat
        /// install is left in place; see <see cref="FlatInstallMigration"/>.
        /// </summary>
        public static bool TryApplyLayout(string installRoot, string version, Action<string> log, out string errorMessage)
        {
            // Everything below writes through Versions\ with elevation. A link
            // there would send those writes, and the service binary, anywhere the
            // link points.
            string versionsDirectory = GetVersionsDirectory(installRoot);
            if (Directory.Exists(versionsDirectory) && !IsPlainDirectory(versionsDirectory))
            {
                errorMessage = $"'{versionsDirectory}' is a link, or its attributes cannot be read";
                return false;
            }

            if (!FlatInstallMigration.TryCopyFlatInstall(installRoot, log, out errorMessage))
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

            string versionDirectory = GetVersionDirectory(installRoot, version);
            if (versionDirectory == null)
            {
                errorMessage = $"'{version}' is not a valid version directory name";
                return false;
            }

            if (!HasPayload(versionDirectory))
            {
                errorMessage = $"Version directory '{versionDirectory}' does not contain {PayloadProbeFileName}";
                return false;
            }

            string junctionPath = GetCurrentJunctionPath(installRoot);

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

            // A junction can be set successfully and still be unusable, so re-probe
            // through it rather than trusting the return code.
            if (!HasPayload(junctionPath))
            {
                errorMessage = $"'{junctionPath}' does not resolve to {PayloadProbeFileName} after retargeting";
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
        /// Returns <c>true</c> for a directory that is not a reparse point. A
        /// directory whose attributes cannot be read is not plain.
        /// </summary>
        private static bool IsPlainDirectory(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
            }
            catch (Exception)
            {
                return false;
            }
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
    }
}
