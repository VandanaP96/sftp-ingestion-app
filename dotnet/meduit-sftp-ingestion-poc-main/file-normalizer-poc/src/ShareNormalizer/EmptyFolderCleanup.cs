using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// One-time cleanup of the empty folders - and the orphaned FILE_BATCH_FOLDER /
    /// FILE_BATCH_HEADER rows behind them - left over from repeatedly re-placing files into their
    /// correct locations. Added 2026-09-03 to the rules in notes/Folder_Cleanup.md.
    ///
    /// Run it on its own with <c>placementMode=Cleanup</c> in normalizer.conf (or
    /// <c>--cleanup-folders</c>). It runs INSTEAD of the scan and workflow, and exits.
    /// <c>placementMode=Cleanup --report</c> reports without changing anything.
    ///
    /// ORGANIZED - an empty year-month folder is only deleted if the SAME client/enable/year-month
    /// under QuarantineRoot is also empty. If quarantine still holds files for it, the empty folder
    /// in organized is deliberately KEPT: it is the signal that work for that period exists but is
    /// sitting in quarantine. Where both are empty, both folders go.
    ///
    /// QUARANTINE - simpler, by explicit instruction: an empty year-month folder goes immediately,
    /// with no look across at organized.
    ///
    /// Both trees then cascade upwards - an enable folder with no year-month folders left is
    /// removed, and a client folder with no enable folders left is removed. The system folder is
    /// never touched, matching ArchiveCleanupService's long-standing rule.
    ///
    /// DATABASE - a year-month row is deleted only when that folder is genuinely gone from BOTH
    /// trees AND nothing in FILE_BATCH_DETAIL still references its FOLDER_ID. Enable rows then go
    /// when no year-month rows remain beneath them, and header rows when no folder rows remain at
    /// all - the same shape as the folder cascade. Every statement carries its own
    /// "nothing-references-me" guard, so this cannot orphan detail rows even if the disk and the
    /// table disagree about something.
    ///
    /// Deleting these rows does not damage future runs: HeaderRepository.GetOrCreate and
    /// FolderRepository.GetOrCreate recreate whatever is needed the next time a real file arrives.
    /// </summary>
    internal static class EmptyFolderCleanup
    {
        private sealed class DeletedFolder
        {
            public string System;
            public string Client;
            public string Enable;
            public string YearMonth;
            public string OrganizedPath;
            public string QuarantinePath;
            public string Tree;
            public string Outcome;
        }

        public static int Run(Config cfg, Logger log, bool reportOnly)
        {
            string organized = NormalizedRootOf(cfg);
            string quarantine = (cfg.QuarantineRoot ?? "").Trim();

            log.Log("");
            log.Log("==============================================================");
            log.Log("EMPTY FOLDER CLEANUP" + (reportOnly ? " (REPORT ONLY)" : ""));
            log.Log("==============================================================");
            log.Log("Organized  : " + organized);
            log.Log("Quarantine : " + (quarantine.Length == 0 ? "(not configured)" : quarantine));

            List<DeletedFolder> actions = new List<DeletedFolder>();

            // Year-month rows to clear from FILE_BATCH_FOLDER: only those whose folder is now gone
            // from BOTH trees.
            List<string> deletedYearMonthPaths = new List<string>();

            int keptForQuarantine = 0;

            // ---------------------------------------------------------------------------------
            // ORGANIZED
            // ---------------------------------------------------------------------------------
            if (Directory.Exists(organized))
            {
                foreach (string systemDir in SafeDirs(organized, log))
                {
                    string system = Path.GetFileName(systemDir);

                    foreach (string clientDir in SafeDirs(systemDir, log))
                    {
                        string client = Path.GetFileName(clientDir);

                        foreach (string enableDir in SafeDirs(clientDir, log))
                        {
                            string enable = Path.GetFileName(enableDir);

                            // <Client>\<yyyy_MM>\ - the legitimate no-enable layout (see
                            // FileDiscoveryHelper). Treat the folder itself as the year-month.
                            if (IsYearMonth(enable))
                            {
                                HandleOrganizedYearMonth(
                                    cfg, log, reportOnly, organized, quarantine,
                                    system, client, "", enableDir,
                                    actions, deletedYearMonthPaths, ref keptForQuarantine);

                                continue;
                            }

                            foreach (string monthDir in SafeDirs(enableDir, log))
                            {
                                HandleOrganizedYearMonth(
                                    cfg, log, reportOnly, organized, quarantine,
                                    system, client, enable, monthDir,
                                    actions, deletedYearMonthPaths, ref keptForQuarantine);
                            }

                            CascadeUp(log, reportOnly, enableDir, "organized", system, client,
                                      enable, actions);
                        }

                        CascadeUp(log, reportOnly, clientDir, "organized", system, client, "",
                                  actions);
                    }
                }
            }

            // ---------------------------------------------------------------------------------
            // QUARANTINE - no cross-check, by explicit instruction.
            // ---------------------------------------------------------------------------------
            if (quarantine.Length > 0 && Directory.Exists(quarantine))
            {
                foreach (string systemDir in SafeDirs(quarantine, log))
                {
                    string system = Path.GetFileName(systemDir);

                    foreach (string clientDir in SafeDirs(systemDir, log))
                    {
                        string client = Path.GetFileName(clientDir);

                        foreach (string enableDir in SafeDirs(clientDir, log))
                        {
                            string enable = Path.GetFileName(enableDir);

                            if (IsYearMonth(enable))
                            {
                                HandleQuarantineYearMonth(
                                    log, reportOnly, organized, quarantine,
                                    system, client, "", enableDir, actions, deletedYearMonthPaths);

                                continue;
                            }

                            foreach (string monthDir in SafeDirs(enableDir, log))
                            {
                                HandleQuarantineYearMonth(
                                    log, reportOnly, organized, quarantine,
                                    system, client, enable, monthDir, actions, deletedYearMonthPaths);
                            }

                            CascadeUp(log, reportOnly, enableDir, "quarantine", system, client,
                                      enable, actions);
                        }

                        CascadeUp(log, reportOnly, clientDir, "quarantine", system, client, "",
                                  actions);
                    }
                }
            }

            // FILE_BATCH_FOLDER rows whose folder is ALREADY gone from disk (2026-10-14,
            // notes/enableless.md). The walks above can only see folders that still exist, so a row
            // whose folder had already been removed - by PlacementReconciler's empty-folder cascade,
            // by archiving, or by hand - was never cleared, which is how ENT & ALLERGY SPECIALISTS -
            // 290104 kept showing many empty folders in the approval app around its one real file.
            foreach (string orphan in FindOrphanYearMonthFolders(cfg, log, organized, quarantine, 0)
                                          .Select(o => o.Value))
            {
                if (!deletedYearMonthPaths.Contains(orphan, StringComparer.OrdinalIgnoreCase))
                    deletedYearMonthPaths.Add(orphan);
            }

            log.Log("");
            log.Log("Folders removed                : "
                    + actions.FindAll(a => a.Outcome == "DELETED").Count);
            log.Log("Kept (quarantine has files)    : " + keptForQuarantine);
            log.Log("Year-month rows to clear in DB : " + deletedYearMonthPaths.Count);

            string reportFolder = ReportFolder(cfg);

            WriteReport(actions, Path.Combine(reportFolder, "folder_cleanup.csv"), log);

            string sqlPath =
                Path.Combine(reportFolder, "folder_cleanup.sql");

            WriteSql(cfg, deletedYearMonthPaths, sqlPath, log);

            if (reportOnly)
            {
                log.Log("");
                log.Log("REPORT ONLY - nothing was deleted, on disk or in Snowflake. Review the CSV "
                        + "and the SQL, then run with placementMode=Cleanup to apply.");

                return 0;
            }

            if (!cfg.SnowflakeEnabled)
            {
                log.Log("");
                log.Log("snowflakeEnabled=false - the table rows were NOT cleared. Run " + sqlPath
                        + " by hand.");

                return 0;
            }

            log.Log("");
            log.Log("Clearing the orphaned FILE_BATCH_FOLDER / FILE_BATCH_HEADER rows...");

            int sqlCode = SqlFileRunner.Run(cfg, log, sqlPath);

            log.Log("");
            log.Log("==============================================================");
            log.Log("EMPTY FOLDER CLEANUP COMPLETE");
            log.Log("==============================================================");

            return sqlCode;
        }

        /// <summary>
        /// The automatic, every-run form of the database half of this cleanup - added 2026-10-14
        /// (notes/enableless.md) for ENT &amp; ALLERGY SPECIALISTS - 290104, which has one real file
        /// on disk but showed many empty folders in the approval app.
        ///
        /// Why it has to run every time and not only in placementMode=Cleanup: PlacementReconciler
        /// removes misplaced files (and their detail rows) at the start of every run and deletes the
        /// folders that leaves empty, but nothing removed their FILE_BATCH_FOLDER rows, so the app
        /// kept listing them. This closes that gap from the database side.
        ///
        /// A YEAR_MONTH row is deleted only when ALL of these hold:
        ///   - no FILE_BATCH_DETAIL row references it (any status - an archived file's row is an
        ///     audit trail and keeps its folder row);
        ///   - its folder holds no file in the normalized tree AND none in the quarantine tree
        ///     (an empty organized folder whose files are in quarantine is kept, per
        ///     notes/Folder_Cleanup.md);
        ///   - it was last scanned more than 24 hours ago, so a row an Inventory pass has only just
        ///     created - in this process, the other process, or on the other server - is never
        ///     pulled out before its files are registered.
        /// ENABLE rows then go when no YEAR_MONTH row and no detail row remains under them, with the
        /// same 24-hour guard. HEADER rows are deliberately left to placementMode=Cleanup: a client
        /// row is created moments before its folders, and there is no per-row timestamp this code
        /// can rely on to tell "about to get folders" from "abandoned".
        /// </summary>
        public static int CleanupOrphanFolderRowsOnRun(Config cfg, Logger log)
        {
            if (!cfg.SnowflakeEnabled)
                return 0;

            string organized = NormalizedRootOf(cfg);
            string quarantine = (cfg.QuarantineRoot ?? "").Trim();

            List<KeyValuePair<string, string>> orphans =
                FindOrphanYearMonthFolders(cfg, log, organized, quarantine, 24);

            log.Log("");
            log.Log("ORPHAN FOLDER ROWS : " + orphans.Count + " FILE_BATCH_FOLDER year_month row(s) "
                    + "with no file on disk and no detail row (older than 24h).");

            string db = cfg.SnowflakeDatabase;
            string schema = cfg.SnowflakeSchema;

            if (string.IsNullOrWhiteSpace(db) || string.IsNullOrWhiteSpace(schema))
            {
                log.Log("ORPHAN FOLDER ROWS : snowflakeDatabase/snowflakeSchema are not set - skipped.");
                return 0;
            }

            string folderTable = db + "." + schema + "." + cfg.FolderTable;
            string detailTable = db + "." + schema + "." + cfg.DetailTable;

            StringBuilder sql = new StringBuilder();

            sql.AppendLine("-- Automatic cleanup of FILE_BATCH_FOLDER rows that point at nothing.");
            sql.AppendLine("-- Generated by ShareNormalizer on every run - see EmptyFolderCleanup.CleanupOrphanFolderRowsOnRun.");
            sql.AppendLine();

            List<string> ids =
                orphans.Select(o => o.Key).Distinct().ToList();

            for (int i = 0; i < ids.Count; i += 500)
            {
                List<string> chunk = ids.Skip(i).Take(500).ToList();

                sql.Append("DELETE FROM ").Append(folderTable);
                sql.Append(" WHERE FOLDER_LEVEL = 'YEAR_MONTH'");
                sql.Append(" AND FOLDER_ID IN (").Append(string.Join(",", chunk)).Append(")");
                sql.Append(" AND FOLDER_ID NOT IN (SELECT FOLDER_ID FROM ").Append(detailTable);
                sql.Append(" WHERE FOLDER_ID IS NOT NULL)");
                sql.AppendLine(";");
            }

            sql.Append("DELETE FROM ").Append(folderTable);
            sql.Append(" WHERE FOLDER_LEVEL = 'ENABLE'");
            sql.Append(" AND COALESCE(SCANNED_DATE, '1900-01-01'::TIMESTAMP_NTZ) < DATEADD(hour, -24, CURRENT_TIMESTAMP())");
            sql.Append(" AND FOLDER_ID NOT IN (SELECT PARENT_FOLDER_ID FROM ").Append(folderTable);
            sql.Append(" WHERE PARENT_FOLDER_ID IS NOT NULL)");
            sql.Append(" AND FOLDER_ID NOT IN (SELECT FOLDER_ID FROM ").Append(detailTable);
            sql.Append(" WHERE FOLDER_ID IS NOT NULL)");
            sql.AppendLine(";");

            string sqlPath =
                Path.Combine(ReportFolder(cfg), "orphan_folder_rows_cleanup.sql");

            try
            {
                File.WriteAllText(sqlPath, sql.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                log.Log("ORPHAN FOLDER ROWS : could not write " + sqlPath + " : " + ex.Message);
                return 0;
            }

            int code = SqlFileRunner.Run(cfg, log, sqlPath);

            // FolderRepository/HeaderRepository memoize ids for the life of the process - a loop-mode
            // process must not keep handing out an id this pass just deleted.
            Meduit.ShareNormalizer.Snowflake.Repository.FolderRepository.ClearCache();
            Meduit.ShareNormalizer.Snowflake.Repository.HeaderRepository.ClearCache();

            return code;
        }

        /// <summary>
        /// (FOLDER_ID, FOLDER_PATH) of every YEAR_MONTH folder row no detail row references and whose
        /// folder holds no file in either tree. <paramref name="minAgeHours"/> &gt; 0 additionally
        /// requires the row to be at least that old (see CleanupOrphanFolderRowsOnRun). A folder the
        /// disk check cannot read is treated as holding files - never delete what cannot be inspected.
        /// </summary>
        private static List<KeyValuePair<string, string>> FindOrphanYearMonthFolders(
            Config cfg,
            Logger log,
            string organizedRoot,
            string quarantineRoot,
            int minAgeHours)
        {
            List<KeyValuePair<string, string>> result =
                new List<KeyValuePair<string, string>>();

            if (!cfg.SnowflakeEnabled ||
                string.IsNullOrWhiteSpace(cfg.SnowflakeDatabase) ||
                string.IsNullOrWhiteSpace(cfg.SnowflakeSchema))
            {
                return result;
            }

            string folderTable = cfg.SnowflakeDatabase + "." + cfg.SnowflakeSchema + "." + cfg.FolderTable;
            string detailTable = cfg.SnowflakeDatabase + "." + cfg.SnowflakeSchema + "." + cfg.DetailTable;

            string query =
                "SELECT FOLDER_ID, FOLDER_PATH FROM " + folderTable
                + " WHERE FOLDER_LEVEL = 'YEAR_MONTH'"
                + " AND FOLDER_ID NOT IN (SELECT FOLDER_ID FROM " + detailTable + " WHERE FOLDER_ID IS NOT NULL)"
                + (minAgeHours > 0
                    ? " AND COALESCE(SCANNED_DATE, '1900-01-01'::TIMESTAMP_NTZ) < DATEADD(hour, -"
                      + minAgeHours.ToString(CultureInfo.InvariantCulture) + ", CURRENT_TIMESTAMP())"
                    : "");

            List<string[]> rows = SqlFileRunner.QueryRows(cfg, log, query);

            if (rows == null)
            {
                log.Log("ORPHAN FOLDER ROWS : could not read FILE_BATCH_FOLDER - nothing cleared.");
                return result;
            }

            string organizedPrefix =
                organizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            int keptHasFiles = 0;

            foreach (string[] row in rows)
            {
                if (row == null || row.Length < 2)
                    continue;

                string id = (row[0] ?? "").Trim();
                string path = (row[1] ?? "").Trim();

                long parsed;

                if (!long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ||
                    path.Length == 0)
                {
                    continue;
                }

                // Only rows describing THIS normalized tree - a path from another root (another
                // server's layout, an old configuration) cannot be judged from here, so it is kept.
                if (!path.StartsWith(organizedPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (Directory.Exists(LongPath.ToLongPathSafe(path)) && HasAnyFile(path))
                {
                    keptHasFiles++;
                    continue;
                }

                string quarantineCounterpart =
                    quarantineRoot.Length == 0 ? null : MapAcrossRoots(path, organizedRoot, quarantineRoot);

                if (quarantineCounterpart != null &&
                    Directory.Exists(LongPath.ToLongPathSafe(quarantineCounterpart)) &&
                    HasAnyFile(quarantineCounterpart))
                {
                    keptHasFiles++;
                    continue;
                }

                result.Add(new KeyValuePair<string, string>(
                    parsed.ToString(CultureInfo.InvariantCulture), path));
            }

            if (keptHasFiles > 0)
            {
                log.Log("ORPHAN FOLDER ROWS : " + keptHasFiles + " unreferenced row(s) kept because "
                        + "their folder still holds files (Inventory registers them).");
            }

            return result;
        }

        /// <summary>
        /// An empty year-month folder in ORGANIZED. Kept when quarantine still has files for the
        /// same client/enable/year-month - that empty folder is the indicator - and otherwise
        /// removed from both trees.
        /// </summary>
        private static void HandleOrganizedYearMonth(
            Config cfg,
            Logger log,
            bool reportOnly,
            string organizedRoot,
            string quarantineRoot,
            string system,
            string client,
            string enable,
            string monthDir,
            List<DeletedFolder> actions,
            List<string> deletedYearMonthPaths,
            ref int keptForQuarantine)
        {
            if (HasAnyFile(monthDir))
                return;

            string quarantineCounterpart =
                quarantineRoot.Length == 0
                    ? null
                    : MapAcrossRoots(monthDir, organizedRoot, quarantineRoot);

            bool quarantineHasFiles =
                quarantineCounterpart != null &&
                Directory.Exists(quarantineCounterpart) &&
                HasAnyFile(quarantineCounterpart);

            if (quarantineHasFiles)
            {
                keptForQuarantine++;

                actions.Add(new DeletedFolder
                {
                    System = system,
                    Client = client,
                    Enable = enable,
                    YearMonth = Path.GetFileName(monthDir),
                    OrganizedPath = monthDir,
                    QuarantinePath = quarantineCounterpart,
                    Tree = "organized",
                    Outcome = "KEPT_QUARANTINE_HAS_FILES"
                });

                log.Log("CLEANUP : keeping empty '" + monthDir
                        + "' - quarantine still holds files for the same folder.");

                return;
            }

            // Empty in both trees: remove the folder from each, and the year-month row becomes
            // eligible for deletion.
            bool removedOrganized = DeleteFolder(log, reportOnly, monthDir);

            bool removedQuarantine = false;

            if (quarantineCounterpart != null && Directory.Exists(quarantineCounterpart))
                removedQuarantine = DeleteFolder(log, reportOnly, quarantineCounterpart);

            actions.Add(new DeletedFolder
            {
                System = system,
                Client = client,
                Enable = enable,
                YearMonth = Path.GetFileName(monthDir),
                OrganizedPath = monthDir,
                QuarantinePath = removedQuarantine ? quarantineCounterpart : "",
                Tree = "organized+quarantine",
                Outcome = removedOrganized ? "DELETED" : "DELETE_FAILED"
            });

            if (removedOrganized || reportOnly)
                deletedYearMonthPaths.Add(monthDir);
        }

        private static void HandleQuarantineYearMonth(
            Logger log,
            bool reportOnly,
            string organizedRoot,
            string quarantineRoot,
            string system,
            string client,
            string enable,
            string monthDir,
            List<DeletedFolder> actions,
            List<string> deletedYearMonthPaths)
        {
            if (HasAnyFile(monthDir))
                return;

            bool removed = DeleteFolder(log, reportOnly, monthDir);

            // The organized walk records DB-eligible year-months, but it can only see folders that
            // still exist in organized. A folder can legitimately exist ONLY in quarantine - every
            // file was quarantined and the empty organized folder was already removed (by an
            // earlier cleanup, or by hand). Now that the quarantine side is empty too, that
            // year-month has no files in EITHER tree, which is exactly the condition for clearing
            // its row - so it is picked up here as well, keyed on the organized path the row
            // actually stores (FileDiscoveryHelper records FOLDER_PATH from the organized tree).
            string organizedCounterpart =
                MapAcrossRoots(monthDir, quarantineRoot, organizedRoot);

            if (organizedCounterpart != null &&
                (!Directory.Exists(organizedCounterpart) || !HasAnyFile(organizedCounterpart)) &&
                !deletedYearMonthPaths.Contains(organizedCounterpart))
            {
                deletedYearMonthPaths.Add(organizedCounterpart);
            }

            actions.Add(new DeletedFolder
            {
                System = system,
                Client = client,
                Enable = enable,
                YearMonth = Path.GetFileName(monthDir),
                OrganizedPath = "",
                QuarantinePath = monthDir,
                Tree = "quarantine",
                Outcome = removed ? "DELETED" : "DELETE_FAILED"
            });
        }

        /// <summary>
        /// Removes an enable or client folder that has no subfolders left. Files directly inside it
        /// (there should not be any at these levels) stop the deletion - never delete something
        /// holding data.
        /// </summary>
        private static void CascadeUp(
            Logger log,
            bool reportOnly,
            string folder,
            string tree,
            string system,
            string client,
            string enable,
            List<DeletedFolder> actions)
        {
            if (!Directory.Exists(folder))
                return;

            try
            {
                if (Directory.EnumerateFileSystemEntries(folder).GetEnumerator().MoveNext())
                    return;   // still has something in it
            }
            catch
            {
                return;
            }

            bool removed = DeleteFolder(log, reportOnly, folder);

            actions.Add(new DeletedFolder
            {
                System = system,
                Client = client,
                Enable = enable,
                YearMonth = "",
                OrganizedPath = tree == "organized" ? folder : "",
                QuarantinePath = tree == "quarantine" ? folder : "",
                Tree = tree,
                Outcome = removed ? "DELETED" : "DELETE_FAILED"
            });
        }

        private static bool DeleteFolder(Logger log, bool reportOnly, string folder)
        {
            if (reportOnly)
            {
                log.Log("CLEANUP : would delete '" + folder + "'");
                return true;
            }

            try
            {
                // Recursive, but only ever called for a folder already confirmed to hold no files -
                // so this only removes empty subfolder scaffolding, never data.
                Directory.Delete(LongPath.ToLongPathSafe(folder), true);

                log.Log("CLEANUP : deleted '" + folder + "'");

                return true;
            }
            catch (Exception ex)
            {
                log.Log("CLEANUP : could not delete '" + folder + "' : " + ex.Message);
                return false;
            }
        }

        /// <summary>Any file anywhere beneath this folder.</summary>
        private static bool HasAnyFile(string folder)
        {
            try
            {
                return Directory
                    .EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .GetEnumerator()
                    .MoveNext();
            }
            catch
            {
                // Unreadable counts as "has files" - refusing to delete something we cannot inspect
                // is the only safe default.
                return true;
            }
        }

        private static void WriteSql(Config cfg, List<string> yearMonthPaths, string path, Logger log)
        {
            try
            {
                StringBuilder sql = new StringBuilder();

                sql.AppendLine("-- One-time cleanup of FILE_BATCH_FOLDER / FILE_BATCH_HEADER rows whose");
                sql.AppendLine("-- folders no longer exist in either the normalized or the quarantine tree.");
                sql.AppendLine("-- Every statement is guarded so a row still referenced by FILE_BATCH_DETAIL");
                sql.AppendLine("-- (or by a surviving child folder) is never removed.");
                sql.AppendLine("-- Deleting these is safe for future runs: Header/FolderRepository.GetOrCreate");
                sql.AppendLine("-- recreates whatever is needed the next time a real file arrives.");
                sql.AppendLine();

                if (string.IsNullOrWhiteSpace(cfg.SnowflakeDatabase) ||
                    string.IsNullOrWhiteSpace(cfg.SnowflakeSchema))
                {
                    log.Log("WARNING : snowflakeDatabase/snowflakeSchema are not set - the cleanup SQL "
                            + "will use a <DATABASE>.<SCHEMA> placeholder you must replace.");
                }

                string db =
                    string.IsNullOrWhiteSpace(cfg.SnowflakeDatabase) ? "<DATABASE>" : cfg.SnowflakeDatabase;

                string schema =
                    string.IsNullOrWhiteSpace(cfg.SnowflakeSchema) ? "<SCHEMA>" : cfg.SnowflakeSchema;

                string folderTable = db + "." + schema + "." + cfg.FolderTable;
                string detailTable = db + "." + schema + "." + cfg.DetailTable;
                string headerTable = db + "." + schema + "." + cfg.HeaderTable;

                sql.AppendLine("-- STEP 1 : the year-month folders removed from disk.");

                foreach (string p in yearMonthPaths)
                {
                    sql.Append("DELETE FROM ").Append(folderTable);
                    sql.Append(" WHERE FOLDER_LEVEL = 'YEAR_MONTH'");
                    sql.Append(" AND FOLDER_PATH = ").Append(Sql(p));
                    sql.Append(" AND FOLDER_ID NOT IN (SELECT FOLDER_ID FROM ").Append(detailTable);
                    sql.Append(" WHERE FOLDER_ID IS NOT NULL)");
                    sql.AppendLine(";");
                }

                sql.AppendLine();
                sql.AppendLine("-- STEP 2 : enable folders with no year-month rows left beneath them and");
                sql.AppendLine("--          no detail rows of their own.");

                sql.Append("DELETE FROM ").Append(folderTable);
                sql.Append(" WHERE FOLDER_LEVEL = 'ENABLE'");
                sql.Append(" AND FOLDER_ID NOT IN (SELECT PARENT_FOLDER_ID FROM ").Append(folderTable);
                sql.Append(" WHERE PARENT_FOLDER_ID IS NOT NULL)");
                sql.Append(" AND FOLDER_ID NOT IN (SELECT FOLDER_ID FROM ").Append(detailTable);
                sql.Append(" WHERE FOLDER_ID IS NOT NULL)");
                sql.AppendLine(";");

                sql.AppendLine();
                sql.AppendLine("-- STEP 3 : client headers with no folder rows left at all.");

                sql.Append("DELETE FROM ").Append(headerTable);
                sql.Append(" WHERE HEADER_ID NOT IN (SELECT HEADER_ID FROM ").Append(folderTable);
                sql.Append(" WHERE HEADER_ID IS NOT NULL)");
                sql.AppendLine(";");

                File.WriteAllText(path, sql.ToString(), new UTF8Encoding(false));

                log.Log("CLEANUP : SQL written to " + path);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write the cleanup SQL : " + ex.Message);
            }
        }

        private static void WriteReport(List<DeletedFolder> actions, string path, Logger log)
        {
            try
            {
                StringBuilder sb = new StringBuilder();

                sb.AppendLine("Tree,System,Client,Enable,YearMonth,Outcome,OrganizedPath,QuarantinePath");

                foreach (DeletedFolder a in actions)
                {
                    sb.Append(Csv(a.Tree)).Append(',');
                    sb.Append(Csv(a.System)).Append(',');
                    sb.Append(Csv(a.Client)).Append(',');
                    sb.Append(Csv(a.Enable)).Append(',');
                    sb.Append(Csv(a.YearMonth)).Append(',');
                    sb.Append(Csv(a.Outcome)).Append(',');
                    sb.Append(Csv(a.OrganizedPath)).Append(',');
                    sb.Append(Csv(a.QuarantinePath)).AppendLine();
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));

                log.Log("CLEANUP : report written to " + path);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write the cleanup report : " + ex.Message);
            }
        }

        private static string NormalizedRootOf(Config cfg)
        {
            return string.IsNullOrWhiteSpace(cfg.NormalizedRoot)
                ? Path.Combine(cfg.OutputRoot, "organized")
                : cfg.NormalizedRoot;
        }

        private static string MapAcrossRoots(string fullPath, string fromRoot, string toRoot)
        {
            if (string.IsNullOrWhiteSpace(fromRoot) || string.IsNullOrWhiteSpace(toRoot))
                return null;

            string prefix =
                fromRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            return Path.Combine(
                toRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                fullPath.Substring(prefix.Length));
        }

        private static string ReportFolder(Config cfg)
        {
            string folder =
                string.IsNullOrWhiteSpace(cfg.MisplacedFilesPath)
                    ? cfg.OutputRoot
                    : (Path.GetDirectoryName(cfg.MisplacedFilesPath.Trim()) ?? cfg.OutputRoot);

            try { Directory.CreateDirectory(folder); }
            catch { }

            return folder;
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
            try { return new List<string>(Directory.EnumerateDirectories(path)); }
            catch (Exception ex)
            {
                log.Log("WARNING : could not list '" + path + "' : " + ex.Message);
                return new string[0];
            }
        }
    }
}
