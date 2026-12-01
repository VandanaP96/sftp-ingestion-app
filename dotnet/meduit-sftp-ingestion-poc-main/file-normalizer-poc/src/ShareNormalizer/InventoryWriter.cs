using System;
using System.Globalization;
using System.IO;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Thread-safe append-only inventory writer.
    /// </summary>
    internal sealed class InventoryWriter : IDisposable
    {
        public const string Header =
            "ScanTimeUtc,System,Client,EnableName,ClientCode,FileName,Extension,SizeBytes,LastWriteUtc,Kind,Action,Sha256,SourceFullPath,NormalizedPath";

        private readonly AsyncFileAppender _appender;

        public InventoryWriter(string path)
        {
            bool writeHeader =
                !File.Exists(path);

            _appender =
                new AsyncFileAppender(path, true);

            if (writeHeader)
            {
                _appender.WriteLine(Header);
            }
        }

        public void WriteRow(
            string system,
            string client,
            string enableName,
            string clientCode,
            FileInfo file,
            string sourcePath,
            string kind,
            string action,
            string sha,
            string normalized)
        {
            // sourcePath is the caller's plain (non long-path-prefixed) path string, used here
            // instead of file.FullName - file is constructed from a "\\?\UNC\"-prefixed path (see
            // Scanner.ProcessFile) so its attribute queries (Length, LastWriteTimeUtc) work past
            // MAX_PATH, but FullName would echo that prefix straight into this CSV column.
            string line =
                string.Join(",",
                new[]
                {
                    Csv(DateTime.UtcNow.ToString("s", CultureInfo.InvariantCulture)),
                    Csv(system),
                    Csv(client),
                    Csv(enableName),
                    Csv(clientCode),
                    Csv(file.Name),
                    Csv(file.Extension.ToLowerInvariant()),
                    Csv(file.Length.ToString(CultureInfo.InvariantCulture)),
                    Csv(file.LastWriteTimeUtc.ToString("s", CultureInfo.InvariantCulture)),
                    Csv(kind),
                    Csv(action),
                    Csv(sha ?? ""),
                    Csv(sourcePath),
                    Csv(normalized)
                });

            _appender.WriteLine(line);
        }

        private static string Csv(string value)
        {
            value = value ?? "";

            if (value.IndexOfAny(
                new[]
                {
                    ',',
                    '"',
                    '\r',
                    '\n'
                }) >= 0)
            {
                value =
                    "\"" +
                    value.Replace("\"", "\"\"") +
                    "\"";
            }

            return value;
        }

        public void Dispose()
        {
            _appender.Dispose();
        }
    }
}