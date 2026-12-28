using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Finds files sitting in the WRONG enable folder - placed there by an earlier, buggier build -
    /// and optionally removes them so a normal re-run can re-place them correctly.
    ///
    /// WHY THIS IS A SEPARATE, OPT-IN MODE AND NOT PART OF THE NORMAL SCAN (2026-08-24, see
    /// notes/Client_Enable_Skip.md - the user asked directly whether to build it into every run):
    ///
    ///   COST - deciding whether a file is misplaced means walking the whole normalized tree at FILE
    ///   level. That is the same operation that took 2h11m when it was single-threaded (see the
    ///   2026-08-06 discovery-parallelization entry). Paying it on every run, permanently, to fix a
    ///   one-time historical problem is the wrong trade.
    ///
    ///   RISK - automatic deletion during a normal run would fight several things that are correct:
    ///   a file legitimately present in two enables (see PatternMatcher.TwinEnables), a file already
    ///   uploaded and archived whose DETAIL row is the audit trail for something that really shipped,
    ///   and a file moved to quarantine awaiting an SME rename. It would also churn destructively
    ///   every time the matching logic changes - which it has repeatedly - and could race the
    ///   interleaved Inventory pass that may be registering the very file being deleted.
    ///
    ///   PRECEDENT - this codebase's stated rule is that the tool never retroactively "fixes" what an
    ///   earlier build placed (CLAUDE.md, 2026-07-27). Keeping that true means keeping the scan
    ///   non-destructive.
    ///
    /// So: same real matching logic, run deliberately, with a dry run by default and a human
    /// checkpoint before anything is deleted.
    ///
    /// USAGE
    ///   ShareNormalizer.exe --verify-placement              report only (writes a CSV, deletes nothing)
    ///   ShareNormalizer.exe --verify-placement --apply      also delete the misplaced copies and
    ///                                                       emit the SQL to clear their DETAIL rows
    /// </summary>
    internal static class PlacementVerifier
    {
        private sealed class Finding
        {
            public string System;
            public string Client;
            public string CurrentEnable;
            public string ExpectedEnable;
            public string FileName;
            public string FullPath;
            public string YearMonth;
        }

        public static int Run(Config cfg, Logger log, FileListCatalog catalog, bool apply, bool deleteRows)
        {
            if (catalog == null)
            {
                log.Log("PLACEMENT VERIFY : FILE_LIST.xlsx was not loaded - cannot verify.");
                return 1;
            }

            string organized =
                Path.Combine(cfg.OutputRoot, "organized");

            if (!Directory.Exists(organized))
            {
                log.Log("PLACEMENT VERIFY : nothing to check - '" + organized + "' does not exist.");
                return 0;
            }

            log.Log("");
            log.Log("==============================================================");
            log.Log("PLACEMENT VERIFY " + (apply ? "(APPLY - files will be deleted)" : "(report only)"));
            log.Log("==============================================================");
            log.Log("Root : " + organized);

            List<Finding> findings = new List<Finding>();

            int filesChecked = 0;
            int undecidable = 0;

            foreach (string systemDir in SafeDirs(organized, log))
            {
                string system = Path.GetFileName(systemDir);

                foreach (string clientDir in SafeDirs(systemDir, log))
                {
                    string client = Path.GetFileName(clientDir);

                    // The catalog resolves a client from any path segment, so the client folder name
                    // alone is the correct thing to hand it here.
                    string[] segs = { client };

                    foreach (string enableDir in SafeDirs(clientDir, log))
                    {
                        string enable = Path.GetFileName(enableDir);

                        // A yyyy_MM folder at this level means the client normalized WITHOUT an
                        // enable - there is no enable to be wrong about, so skip it.
                        if (IsYearMonth(enable))
                            continue;

                        foreach (string monthDir in SafeDirs(enableDir, log))
                        {
                            string yearMonth = Path.GetFileName(monthDir);

                            // Placed under the patterns this client had before a FILE_LIST change -
                            // left as it is (2026-12-15, patternChangeForwardOnly).
                            if (catalog.IsBeforePatternChange(system, client, yearMonth))
                                continue;

                            foreach (string file in SafeFiles(monthDir, log))
                            {
                                string name = Path.GetFileName(file);

                                // Taken out of an archive - judged by the archive, not by its own name (2026-12-15).
                                ArchiveMemberRegistry members = ArchiveMemberRegistry.Current;
                                if (members != null && members.MemberCount > 0)
                                {
                                    long len = -1;
                                    try { len = new FileInfo(LongPath.ToLongPathSafe(file)).Length; } catch { }
                                    if (members.IsMember(system, client, name, len))
                                        continue;
                                }

                                filesChecked++;

                                EnableResolution r;

                                try
                                {
                                    // PreviewEnable deliberately does NOT touch PatternRowLockRegistry -
                                    // this is a read-only survey and must not register candidates.
                                    r = catalog.PreviewEnable(segs, system, name);
                                }
                                catch
                                {
                                    undecidable++;
                                    continue;
                                }

                                if (r == null || r.Entry == null || r.NoPatternMatch)
                                {
                                    // The current logic cannot say where this belongs, so it cannot
                                    // say the current placement is wrong either. Leave it alone.
                                    undecidable++;
                                    continue;
                                }

                                string expected = (r.Entry.Enable ?? "").Trim();

                                if (Matches(enable, expected))
                                    continue;

                                // A file that legitimately belongs to SEVERAL enables (identical
                                // patterns - see PatternMatcher.TwinEnables) is correct wherever it
                                // is among them.
                                if (r.AdditionalEnables != null &&
                                    r.AdditionalEnables.Exists(e => Matches(enable, e)))
                                {
                                    continue;
                                }

                                findings.Add(new Finding
                                {
                                    System = system,
                                    Client = client,
                                    CurrentEnable = enable,
                                    ExpectedEnable = expected,
                                    FileName = name,
                                    FullPath = file,
                                    YearMonth = yearMonth
                                });
                            }
                        }
                    }
                }
            }

            log.Log("Files checked      : " + filesChecked);
            log.Log("Undecidable        : " + undecidable + " (no confident pattern - left untouched)");
            log.Log("MISPLACED          : " + findings.Count);

            if (findings.Count == 0)
            {
                log.Log("Nothing to correct.");
                return 0;
            }

            // Configurable since 2026-08-29 so these can sit with the other generated files in a
            // cache folder instead of being pinned to OutputRoot (notes/Dedup_Issue.md).
            string reportPath =
                string.IsNullOrWhiteSpace(cfg.MisplacedFilesPath)
                    ? Path.Combine(cfg.OutputRoot, "misplaced_files.csv")
                    : cfg.MisplacedFilesPath.Trim();

            string reportFolder = Path.GetDirectoryName(reportPath);

            if (!string.IsNullOrWhiteSpace(reportFolder))
                Directory.CreateDirectory(reportFolder);

            WriteReport(findings, reportPath, log);

            // The .sql companion is written beside the .csv, whatever the .csv's folder is.
            string sqlPath =
                Path.Combine(
                    string.IsNullOrWhiteSpace(reportFolder) ? cfg.OutputRoot : reportFolder,
                    Path.GetFileNameWithoutExtension(reportPath) + "_cleanup.sql");

            WriteSql(cfg, findings, sqlPath, log);

            if (!apply)
            {
                log.Log("");
                log.Log("Report only - nothing was deleted. Review the CSV, then re-run with --apply");
                log.Log("to delete these copies, run the generated SQL, and finally re-run the exe");
                log.Log("normally so they are re-placed into the correct enable.");
                return 0;
            }

            int deleted = 0;
            int failed = 0;

            // Hashes must be captured BEFORE the file is deleted - see PruneCopiedHashes for why
            // this is essential rather than tidy-up.
            HashSet<string> deletedHashes =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Finding f in findings)
            {
                string sha = null;

                try { sha = HashUtil.Sha256File(f.FullPath); }
                catch { /* hash is best-effort; the delete below still matters */ }

                try
                {
                    File.Delete(LongPath.ToLongPathSafe(f.FullPath));
                    deleted++;

                    if (!string.IsNullOrEmpty(sha))
                        deletedHashes.Add(sha);

                    log.Log("PLACEMENT VERIFY : deleted '" + f.FullPath
                            + "' (belongs in " + f.ExpectedEnable + ")");
                }
                catch (Exception ex)
                {
                    failed++;
                    log.Log("PLACEMENT VERIFY : could not delete '" + f.FullPath + "' : " + ex.Message);
                }
            }

            PruneCopiedHashes(cfg, deletedHashes, log);

            log.Log("");
            log.Log("Deleted " + deleted + " misplaced file(s), " + failed + " failure(s).");

            if (!deleteRows)
            {
                log.Log("NEXT: run " + sqlPath + " against Snowflake to clear their FILE_BATCH_DETAIL");
                log.Log("rows, then run the exe normally to re-place them into the correct enable.");

                return failed == 0 ? 0 : 1;
            }

            // --delete: finish the job here rather than leaving a SQL file for someone to remember.
            log.Log("");
            log.Log("Clearing their FILE_BATCH_DETAIL rows (placementMode included --delete)...");

            int sqlCode =
                SqlFileRunner.Run(cfg, log, sqlPath);

            log.Log("");
            log.Log("==============================================================");
            log.Log("CORRECTION COMPLETE");
            log.Log("==============================================================");
            log.Log("Files deleted from the wrong enable : " + deleted);
            log.Log("copied-hashes.txt pruned so they are re-copied on the next run.");
            log.Log("NEXT: set placementMode back to blank (or Inventory) and run the exe again -");
            log.Log("      that run re-places these files into the correct enable and re-registers");
            log.Log("      them in Snowflake.");

            return (failed == 0 && sqlCode == 0) ? 0 : 1;
        }

        /// <summary>
        /// Removes the deleted files' hashes from copied-hashes.txt.
        ///
        /// This is NOT housekeeping - without it the correction silently fails. copied-hashes.txt is
        /// the cross-run dedup record: Scanner loads it into _seen and skips any source file whose
        /// SHA-256 is already there. A misplaced file we just deleted still has its hash recorded, so
        /// the very next run would hash the SOURCE file, find the hash present, mark it
        /// SKIPPED_DUPLICATE, and never copy it back - leaving the file deleted from the wrong enable
        /// and absent from the right one. Found 2026-08-24 while reviewing why a corrected run would
        /// not restore 447 files.
        ///
        /// Rewritten atomically (temp + move), same discipline as every other file this tool writes.
        /// </summary>
        private static void PruneCopiedHashes(Config cfg, HashSet<string> hashes, Logger log)
        {
            if (hashes == null || hashes.Count == 0)
                return;

            string path =
                Path.Combine(cfg.OutputRoot, "copied-hashes.txt");

            if (!File.Exists(path))
            {
                log.Log("PLACEMENT VERIFY : copied-hashes.txt not found - nothing to prune.");
                return;
            }

            try
            {
                string[] lines = File.ReadAllLines(path);

                List<string> kept = new List<string>(lines.Length);
                int removed = 0;

                foreach (string line in lines)
                {
                    if (!string.IsNullOrWhiteSpace(line) && hashes.Contains(line.Trim()))
                    {
                        removed++;
                        continue;
                    }

                    kept.Add(line);
                }

                string temp = path + ".pruning_" + Guid.NewGuid().ToString("N");

                File.WriteAllLines(temp, kept.ToArray(), new UTF8Encoding(false));

                File.Delete(path);
                File.Move(temp, path);

                log.Log("PLACEMENT VERIFY : removed " + removed
                        + " hash(es) from copied-hashes.txt so the deleted files are re-copied "
                        + "into the correct enable on the next run.");
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not prune copied-hashes.txt (" + ex.Message + ").");
                log.Log("WARNING : DELETE THIS FILE BY HAND before re-running, or the corrected "
                        + "files will be skipped as duplicates and never restored : " + path);
            }
        }

        private static bool Matches(string a, string b)
        {
            return string.Equals(
                (a ?? "").Trim(),
                Classifier.SafeName((b ?? "").Trim()),
                StringComparison.OrdinalIgnoreCase)
                || string.Equals((a ?? "").Trim(), (b ?? "").Trim(),
                                 StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsYearMonth(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length != 7 || name[4] != '_')
                return false;

            for (int i = 0; i < name.Length; i++)
            {
                if (i == 4) continue;
                if (!char.IsDigit(name[i])) return false;
            }

            return true;
        }

        private static void WriteReport(List<Finding> findings, string path, Logger log)
        {
            try
            {
                StringBuilder sb = new StringBuilder();

                sb.AppendLine("System,Client,CurrentEnable,ExpectedEnable,YearMonth,FileName,FullPath");

                foreach (Finding f in findings)
                {
                    sb.Append(Csv(f.System)).Append(',');
                    sb.Append(Csv(f.Client)).Append(',');
                    sb.Append(Csv(f.CurrentEnable)).Append(',');
                    sb.Append(Csv(f.ExpectedEnable)).Append(',');
                    sb.Append(Csv(f.YearMonth)).Append(',');
                    sb.Append(Csv(f.FileName)).Append(',');
                    sb.Append(Csv(f.FullPath)).AppendLine();
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                log.Log("Report written     : " + path);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write the report : " + ex.Message);
            }
        }

        /// <summary>
        /// DELETE statements for the affected FILE_BATCH_DETAIL rows, emitted as a file for review
        /// rather than executed here - this is a destructive database change and deserves a human
        /// checkpoint. Keyed on FOLDER_ID via the folder path plus the file name, so only the rows
        /// for these exact misplaced files are removed.
        /// </summary>
        private static void WriteSql(Config cfg, List<Finding> findings, string path, Logger log)
        {
            try
            {
                StringBuilder sb = new StringBuilder();

                sb.AppendLine("-- Removes FILE_BATCH_DETAIL rows for files that were placed in the wrong");
                sb.AppendLine("-- enable folder by an earlier build. Review before running.");
                sb.AppendLine("-- After running this, re-run ShareNormalizer.exe normally: the files are");
                sb.AppendLine("-- re-copied into the correct enable and re-registered from scratch.");
                sb.AppendLine();

                // Guard against emitting "..FILE_BATCH_DETAIL" when the connection settings are not
                // configured - a silently malformed DELETE is far worse than an obvious one.
                if (string.IsNullOrWhiteSpace(cfg.SnowflakeDatabase) ||
                    string.IsNullOrWhiteSpace(cfg.SnowflakeSchema))
                {
                    log.Log("WARNING : snowflakeDatabase/snowflakeSchema are not set - the cleanup "
                            + "SQL will use a <DATABASE>.<SCHEMA> placeholder you must replace.");
                }

                string database =
                    string.IsNullOrWhiteSpace(cfg.SnowflakeDatabase) ? "<DATABASE>" : cfg.SnowflakeDatabase;

                string schema =
                    string.IsNullOrWhiteSpace(cfg.SnowflakeSchema) ? "<SCHEMA>" : cfg.SnowflakeSchema;

                string detail =
                    database + "." + schema + "." + cfg.DetailTable;

                foreach (Finding f in findings)
                {
                    string folder =
                        Path.GetDirectoryName(f.FullPath) ?? "";

                    sb.Append("DELETE FROM ").Append(detail);
                    sb.Append(" WHERE ORIGINAL_FILE_NAME = ").Append(Sql(f.FileName));
                    sb.Append(" AND CURRENT_PATH LIKE ").Append(Sql(folder + "%")).AppendLine(";");
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                log.Log("Cleanup SQL written: " + path);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write the cleanup SQL : " + ex.Message);
            }
        }

        private static string Sql(string value)
        {
            return "'" + (value ?? "").Replace("\\", "\\\\").Replace("'", "''") + "'";
        }

        private static string Csv(string value)
        {
            value = value ?? "";

            if (value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0)
                return value;

            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static IEnumerable<string> SafeDirs(string path, Logger log)
        {
            try { return Directory.EnumerateDirectories(path); }
            catch (Exception ex)
            {
                log.Log("WARNING : could not list '" + path + "' : " + ex.Message);
                return new string[0];
            }
        }

        private static IEnumerable<string> SafeFiles(string path, Logger log)
        {
            try { return Directory.EnumerateFiles(path); }
            catch (Exception ex)
            {
                log.Log("WARNING : could not list files in '" + path + "' : " + ex.Message);
                return new string[0];
            }
        }
    }
}
