using GVFS.Common.Tracing;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace GVFS.Platform.Windows
{
    public sealed class WindowsLogRetentionDirectory : LogRetentionDirectory
    {
        private const uint ReadAttributes = 0x80;
        private const uint ReadFile = ReadAttributes | 1;
        private const uint DeleteAccess = 0x10000;
        private const uint OpenReparsePoint = 0x200000;
        private const uint BackupSemantics = 0x2000000;
        private const int SharingViolation = 32;
        private const int LockViolation = 33;

        private readonly string path;
        private readonly List<SafeFileHandle> directoryHandles = new List<SafeFileHandle>();
        private SafeFileHandle cleanupLock;
        private bool disposed;

        public WindowsLogRetentionDirectory(string path)
        {
            this.path = Path.GetFullPath(path);
            try
            {
                // Pin each ancestor against rename/replacement before inspecting its child.
                string current = Path.GetPathRoot(this.path);
                this.PinDirectory(current);
                foreach (string component in this.path.Substring(current.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, component);
                    this.PinDirectory(current);
                }
            }
            catch
            {
                this.Dispose();
                throw;
            }
        }

        public override bool TryAcquireCleanupLock()
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (this.cleanupLock != null)
            {
                return true;
            }

            // Write access excludes competing cleanup handles without changing existing contents.
            SafeFileHandle handle = CreateFile(
                Path.Combine(this.path, CleanupLockFileName),
                ReadFile | 2 /* FILE_WRITE_DATA */,
                FileShare.Read,
                IntPtr.Zero,
                FileMode.OpenOrCreate,
                OpenReparsePoint,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error == SharingViolation || error == LockViolation)
                {
                    return false;
                }

                throw new Win32Exception(error, "Cannot acquire the log cleanup lock.");
            }

            if (!GetFileInformationByHandle(handle, out FileInformation info))
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Cannot inspect the log cleanup lock.");
            }

            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                handle.Dispose();
                throw new IOException("The log cleanup lock must be a regular file.");
            }

            this.cleanupLock = handle;
            return true;
        }

        public override List<LogRetentionFile> ReadFiles(out int inaccessibleFiles)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            inaccessibleFiles = 0;
            List<LogRetentionFile> files = new List<LogRetentionFile>();
            foreach (string name in Directory.EnumerateFiles(this.path, "*", SearchOption.TopDirectoryOnly))
            {
                if (!LogRetentionFile.TryParse(Path.GetFileName(name), out LogRetentionFile file))
                {
                    continue;
                }

                using (SafeFileHandle handle = Open(name, ReadFile, FileShare.None))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (!handle.IsInvalid)
                    {
                        if (TryReadInformation(handle, file, readReadiness: true))
                        {
                            if (!file.IsDirectory)
                            {
                                files.Add(file);
                            }
                        }
                        else
                        {
                            inaccessibleFiles++;
                        }

                        continue;
                    }

                    file.IsInUse = error == SharingViolation || error == LockViolation;
                }

                using (SafeFileHandle handle = Open(name, ReadFile, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (!handle.IsInvalid && TryReadInformation(handle, file, readReadiness: true))
                    {
                        // A non-sharing failure still makes this file ineligible for deletion.
                        file.IsUnsafe |= !file.IsInUse;
                        file.IsInaccessible |= !file.IsInUse;
                        if (!file.IsDirectory)
                        {
                            files.Add(file);
                        }
                    }
                    else
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error != 2 && error != 3)
                        {
                            inaccessibleFiles++;
                        }
                    }
                }
            }

            return files;
        }

        public override bool TryDelete(LogRetentionFile file, out int errorCode)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            errorCode = 0;
            if (!LogRetentionFile.TryParse(file.Name, out LogRetentionFile current) ||
                !string.Equals(Path.GetFileName(file.Name), file.Name, StringComparison.Ordinal))
            {
                throw new ArgumentException("Expected a managed log basename.", nameof(file));
            }

            using (SafeFileHandle handle = Open(Path.Combine(this.path, file.Name), ReadFile | DeleteAccess, FileShare.None))
            {
                if (handle.IsInvalid)
                {
                    errorCode = Marshal.GetLastWin32Error();
                    return false;
                }

                if (!TryReadInformation(handle, current))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    return false;
                }

                if (current.IsUnsafe || current.FileId != file.FileId || current.VolumeId != file.VolumeId ||
                    current.Length != file.Length || current.LastWriteTimeUtc != file.LastWriteTimeUtc)
                {
                    // A changed snapshot is retried on the next pass, never deleted speculatively.
                    errorCode = 1237; // ERROR_RETRY
                    return false;
                }

                byte deleteFile = 1;
                if (!SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, ref deleteFile, sizeof(byte)))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    return false;
                }

                return true;
            }
        }

        public override void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            this.cleanupLock?.Dispose();
            this.cleanupLock = null;
            for (int i = this.directoryHandles.Count - 1; i >= 0; i--)
            {
                this.directoryHandles[i].Dispose();
            }

            this.directoryHandles.Clear();
        }

        private static SafeFileHandle Open(string path, uint access, FileShare share, bool directory = false)
        {
            return CreateFile(path, access, share, IntPtr.Zero, FileMode.Open, OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
        }

        private static bool TryReadInformation(SafeFileHandle handle, LogRetentionFile file, bool readReadiness = false)
        {
            if (!GetFileInformationByHandle(handle, out FileInformation info))
            {
                return false;
            }

            file.IsUnsafe = (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.ReadOnly)) != 0;
            file.IsReparsePoint = (info.Attributes & FileAttributes.ReparsePoint) != 0;
            file.IsDirectory = (info.Attributes & FileAttributes.Directory) != 0;
            file.Length = ((long)info.SizeHigh << 32) | info.SizeLow;
            file.LastWriteTimeUtc = DateTime.FromFileTimeUtc(info.LastWriteTime);
            file.CreationTimeUtc = DateTime.FromFileTimeUtc(info.CreationTime);
            file.FileId = ((ulong)info.IndexHigh << 32) | info.IndexLow;
            file.VolumeId = info.Volume;
            if (readReadiness && file.Part > 0 && !file.IsDirectory && !file.IsReparsePoint)
            {
                try
                {
                    using FileStream stream = new FileStream(handle, FileAccess.Read);
                    file.IsCompleteSegment = LogFileDiscovery.IsCompleteSegment(stream);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    file.IsCompleteSegment = false;
                    file.IsUnsafe = true;
                    file.IsInaccessible = true;
                }
            }

            return true;
        }

        private void PinDirectory(string path)
        {
            SafeFileHandle handle = Open(path, ReadAttributes, FileShare.Read, directory: true);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Cannot open the log directory or an ancestor.");
            }

            this.directoryHandles.Add(handle);
            if (!GetFileInformationByHandle(handle, out FileInformation info))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect the log directory or an ancestor.");
            }

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || (info.Attributes & FileAttributes.Directory) == 0)
            {
                throw new IOException("Log retention does not follow directory reparse points.");
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string name,
            uint access,
            FileShare share,
            IntPtr security,
            FileMode mode,
            uint flags,
            IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref byte information, int size);

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct FileInformation
        {
            public FileAttributes Attributes;
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public uint Volume;
            public uint SizeHigh;
            public uint SizeLow;
            public uint Links;
            public uint IndexHigh;
            public uint IndexLow;
        }
    }
}
