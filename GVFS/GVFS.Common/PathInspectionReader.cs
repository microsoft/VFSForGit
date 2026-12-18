using GVFS.Common.Database;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
                                    if (reader.IsDBNull(0) || reader.IsDBNull(1) ||
                                        reader.GetFieldType(0) != typeof(string) || reader.GetFieldType(1) != typeof(long) ||
                                        (!reader.IsDBNull(2) && reader.GetFieldType(2) != typeof(string)))
                                    {
                                        throw new InvalidDataException("The placeholder database contains an invalid row.");
                                    }

                                    long pathType = reader.GetInt64(1);
                                    result.Entries.Add(new InspectionEntry
                                    {
                                        Path = reader.GetString(0),
                                        Kind = pathType >= 0 && pathType <= 3
                                            ? ((PlaceholderTable.PlaceholderData.PlaceholderType)pathType).ToString()
                                            : "Unknown(" + pathType.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")",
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
            HashSet<string> matches = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                string filePath = Path.Combine(dotGVFSRoot, GVFSConstants.DotGVFS.Databases.ModifiedPaths);
                bool changedDuringRead;
                using (FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream))
                {
                    long initialLength = stream.Length;
                    bool incompleteTail = false;
                    if (stream.Length > 0)
                    {
                        stream.Position = stream.Length - 1;
                        if (stream.ReadByte() != '\n')
                        {
                            incompleteTail = true;
                            int count = (int)Math.Min(initialLength, 4096);
                            byte[] tail = new byte[count];
                            stream.Position = initialLength - count;
                            stream.ReadExactly(tail);
                            result.RawTailBase64 = Convert.ToBase64String(tail);
                        }

                        stream.Position = 0;
                    }

                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (incompleteTail && reader.EndOfStream)
                        {
                            result.Status = InspectionStatus.Partial;
                            result.Error = "An incomplete final record was not replayed. RawTailBase64 retains up to the last 4096 bytes.";
                            break;
                        }

                        if (line.Length < 3 || (line[0] != 'A' && line[0] != 'D') || line[1] != ' ')
                        {
                            throw new InvalidDataException("The modified paths file contains an invalid record.");
                        }

                        string path = line.Substring(2);
                        bool folder = path.EndsWith("/", StringComparison.Ordinal);
                        string normalized = path.TrimEnd('/');
                        if (candidates.Contains(normalized) && (folder || normalized.Equals(relativePath, GVFSPlatform.Instance.Constants.PathComparison)))
                        {
                            if (line[0] == 'A')
                            {
                                matches.Add(path);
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
                    (path, folder) => matches.Any(key => key.Equals(path + (folder ? "/" : string.Empty), GVFSPlatform.Instance.Constants.PathComparison)));
                result.Status = changedDuringRead || result.RawTailBase64 != null ? InspectionStatus.Partial : InspectionStatus.Complete;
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
