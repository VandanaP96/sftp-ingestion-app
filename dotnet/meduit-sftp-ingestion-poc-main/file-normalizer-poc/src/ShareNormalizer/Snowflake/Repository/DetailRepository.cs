using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using System.Linq;

using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Mappers;
using Meduit.ShareNormalizer.Snowflake.Models;


namespace Meduit.ShareNormalizer.Snowflake.Repository
{
    /// <summary>
    /// Repository responsible for FILE_BATCH_DETAIL operations.
    /// </summary>
    internal sealed class DetailRepository : RepositoryBase
    {

        public DetailRepository(
    SnowflakeContext context,
    ISnowflakeExecutor executor,
    Logger logger)
    : base(
        context,
        executor,
        logger)
{
}

        /// <summary>
        /// Checks whether the file already exists. Locked on Executor (2026-08-21, see
        /// notes/Detail_Table_Missing_Entry.md) - see the class-level remark on FolderRepository for
        /// why: all repositories for one client share one executor/connection, concurrently, across
        /// InventoryExecutionEngine's parallel enable/year-month workers.
        /// </summary>
        public bool Exists(
            long folderId,
            string fileHash)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.DetailExists(
                        Context.Config,
                        folderId,
                        fileHash);

                string result =
                    Executor.ExecuteScalar(sql);

                return result == "1";
            }
        }


        /// <summary>
/// Checks multiple hashes.
/// Current implementation is sequential.
/// Can later become one SQL IN() query.
/// </summary>
public Dictionary<string, bool> ExistsBatch(
    long folderId,
    IEnumerable<string> hashes)
{
    Dictionary<string, bool> result =
        new Dictionary<string, bool>();

    List<string> hashList =
        new List<string>(hashes);

    if (hashList.Count == 0)
        return result;

    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.DetailExistsBatch(
                Context.Config,
                folderId,
                hashList);

        List<string[]> rows =
            Executor.ExecuteQueryRows(sql);

        foreach (string hash in hashList)
        {
            result[hash] = false;
        }

        foreach (string[] row in rows)
        {
            if (row.Length > 0)
            {
                result[row[0]] = true;
            }
        }
    }

    return result;
}

        /// <summary>
        /// Finds an existing row for each of these filenames in this folder (regardless of hash) -
        /// see SnowflakeSqlBuilder.FindDetailByFilenames. Returns filename -&gt; (DetailId, FileHash),
        /// case-insensitive on filename since Windows filenames/ORIGINAL_FILE_NAME comparisons
        /// elsewhere in this codebase already are.
        /// </summary>
        public Dictionary<string, Tuple<long, string>> FindExistingByFilenames(
            long folderId,
            IEnumerable<string> filenames)
        {
            Dictionary<string, Tuple<long, string>> result =
                new Dictionary<string, Tuple<long, string>>(StringComparer.OrdinalIgnoreCase);

            List<string> filenameList =
                new List<string>(filenames);

            if (filenameList.Count == 0)
                return result;

            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.FindDetailByFilenames(
                        Context.Config,
                        folderId,
                        filenameList);

                List<string[]> rows =
                    Executor.ExecuteQueryRows(sql);

                foreach (string[] row in rows)
                {
                    if (row.Length < 3)
                        continue;

                    long detailId;

                    if (!long.TryParse(row[1], out detailId))
                        continue;

                    result[row[0]] =
                        Tuple.Create(detailId, row[2]);
                }
            }

            return result;
        }

        /// <summary>
        /// Refreshes an existing row in place instead of inserting a duplicate - see
        /// SnowflakeSqlBuilder.UpdateDetailForRevision and FileInventoryProcessor's "revision"
        /// handling (2026-08-21, notes/Detail_Table_Missing_Entry.md).
        /// </summary>
        public bool UpdateForRevision(
            long detailId,
            DetailRecord record)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.UpdateDetailForRevision(
                        Context.Config,
                        detailId,
                        record);

                Logger.Log(
                    "DETAIL      Revising (detail_id " + detailId + ") : "
                    + record.CurrentFileName);

                return Executor.ExecuteSql(sql);
            }
        }

        /// <summary>
        /// Inserts metadata and returns DETAIL_ID. Locked on Executor (2026-08-21, see
        /// notes/Detail_Table_Missing_Entry.md) - previously unlocked, meaning a concurrent
        /// InsertChunkWithFallback transaction (or ANY other repository call) on the same client's
        /// shared connection could interleave mid-flight with this insert+lookup pair, corrupting or
        /// silently losing whichever one lost the race - the single most likely explanation found so
        /// far for quarantined files that never got a DETAIL row despite MoveToQuarantine having
        /// already run, with zero exception ever logged (see class-level remark on FolderRepository).
        /// </summary>
        public long Insert(
            DetailRecord record)
        {
            lock (Executor)
            {
                string insertSql =
                    SnowflakeSqlBuilder.InsertDetail(
                        Context.Config,
                        record);

                Logger.Log(
                    "DETAIL      Registering : "
                    + record.CurrentFileName);

                bool inserted =
                    Executor.ExecuteSql(
                        insertSql);

                if (!inserted)
                    return 0;

                string lookupSql =
                    SnowflakeSqlBuilder.GetDetailId(
                        Context.Config,
                        record.FolderId,
                        record.FileHash);

                string result =
                    Executor.ExecuteScalar(
                        lookupSql);

                long detailId;

                if (!long.TryParse(
                        result,
                        out detailId))
                {
                    return 0;
                }

                return detailId;
            }
        }


        /// <summary>
        /// Inserts multiple detail records using one multi-row INSERT per chunk (250 rows) instead
        /// of a per-record INSERT+SELECT round trip - the previous implementation issued 2 network
        /// round trips per record (each Insert() call did an INSERT then a follow-up SELECT to look
        /// up DETAIL_ID), which dominated FILE_BATCH_DETAIL ingestion time on large batches. Callers
        /// that don't need the DETAIL_IDs back (the common case - see FileInventoryProcessor) pay
        /// only 2 round trips per chunk (INSERT + one batched GetDetailIds lookup by hash).
        /// </summary>
        public List<long> InsertBatch(
            IEnumerable<DetailRecord> records)
        {
            return InsertBatchTransaction(records);
        }

        public List<long> InsertBatchTransaction(
    IEnumerable<DetailRecord> records)
{
    List<long> ids =
        new List<long>();

    const int BatchSize = 250;

    List<DetailRecord> detailList =
        new List<DetailRecord>(records);

    if (detailList.Count == 0)
        return ids;

    Logger.Log(
        "Bulk inserting "
        + detailList.Count
        + " detail records...");

    int chunkFailures = 0;

    foreach (List<DetailRecord> batch
        in SplitBatch(detailList, BatchSize))
    {
        Dictionary<string, long> idsByHash =
            InsertChunkWithFallback(batch, ref chunkFailures);

        foreach (DetailRecord record in batch)
        {
            long id;

            ids.Add(
                idsByHash.TryGetValue(record.FileHash, out id)
                    ? id
                    : 0);
        }
    }

    Logger.Log(
        "Bulk insert complete : "
        + (detailList.Count - chunkFailures) + " of " + detailList.Count
        + " detail record(s) succeeded"
        + (chunkFailures > 0 ? " (" + chunkFailures + " FAILED - see WARNING/ERROR lines above)." : "."));

    return ids;
}

/// <summary>
/// Inserts one chunk (up to BatchSize records) as a single transaction first, for throughput -
/// but a single bad row anywhere in a 250-record multi-VALUES INSERT poisons the WHOLE
/// transaction (Snowflake rolls it back entirely), which previously meant one bad row silently
/// discarded up to 249 perfectly good sibling records, AND (since the exception was never caught
/// here) aborted every REMAINING chunk in this same folder's InsertBatchTransaction call too -
/// confirmed as the explanation for large clients (e.g. SOUTHCOAST, hundreds of files across many
/// year-month folders) showing scattered, partial FILE_BATCH_DETAIL gaps despite their
/// HEADER/FOLDER rows being fully correct, even on a fresh, fully successful run - see
/// notes/Missing_Run3.md, 2026-08-19. On a chunk failure, falls back to inserting each record in
/// the chunk INDIVIDUALLY, so only the actual bad row(s) are lost, not their innocent chunk-mates -
/// never throws past this point; a record that fails even on its own is logged clearly (with its
/// filename/hash and the real Snowflake error) and simply absent from the returned dictionary, so
/// the caller's existing "TryGetValue miss = id 0 = not actually inserted" handling already does
/// the right thing without needing to know this fell back to per-row mode.
/// </summary>
private Dictionary<string, long> InsertChunkWithFallback(
    List<DetailRecord> batch,
    ref int chunkFailures)
{
    List<string> hashes =
        new List<string>(batch.Count);

    foreach (DetailRecord record in batch)
    {
        hashes.Add(record.FileHash);
    }

    // Multiple parallel enable/year-month workers for the same client share one
    // ISnowflakeRepository/ISnowflakeExecutor instance (see ClientInventoryProcessor) - the
    // underlying Snowflake connection is not safe for concurrent BeginTransaction/ExecuteSql
    // calls from multiple threads, so this whole insert+lookup sequence must run as one critical
    // section per chunk, same as the previous per-record InsertBatch relied on.
    lock (Executor)
    {
        try
        {
            string sql =
                SnowflakeSqlBuilder.InsertDetailBatch(
                    Context.Config,
                    batch);

            Executor.BeginTransaction();

            try
            {
                Executor.ExecuteSql(sql);
                Executor.CommitTransaction();
            }
            catch
            {
                Executor.RollbackTransaction();
                throw;
            }

            return GetDetailIds(
                batch[0].FolderId,
                hashes);
        }
        catch (Exception batchEx)
        {
            Logger.Log(
                "WARNING : batch insert of " + batch.Count + " detail record(s) failed - falling "
                + "back to inserting each individually so a single bad row does not also lose its "
                + "chunk-mates. Batch error : " + batchEx);

            return InsertRecordsIndividually(batch, ref chunkFailures);
        }
    }
}

/// <summary>
/// Called ONLY from inside InsertChunkWithFallback's existing `lock (Executor)` - not a
/// standalone entry point, so it does not re-lock.
/// </summary>
private Dictionary<string, long> InsertRecordsIndividually(
    List<DetailRecord> batch,
    ref int chunkFailures)
{
    Dictionary<string, long> idsByHash =
        new Dictionary<string, long>();

    foreach (DetailRecord record in batch)
    {
        try
        {
            string sql =
                SnowflakeSqlBuilder.InsertDetailBatch(
                    Context.Config,
                    new List<DetailRecord> { record });

            Executor.BeginTransaction();

            try
            {
                Executor.ExecuteSql(sql);
                Executor.CommitTransaction();
            }
            catch
            {
                Executor.RollbackTransaction();
                throw;
            }

            Dictionary<string, long> single =
                GetDetailIds(
                    record.FolderId,
                    new List<string> { record.FileHash });

            long id;

            if (single.TryGetValue(record.FileHash, out id))
            {
                idsByHash[record.FileHash] = id;
            }
        }
        catch (Exception recordEx)
        {
            chunkFailures++;

            Logger.Log(
                "ERROR : could not insert detail record for file '" + record.OriginalFileName
                + "' (hash " + record.FileHash + ", folder " + record.FolderId
                + ") even individually - this file's DETAIL row is genuinely missing and will be "
                + "retried on a future pass (its hash is never marked as already-existing when "
                + "this happens - see FileInventoryProcessor.FlushDetailBuffer). Real error : "
                + recordEx);

            // Deliberately not added to idsByHash - the caller's TryGetValue will correctly miss,
            // return id 0, and FlushDetailBuffer will correctly NOT cache this hash as already
            // handled.
        }
    }

    return idsByHash;
}

public bool ExecuteBatchInsert(
    IEnumerable<DetailRecord> records)
{
    string sql =
        SnowflakeSqlBuilder.InsertDetailBatch(
            Context.Config,
            records);

    return
        Executor.ExecuteSql(sql);
}


        /// <summary>
        /// Updates approval status.
        /// </summary>
        public bool UpdateApproval(
            long detailId,
            string status,
            string approvedBy)
        {
            string sql =
                SnowflakeSqlBuilder.UpdateApprovalStatus(
                    Context.Config,
                    detailId,
                    status,
                    approvedBy);

            return
                Executor.ExecuteSql(sql);
        }

        /// <summary>
        /// Marks upload started.
        /// </summary>
        public bool UpdateIngestionStart(
            long detailId)
        {
            string sql =
                SnowflakeSqlBuilder.UpdateIngestionStart(
                    Context.Config,
                    detailId);

            return
                Executor.ExecuteSql(sql);
        }

        /// <summary>
        /// Marks upload completed.
        /// </summary>
        public bool UpdateIngestionStatus(
            long detailId,
            string status,
            long rowCount)
        {
            string sql =
                SnowflakeSqlBuilder.UpdateIngestionStatus(
                    Context.Config,
                    detailId,
                    status,
                    rowCount);

            return
                Executor.ExecuteSql(sql);
        }

        /// <summary>
        /// Counts rows left at INGESTION_STATUS='IN_PROGRESS' from a previous run that was
        /// interrupted mid-upload. See <see cref="ResetStuckIngestion"/>.
        /// </summary>
        public int CountStuckIngestion()
        {
            string sql =
                SnowflakeSqlBuilder.CountStuckIngestion(
                    Context.Config);

            string result =
                Executor.ExecuteScalar(sql);

            int count;

            return int.TryParse(result, out count) ? count : 0;
        }

        /// <summary>
        /// Resets rows stuck at INGESTION_STATUS='IN_PROGRESS' back to NOT_STARTED so they are
        /// picked up by GetStageUploadJobs again instead of being silently skipped forever - a row
        /// only sits at IN_PROGRESS between UpdateIngestionStart and the upload transaction
        /// committing/rolling back, so anything found there when a new run starts was left behind
        /// by a process that was killed mid-upload (crash, server restart, ...).
        /// </summary>
        public bool ResetStuckIngestion()
        {
            string sql =
                SnowflakeSqlBuilder.ResetStuckIngestion(
                    Context.Config);

            return
                Executor.ExecuteSql(sql);
        }

        /// <summary>
        /// Puts ONE row this pass had set IN_PROGRESS back to NOT_STARTED, approval untouched - for an
        /// upload postponed because the snow CLI itself cannot start (2026-10-15). See
        /// SnowflakeSqlBuilder.ResetIngestionStart.
        /// </summary>
        public bool ResetIngestionStart(
            long detailId)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.ResetIngestionStart(
                        Context.Config,
                        detailId);

                return
                    Executor.ExecuteSql(sql);
            }
        }

        /// <summary>
        /// Marks a Landing-stage upload failed and puts the row back in the approval grid - see
        /// SnowflakeSqlBuilder.MarkUploadFailed (2026-10-14).
        /// </summary>
        public bool MarkUploadFailed(
            long detailId,
            string error)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.MarkUploadFailed(
                        Context.Config,
                        detailId,
                        error);

                return
                    Executor.ExecuteSql(sql);
            }
        }

        public List<StageUploadJob> GetStageUploadJobs()
        {
            string sql =
                SnowflakeSqlBuilder.GetStageUploadJobs(
                    Context.Config);

            Logger.Log("");
            Logger.Log("========== STAGE UPLOAD SQL ==========");
            Logger.Log(sql);
            Logger.Log("======================================");

            List<string[]> rows =
                Executor.ExecuteQueryRows(sql);

            Logger.Log(
                "Rows returned = " +
                rows.Count);

            return
                StageUploadJobMapper.Map(rows);
        }


        /// <summary>
        /// Rows whose archived file is past retention (see ArchiveCleanupService).
        /// </summary>
        public List<ArchiveCleanupJob> GetArchiveCleanupCandidates(
    int archivePeriodDays)
{
    return GetArchiveCleanupCandidates(
        archivePeriodDays,
        StatusConstants.FileStatus.Archived);
}

        /// <summary>
        /// As above for an arbitrary terminal status - used by the REJECTED_ARCHIVED retention
        /// pass (2026-08-28) so both passes share one query.
        /// </summary>
        public List<ArchiveCleanupJob> GetArchiveCleanupCandidates(
    int archivePeriodDays,
    string fileStatus)
{
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.GetArchiveCleanupCandidates(
                Context.Config,
                archivePeriodDays,
                fileStatus);

        List<string[]> rows =
            Executor.ExecuteQueryRows(sql);

        return
            ArchiveCleanupJobMapper.Map(rows);
    }
}

        /// <summary>
        /// Rows an SME rejected whose file has not yet been moved to ArchiveRejectRoot
        /// (2026-08-28 - see RejectedFileArchiveService).
        /// </summary>
        public List<RejectedFileJob> GetRejectedFileJobs()
{
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.GetRejectedFileJobs(
                Context.Config);

        List<string[]> rows =
            Executor.ExecuteQueryRows(sql);

        Logger.Log(
            "Rejected files awaiting archive = " + rows.Count);

        return
            RejectedFileJobMapper.Map(rows);
    }
}

        /// <summary>
        /// Registered empty files not yet retired (2026-11-05 - see EmptyFileCleanupService).
        /// </summary>
        public List<RejectedFileJob> GetEmptyFileJobs(
    string emptyHash)
{
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.GetEmptyFileJobs(
                Context.Config,
                emptyHash);

        List<string[]> rows =
            Executor.ExecuteQueryRows(sql);

        return
            RejectedFileJobMapper.Map(rows);
    }
}

        /// <summary>
        /// Deletes registered empty files' FILE_ACTIVITY_LOG and FILE_BATCH_DETAIL rows in one
        /// transaction (2026-11-19). Throws on failure, after rolling back.
        /// </summary>
        public void DeleteEmptyFileRows(
    List<long> detailIds,
    string emptyHash)
{
    if (detailIds == null || detailIds.Count == 0)
        return;

    lock (Executor)
    {
        Executor.BeginTransaction();

        try
        {
            if (!Executor.ExecuteSql(
                    SnowflakeSqlBuilder.DeleteEmptyFileActivity(Context.Config, detailIds, emptyHash)))
            {
                throw new InvalidOperationException("deleting the FILE_ACTIVITY_LOG rows failed");
            }

            if (!Executor.ExecuteSql(
                    SnowflakeSqlBuilder.DeleteEmptyFileRows(Context.Config, detailIds, emptyHash)))
            {
                throw new InvalidOperationException("deleting the FILE_BATCH_DETAIL rows failed");
            }

            Executor.CommitTransaction();
        }
        catch
        {
            try { Executor.RollbackTransaction(); }
            catch { }

            throw;
        }
    }
}

        /// <summary>
        /// Records that a rejected file has been moved into ArchiveRejectRoot (2026-08-28).
        /// </summary>
        public bool MarkRejectedArchived(
    long detailId,
    string archiveRejectPath)
{
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.MarkRejectedArchived(
                Context.Config,
                detailId,
                archiveRejectPath);

        return Executor.ExecuteSql(sql);
    }
}

        /// <summary>
        /// Rows an SME pressed REVOKE on, whose file still has to be brought back out of the
        /// archive (2026-09-16 - see RevokedFileRestoreService).
        /// </summary>
        public List<RevokedFileJob> GetRevokedFileJobs()
{
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.GetRevokedFileJobs(
                Context.Config);

        List<string[]> rows =
            Executor.ExecuteQueryRows(sql);

        Logger.Log(
            "Revoked files awaiting restore = " + rows.Count);

        return
            RevokedFileJobMapper.Map(rows);
    }
}

        /// <summary>
        /// Puts a revoked row back at the start of the pipeline once its file is physically back in
        /// the normalized tree (2026-09-16).
        /// </summary>
        public bool RestoreRevokedFile(
    long detailId,
    string restoredPath)
{
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.RestoreRevokedFile(
                Context.Config,
                detailId,
                restoredPath);

        return Executor.ExecuteSql(sql);
    }
}

        /// <summary>
        /// Closes out a revoke that cannot be honoured because the file is gone from disk
        /// (2026-09-16) - see SnowflakeSqlBuilder.MarkRevokeFailed for why this is terminal rather
        /// than left to retry.
        /// </summary>
        public bool MarkRevokeFailed(
    long detailId,
    string message)
{
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.MarkRevokeFailed(
                Context.Config,
                detailId,
                message);

        return Executor.ExecuteSql(sql);
    }
}

        /// <summary>
        /// Marks rows PURGED in one batched UPDATE after their physical file has been deleted.
        /// </summary>
        public bool MarkPurgedBatch(
    IEnumerable<long> detailIds)
{
    return MarkPurgedBatch(
        detailIds,
        StatusConstants.FileStatus.Purged);
}

        /// <summary>
        /// As above with the terminal status supplied - REJECTED_PURGED for the reject-retention
        /// pass (2026-08-28).
        /// </summary>
        public bool MarkPurgedBatch(
    IEnumerable<long> detailIds,
    string purgedStatus)
{
    List<long> ids =
        new List<long>(detailIds);

    if (ids.Count == 0)
        return true;

    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.MarkPurgedBatch(
                Context.Config,
                ids,
                purgedStatus);

        return Executor.ExecuteSql(sql);
    }
}

        public bool ClearQuarantinePath(
    long detailId)
{
    string sql =
        SnowflakeSqlBuilder.ClearQuarantinePath(
            Context.Config,
            detailId);

    return Executor.ExecuteSql(sql);
}


public bool FinishRename(
    long detailId,
    string currentFileName,
    string currentPath)
{
    string sql =
        SnowflakeSqlBuilder.FinishRename(
            Context.Config,
            detailId,
            currentFileName,
            currentPath);

    return
        Executor.ExecuteSql(sql);
}

public bool FinishUpload(
    long detailId,
    string stagePath,
    string stageFileName)
{
    string sql =
        SnowflakeSqlBuilder.FinishUpload(
            Context.Config,
            detailId,
            stagePath,
            stageFileName);

    lock (Executor)
    {
        return Executor.ExecuteSql(sql);
    }
}

/// <summary>
/// Rows whose downstream MDM load has completed and whose file can now be archived
/// (2026-09-01, notes/Issues_Encountered.md). Each row is DETAIL_ID, CURRENT_PATH,
/// CURRENT_FILE_NAME, STAGE_FILE_NAME.
/// </summary>
public List<string[]> GetCompletedForArchive(int limit)
{
    string sql =
        SnowflakeSqlBuilder.GetCompletedForArchive(Context.Config, limit);

    lock (Executor)
    {
        return Executor.ExecuteQueryRows(sql);
    }
}

public bool ArchiveCompleted(long detailId, string archivePath)
{
    string sql =
        SnowflakeSqlBuilder.ArchiveCompleted(Context.Config, detailId, archivePath);

    lock (Executor)
    {
        return Executor.ExecuteSql(sql);
    }
}


public List<RenameJob> GetRenameJobs()
{
    string sql =
        SnowflakeSqlBuilder.GetRenameJobs(
            Context.Config);

    List<string[]> rows =
        Executor.ExecuteQueryRows(
            sql);

    return
        RenameJobMapper.Map(
            rows);
}



        /// <summary>
        /// Gets DETAIL_ID using file hash.
        /// </summary>
        public long GetDetailId(
    long folderId,
    string fileHash)
{
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.GetDetailId(
                Context.Config,
                folderId,
                fileHash);

        string result =
            Executor.ExecuteScalar(
                sql);

        long detailId;

        if (!long.TryParse(
                result,
                out detailId))
        {
            return 0;
        }

        return detailId;
    }
}


/// <summary>
/// Retrieves multiple Detail IDs.
/// Current implementation is sequential.
/// Future implementation will use one query.
/// </summary>
public Dictionary<string, long> GetDetailIds(
    long folderId,
    IEnumerable<string> hashes)
{
    Dictionary<string, long> result =
        new Dictionary<string, long>();

    List<string> hashList =
        new List<string>(hashes);

    if (hashList.Count == 0)
        return result;

    // lock(Executor) here is redundant-but-harmless when called from InsertChunkWithFallback/
    // InsertRecordsIndividually (they already hold it - C# lock is reentrant per-thread), and is
    // the ONLY protection when called from anywhere else (e.g. StageUploadService) that doesn't
    // already hold it - see the 2026-08-21 class-level remark on FolderRepository.
    lock (Executor)
    {
        string sql =
            SnowflakeSqlBuilder.GetDetailIdsBatch(
                Context.Config,
                folderId,
                hashList);

        List<string[]> rows =
            Executor.ExecuteQueryRows(sql);

        Logger.Log("StageUpload SQL returned " + rows.Count + " rows");

        // Removed 2026-08-18 (see notes/Missing_List, "N | HASH" lines flooding the tail of a
        // large run's log): this used to dump one raw Logger.Log() line per row, unconditionally
        // - on a StageUpload batch with many thousands of rows, that's thousands of extra lines
        // added to the SAME shared AsyncFileAppender queue every other component logs through,
        // for no diagnostic benefit beyond the summary count line above (which is what's actually
        // useful - "how many rows came back"). Not gated behind VerboseScanLogging or similar,
        // unlike this codebase's other high-volume per-item logging.

        foreach (string[] row in rows)
        {
            if (row.Length < 2)
                continue;

            long id;

            if (long.TryParse(row[0], out id))
            {
                result[row[1]] = id;
            }
        }
    }

    return result;
}

private IEnumerable<List<DetailRecord>> SplitBatch(
    IEnumerable<DetailRecord> records,
    int batchSize)
{
    List<DetailRecord> batch =
        new List<DetailRecord>(batchSize);

    foreach (DetailRecord record in records)
    {
        batch.Add(record);

        if (batch.Count >= batchSize)
        {
            yield return batch;

            batch =
                new List<DetailRecord>(batchSize);
        }
    }

    if (batch.Count > 0)
    {
        yield return batch;
    }
}


    }
}