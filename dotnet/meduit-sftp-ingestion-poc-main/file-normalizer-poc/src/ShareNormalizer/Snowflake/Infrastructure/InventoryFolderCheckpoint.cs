using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    /// <summary>
    /// Skip-ahead cache for the Inventory discovery pass. FileDiscoveryHelper walks and
    /// FileInventoryProcessor re-hashes the ENTIRE normalized tree on every single pass - not just
    /// what changed since the last one - so without this, run time grows with the ALL-TIME
    /// cumulative size of the normalized output, not with each run's new-file volume. For a job
    /// scheduled daily against a share that keeps accumulating output, that is unsustainable: every
    /// day gets slower forever, even if the source share's daily new-file volume stays flat.
    ///
    /// Once a YEAR-MONTH folder finishes an Inventory pass with every file accounted for and zero
    /// PROCESSING failures (exceptions - NOT the same as a file being auto-rejected/quarantined,
    /// which is a normal, successful outcome), its path and file count are recorded here. On a later
    /// pass, a folder whose CURRENT file count still matches the recorded one is skipped entirely
    /// (not re-hashed, not re-validated) - a cheap, self-correcting fingerprint: a new file arriving,
    /// or a file being moved out to quarantine, changes the folder's file count and therefore forces
    /// it to be reprocessed automatically.
    ///
    /// <b>Fingerprinted against the validation-affecting Config inputs (2026-08-10, see
    /// notes/Date_Check_Failure.md)</b> - it previously was NOT, unlike its scan-phase counterpart
    /// ScanFolderCache. This was a real bug, not just a theoretical gap: several successive rounds of
    /// fixes to the date-pattern/enable validation logic (DatePatternValidator/FileValidator) never
    /// actually took effect for a folder where EVERY file had been wrongly accepted as valid under
    /// an OLDER, buggier build - since none of those files were ever quarantined, the folder's file
    /// count never changed across any later run (even a full delete-and-rescan-from-scratch of the
    /// normalized/quarantine folders, since Scanner re-copies the identical set of source files every
    /// time), so it kept matching this checkpoint's stale "already fully processed" entry from
    /// BEFORE the fix, and was silently skipped forever after - the algorithm fix was correct but
    /// never got a chance to run against that folder's files again. A config-value fingerprint alone
    /// can't catch a pure C# ALGORITHM change (the config values here didn't necessarily change
    /// between rounds), so <see cref="ComputeFingerprint"/> also includes a hardcoded validation-
    /// logic version string that must be bumped by hand whenever DatePatternValidator/FileValidator's
    /// logic changes in a way that could alter which files are considered valid - this round bumps it
    /// unconditionally, which invalidates every existing checkpoint file immediately (a one-time,
    /// harmless full re-validation, exactly like a config change would trigger).
    ///
    /// This can never cause incorrect data - at worst, a stale/deleted/disabled/invalidated
    /// checkpoint just means a folder is (redundantly but harmlessly) reprocessed, since
    /// FileInventoryProcessor's own hash-based ExistsBatch check remains the real authority for what
    /// is or isn't already registered in Snowflake. This is the Inventory-phase equivalent of
    /// ScanCheckpoint (which does the same thing for the scanner's folder walk), same plain-text,
    /// append-only, crash-safe style.
    ///
    /// Unlike ScanCheckpoint, this file is NEVER deleted at the end of a clean run - it is a
    /// permanent cache meant to keep paying off across every future scheduled run, not just to
    /// survive one crash.
    /// </summary>
    internal sealed class InventoryFolderCheckpoint
    {
        private readonly bool _enabled;

        private readonly ConcurrentDictionary<string, int> _done =
            new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // The folder's FILE_BATCH_DETAIL row count as last seen by ReconcileAgainstSnowflake
        // (2026-11-12): RowsLegacy for a line written by an older build (no third field), RowsPending
        // for a folder checkpointed by this build and not counted yet, else the count. A count that
        // later DROPS means rows were deleted (a manual cleanup, a reconcile script) while the files
        // stayed on disk: the folder is reprocessed so they are registered again.
        private const int RowsLegacy = -2;
        private const int RowsPending = -1;

        private readonly ConcurrentDictionary<string, int> _rows =
            new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private AsyncFileAppender _appender;
        private bool _headerWritten;

        public InventoryFolderCheckpoint(string path, bool enabled, string fingerprint)
        {
            _enabled = enabled;

            if (!_enabled)
            {
                return;
            }

            string folder =
                Path.GetDirectoryName(path);

            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            if (File.Exists(path))
            {
                string[] lines = File.ReadAllLines(path);

                if (lines.Length == 0 || lines[0] != "FINGERPRINT=" + fingerprint)
                {
                    // Validation-affecting config (or the hardcoded algorithm version - see class
                    // remarks) changed since this cache was written, or the file predates
                    // fingerprinting - its entries can no longer be trusted, so discard outright
                    // rather than risk perpetuating a stale validation decision.
                    try { File.Delete(path); } catch { /* best-effort; worst case it gets ignored below */ }
                }
                else
                {
                    _headerWritten = true;

                    for (int i = 1; i < lines.Length; i++)
                    {
                        string line = lines[i];

                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        // Format: "<fileCount>|<folderPath>[|<detailRows>]" (a Windows path never
                        // holds '|'). A folder re-checkpointed after its count legitimately changed
                        // appears more than once - the LAST line for a given path wins, since this is
                        // a dictionary keyed by path, read in file (append) order. The third field
                        // (2026-11-12) is the folder's FILE_BATCH_DETAIL row count, "?" until counted;
                        // a line without it was written by an older build.
                        int rows = RowsLegacy;
                        int first = line.IndexOf('|');
                        int third = first < 0 ? -1 : line.IndexOf('|', first + 1);

                        if (third > 0)
                        {
                            string tail = line.Substring(third + 1);
                            int counted;

                            rows = int.TryParse(tail, out counted) && counted >= 0 ? counted : RowsPending;
                            line = line.Substring(0, third);
                        }

                        int separator =
                            line.IndexOf('|');

                        if (separator <= 0)
                        {
                            continue;
                        }

                        int count;

                        if (!int.TryParse(line.Substring(0, separator), out count))
                        {
                            continue;
                        }

                        string folderPath =
                            line.Substring(separator + 1);

                        _done[folderPath] = count;
                        _rows[folderPath] = rows;
                    }
                }
            }

            // Append when a valid, matching-fingerprint cache was loaded (preserves everything
            // already known); otherwise this is a fresh start (no file, or a stale one already
            // deleted above), so create fresh and write the header first.
            _appender =
                new AsyncFileAppender(path, _headerWritten);

            if (!_headerWritten)
            {
                _appender.WriteLine("FINGERPRINT=" + fingerprint);
                _headerWritten = true;
            }
        }

        public int KnownFolderCount
        {
            get { return _done.Count; }
        }

        /// <summary>
        /// Fingerprints every Config input that can change FileValidator's outcome, PLUS a hardcoded
        /// validation-logic version - see class remarks for why both are necessary. Any change to
        /// either invalidates the whole checkpoint.
        /// </summary>
        public static string ComputeFingerprint(Config cfg)
        {
            StringBuilder sb = new StringBuilder();

            sb.Append("minYear=").Append(cfg.MinYear).Append(';');
            sb.Append("dataExt=").Append(string.Join(",", cfg.DataExtensions)).Append(';');
            sb.Append("dateValidationYearSpan=").Append(cfg.DateValidationYearSpan).Append(';');

            // Bump this date whenever DatePatternValidator/FileValidator's validation ALGORITHM
            // changes in a way that could change which files are considered valid, OR whenever the
            // CRITERIA for what counts as "done" here changes - a config-value fingerprint alone
            // cannot detect a pure code change (see class remarks). Bumped 2026-08-12 for the
            // stale-duplicate-hash MarkFolderDoneIfClean fix (see notes/Date_Check_Failure_Reopen_Again.md).
            //
            // Bumped again 2026-08-20 (see notes/Missing_Run4.md): FileInventoryProcessor.
            // FlushDetailBuffer/DetailRepository.InsertBatchTransaction previously let a chunk INSERT
            // failure throw uncaught, which (depending on Parallel.ForEach scheduling timing in
            // InventoryExecutionEngine, itself uncaught) could leave SOME of a client's year-month
            // folders marked "done" via MarkFolderDoneIfClean with their FULL on-disk file count
            // recorded, even though not every one of those files actually has a FILE_BATCH_DETAIL
            // row - confirmed directly: SOUTHCOAST's folders sat in inventory-checkpoint.txt as
            // "done" with unchanged counts across two full reruns of the ALREADY-FIXED build, with
            // zero insert failures logged either time, because the fix was never even reached for
            // those folders - IsFolderUnchanged kept trusting the stale, PRE-FIX "done" entries.
            // Every existing checkpoint entry may have been written under the old, looser criteria
            // (a folder considered "done" without every one of its files actually confirmed
            // inserted), so this bump forces the same one-time full re-evaluation as the 2026-08-12
            // entry did, this time specifically to let the FlushDetailBuffer/InsertBatchTransaction
            // fix from that same round actually get a chance to run against every folder it should.
            //
            // Bumped again 2026-08-21 (see notes/Missing_Run5.md) - found the REAL, structural cause
            // of files staying permanently missing from FILE_BATCH_DETAIL across many consecutive
            // full reruns with zero WARNING/ERROR ever logged for them:
            // DetailRepository.ExistsBatch/DetailExistsBatch (and the in-memory DuplicateCache in
            // ClientInventoryProcessor, shared across EVERY client processed in the same Inventory
            // pass) matched by FILE_HASH alone, with no FOLDER_ID scoping - unlike the singular
            // DetailExists/GetDetailId, which were already correctly folder-scoped. A file that is
            // byte-for-byte identical to a file already registered under a DIFFERENT client/folder
            // (template/boilerplate reports, zero-byte placeholder files, etc.) was treated as an
            // already-existing duplicate of THIS folder's file and silently, permanently skipped -
            // never inserted, no failure counted, folder still checkpointed "done". Every existing
            // checkpoint entry may have been written while this bug was masking a genuinely missing
            // file behind a "clean" (FailedFiles=0, SuspectDuplicateFiles=0) folder, so this bump
            // forces the same one-time full re-evaluation as the two entries above.
            //
            // Bumped again 2026-08-22 (see notes/Detail_Table_Missing_Entry.md) for three combined
            // fixes from the same round: (1) HeaderRepository/FolderRepository/DetailRepository now
            // lock on the shared per-client Executor for every call, closing a genuine unguarded
            // concurrent-connection-sharing race (SnowflakeRepositoryContext's own doc comment already
            // said all four repositories share one executor instance, but only the batch insert path
            // ever actually locked on it) that could silently corrupt or lose whichever statement lost
            // the race, with zero exception logged - a folder processed under this bug could have been
            // checkpointed "done" while quietly missing/wrong data; (2) a file whose content changes
            // between scans (same folder+filename, different hash) is now detected and UPDATEd in
            // place instead of silently producing a second, duplicate DETAIL row (the exact case
            // reported: two AUTO_REJECTED rows for the same DI.TXT path, only FILE_HASH different);
            // (3) InventoryService now reconciles this checkpoint against Snowflake's actual current
            // HEADER/FOLDER state before every Discovery pass (see
            // InventoryFolderCheckpoint.ReconcileAgainstSnowflake), independent of this fingerprint,
            // for the case where a client/folder row is deleted from Snowflake after being
            // checkpointed. This bump forces a one-time full re-evaluation of every already-
            // checkpointed folder so fixes (1) and (2) get a chance to run against anything already
            // marked "done" under the old, unlocked/duplicate-prone build - fix (3) does not depend on
            // this bump at all, it runs unconditionally every pass.
            //
            // KNOWN REMAINING LIMITATION, not fixed by fix (2) or this bump: IsFolderUnchanged only
            // ever compares a folder's TOTAL FILE COUNT, never individual file hashes - so a file
            // whose content changes WITHOUT the folder's total file count also changing (no file
            // added or removed in the same folder since the last checkpoint) will NOT cause the
            // folder to be rediscovered at all, meaning HandleRevisedFile never gets a chance to run
            // for it until something else invalidates the checkpoint (a fingerprint bump, a count
            // change, or checkpointing being off). Detecting a same-count content change would require
            // hashing every file on every pass, which is exactly the cost this checkpoint exists to
            // avoid - this is a real, currently-accepted trade-off, not an oversight, and is called
            // out here so a future round doesn't have to re-discover it from scratch.
            //
            // Bumped again 2026-08-23 (see notes/Missing_Run8.md) - ClientInventoryProcessor.
            // MarkFolderDoneIfClean no longer computes the checkpointed count via a fresh, post-hoc
            // Directory.GetFiles() read (which a CONCURRENTLY-scanning source could inflate mid-pass,
            // silently checkpointing a folder "done" at a count higher than what was actually
            // discovered/validated/inserted - confirmed directly: client 002598_FEMA's 2026_03 folder
            // was discovered ONCE at FILES=1083, yet checkpointed at 5174, and ~5163 of its files were
            // genuinely missing from FILE_BATCH_DETAIL despite being present on disk, with zero
            // errors anywhere). It now uses yearMonth.TotalFiles - yearMonth.QuarantinedFiles instead -
            // purely in-memory counters from what THIS pass actually processed, immune to a concurrent
            // Scanner thread still writing into the same folder. Every existing checkpoint entry may
            // have been written under the old, race-prone fresh-read logic, so this bump forces the
            // same one-time full re-evaluation the prior bumps already established the process for.
            //
            // Bumped again 2026-08-24 (see notes/Fuzzy_Improvised.md) - FileValidator.Validate's
            // extension check was case-SENSITIVE (List<string>.Contains, ordinal) against
            // file.Extension.ToLower(), so a dataExtensions entry typed in mixed/upper case (the real
            // conf's ".MTRO") could NEVER match and every such file was quarantined as "Unsupported
            // extension" regardless of content - now case-insensitive, matching
            // Classifier.IsAllowedExtension. A folder already checkpointed "done" may have had files
            // wrongly quarantined under the old bug, so this forces the same one-time full
            // re-evaluation the prior bumps already established the process for.
            //
            // Bumped again 2026-09-02 (see notes/Quarantine_Issues.md) - three separate changes to
            // what Validate() decides, each of which can flip a file that an older build
            // quarantined: (1) the narrow business-year window is no longer applied to unambiguous
            // date shapes (a separator-bearing date, or a digit run that IS the date), so a
            // correctly-dated file a year or two older than MinYear is accepted; (2) a 0-byte file
            // is no longer quarantined by default; (3) the extension check now honours the workbook
            // the same way Scanner does, so an extensionless file a pattern row expects is accepted.
            sb.Append("validationLogicVersion=2026-09-02;");

            // Included so FLIPPING this setting later also invalidates the cache - the version
            // string above only covers THIS round's code change, and a pure config change is
            // exactly what a fingerprint is for.
            sb.Append("quarantineEmptyFiles=").Append(cfg.QuarantineEmptyFiles).Append(';');

            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash =
                    sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));

                return BitConverter.ToString(hash).Replace("-", "");
            }
        }

        /// <summary>
        /// True when this folder was already fully registered with exactly this many files present -
        /// safe to skip re-hashing its contents this pass.
        /// </summary>
        public bool IsFolderUnchanged(string folderPath, int fileCount)
        {
            if (!_enabled)
            {
                return false;
            }

            int recorded;

            return
                _done.TryGetValue(folderPath, out recorded) &&
                recorded == fileCount;
        }

        /// <summary>
        /// Records that this folder finished an Inventory pass with zero failures at this file
        /// count - safe to skip next time, as long as the count still matches. Handed off to a
        /// background writer thread (see AsyncFileAppender) so a stalled write can never block a
        /// client-processing thread; safe to call from many of those at once.
        /// </summary>
        public void MarkFolderDone(string folderPath, int fileCount)
        {
            if (!_enabled)
            {
                return;
            }

            _done[folderPath] = fileCount;
            _rows[folderPath] = RowsPending;

            _appender.WriteLine(fileCount + "|" + folderPath + "|?");
        }

        /// <summary>
        /// Reconciliation against Snowflake's ACTUAL current state, run once at the start of every
        /// Inventory pass (2026-08-21, see notes/Detail_Table_Missing_Entry.md). Everything else this
        /// class does assumes Snowflake only ever grows monotonically relative to what's checkpointed
        /// "done" - true for normal operation, but false the moment a HEADER or FOLDER row is deleted
        /// (by accident, a manual cleanup, or anything else) after its folder was already checkpointed:
        /// neither the local disk state (unchanged) nor this checkpoint's own config/algorithm
        /// fingerprint (unrelated to what Snowflake currently contains) would ever notice, so
        /// IsFolderUnchanged keeps trusting the stale "done" entry forever, and Discovery never
        /// revisits that folder - confirmed directly: a client whose HEADER row was manually deleted
        /// stayed completely absent from Snowflake across multiple full reruns of an already-correct
        /// build, because nothing ever told the checkpoint its "done" folders for that client were no
        /// longer backed by anything in Snowflake.
        ///
        /// Invalidating means removing the in-memory "done" entry AND persisting an unmatchable
        /// sentinel count (-1, which no real Directory.GetFiles() count could ever equal) so the
        /// invalidation survives a restart even if this exact run does not get far enough to
        /// re-checkpoint the folder with a fresh, real count - the checkpoint file is append-only, and
        /// "the LAST line for a given path wins" (see class remarks / constructor), so this sentinel
        /// line correctly relegates the earlier "done" line to irrelevant history once a fresh,
        /// legitimate MarkFolderDone eventually supersedes it again.
        /// </summary>
        public void ReconcileAgainstSnowflake(
            HashSet<string> liveClientKeys,
            HashSet<string> liveYearMonthFolderPaths,
            string normalizedRoot,
            Logger logger)
        {
            ReconcileAgainstSnowflake(liveClientKeys, liveYearMonthFolderPaths, null, normalizedRoot, logger);
        }

        /// <summary>
        /// As above, and also against each folder's FILE_BATCH_DETAIL row count (2026-11-12). The
        /// header/folder check could not see a DETAIL row deleted on its own: the folder and client
        /// rows stayed, the file stayed on disk with the same count, so the folder was skipped forever
        /// and the file never reached File review again (MCD2_ENT_ALLERGY_SPECIALISTS_290104 BCSNB2
        /// 2024_11 on PROD: its only row was deleted after it had been auto-rejected). A folder is
        /// reprocessed when its row count drops below the count last seen; a line from an older build,
        /// which never recorded one, when the folder holds fewer rows than files (once: the folder is
        /// then checkpointed with a count). A row count that never drops - a file skipped as a
        /// duplicate of another folder's file holds no row of its own - never reprocesses a folder twice.
        /// </summary>
        public void ReconcileAgainstSnowflake(
            HashSet<string> liveClientKeys,
            HashSet<string> liveYearMonthFolderPaths,
            IDictionary<string, int> detailRowsByFolder,
            string normalizedRoot,
            Logger logger)
        {
            if (!_enabled)
            {
                return;
            }

            int invalidatedCount = 0;

            foreach (string folderPath in new List<string>(_done.Keys))
            {
                bool stillLive = true;

                if (liveYearMonthFolderPaths != null &&
                    !liveYearMonthFolderPaths.Contains(folderPath))
                {
                    stillLive = false;
                }

                if (stillLive &&
                    liveClientKeys != null)
                {
                    string clientKey =
                        DeriveClientKey(folderPath, normalizedRoot);

                    if (clientKey != null &&
                        !liveClientKeys.Contains(clientKey))
                    {
                        stillLive = false;
                    }
                }

                string why = "no longer backed by Snowflake";
                int now;

                if (stillLive &&
                    detailRowsByFolder != null &&
                    detailRowsByFolder.TryGetValue(folderPath, out now))
                {
                    int files;
                    int seen;

                    _done.TryGetValue(folderPath, out files);

                    if (!_rows.TryGetValue(folderPath, out seen))
                    {
                        seen = RowsLegacy;
                    }

                    if ((seen == RowsLegacy && now < files) || (seen >= 0 && now < seen))
                    {
                        stillLive = false;
                        why = "its FILE_BATCH_DETAIL rows dropped to " + now.ToString(CultureInfo.InvariantCulture)
                              + " (" + (seen >= 0 ? seen.ToString(CultureInfo.InvariantCulture) + " before" : files.ToString(CultureInfo.InvariantCulture) + " files on disk")
                              + "): rows were deleted";
                    }
                    else if (seen != now)
                    {
                        _rows[folderPath] = now;
                        _appender.WriteLine(files.ToString(CultureInfo.InvariantCulture) + "|" + folderPath + "|" + now.ToString(CultureInfo.InvariantCulture));
                    }
                }

                if (!stillLive)
                {
                    int discard;
                    _done.TryRemove(folderPath, out discard);
                    _rows.TryRemove(folderPath, out discard);

                    _appender.WriteLine("-1|" + folderPath);

                    invalidatedCount++;

                    if (logger != null)
                    {
                        logger.Log(
                            "CHECKPOINT INVALIDATED (" + why + ") : " + folderPath);
                    }
                }
            }

            if (logger != null &&
                invalidatedCount > 0)
            {
                logger.Log(
                    "Checkpoint reconciliation : " + invalidatedCount
                    + " folder(s) invalidated - their client/folder record or file rows are missing from Snowflake "
                    + "and they will be fully rediscovered and reprocessed this run.");
            }
        }

        /// <summary>
        /// Derives "SYSTEM|CLIENTNAME" from a checkpointed year-month folder path, the same way
        /// FileDiscoveryHelper.Discover() derives System/ClientName from disk (first two path segments
        /// under NormalizedRoot) - independent of whether that client's folders have an Enable level
        /// or not, since only the first two segments are needed here.
        /// </summary>
        private static string DeriveClientKey(string folderPath, string normalizedRoot)
        {
            if (string.IsNullOrEmpty(normalizedRoot) ||
                folderPath.Length <= normalizedRoot.Length ||
                folderPath.IndexOf(normalizedRoot, StringComparison.OrdinalIgnoreCase) != 0)
            {
                return null;
            }

            string relative =
                folderPath.Substring(normalizedRoot.Length)
                    .Trim('\\', '/');

            string[] parts =
                relative.Split(
                    new[] { '\\', '/' },
                    StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2)
            {
                return null;
            }

            return parts[0].ToUpperInvariant() + "|" + parts[1].ToUpperInvariant();
        }
    }
}
