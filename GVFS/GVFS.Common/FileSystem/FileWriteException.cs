using System;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;

namespace GVFS.Common.FileSystem
{
    /// <summary>
    /// Identifies a local write, completion, or publication failure, not a source-stream failure.
    /// The inner exception retains the original error, including native error codes.
    /// </summary>
    public class FileWriteException : IOException
    {
        public FileWriteException(string message, Exception innerException)
            : base(message, innerException)
        {
        }

        public static bool IsLocalFailure(Exception failure)
        {
            return failure is FileWriteException
                || (failure is AggregateException aggregate && aggregate.InnerExceptions.Any(IsLocalFailure));
        }

        internal static OperationCanceledException GetCancellation(Exception failure)
        {
            if (failure is OperationCanceledException cancellation)
            {
                return cancellation;
            }

            if (failure is AggregateException aggregate)
            {
                return aggregate.InnerExceptions.Select(GetCancellation).FirstOrDefault(error => error != null);
            }

            // An I/O error can wrap a canceled timeout task without an operation cancellation.
            return null;
        }

        internal static void ThrowIfCanceled(Exception failure)
        {
            if (GetCancellation(failure) is OperationCanceledException cancellation)
            {
                if (failure is OperationCanceledException)
                {
                    ExceptionDispatchInfo.Throw(failure);
                }

                throw new OperationCanceledException(cancellation.Message, failure, cancellation.CancellationToken);
            }
        }
    }
}
