using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Options;

namespace GVFS.Common.Tracing
{
    public class LogFileEventListener : EventListener
    {
        internal const long DefaultMaxSegmentBytes = 64 * 1024 * 1024;
        internal const int MaxFileNameAttempts = 128;
        internal static readonly TimeSpan RotationRetryDelay = TimeSpan.FromSeconds(5);

        private readonly object writeLock = new object();
        private bool enableRotation;
        private readonly long maxSegmentBytes;
        private readonly Func<string, FileMode, Stream> openFile;
        private readonly Action<string> deleteFile;
        private readonly Action<string> createDirectory;
        private readonly Func<DateTime> utcNow;
        private EventMetadata startupContext;
        private readonly DateTime logStartTimeUtc;
        private IOptionsMonitor<LogRotationOptions> liveOptions;
        private readonly Queue<string> notifications = new Queue<string>();
        [TracepointId]
        private readonly int rotationTracepointId;

        private Stream logFile;
        private StreamWriter writer;
        private string originalLogFilePath;
        private string currentLogFilePath;
        private long nextPart;
        private long currentBytes;
        private bool hasRecords;
        private bool needsFlush;
        private bool disposed;
        private bool contextPending;
        private bool listenerFailed;
        private bool publishingNotifications;
        private string rotationFailure;
        private DateTime nextRotationAttempt;

        public LogFileEventListener([TracepointId] int rotationTracepointId, string logFilePath, EventLevel maxVerbosity, Keywords keywordFilter, IEventListenerEventSink eventSink, bool enableRotation = false)
            : this(
                  rotationTracepointId,
                  logFilePath,
                  maxVerbosity,
                  keywordFilter,
                  eventSink,
                  enableRotation,
                  DefaultMaxSegmentBytes,
                  OpenLogFile,
                  File.Delete,
                  CreateLogDirectory,
                  GetUtcNow)
        {
        }

        internal LogFileEventListener(
            [TracepointId] int rotationTracepointId,
            string logFilePath,
            EventLevel maxVerbosity,
            Keywords keywordFilter,
            IEventListenerEventSink eventSink,
            bool enableRotation,
            long maxSegmentBytes,
            Func<string, FileMode, Stream> openFile,
            Action<string> deleteFile,
            Action<string> createDirectory,
            Func<DateTime> utcNow)
            : base(maxVerbosity, keywordFilter, eventSink)
        {
            this.rotationTracepointId = rotationTracepointId;
            if (maxSegmentBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxSegmentBytes));
            }

            this.enableRotation = enableRotation;
            this.maxSegmentBytes = maxSegmentBytes;
            this.openFile = openFile;
            this.deleteFile = deleteFile;
            this.createDirectory = createDirectory;
            this.utcNow = utcNow;
            this.logStartTimeUtc = utcNow();
            this.originalLogFilePath = logFilePath;

            if (enableRotation)
            {
                this.CaptureStartupContext();
            }

            try
            {
                this.OpenInitialFile();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                this.RaiseListenerFailure(ex.ToString());
                throw;
            }

            this.PublishNotifications();
        }

        public override void Dispose()
        {
            lock (this.writeLock)
            {
                if (this.disposed)
                {
                    return;
                }

                this.disposed = true;
                string error = CloseWriter(this.writer, this.logFile);
                if (error != null)
                {
                    this.QueueOutcome(error);
                }

                this.writer = null;
                this.logFile = null;
            }

            this.PublishNotifications();
        }

        internal bool HasOpenRotationWriter
        {
            get
            {
                lock (this.writeLock)
                {
                    return this.enableRotation && !this.disposed && this.writer != null;
                }
            }
        }

        internal void SetRotationOptions(IOptionsMonitor<LogRotationOptions> options)
        {
            ArgumentNullException.ThrowIfNull(options);
            lock (this.writeLock)
            {
                if (!this.disposed)
                {
                    this.liveOptions = options;
                }
            }
        }

        protected override void RecordMessageInternal(TraceEventMessage message)
        {
            lock (this.writeLock)
            {
                if (this.disposed)
                {
                    return;
                }

                if (this.liveOptions != null)
                {
                    bool wasEnabled = this.enableRotation;
                    this.enableRotation = this.liveOptions.CurrentValue.Enabled;
                    if (this.enableRotation && !wasEnabled)
                    {
                        this.currentBytes = this.logFile.Position;
                        this.hasRecords = this.currentBytes > 0;
                        this.nextRotationAttempt = DateTime.MinValue;
                    }

                    if (this.enableRotation && this.startupContext == null)
                    {
                        this.CaptureStartupContext();
                        this.contextPending = !this.hasRecords;
                    }
                }

                if (!this.enableRotation)
                {
                    this.writer.WriteLine(this.GetLogString(message.TracepointId, message.EventName, message.Opcode, message.Payload));
                    this.writer.Flush();
                    if (this.rotationFailure != null)
                    {
                        this.rotationFailure = null;
                        this.QueueOutcome(error: null);
                    }
                }
                else
                {
                    try
                    {
                        this.RecordRotatingMessage(message);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        this.QueueOutcome(ex.ToString());
                    }
                }
            }

            this.PublishNotifications();
        }

        private void RecordRotatingMessage(TraceEventMessage message)
        {
            // Retry a failed flush before a rollover can close the previous writer.
            if (this.needsFlush)
            {
                this.writer.Flush();
                this.currentBytes = this.logFile.Position;
                this.needsFlush = false;
            }

            if (this.contextPending)
            {
                this.WriteInitialContext();
            }

            string record = this.GetLogString(message.TracepointId, message.EventName, message.Opcode, message.Payload) + this.writer.NewLine;
            long recordBytes = this.writer.Encoding.GetByteCount(record);
            if (this.hasRecords && this.currentBytes + recordBytes > this.maxSegmentBytes && this.utcNow() >= this.nextRotationAttempt)
            {
                string error = this.Rotate();
                if (error != null)
                {
                    this.nextRotationAttempt = this.utcNow() + RotationRetryDelay;
                    this.QueueOutcome(error);
                    if (this.rotationFailure == null)
                    {
                        this.rotationFailure = error;
                        EventMetadata metadata = new EventMetadata
                        {
                            { TracingConstants.MessageKey.WarningMessage, "Log rollover failed. The previous segment remains active. " + error },
                        };
                        this.WriteRecord(this.GetLogString(this.rotationTracepointId, "LogRotationFailed", EventOpcode.Info, EventMetadataConverter.SerializeToString(metadata)) + this.writer.NewLine);
                    }
                }
                else
                {
                    this.rotationFailure = null;
                }
            }

            if (!this.hasRecords && this.currentBytes + recordBytes > this.maxSegmentBytes)
            {
                EventMetadata metadata = new EventMetadata
                {
                    { TracingConstants.MessageKey.WarningMessage, "A complete log record and its context exceed the segment byte limit." },
                    { "RecordBytes", recordBytes },
                    { "ContextBytes", this.currentBytes },
                    { "MaxSegmentBytes", this.maxSegmentBytes },
                };
                this.WriteRecord(this.GetLogString(this.rotationTracepointId, "LogRotationOversizedRecord", EventOpcode.Info, EventMetadataConverter.SerializeToString(metadata)) + this.writer.NewLine);
            }

            this.hasRecords = true;
            this.WriteRecord(record);
            if (this.rotationFailure == null)
            {
                this.QueueOutcome(error: null);
            }
        }

        private static Stream OpenLogFile(string path, FileMode mode)
        {
            return File.Open(path, mode, FileAccess.ReadWrite, FileShare.Read);
        }

        private static void CreateLogDirectory(string path)
        {
            Directory.CreateDirectory(path);
        }

        private static DateTime GetUtcNow()
        {
            return DateTime.UtcNow;
        }

        private static bool IsFileAlreadyExists(IOException exception)
        {
            int errorCode = exception.HResult & 0xFFFF;
            return errorCode == 80;
        }

        private static string CloseWriter(StreamWriter writer, Stream file)
        {
            string error = null;
            try
            {
                writer?.Dispose();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                error = ex.ToString();
            }
            finally
            {
                try
                {
                    file?.Dispose();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    error = error == null ? ex.ToString() : error + Environment.NewLine + ex.ToString();
                }
            }

            return error;
        }

        private void OpenInitialFile()
        {
            this.createDirectory(Path.GetDirectoryName(this.originalLogFilePath));
            string path = this.originalLogFilePath;
            for (int attempt = 0; ; ++attempt)
            {
                try
                {
                    this.logFile = this.openFile(path, this.enableRotation ? FileMode.CreateNew : FileMode.OpenOrCreate);
                    break;
                }
                catch (IOException ex) when (this.enableRotation && IsFileAlreadyExists(ex) && attempt + 1 < MaxFileNameAttempts)
                {
                    string basename = Path.GetFileNameWithoutExtension(this.originalLogFilePath);
                    int suffix = basename.LastIndexOf('_');
                    if (suffix >= 0 && Guid.TryParseExact(basename.Substring(suffix + 1), "N", out _))
                    {
                        basename = basename.Substring(0, suffix);
                    }

                    path = Path.Combine(
                        Path.GetDirectoryName(this.originalLogFilePath),
                        basename + "_" + Guid.NewGuid().ToString("N") + ".log");
                }
            }

            this.originalLogFilePath = path;
            this.currentLogFilePath = path;
            bool initialized = false;
            try
            {
                this.logFile.Seek(0, SeekOrigin.End);
                this.writer = new StreamWriter(this.logFile, new UTF8Encoding(false, true), 1024, leaveOpen: true);
                this.currentBytes = this.logFile.Position;
                initialized = true;
            }
            finally
            {
                if (!initialized)
                {
                    string error = CloseWriter(this.writer, this.logFile);
                    if (error != null)
                    {
                        this.RaiseListenerFailure(error);
                    }
                }

                if (this.enableRotation)
                {
                    this.contextPending = true;
                    try
                    {
                        this.WriteInitialContext();
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        this.QueueOutcome(ex.ToString());
                    }
                }
            }
        }

        private string Rotate()
        {
            Stream nextFile = null;
            StreamWriter nextWriter = null;
            string path = null;
            try
            {
                for (int attempt = 0; ; ++attempt)
                {
                    this.nextPart = checked(this.nextPart + 1);
                    path = Path.Combine(
                        Path.GetDirectoryName(this.originalLogFilePath),
                        Path.GetFileNameWithoutExtension(this.originalLogFilePath) + "_part" + this.nextPart.ToString("D6", CultureInfo.InvariantCulture) + ".log");
                    try
                    {
                        nextFile = this.openFile(path, FileMode.CreateNew);
                        break;
                    }
                    catch (IOException ex) when (IsFileAlreadyExists(ex) && attempt + 1 < MaxFileNameAttempts)
                    {
                    }
                }

                nextWriter = new StreamWriter(nextFile, new UTF8Encoding(false, true), 1024, leaveOpen: true);
                nextWriter.Write(this.GetSegmentContext(path, this.currentLogFilePath, this.nextPart));
                nextWriter.Flush();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                string error = ex.ToString();
                if (nextFile == null)
                {
                    --this.nextPart;
                }

                string closeError = CloseWriter(nextWriter, nextFile);
                if (nextFile != null)
                {
                    try
                    {
                        this.deleteFile(path);
                        --this.nextPart;
                    }
                    catch (Exception cleanupError) when (cleanupError is IOException || cleanupError is UnauthorizedAccessException)
                    {
                        error += Environment.NewLine + cleanupError.ToString();
                    }
                }

                return $"Could not prepare segment '{Path.GetFileName(path)}'. {error}" + (closeError == null ? string.Empty : Environment.NewLine + closeError);
            }

            StreamWriter previousWriter = this.writer;
            Stream previousFile = this.logFile;
            this.writer = nextWriter;
            this.logFile = nextFile;
            this.currentLogFilePath = path;
            this.currentBytes = nextFile.Position;
            this.hasRecords = false;
            return CloseWriter(previousWriter, previousFile);
        }

        private string GetSegmentContext(string path, string previousPath, long part)
        {
            EventMetadata metadata = new EventMetadata(this.startupContext)
            {
                { "OriginalLogFile", Path.GetFileName(this.originalLogFilePath) },
                { "Segment", Path.GetFileName(path) },
                { "PreviousSegment", previousPath == null ? null : Path.GetFileName(previousPath) },
                { "Part", part },
            };

            return this.GetLogString(this.rotationTracepointId, "LogSegmentContext", EventOpcode.Info, EventMetadataConverter.SerializeToString(metadata)) + Environment.NewLine;
        }

        private void WriteRecord(string record)
        {
            this.needsFlush = true;
            this.writer.Write(record);
            this.writer.Flush();
            this.currentBytes = this.logFile.Position;
            this.needsFlush = false;
        }

        private void WriteInitialContext()
        {
            this.WriteRecord(this.GetSegmentContext(this.currentLogFilePath, previousPath: null, part: 0));
            this.contextPending = false;
        }

        private void CaptureStartupContext()
        {
            using (Process process = Process.GetCurrentProcess())
            {
                this.startupContext = new EventMetadata
                {
                    { "ProcessId", process.Id },
                    { "ProcessName", process.ProcessName },
                    { "Version", ProcessHelper.GetCurrentProcessVersion() },
                    { "ProcessStartTimeUtc", process.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) },
                    { "LogStartTimeUtc", this.logStartTimeUtc.ToString("O", CultureInfo.InvariantCulture) },
                };
            }
        }

        private void QueueOutcome(string error)
        {
            bool failed = error != null;
            if (failed != this.listenerFailed)
            {
                this.listenerFailed = failed;
                this.notifications.Enqueue(error);
            }
        }

        private void PublishNotifications()
        {
            lock (this.writeLock)
            {
                if (this.publishingNotifications)
                {
                    return;
                }

                this.publishingNotifications = true;
            }

            bool completed = false;
            try
            {
                while (true)
                {
                    string error;
                    lock (this.writeLock)
                    {
                        if (this.notifications.Count == 0)
                        {
                            this.publishingNotifications = false;
                            completed = true;
                            return;
                        }

                        error = this.notifications.Dequeue();
                    }

                    // A sink can reenter this listener through another diagnostic event.
                    if (error == null)
                    {
                        this.RaiseListenerRecovery();
                    }
                    else
                    {
                        this.RaiseListenerFailure(error);
                    }
                }
            }
            finally
            {
                if (!completed)
                {
                    lock (this.writeLock)
                    {
                        this.publishingNotifications = false;
                    }
                }
            }
        }
    }
}
