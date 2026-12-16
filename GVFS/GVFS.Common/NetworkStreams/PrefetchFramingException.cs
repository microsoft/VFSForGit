namespace GVFS.Common.NetworkStreams
{
    public sealed class PrefetchFramingException : RetryableException
    {
        public PrefetchFramingException(string message)
            : base(message)
        {
        }
    }
}
