using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Helpers;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Re-decides, at the START of a run, whether every file already sitting in the normalized and
    /// quarantine trees still belongs where it is - and removes the ones that do not, from disk AND
    /// from FILE_BATCH_DETAIL, so the same run then re-places them correctly.
    ///
    /// WHY THIS EXISTS (2026-09-02, notes/Quarantine_Issues.md)
    /// -------------------------------------------------------
    /// This is the answer to a question asked directly and fairly: "please explain why are you
    /// bypassing this rule again and again even though i have clearly mentioned many times."
    ///
    /// The rule was NOT being bypassed. Normalization was append-only. A file placed by an older,
    /// buggier build stayed on disk forever, and its FILE_BATCH_DETAIL row stayed in Snowflake
    /// forever, because:
    ///
    ///   - Scanner only ever ADDS. It has never had a concept of "this file should not be here any
    ///     more"; it computes a destination and copies, and a file it would no longer copy today is
    ///     simply never revisited.
    ///   - Inventory then sees that leftover file, finds its hash already registered
    ///     (DetailRepository.ExistsBatch, no status filter), and skips it WITHOUT re-validating -
    ///     logged as "Duplicate skipped ... NOT re-validated".
    ///   - So every historical mistake stays visible in the output folder, and each new fix looks
    ///     like it did not work.
    ///
    /// Proven, not assumed, against the reported run's own log (logs/Dups_Run3): the current build
    /// ALREADY skips HOOPESTON EMERGENCY's .csv correctly -
    ///   "[PATTERN] SKIPPED - no pattern row for this client accepts the '.csv' extension.
    ///    File='RETURN MAIL 012626.csv', Client='HOOPESTON EMERGENCY'"
    /// - and a few lines later skips the very same file's leftover copy as a duplicate. The decision
    /// was right; the cleanup was missing. Same for Banner Air's .xlsx.
    ///
    /// WHY IT RUNS BEFORE THE SCAN, NOT DURING IT
    /// ------------------------------------------
    /// PlacementVerifier's remarks list the real risks of deleting during a normal run: it could
    /// race the interleaved per-source Inventory pass that may be registering the very file being
    /// deleted. Running once, up front, before Scanner starts, removes that race entirely - nothing
    /// else is touching either tree at that moment - while still giving the user what they asked
    /// for: one rerun that cleans up and re-places, with no separate mode to remember.
    ///
    /// WHAT IT WILL NOT TOUCH
    /// ----------------------
    ///   - A file whose enable the current logic cannot confidently determine. The tool never
    ///     deletes on a guess (same rule as PlacementVerifier).
    ///   - A file legitimately present in several enables (PatternMatcher.TwinEnables).
    ///   - Anything already uploaded/archived. Those have physically MOVED out of these two trees
    ///     (StageUploadService -> ArchiveRoot, RejectedFileArchiveService -> ArchiveRejectRoot), so
    ///     they are not walked at all; and the generated SQL additionally guards on FILE_STATUS so
    ///     an audit trail for something that really shipped can never be deleted.
    /// </summary>
    internal static class PlacementReconciler
    {
        private enum Reason
        {
            WrongEnable,
            ExtensionNotAcceptedByRow,
            LostExtensionCompetition,
            QuarantinedButNowValid,
            InOrganizedButNowInvalid,

            /// <summary>
            /// Its name matches NONE of its client's pattern rows - added 2026-09-10
            /// (notes/Cleansing_Issue.md) at explicit request: "Please delete this kind of
            /// irrelevant file pattern placed for the enable."
            ///
            /// Previously treated as UNDECIDABLE and left alone forever, which is why a file like
            /// "BANNER_NG_BD_RECON_20260203.txt" could sit in AnMed's AMPBNB enable through every
            /// rerun. It is not undecidable: the client HAS pattern rows, this file scores zero
            /// against all of them, and the live scan already refuses to place such a file
            /// (SKIPPED_NO_ENABLE_PATTERN). Leaving it was the inconsistency.
            /// </summary>
            NoPatternMatch,

            /// <summary>
            /// excludeFilePatterns (.msg / .zip / .gz / *.ack.txt) - a file format that is never
            /// data, so no pattern match makes it wanted. See Classifier.IsExcludedByFilePattern.
            /// </summary>
            ExcludedByConfig,

            /// <summary>
            /// It sits in a year_month folder BELOW minYear while the same enable also has real
            /// in-window data - so it is a leftover from the minYear fallback (which exists only
            /// for enables that have nothing at all), not a deliberate placement. Reported
            /// 2026-09-10: "if the minYear folder has been detected and even the matching file
            /// pattern has also been fixed then why did you tried to processed of lesser year
            /// folder than minYear value".
            /// </summary>
            StaleBelowMinYear,

            /// <summary>
            /// It only matched its pattern row BELOW fileEnableMatchThresholdPercent, and another
            /// file of the same client, on the same row and extension, fits it better - so the row
            /// lock would have refused it had the scan reached the better file first. Added
            /// 2026-10-14 (notes/enableless.md) because the scan cannot guarantee that order: it walks
            /// folders in parallel, so whether such a file was kept depended on thread timing and
            /// differed between runs and between the two servers. Deciding it here, over every file
            /// the client has on disk, gives the same answer whatever order the scan ran in.
            /// </summary>
            LostToBetterRowMatch,

            /// <summary>
            /// The file's SOURCE now resolves, confidently, to a DIFFERENT client than the folder it
            /// sits in - it is MOVED there. Added 2026-10-14 (notes/enableless.md): every other
            /// verdict judges a file only against the client folder it is already in, so a file an
            /// older build filed under the wrong client (ESI200's files under the 93%-similar ESI101
            /// client) looked correct forever on that server, while a server without that history
            /// placed it under the right client. The source path comes from inventory.csv; a file
            /// whose source cannot be traced, or that does not resolve CONFIDENTLY, is left alone.
            /// </summary>
            WrongClient,

            /// <summary>
            /// A file in a minYear-or-later folder that only matches its enable by CONDITION (the
            /// filename keyword guess, the single-enable placement, a best score below the threshold)
            /// or matches nothing, in an enable that holds - or has on record in
            /// weak-enable-fallback.txt - an ACCURATE file from before minYear, and no accurate
            /// in-window file. Added 2026-11-19 (Config.MinYearFallbackForWeakEnables): AHPortland's
            /// "AH PORT 050226 WD.TXT" (33% against ahpl_cmre_withdrawal_yyyymmdd.txt) and MBMS's SDI
            /// files (against IHS-MMYY-COLLECT.txt). Applies in quarantine too, where it removes only
            /// rows nobody has acted on (still AUTO_REJECTED / RENAME_REQUIRED, never renamed or staged).
            /// </summary>
            WeakMatchSuperseded
        }

        /// <summary>
        /// One file already sitting in a tree, with the context needed to judge it against its
        /// SIBLINGS ACROSS THE WHOLE CLIENT rather than only within its own year_month folder.
        ///
        /// The per-folder scope was the reason the "one extension per pattern row" rule kept
        /// looking ignored (2026-09-10, notes/Cleansing_Issue.md): 004088_CHS ANESTHESIA's correct
        /// ".xlsx" is in 2026_01 and the stray ".TXT" in 2026_05, so neither was ever a sibling of
        /// the other and nothing eliminated the .TXT. The user's rule is explicitly client-wide -
        /// "if the file pattern is only matching with the .txt file but the mentioned extension
        /// here which is .xlsx is not having exact match EVEN AFTER LOOKING INTO ALL THE FILES AND
        /// FOLDERS then at that time alone you can prioritize to pick the other extension file".
        /// </summary>
        private sealed class PlacedFile
        {
            public string Path;
            public string Enable;          // "" in the no-enable layout
            public string YearMonth;
            public bool NoEnableLayout;
            public EnableResolution Resolution;

            /// <summary>The source file this copy came from (inventory.csv), or null - see Reason.WrongClient.</summary>
            public string SourcePath;

            /// <summary>
            /// It matches excludeFilePatterns, so it is on its way out and must not count as a
            /// competitor for anything. Without this the Von Maur ".msg" - itself queued for
            /// removal - still beat that row's genuine ".txt" and took it down with it, which is
            /// the same collateral damage the live run produced (2026-09-10,
            /// notes/Cleansing_Issue.md). A file being deleted cannot own a pattern row.
            /// </summary>
            public bool Excluded;

            /// <summary>
            /// A condition-only in-window file of an enable that has an accurate older file - see
            /// Reason.WeakMatchSuperseded. On its way out, so it cannot win a sibling contest either.
            /// </summary>
            public bool Superseded;

            /// <summary>Why it is superseded - the closing part of the finding's Detail.</summary>
            public string SupersededBy;
        }

        private sealed class Finding
        {
            public string System;
            public string Client;
            public string Enable;
            public string YearMonth;
            public string FileName;
            public string FullPath;
            public string Detail;
            public Reason Why;
            public bool FromQuarantine;

            /// <summary>
            /// Where this file must end up. Null = it should not exist anywhere, so it is deleted.
            ///
            /// A file that belongs SOMEWHERE is MOVED there rather than deleted-and-left-for-Scanner
            /// to re-copy. That distinction is load-bearing, not tidiness: ScanFolderCache keys each
            /// SOURCE folder by its file count, so on any run where the cache fingerprint has not
            /// changed, Scanner skips an unchanged source folder wholesale - it would never re-copy
            /// the file, and pruning copied-hashes.txt does not help because the folder is
            /// short-circuited before per-file dedup is ever consulted. Deleting and hoping would
            /// therefore lose the file outright on a later run. Moving it keeps it inside the
            /// normalized tree, where Inventory's own discovery walk picks it up in this same pass,
            /// with no dependence on Scanner or on the source file still existing.
            /// </summary>
            public string MoveTo;

            /// <summary>
            /// Clear this file's FILE_BATCH_DETAIL row but leave the FILE alone. Used where the
            /// correct physical action belongs to another component - see the
            /// InOrganizedButNowInvalid case, where Inventory's own auto-quarantine path must do
            /// the move so the row it writes and the file's location cannot disagree.
            /// </summary>
            public bool RowOnly;
        }

        /// <summary>
        /// Runs one reconciliation pass. Returns the number of files removed.
        /// </summary>
        /// <param name="onFilesRemoved">
        /// Called with every file this pass DELETED (not moved), so the caller can have their
        /// source files re-evaluated by this run's scan - see
        /// Scanner.ForgetSourcesOfNormalizedFiles (2026-10-14). May be null.
        /// </param>
        public static int Run(
            Config cfg,
            Logger log,
            FileListCatalog catalog,
            FileValidator validator,
            Action<IList<string>> onFilesRemoved = null,
            ICollection<string> onlyClients = null,
            bool pruneCopiedHashes = true)
        {
            if (catalog == null)
            {
                log.Log("RECONCILE : FILE_LIST.xlsx was not loaded - skipping (cannot re-decide "
                        + "placement without it).");
                return 0;
            }

            string organized =
                string.IsNullOrWhiteSpace(cfg.NormalizedRoot)
                    ? Path.Combine(cfg.OutputRoot, "organized")
                    : cfg.NormalizedRoot;

            log.Log("");
            log.Log("==============================================================");
            log.Log("RECONCILE PLACEMENT (removes files an earlier build placed wrongly)");
            log.Log("==============================================================");

            ConcurrentBag<Finding> findings =
                new ConcurrentBag<Finding>();

            int checked_ = 0;
            int undecidable = 0;

            System.Threading.Interlocked.Exchange(ref s_beforePatternChange, 0);
            System.Threading.Interlocked.Exchange(ref s_archiveMembersSkipped, 0);

            // Needed for the excludeFilePatterns verdict, and built here rather than passed in so
            // it reads the same config the scan is about to use.
            Classifier classifier =
                new Classifier(cfg, catalog);

            // normalized path -> source path, for the WrongClient verdict (2026-10-14).
            Dictionary<string, string> sources =
                LoadSourceMap(cfg, log, organized);

            // Condition-only matches (2026-11-19, Config.MinYearFallbackForWeakEnables) - null when off.
            WeakContext weak = WeakContext.Create(cfg, catalog);

            // A filtered pass (the end-of-run one Program starts for the clients whose weak enables
            // were just fixed) must not throw away what the full pass collected.
            HashSet<string> clientFilter = null;

            if (onlyClients != null)
            {
                clientFilter = new HashSet<string>(onlyClients, StringComparer.OrdinalIgnoreCase);

                log.Log("RECONCILE : limited to " + clientFilter.Count + " client(s) : "
                        + string.Join(", ", clientFilter));
            }
            else
            {
                WeakEnableCandidates.Clear();
            }

            ScanTree(cfg, log, classifier, catalog, validator, organized, false, findings,
                     ref checked_, ref undecidable, sources, weak, clientFilter);

            if (!string.IsNullOrWhiteSpace(cfg.QuarantineRoot))
            {
                ScanTree(cfg, log, classifier, catalog, validator, cfg.QuarantineRoot, true, findings,
                         ref checked_, ref undecidable, sources, weak, clientFilter);
            }

            List<Finding> all =
                findings.OrderBy(f => f.System, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(f => f.Client, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
                        .ToList();

            // Explicit instruction (2026-09-10, notes/Cleansing_Issue.md): only remove a file and
            // its row while that row is still FILE_STATUS='NEW' - i.e. nobody has approved,
            // renamed, uploaded or rejected it - "so that our file deletion and record deletion
            // from the table wont cause any road blocks for them". Applies to the REMOVAL verdicts
            // only; a move back out of quarantine, or clearing a stale row so Inventory can
            // re-quarantine, deliberately act on rows that are NOT 'NEW' by definition.
            int actedOn = 0;

            all = FilterOutActedOnRows(cfg, log, all, out actedOn);

            log.Log("Files checked      : " + checked_);
            log.Log("Undecidable        : " + undecidable + " (no confident verdict - left untouched)");

            if (s_archiveMembersSkipped > 0)
            {
                log.Log("Archive members    : " + s_archiveMembersSkipped
                        + " (taken out of an archive - left untouched, see archive-members.txt)");
            }

            if (s_beforePatternChange > 0)
            {
                log.Log("Earlier months     : " + s_beforePatternChange
                        + " (client's FILE_LIST patterns changed later - left untouched, "
                        + "patternChangeForwardOnly)");
            }

            if (actedOn > 0)
            {
                log.Log("Left alone (in use): " + actedOn
                        + " (their FILE_BATCH_DETAIL row is past FILE_STATUS='NEW' - someone is "
                        + "already working on them)");
            }

            log.Log("TO REMOVE          : " + all.Count);

            foreach (Reason r in Enum.GetValues(typeof(Reason)))
            {
                int n = all.Count(f => f.Why == r);

                if (n > 0)
                    log.Log("  " + Describe(r) + " : " + n);
            }

            if (all.Count == 0)
            {
                log.Log("Nothing to correct - every placed file still matches the current logic.");
                return 0;
            }

            string reportFolder = ReportFolder(cfg);

            WriteReport(all, Path.Combine(reportFolder, "reconciled_files.csv"), log);

            string sqlPath =
                Path.Combine(reportFolder, "reconciled_files_cleanup.sql");

            WriteSql(cfg, all, sqlPath, log);

            if (cfg.ReconcilePlacementReportOnly)
            {
                log.Log("");
                log.Log("RECONCILE : REPORT ONLY (reconcilePlacementReportOnly=true) - nothing was "
                        + "removed, from disk or from Snowflake.");
                log.Log("RECONCILE : review the CSV above, then set reconcilePlacementReportOnly=false "
                        + "and run again to apply it.");

                return 0;
            }

            int deleted = 0;
            int moved = 0;
            int rowsOnly = 0;
            int failed = 0;

            HashSet<string> deletedHashes =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            List<string> deletedPaths =
                new List<string>();

            List<string> movedFrom =
                new List<string>();

            foreach (Finding f in all)
            {
                string sha = null;

                // The hash must be captured BEFORE the file is touched - see PruneCopiedHashes for
                // why skipping this silently breaks the correction rather than merely untidying it.
                try { sha = HashUtil.Sha256File(f.FullPath); }
                catch { }

                try
                {
                    if (f.RowOnly)
                    {
                        // Nothing to do on disk - the SQL below clears the row and Inventory takes
                        // it from there. Counted separately so the summary is not misleading.
                        rowsOnly++;

                        log.Log("RECONCILE : clearing the stale row for '" + f.FullPath + "' - "
                                + f.Detail);
                    }
                    else if (string.IsNullOrEmpty(f.MoveTo))
                    {
                        File.Delete(LongPath.ToLongPathSafe(f.FullPath));
                        deleted++;

                        if (!string.IsNullOrEmpty(sha))
                            deletedHashes.Add(sha);

                        deletedPaths.Add(f.FullPath);

                        log.Log("RECONCILE : removed '" + f.FullPath + "' - " + f.Detail);
                    }
                    else
                    {
                        MoveIntoPlace(f, log);
                        moved++;

                        // A move can empty its old folder just as a removal can (2026-10-14).
                        movedFrom.Add(f.FullPath);
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    log.Log("RECONCILE : could not correct '" + f.FullPath + "' : " + ex.Message);
                }
            }

            // Only for DELETED files. A MOVED file is still in the normalized tree, so its hash must
            // stay recorded - pruning it would make Scanner copy a second copy of the same file.
            //
            // Not from the end-of-run pass (pruneCopiedHashes=false, 2026-12-15): Scanner still holds
            // copied-hashes.txt open there, so the rewrite always failed with a "DELETE THIS FILE BY
            // HAND" warning - wrong advice, since deleting it re-copies the whole share. That pass
            // only removes superseded condition-only files. Their keys are forgotten through the
            // Scanner instead (2026-12-16, Scanner.ForgetSourcesOfNormalizedFiles appends "-<key>"
            // lines to the file it holds open), so a file that a corrected pattern later accepts can
            // come back; while it is still superseded the scan guard (SKIPPED_WEAK_MATCH) keeps it out.
            if (pruneCopiedHashes)
                PruneCopiedHashes(cfg, deletedHashes, log);
            else if (deletedHashes.Count > 0)
                log.Log("RECONCILE : " + deletedHashes.Count + " removed file(s) - their copied-hashes.txt "
                        + "keys are forgotten through the scanner (see the RECONCILE line about sources).");

            // A year_month/enable/client folder left holding nothing after a removal is noise in
            // the very list this whole exercise is meant to make trustworthy, so it goes too.
            if (deletedPaths.Count > 0 || movedFrom.Count > 0)
            {
                int foldersRemoved =
                    CascadeDeleteEmptyFolders(
                        deletedPaths.Concat(movedFrom), organized, cfg.QuarantineRoot, log);

                if (foldersRemoved > 0)
                {
                    log.Log("RECONCILE : removed " + foldersRemoved
                            + " folder(s) left empty by those removals (year_month, then enable, "
                            + "then client - never the system folder).");
                }

                if (onFilesRemoved != null)
                {
                    try { onFilesRemoved(deletedPaths); }
                    catch (Exception ex)
                    {
                        log.Log("WARNING : could not re-queue the removed files' sources : " + ex.Message);
                    }
                }
            }

            if (cfg.SnowflakeEnabled)
            {
                log.Log("");
                log.Log("RECONCILE : clearing their FILE_BATCH_DETAIL rows so this run re-registers "
                        + "them from scratch...");

                int sqlCode = SqlFileRunner.Run(cfg, log, sqlPath);

                if (sqlCode != 0)
                {
                    log.Log("WARNING : the cleanup SQL reported failures - review " + sqlPath + ".");
                    log.Log("WARNING : any row that survived will make Inventory skip its file as an "
                            + "already-registered duplicate, so it would not be re-registered.");
                }
            }
            else
            {
                log.Log("RECONCILE : snowflakeEnabled=false - their FILE_BATCH_DETAIL rows were NOT "
                        + "cleared. Run " + sqlPath + " by hand before the next ingestion run.");
            }

            log.Log("");
            log.Log("RECONCILE COMPLETE : " + moved + " file(s) moved into the correct location, "
                    + deleted + " removed, " + rowsOnly
                    + " stale row(s) cleared (file left for Inventory to quarantine), "
                    + failed + " failure(s).");
            log.Log("Their FILE_BATCH_DETAIL rows were cleared, so this run's Inventory pass "
                    + "registers the moved files fresh at their new location.");

            return deleted + moved + rowsOnly;
        }

        /// <summary>
        /// Drops the findings whose FILE_BATCH_DETAIL row is one somebody is already acting on, so a
        /// file is never pulled out from under them. Added 2026-09-10 (notes/Cleansing_Issue.md) at
        /// explicit instruction.
        ///
        /// TWO kinds of row are protected, and the second was added 2026-09-16 (notes/Revoke.md):
        ///
        ///   FILE_STATUS &lt;&gt; 'NEW'      somebody has approved / renamed / uploaded / rejected it.
        ///   STAGE_FILE_NAME IS NOT NULL  it has ALREADY BEEN THROUGH the pipeline once and is back
        ///                                in front of the SME - either revoked from the archive
        ///                                (RevokedFileRestoreService sets FILE_STATUS='NEW' and
        ///                                keeps STAGE_FILE_NAME deliberately), or put back by the
        ///                                downstream load failing (which also writes
        ///                                FILE_STATUS='NEW'). Such a file matched its pattern well
        ///                                enough to be uploaded, so the matching rules changing
        ///                                since is not grounds for this pass to delete it - or to
        ///                                drag it into the SME rename workflow, which is why
        ///                                InOrganizedButNowInvalid is guarded too, not just the
        ///                                removals. Without this a revoke could be silently undone
        ///                                by the other process between the restore and the
        ///                                re-approval.
        ///
        /// One query, one connection. If it cannot be read (Snowflake unreachable, or
        /// snowflakeEnabled=false) the findings are left as they are and that is said plainly -
        /// blocking the whole correction on a query that may simply be turned off would be worse,
        /// and the generated SQL carries the FILE_STATUS guard independently, so no row past 'NEW'
        /// is ever deleted either way.
        /// </summary>
        private static List<Finding> FilterOutActedOnRows(
            Config cfg,
            Logger log,
            List<Finding> findings,
            out int protectedCount)
        {
            protectedCount = 0;

            if (!cfg.SnowflakeEnabled)
                return findings;

            if (!findings.Any(f => IsProtectable(f.Why) || UsesUntouchedQuarantineRule(f)))
                return findings;

            string database =
                string.IsNullOrWhiteSpace(cfg.SnowflakeDatabase) ? null : cfg.SnowflakeDatabase;

            string schema =
                string.IsNullOrWhiteSpace(cfg.SnowflakeSchema) ? null : cfg.SnowflakeSchema;

            if (database == null || schema == null)
            {
                log.Log("RECONCILE : snowflakeDatabase/snowflakeSchema are not set - cannot check "
                        + "which rows are already being worked on; relying on the generated SQL's "
                        + "own FILE_STATUS guard instead.");

                return WithoutQuarantineWeak(findings, ref protectedCount);
            }

            string detail = database + "." + schema + "." + cfg.DetailTable;

            // "Past NEW, OR previously staged, OR an upload has been attempted" - see the remarks
            // above. The third clause was added 2026-10-14 (notes/enableless.md): a failed Landing
            // stage upload now puts the row back at FILE_STATUS='NEW' / APPROVAL_STATUS='PENDING'
            // with INGESTION_STATUS='FAILED', so it shows in the approval grid again - and an SME
            // has already approved that file once, so it must not be removed from under them.
            string inUseCondition =
                "(FILE_STATUS <> '" + StatusConstants.FileStatus.New
                + "' OR STAGE_FILE_NAME IS NOT NULL"
                + " OR COALESCE(INGESTION_STATUS,'" + StatusConstants.IngestionStatus.NotStarted
                + "') <> '" + StatusConstants.IngestionStatus.NotStarted + "')";

            string sql =
                "SELECT UPPER(CURRENT_PATH) AS P FROM " + detail
                + " WHERE " + inUseCondition + " AND CURRENT_PATH IS NOT NULL"
                + " UNION SELECT UPPER(QUARANTINE_PATH) AS P FROM " + detail
                + " WHERE " + inUseCondition + " AND QUARANTINE_PATH IS NOT NULL";

            HashSet<string> inUse =
                SqlFileRunner.QueryStrings(cfg, log, sql);

            if (inUse == null)
            {
                log.Log("RECONCILE : could not read which FILE_BATCH_DETAIL rows are past "
                        + "FILE_STATUS='NEW' - relying on the generated SQL's own guard instead.");

                return WithoutQuarantineWeak(findings, ref protectedCount);
            }

            // Quarantined condition-only files (Reason.WeakMatchSuperseded, 2026-11-19) are judged
            // by their own rule: their rows are AUTO_REJECTED by definition, so "past NEW" says
            // nothing - what matters is whether anyone has acted on them since (renamed, approved,
            // rejected, staged). If that cannot be read, they are all left alone.
            HashSet<string> quarantineActedOn = null;

            if (AnyQuarantineWeak(findings))
            {
                quarantineActedOn =
                    SqlFileRunner.QueryStrings(
                        cfg, log,
                        "SELECT UPPER(QUARANTINE_PATH) AS P FROM " + detail
                        + " WHERE QUARANTINE_PATH IS NOT NULL AND NOT COALESCE("
                        + UntouchedQuarantineCondition + ", FALSE)");

                if (quarantineActedOn == null)
                {
                    log.Log("RECONCILE : could not read which quarantined rows have been acted on - "
                            + "condition-only files in quarantine are left alone this run.");
                }
            }

            List<Finding> kept = new List<Finding>(findings.Count);

            foreach (Finding f in findings)
            {
                if (UsesUntouchedQuarantineRule(f))
                {
                    if (quarantineActedOn == null ||
                        quarantineActedOn.Contains((f.FullPath ?? "").ToUpperInvariant()))
                    {
                        protectedCount++;

                        log.Log("RECONCILE : leaving '" + f.FullPath + "' alone - " + Describe(f.Why)
                                + ", but someone has already acted on its FILE_BATCH_DETAIL row "
                                + "(renamed, approved, rejected or staged).");

                        continue;
                    }

                    kept.Add(f);
                    continue;
                }

                if (IsProtectable(f.Why) && inUse.Contains((f.FullPath ?? "").ToUpperInvariant()))
                {
                    protectedCount++;

                    log.Log("RECONCILE : leaving '" + f.FullPath + "' alone - " + Describe(f.Why)
                            + ", but its FILE_BATCH_DETAIL row is either past FILE_STATUS='NEW' or "
                            + "has been through the pipeline already (revoked, or a failed load) "
                            + "and is waiting on the SME.");

                    continue;
                }

                kept.Add(f);
            }

            return kept;
        }

        /// <summary>
        /// After a removal, deletes the year_month folder if it is now empty, then its enable
        /// folder if that has no year_month folders left, then the client folder if that has no
        /// enable folders left. The SYSTEM folder is never touched - the same cascade, and the same
        /// stopping point, as ArchiveCleanupService and EmptyFolderCleanup.
        ///
        /// Requested directly (2026-09-10, notes/Cleansing_Issue.md): "while deleting the files
        /// from location just have a quick check whether the folder is not empty after the deletion
        /// if yes just delete the folder also then look the same at enable level and client level" -
        /// so that what remains in the tree is an honest list of which clients and enables actually
        /// matched.
        /// </summary>
        private static int CascadeDeleteEmptyFolders(
            IEnumerable<string> deletedFiles,
            string organizedRoot,
            string quarantineRoot,
            Logger log)
        {
            HashSet<string> folders =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string file in deletedFiles)
            {
                try
                {
                    string folder = Path.GetDirectoryName(file);

                    if (!string.IsNullOrEmpty(folder))
                        folders.Add(folder);
                }
                catch { }
            }

            int removed = 0;

            foreach (string yearMonth in folders)
            {
                // <root>\<System>\<Client>\[<Enable>\]<yyyy_MM> - so the stop line is the SYSTEM
                // folder, which is the grandparent of the client folder. Walking up by name rather
                // than by a fixed depth keeps the no-enable layout correct too.
                string current = yearMonth;

                for (int level = 0; level < 3 && !string.IsNullOrEmpty(current); level++)
                {
                    if (IsAtOrAboveSystemLevel(current, organizedRoot, quarantineRoot))
                        break;

                    if (!TryDeleteIfEmpty(current, log))
                        break;

                    removed++;

                    try { current = Path.GetDirectoryName(current); }
                    catch { break; }
                }
            }

            return removed;
        }

        /// <summary>
        /// True when <paramref name="folder"/> is a tree root or one level below it (the SYSTEM
        /// folder) - the point the cascade must never pass.
        /// </summary>
        private static bool IsAtOrAboveSystemLevel(
            string folder,
            string organizedRoot,
            string quarantineRoot)
        {
            foreach (string root in new[] { organizedRoot, quarantineRoot })
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;

                string trimmedRoot =
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                string trimmed =
                    (folder ?? "").TrimEnd(
                        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                if (string.Equals(trimmed, trimmedRoot, StringComparison.OrdinalIgnoreCase))
                    return true;

                string parent;

                try { parent = Path.GetDirectoryName(trimmed); }
                catch { continue; }

                // A SYSTEM folder's parent IS the root.
                if (!string.IsNullOrEmpty(parent) &&
                    string.Equals(
                        parent.TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        trimmedRoot,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryDeleteIfEmpty(string folder, Logger log)
        {
            try
            {
                string safe = LongPath.ToLongPathSafe(folder);

                if (!Directory.Exists(safe))
                    return true;                    // already gone - keep cascading upwards

                if (Directory.EnumerateFileSystemEntries(safe).Any())
                    return false;

                Directory.Delete(safe);

                log.Log("RECONCILE : removed the now-empty folder '" + folder + "'.");

                return true;
            }
            catch (Exception ex)
            {
                log.Log("RECONCILE : could not remove '" + folder + "' : " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Moves a file to where the current rules say it belongs, creating the destination folder
        /// if needed. If an identical file is already there, the stray copy is simply deleted -
        /// that is the same outcome, without failing the run over it.
        /// </summary>
        private static void MoveIntoPlace(Finding f, Logger log)
        {
            string destFolder = Path.GetDirectoryName(f.MoveTo);

            if (!string.IsNullOrEmpty(destFolder))
                Directory.CreateDirectory(LongPath.ToLongPathSafe(destFolder));

            if (File.Exists(LongPath.ToLongPathSafe(f.MoveTo)))
            {
                File.Delete(LongPath.ToLongPathSafe(f.FullPath));

                log.Log("RECONCILE : '" + f.FullPath + "' - " + f.Detail
                        + "; a copy is already at the destination, so the stray copy was removed.");

                return;
            }

            File.Move(
                LongPath.ToLongPathSafe(f.FullPath),
                LongPath.ToLongPathSafe(f.MoveTo));

            log.Log("RECONCILE : moved '" + f.FullPath + "' -> '" + f.MoveTo + "' - " + f.Detail);
        }

        private static string Describe(Reason r)
        {
            switch (r)
            {
                case Reason.WrongEnable:
                    return "in the wrong enable";
                case Reason.ExtensionNotAcceptedByRow:
                    return "extension not accepted by its pattern row";
                case Reason.LostExtensionCompetition:
                    return "same pattern row already satisfied by a higher-priority extension";
                case Reason.QuarantinedButNowValid:
                    return "quarantined by older logic but valid now";
                case Reason.InOrganizedButNowInvalid:
                    return "in organized but the current validator rejects it";
                case Reason.NoPatternMatch:
                    return "matches none of its client's file patterns";
                case Reason.ExcludedByConfig:
                    return "excluded by excludeFilePatterns (never a data file)";
                case Reason.StaleBelowMinYear:
                    return "below minYear while this enable has in-window data";
                case Reason.LostToBetterRowMatch:
                    return "weak pattern match on a row another file fits better";
                case Reason.WrongClient:
                    return "its source now belongs to a different client";
                case Reason.WeakMatchSuperseded:
                    return "condition-only match; the enable holds an accurate file instead";
            }

            return r.ToString();
        }

        /// <summary>
        /// Verdicts that DELETE a file outright, as opposed to moving it or clearing only its row.
        /// These are the ones the FILE_STATUS='NEW' protection and the empty-folder cleanup apply
        /// to (2026-09-10, notes/Cleansing_Issue.md).
        /// </summary>
        private static bool IsRemoval(Reason r)
        {
            return r == Reason.NoPatternMatch
                || r == Reason.ExcludedByConfig
                || r == Reason.StaleBelowMinYear
                || r == Reason.ExtensionNotAcceptedByRow
                || r == Reason.LostExtensionCompetition
                || r == Reason.LostToBetterRowMatch
                || r == Reason.WeakMatchSuperseded;
        }

        /// <summary>
        /// Verdicts that must not be applied to a row somebody is already acting on - every
        /// removal, plus InOrganizedButNowInvalid (2026-09-16, notes/Revoke.md), which clears the
        /// row so Inventory re-quarantines the file. Re-quarantining a file that has already been
        /// loaded into MDM once and is sitting in Pending Review for re-approval - which is exactly
        /// what a REVOKE produces - would replace a decision the SME is about to make with an
        /// automated one.
        /// </summary>
        /// <summary>
        /// A quarantined row nobody has acted on: still AUTO_REJECTED and waiting for its rename,
        /// never renamed, approved, rejected or staged (2026-11-19, Reason.WeakMatchSuperseded).
        /// </summary>
        private const string UntouchedQuarantineCondition =
            "(FILE_STATUS = 'AUTO_REJECTED' AND APPROVAL_STATUS = 'RENAME_REQUIRED'"
            + " AND COALESCE(RENAME_STATUS,'NOT_REQUIRED') IN ('NOT_REQUIRED','PENDING')"
            + " AND STAGE_FILE_NAME IS NULL"
            + " AND COALESCE(INGESTION_STATUS,'NOT_STARTED') = 'NOT_STARTED')";

        /// <summary>
        /// A finding about a QUARANTINED file that this pass may only act on while its row is
        /// untouched (see UntouchedQuarantineCondition): a condition-only file being removed, or a
        /// file moving to the enable the current FILE_LIST.xlsx gives it (2026-11-24).
        /// </summary>
        private static bool UsesUntouchedQuarantineRule(Finding f)
        {
            return f.FromQuarantine &&
                   (f.Why == Reason.WeakMatchSuperseded || f.Why == Reason.WrongEnable ||
                    f.Why == Reason.NoPatternMatch);
        }

        // Files the last pass left alone because their client's patterns changed after their month.
        private static int s_beforePatternChange;

        private static bool AnyQuarantineWeak(List<Finding> findings)
        {
            return findings.Any(f => UsesUntouchedQuarantineRule(f));
        }

        /// <summary>
        /// Drops quarantined condition-only files when the rows cannot be checked: a quarantined file
        /// is only ever removed once its row is confirmed untouched (2026-11-19).
        /// </summary>
        private static List<Finding> WithoutQuarantineWeak(List<Finding> findings, ref int protectedCount)
        {
            List<Finding> kept = findings.Where(f => !(UsesUntouchedQuarantineRule(f))).ToList();

            protectedCount += findings.Count - kept.Count;

            return kept;
        }

        /// <summary>
        /// An accurate file from before minYear, in an enable whose in-window files are all
        /// condition-only - the very file Config.MinYearFallbackForWeakEnables put there, so it is
        /// not a stale leftover (2026-11-19). False when the feature is off.
        /// </summary>
        private static bool IsAccurateOlderFileToKeep(
            WeakContext weak,
            string system,
            string client,
            string enable,
            EnableResolution r)
        {
            if (weak == null || string.IsNullOrEmpty(enable))
                return false;

            // Only for an enable this setting replaced (listed, and on record) - an older file the
            // plain minYear fallback left beside later in-window data is still a stale leftover.
            if (!weak.Config.WeakEnableInScope(system, client, enable) ||
                !weak.Registry.IsActive(system, client, enable))
            {
                return false;
            }

            if (!PlacementConfidence.IsConfidentFor(r, enable, weak.Threshold))
                return false;

            return !weak.Survey.Get(system, client, enable).InWindowConfident;
        }

        /// <summary>
        /// The state Config.MinYearFallbackForWeakEnables needs during one reconcile pass
        /// (2026-11-19). Null when the feature is off.
        /// </summary>
        private sealed class WeakContext
        {
            public Config Config;
            public EnableTreeSurvey Survey;
            public WeakEnableRegistry Registry;
            public double Threshold;

            /// <summary>
            /// Built whenever minYear is set: condition-only enables are always COLLECTED (for the
            /// scan's weak_enable_candidates.csv); files are only ever removed for enables listed in
            /// minYearFallbackForWeakEnables - see WeakEnableRules.IsSuperseded.
            /// </summary>
            public static WeakContext Create(Config cfg, FileListCatalog catalog)
            {
                if (cfg.MinYear <= 0 || catalog == null)
                    return null;

                return new WeakContext
                {
                    Config = cfg,
                    Survey = new EnableTreeSurvey(cfg, catalog),
                    Registry = new WeakEnableRegistry(cfg, catalog, null),
                    Threshold = cfg.FileEnableMatchThresholdPercent
                };
            }
        }

        /// <summary>
        /// Enables found holding condition-only in-window files by the last full pass:
        /// system|client|enable -&gt; { system, client folder, enable folder }. Read by the scan's
        /// end-of-run weak-enable fallback (2026-11-19).
        /// </summary>
        internal static readonly ConcurrentDictionary<string, string[]> WeakEnableCandidates =
            new ConcurrentDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        private static bool IsProtectable(Reason r)
        {
            // WrongClient moves the file to ANOTHER client and clears its row - never for a row
            // somebody is already working on (2026-10-14).
            return IsRemoval(r) || r == Reason.InOrganizedButNowInvalid || r == Reason.WrongClient;
        }

        /// <summary>
        /// Walks one tree (&lt;root&gt;\&lt;System&gt;\&lt;Client&gt;\[&lt;Enable&gt;\]&lt;yyyy_MM&gt;) and decides each
        /// file. Parallel across CLIENT folders, matching FileDiscoveryHelper's own approach and
        /// tuning knob - the 2026-08-06 round measured a single-threaded file-level walk of this same
        /// tree at 2h11m, which is exactly the cost PlacementVerifier's remarks warn about.
        /// </summary>
        private static void ScanTree(
            Config cfg,
            Logger log,
            Classifier classifier,
            FileListCatalog catalog,
            FileValidator validator,
            string root,
            bool isQuarantine,
            ConcurrentBag<Finding> findings,
            ref int checkedCount,
            ref int undecidableCount,
            Dictionary<string, string> sources,
            WeakContext weak,
            HashSet<string> clientFilter)
        {
            if (!Directory.Exists(root))
            {
                log.Log("RECONCILE : '" + root + "' does not exist - nothing to check there.");
                return;
            }

            log.Log("RECONCILE : scanning " + (isQuarantine ? "quarantine" : "normalized")
                    + " tree '" + root + "'");

            int localChecked = 0;
            int localUndecidable = 0;

            foreach (string systemDir in SafeDirs(root, log))
            {
                string system = Path.GetFileName(systemDir);

                Parallel.ForEach(
                    SafeDirs(systemDir, log)
                        .Where(d => clientFilter == null ||
                                    clientFilter.Contains(
                                        PlacementConfidence.ClientKey(system, Path.GetFileName(d))))
                        .ToList(),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Max(2, cfg.InventoryFolderThreads)
                    },
                    clientDir =>
                    {
                        try
                        {
                            int c = 0;
                            int u = 0;

                            ScanClient(
                                cfg, classifier, catalog, validator, system, clientDir,
                                isQuarantine, findings, ref c, ref u, sources, weak);

                            System.Threading.Interlocked.Add(ref localChecked, c);
                            System.Threading.Interlocked.Add(ref localUndecidable, u);
                        }
                        catch (Exception ex)
                        {
                            // Per-client isolation, matching this codebase's established style - one
                            // unreadable client folder must not abandon the whole pass.
                            log.Log("RECONCILE : error under '" + clientDir + "' : " + ex.Message);
                        }
                    });
            }

            checkedCount += localChecked;
            undecidableCount += localUndecidable;
        }

        private static void ScanClient(
            Config cfg,
            Classifier classifier,
            FileListCatalog catalog,
            FileValidator validator,
            string system,
            string clientDir,
            bool isQuarantine,
            ConcurrentBag<Finding> findings,
            ref int checkedCount,
            ref int undecidableCount,
            Dictionary<string, string> sources,
            WeakContext weak)
        {
            string client = Path.GetFileName(clientDir);

            // The catalog resolves a client from any path segment, so the client folder name alone
            // is the correct thing to hand it (same as PlacementVerifier).
            string[] segs = { client };

            // EVERY file of this client, in every enable and every year_month - collected up front
            // so a decision can see the whole client, not one folder. See PlacedFile's remarks.
            List<PlacedFile> placed =
                new List<PlacedFile>();

            foreach (string enableDir in SafeDirsQuiet(clientDir))
            {
                string enable = Path.GetFileName(enableDir);

                bool noEnableLayout = IsYearMonth(enable);

                IEnumerable<string> monthDirs =
                    noEnableLayout
                        ? new[] { enableDir }
                        : SafeDirsQuiet(enableDir);

                foreach (string monthDir in monthDirs)
                {
                    string yearMonth = Path.GetFileName(monthDir);

                    // The client's FILE_LIST patterns changed after this month: its files here were
                    // placed by the patterns of their time and are left exactly as they are
                    // (2026-12-15, patternChangeForwardOnly - see FilePatternControl.cs).
                    if (catalog.IsBeforePatternChange(system, client, yearMonth))
                    {
                        System.Threading.Interlocked.Add(
                            ref s_beforePatternChange, SafeFilesQuiet(monthDir).Count());
                        continue;
                    }

                    foreach (string file in SafeFilesQuiet(monthDir))
                    {
                        // A file taken out of an archive: its name has nothing to do with the
                        // archive's FILE_LIST pattern, so it is never judged on its own (2026-12-15).
                        if (IsArchiveMember(system, client, file))
                        {
                            System.Threading.Interlocked.Increment(ref s_archiveMembersSkipped);
                            continue;
                        }

                        string sourcePath = null;

                        if (!isQuarantine && sources != null)
                            sources.TryGetValue(file, out sourcePath);

                        placed.Add(new PlacedFile
                        {
                            Path = file,
                            SourcePath = sourcePath,
                            // In the no-enable layout there is no enable folder to name, and
                            // reporting the year-month in the Enable column would just be
                            // misleading.
                            Enable = noEnableLayout ? "" : enable,
                            YearMonth = yearMonth,
                            NoEnableLayout = noEnableLayout,
                            Resolution =
                                Resolve(catalog, segs, system, file),
                            Excluded =
                                !isQuarantine &&
                                classifier != null &&
                                classifier.IsExcludedByFilePattern(Path.GetFileName(file))
                        });
                    }
                }
            }

            // Condition-only in-window files (2026-11-19, Config.MinYearFallbackForWeakEnables):
            // remembered for the scan's end-of-run fallback pass, and marked on their way out when
            // their enable already holds an accurate older file.
            if (weak != null)
            {
                foreach (PlacedFile p in placed)
                {
                    if (p.NoEnableLayout || string.IsNullOrEmpty(p.Enable))
                        continue;

                    int y = YearOf(p.YearMonth);

                    if (y == 0 || y < cfg.MinYear)
                        continue;

                    EnableResolution pr = p.Resolution;

                    // The client no longer resolves at all, or has no real enable - nothing to say.
                    if (pr == null || (pr.Entry == null && !pr.NoPatternMatch))
                        continue;

                    if (PlacementConfidence.IsConfident(pr, weak.Threshold))
                        continue;

                    WeakEnableCandidates.TryAdd(
                        PlacementConfidence.Key(system, client, p.Enable),
                        new[] { system, client, p.Enable });

                    string sibling;

                    if (WeakEnableRules.IsSuperseded(
                            cfg, weak.Registry, weak.Survey, system, client, p.Enable, p.Path))
                    {
                        p.Superseded = true;
                        p.SupersededBy =
                            "this enable holds an accurate file from before minYear " + cfg.MinYear
                            + " (see weak-enable-fallback.txt)";
                    }
                    else if (WeakEnableRules.IsSupersededBySibling(
                                 cfg, weak.Survey, system, client, p.Enable, pr, p.Path, out sibling))
                    {
                        // 2026-11-24 - an accurate in-window file of the same pattern row is here
                        // (organized or quarantine) and this one is a different feed.
                        p.Superseded = true;
                        p.SupersededBy =
                            "the accurate file '" + sibling + "' for the same pattern is in this enable";
                    }
                }
            }

            // Which enables have real in-window data, for the StaleBelowMinYear rule. Read from
            // the tree, not from this run's activity.
            HashSet<string> enablesWithInWindowData =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (cfg.MinYear > 0)
            {
                foreach (PlacedFile p in placed)
                {
                    int year = YearOf(p.YearMonth);

                    if (year >= cfg.MinYear)
                        enablesWithInWindowData.Add(p.Enable ?? "");
                }
            }

            foreach (PlacedFile p in placed)
            {
                checkedCount++;

                Finding f =
                    Decide(
                        cfg, classifier, validator, system, client,
                        p, placed, enablesWithInWindowData, isQuarantine, catalog, clientDir, weak);

                if (f == null)
                {
                    undecidableCount++;
                    continue;
                }

                if (f.Why == Reason.WrongEnable && f.Enable == null)
                {
                    // Sentinel used by Decide to mean "correctly placed" - not a finding. A file
                    // that stays is taught to the row lock, so this run's scan cannot copy a weaker
                    // file for the same row ahead of it (2026-10-14, see
                    // PatternRowLockRegistry.Seed).
                    if (!isQuarantine &&
                        catalog.LockRegistry != null &&
                        p.Resolution != null &&
                        p.Resolution.Entry != null &&
                        !p.Resolution.NoPatternMatch)
                    {
                        FileEntry e = p.Resolution.Entry;

                        catalog.LockRegistry.Seed(
                            e.System, e.ClientFolder, e.Enable, e.FilePattern,
                            p.Resolution.IsExactMatch, p.Resolution.Score,
                            Path.GetExtension(p.Path),
                            e.EffectiveExtension ?? e.LiteralExtension);
                    }

                    continue;
                }

                // ...and one renamed since it was placed (an SME rename keeps the content).
                if (IsArchiveMemberContent(p.Path))
                {
                    System.Threading.Interlocked.Increment(ref s_archiveMembersSkipped);
                    continue;
                }

                findings.Add(f);
            }
        }

        private static int s_archiveMembersSkipped;

        private static bool IsArchiveMember(string system, string client, string file)
        {
            ArchiveMemberRegistry reg = ArchiveMemberRegistry.Current;
            if (reg == null || reg.MemberCount == 0) return false;
            try
            {
                long length = new FileInfo(LongPath.ToLongPathSafe(file)).Length;
                return reg.IsMember(system, client, Path.GetFileName(file), length);
            }
            catch { return false; }
        }

        private static bool IsArchiveMemberContent(string file)
        {
            ArchiveMemberRegistry reg = ArchiveMemberRegistry.Current;
            if (reg == null || reg.MemberCount == 0) return false;
            try { return reg.IsMemberSha(HashUtil.Sha256File(file)); }
            catch { return false; }
        }

        /// <summary>
        /// Resolves one already-placed file's pattern row.
        ///
        /// PreviewEnable deliberately does NOT touch PatternRowLockRegistry - this is a read-only
        /// survey and must not register candidates, which would corrupt the decisions the real scan
        /// is about to make.
        ///
        /// A STORED name can carry a duplicate-handling prefix that the source file never had
        /// ("Relist_&lt;name&gt;", "&lt;MMddyyyyHHmm&gt;_&lt;name&gt;" - see Scanner.ResolveNameCollision), and
        /// those extra tokens drag the score down. Since a zero score is now a deletion verdict,
        /// the resolution is retried on the un-prefixed name before concluding anything
        /// (2026-09-10) - a file must never be removed for a name this application gave it.
        /// </summary>
        internal static EnableResolution Resolve(
            FileListCatalog catalog,
            string[] segs,
            string system,
            string file)
        {
            string name = Path.GetFileName(file);

            EnableResolution r;

            try { r = catalog.PreviewEnable(segs, system, name); }
            catch { return null; }

            bool usable = r != null && r.Entry != null && !r.NoPatternMatch;

            string stripped = StripStoredNamePrefix(name);

            if (stripped == null)
                return r;

            try
            {
                EnableResolution retry =
                    catalog.PreviewEnable(segs, system, stripped);

                if (retry != null && retry.Entry != null && !retry.NoPatternMatch)
                {
                    // The un-prefixed name is also preferred when it simply SCORES better
                    // (2026-10-14): scores now decide LostToBetterRowMatch, and a "Relist_" copy kept
                    // deliberately must not lose its row to its own original over a prefix this
                    // application added.
                    if (!usable ||
                        (retry.IsExactMatch && !r.IsExactMatch) ||
                        (retry.IsExactMatch == r.IsExactMatch && retry.Score > r.Score + 0.0001))
                    {
                        return retry;
                    }
                }
            }
            catch { }

            return r;
        }

        /// <summary>
        /// The name without the "Relist_" or "&lt;timestamp&gt;_" prefix this application may have added
        /// at copy time, or null when it carries neither.
        /// </summary>
        internal static string StripStoredNamePrefix(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;

            if (name.StartsWith("Relist_", StringComparison.OrdinalIgnoreCase))
                return name.Substring("Relist_".Length);

            // duplicateTimestampPrefixFormat is configurable, so match a leading run of digits
            // followed by '_' rather than one fixed width. Removing a leading date token cannot
            // change a score on its own: every date-shaped token is stripped from both the pattern
            // and the filename before scoring anyway.
            int i = 0;

            while (i < name.Length && char.IsDigit(name[i]))
                i++;

            if (i >= 6 && i < name.Length && name[i] == '_')
                return name.Substring(i + 1);

            return null;
        }

        /// <summary>The year in a "yyyy_MM" folder name, or 0 when it is not one.</summary>
        private static int YearOf(string yearMonth)
        {
            if (!IsYearMonth(yearMonth))
                return 0;

            int year;

            return int.TryParse(yearMonth.Substring(0, 4), out year) ? year : 0;
        }

        // Sentinel instances, so Decide can distinguish "correct" from "cannot tell".
        private static readonly Finding Correct =
            new Finding { Why = Reason.WrongEnable, Enable = null };

        private static Finding Decide(
            Config cfg,
            Classifier classifier,
            FileValidator validator,
            string system,
            string client,
            PlacedFile self,
            List<PlacedFile> clientFiles,
            HashSet<string> enablesWithInWindowData,
            bool isQuarantine,
            FileListCatalog catalog,
            string clientDir,
            WeakContext weak)
        {
            string file = self.Path;
            string enable = self.Enable;
            string yearMonth = self.YearMonth;
            bool noEnableLayout = self.NoEnableLayout;

            string name = Path.GetFileName(file);

            EnableResolution r = self.Resolution;

            // ---------------------------------------------------------------------------------
            // NEVER-A-DATA-FILE exclusions, checked before anything else. A .msg/.zip/.gz reached
            // the tree because the workbook-wins override for outputFileMarkers was firing on any
            // confident pattern match, which also overrode excludeFilePatterns (fixed in
            // Scanner.ProcessFile, 2026-09-10). The copy already on disk has to be cleared out
            // separately - reported as Von Maur's "Von Maur Placements July 2026.msg", which had
            // additionally out-ranked and displaced that row's genuine ".txt".
            //
            // Organized only: a quarantined file is awaiting an SME rename and is that workflow's
            // business, not this pass's.
            // ---------------------------------------------------------------------------------
            if (!isQuarantine && classifier != null && classifier.IsExcludedByFilePattern(name))
            {
                return new Finding
                {
                    System = system,
                    Client = client,
                    Enable = enable,
                    YearMonth = yearMonth,
                    FileName = name,
                    FullPath = file,
                    Why = Reason.ExcludedByConfig,
                    Detail =
                        "'" + Path.GetExtension(name) + "' is listed in excludeFilePatterns, which "
                        + "no FILE_LIST pattern match can override"
                };
            }

            // ---------------------------------------------------------------------------------
            // Which CLIENT its source belongs to now (2026-10-14) - judged before every
            // client-scoped verdict below, since "matches none of this client's patterns" or "in the
            // wrong enable" means nothing for a file that is in the wrong client altogether, and a
            // MOVE keeps the file even if its source has since left the share.
            // ---------------------------------------------------------------------------------
            if (!isQuarantine)
            {
                Finding wrongClient =
                    DecideClient(cfg, catalog, system, client, clientDir, self);

                if (wrongClient != null)
                    return wrongClient;
            }

            // ---------------------------------------------------------------------------------
            // A file the current rules would refuse OUTRIGHT because no pattern row of its client
            // accepts its extension. This is a CONFIDENT verdict, not an unknown - the row exists,
            // it names an extension, and this is not it. PlacementVerifier treated this as
            // "undecidable" and left the file alone, which is exactly why HOOPESTON EMERGENCY's
            // RETURN MAIL 012626.csv survived every rerun while the log said it was skipped.
            // ---------------------------------------------------------------------------------
            if (r == null)
            {
                // Genuinely cannot say where this belongs, so cannot say it is wrong either -
                // the client folder name no longer resolves to any workbook client at all.
                // Deliberately conservative: a matching-logic gap must never become a deletion.
                return null;
            }

            // ---------------------------------------------------------------------------------
            // It resolved to NOTHING - the client has pattern rows and this file's name matches
            // none of them. The live scan already refuses to place such a file
            // (SKIPPED_NO_ENABLE_PATTERN); this removes the copies earlier builds placed, which is
            // what was asked for explicitly this round. See Reason.NoPatternMatch.
            //
            // CHECKED BEFORE the Entry==null test below, not after: a NoPatternMatch resolution
            // carries Entry=null by construction (see PatternMatcher.ResolveGated), so testing
            // Entry first swallowed every one of these as "undecidable" - which is exactly how
            // AnMed's Banner file went on surviving. Caught by the self-test, not by reading it.
            //
            // Organized only, again: quarantine is exactly where a file with an unusable name is
            // supposed to sit while an SME renames it.
            // ---------------------------------------------------------------------------------
            // ---------------------------------------------------------------------------------
            // A condition-only (or unmatched) in-window file in an enable that holds an ACCURATE
            // older file - see Reason.WeakMatchSuperseded (2026-11-19). Checked before the
            // NoPatternMatch quarantine exemption below, because this rule is meant for the
            // quarantine tree too: MBMS's SDI files wait there for a rename that can never make
            // them an IHS file.
            // ---------------------------------------------------------------------------------
            if (self.Superseded)
            {
                return new Finding
                {
                    System = system,
                    Client = client,
                    Enable = enable,
                    YearMonth = yearMonth,
                    FileName = name,
                    FullPath = file,
                    FromQuarantine = isQuarantine,
                    Why = Reason.WeakMatchSuperseded,
                    Detail =
                        (r.NoPatternMatch || r.Entry == null
                            ? "it matches none of this client's file patterns"
                            : string.Format(
                                System.Globalization.CultureInfo.InvariantCulture,
                                "it only matches enable '{0}' by condition ({1:F0}%, below the {2:F0}% threshold)",
                                (r.Entry.Enable ?? "").Trim(), r.Score, weak.Threshold))
                        + ", and " + (self.SupersededBy ?? "this enable holds an accurate file")
                };
            }

            // ---------------------------------------------------------------------------------
            // QUARANTINE, wrong enable under the CURRENT FILE_LIST.xlsx (2026-11-24). Organized files
            // are moved by DecidePlacement; quarantined ones were never re-checked, so when the
            // workbook renamed or split an enable (SPRI311 -> SPRI, MO0199NB -> AFMCNB, MMHNB's recon
            // row -> MMHRIRO, ...) they stayed under the old enable for good. A CONFIDENT match only,
            // and only while the row is untouched (UsesUntouchedQuarantineRule). The file goes back
            // to ORGANIZED under the right enable and its row is cleared, so Inventory registers it
            // there and - its name still failing the date check - quarantines it again, in the
            // right enable, with the rename workflow set up afresh.
            // ---------------------------------------------------------------------------------
            if (isQuarantine &&
                !noEnableLayout &&
                r.Entry != null &&
                !r.NoPatternMatch &&
                !PatternMatcher.IsBlankOrNotApplicable(r.Entry.Enable) &&
                PlacementConfidence.IsConfident(r, cfg.FileEnableMatchThresholdPercent) &&
                !Matches(enable, (r.Entry.Enable ?? "").Trim()) &&
                !(r.AdditionalEnables != null && r.AdditionalEnables.Exists(e => Matches(enable, e))))
            {
                return new Finding
                {
                    System = system,
                    Client = client,
                    Enable = enable,
                    YearMonth = yearMonth,
                    FileName = name,
                    FullPath = file,
                    FromQuarantine = true,
                    MoveTo = Path.Combine(
                        NormalizedRootOf(cfg), system, client,
                        Classifier.SafeName((r.Entry.Enable ?? "").Trim()), yearMonth, name),
                    Why = Reason.WrongEnable,
                    Detail = "the current FILE_LIST.xlsx puts it in enable '" + r.Entry.Enable.Trim()
                             + "', not '" + enable + "' - moved back to organized for Inventory to "
                             + "register (and quarantine) it there"
                };
            }

            if (r.NoPatternMatch)
            {
                // A quarantined file normally waits for its SME rename, whatever its name. In an
                // enable whose pattern is set in confirmedFilePatterns, a file that does not match it
                // is not that enable's file at all (2026-12-15, MCD3 / MBMS / MBMSNB) - removed, and
                // only while its row is untouched (UsesUntouchedQuarantineRule).
                if (isQuarantine &&
                    !noEnableLayout &&
                    catalog.IsConfirmedEnable(system, client, enable))
                {
                    return new Finding
                    {
                        System = system,
                        Client = client,
                        Enable = enable,
                        YearMonth = yearMonth,
                        FileName = name,
                        FullPath = file,
                        FromQuarantine = true,
                        Why = Reason.NoPatternMatch,
                        Detail =
                            "its name does not match the pattern set for enable '" + enable
                            + "' in confirmedFilePatterns"
                    };
                }

                if (isQuarantine)
                    return Correct;

                return new Finding
                {
                    System = system,
                    Client = client,
                    Enable = enable,
                    YearMonth = yearMonth,
                    FileName = name,
                    FullPath = file,
                    Why = Reason.NoPatternMatch,
                    Detail =
                        "its name matches none of this client's FILE_LIST patterns closely enough "
                        + "to be placed anywhere, so the current scan would skip it"
                };
            }

            if (r.Entry == null)
            {
                // No real enable exists for this client at all (ResolveGated step 4 - every row's
                // Enable cell is blank or "N/A"), so there is no row to judge this file against.
                return null;
            }

            // ---------------------------------------------------------------------------------
            // Below minYear, in an enable that also has real in-window data. The ONLY thing that
            // legitimately puts a pre-minYear file in the tree is the minYear fallback, and that
            // exists solely for a client/enable with nothing at all (see
            // Scanner.PlaceLatestForEmptyClients) - so once in-window data is present, a
            // pre-minYear folder is a leftover from a run where the fallback fired wrongly.
            //
            // Reported case: ASSOCIATED PHYSICIANS MO0417 & MO0444's APLCLOSE held
            // "APL 032625 RECALL NO ACCT FOUND.TXT" under 2025_03 while its real
            // "APLyyyyMMdd_ini.txt" files sit under 2026_02.
            // ---------------------------------------------------------------------------------
            if (!isQuarantine && cfg.MinYear > 0)
            {
                int year = YearOf(yearMonth);

                if (year > 0 && year < cfg.MinYear &&
                    enablesWithInWindowData.Contains(enable ?? "") &&
                    !IsAccurateOlderFileToKeep(weak, system, client, enable, r))
                {
                    return new Finding
                    {
                        System = system,
                        Client = client,
                        Enable = enable,
                        YearMonth = yearMonth,
                        FileName = name,
                        FullPath = file,
                        Why = Reason.StaleBelowMinYear,
                        Detail =
                            "it sits in " + yearMonth + ", below minYear " + cfg.MinYear
                            + ", and this enable already has in-window data - the minYear fallback "
                            + "only applies to an enable with nothing at all"
                    };
                }
            }

            // ---------------------------------------------------------------------------------
            // From here on the question is "is this file's NAME good enough to process", which is
            // only worth asking about a file that belongs here at all. The
            // does-it-belong verdicts above and the placement verdicts below therefore run FIRST -
            // reordered 2026-09-10 (notes/Cleansing_Issue.md), because they did not, and the
            // consequence was visible: AHTR's stray "AHTR 020424.txt" carries a 2024 date, so the
            // validator claimed it first and it was queued for QUARANTINE (an SME rename workflow)
            // when the correct answer is that it should never have been in that enable - its row
            // declares ".cnb" and the real ".cnb" is sitting right beside it.
            // ---------------------------------------------------------------------------------
            if (!isQuarantine)
            {
                Finding placement =
                    DecidePlacement(cfg, system, client, self, clientFiles, r);

                if (placement != null)
                    return placement;
            }

            // ---------------------------------------------------------------------------------
            // Quarantine: would the CURRENT validator accept this file? If so, it was quarantined
            // by older logic and must go back through normal processing. Nothing else in the
            // pipeline can do this - FileDiscoveryHelper only ever walks the normalized tree, so a
            // quarantined file is NEVER re-validated, no matter how many times the exe reruns or
            // how many validator bugs are fixed afterwards. That is the structural reason the same
            // files kept being reported round after round.
            // ---------------------------------------------------------------------------------
            if (isQuarantine)
            {
                if (validator == null)
                    return null;

                ValidationResult v;

                try { v = validator.Validate(file); }
                catch { return null; }

                if (v != null && v.IsValid)
                {
                    // The quarantine tree mirrors the normalized tree exactly - see
                    // PathHelper.BuildQuarantinePath, which is just QuarantineRoot + the path
                    // relative to NormalizedRoot - so putting the file back is that same mapping
                    // reversed. No guessing about where it came from.
                    string back =
                        MapAcrossRoots(file, cfg.QuarantineRoot, NormalizedRootOf(cfg));

                    if (string.IsNullOrEmpty(back))
                        return null;

                    return new Finding
                    {
                        System = system,
                        Client = client,
                        Enable = enable,
                        YearMonth = yearMonth,
                        FileName = name,
                        FullPath = file,
                        FromQuarantine = true,
                        MoveTo = back,
                        Why = Reason.QuarantinedButNowValid,
                        Detail =
                            "quarantined by older logic, but valid under the current rules (date '"
                            + (v.DatePattern ?? "") + "')"
                    };
                }

                // Still invalid: leave it in quarantine awaiting its SME rename, which is exactly
                // what quarantine is for.
                return Correct;
            }

            // ---------------------------------------------------------------------------------
            // In ORGANIZED, but the CURRENT validator rejects it - so it belongs in quarantine and
            // an older, buggier build let it through. Added 2026-09-03 (notes/Missing_Client.md),
            // confirmed with the user, as the mirror of the quarantine->organized case above.
            //
            // Nothing else in the pipeline can correct this. Inventory skips any file whose hash
            // already has a FILE_BATCH_DETAIL row WITHOUT re-validating it (DetailRepository
            // .ExistsBatch has no status filter), so a file registered as valid under an old build
            // is never re-examined however many times the exe reruns - it only logs
            // "SUSPECT DUPLICATE". That is exactly why "N12CMRE" (no date pattern anywhere in its
            // name) was still sitting in organized\MCD3\SYNERGISTICS\SYNERNB\2024_09.
            //
            // Moving it to quarantine and clearing its stale row lets this same run re-register it
            // properly as AUTO_REJECTED, which is what an SME rename workflow needs to see.
            if (!isQuarantine && validator != null)
            {
                ValidationResult ov;

                try { ov = validator.Validate(file); }
                catch { ov = null; }

                if (ov != null && !ov.IsValid)
                {
                    // The FILE IS DELIBERATELY LEFT WHERE IT IS - only its stale row is cleared.
                    //
                    // Moving it to quarantine here would strand it: FileDiscoveryHelper walks the
                    // ORGANIZED tree only, so a file sitting in quarantine with no row is invisible
                    // to every future pass. Clearing the row instead makes Inventory rediscover it
                    // in organized, re-validate it (it fails), and quarantine it through its own
                    // HandleAutoRejectedFile path - which both moves the file AND inserts the
                    // AUTO_REJECTED row with the rename workflow set up correctly. Doing half of
                    // that here by hand would only risk disagreeing with it.
                    return new Finding
                    {
                        System = system,
                        Client = client,
                        Enable = enable,
                        YearMonth = yearMonth,
                        FileName = name,
                        FullPath = file,
                        RowOnly = true,
                        Why = Reason.InOrganizedButNowInvalid,
                        Detail =
                            "the current validator rejects it (" + ov.Message
                            + ") - an older build registered it as valid, and Inventory never "
                            + "re-validates an already-registered hash, so its row is cleared and "
                            + "Inventory will quarantine it on this run"
                    };
                }
            }

            return Correct;
        }

        /// <summary>
        /// The PLACEMENT half of the decision, for a file in the ORGANIZED tree: is it in the right
        /// enable, and does it own its pattern row? Returns null when it is correctly placed.
        ///
        /// Split out of Decide 2026-09-10 (notes/Cleansing_Issue.md) purely so it can run BEFORE
        /// the validator, which was claiming files first and sending "this does not belong here at
        /// all" cases into the SME rename workflow instead of removing them.
        /// </summary>
        private static Finding DecidePlacement(
            Config cfg,
            string system,
            string client,
            PlacedFile self,
            List<PlacedFile> clientFiles,
            EnableResolution r)
        {
            string file = self.Path;
            string enable = self.Enable;
            string yearMonth = self.YearMonth;
            bool noEnableLayout = self.NoEnableLayout;

            string name = Path.GetFileName(file);

            // ---------------------------------------------------------------------------------
            // Wrong enable.
            // ---------------------------------------------------------------------------------
            string expected = (r.Entry.Enable ?? "").Trim();

            bool enableOk =
                noEnableLayout ||
                Matches(enable, expected) ||
                (r.AdditionalEnables != null &&
                 r.AdditionalEnables.Exists(e => Matches(enable, e)));

            if (!enableOk)
            {
                // Same year-month, same client, correct enable - so the destination is this file's
                // own folder with the enable segment swapped. Moving it there means Inventory sees
                // it in the right place on this very pass; deleting it and waiting for Scanner
                // would not survive a cache-skipped source folder (see Finding.MoveTo).
                // Three levels up from the FILE is the client folder:
                //   file -> <yyyy_MM> -> <Enable> -> <Client>
                string clientFolder =
                    Path.GetDirectoryName(
                        Path.GetDirectoryName(
                            Path.GetDirectoryName(file)));

                if (string.IsNullOrEmpty(clientFolder))
                    return null;

                string correctFolder =
                    Path.Combine(
                        clientFolder,
                        Classifier.SafeName(expected),
                        yearMonth);

                return new Finding
                {
                    System = system,
                    Client = client,
                    Enable = enable,
                    YearMonth = yearMonth,
                    FileName = name,
                    FullPath = file,
                    MoveTo = Path.Combine(correctFolder, name),
                    Why = Reason.WrongEnable,
                    Detail = "belongs in enable '" + expected + "', not '" + enable + "'"
                };
            }

            // ---------------------------------------------------------------------------------
            // "One extension per pattern row" - enforced across EVERY file this client has in the
            // tree, not just the ones in this file's own year_month folder.
            //
            // The user's rule, stated repeatedly and again this round: when a row names an
            // extension, only that extension is processed for that row; the other extension is
            // acceptable ONLY when nothing anywhere satisfies the declared one - "even after
            // looking into all the files and folders". Per-folder scope is what made it look
            // ignored: 004088_CHS ANESTHESIA's correct ".xlsx" is under 2026_01 and the stray
            // ".TXT" under 2026_05, so neither could ever eliminate the other.
            //
            // PatternRowLockRegistry decides this for NEW files, but it learns as files stream past
            // it and cannot un-copy a loser an EARLIER build already placed. This closes that gap
            // from the other side, by looking at what is actually on disk.
            // ---------------------------------------------------------------------------------
            string rowKey = RowKey(r);

            // SIBLING-CONDITIONAL extension rule (2026-09-03, notes/Missing_Client.md), the same
            // rule Scanner.SelectLosersByPatternRow applies to a live scan - kept in step with it
            // deliberately, so the reconciler never removes a file the scan would keep.
            //
            // A file whose extension its row does not accept is only wrong if some OTHER file of
            // this client satisfies that row (HOOPESTON: ".xlsx" present, so the ".csv" goes). When
            // nothing satisfies it, the workbook's extension is stale and the file stands - which is
            // what stopped RIVERSIDE MILLER / GREAT LAKES ENERGY from being erased.
            //
            // Previously this used EnableResolution.ExtensionNotAccepted, which ResolveGated no
            // longer sets; without this replacement the reconciler would silently stop cleaning up
            // wrong-extension leftovers at all.
            if (!PatternMatcher.RowAcceptsExtensionFor(r.Entry, name))
            {
                bool aSiblingSatisfiesTheRow = false;

                foreach (PlacedFile other in clientFiles)
                {
                    if (ReferenceEquals(other, self))
                        continue;

                    // A file already queued for removal cannot satisfy anything.
                    if (other.Excluded || other.Superseded)
                        continue;

                    EnableResolution o = other.Resolution;

                    if (o == null || o.Entry == null || o.NoPatternMatch)
                        continue;

                    if (!string.Equals(RowKey(o), rowKey, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (PatternMatcher.RowAcceptsExtensionFor(
                            o.Entry, Path.GetFileName(other.Path)))
                    {
                        aSiblingSatisfiesTheRow = true;
                        break;
                    }
                }

                if (aSiblingSatisfiesTheRow)
                {
                    return new Finding
                    {
                        System = system,
                        Client = client,
                        Enable = enable,
                        YearMonth = yearMonth,
                        FileName = name,
                        FullPath = file,
                        Why = Reason.ExtensionNotAcceptedByRow,
                        Detail =
                            "its pattern row declares '" + r.Entry.LiteralExtension
                            + "' and a sibling file satisfies it, so this '"
                            + Path.GetExtension(name) + "' copy does not belong here"
                    };
                }
            }

            string myExt = Path.GetExtension(name);

            int myRank =
                ExtensionRank(cfg, myExt, r.Entry.EffectiveExtension ?? r.Entry.LiteralExtension);

            foreach (PlacedFile other in clientFiles)
            {
                if (ReferenceEquals(other, self))
                    continue;

                // ...nor can it win an extension contest (see PlacedFile.Excluded).
                if (other.Excluded || other.Superseded)
                    continue;

                EnableResolution o = other.Resolution;

                if (o == null || o.Entry == null || o.NoPatternMatch)
                    continue;

                if (!string.Equals(RowKey(o), rowKey, StringComparison.OrdinalIgnoreCase))
                    continue;

                string otherName = Path.GetFileName(other.Path);
                string otherExt = Path.GetExtension(otherName);

                // Only an extension contest. Two genuinely different files that both legitimately
                // match one wildcarded pattern (recurring dated files) share an extension and must
                // BOTH be kept - the 2026-08-25 round verified exactly that, and it must not
                // regress here.
                if (ExtensionsEquivalent(myExt, otherExt))
                    continue;

                int otherRank =
                    ExtensionRank(cfg, otherExt, o.Entry.EffectiveExtension ?? o.Entry.LiteralExtension);

                // An exact structural match always outranks a fuzzy-only one, mirroring
                // PatternRowLockRegistry.IsStrictlyBetter so the two cannot disagree.
                if (o.IsExactMatch != r.IsExactMatch)
                {
                    if (!o.IsExactMatch)
                        continue;

                    return Loser(system, client, enable, yearMonth, name, file, otherName, otherExt);
                }

                if (otherRank < myRank)
                    return Loser(system, client, enable, yearMonth, name, file, otherName, otherExt);
            }

            // ---------------------------------------------------------------------------------
            // A WEAK match on a row another file fits better (2026-10-14, notes/enableless.md) -
            // the same rule PatternRowLockRegistry applies during the scan, applied here to the
            // whole client at once so the result no longer depends on which file the parallel
            // walk happened to reach first. See Reason.LostToBetterRowMatch.
            //
            // Only a file BELOW the threshold can lose this way. A file that qualifies on its own
            // (exact, or at/above fileEnableMatchThresholdPercent) is never removed for scoring
            // below a sibling - the 2026-08-25 rule (SELF REGIONAL HARMONY's " C" variants).
            // Extension contests are settled above; this compares like with like only.
            // ---------------------------------------------------------------------------------
            double threshold = cfg.FileEnableMatchThresholdPercent;

            if (!r.IsExactMatch && r.Score < threshold - 0.0001)
            {
                foreach (PlacedFile other in clientFiles)
                {
                    if (ReferenceEquals(other, self) || other.Excluded || other.Superseded)
                        continue;

                    EnableResolution o = other.Resolution;

                    if (o == null || o.Entry == null || o.NoPatternMatch)
                        continue;

                    if (!string.Equals(RowKey(o), rowKey, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string otherName = Path.GetFileName(other.Path);

                    if (!ExtensionsEquivalent(myExt, Path.GetExtension(otherName)))
                        continue;

                    // A pre-minYear leftover is itself on its way out (StaleBelowMinYear) and must
                    // not take an in-window file down with it.
                    int otherYear = YearOf(other.YearMonth);

                    if (cfg.MinYear > 0 && otherYear > 0 && otherYear < cfg.MinYear)
                        continue;

                    bool otherQualifies =
                        o.IsExactMatch || o.Score >= threshold - 0.0001;

                    if (otherQualifies || o.Score > r.Score + 0.0001)
                    {
                        return new Finding
                        {
                            System = system,
                            Client = client,
                            Enable = enable,
                            YearMonth = yearMonth,
                            FileName = name,
                            FullPath = file,
                            Why = Reason.LostToBetterRowMatch,
                            Detail =
                                string.Format(
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    "it matches its pattern row only {0:F0}% (below the {1:F0}% "
                                    + "threshold) and '{2}' fits the same row better ({3})",
                                    r.Score,
                                    threshold,
                                    otherName,
                                    o.IsExactMatch
                                        ? "exact match"
                                        : string.Format(
                                            System.Globalization.CultureInfo.InvariantCulture,
                                            "{0:F0}%", o.Score))
                        };
                    }
                }
            }

            // Correctly placed as far as placement goes - the caller carries on to the validator.
            return null;
        }

        /// <summary>
        /// Re-resolves the file from its SOURCE folder - the same path, name and catalog the live
        /// scan uses - and returns a MOVE when that now says, confidently, that it belongs to a
        /// different client of the same system. See Reason.WrongClient.
        ///
        /// Deliberately conservative: no traceable source, a source outside every configured root,
        /// a different system, or anything short of an exact match / a score at or above
        /// fileEnableMatchThresholdPercent leaves the file exactly where it is. Moving (rather than
        /// deleting and waiting for the scan) keeps the file even when its source has since been
        /// removed from the share, and the same run's Inventory pass registers it at its new home.
        /// </summary>
        private static Finding DecideClient(
            Config cfg,
            FileListCatalog catalog,
            string system,
            string client,
            string clientDir,
            PlacedFile self)
        {
            if (catalog == null || string.IsNullOrWhiteSpace(self.SourcePath))
                return null;

            string sourceSystem;
            string[] dirSegs;

            if (!TrySourceContext(cfg, catalog, self.SourcePath, out sourceSystem, out dirSegs))
                return null;

            if (!string.Equals(sourceSystem, system, StringComparison.OrdinalIgnoreCase))
                return null;

            EnableResolution rs;

            try
            {
                rs = catalog.PreviewEnable(dirSegs, sourceSystem, Path.GetFileName(self.SourcePath));
            }
            catch
            {
                return null;
            }

            if (rs == null || rs.Entry == null || rs.NoPatternMatch)
                return null;

            if (!rs.IsExactMatch && rs.Score < cfg.FileEnableMatchThresholdPercent - 0.0001)
                return null;

            if (PatternMatcher.IsBlankOrNotApplicable(rs.Entry.Enable))
                return null;

            string expectedClient =
                Classifier.SafeName(
                    string.IsNullOrWhiteSpace(rs.ResolvedClientFolder)
                        ? rs.Entry.ClientFolder
                        : rs.ResolvedClientFolder);

            if (string.Equals(
                    System.Text.RegularExpressions.Regex.Replace(expectedClient, "\\s+", " ").Trim(),
                    System.Text.RegularExpressions.Regex.Replace(client ?? "", "\\s+", " ").Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string systemDir = Path.GetDirectoryName(clientDir);

            if (string.IsNullOrEmpty(systemDir))
                return null;

            string name = Path.GetFileName(self.Path);

            string moveTo =
                Path.Combine(
                    systemDir,
                    expectedClient,
                    Classifier.SafeName(rs.Entry.Enable.Trim()),
                    self.YearMonth,
                    name);

            return new Finding
            {
                System = system,
                Client = client,
                Enable = self.Enable,
                YearMonth = self.YearMonth,
                FileName = name,
                FullPath = self.Path,
                MoveTo = moveTo,
                Why = Reason.WrongClient,
                Detail =
                    "its source '" + self.SourcePath + "' belongs to client '" + expectedClient
                    + "' (enable '" + rs.Entry.Enable.Trim() + "', "
                    + (rs.IsExactMatch
                        ? "exact match"
                        : rs.Score.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + "%")
                    + ") under the current rules, not '" + client + "'"
            };
        }

        /// <summary>
        /// The source file's system and folder segments relative to its configured source root -
        /// exactly what Scanner hands the catalog - or false when it is under no configured root.
        /// </summary>
        private static bool TrySourceContext(
            Config cfg,
            FileListCatalog catalog,
            string sourcePath,
            out string system,
            out string[] dirSegs)
        {
            system = null;
            dirSegs = null;

            foreach (SourceSpec s in cfg.Sources)
            {
                string root = (s.Path ?? "").TrimEnd('\\', '/');

                if (root.Length == 0 ||
                    !sourcePath.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] segs =
                    sourcePath.Substring(root.Length + 1)
                        .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

                if (segs.Length < 2)
                    return false;

                dirSegs = segs.Take(segs.Length - 1).ToArray();
                system = s.System ?? catalog.ResolveSystem(dirSegs);

                return system != null;
            }

            return false;
        }

        /// <summary>
        /// normalized path -&gt; source path, from inventory.csv (the append-only record of every
        /// copy; last row for a path wins). Only paths under the normalized tree are kept, so memory
        /// is bounded by what is actually placed.
        /// </summary>
        private static Dictionary<string, string> LoadSourceMap(
            Config cfg,
            Logger log,
            string organizedRoot)
        {
            Dictionary<string, string> map =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string path =
                string.IsNullOrWhiteSpace(cfg.InventoryCsvPath)
                    ? Path.Combine(cfg.OutputRoot, "inventory.csv")
                    : cfg.InventoryCsvPath.Trim();

            string prefix =
                organizedRoot.TrimEnd('\\', '/') + "\\";

            try
            {
                if (!File.Exists(path))
                    return map;

                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                                      FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(fs))
                {
                    reader.ReadLine();

                    string line;

                    while ((line = reader.ReadLine()) != null)
                    {
                        string[] cells = NormalizedSourceRegistry.SplitCsvLine(line);

                        if (cells.Length < 14)
                            continue;

                        string normalized = (cells[13] ?? "").Trim();
                        string source = (cells[12] ?? "").Trim();

                        if (normalized.Length == 0 || source.Length == 0 ||
                            !normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        map[normalized] = source;
                    }
                }
            }
            catch (Exception ex)
            {
                log.Log("RECONCILE : could not read inventory.csv for source paths (" + ex.Message
                        + ") - the wrong-client check is skipped this run.");
            }

            return map;
        }

        private static Finding Loser(
            string system, string client, string enable, string yearMonth,
            string name, string file, string winnerName, string winnerExt)
        {
            return new Finding
            {
                System = system,
                Client = client,
                Enable = enable,
                YearMonth = yearMonth,
                FileName = name,
                FullPath = file,
                Why = Reason.LostExtensionCompetition,
                Detail =
                    "its pattern row is already satisfied by the higher-priority '" + winnerExt
                    + "' file '" + winnerName + "'"
            };
        }

        internal static string RowKey(EnableResolution r)
        {
            return (r.Entry.System ?? "") + "|" + (r.Entry.ClientFolder ?? "") + "|"
                   + (r.Entry.Enable ?? "") + "|" + (r.Entry.FilePattern ?? "");
        }

        /// <summary>
        /// LOWER is better. The row's own (or inherited - see FileEntry.EffectiveExtension)
        /// extension ranks best, then the configured duplicateExtensionPriorityOrder, which the
        /// user's rule fixes as .txt, then .csv, then the rest. Identical ordering to
        /// PatternRowLockRegistry.ExtensionRank, deliberately, so both agree.
        /// </summary>
        private static int ExtensionRank(Config cfg, string ext, string rowExtension)
        {
            if (string.IsNullOrEmpty(ext))
                return int.MaxValue;

            if (!string.IsNullOrEmpty(rowExtension) && ExtensionsEquivalent(rowExtension, ext))
                return -1;

            List<string> order = cfg.DuplicateExtensionPriorityOrder;

            if (order != null)
            {
                for (int i = 0; i < order.Count; i++)
                {
                    if (string.Equals(order[i], ext, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            return int.MaxValue;
        }

        /// <summary>
        /// The normalized root, matching how Scanner and the rest of the Snowflake half resolve it.
        /// </summary>
        private static string NormalizedRootOf(Config cfg)
        {
            return string.IsNullOrWhiteSpace(cfg.NormalizedRoot)
                ? Path.Combine(cfg.OutputRoot, "organized")
                : cfg.NormalizedRoot;
        }

        /// <summary>
        /// Re-roots a path from one tree to the other, preserving everything below the root -
        /// the exact inverse of PathHelper.BuildQuarantinePath. Returns null when the path is not
        /// under <paramref name="fromRoot"/>, so a caller can decline rather than guess.
        /// </summary>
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

        private static bool ExtensionsEquivalent(string a, string b)
        {
            return PatternMatcher.ExtensionsEquivalentPublic(a, b);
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

        internal static string ReportFolder(Config cfg)
        {
            string folder =
                string.IsNullOrWhiteSpace(cfg.MisplacedFilesPath)
                    ? cfg.OutputRoot
                    : (Path.GetDirectoryName(cfg.MisplacedFilesPath.Trim()) ?? cfg.OutputRoot);

            try { Directory.CreateDirectory(folder); }
            catch { }

            return folder;
        }

        private static void WriteReport(List<Finding> findings, string path, Logger log)
        {
            try
            {
                StringBuilder sb = new StringBuilder();

                sb.AppendLine("System,Client,Enable,YearMonth,FileName,Tree,Reason,Detail,FullPath");

                foreach (Finding f in findings)
                {
                    sb.Append(Csv(f.System)).Append(',');
                    sb.Append(Csv(f.Client)).Append(',');
                    sb.Append(Csv(f.Enable)).Append(',');
                    sb.Append(Csv(f.YearMonth)).Append(',');
                    sb.Append(Csv(f.FileName)).Append(',');
                    sb.Append(Csv(f.FromQuarantine ? "quarantine" : "normalized")).Append(',');
                    sb.Append(Csv(Describe(f.Why))).Append(',');
                    sb.Append(Csv(f.Detail)).Append(',');
                    sb.Append(Csv(f.FullPath)).AppendLine();
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                log.Log("RECONCILE : report written to " + path);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write the reconciliation report : " + ex.Message);
            }
        }

        /// <summary>
        /// DELETE statements for the affected FILE_BATCH_DETAIL rows.
        ///
        /// The FILE_STATUS guard is the important part: a row for something that was genuinely
        /// uploaded and archived is an audit trail and must survive even if the file's placement
        /// would be judged differently today. Those files are not in these trees any more anyway
        /// (they moved to ArchiveRoot/ArchiveRejectRoot), so the guard is belt-and-braces - which is
        /// the right posture for a generated DELETE.
        /// </summary>
        private static void WriteSql(Config cfg, List<Finding> findings, string path, Logger log)
        {
            try
            {
                StringBuilder sb = new StringBuilder();

                sb.AppendLine("-- Clears FILE_BATCH_DETAIL rows for files removed by RECONCILE PLACEMENT,");
                sb.AppendLine("-- so the same run re-registers them from scratch in the right place.");
                sb.AppendLine("-- Rows for files already ARCHIVED/PURGED are deliberately left alone.");
                sb.AppendLine("-- A row for a file DELETED for not belonging is only cleared while it is");
                sb.AppendLine("-- still FILE_STATUS='NEW' and not APPROVED - i.e. nobody has acted on it.");
                sb.AppendLine();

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

                string detail = database + "." + schema + "." + cfg.DetailTable;

                foreach (Finding f in findings)
                {
                    string folder = Path.GetDirectoryName(f.FullPath) ?? "";

                    // A quarantined file's row still records where it came from in CURRENT_PATH and
                    // where it went in QUARANTINE_PATH, so both are matched.
                    string pathColumn = f.FromQuarantine ? "QUARANTINE_PATH" : "CURRENT_PATH";

                    sb.Append("DELETE FROM ").Append(detail);
                    sb.Append(" WHERE ORIGINAL_FILE_NAME = ").Append(Sql(f.FileName));
                    sb.Append(" AND ").Append(pathColumn).Append(" LIKE ").Append(Sql(folder + "%"));

                    if (UsesUntouchedQuarantineRule(f))
                    {
                        // Only a quarantined row nobody has acted on - the same rule
                        // FilterOutActedOnRows applies to the file, restated here (2026-11-19).
                        sb.Append(" AND ").Append(UntouchedQuarantineCondition);
                    }
                    else if (IsRemoval(f.Why))
                    {
                        // A file being REMOVED for not belonging is only removed while nobody has
                        // acted on its row (2026-09-10, notes/Cleansing_Issue.md). This is the
                        // same rule FilterOutActedOnRows applies to the file itself, restated in
                        // the SQL so it holds even when that query could not be run.
                        sb.Append(" AND FILE_STATUS = '")
                          .Append(StatusConstants.FileStatus.New)
                          .Append("' AND APPROVAL_STATUS <> '")
                          .Append(StatusConstants.ApprovalStatus.Approved)
                          .Append("'");

                        // The same "has it been through the pipeline before" guard
                        // FilterOutActedOnRows applies, restated in the SQL so it holds even when
                        // that query could not be run (2026-10-14): a revoked row and a row whose
                        // upload failed are both FILE_STATUS='NEW' again.
                        sb.Append(" AND STAGE_FILE_NAME IS NULL AND COALESCE(INGESTION_STATUS,'")
                          .Append(StatusConstants.IngestionStatus.NotStarted)
                          .Append("') = '")
                          .Append(StatusConstants.IngestionStatus.NotStarted)
                          .Append("'");
                    }
                    else
                    {
                        sb.Append(" AND FILE_STATUS NOT IN ('ARCHIVED','PURGED','REJECTED_ARCHIVED',"
                                  + "'REJECTED_PURGED','INPIPELINE')");
                    }

                    sb.AppendLine(";");
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                log.Log("RECONCILE : cleanup SQL written to " + path);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write the cleanup SQL : " + ex.Message);
            }
        }

        /// <summary>
        /// Removes the removed files' hashes from copied-hashes.txt. Not housekeeping: without it
        /// Scanner would hash the SOURCE file on this very run, find its hash already recorded, mark
        /// it SKIPPED_DUPLICATE and never copy it anywhere - so the file would be deleted from the
        /// wrong place and absent from the right one. Found the hard way on 2026-08-24.
        /// </summary>
        private static void PruneCopiedHashes(Config cfg, HashSet<string> hashes, Logger log)
        {
            if (hashes == null || hashes.Count == 0)
                return;

            string path =
                string.IsNullOrWhiteSpace(cfg.CopiedHashesPath)
                    ? Path.Combine(cfg.OutputRoot, "copied-hashes.txt")
                    : cfg.CopiedHashesPath.Trim();

            if (!File.Exists(path))
                return;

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

                log.Log("RECONCILE : pruned " + removed + " hash(es) from copied-hashes.txt so the "
                        + "removed files are re-copied on this run.");
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not prune copied-hashes.txt (" + ex.Message + ").");
                log.Log("WARNING : DELETE THIS FILE BY HAND before re-running, or the corrected "
                        + "files will be skipped as duplicates and never restored : " + path);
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

        private static IEnumerable<string> SafeDirsQuiet(string path)
        {
            try { return Directory.EnumerateDirectories(path); }
            catch { return new string[0]; }
        }

        private static IEnumerable<string> SafeFilesQuiet(string path)
        {
            try { return Directory.EnumerateFiles(path); }
            catch { return new string[0]; }
        }
    }
}
