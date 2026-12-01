using Meduit.ShareNormalizer;
using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    internal sealed class FileInventoryProcessor
    {
        private readonly InventoryExecutionContext _context;

        public FileInventoryProcessor(
    InventoryExecutionContext context)
        {
            _context = context;
        }

        /// <summary>
        /// _context.DuplicateCache is ONE dictionary shared across every client/folder processed in
        /// the same Inventory pass (see ClientInventoryProcessor - it is created once, before the
        /// Parallel.ForEach over all clients). Keying it by hash ALONE (as it did before 2026-08-21,
        /// see notes/Missing_Run5.md) meant a file in one client's folder could permanently mask a
        /// byte-for-byte identical file living under a completely different client/folder - the
        /// second file would see AlreadyExists=true and be silently skipped forever, with zero error
        /// logged, and its folder still checkpointed "done". FILE_BATCH_DETAIL rows are actually
        /// scoped by (FOLDER_ID, FILE_HASH), not FILE_HASH alone (see DetailExists/GetDetailId,
        /// which were already correctly folder-scoped) - this key now matches that.
        /// </summary>
        /// <remarks>
        /// The FILENAME is folded in for EMPTY files (2026-09-02, notes/Quarantine_Issues.md).
        /// Every 0-byte file on earth has the same SHA-256, so hash is not an identity for them at
        /// all: SOUTHWEST MISSISSIPPI's SMRMCWD\2026_01 folder holds six DIFFERENT empty withdrawal
        /// files, and under a hash-only key the first one to be processed masked the other five as
        /// duplicates - they were silently skipped with no error and the folder still checkpointed
        /// "done", so five real files would have had no FILE_BATCH_DETAIL row, permanently. This
        /// mattered the moment empty files stopped being quarantined (see
        /// Config.QuarantineEmptyFiles); before that they never reached the insert path to collide.
        /// Same reasoning Scanner already applies to its own content dedup (2026-08-24): dedup exists to
        /// avoid re-handling identical CONTENT, and an empty file has none.
        /// </remarks>
        private static string DuplicateCacheKey(
            long folderId,
            string fileHash,
            string fileName)
        {
            return IsEmptyFileHash(fileHash)
                ? folderId + "|" + fileHash + "|" + (fileName ?? "")
                : folderId + "|" + fileHash;
        }

        /// <summary>
        /// True for a 0-byte file (taken out of this folder's work), deleting it from the normalized
        /// tree when it lies under this server's roots. A file that cannot be read is left in the work
        /// so its failure is reported the usual way.
        /// </summary>
        private bool IsEmptyCopyRemoved(FileInfo file)
        {
            try
            {
                file.Refresh();

                if (!file.Exists || file.Length != 0)
                    return false;

                if (PathHelper.IsUnderServerRoot(_context.Config, file.FullName))
                {
                    File.Delete(LongPath.ToLongPathSafe(file.FullName));

                    _context.Logger.Log("EMPTY FILE : not registered, removed the 0-byte copy '" + file.FullName + "'");

                    PathHelper.DeleteFolderIfEmpty(file.FullName, _context.Logger);
                }
                else
                {
                    _context.Logger.Log("EMPTY FILE : not registered '" + file.FullName + "'");
                }

                return true;
            }
            catch (Exception ex)
            {
                _context.Logger.Log("EMPTY FILE : skipped '" + file.FullName + "' (could not remove it: " + ex.Message + ")");

                return true;
            }
        }

        /// <summary>SHA-256 of zero bytes - the hash every empty file shares.</summary>
        private const string EmptyFileSha256 =
            "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855";

        private static bool IsEmptyFileHash(string fileHash)
        {
            return string.Equals(fileHash, EmptyFileSha256, StringComparison.OrdinalIgnoreCase);
        }


        // Hashes every file exactly once for this folder (the result is reused by ProcessSingleFile
        // below via the returned path->hash map) - this used to be computed here AND again in
        // ProcessSingleFile, hashing the same file's bytes twice on every call.
        //
        // Now consults InventoryFileHashCache before doing a full-content SHA-256 read (2026-08-23,
        // see notes/Fuzzy_Match_Enhance.md) - confirmed as the single largest measured cost in a real
        // 12h44m production run (74,830 "Duplicate skipped" files in one run's log, each one a full
        // re-hash over the UNC share purely to re-derive a hash that was already known and already
        // confirmed registered). A file whose (LastWriteTimeUtc, Length) still match what was cached
        // reuses that hash directly - a file that genuinely changed has a different mtime/length and
        // is still hashed fresh exactly as before, so this cannot mask a real content change.
        private ConcurrentDictionary<string, string> GetHashes(
    List<FileInfo> files)
        {
            ConcurrentDictionary<string, string> hashesByPath =
                new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Bounded to InventoryFileThreads (previously unbounded, i.e. the .NET default thread-
            // pool heuristic) - this runs NESTED inside the already-parallel per-client
            // Parallel.ForEach (InventoryFolderThreads workers), so leaving it uncapped meant every
            // one of those outer workers could spawn its own unbounded inner parallel hash loop at
            // the same time, oversubscribing the thread pool instead of respecting the same knob
            // used everywhere else for this exact kind of tuning. See notes/Speed_Improvement.md.
            Parallel.ForEach(
                files,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism =
                        Math.Max(2, _context.Config.InventoryFileThreads)
                },
                file =>
                {
                    string cachedHash =
                        _context.HashCache == null
                            ? null
                            : _context.HashCache.TryGetHash(
                                file.FullName,
                                file.LastWriteTimeUtc,
                                file.Length);

                    if (cachedHash != null)
                    {
                        hashesByPath[file.FullName] = cachedHash;

                        return;
                    }

                    string freshHash =
                        HashUtil.Sha256File(
                            file.FullName);

                    hashesByPath[file.FullName] = freshHash;

                    if (_context.HashCache != null)
                    {
                        _context.HashCache.Store(
                            file.FullName,
                            file.LastWriteTimeUtc,
                            file.Length,
                            freshHash);
                    }
                });

            return hashesByPath;
        }


        private DetailRecord BuildDetailRecord(
YearMonthInventoryContext context,
FileInfo file,
ValidationResult validation)
        {
            DetailRecord detail =
                new DetailRecord();

            detail.FolderId =
                context.FolderId;

            detail.OriginalFileName =
                file.Name;

            detail.CurrentFileName =
                file.Name;

            detail.FileExtension =
                file.Extension;

            detail.FileType =
                file.Extension
                    .TrimStart('.')
                    .ToUpperInvariant();

            detail.OriginalPath =
                file.FullName;

            detail.CurrentPath =
                file.FullName;

            detail.QuarantinePath = "";

            detail.StagePath = "";

            detail.ArchivePath = "";

            detail.FileSizeKb =
            Math.Round(
                (decimal)file.Length / 1024M,
                2);

            detail.LastModified =
                file.LastWriteTime;

            detail.FileHash = "";

            detail.DatePattern =
                validation.DatePattern;

            detail.ValidDateFlag =
                validation.IsValid ? "Y" : "N";

            detail.ValidationMessage =
                validation.Message;

            detail.FileStatus =
                StatusConstants.FileStatus.New;

            detail.AutoRejectFlag = "N";

            detail.RenameRequiredFlag = "N";

            detail.RenameStatus =
                StatusConstants.RenameStatus.NotRequired;

            detail.ApprovalStatus =
                StatusConstants.ApprovalStatus.Pending;

            detail.IngestionStatus =
                StatusConstants.IngestionStatus.NotStarted;

            detail.RowCount = 0;

            detail.ErrorMessage = "";

            return detail;
        }

        private void HandleValidFile(
    YearMonthInventoryContext context,
    InventoryWorkItem work,
    ConcurrentDetailBuffer folderBuffer)
        {
            work.Detail.FileStatus =
                StatusConstants.FileStatus.New;

            work.Detail.ApprovalStatus =
                StatusConstants.ApprovalStatus.Pending;

            work.Detail.AutoRejectFlag =
                "N";

            work.Detail.RenameRequiredFlag =
                "N";

            work.Detail.RenameStatus =
                StatusConstants.RenameStatus.NotRequired;

            folderBuffer.Add(work);

            _context.DuplicateCache.TryAdd(
                DuplicateCacheKey(context.FolderId, work.FileHash, work.Detail.OriginalFileName),
                true);

            lock (_context.ActivityLock)
            {
                context.SuccessfulFiles++;
            }
        }

        private string MoveToQuarantine(
            YearMonthInventoryContext context,
            FileInfo file)
        {
            string destination =
                PathHelper.BuildQuarantinePath(
                    _context.Config.QuarantineRoot,
                    _context.Config.NormalizedRoot,
                    file.FullName);

            PathHelper.EnsureParentFolder(
                destination);

            string longDestination =
                LongPath.ToLongPathSafe(destination);

            if (File.Exists(longDestination))
            {
                File.Delete(longDestination);
            }

            File.Move(
                LongPath.ToLongPathSafe(file.FullName),
                longDestination);


            return destination;
        }

        private ActivityRecord CreateActivity(
            YearMonthInventoryContext context,
            long detailId,
            string activityType,
            string status,
            string message,
            string error)
        {
            ActivityRecord activity =
                new ActivityRecord();

            activity.HeaderId =
                context.HeaderId;

            activity.FolderId =
                context.FolderId;

            activity.DetailId =
                detailId;

            activity.ActivityType =
                activityType;

            activity.ActivityStatus =
                status;

            activity.ActivityMessage =
                message;

            activity.ExecutedBy =
                context.CurrentUser;

            activity.DurationSeconds = 0;

            activity.ErrorCode = "";

            activity.ErrorMessage =
                error;

            return activity;
        }

        private void HandleAutoRejectedFile(
ISnowflakeRepository repository,
YearMonthInventoryContext context,
InventoryWorkItem work)
        {
            string quarantinePath =
                MoveToQuarantine(
                    context,
                    work.File);

            work.Detail.CurrentPath =
                quarantinePath;

            work.Detail.QuarantinePath =
                quarantinePath;

            work.Detail.FileStatus =
                StatusConstants.FileStatus.AutoRejected;

            work.Detail.AutoRejectFlag =
                "Y";

            work.Detail.RenameRequiredFlag =
                "Y";

            work.Detail.RenameStatus =
                StatusConstants.RenameStatus.NotRequired;

            work.Detail.ApprovalStatus =
                StatusConstants.ApprovalStatus.RenameRequired;

            work.Detail.ValidationMessage =
                work.Validation.Message;

            long insertedId =
                repository.Detail.Insert(
        work.Detail);

            //if (!detail.ValidDateFlag)
            //{
            //    MoveRejectedFile(detail);
            //}

            if (insertedId <= 0)
            {
                // The physical file was ALREADY moved to quarantine above - if the INSERT itself
                // didn't throw (caught by RegisterFiles' outer try/catch, which already counts it
                // as a failure) but still came back with no id (e.g. ExecuteSql returned false, or
                // the id lookup failed to parse), this file would otherwise be silently orphaned:
                // it is no longer discoverable in the organized tree (Discover() only walks
                // NormalizedRoot, never QuarantineRoot - see FileDiscoveryHelper), so nothing would
                // ever retry it on a future run. Counting it as FailedFiles at least stops
                // MarkFolderDoneIfClean from checkpointing this folder as "done" while this persists,
                // matching how the batch path already treats a 0 id (2026-08-19,
                // notes/Missing_Run3.md) - see notes/Detail_Table_Missing_Entry.md.
                lock (_context.ActivityLock)
                {
                    context.FailedFiles++;
                }

                _context.Logger.Log(
                    "ERROR : quarantine insert for '" + work.File.Name + "' (hash " + work.FileHash
                    + ", folder " + context.FolderId + ") returned no DETAIL_ID - the file is now "
                    + "sitting in Quarantine with NO row in FILE_BATCH_DETAIL and will NOT be "
                    + "rediscovered by a future run (Discovery only walks the organized tree, never "
                    + "Quarantine) - this requires the same manual attention as any other genuinely "
                    + "failed insert.");

                return;
            }

            _context.DuplicateCache[DuplicateCacheKey(context.FolderId, work.FileHash, work.Detail.OriginalFileName)] = true;

            lock (_context.ActivityLock)
            {
                context.QuarantinedFiles++;

                context.AutoRejectedFiles++;
            }

            ActivityRecord activity =
                CreateActivity(
                    context,
                    insertedId,
                    StatusConstants.ActivityType.AutoReject,
                    "SUCCESS",
                    work.File.Name,
                    work.Validation.Message);

            _context.ActivityLogger.Log(
                activity);
        }

        /// <summary>
        /// A "revision": this exact (folder, filename) already has a DETAIL row, but the file's
        /// CONTENT has changed since then (different hash) - the source file was overwritten/
        /// regenerated between two scans, a common pattern for periodically-refreshed report feeds.
        /// Refreshes the EXISTING row in place instead of inserting a second one for the same file
        /// slot, which is what previously produced duplicate rows for what is operationally "the same
        /// file" (2026-08-21, see notes/Detail_Table_Missing_Entry.md - reported directly against a
        /// real duplicate pair for DI.TXT, two AUTO_REJECTED rows for the same folder/path/size 5
        /// hours apart with different hashes). Applies to BOTH outcomes (still invalid, or now valid)
        /// - either way it is a revision of the SAME logical file slot, not a new file, so it always
        /// updates rather than going through either the quarantine-insert or valid-buffer-insert path.
        /// Deliberately re-opens the approval/rename workflow for the revised content (New/Pending or
        /// AutoRejected/RenameRequired, same as BuildDetailRecord's defaults for a fresh file) rather
        /// than preserving whatever decision was made against the OLD bytes, since that decision no
        /// longer applies to what is now on disk.
        /// </summary>
        private void HandleRevisedFile(
            ISnowflakeRepository repository,
            YearMonthInventoryContext context,
            InventoryWorkItem work,
            long existingDetailId)
        {
            bool stillInvalid =
                !work.Validation.IsValid;

            if (stillInvalid)
            {
                string quarantinePath =
                    MoveToQuarantine(
                        context,
                        work.File);

                work.Detail.CurrentPath =
                    quarantinePath;

                work.Detail.QuarantinePath =
                    quarantinePath;

                work.Detail.FileStatus =
                    StatusConstants.FileStatus.AutoRejected;

                work.Detail.AutoRejectFlag =
                    "Y";

                work.Detail.RenameRequiredFlag =
                    "Y";

                work.Detail.RenameStatus =
                    StatusConstants.RenameStatus.NotRequired;

                work.Detail.ApprovalStatus =
                    StatusConstants.ApprovalStatus.RenameRequired;

                work.Detail.ValidationMessage =
                    work.Validation.Message;
            }
            else
            {
                work.Detail.FileStatus =
                    StatusConstants.FileStatus.New;

                work.Detail.ApprovalStatus =
                    StatusConstants.ApprovalStatus.Pending;

                work.Detail.AutoRejectFlag =
                    "N";

                work.Detail.RenameRequiredFlag =
                    "N";

                work.Detail.RenameStatus =
                    StatusConstants.RenameStatus.NotRequired;
            }

            bool updated =
                repository.Detail.UpdateForRevision(
                    existingDetailId,
                    work.Detail);

            if (!updated)
            {
                lock (_context.ActivityLock)
                {
                    context.FailedFiles++;
                }

                _context.Logger.Log(
                    "ERROR : could not update existing detail_id " + existingDetailId
                    + " with the revised content for '" + work.File.Name + "' (new hash "
                    + work.FileHash + ", folder " + context.FolderId + ").");

                return;
            }

            _context.DuplicateCache[DuplicateCacheKey(context.FolderId, work.FileHash, work.Detail.OriginalFileName)] = true;

            lock (_context.ActivityLock)
            {
                if (stillInvalid)
                {
                    context.QuarantinedFiles++;

                    context.AutoRejectedFiles++;
                }
                else
                {
                    context.SuccessfulFiles++;
                }
            }

            _context.Logger.Log(
                "DETAIL REVISED : " + work.File.Name + " (detail_id " + existingDetailId
                + ") - content changed since it was last registered (new hash " + work.FileHash
                + ") - existing row updated in place instead of inserting a duplicate.");
        }

        private void ProcessSingleFile(
ISnowflakeRepository repository,
YearMonthInventoryContext context,
FileInfo file,
ConcurrentDetailBuffer folderBuffer,
ConcurrentDictionary<string, string> hashesByPath,
Dictionary<string, Tuple<long, string>> existingByFilename)
        {
            InventoryWorkItem work =
                new InventoryWorkItem();

            work.File =
                file;

            // Reuse the hash already computed by GetHashes for this same file rather than reading
            // and hashing its bytes a second time - hashesByPath is keyed from the same context.Files
            // list this file came from, so it is always present.
            string precomputedHash;

            work.FileHash =
                hashesByPath.TryGetValue(file.FullName, out precomputedHash)
                    ? precomputedHash
                    : HashUtil.Sha256File(file.FullName);

            work.Validation =
                _context.Validator.Validate(
                    file.FullName);

            work.Detail =
                BuildDetailRecord(
                    context,
                    file,
                    work.Validation);

            work.Detail.FileHash =
                work.FileHash;

            bool exists;

            if (!_context.DuplicateCache.TryGetValue(
                    DuplicateCacheKey(context.FolderId, work.FileHash, file.Name),
                    out exists))
            {
                exists = false;
            }

            work.AlreadyExists =
                exists;

            if (work.AlreadyExists)
            {
                // NOT a validation decision - this hash already has a FILE_BATCH_DETAIL row from some
                // PRIOR run (in ANY status: New/AutoRejected/Approved/Uploaded/Archived/Purged - see
                // DetailRepository.ExistsBatch, which matches by hash alone with no status filter).
                // Deleting the local organized/quarantine folders and rerunning does NOT clear this
                // row, so the same source file re-copied on a later run is skipped here EVERY time,
                // regardless of what DatePatternValidator/FileValidator would decide today - see
                // notes/Date_Check_Failure_Reopen_Again.md and logs/reset_snowflake_tables.py.
                if (!work.Validation.IsValid)
                {
                    // Dangerous mismatch: this file's hash is already registered, but a FRESH
                    // validation this pass says it should be rejected/quarantined - most likely
                    // because the existing row was inserted by an older, buggier build before this
                    // file's validation issue was fixed. Flagging (not silently skipping) so
                    // MarkFolderDoneIfClean below never checkpoints this folder as "done" while this
                    // persists - see notes/Date_Check_Failure_Reopen_Again.md.
                    lock (_context.ActivityLock)
                    {
                        context.SuspectDuplicateFiles++;
                    }

                    _context.Logger.Log(
                        "SUSPECT DUPLICATE : hash "
                        + work.FileHash
                        + " already has a FILE_BATCH_DETAIL row, but validation this pass says \""
                        + work.Validation.Message
                        + "\" - the existing row may be stale/incorrect. NOT auto-quarantined (the "
                        + "existing Snowflake row is left untouched); this folder will be re-flagged "
                        + "every pass until the stale row is manually cleared. File : "
                        + file.Name);
                }
                else
                {
                    _context.Logger.Log(
                        "Duplicate skipped (hash "
                        + work.FileHash
                        + " already has a FILE_BATCH_DETAIL row from a prior run - NOT re-validated) : "
                        + file.Name);
                }

                return;
            }

            // Not a duplicate of anything already registered under THIS exact hash - but this exact
            // (folder, filename) may already have a row under a DIFFERENT hash, meaning the file's
            // content changed since it was last scanned (see HandleRevisedFile). Checked here, after
            // the hash-based AlreadyExists check above (which already correctly handles the "truly
            // unchanged" case) and before deciding insert vs. quarantine, so a revision is refreshed
            // in place instead of becoming a second, duplicate row - notes/Detail_Table_Missing_Entry.md.
            Tuple<long, string> existing;

            if (existingByFilename != null &&
                existingByFilename.TryGetValue(file.Name, out existing))
            {
                // Same (folder, filename) AND the same hash = nothing actually changed, so this is
                // an ordinary already-registered file, not a revision. Treating it as a revision
                // would rewrite the row and re-open the approval/rename workflow on every single
                // run. This case is normally unreachable (the hash-based check above catches it),
                // but it IS reachable for empty files, whose hash is deliberately not used for
                // identity - see DuplicateCacheKey (2026-09-02).
                if (string.Equals(existing.Item2, work.FileHash, StringComparison.OrdinalIgnoreCase))
                {
                    _context.Logger.Log(
                        "Duplicate skipped (this (folder, filename) already has a FILE_BATCH_DETAIL "
                        + "row with an identical hash - unchanged, nothing to update) : " + file.Name);

                    return;
                }

                HandleRevisedFile(
                    repository,
                    context,
                    work,
                    existing.Item1);

                return;
            }

            if (!work.Validation.IsValid)
            {
                HandleAutoRejectedFile(
            repository,
            context,
            work);

                return;
            }

            HandleValidFile(
            context,
            work,
            folderBuffer);
        }

        /// <summary>
        /// Flushes this folder's buffered valid-file detail records to Snowflake.
        ///
        /// <b>Now honors the ACTUAL per-record result instead of assuming every record in the
        /// buffer succeeded (2026-08-19, see notes/Missing_Run3.md).</b> Previously this called
        /// InsertBatch, ignored its returned id list entirely, and unconditionally marked EVERY
        /// item's hash as cached/handled - so even a record that failed to insert (whether from the
        /// old unguarded chunk failure, or a record that still fails under the new per-row fallback
        /// in DetailRepository.InsertChunkWithFallback) would be silently treated as done, meaning
        /// it would never be retried on a later pass within the same run, only on the exe's NEXT
        /// invocation (DuplicateCache is in-memory only). `InsertBatch` now also never throws past
        /// this point (see DetailRepository), so the outer try/catch here is a pure defensive
        /// backstop, not the primary safety net.
        /// </summary>
        private void FlushDetailBuffer(
ISnowflakeRepository repository,
ConcurrentDetailBuffer folderBuffer,
YearMonthInventoryContext context)
        {
            List<InventoryWorkItem> workItems =
                folderBuffer.Drain();

            if (workItems.Count == 0)
                return;

            List<DetailRecord> details =
                new List<DetailRecord>(workItems.Count);

            foreach (InventoryWorkItem item in workItems)
            {
                details.Add(item.Detail);
            }

            List<long> ids;

            try
            {
                ids = repository.Detail.InsertBatch(details);
            }
            catch (Exception ex)
            {
                // Defensive backstop only - DetailRepository.InsertBatch/InsertChunkWithFallback
                // should already have absorbed any per-chunk/per-record failure and returned
                // normally with 0s for whatever didn't make it. If something still throws here
                // (e.g. a failure before any chunk loop even starts), treat every item in this
                // flush as failed rather than silently caching them as handled.
                ids = null;
                _context.Logger.Log(
                    "ERROR : detail batch insert threw unexpectedly for " + details.Count
                    + " record(s) - none of them will be cached as already-handled, so they will "
                    + "be retried on a future pass : " + ex);
            }

            int succeeded = 0;
            int failed = 0;

            for (int i = 0; i < workItems.Count; i++)
            {
                InventoryWorkItem item = workItems[i];

                long id =
                    (ids != null && i < ids.Count) ? ids[i] : 0;

                if (id > 0)
                {
                    _context.DuplicateCache[DuplicateCacheKey(context.FolderId, item.FileHash, item.Detail.OriginalFileName)] = true;
                    succeeded++;
                }
                else
                {
                    failed++;
                }
            }

            if (failed > 0)
            {
                lock (_context.ActivityLock)
                {
                    context.FailedFiles += failed;
                }
            }

            _context.Logger.Log(
                "DETAIL BATCH INSERT : "
                + succeeded + " of " + details.Count + " row(s) succeeded"
                + (failed > 0 ? " (" + failed + " FAILED - see WARNING/ERROR lines above; will be retried)." : "."));
        }

        public void RegisterFiles(
    ISnowflakeRepository repository,
    YearMonthInventoryContext context)
        {
            _context.Logger.Log("");
            _context.Logger.Log("Starting File Inventory...");

            // An empty file is never registered (2026-11-05, Config.SkipEmptyFiles). One found in the
            // normalized tree is a leftover copy from before the scanner skipped them: it is removed
            // (the source share keeps its own file), so it cannot be re-discovered on the next pass.
            if (_context.Config.SkipEmptyFiles && context.Files != null)
            {
                context.Files.RemoveAll(IsEmptyCopyRemoved);
            }

            ConcurrentDetailBuffer folderBuffer =
    new ConcurrentDetailBuffer();

            ConcurrentDictionary<string, string> hashesByPath =
                GetHashes(context.Files);

            Dictionary<string, bool> duplicateLookup =
                repository.Detail.ExistsBatch(
                    context.FolderId,
                    new List<string>(hashesByPath.Values));

            foreach (KeyValuePair<string, bool> item in duplicateLookup)
            {
                // ExistsBatch answers by HASH, so it cannot say WHICH empty file already has a row -
                // and every empty file shares one hash (see DuplicateCacheKey). Seeding it here
                // would mark all of a folder's empty files as already-registered on the strength of
                // any ONE of them having a row. They are identified by (folder, filename) instead,
                // via existingByFilename below, which is the only identity they actually have.
                if (IsEmptyFileHash(item.Key))
                    continue;

                _context.DuplicateCache[DuplicateCacheKey(context.FolderId, item.Key, null)] =
                    item.Value;
            }

            // Filename identity check for "revision" detection (see HandleRevisedFile) - a SEPARATE
            // lookup from duplicateLookup above (which matches by hash), since the whole point is to
            // find rows whose hash does NOT match but whose (folder, filename) does.
            List<string> filenames =
                new List<string>(context.Files.Count);

            foreach (FileInfo f in context.Files)
            {
                filenames.Add(f.Name);
            }

            Dictionary<string, Tuple<long, string>> existingByFilename =
                repository.Detail.FindExistingByFilenames(
                    context.FolderId,
                    filenames);

            Parallel.ForEach(
                context.Files,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism =
                        Math.Max(
                            2,
                            _context.Config.InventoryFileThreads)
                },
                file =>
                {
                    try
                    {
                        ProcessSingleFile(
    repository,
    context,
    file,
    folderBuffer,
    hashesByPath,
    existingByFilename);
                    }
                    catch (Exception ex)
                    {
                        lock (_context.ActivityLock)
                        {
                            context.FailedFiles++;
                        }

                        _context.Logger.Log(ex.ToString());
                    }
                });

            FlushDetailBuffer(
    repository,
    folderBuffer,
    context);
        }
    }
}