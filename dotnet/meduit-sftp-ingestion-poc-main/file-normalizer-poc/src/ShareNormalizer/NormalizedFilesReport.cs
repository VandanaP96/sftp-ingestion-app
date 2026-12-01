using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Writes <c>Normalized_Files_Inventory.xlsx</c> - every file that is actually sitting in the
    /// normalized tree (and the quarantine tree), with the SOURCE path it came from.
    ///
    /// <b>Built from the TREES, not from this run's activity</b> (corrected 2026-08-30, see
    /// notes/Dedup_Issue.md). The first version collected rows as files streamed through
    /// InventoryWriter, which is only complete on a cold run: ScanFolderCache legitimately skips
    /// folders whose file count has not changed, so their files are never enumerated and never reach
    /// the writer at all. On a normal warm re-run that produced 294 rows against 85,449 real files.
    ///
    /// This is the same mistake CLAUDE.md already records from the 2026-09-03 coverage-report round -
    /// "a report about cumulative state must be built from cumulative state" - so the rule is applied
    /// properly here: the file list comes from walking the trees, and the run's own records are used
    /// ONLY to enrich each file with where it came from.
    ///
    /// The source path is recovered from <c>inventory.csv</c>, the append-only record that already
    /// holds exactly that mapping for every file ever processed. It is streamed, and only rows whose
    /// NormalizedPath matches a file actually present are kept, so memory is bounded by the size of
    /// the tree rather than by the (much larger, cumulative) CSV.
    /// </summary>
    internal static class NormalizedFilesReport
    {
        private static readonly Regex YearMonthRx = new Regex(@"^\d{4}_\d{2}$");

        // Skip outcomes worth investigating. Files excluded by outputFileMarkers /
        // excludeFilePatterns (SKIPPED_EXCLUDED) and by the recency window (SKIPPED_OLD) are
        // deliberately absent - the request was for what survived those filters, and including them
        // buries the rows worth reading under configured noise.
        private static readonly HashSet<string> SkippedActions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SKIPPED_NO_CLIENT", "SKIPPED_EXTENSION", "SKIPPED_NO_ENABLE_PATTERN",
            "SKIPPED_NOT_BEST_MATCH", "SKIPPED_DUPLICATE_ARCHIVE_COPY", "ERROR_READ"
        };

        private sealed class TreeFile
        {
            public string Location;
            public string System;
            public string Client;
            public string Enable;
            public string YearMonth;
            public string StoredName;
            public string FullPath;
            public long Size;
            public DateTime Modified;
        }

        private sealed class SourceInfo
        {
            public string SourcePath;
            public string OriginalName;
            public string Action;
            public string Sha;
        }

        private sealed class SkippedRow
        {
            public string System;
            public string Client;
            public string Enable;
            public string FileName;
            public string Extension;
            public string Size;
            public string Modified;
            public string Action;
            public string SourcePath;
        }

        public static void Generate(
            Config cfg,
            Logger log,
            string organizedRoot,
            string inventoryCsvPath,
            string outputPath,
            int threads)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
                return;

            try
            {
                DateTime started = DateTime.Now;

                List<TreeFile> files = new List<TreeFile>();

                CollectTree(organizedRoot, "Normalized", files, threads, log);

                if (!string.IsNullOrWhiteSpace(cfg.QuarantineRoot))
                    CollectTree(cfg.QuarantineRoot, "Quarantine", files, threads, log);

                log.Log(string.Format(
                    "NORMALIZED FILES REPORT : {0:N0} file(s) found in the normalized/quarantine trees.",
                    files.Count));

                Dictionary<string, SourceInfo> byNormalizedPath;
                List<SkippedRow> skipped;

                ReadInventory(inventoryCsvPath, files, cfg.NormalizedFilesInventoryMaxRows, log,
                              out byNormalizedPath, out skipped);

                Write(cfg, log, outputPath, files, byNormalizedPath, skipped, started);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write the normalized-files report : " + ex.Message);
            }
        }

        // ---------------------------------------------------------------------------------------
        // 1. What is actually on disk
        // ---------------------------------------------------------------------------------------

        private static void CollectTree(
            string root, string location, List<TreeFile> into, int threads, Logger log)
        {
            if (string.IsNullOrWhiteSpace(root) ||
                !Directory.Exists(LongPath.ToLongPathSafe(root)))
            {
                return;
            }

            List<string> systemDirs = SafeDirs(root, log);

            // Parallel across CLIENT folders, the same shape (and for the same UNC-latency reason)
            // as FileDiscoveryHelper.Discover and the coverage report's own walk.
            List<string> clientDirs = new List<string>();

            foreach (string systemDir in systemDirs)
                clientDirs.AddRange(SafeDirs(systemDir, log));

            object gate = new object();

            Parallel.ForEach(
                clientDirs,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) },
                clientDir =>
                {
                    List<TreeFile> local = new List<TreeFile>();

                    try
                    {
                        string client = Path.GetFileName(clientDir);
                        string system = Path.GetFileName(Path.GetDirectoryName(clientDir));

                        CollectClient(clientDir, location, system, client, local, log);
                    }
                    catch (Exception ex)
                    {
                        log.Log("  [WARN] report walk failed for '" + clientDir + "' : " + ex.Message);
                    }

                    if (local.Count > 0)
                    {
                        lock (gate)
                        {
                            into.AddRange(local);
                        }
                    }
                });
        }

        /// <summary>
        /// Handles BOTH real layouts: <c>Client\Enable\yyyy_MM\file</c> and the enable-less
        /// <c>Client\yyyy_MM\file</c> that Scanner produces when FILE_LIST resolves no enable (the
        /// same distinction FileDiscoveryHelper had to learn on 2026-08-17).
        /// </summary>
        private static void CollectClient(
            string clientDir, string location, string system, string client,
            List<TreeFile> into, Logger log)
        {
            foreach (string level1 in SafeDirs(clientDir, log))
            {
                string name1 = Path.GetFileName(level1);

                if (YearMonthRx.IsMatch(name1))
                {
                    AddFiles(level1, location, system, client, "", name1, into, log);
                    continue;
                }

                foreach (string level2 in SafeDirs(level1, log))
                {
                    string name2 = Path.GetFileName(level2);

                    if (YearMonthRx.IsMatch(name2))
                        AddFiles(level2, location, system, client, name1, name2, into, log);
                }
            }
        }

        private static void AddFiles(
            string folder, string location, string system, string client, string enable,
            string yearMonth, List<TreeFile> into, Logger log)
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles(LongPath.ToLongPathSafe(folder)))
                {
                    string plain = StripLongPrefix(path);

                    long size = 0;
                    DateTime modified = DateTime.MinValue;

                    try
                    {
                        FileInfo fi = new FileInfo(path);
                        size = fi.Length;
                        modified = fi.LastWriteTime;
                    }
                    catch { /* listed even if its attributes cannot be read */ }

                    into.Add(new TreeFile
                    {
                        Location = location,
                        System = system,
                        Client = client,
                        Enable = enable,
                        YearMonth = yearMonth,
                        StoredName = Path.GetFileName(plain),
                        FullPath = plain,
                        Size = size,
                        Modified = modified
                    });
                }
            }
            catch (Exception ex)
            {
                log.Log("  [WARN] report could not list '" + folder + "' : " + ex.Message);
            }
        }

        /// <summary>
        /// Enumerating through a "\\?\"-prefixed path returns prefixed results, and that prefix must
        /// never reach the report - the Full Path column has to match what inventory.csv recorded, or
        /// the source-path lookup silently finds nothing.
        /// </summary>
        private static string StripLongPrefix(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                return @"\\" + path.Substring(8);

            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                return path.Substring(4);

            return path;
        }

        private static List<string> SafeDirs(string path, Logger log)
        {
            try
            {
                List<string> dirs = new List<string>();

                foreach (string d in Directory.EnumerateDirectories(LongPath.ToLongPathSafe(path)))
                    dirs.Add(StripLongPrefix(d));      // keep every path plain from here on

                return dirs;
            }
            catch (Exception ex)
            {
                log.Log("  [WARN] report could not list '" + path + "' : " + ex.Message);
                return new List<string>();
            }
        }

        // ---------------------------------------------------------------------------------------
        // 2. Where each of them came from
        // ---------------------------------------------------------------------------------------

        private static void ReadInventory(
            string inventoryCsvPath,
            List<TreeFile> files,
            int maxSkippedRows,
            Logger log,
            out Dictionary<string, SourceInfo> byNormalizedPath,
            out List<SkippedRow> skipped)
        {
            byNormalizedPath =
                new Dictionary<string, SourceInfo>(StringComparer.OrdinalIgnoreCase);

            Dictionary<string, SkippedRow> skippedBySource =
                new Dictionary<string, SkippedRow>(StringComparer.OrdinalIgnoreCase);

            skipped = new List<SkippedRow>();

            if (string.IsNullOrWhiteSpace(inventoryCsvPath) ||
                !File.Exists(LongPath.ToLongPathSafe(inventoryCsvPath)))
            {
                log.Log("NORMALIZED FILES REPORT : inventory.csv not found - source paths will be "
                        + "blank. (" + inventoryCsvPath + ")");
                return;
            }

            // Only rows pointing at a file that really exists are worth keeping, so memory stays
            // bounded by the TREE rather than by the cumulative CSV (which spans every past run).
            HashSet<string> wanted =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (TreeFile f in files)
                wanted.Add(f.FullPath);

            long lines = 0;

            try
            {
                using (StreamReader reader =
                    new StreamReader(LongPath.ToLongPathSafe(inventoryCsvPath)))
                {
                    string line = reader.ReadLine();      // header

                    while ((line = reader.ReadLine()) != null)
                    {
                        lines++;

                        string[] c = SplitCsv(line);

                        if (c.Length < 14)
                            continue;

                        string action = c[10];
                        string sourcePath = c[12];
                        string normalizedPath = c[13];

                        if (normalizedPath.Length > 0 && wanted.Contains(normalizedPath))
                        {
                            // Last row wins: a file re-processed on a later run has the most
                            // accurate source for the copy currently on disk.
                            byNormalizedPath[normalizedPath] =
                                new SourceInfo
                                {
                                    SourcePath = sourcePath,
                                    OriginalName = c[5],
                                    Action = action,
                                    Sha = c[11]
                                };
                        }

                        if (SkippedActions.Contains(action) && sourcePath.Length > 0)
                        {
                            skippedBySource[sourcePath] =
                                new SkippedRow
                                {
                                    System = c[1],
                                    Client = c[2],
                                    Enable = c[3],
                                    FileName = c[5],
                                    Extension = c[6],
                                    Size = c[7],
                                    Modified = c[8],
                                    Action = action,
                                    SourcePath = sourcePath
                                };
                        }
                        else if (sourcePath.Length > 0 && skippedBySource.Count > 0)
                        {
                            // The same source file was later processed successfully - its earlier
                            // skip no longer describes reality, so drop it.
                            skippedBySource.Remove(sourcePath);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                log.Log("NORMALIZED FILES REPORT : could not fully read inventory.csv ("
                        + ex.Message + ") - continuing with what was read.");
            }

            foreach (SkippedRow r in skippedBySource.Values)
            {
                if (skipped.Count >= maxSkippedRows)
                    break;

                skipped.Add(r);
            }

            log.Log(string.Format(
                "NORMALIZED FILES REPORT : read {0:N0} inventory row(s); matched {1:N0} source path(s), "
                + "{2:N0} skipped file(s).",
                lines, byNormalizedPath.Count, skipped.Count));
        }

        private static string[] SplitCsv(string line)
        {
            List<string> fields = new List<string>(14);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            bool quoted = false;

            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];

                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                        else quoted = false;
                    }
                    else sb.Append(ch);
                }
                else if (ch == '"') quoted = true;
                else if (ch == ',') { fields.Add(sb.ToString()); sb.Length = 0; }
                else sb.Append(ch);
            }

            fields.Add(sb.ToString());
            return fields.ToArray();
        }

        // ---------------------------------------------------------------------------------------
        // 3. The workbook
        // ---------------------------------------------------------------------------------------

        private static void Write(
            Config cfg, Logger log, string outputPath, List<TreeFile> files,
            Dictionary<string, SourceInfo> byNormalizedPath, List<SkippedRow> skipped,
            DateTime started)
        {
            files.Sort((a, b) =>
            {
                int n = string.Compare(a.System, b.System, StringComparison.OrdinalIgnoreCase);
                if (n != 0) return n;
                n = string.Compare(a.Client, b.Client, StringComparison.OrdinalIgnoreCase);
                if (n != 0) return n;
                n = string.Compare(a.Enable, b.Enable, StringComparison.OrdinalIgnoreCase);
                if (n != 0) return n;
                n = string.Compare(a.YearMonth, b.YearMonth, StringComparison.OrdinalIgnoreCase);
                if (n != 0) return n;
                return string.Compare(a.StoredName, b.StoredName, StringComparison.OrdinalIgnoreCase);
            });

            XlsxWriter wb = new XlsxWriter();

            XlsxWriter.Sheet sheet = wb.AddSheet("Normalized Files");

            sheet.Headers.AddRange(new[]
            {
                "Location", "Source System", "Client", "Enable", "Year Month",
                "Original File Name", "Stored File Name", "Renamed", "Extension",
                "File Size (bytes)", "File Last Modified", "Action", "SHA-256",
                "Source Path", "Full Path"
            });

            int cap = cfg.NormalizedFilesInventoryMaxRows > 0
                ? cfg.NormalizedFilesInventoryMaxRows
                : 400000;

            int written = 0;
            int dropped = 0;
            int relist = 0;
            int stamped = 0;
            int noSource = 0;

            foreach (TreeFile f in files)
            {
                SourceInfo info;
                byNormalizedPath.TryGetValue(f.FullPath, out info);

                if (info == null) noSource++;

                string original =
                    info != null && info.OriginalName.Length > 0 ? info.OriginalName : f.StoredName;

                string renamed = "";

                if (!string.Equals(original, f.StoredName, StringComparison.OrdinalIgnoreCase))
                {
                    if (f.StoredName.StartsWith("Relist_", StringComparison.OrdinalIgnoreCase))
                    {
                        renamed = "RELIST prefix (re-send of a file with this name)";
                        relist++;
                    }
                    else
                    {
                        renamed = "Date-Modified prefix (same name, different content)";
                        stamped++;
                    }
                }
                else if (f.StoredName.StartsWith("Relist_", StringComparison.OrdinalIgnoreCase))
                {
                    renamed = "RELIST prefix (re-send of a file with this name)";
                    relist++;
                }
                else if (Regex.IsMatch(f.StoredName, @"^\d{12}_"))
                {
                    renamed = "Date-Modified prefix (same name, different content)";
                    stamped++;
                }

                if (written >= cap) { dropped++; continue; }

                sheet.AddRow(
                    f.Location,
                    f.System,
                    f.Client,
                    f.Enable,
                    f.YearMonth,
                    original,
                    f.StoredName,
                    renamed,
                    Path.GetExtension(f.StoredName).ToLowerInvariant(),
                    f.Size,
                    f.Modified == DateTime.MinValue
                        ? ""
                        : f.Modified.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    info != null ? info.Action : "",
                    info != null ? info.Sha : "",
                    info != null ? info.SourcePath : "",
                    f.FullPath);

                written++;
            }

            XlsxWriter.Sheet skippedSheet = wb.AddSheet("Skipped Files");

            skippedSheet.Headers.AddRange(new[]
            {
                "Source System", "Client", "Enable", "File Name", "Extension",
                "File Size (bytes)", "Source Last Modified", "Skip Action", "Why", "Source Path"
            });

            foreach (SkippedRow r in skipped)
            {
                skippedSheet.AddRow(
                    r.System, r.Client, r.Enable, r.FileName, r.Extension, r.Size, r.Modified,
                    r.Action, Explain(r.Action), r.SourcePath);
            }

            XlsxWriter.Sheet summary = wb.AddSheet("Summary");
            summary.Headers.AddRange(new[] { "Metric", "Value" });

            summary.AddRow("Generated", DateTime.Now.ToString(
                "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            summary.AddRow("Built in (seconds)",
                Math.Round((DateTime.Now - started).TotalSeconds, 1));
            summary.AddRow("Files listed", written);
            summary.AddRow("  ...in the normalized tree", CountLocation(files, "Normalized"));
            summary.AddRow("  ...in quarantine", CountLocation(files, "Quarantine"));
            summary.AddRow("  ...stored under a RELIST prefix", relist);
            summary.AddRow("  ...stored under a Date-Modified prefix", stamped);
            summary.AddRow("  ...with no source path in inventory.csv", noSource);
            summary.AddRow("Skipped files listed", skipped.Count);
            summary.AddRow("Row cap per sheet", cap);
            summary.AddRow("Rows dropped by the cap", dropped);

            wb.Save(outputPath);

            log.Log(string.Format(
                "NORMALIZED FILES REPORT : {0:N0} file(s) listed ({1:N0} relist, {2:N0} date-prefixed, "
                + "{3:N0} without a source path), {4:N0} skipped -> {5}",
                written, relist, stamped, noSource, skipped.Count, outputPath));

            if (dropped > 0)
            {
                log.Log(string.Format(
                    "NORMALIZED FILES REPORT : WARNING - row cap {0:N0} reached; {1:N0} file(s) were "
                    + "NOT listed. Raise normalizedFilesInventoryMaxRows to see them all.",
                    cap, dropped));
            }

            if (noSource > 0)
            {
                log.Log(string.Format(
                    "NORMALIZED FILES REPORT : {0:N0} file(s) have no matching inventory.csv row, so "
                    + "their Source Path is blank - normal for files normalized by an older build, or "
                    + "if inventory.csv was cleared.", noSource));
            }
        }

        private static int CountLocation(List<TreeFile> files, string location)
        {
            int n = 0;

            foreach (TreeFile f in files)
            {
                if (string.Equals(f.Location, location, StringComparison.OrdinalIgnoreCase))
                    n++;
            }

            return n;
        }

        private static string Explain(string action)
        {
            switch ((action ?? "").ToUpperInvariant())
            {
                case "SKIPPED_NO_CLIENT":
                    return "No folder in this path matches a client on this system's FILE_LIST sheet "
                         + "(exact, or within the fuzzy threshold).";

                case "SKIPPED_EXTENSION":
                    return "Extension is not listed in dataExtensions.";

                case "SKIPPED_NO_ENABLE_PATTERN":
                    return "Did not match any of this client's enable file patterns closely enough "
                         + "(fileEnableMatchThresholdPercent).";

                case "SKIPPED_NOT_BEST_MATCH":
                    return "Another file in the same folder fits this pattern row better.";

                case "SKIPPED_DUPLICATE_ARCHIVE_COPY":
                    return "Same file name exists outside an ORIGINALS/ORIG/ORG-FILES-style folder; "
                         + "that copy was kept instead.";

                case "ERROR_READ":
                    return "Could not be read (permission, lock, or share error).";

                default:
                    return "";
            }
        }
    }
}
