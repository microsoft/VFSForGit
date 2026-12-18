using GVFS.Common.FileSystem;
using GVFS.Common.Http;
using GVFS.Common.NetworkStreams;
using GVFS.Common.Tracing;
using ICSharpCode.SharpZipLib;
using ICSharpCode.SharpZipLib.Zip.Compression.Streams;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.Common.Git
{
    public abstract class GitObjects
    {
        protected readonly ITracer Tracer;
        protected readonly GitObjectsHttpRequestor GitObjectRequestor;
        protected readonly Enlistment Enlistment;

        /// <summary>
        /// Used only for testing.
        /// </summary>
        protected bool checkData;

        private const string EtwArea = nameof(GitObjects);
        private const string TempPackFolder = "tempPacks";
        private const string TempIdxExtension = ".tempidx";
        private const int MaxPendingFileCompletions = 4;

        private static readonly SemaphoreSlim IndexCompletionSlots = new SemaphoreSlim(2, 2);
        private static readonly SemaphoreSlim IndexGenerationSlots = new SemaphoreSlim(2, 2);
        private static readonly SemaphoreSlim ContentValidationSlots = new SemaphoreSlim(2, 2);

        private readonly PhysicalFileSystem fileSystem;

        public GitObjects(ITracer tracer, Enlistment enlistment, GitObjectsHttpRequestor objectRequestor, PhysicalFileSystem fileSystem = null)
        {
            this.Tracer = tracer;
            this.Enlistment = enlistment;
            this.GitObjectRequestor = objectRequestor;
            this.fileSystem = fileSystem ?? new PhysicalFileSystem();
            this.checkData = true;
        }

        public enum DownloadAndSaveObjectResult
        {
            Success,
            ObjectNotOnServer,
            Error
        }

        public static bool IsLooseObjectsDirectory(string value)
        {
            return value.Length == 2 && value.All(c => Uri.IsHexDigit(c));
        }

        public virtual bool TryDownloadCommit(string commitSha)
        {
            const bool PreferLooseObjects = false;
            IEnumerable<string> objectIds = new[] { commitSha };

            GitProcess gitProcess = new GitProcess(this.Enlistment);
            RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.InvocationResult output = this.GitObjectRequestor.TryDownloadObjects(
                objectIds,
                onSuccess: (tryCount, response) => this.TrySavePackOrLooseObject(objectIds, PreferLooseObjects, response, gitProcess),
                onFailure: (eArgs) =>
                {
                    EventMetadata metadata = CreateEventMetadata(eArgs.Error);
                    metadata.Add("Operation", "DownloadAndSaveObjects");
                    metadata.Add("WillRetry", eArgs.WillRetry);
                    eArgs.AddTelemetryMetadata(metadata, "DownloadAndSaveObjects");
                    string errorMessage = FileWriteException.GetFailureDescription(eArgs.Error);

                    if (eArgs.WillRetry)
                    {
                        this.Tracer.RelatedWarning(10082, metadata, errorMessage, Keywords.Network | Keywords.Telemetry);
                    }
                    else
                    {
                        this.Tracer.RelatedError(10083, metadata, errorMessage, Keywords.Network);
                    }
                },
                preferBatchedLooseObjects: PreferLooseObjects);

            return output.Succeeded && output.Result.Success;
        }

        public virtual void DeleteStaleTempPrefetchPackAndIdxs()
        {
            string[] staleTempPacks = this.ReadPackFileNames(Path.Combine(this.Enlistment.GitPackRoot, GitObjects.TempPackFolder), GVFSConstants.PrefetchPackPrefix);
            foreach (string stalePackPath in staleTempPacks)
            {
                string staleIdxPath = Path.ChangeExtension(stalePackPath, ".idx");
                string staleTempIdxPath = Path.ChangeExtension(stalePackPath, TempIdxExtension);

                EventMetadata metadata = CreateEventMetadata();
                metadata.Add("stalePackPath", stalePackPath);
                metadata.Add("staleIdxPath", staleIdxPath);
                metadata.Add("staleTempIdxPath", staleTempIdxPath);
                metadata.Add(TracingConstants.MessageKey.InfoMessage, "Deleting stale temp pack and/or idx file");

                this.fileSystem.TryDeleteFile(staleTempIdxPath, metadataKey: nameof(staleTempIdxPath), metadata: metadata);
                this.fileSystem.TryDeleteFile(staleIdxPath, metadataKey: nameof(staleIdxPath), metadata: metadata);
                this.fileSystem.TryDeleteFile(stalePackPath, metadataKey: nameof(stalePackPath), metadata: metadata);

                this.Tracer.RelatedEvent(10084, EventLevel.Informational, nameof(this.DeleteStaleTempPrefetchPackAndIdxs), metadata);
            }
        }

        private void DeleteStaleIncompletePrefetchPackAndIdxs()
        {
            string[] packFiles = this.ReadPackFileNames(this.Enlistment.GitPackRoot, GVFSConstants.PrefetchPackPrefix);
            foreach (string packPath in packFiles)
            {
                string markerPath = Path.ChangeExtension(packPath, GVFSConstants.InProgressPrefetchMarkerExtension);
                if (!this.fileSystem.FileExists(markerPath))
                {
                    continue;
                }

                string idxPath = GetIndexForPack(packPath);

                EventMetadata metadata = CreateEventMetadata();
                metadata.Add("packPath", packPath);
                metadata.Add("idxPath", idxPath);
                metadata.Add("markerPath", markerPath);
                metadata.Add(TracingConstants.MessageKey.InfoMessage, "Deleting stale temp pack and/or idx file");

                /* Delete the index first (which makes git stop using the pack), then the pack,
                 * last the marker. */
                if (this.fileSystem.TryDeleteFile(idxPath, metadataKey: nameof(idxPath), metadata: metadata)
                    && this.fileSystem.TryDeleteFile(packPath, metadataKey: nameof(packPath), metadata: metadata))
                {
                    this.fileSystem.TryDeleteFile(markerPath, metadataKey: nameof(markerPath), metadata: metadata);
                }

                this.Tracer.RelatedEvent(10085, EventLevel.Informational, nameof(this.DeleteStaleIncompletePrefetchPackAndIdxs), metadata);
            }
        }

        public virtual void DeleteTemporaryFiles()
        {
            string[] temporaryFiles = this.fileSystem.GetFiles(this.Enlistment.GitPackRoot, "tmp_*");
            foreach (string temporaryFilePath in temporaryFiles)
            {
                EventMetadata metadata = CreateEventMetadata();
                metadata.Add(nameof(temporaryFilePath), temporaryFilePath);
                metadata.Add(TracingConstants.MessageKey.InfoMessage, "Deleting temporary file");

                this.fileSystem.TryDeleteFile(temporaryFilePath, metadataKey: nameof(temporaryFilePath), metadata: metadata);

                this.Tracer.RelatedEvent(10086, EventLevel.Informational, nameof(this.DeleteTemporaryFiles), metadata);
            }
        }

        public virtual bool TryDownloadPrefetchPacks(
            GitProcess gitProcess, long latestTimestamp, bool trustPackIndexes, out List<string> packIndexes, bool validatePackContents = false)
        {
            EventMetadata metadata = CreateEventMetadata();
            metadata.Add("latestTimestamp", latestTimestamp);
            long requestId = HttpRequestor.GetNewRequestId();
            metadata.Add("RequestId", requestId);
            metadata.Add("ValidatePackContents", validatePackContents);
            metadata.Add("trustPackIndexes", trustPackIndexes);
            PrefetchDownloadStatistics statistics = new PrefetchDownloadStatistics();

            using (ITracer activity = this.Tracer.StartActivity(10087, "TryDownloadPrefetchPacks", EventLevel.Informational, Keywords.Telemetry, metadata))
            {
                long bytesDownloaded = 0;

                /* Distrusting the indexes from the server is a security feature to prevent a compromised server from sending a
                 * pack file and an index file that do not match.
                 * Eventually we will make this the default, but it has a high performance cost for the first prefetch after
                 * cloning a large repository, so it must be explicitly enabled for now. */
                List<string> innerPackIndexes = null;
                RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.InvocationResult result = this.GitObjectRequestor.TrySendProtocolRequest(
                    requestId: requestId,
                    onSuccess: (tryCount, response) => this.DeserializePrefetchPacks(response, requestId, ref latestTimestamp, ref bytesDownloaded, ref innerPackIndexes, gitProcess, trustPackIndexes, validatePackContents, statistics),
                    onFailure: RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.StandardErrorHandler(activity, requestId, "TryDownloadPrefetchPacks"),
                    method: HttpMethod.Get,
                    endPointGenerator: () => new Uri(
                        string.Format(
                            "{0}?lastPackTimestamp={1}",
                            this.GitObjectRequestor.CacheServer.PrefetchEndpointUrl,
                            latestTimestamp)),
                    fallbackEndPointGenerator: () => new Uri(
                        string.Format(
                            "{0}?lastPackTimestamp={1}",
                            this.GitObjectRequestor.CacheServer.GlobalPrefetchEndpointUrl,
                            latestTimestamp)),
                    requestBodyGenerator: () => null,
                    cancellationToken: CancellationToken.None,
                    acceptType: new MediaTypeWithQualityHeaderValue(GVFSConstants.MediaTypes.PrefetchPackFilesAndIndexesMediaType));

                packIndexes = innerPackIndexes;

                if (!result.Succeeded)
                {
                    Uri requestUri = result.Result?.RequestUri
                        ?? new Uri(this.GitObjectRequestor.CacheServer.PrefetchEndpointUrl);
                    string requestAuthority = HttpRequestor.GetAuthorityForTelemetry(requestUri);
                    if (result.Result != null && result.Result.HttpStatusCodeResult == HttpStatusCode.NotFound)
                    {
                        EventMetadata warning = CreateEventMetadata();
                        warning.Add(TracingConstants.MessageKey.WarningMessage, "The server does not support " + GVFSConstants.Endpoints.GVFSPrefetch);
                        warning.Add("PrefetchEndpointUrl", requestAuthority);
                        activity.RelatedEvent(10088, EventLevel.Warning, "CommandNotSupported", warning);
                    }
                    else
                    {
                        EventMetadata error = CreateEventMetadata(result.Error);
                        error.Add("latestTimestamp", latestTimestamp);
                        error.Add("PrefetchEndpointUrl", requestAuthority);
                        activity.RelatedWarning(10089, error, "DownloadPrefetchPacks failed.", Keywords.Telemetry);
                    }
                }

                activity.Stop(new EventMetadata
                    {
                        { "Area", EtwArea },
                        { "RequestId", requestId },
                        { "Success", result.Succeeded },
                        { "Attempts", result.Attempts },
                        { "BytesDownloaded", bytesDownloaded },
                        { "LatestPrefetchPackTimestamp", latestTimestamp },
                        { "ValidatePackContents", validatePackContents },
                        { "trustPackIndexes", trustPackIndexes },
                        { "SuppliedIndexFallbacks", statistics.IndexFallbacks },
                    });

                return result.Succeeded;
            }
        }

        public virtual string WriteLooseObject(Stream responseStream, string sha, bool overwriteExistingObject, byte[] bufToCopyWith)
        {
            try
            {
                LooseObjectToWrite toWrite = this.GetLooseObjectDestination(sha);

                if (this.checkData)
                {
                    try
                    {
                        using (Stream fileStream = this.OpenTempLooseObjectStream(toWrite.TempFile))
                        using (SideChannelStream sideChannel = new SideChannelStream(from: responseStream, to: fileStream))
                        using (InflaterInputStream inflate = new InflaterInputStream(sideChannel))
                        using (HashingStream hashing = new HashingStream(inflate))
                        using (NoOpStream devNull = new NoOpStream())
                        {
                            hashing.CopyTo(devNull);

                            string actualSha = SHA1Util.HexStringFromBytes(hashing.Hash);

                            if (!sha.Equals(actualSha, StringComparison.OrdinalIgnoreCase))
                            {
                                string message = $"Requested object with hash {sha} but received object with hash {actualSha}.";
                                message += $"\nFind the incorrect data at '{toWrite.TempFile}'";
                                this.Tracer.RelatedError(10090, message);
                                throw new SecurityException(message);
                            }
                        }
                    }
                    catch (SharpZipBaseException)
                    {
                        string message = $"Requested object with hash {sha} but received data that failed decompression.";
                        message += $"\nFind the incorrect data at '{toWrite.TempFile}'";
                        this.Tracer.RelatedError(10091, message);
                        throw new RetryableException(message);
                    }
                }
                else
                {
                    using (Stream fileStream = this.OpenTempLooseObjectStream(toWrite.TempFile))
                    {
                        StreamUtil.CopyToWithBuffer(responseStream, fileStream, bufToCopyWith);
                        fileStream.Flush();
                    }
                }

                this.FinalizeTempFile(sha, toWrite, overwriteExistingObject);

                return toWrite.ActualFile;
            }
            catch (IOException e)
            {
                throw new RetryableException("IOException while writing loose object. See inner exception for details.", e);
            }
            catch (UnauthorizedAccessException e)
            {
                throw new RetryableException("UnauthorizedAccessException while writing loose object. See inner exception for details.", e);
            }
            catch (Win32Exception e)
            {
                throw new RetryableException("Win32Exception while writing loose object. See inner exception for details.", e);
            }
        }

        public virtual string WriteTempPackFile(Stream stream)
        {
            string fileName = Path.GetRandomFileName();
            string fullPath = Path.Combine(this.Enlistment.GitPackRoot, fileName);

            Task flushTask;
            long fileLength;
            this.TryWriteTempFile(
                tracer: null,
                source: stream,
                tempFilePath: fullPath,
                fileLength: out fileLength,
                flushTask: out flushTask,
                throwOnError: true);

            flushTask.GetAwaiter().GetResult();

            return fullPath;
        }

        /// <summary>
        /// Copies the source and transfers stream ownership to the completion task.
        /// Observe flushTask on both outcomes. It includes flush, close, validation, and cleanup failures.
        /// A false result means that the synchronous copy failed; FileWriteException identifies local I/O failures.
        /// </summary>
        public virtual bool TryWriteTempFile(
            ITracer tracer,
            Stream source,
            string tempFilePath,
            out long fileLength,
            out Task flushTask,
            bool throwOnError = false)
        {
            return this.TryWriteTempFile(tracer, source, tempFilePath, out fileLength, out flushTask, throwOnError, onFileCreated: null);
        }

        protected virtual bool TryWriteTempFile(
            ITracer tracer,
            Stream source,
            string tempFilePath,
            out long fileLength,
            out Task flushTask,
            bool throwOnError,
            Action onFileCreated)
        {
            fileLength = 0;
            flushTask = null;
            Stream fileStream = null;
            bool ownsFile = false;
            try
            {
                fileStream = this.fileSystem.OpenFileStream(
                    tempFilePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read,
                    callFlushFileBuffers: false);
                ownsFile = true;
                onFileCreated?.Invoke();

                StreamUtil.CopyToWithBuffer(source, fileStream);
                fileLength = fileStream.Length;
                Task completion = this.fileSystem.CompleteFileAsync(fileStream, this.Enlistment.FlushFileBuffersForPacks);
                fileStream = null;
                flushTask = this.ValidateCompletedTempFileAsync(tracer, tempFilePath, completion);
            }
            catch (Exception ex)
            {
                Exception failure = ex is RetryableException || ex is OperationCanceledException
                    ? ex
                    : new FileWriteException($"Failed to write '{tempFilePath}'.", ex);
                if (fileStream != null)
                {
                    try
                    {
                        fileStream.Dispose();
                    }
                    catch (Exception closeException)
                    {
                        failure = new AggregateException(failure, new FileWriteException("Failed to close the file.", closeException));
                    }
                }

                if (ownsFile)
                {
                    failure = this.CleanupFailedTempFile(tempFilePath, failure);
                }
                this.TraceTempFileFailure(tracer, tempFilePath, failure);

                if (throwOnError || ContainsCancellation(failure))
                {
                    ExceptionDispatchInfo.Throw(failure);
                }

                flushTask = Task.FromException(failure);
                return false;
            }

            return true;
        }

        private async Task ValidateCompletedTempFileAsync(ITracer tracer, string tempFilePath, Task completion)
        {
            try
            {
                await completion.ConfigureAwait(false);
                this.ValidateTempFile(tempFilePath, tempFilePath);
            }
            catch (Exception ex)
            {
                Exception failure = ex is RetryableException || ex is FileWriteException || ex is AggregateException || ex is OperationCanceledException
                    ? ex
                    : new FileWriteException($"Failed to validate '{tempFilePath}'.", ex);
                failure = this.CleanupFailedTempFile(tempFilePath, failure);
                this.TraceTempFileFailure(tracer, tempFilePath, failure);
                ExceptionDispatchInfo.Throw(failure);
            }
        }

        private Exception CleanupFailedTempFile(string tempFilePath, Exception failure, EventMetadata metadata = null, string metadataKey = null)
        {
            if (!this.fileSystem.TryDeleteFile(tempFilePath, out Exception cleanupFailure))
            {
                if (metadata != null)
                {
                    metadata.Add($"{metadataKey}_DeleteFailed", "true");
                    metadata.Add($"{metadataKey}_DeleteException", cleanupFailure.ToString());
                }

                return new AggregateException(failure, new FileWriteException($"Failed to delete '{tempFilePath}'.", cleanupFailure));
            }

            return failure;
        }

        private void TraceTempFileFailure(
            ITracer tracer, string tempFilePath, Exception failure, string phase = null,
            PackValidationStatus? status = null, string recoveryAction = null)
        {
            if (tracer != null && (!ContainsCancellation(failure) || FileWriteException.IsLocalFailure(failure)))
            {
                EventMetadata metadata = CreateEventMetadata(failure);
                metadata.Add("tempFilePath", tempFilePath);
                if (phase != null)
                {
                    metadata.Add("Phase", phase);
                    metadata.Add("ValidationStatus", status?.ToString() ?? "Unavailable");
                    metadata.Add("RecoveryAction", recoveryAction);
                }

                string message = phase == null
                    ? $"{nameof(this.TryWriteTempFile)}: Exception caught while writing temp file"
                    : phase == "StagingCleanup"
                        ? "Failed to clean up an unpublished prefetch file."
                        : "Prefetch content validation failed.";
                tracer.RelatedWarning(10092, metadata, message, Keywords.Telemetry);
            }
        }

        private static bool ContainsCancellation(Exception failure)
        {
            return FileWriteException.GetCancellation(failure) != null;
        }

        private static GitProcess.Result WithFileFailure(GitProcess.Result result, Exception failure)
        {
            return new GitProcess.Result(
                result.Output, result.Errors, result.ExitCode, result.OutputTruncated, result.ErrorsTruncated, failure);
        }

        public virtual GitProcess.Result IndexTempPackFile(string tempPackPath, GitProcess gitProcess = null)
        {
            string packfilePath = GetRandomPackName(this.Enlistment.GitPackRoot);

            Exception moveFileException = null;
            try
            {
                // We're indexing a pack file that was saved to a temp file name, and so it must be renamed
                // to its final name before indexing ('git index-pack' requires that the pack file name end with .pack)
                this.fileSystem.MoveFile(tempPackPath, packfilePath);
            }
            catch (IOException e)
            {
                moveFileException = e;
            }
            catch (UnauthorizedAccessException e)
            {
                moveFileException = e;
            }

            if (moveFileException != null)
            {
                EventMetadata failureMetadata = CreateEventMetadata(moveFileException);
                failureMetadata.Add("tempPackPath", tempPackPath);
                failureMetadata.Add("packfilePath", packfilePath);

                this.fileSystem.TryDeleteFile(tempPackPath, metadataKey: nameof(tempPackPath), metadata: failureMetadata);

                this.Tracer.RelatedWarning(10093, failureMetadata, $"{nameof(this.IndexTempPackFile): Exception caught while trying to move temp pack file}");

                return new GitProcess.Result(
                    string.Empty,
                    moveFileException != null ? moveFileException.Message : "Failed to move temp pack file to final path",
                    GitProcess.Result.GenericFailureCode);
            }

            // TryBuildIndex will delete the pack file if indexing fails
            GitProcess.Result result;
            this.TryBuildIndex(this.Tracer, packfilePath, out result, gitProcess);
            return result;
        }

        public virtual GitProcess.Result IndexPackFile(string packfilePath, GitProcess gitProcess)
        {
            string tempIdxPath = Path.ChangeExtension(packfilePath, TempIdxExtension);
            string idxPath = Path.ChangeExtension(packfilePath, ".idx");

            Exception indexPackException = null;
            bool publicationAttempted = false;
            try
            {
                if (gitProcess == null)
                {
                    gitProcess = new GitProcess(this.Enlistment);
                }

                GitProcess.Result result = gitProcess.IndexPack(packfilePath, tempIdxPath);
                if (result.ExitCodeIsFailure)
                {
                    Exception exception;
                    if (!this.fileSystem.TryDeleteFile(tempIdxPath, exception: out exception))
                    {
                        EventMetadata metadata = CreateEventMetadata(exception);
                        metadata.Add("tempIdxPath", tempIdxPath);
                        this.Tracer.RelatedWarning(10094, metadata, $"{nameof(this.IndexPackFile)}: Failed to cleanup temp idx file after index pack failure");
                        Exception primaryFailure = result.FailureException ?? new InvalidDataException(result.Errors);
                        result = WithFileFailure(result, new AggregateException(
                            primaryFailure, new FileWriteException($"Failed to delete '{tempIdxPath}'.", exception)));
                    }
                }
                else
                {
                    if (this.Enlistment.FlushFileBuffersForPacks)
                    {
                        Exception exception;
                        string error;
                        if (!this.TryFlushFileBuffers(tempIdxPath, out exception, out error))
                        {
                            EventMetadata metadata = CreateEventMetadata(exception);
                            metadata.Add("packfilePath", packfilePath);
                            metadata.Add("tempIndexPath", tempIdxPath);
                            metadata.Add("error", error);
                            this.Tracer.RelatedWarning(10095, metadata, $"{nameof(this.IndexPackFile)}: Failed to flush temp idx file buffers");
                            throw new FileWriteException($"{error}: {exception.Message}", exception);
                        }
                    }

                    publicationAttempted = true;
                    this.fileSystem.MoveAndOverwriteFile(tempIdxPath, idxPath);
                }

                return result;
            }
            catch (Win32Exception e)
            {
                indexPackException = e;
            }
            catch (IOException e)
            {
                indexPackException = e;
            }
            catch (UnauthorizedAccessException e)
            {
                indexPackException = e;
            }
            catch (AggregateException e)
            {
                indexPackException = e;
            }

            EventMetadata failureMetadata = CreateEventMetadata(indexPackException);
            failureMetadata.Add("packfilePath", packfilePath);
            failureMetadata.Add("tempIdxPath", tempIdxPath);
            failureMetadata.Add("idxPath", idxPath);

            Exception failure = new FileWriteException("Failed to complete the pack index.", indexPackException);
            failure = this.CleanupFailedTempFile(tempIdxPath, failure, failureMetadata, nameof(tempIdxPath));
            if (publicationAttempted)
            {
                failure = this.CleanupFailedTempFile(idxPath, failure, failureMetadata, nameof(idxPath));
            }

            failureMetadata["Exception"] = failure.ToString();
            this.Tracer.RelatedWarning(10096, failureMetadata, $"{nameof(this.IndexPackFile): Exception caught while trying to index pack file}");

            return new GitProcess.Result(
                string.Empty,
                indexPackException != null ? indexPackException.Message : "Failed to index pack file",
                GitProcess.Result.GenericFailureCode,
                failure);
        }

        public virtual string[] ReadPackFileNames(string packFolderPath, string prefixFilter = "")
        {
            if (this.fileSystem.DirectoryExists(packFolderPath))
            {
                try
                {
                    return this.fileSystem.GetFiles(packFolderPath, prefixFilter + "*.pack");
                }
                catch (DirectoryNotFoundException e)
                {
                    EventMetadata metadata = CreateEventMetadata(e);
                    metadata.Add("packFolderPath", packFolderPath);
                    metadata.Add("prefixFilter", prefixFilter);
                    metadata.Add(TracingConstants.MessageKey.InfoMessage, "${nameof(this.ReadPackFileNames)}: Caught DirectoryNotFoundException exception");
                    this.Tracer.RelatedEvent(10097, EventLevel.Informational, $"{nameof(this.ReadPackFileNames)}_DirectoryNotFound", metadata);

                    return new string[0];
                }
            }

            return new string[0];
        }

        public virtual bool IsUsingCacheServer()
        {
            return !this.GitObjectRequestor.CacheServer.IsNone(this.Enlistment.RepoUrl);
        }

        private static string GetRandomPackName(string packRoot)
        {
            string packName = "pack-" + Guid.NewGuid().ToString("N") + ".pack";
            return Path.Combine(packRoot, packName);
        }

        private static EventMetadata CreateEventMetadata(Exception e = null)
        {
            EventMetadata metadata = new EventMetadata();
            metadata.Add("Area", EtwArea);
            if (e != null)
            {
                metadata.Add("Exception", e.ToString());
            }

            return metadata;
        }

        private static string GetIndexForPack(string packNameOrPath)
        {
            return Path.ChangeExtension(packNameOrPath, ".idx");
        }

        private bool TryMovePackAndIdx(string sourcePackPath, string targetPackPath, out Exception exception)
        {
            exception = null;
            string sourceIdxPath = GetIndexForPack(sourcePackPath);
            string targetIdxPath = GetIndexForPack(targetPackPath);

            try
            {
                /* Make sure there's not an existing index first to prevent race condition where index may not
                 * match the pack file.
                 */
                this.fileSystem.DeleteFile(targetIdxPath);
                this.fileSystem.MoveAndOverwriteFile(sourcePackPath, targetPackPath);
                this.fileSystem.MoveAndOverwriteFile(sourceIdxPath, targetIdxPath);
            }
            catch (Win32Exception e)
            {
                exception = e;

                EventMetadata metadata = CreateEventMetadata(e);
                metadata.Add("packName", Path.GetFileName(sourcePackPath));
                metadata.Add("packTempPath", sourcePackPath);
                metadata.Add("idxName", Path.GetFileName(sourceIdxPath));
                metadata.Add("idxTempPath", sourceIdxPath);

                /* Delete target idx first, to make sure target pack is inaccessible if present. */
                exception = this.CleanupFailedTempFile(targetIdxPath, exception, metadata, nameof(targetIdxPath));
                exception = this.CleanupFailedTempFile(sourceIdxPath, exception, metadata, nameof(sourceIdxPath));
                exception = this.CleanupFailedTempFile(sourcePackPath, exception, metadata, nameof(sourcePackPath));
                exception = this.CleanupFailedTempFile(targetPackPath, exception, metadata, nameof(targetPackPath));
                metadata["Exception"] = exception.ToString();

                this.Tracer.RelatedWarning(10098, metadata, $"{nameof(this.TryMovePackAndIdx): Failed to move pack and idx from temp folder}");

                return false;
            }

            return true;
        }

        private bool TryFlushFileBuffers(string path, out Exception exception, out string error)
        {
            IndexCompletionSlots.Wait();
            try
            {
                return this.TryCompleteIndexFile(path, out exception, out error);
            }
            finally
            {
                IndexCompletionSlots.Release();
            }
        }

        private bool TryCompleteIndexFile(string path, out Exception exception, out string error)
        {
            error = null;

            FileAttributes originalAttributes;
            if (!this.TryGetAttributes(path, out originalAttributes, out exception))
            {
                error = "Failed to get original attributes, skipping flush";
                return false;
            }

            bool readOnly = (originalAttributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly;

            if (readOnly)
            {
                if (!this.TrySetAttributes(path, originalAttributes & ~FileAttributes.ReadOnly, out exception))
                {
                    error = "Failed to clear read-only attribute, skipping flush";
                    return false;
                }
            }

            try
            {
                Stream stream = this.fileSystem.OpenFileStream(
                    path, FileMode.Open, FileAccess.Write, FileShare.Read, callFlushFileBuffers: false);
                this.fileSystem.CompleteFileAsync(stream, flushToDisk: true).GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is Win32Exception || e is AggregateException)
            {
                exception = e;
                error = "Failed to complete the index file";
            }
            finally
            {
                if (readOnly && !this.TrySetAttributes(path, originalAttributes, out Exception setAttributesException))
                {
                    EventMetadata metadata = CreateEventMetadata(setAttributesException);
                    metadata.Add("path", path);
                    this.Tracer.RelatedWarning(10099, metadata, $"{nameof(this.TryFlushFileBuffers)}: Failed to re-enable read-only bit");
                    exception = exception == null ? setAttributesException : new AggregateException(exception, setAttributesException);
                    error = "Failed to restore index file attributes";
                }
            }

            return exception == null;
        }

        private bool TryGetAttributes(string path, out FileAttributes attributes, out Exception exception)
        {
            attributes = 0;
            exception = null;
            try
            {
                attributes = this.fileSystem.GetAttributes(path);
                return true;
            }
            catch (IOException e)
            {
                exception = e;
            }
            catch (UnauthorizedAccessException e)
            {
                exception = e;
            }

            return false;
        }

        private bool TrySetAttributes(string path, FileAttributes attributes, out Exception exception)
        {
            exception = null;

            try
            {
                this.fileSystem.SetAttributes(path, attributes);
                return true;
            }
            catch (IOException e)
            {
                exception = e;
            }
            catch (UnauthorizedAccessException e)
            {
                exception = e;
            }

            return false;
        }

        private Stream OpenTempLooseObjectStream(string path)
        {
            return this.fileSystem.OpenFileStream(
                path,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                FileOptions.SequentialScan,
                callFlushFileBuffers: false);
        }

        private LooseObjectToWrite GetLooseObjectDestination(string sha)
        {
            // Ensure SHA path is lowercase for case-sensitive filesystems
            if (GVFSPlatform.Instance.Constants.CaseSensitiveFileSystem)
            {
                sha = sha.ToLower();
            }

            string firstTwoDigits = sha.Substring(0, 2);
            string remainingDigits = sha.Substring(2);
            string twoLetterFolderName = Path.Combine(this.Enlistment.GitObjectsRoot, firstTwoDigits);
            this.fileSystem.CreateDirectory(twoLetterFolderName);

            return new LooseObjectToWrite(
                tempFile: Path.Combine(twoLetterFolderName, Path.GetRandomFileName()),
                actualFile: Path.Combine(twoLetterFolderName, remainingDigits));
        }

        /// <summary>
        /// Uses a <see cref="PrefetchPacksDeserializer"/> to read the packs from the stream.
        /// </summary>
        private RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult DeserializePrefetchPacks(
           GitEndPointResponseData response,
           long requestId,
           ref long latestTimestamp,
           ref long bytesDownloaded,
           ref List<string> packIndexes,
           GitProcess gitProcess,
           bool trustPackIndexes,
           bool validatePackContents,
           PrefetchDownloadStatistics statistics)
        {
            if (packIndexes == null)
            {
                packIndexes = new List<string>();
            }

            using (ITracer activity = this.Tracer.StartActivity(10100, "DeserializePrefetchPacks", EventLevel.Informational))
            {
                PrefetchPacksDeserializer deserializer = new PrefetchPacksDeserializer(response.Stream);

                string tempPackFolderPath = Path.Combine(this.Enlistment.GitPackRoot, TempPackFolder);
                try
                {
                    this.fileSystem.CreateDirectory(tempPackFolderPath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
                {
                    return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(
                        new FileWriteException("Failed to create the temporary pack directory.", ex), shouldRetry: false);
                }

                var tempPackOperations = new List<TempPrefetchPackAndIdx>();
                Queue<(Task Completion, bool HasIndexFallback)> pendingFileCompletions = new Queue<(Task Completion, bool HasIndexFallback)>();
                // Future: We could manage cancellation of index building tasks if one fails (to stop indexing of later
                // files if an early one fails), but in practice the first pack file takes the majority of the time and
                // all the others will finish long before it so there would be no benefit to doing so.
                bool allSucceeded = true;

                // Read each pack from the stream to a temp file, and start a task to index it.
                Task previousPackTask = Task.CompletedTask;
                TaskCompletionSource<bool> responseAcceptance = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Exception exception = null;
                bool responseLoopExitedNormally = false;
                try
                {
                    foreach (PrefetchPacksDeserializer.PackAndIndex packHandle in deserializer.EnumeratePacks())
                    {
                        var pack = packHandle; // Capture packHandle in a new variable to avoid closure issues with async index task
                        long packLength;

                        string packName = string.Format("{0}-{1}-{2}.pack", GVFSConstants.PrefetchPackPrefix, pack.Timestamp, pack.UniqueId);
                        string packTempPath = Path.Combine(tempPackFolderPath, packName);

                        EventMetadata data = CreateEventMetadata();
                        data["timestamp"] = pack.Timestamp.ToString();
                        data["uniqueId"] = pack.UniqueId;
                        data["ResponseId"] = response.ResponseId;
                        data["RequestId"] = requestId;
                        data["PackBytes"] = pack.DeclaredPackLength ?? -1;
                        data["PackLengthKnown"] = pack.DeclaredPackLength.HasValue;
                        activity.RelatedEvent(10101, EventLevel.Informational, "Receiving Pack/Index", data, Keywords.Telemetry);

                        // TryWriteTempFile cleans up failed writes. Local failures stop network retries.
                        Task packFlushTask;
                        WaitForFileCompletionSlot(pendingFileCompletions);
                        TempPrefetchPackAndIdx currentOperation = new TempPrefetchPackAndIdx(
                            pack.Timestamp, packName, packTempPath, Task.CompletedTask);
                        tempPackOperations.Add(currentOperation);
                        bool packCopied = this.TryWriteTempFile(
                            activity, pack.PackStream, packTempPath, out packLength, out packFlushTask,
                            throwOnError: false, onFileCreated: () => currentOperation.PackFileCreated = true);
                        currentOperation.ReadyTask = packFlushTask;
                        bytesDownloaded += packLength;
                        if (!packCopied)
                        {
                            allSucceeded = false;
                            break;
                        }
                        pendingFileCompletions.Enqueue((packFlushTask, HasIndexFallback: false));
                        Task<PackFileMetadata> packReadyTask = this.ValidatePrefetchPackAsync(activity, packTempPath, packFlushTask, validatePackContents);
                        currentOperation.ReadyTask = packReadyTask;

                        if (trustPackIndexes
                            && pack.IndexStream != null)
                        {
                            WaitForFileCompletionSlot(pendingFileCompletions);
                            if (this.TryWriteTempFile(
                                activity, pack.IndexStream, currentOperation.IndexTempPath, out long indexLength, out Task indexFlushTask,
                                throwOnError: false, onFileCreated: () => currentOperation.IndexFileCreated = true))
                            {
                                pendingFileCompletions.Enqueue((indexFlushTask, HasIndexFallback: true));
                                bytesDownloaded += indexLength;
                                try
                                {
                                    pack.VerifyPayloadsConsumed();
                                }
                                catch
                                {
                                    currentOperation.ReadyTask = Task.WhenAll(packReadyTask, indexFlushTask);
                                    throw;
                                }

                                Task indexReadyTask = this.CompleteSuppliedIndexAsync(
                                    activity, currentOperation, packReadyTask, indexFlushTask, validatePackContents, statistics);
                                currentOperation.ReadyTask = Task.WhenAll(packReadyTask, indexReadyTask);
                                previousPackTask = AddFinalizationTasks(currentOperation, previousPackTask, responseAcceptance.Task);

                            }
                            else
                            {
                                bytesDownloaded += indexLength;
                                currentOperation.ReadyTask = Task.WhenAll(packReadyTask, indexFlushTask);
                                allSucceeded = false;
                                break;
                            }
                        }
                        else
                        {

                            if (pack.IndexStream != null)
                            {
                                try
                                {
                                    bytesDownloaded += pack.IndexStream.Length;
                                    pack.IndexStream.CopyTo(Stream.Null);
                                }
                                catch (Exception e) when (!(e is OperationCanceledException))
                                {
                                    EventMetadata metadata = CreateEventMetadata(e);
                                    activity.RelatedWarning(10102, metadata, "Failed to read to end of index stream");
                                    exception = new RetryableException("Failed to read the supplied index.", e);
                                    allSucceeded = false;
                                    break;
                                }
                            }

                            pack.VerifyPayloadsConsumed();
                            // Generate only after the complete supplied frame, including an ignored index, passes.
                            Task indexTask = this.StartPackIndexAsync(activity, currentOperation, packReadyTask);
                            currentOperation.ReadyTask = Task.WhenAll(currentOperation.ReadyTask, indexTask);
                            previousPackTask = AddFinalizationTasks(currentOperation, previousPackTask, responseAcceptance.Task);
                        }
                    }

                    responseLoopExitedNormally = true;
                }
                catch (Exception ex) when (ex is RetryableException || ex is IOException || ex is UnauthorizedAccessException
                    || ex is Win32Exception || ex is AggregateException || ex is OperationCanceledException)
                {
                    exception = ex;
                    allSucceeded = false;
                }
                finally
                {
                    // A disordered response cannot establish a safe prefix. Other failures retain complete predecessor pairs.
                    responseAcceptance.TrySetResult(!InvalidatesResponsePrefix(exception));
                    if (!this.WaitForPacks(tempPackOperations, ref latestTimestamp, out Exception completionFailure))
                    {
                        allSucceeded = false;
                        exception = exception == null ? completionFailure : new AggregateException(exception, completionFailure);
                        if (!responseLoopExitedNormally)
                        {
                            activity.RelatedWarning(10103,
                                new EventMetadata
                                {
                                    { "Area", EtwArea },
                                    { "RequestId", requestId },
                                    { "ResponseId", response.ResponseId },
                                    { "Exception", exception.ToString() },
                                },
                                "Pack finalization failed while the response was interrupted.",
                                Keywords.Telemetry);
                        }
                    }

                    Exception cleanupFailure = this.CleanupUnpublishedPrefetchFiles(activity, tempPackOperations);
                    if (cleanupFailure != null)
                    {
                        allSucceeded = false;
                        exception = exception == null ? cleanupFailure : new AggregateException(exception, cleanupFailure);
                    }

                    FileWriteException.ThrowIfCanceled(exception);

                    packIndexes.AddRange(tempPackOperations
                        .Where(x => x.FinalizationScheduled && x.ReadyTask.Status == TaskStatus.RanToCompletion)
                        .Select(x => x.IdxName));
                }

                if (allSucceeded)
                {
                    /* Clean up any pack files from a previous incomplete prefetch */
                    DeleteStaleIncompletePrefetchPackAndIdxs();

                    return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(
                        new GitObjectsHttpRequestor.GitObjectTaskResult(success: true));
                }
                else
                {
                    return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(
                        exception, shouldRetry: !FileWriteException.IsLocalFailure(exception));
                }
            }
        }

        private Task AddFinalizationTasks(TempPrefetchPackAndIdx currentOperation, Task previousPackTask, Task<bool> responseAcceptance)
        {
            currentOperation.ReadyTask = FinalizePackFileAsync(currentOperation, previousPackTask, responseAcceptance);
            currentOperation.FinalizationScheduled = true;
            return currentOperation.ReadyTask;
        }

        private Exception CleanupUnpublishedPrefetchFiles(ITracer activity, List<TempPrefetchPackAndIdx> operations)
        {
            List<Exception> failures = new List<Exception>();
            foreach (TempPrefetchPackAndIdx operation in operations)
            {
                if (operation.PublicationStarted)
                {
                    continue;
                }

                if (operation.IndexFileCreated)
                {
                    this.CleanupOwnedStagingFile(activity, operation.IndexTempPath, failures);
                }
                if (operation.PackFileCreated)
                {
                    this.CleanupOwnedStagingFile(activity, operation.PackTempPath, failures);
                }
            }

            return failures.Count == 0 ? null : failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }

        private void CleanupOwnedStagingFile(ITracer activity, string path, List<Exception> failures)
        {
            try
            {
                this.fileSystem.SetAttributes(path, FileAttributes.Normal);
                this.fileSystem.DeleteFile(path);
            }
            catch (FileNotFoundException)
            {
                // A failed writer can delete its file before this cleanup.
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
            {
                FileWriteException failure = new FileWriteException($"Failed to delete unpublished file '{path}'.", ex);
                failures.Add(failure);
                this.TraceTempFileFailure(activity, path, failure, "StagingCleanup", null, "AbortLocalIO");
            }
        }

        private static void WaitForFileCompletionSlot(Queue<(Task Completion, bool HasIndexFallback)> pendingCompletions)
        {
            while (true)
            {
                int count = pendingCompletions.Count;
                for (int i = 0; i < count; ++i)
                {
                    (Task Completion, bool HasIndexFallback) pending = pendingCompletions.Dequeue();
                    if (!pending.Completion.IsCompleted)
                    {
                        pendingCompletions.Enqueue(pending);
                    }
                    else if (GetTaskFailureOrNull(pending.Completion) is Exception failure)
                    {
                        AggregateException errors = pending.Completion.Exception;
                        bool hasRecoveryOwner = pending.HasIndexFallback
                            && errors?.InnerExceptions.Count == 1
                            && IsRecoverableIndexFailure(errors.InnerException);
                        if (!hasRecoveryOwner)
                        {
                            ExceptionDispatchInfo.Throw(failure);
                        }
                    }
                }

                if (pendingCompletions.Count < MaxPendingFileCompletions)
                {
                    return;
                }

                Task.WhenAny(pendingCompletions.Select(pending => pending.Completion)).GetAwaiter().GetResult();
            }
        }

        private static bool IsRecoverableIndexFailure(Exception failure)
        {
            return failure is RetryableException && !IsFramingFailure(failure);
        }

        private static bool IsFramingFailure(Exception failure)
        {
            return failure is PrefetchFramingException
                || (failure is AggregateException aggregate && aggregate.InnerExceptions.Any(IsFramingFailure))
                || (failure?.InnerException != null && IsFramingFailure(failure.InnerException));
        }

        private static bool InvalidatesResponsePrefix(Exception failure)
        {
            return (failure is PrefetchFramingException framing && framing.InvalidatesResponsePrefix)
                || (failure is AggregateException aggregate && aggregate.InnerExceptions.Any(InvalidatesResponsePrefix))
                || (failure?.InnerException != null && InvalidatesResponsePrefix(failure.InnerException));
        }

        private async Task<PackFileMetadata> ValidatePrefetchPackAsync(ITracer activity, string packTempPath, Task completion, bool validate)
        {
            await completion.ConfigureAwait(false);
            if (!validate)
            {
                return null;
            }

            await ContentValidationSlots.WaitAsync().ConfigureAwait(false);
            PackValidationStatus? status = null;
            try
            {
                return await Task.Run(() =>
                {
                    using (Stream stream = this.fileSystem.OpenFileStream(
                        packTempPath, FileMode.Open, FileAccess.Read, FileShare.Read, callFlushFileBuffers: false))
                    {
                        PackFileValidationResult result = PackFileValidator.Validate(stream);
                        status = result.Status;
                        if (result.Status != PackValidationStatus.Valid)
                        {
                            throw new RetryableException(result.Error);
                        }

                        return result.Metadata;
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception || ex is RetryableException)
            {
                Exception failure = ex is RetryableException ? ex : new FileWriteException("Failed to read the staged pack.", ex);
                // Attempt cleanup removes owned staging files after all completions settle.
                this.TraceTempFileFailure(
                    activity, packTempPath, failure, "PackValidation", status,
                    FileWriteException.IsLocalFailure(failure) ? "AbortLocalIO" : "RejectPack");
                ExceptionDispatchInfo.Throw(failure);
                throw;
            }
            finally
            {
                ContentValidationSlots.Release();
            }
        }

        private async Task CompleteSuppliedIndexAsync(
            ITracer activity, TempPrefetchPackAndIdx operation, Task<PackFileMetadata> packCompletion, Task indexCompletion, bool validate,
            PrefetchDownloadStatistics statistics)
        {
            string packTempPath = operation.PackTempPath;
            try
            {
                await indexCompletion.ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRecoverableIndexFailure(ex))
            {
                await packCompletion.ConfigureAwait(false);
                Interlocked.Increment(ref statistics.IndexFallbacks);
                await this.StartPackIndexAsync(activity, operation, packCompletion).ConfigureAwait(false);
                return;
            }

            PackFileMetadata pack = await packCompletion.ConfigureAwait(false);
            if (!validate)
            {
                return;
            }

            string indexPath = GetIndexForPack(packTempPath);
            PackIndexValidationResult result;
            await ContentValidationSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                result = await Task.Run(() =>
                {
                    using (Stream stream = this.fileSystem.OpenFileStream(
                        indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, callFlushFileBuffers: false))
                    {
                        return PackIndexValidator.Validate(stream, expectedPack: pack);
                    }
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
            {
                FileWriteException failure = new FileWriteException("Failed to read the staged index.", ex);
                this.TraceTempFileFailure(activity, indexPath, failure, "SuppliedIndexValidation", null, "AbortLocalIO");
                throw failure;
            }
            finally
            {
                ContentValidationSlots.Release();
            }

            if (result.Status != PackValidationStatus.Valid)
            {
                RetryableException failure = new RetryableException(result.Error);
                Exception cleanupResult = failure;
                try
                {
                    this.fileSystem.DeleteFile(indexPath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
                {
                    cleanupResult = new AggregateException(failure, new FileWriteException($"Failed to delete '{indexPath}'.", ex));
                }
                this.TraceTempFileFailure(
                    activity, indexPath, cleanupResult, "SuppliedIndexValidation", result.Status,
                    FileWriteException.IsLocalFailure(cleanupResult) ? "AbortLocalIO" : "GenerateLocalIndex");
                if (FileWriteException.IsLocalFailure(cleanupResult))
                {
                    ExceptionDispatchInfo.Throw(cleanupResult);
                }

                Interlocked.Increment(ref statistics.IndexFallbacks);
                await this.StartPackIndexAsync(activity, operation, packCompletion).ConfigureAwait(false);
            }
        }

        private async Task FinalizePackFileAsync(TempPrefetchPackAndIdx currentOperation, Task previousPackTask, Task<bool> responseAcceptance)
        {
            Task readyTask = currentOperation.ReadyTask;
            try
            {
                await readyTask.ConfigureAwait(false);
            }
            catch
            {
                // Await exposes only one failure from WhenAll. Retain all pack and index failures.
                if (readyTask.Exception != null)
                {
                    throw readyTask.Exception;
                }

                throw;
            }
            if (!await responseAcceptance.ConfigureAwait(false))
            {
                throw new PrefetchFramingException("The response timestamp order does not establish an accepted prefetch prefix.", invalidatesResponsePrefix: true);
            }
            await previousPackTask.ConfigureAwait(false);

            // The marker prevents a partial publication from becoming an accepted checkpoint.
            string markerFilePath = Path.Combine(
                this.Enlistment.GitPackRoot,
                Path.ChangeExtension(currentOperation.PackName, GVFSConstants.InProgressPrefetchMarkerExtension));
            try
            {
                this.fileSystem.OpenFileStream(markerFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, true)
                    .Dispose();
                string packDestination = Path.Combine(this.Enlistment.GitPackRoot, currentOperation.PackName);
                currentOperation.PublicationStarted = true;
                if (!TryMovePackAndIdx(currentOperation.PackTempPath, packDestination, out Exception ex))
                {
                    // A failed rollback can leave a pack. Retain its marker so it cannot become a checkpoint.
                    throw ex;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception || ex is AggregateException)
            {
                throw new FileWriteException("Failed to publish the pack and index.", ex);
            }

            try
            {
                this.fileSystem.DeleteFile(markerFilePath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
            {
                throw new FileWriteException("Failed to remove the prefetch marker.", ex);
            }
        }

        private async Task StartPackIndexAsync(ITracer activity, TempPrefetchPackAndIdx operation, Task packCompletion)
        {
            await packCompletion.ConfigureAwait(false);
            await IndexGenerationSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(() =>
                {
                    GitProcess gitProcessForIndex = this.Enlistment.CreateGitProcess();
                    if (!this.TryBuildIndex(activity, operation.PackTempPath, out GitProcess.Result result, gitProcessForIndex))
                    {
                        if (result.FailureException != null)
                        {
                            ExceptionDispatchInfo.Throw(result.FailureException);
                        }

                        throw new InvalidDataException("Failed to build the pack index: " + result.Errors);
                    }
                    operation.IndexFileCreated = true;
                }).ConfigureAwait(false);
            }
            finally
            {
                IndexGenerationSlots.Release();
            }
        }

        private sealed class PrefetchDownloadStatistics
        {
            public long IndexFallbacks;
        }

        private static Exception GetTaskFailureOrNull(Task task)
        {
            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                return task.Exception ?? ex;
            }

            return null;
        }

        private bool WaitForPacks(List<TempPrefetchPackAndIdx> tempPacks, ref long latestTimestamp, out Exception exception)
        {
            exception = null;
            bool anyFailed = false;
            var exceptions = new List<Exception>();
            foreach (TempPrefetchPackAndIdx tempPack in tempPacks)
            {
                if (tempPack.ReadyTask != null)
                {
                    try
                    {
                        tempPack.ReadyTask.Wait();
                    }
                    catch (AggregateException ex)
                    {
                        exceptions.AddRange(ex.InnerExceptions);
                        anyFailed = true;
                    }
                    catch (Exception ex)
                    {
                        exceptions.Add(ex);
                        anyFailed = true;
                    }
                    if (!tempPack.FinalizationScheduled && tempPack.ReadyTask.Status == TaskStatus.RanToCompletion)
                    {
                        exceptions.Add(new RetryableException("Pack finalization did not start."));
                        anyFailed = true;
                    }
                    if (!anyFailed)
                    {
                        latestTimestamp = tempPack.Timestamp;
                    }
                }
            }

            if (exceptions.Count == 1)
            {
                exception = exceptions[0];
            }
            else if (exceptions.Count > 1)
            {
                exception = new AggregateException(exceptions);
            }

            return !anyFailed;
        }

        /// <summary>
        /// Attempts to build an index for the specified path.  If building the index fails, the pack file is deleted
        /// </summary>
        private bool TryBuildIndex(
            ITracer activity,
            string packFullPath,
            out GitProcess.Result result,
            GitProcess gitProcess)
        {
            result = this.IndexPackFile(packFullPath, gitProcess);

            if (result.ExitCodeIsFailure)
            {
                EventMetadata errorMetadata = CreateEventMetadata();
                Exception exception;
                if (!this.fileSystem.TryDeleteFile(packFullPath, exception: out exception))
                {
                    if (exception != null)
                    {
                        errorMetadata.Add("deleteException", exception.ToString());
                    }

                    errorMetadata.Add("deletedBadPack", "false");
                    Exception primaryFailure = result.FailureException ?? new InvalidDataException(result.Errors);
                    result = WithFileFailure(result, new AggregateException(
                        primaryFailure, new FileWriteException($"Failed to delete '{packFullPath}'.", exception)));
                }

                errorMetadata.Add("Operation", nameof(this.TryBuildIndex));
                errorMetadata.Add("packFullPath", packFullPath);
                activity.RelatedWarning(10104, errorMetadata, result.Errors, Keywords.Telemetry);
            }

            return result.ExitCodeIsSuccess;
        }

        private void CleanupTempFile(ITracer activity, string fullPath)
        {
            Exception e;
            if (!this.fileSystem.TryDeleteFile(fullPath, exception: out e))
            {
                EventMetadata info = CreateEventMetadata(e);
                info.Add("file", fullPath);
                activity.RelatedWarning(10105, info, "Failed to cleanup temp file");
            }
        }

        private void FinalizeTempFile(string sha, LooseObjectToWrite toWrite, bool overwriteExistingObject)
        {
            try
            {
                // Checking for existence reduces warning outputs when a streamed download tries.
                if (this.fileSystem.FileExists(toWrite.ActualFile))
                {
                    if (overwriteExistingObject)
                    {
                        EventMetadata metadata = CreateEventMetadata();
                        metadata.Add("file", toWrite.ActualFile);
                        metadata.Add("tempFile", toWrite.TempFile);
                        metadata.Add(TracingConstants.MessageKey.InfoMessage, $"{nameof(this.FinalizeTempFile)}: Overwriting existing loose object");
                        this.Tracer.RelatedEvent(10106, EventLevel.Informational, $"{nameof(this.FinalizeTempFile)}_OverwriteExistingObject", metadata);

                        this.ValidateTempFile(toWrite.TempFile, sha);
                        this.fileSystem.MoveAndOverwriteFile(toWrite.TempFile, toWrite.ActualFile);
                    }
                }
                else
                {
                    this.ValidateTempFile(toWrite.TempFile, sha);

                    try
                    {
                        this.fileSystem.MoveFile(toWrite.TempFile, toWrite.ActualFile);
                    }
                    catch (IOException ex)
                    {
                        // IOExceptions happen when someone else is writing to our object.
                        // That implies they are doing what we're doing, which should be a success
                        EventMetadata info = CreateEventMetadata(ex);
                        info.Add("file", toWrite.ActualFile);
                        this.Tracer.RelatedWarning(10107, info, $"{nameof(this.FinalizeTempFile)}: Exception moving temp file");
                    }
                }
            }
            finally
            {
                this.CleanupTempFile(this.Tracer, toWrite.TempFile);
            }
        }

        private void ValidateTempFile(string tempFilePath, string finalFilePath)
        {
            using (Stream fs = this.fileSystem.OpenFileStream(tempFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, callFlushFileBuffers: false))
            {
                if (fs.Length == 0)
                {
                    throw new RetryableException($"Temp file '{tempFilePath}' for '{finalFilePath}' was written with 0 bytes");
                }
                else
                {
                    byte[] buffer = new byte[10];

                    // Temp files should always have at least one non-zero byte
                    int bytesRead = fs.Read(buffer, 0, buffer.Length);
                    if (buffer.All(b => b == 0))
                    {
                        RetryableException ex = new RetryableException(
                            $"Temp file '{tempFilePath}' for '{finalFilePath}' was written with {bytesRead} null bytes");

                        EventMetadata eventInfo = CreateEventMetadata(ex);
                        eventInfo.Add("file", tempFilePath);
                        eventInfo.Add("finalFilePath", finalFilePath);
                        this.Tracer.RelatedWarning(10108, eventInfo, $"{nameof(this.ValidateTempFile)}: Temp file invalid");

                        throw ex;
                    }
                }
            }
        }

        private RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult TrySavePackOrLooseObject(
                                                                                                IEnumerable<string> objectShas,
                                                                                                bool unpackObjects,
                                                                                                GitEndPointResponseData responseData,
                                                                                                GitProcess gitProcess)
        {
            if (responseData.ContentType == GitObjectContentType.LooseObject)
            {
                List<string> objectShaList = objectShas.Distinct().ToList();
                if (objectShaList.Count != 1)
                {
                    return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(new InvalidOperationException("Received loose object when multiple objects were requested."), shouldRetry: false);
                }

                // To reduce allocations, reuse the same buffer when writing objects in this batch
                byte[] bufToCopyWith = new byte[StreamUtil.DefaultCopyBufferSize];

                this.WriteLooseObject(responseData.Stream, objectShaList[0], overwriteExistingObject: false, bufToCopyWith: bufToCopyWith);
            }
            else if (responseData.ContentType == GitObjectContentType.BatchedLooseObjects)
            {
                // To reduce allocations, reuse the same buffer when writing objects in this batch
                byte[] bufToCopyWith = new byte[StreamUtil.DefaultCopyBufferSize];

                BatchedLooseObjectDeserializer deserializer = new BatchedLooseObjectDeserializer(
                    responseData.Stream,
                    (stream, sha) => this.WriteLooseObject(stream, sha, overwriteExistingObject: false, bufToCopyWith: bufToCopyWith));
                deserializer.ProcessObjects();
            }
            else
            {
                GitProcess.Result result;
                try
                {
                    result = this.TryAddPackFile(responseData.Stream, unpackObjects, gitProcess);
                }
                catch (Exception ex) when (FileWriteException.IsLocalFailure(ex) && !ContainsCancellation(ex))
                {
                    return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(ex, shouldRetry: false);
                }
                if (result.ExitCodeIsFailure)
                {
                    return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(
                        result.FailureException ?? new InvalidOperationException("Could not add pack file: " + result.Errors), shouldRetry: false);
                }
            }

            return new RetryWrapper<GitObjectsHttpRequestor.GitObjectTaskResult>.CallbackResult(new GitObjectsHttpRequestor.GitObjectTaskResult(true));
        }

        private GitProcess.Result TryAddPackFile(Stream contents, bool unpackObjects, GitProcess gitProcess)
        {
            GitProcess.Result result;

            try
            {
                this.fileSystem.CreateDirectory(this.Enlistment.GitPackRoot);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
            {
                throw new FileWriteException("Failed to create the pack directory.", ex);
            }

            if (unpackObjects)
            {
                result = new GitProcess(this.Enlistment).UnpackObjects(contents);
            }
            else
            {
                string tempPackPath = this.WriteTempPackFile(contents);
                return this.IndexTempPackFile(tempPackPath, gitProcess);
            }

            return result;
        }

        private struct LooseObjectToWrite
        {
            public readonly string TempFile;
            public readonly string ActualFile;

            public LooseObjectToWrite(string tempFile, string actualFile)
            {
                this.TempFile = tempFile;
                this.ActualFile = actualFile;
            }
        }

        private class TempPrefetchPackAndIdx
        {
            public TempPrefetchPackAndIdx(
                long timestamp,
                string packName,
                string packFullPath,
                Task flushTask)
            {
                this.Timestamp = timestamp;
                this.PackName = packName;
                this.PackTempPath = packFullPath;
                this.ReadyTask = flushTask;
            }

            public long Timestamp { get; }

            /// <summary>
            /// The final name of the pack file.
            /// </summary>
            public string PackName { get; }

            /// <summary>
            /// The staging path owned by this operation.
            /// </summary>
            public string PackTempPath { get; }

            /// <summary>
            /// The final name of the index file.
            /// </summary>
            public string IdxName => GetIndexForPack(PackName);

            /// <summary>
            /// The staging index path for this operation.
            /// </summary>
            public string IndexTempPath => GetIndexForPack(PackTempPath);

            /// <summary>
            /// Completion of the writers, validation, generation, and any scheduled publication.
            /// </summary>
            public Task ReadyTask { get; set; }
            public bool FinalizationScheduled { get; set; }
            public bool PackFileCreated { get; set; }
            public bool IndexFileCreated { get; set; }
            public bool PublicationStarted { get; set; }
        }
    }
}
