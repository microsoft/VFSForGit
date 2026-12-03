using System;

namespace GVFS.Common.Tracing
{
    [AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TracepointIdAttribute : Attribute
    {
    }
}
