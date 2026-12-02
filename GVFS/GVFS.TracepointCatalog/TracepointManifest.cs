using System;
using System.Collections.Generic;
using System.IO;
using GVFS.Tracepoints;

namespace GVFS.TracepointCatalog
{
    public static class TracepointManifest
    {
        public static bool AddSite(Dictionary<int, Site> sites, Site site)
        {
            if (site == null || site.Id <= 0 || !TracepointSchema.IsRepositoryPath(site.Path) ||
                site.Line <= 0 || site.Column <= 0 || string.IsNullOrWhiteSpace(site.Symbol))
            {
                throw new InvalidDataException("A tracepoint manifest entry requires a positive Int32 ID, a repository-relative path, positive coordinates, and a symbol.");
            }

            if (sites.TryGetValue(site.Id, out Site previous))
            {
                // Linked source and multi-target builds describe the same physical callsite.
                return string.Equals(previous.Path, site.Path, StringComparison.OrdinalIgnoreCase) &&
                    previous.Line == site.Line && previous.Column == site.Column;
            }

            sites.Add(site.Id, site);
            return true;
        }

        public sealed record Site(int Id, string Path, int Line, int Column, string Symbol);
    }
}
