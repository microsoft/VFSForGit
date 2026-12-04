using System;
using System.Collections.Concurrent;
using System.ComponentModel;

namespace GVFS.Common.Tracing
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class TracepointCatalog
    {
        private static readonly ConcurrentDictionary<int, byte> registeredIds = new ConcurrentDictionary<int, byte>();

        public static void RegisterGeneratedIds(int[] ids)
        {
            ArgumentNullException.ThrowIfNull(ids);
            foreach (int id in ids)
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
            }

            foreach (int id in ids)
            {
                registeredIds.TryAdd(id, 0);
            }
        }

        internal static bool IsRegistered(int id) => registeredIds.ContainsKey(id);
    }
}
