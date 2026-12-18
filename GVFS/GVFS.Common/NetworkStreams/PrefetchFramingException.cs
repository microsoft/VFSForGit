namespace GVFS.Common.NetworkStreams
{
    public sealed class PrefetchFramingException : RetryableException
    {
        public PrefetchFramingException(string message, bool invalidatesResponsePrefix = false)
            : base(message)
        {
            this.InvalidatesResponsePrefix = invalidatesResponsePrefix;
        }

        public bool InvalidatesResponsePrefix { get; }
    }
}
