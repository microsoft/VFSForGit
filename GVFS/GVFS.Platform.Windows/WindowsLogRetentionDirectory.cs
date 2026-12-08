using GVFS.Common.Tracing;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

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
        private const int InvalidData = 13;
        private static readonly long MaximumFileTime = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).ToFileTimeUtc();

        private readonly string path;
        private readonly string finalDirectoryPath;
        private readonly List<SafeFileHandle> directoryHandles = new List<SafeFileHandle>();
        private bool disposed;

        public WindowsLogRetentionDirectory(string path)
        {
            this.path = Path.GetFullPath(path);
            try
            {
                // Pin each ancestor against rename/replacement before inspecting its child.
                string current = Path.GetPathRoot(this.path);
                this.PinDirectory(current);
                string finalParent = GetFinalPath(this.directoryHandles[this.directoryHandles.Count - 1]).TrimEnd('\\');
                foreach (string component in this.path.Substring(current.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, component);
                    this.PinDirectory(current);
                    string finalChild = GetFinalPath(this.directoryHandles[this.directoryHandles.Count - 1]).TrimEnd('\\');
                    int separator = finalChild.LastIndexOf('\\');
                    if (separator < 0 || !string.Equals(
                        finalChild.Substring(0, separator), finalParent, StringComparison.Ordinal))
                    {
                        throw new IOException("A log directory ancestor changed during inspection.");
                    }

                    finalParent = finalChild;
                }

                this.finalDirectoryPath = finalParent;
            }
            catch
            {
                this.Dispose();
                throw;
            }
        }

        public override List<LogRetentionFile> ReadFiles(out int inaccessibleFiles, CancellationToken cancellation = default)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            cancellation.ThrowIfCancellationRequested();
            inaccessibleFiles = 0;
            List<LogRetentionFile> files = new List<LogRetentionFile>();
            foreach (string name in Directory.EnumerateFiles(this.path, "*", SearchOption.TopDirectoryOnly))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!LogRetentionFile.TryParse(Path.GetFileName(name), out LogRetentionFile file))
                {
                    continue;
                }

                using (SafeFileHandle handle = Open(name, ReadFile, FileShare.None))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (!handle.IsInvalid)
                    {
                        if (this.TryReadInformation(handle, file, readReadiness: true))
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
                    if (!file.IsInUse && error != 2 && error != 3)
                    {
                        this.FirstFailure ??= new Win32Exception(error, "Cannot open a managed log file exclusively.");
                    }
                }

                using (SafeFileHandle handle = Open(name, ReadFile, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (!handle.IsInvalid && this.TryReadInformation(handle, file, readReadiness: true))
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
                            if (error != SharingViolation && error != LockViolation)
                            {
                                this.FirstFailure ??= new Win32Exception(error, "Cannot read managed log metadata.");
                            }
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

                if (!this.TryReadInformation(handle, current))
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

        private bool TryReadInformation(SafeFileHandle handle, LogRetentionFile file, bool readReadiness = false)
        {
            if (!GetFileInformationByHandle(handle, out FileInformation info))
            {
                this.FirstFailure ??= new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect a managed log file.");
                return false;
            }

            if (info.LastWriteTime < 0 || info.LastWriteTime > MaximumFileTime ||
                info.CreationTime < 0 || info.CreationTime > MaximumFileTime ||
                (info.SizeHigh & 0x80000000) != 0)
            {
                this.FirstFailure ??= new InvalidDataException(
                    $"Log '{file.Name}' has invalid native metadata: LastWriteTime={info.LastWriteTime}, CreationTime={info.CreationTime}, SizeHigh={info.SizeHigh}.");
                Marshal.SetLastPInvokeError(InvalidData);
                return false;
            }

            if (!GetFileInformationByHandleEx(handle, 18 /* FileIdInfo */, out FileIdInformation identity, Marshal.SizeOf<FileIdInformation>()))
            {
                this.FirstFailure ??= new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read a managed log file identity.");
                return false;
            }

            file.IsUnsafe = (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.ReadOnly)) != 0;
            file.IsReparsePoint = (info.Attributes & FileAttributes.ReparsePoint) != 0;
            file.IsDirectory = (info.Attributes & FileAttributes.Directory) != 0;
            file.Length = ((long)info.SizeHigh << 32) | info.SizeLow;
            file.LastWriteTimeUtc = DateTime.FromFileTimeUtc(info.LastWriteTime);
            file.CreationTimeUtc = DateTime.FromFileTimeUtc(info.CreationTime);
            file.FileId = identity.Id;
            file.VolumeId = identity.Volume;
            if (!file.IsDirectory && !file.IsReparsePoint)
            {
                try
                {
                    string finalPath = GetFinalPath(handle);
                    int separator = finalPath.LastIndexOf('\\');
                    if (separator < 0 || !string.Equals(
                        finalPath.Substring(0, separator), this.finalDirectoryPath, StringComparison.Ordinal))
                    {
                        this.FirstFailure ??= new IOException("A managed log file resolved outside the approved log directory.");
                        Marshal.SetLastPInvokeError(InvalidData);
                        return false;
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is Win32Exception)
                {
                    this.FirstFailure ??= e;
                    Marshal.SetLastPInvokeError(e is Win32Exception native ? native.NativeErrorCode : InvalidData);
                    return false;
                }
            }

            if (readReadiness && file.Part > 0 && !file.IsDirectory && !file.IsReparsePoint)
            {
                try
                {
                    using FileStream stream = new FileStream(handle, FileAccess.Read);
                    file.IsCompleteSegment = LogFileDiscovery.IsCompleteSegment(stream);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    this.FirstFailure ??= new IOException($"Cannot inspect segment '{file.Name}'.", e);
                    file.IsCompleteSegment = false;
                    file.IsUnsafe = true;
                    file.IsInaccessible = true;
                }
            }

            return true;
        }

        private void PinDirectory(string path)
        {
            SafeFileHandle handle = Open(path, ReadFile, FileShare.ReadWrite, directory: true);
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

        private static string GetFinalPath(SafeFileHandle handle)
        {
            StringBuilder buffer = new StringBuilder(512);
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 2 /* VOLUME_NAME_NT */);
            if (length >= buffer.Capacity && length <= 32768)
            {
                buffer = new StringBuilder((int)length + 1);
                length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 2);
            }

            if (length == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot resolve a managed log handle.");
            }

            if (length >= buffer.Capacity)
            {
                throw new IOException("The resolved log path exceeds the supported path length.");
            }

            return buffer.ToString();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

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
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileIdInformation information, int size);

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

        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdInformation
        {
            public ulong Volume;
            public Guid Id;
        }
    }
}
