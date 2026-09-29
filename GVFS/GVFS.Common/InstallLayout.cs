using System;
using System.IO;

namespace GVFS.Common
{
    /// <summary>
    /// The on-disk shape of an installation:
    ///
    ///   {app}\Current              junction to the active version
    ///   {app}\Versions\{version}\  one directory per installed version
    ///
    /// The machine PATH entry points at <c>{app}\Current</c>, so a new release
    /// adds a version directory and retargets the junction. The service registration points directly at its
    /// version directory, because only the service control manager launches the
    /// service and every install stops it and registers the new binary.
    ///
    /// Processes resolve their own siblings through the junction-resolved image
    /// path (see <see cref="ProcessHelper.GetCurrentProcessLocation"/>), so a
    /// running mount and the hooks it installs keep using the version the mount
    /// was loaded from after <c>Current</c> is retargeted.
    ///
    /// This type holds the parts of that contract every consumer needs — path
    /// shape and "is a payload really here" — so that tests, scripts and filter
    /// code do not each re-derive it. The operations that mutate the layout live
    /// in <c>GVFS.Service.VersionedInstallLayout</c>, because retargeting a
    /// junction in place needs platform code that this assembly cannot reference.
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
        /// <paramref name="version"/> is not a name this layout can hold.
        ///
        /// The version is never concatenated blindly. A rooted, relative or
        /// otherwise non-simple name would place — or appear to place — the
        /// payload outside the install root, and the caller uses the result to
        /// retarget the junction that the LocalSystem service resolves through.
        /// </summary>
        public static string GetVersionDirectory(string installRoot, string version)
        {
            if (!IsValidVersionDirectoryName(version))
            {
                return null;
            }

            string versionsDirectory = GetVersionsDirectory(installRoot);
            string combined = Path.GetFullPath(Path.Combine(versionsDirectory, version));

            // Prove the result really is an immediate child of Versions\ rather
            // than trusting the name check alone.
            string parent = Path.GetDirectoryName(combined);
            if (parent == null ||
                !string.Equals(
                    parent.TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(versionsDirectory).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return combined;
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="version"/> is a single path
        /// segment that names nothing but a version.
        /// </summary>
        public static bool IsValidVersionDirectoryName(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                return false;
            }

            if (version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return false;
            }

            if (version.IndexOf(Path.DirectorySeparatorChar) >= 0 ||
                version.IndexOf(Path.AltDirectorySeparatorChar) >= 0 ||
                version.IndexOf(Path.VolumeSeparatorChar) >= 0)
            {
                return false;
            }

            // "." and ".." are legal file names to the character check above but
            // resolve to directories outside Versions\. A trailing dot or space is
            // also stripped by Win32 path canonicalization, so it would name a
            // different directory than the one requested. Version.TryParse accepts
            // surrounding whitespace, so a padded name would produce a directory
            // whose name does not match the version string.
            if (version == "." || version == ".." ||
                version.Trim() != version ||
                version.EndsWith(".", StringComparison.Ordinal))
            {
                return false;
            }

            return Version.TryParse(version, out _);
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
        /// Resolves the directory that holds the active version's binaries for an
        /// installation that contains <paramref name="binaryDirectory"/>.
        ///
        /// With the versioned layout that is <c>{app}\Current</c>. Without a
        /// <c>Current</c> junction it is the install root itself, which holds a
        /// legacy flat install or a development build. A version directory is
        /// never the answer on its own: a binary under <c>Versions\</c> is not
        /// proof that its version is the active one, and an install root with
        /// <c>Versions\</c> but no <c>Current</c> is broken.
        ///
        /// The probe is a payload file, not the directory. A junction whose target
        /// is missing still reports <see cref="Directory.Exists(string)"/> as
        /// <c>true</c>.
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
    }
}
