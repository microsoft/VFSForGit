using System;
using System.IO;
using System.Linq;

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
    }
}
