using GVFS.Common.Database;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.Common
{
    public static class PathInspectionReader
    {
        public static InspectionSource ReadPlaceholders(string dotGVFSRoot, string relativePath)
        {
            InspectionSource result = new InspectionSource { Source = "PlaceholderDatabaseReadOnly" };
            string databasePath = Path.Combine(dotGVFSRoot, GVFSConstants.DotGVFS.Databases.VFSForGit);
            try
            {
                SqliteConnectionStringBuilder builder = new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 1,
                };
                using (SqliteConnection connection = new SqliteConnection(builder.ToString()))
                {
                    connection.Open();
                    foreach (string ancestor in InspectionPaths.Ancestors(relativePath))
                    {
                        using (SqliteCommand command = connection.CreateCommand())
                        {
                            command.CommandText = "SELECT path, pathType, sha FROM Placeholder WHERE path = $path;";
                            command.Parameters.AddWithValue("$path", ancestor.Replace('/', Path.DirectorySeparatorChar));
                            using (SqliteDataReader reader = command.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    result.Entries.Add(new InspectionEntry
                                    {
                                        Path = reader.GetString(0),
                                        Kind = ((PlaceholderTable.PlaceholderData.PlaceholderType)reader.GetInt32(1)).ToString(),
                                        Sha = reader.IsDBNull(2) ? null : reader.GetString(2),
                                    });
                                }
                            }
                        }
                    }
                }

                result.Status = InspectionStatus.Complete;
            }
            catch (Exception exception) when (InspectionPaths.IsExpectedReadException(exception))
            {
                result.Status = InspectionStatus.Failed;
                result.Error = exception.Message;
                result.DiagnosticDetails = exception.ToString();
            }

            return result;
        }

        public static InspectionSource ReadModifiedPaths(string dotGVFSRoot, string relativePath)
        {
            InspectionSource result = new InspectionSource { Source = "ModifiedPathsFile" };
            HashSet<string> candidates = new HashSet<string>(InspectionPaths.Ancestors(relativePath), GVFSPlatform.Instance.Constants.PathComparer);
            Dictionary<string, InspectionEntry> matches = new Dictionary<string, InspectionEntry>(GVFSPlatform.Instance.Constants.PathComparer);
            try
            {
                string filePath = Path.Combine(dotGVFSRoot, GVFSConstants.DotGVFS.Databases.ModifiedPaths);
                bool changedDuringRead;
                using (FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream))
                {
                    long initialLength = stream.Length;
                    if (stream.Length > 0)
                    {
                        stream.Position = stream.Length - 1;
                        if (stream.ReadByte() != '\n')
                        {
                            throw new InvalidDataException("The modified paths file ends with an incomplete record.");
                        }

                        stream.Position = 0;
                    }

                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length < 3 || (line[0] != 'A' && line[0] != 'D') || line[1] != ' ')
                        {
                            throw new InvalidDataException("The modified paths file contains an invalid record.");
                        }

                        string path = line.Substring(2).Replace('\\', '/');
                        bool folder = path.EndsWith("/", StringComparison.Ordinal);
                        string normalized = path.TrimEnd('/');
                        if (candidates.Contains(normalized) && (folder || normalized.Equals(relativePath, GVFSPlatform.Instance.Constants.PathComparison)))
                        {
                            if (line[0] == 'A')
                            {
                                matches[path] = new InspectionEntry { Path = path, Kind = folder ? "RecursiveFolder" : "File" };
                            }
                            else
                            {
                                matches.Remove(path);
                            }
                        }

                    }

                    changedDuringRead = stream.Length != initialLength;
                }

                result.Entries = InspectionPaths.GetModifiedEntries(
                    relativePath,
                    (path, folder) => matches.ContainsKey(path + (folder ? "/" : string.Empty)));
                result.Status = changedDuringRead ? InspectionStatus.Partial : InspectionStatus.Complete;
                if (changedDuringRead)
                {
                    result.Error = "The modified paths file changed during inspection.";
                }
            }
            catch (Exception exception) when (InspectionPaths.IsExpectedReadException(exception))
            {
                result.Status = InspectionStatus.Failed;
                result.Error = exception.Message;
                result.DiagnosticDetails = exception.ToString();
            }

            return result;
        }
    }
}
