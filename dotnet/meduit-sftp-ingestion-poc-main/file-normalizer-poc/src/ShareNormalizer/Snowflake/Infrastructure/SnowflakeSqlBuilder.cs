using System;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    /// <summary>
    /// Builds all SQL statements required by the SFTP ingestion process.
    /// No SQL should be hardcoded outside this class.
    /// </summary>
    internal static class SnowflakeSqlBuilder
    {
        #region HEADER

        public static string InsertHeader(
            SnowflakeConfig cfg,
            HeaderRecord header)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("INSERT INTO ");
            sql.Append(cfg.FullHeaderTable);
            sql.Append(" (");

            sql.Append("CLIENT_CODE,");
            sql.Append("CLIENT_NAME,");
            sql.Append("CLIENT_ID,");
            sql.Append("SOURCE_SYSTEM,");
            sql.Append("ROOT_FOLDER,");
            sql.Append("ACTIVE_FLAG,");
            sql.Append("CREATED_BY");

            sql.Append(") VALUES (");

            sql.Append(Sql(header.ClientCode));
            sql.Append(",");

            sql.Append(
                Sql(
                    (header.ClientName ?? "")
                        .Trim()
                        .ToUpperInvariant()));

            sql.Append(",");

            sql.Append(
                Sql(
                    BuildClientId(
                        header.SourceSystem,
                        header.ClientName)));

            sql.Append(",");

            sql.Append(Sql(header.SourceSystem));
            sql.Append(",");
            sql.Append(Sql(header.RootFolder));
            sql.Append(",");
            sql.Append(Sql(header.ActiveFlag));
            sql.Append(",");
            sql.Append(Sql(header.CreatedBy));

            sql.Append(");");

            return sql.ToString();
        }

        #endregion

        #region HEADER LOOKUP

        public static string GetHeaderId(
    SnowflakeConfig cfg,
    string clientCode,
    string sourceSystem,
    string rootFolder)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT HEADER_ID ");

    sql.Append("FROM ");

    sql.Append(cfg.FullHeaderTable);

    sql.Append(" WHERE ");

    sql.Append("CLIENT_CODE=");
    sql.Append(Sql(clientCode));

    sql.Append(" AND ");

    sql.Append("SOURCE_SYSTEM=");
    sql.Append(Sql(sourceSystem));

    sql.Append(" AND ");

    sql.Append("ROOT_FOLDER=");
    sql.Append(Sql(rootFolder));

    sql.Append(" AND ACTIVE_FLAG='Y'");

    sql.Append(" LIMIT 1;");

    return sql.ToString();
}

        /// <summary>
        /// Every (SOURCE_SYSTEM, CLIENT_NAME) currently in FILE_BATCH_HEADER - added 2026-08-21 (see
        /// notes/Detail_Table_Missing_Entry.md) so InventoryFolderCheckpoint can be reconciled against
        /// Snowflake's ACTUAL current state at the start of each run, not just trusted blindly.
        /// InventoryFolderCheckpoint.IsFolderUnchanged has no way to know a client's HEADER row (or
        /// one of its FOLDER rows - see GetAllFolderPaths below) was deleted from Snowflake after the
        /// folder was checkpointed "done", since neither the local disk state nor the checkpoint's own
        /// fingerprint change when that happens - a client/folder record deleted from Snowflake (by
        /// accident or otherwise) would otherwise stay invisible to Discovery forever, with reruns
        /// never restoring it, which is exactly what was reported.
        /// </summary>
        public static string GetAllHeaderClients(
            SnowflakeConfig cfg)
        {
            StringBuilder sql =
                new StringBuilder();

            sql.Append("SELECT SOURCE_SYSTEM, CLIENT_NAME FROM ");
            sql.Append(cfg.FullHeaderTable);
            sql.Append(";");

            return sql.ToString();
        }

        #endregion

        #region HEADER EXISTS

        public static string HeaderExists(
    SnowflakeConfig cfg,
    string clientCode,
    string sourceSystem,
    string rootFolder)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT COUNT(*) ");

    sql.Append("FROM ");

    sql.Append(cfg.FullHeaderTable);

    sql.Append(" WHERE ");

    sql.Append("CLIENT_CODE=");
    sql.Append(Sql(clientCode));

    sql.Append(" AND ");

    sql.Append("SOURCE_SYSTEM=");
    sql.Append(Sql(sourceSystem));

    sql.Append(" AND ");

    sql.Append("ROOT_FOLDER=");
    sql.Append(Sql(rootFolder));

    sql.Append(" AND ACTIVE_FLAG='Y';");

    return sql.ToString();
}

        #endregion

        #region UPDATE HEADER

        public static string UpdateHeaderAudit(
            SnowflakeConfig cfg,
            long headerId,
            string updatedBy)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");
            sql.Append(cfg.FullHeaderTable);

            sql.Append(" SET ");

            sql.Append("UPDATED_BY=");
            sql.Append(Sql(updatedBy));

            sql.Append(",");

            sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE HEADER_ID=");
            sql.Append(headerId);

            sql.Append(";");

            return sql.ToString();
        }

        #endregion

        #region FOLDER

        public static string InsertFolder(
    SnowflakeConfig cfg,
    FolderRecord folder)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("INSERT INTO ");
            sql.Append(cfg.FullFolderTable);

            sql.Append(" (");

            sql.Append("HEADER_ID,");
            sql.Append("PARENT_FOLDER_ID,");
            sql.Append("FOLDER_LEVEL,");
            sql.Append("FEED_NAME,");
            sql.Append("YEAR_MONTH,");
            sql.Append("FOLDER_NAME,");
            sql.Append("FOLDER_PATH,");
            sql.Append("FOLDER_HASH,");
            sql.Append("FOLDER_STATUS,");
            sql.Append("SCANNED_DATE,");
            sql.Append("ACTIVE_FLAG,");
            sql.Append("CREATED_BY");

            sql.Append(") VALUES (");

            sql.Append(folder.HeaderId);

            sql.Append(",");

            if (folder.ParentFolderId.HasValue)
                sql.Append(folder.ParentFolderId.Value);
            else
                sql.Append("NULL");

            sql.Append(",");

            sql.Append(Sql(folder.FolderLevel));

            sql.Append(",");

            sql.Append(Sql(folder.FeedName));

            sql.Append(",");

            sql.Append(Sql(folder.YearMonth));

            sql.Append(",");

            sql.Append(Sql(folder.FolderName));

            sql.Append(",");

            sql.Append(Sql(folder.FolderPath));

            sql.Append(",");

            sql.Append(Sql(folder.FolderHash));

            sql.Append(",");

            sql.Append(Sql(folder.FolderStatus));

            sql.Append(",");

            sql.Append("CURRENT_TIMESTAMP()");

            sql.Append(",");

            sql.Append(Sql(folder.ActiveFlag));

            sql.Append(",");

            sql.Append(Sql(folder.CreatedBy));

            sql.Append(");");

            return sql.ToString();
        }

        public static string FolderExists(
    SnowflakeConfig cfg,
    FolderRecord folder)
        {
            StringBuilder sql =
                new StringBuilder();

            sql.Append("SELECT COUNT(*) ");

            sql.Append("FROM ");

            sql.Append(cfg.FullFolderTable);

            sql.Append(" WHERE ");

            sql.Append("HEADER_ID=");
            sql.Append(folder.HeaderId);

            sql.Append(" AND ");

            sql.Append("FOLDER_LEVEL=");
            sql.Append(Sql(folder.FolderLevel));

            sql.Append(" AND ");

            if (folder.ParentFolderId.HasValue)
            {
                sql.Append("PARENT_FOLDER_ID=");
                sql.Append(folder.ParentFolderId.Value);
            }
            else
            {
                sql.Append("PARENT_FOLDER_ID IS NULL");
            }

            sql.Append(" AND ");

            sql.Append("FOLDER_NAME=");
            sql.Append(Sql(folder.FolderName));

            sql.Append(" AND ACTIVE_FLAG='Y';");

            return sql.ToString();
        }

        public static string GetFolderId(
    SnowflakeConfig cfg,
    FolderRecord folder)
        {
            StringBuilder sql =
                new StringBuilder();

            sql.Append("SELECT FOLDER_ID ");

            sql.Append("FROM ");

            sql.Append(cfg.FullFolderTable);

            sql.Append(" WHERE ");

            sql.Append("HEADER_ID=");
            sql.Append(folder.HeaderId);

            sql.Append(" AND ");

            sql.Append("FOLDER_LEVEL=");
            sql.Append(Sql(folder.FolderLevel));

            sql.Append(" AND ");

            if (folder.ParentFolderId.HasValue)
            {
                sql.Append("PARENT_FOLDER_ID=");
                sql.Append(folder.ParentFolderId.Value);
            }
            else
            {
                sql.Append("PARENT_FOLDER_ID IS NULL");
            }

            sql.Append(" AND ");

            sql.Append("FOLDER_NAME=");
            sql.Append(Sql(folder.FolderName));

            sql.Append(" LIMIT 1;");

            return sql.ToString();
        }

        public static string UpdateFolderStatus(
            SnowflakeConfig cfg,
            long folderId,
            string status)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");

            sql.Append(cfg.FullFolderTable);

            sql.Append(" SET ");

            sql.Append("FOLDER_STATUS=");
            sql.Append(Sql(status));

            sql.Append(",");

            sql.Append("SCANNED_DATE=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE ");

            sql.Append("FOLDER_ID=");
            sql.Append(folderId);

            sql.Append(";");

            return sql.ToString();
        }

        public static string UpdateFolderApproval(
    SnowflakeConfig cfg,
    long folderId,
    string status,
    string approvedBy)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullFolderTable);

    sql.Append(" SET ");

    sql.Append("FOLDER_STATUS=");
    sql.Append(Sql(status));

    sql.Append(",");

    sql.Append("APPROVED_BY=");
    sql.Append(Sql(approvedBy));

    sql.Append(",");

    sql.Append("APPROVED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE ");

    sql.Append("FOLDER_ID=");
    sql.Append(folderId);

    sql.Append(";");

    return sql.ToString();
}

        /// <summary>
        /// Every FOLDER_PATH currently in FILE_BATCH_FOLDER at the YEAR_MONTH level - added
        /// 2026-08-21 (see notes/Detail_Table_Missing_Entry.md), the folder-level counterpart to
        /// GetAllHeaderClients above: covers a folder record being deleted while its client's HEADER
        /// row still exists (a narrower, still-explicitly-reported scenario), which GetAllHeaderClients
        /// alone would not catch.
        /// </summary>
        public static string GetAllYearMonthFolderPaths(
            SnowflakeConfig cfg)
        {
            StringBuilder sql =
                new StringBuilder();

            sql.Append("SELECT FOLDER_PATH FROM ");
            sql.Append(cfg.FullFolderTable);
            sql.Append(" WHERE FOLDER_LEVEL=");
            sql.Append(Sql(FolderLevels.YearMonth));
            sql.Append(";");

            return sql.ToString();
        }

        /// <summary>
        /// Every year-month folder path with its FILE_BATCH_DETAIL row count (0 when none): the
        /// inventory checkpoint reprocesses a folder whose rows were deleted (2026-11-12).
        /// </summary>
        public static string GetYearMonthDetailCounts(
            SnowflakeConfig cfg)
        {
            StringBuilder sql =
                new StringBuilder();

            sql.Append("SELECT f.FOLDER_PATH, COUNT(d.DETAIL_ID) FROM ");
            sql.Append(cfg.FullFolderTable);
            sql.Append(" f LEFT JOIN ");
            sql.Append(cfg.FullDetailTable);
            sql.Append(" d ON d.FOLDER_ID = f.FOLDER_ID WHERE f.FOLDER_LEVEL=");
            sql.Append(Sql(FolderLevels.YearMonth));
            sql.Append(" GROUP BY f.FOLDER_PATH;");

            return sql.ToString();
        }

        #endregion

                #region DETAIL

        public static string InsertDetail(
    SnowflakeConfig cfg,
    DetailRecord detail)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("INSERT INTO ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" (");

    sql.Append("FOLDER_ID,");

    sql.Append("ORIGINAL_FILE_NAME,");

    sql.Append("CURRENT_FILE_NAME,");

    sql.Append("FILE_TYPE,");

    sql.Append("FILE_EXTENSION,");

    sql.Append("ORIGINAL_PATH,");

    sql.Append("CURRENT_PATH,");

    sql.Append("QUARANTINE_PATH,");

    sql.Append("STAGE_PATH,");

    sql.Append("ARCHIVE_PATH,");

    sql.Append("FILE_SIZE_KB,");

    sql.Append("LAST_MODIFIED,");

    sql.Append("FILE_HASH,");

    sql.Append("DATE_PATTERN,");

    sql.Append("VALID_DATE_FLAG,");

    sql.Append("VALIDATION_MESSAGE,");

    sql.Append("FILE_STATUS,");

    sql.Append("AUTO_REJECT_FLAG,");

    sql.Append("APPROVAL_STATUS,");

    sql.Append("RENAME_REQUIRED_FLAG,");

    sql.Append("RENAME_STATUS,");

    sql.Append("INGESTION_STATUS,");

    sql.Append("ROW_COUNT,");

    sql.Append("ERROR_MESSAGE");

    sql.Append(") VALUES (");

    sql.Append(detail.FolderId);

    sql.Append(",");

    sql.Append(Sql(detail.OriginalFileName));

    sql.Append(",");

    sql.Append(Sql(detail.CurrentFileName));

    sql.Append(",");

    sql.Append(Sql(detail.FileType));

    sql.Append(",");

    sql.Append(Sql(detail.FileExtension));

    sql.Append(",");

    sql.Append(Sql(detail.OriginalPath));

    sql.Append(",");

    sql.Append(Sql(detail.CurrentPath));

    sql.Append(",");

    sql.Append(Sql(detail.QuarantinePath));

    sql.Append(",");

    sql.Append(Sql(detail.StagePath));

    sql.Append(",");

    sql.Append(Sql(detail.ArchivePath));

    sql.Append(",");

    sql.Append(detail.FileSizeKb);

    sql.Append(",");

    sql.Append(Sql(detail.LastModified));

    sql.Append(",");

    sql.Append(Sql(detail.FileHash));

    sql.Append(",");

    sql.Append(Sql(detail.DatePattern));

    sql.Append(",");

    sql.Append(Sql(detail.ValidDateFlag));

    sql.Append(",");

    sql.Append(Sql(detail.ValidationMessage));

    sql.Append(",");

    sql.Append(Sql(detail.FileStatus));

    sql.Append(",");

    sql.Append(Sql(detail.AutoRejectFlag));

    sql.Append(",");

    sql.Append(Sql(detail.ApprovalStatus));

    sql.Append(",");

    sql.Append(Sql(detail.RenameRequiredFlag));

    sql.Append(",");

    sql.Append(Sql(detail.RenameStatus));

    sql.Append(",");

    sql.Append(Sql(detail.IngestionStatus));

    sql.Append(",");

    sql.Append(detail.RowCount);

    sql.Append(",");

    sql.Append(Sql(detail.ErrorMessage));

    sql.Append(");");

    return sql.ToString();
}

/// <summary>
/// Multi-row VALUES insert for FILE_BATCH_DETAIL - same column set as InsertDetail, full parity
/// so this is a drop-in replacement for inserting N records in one round trip instead of N.
/// </summary>
public static string InsertDetailBatch(
    SnowflakeConfig cfg,
    IEnumerable<DetailRecord> records)
{
    StringBuilder sql =
        new StringBuilder();

    sql.Append(
        "INSERT INTO ");

    sql.Append(cfg.FullDetailTable);

    sql.AppendLine();

    sql.AppendLine("(");

    sql.AppendLine("FOLDER_ID,");
    sql.AppendLine("ORIGINAL_FILE_NAME,");
    sql.AppendLine("CURRENT_FILE_NAME,");
    sql.AppendLine("FILE_TYPE,");
    sql.AppendLine("FILE_EXTENSION,");
    sql.AppendLine("ORIGINAL_PATH,");
    sql.AppendLine("CURRENT_PATH,");
    sql.AppendLine("QUARANTINE_PATH,");
    sql.AppendLine("STAGE_PATH,");
    sql.AppendLine("ARCHIVE_PATH,");
    sql.AppendLine("FILE_SIZE_KB,");
    sql.AppendLine("LAST_MODIFIED,");
    sql.AppendLine("FILE_HASH,");
    sql.AppendLine("DATE_PATTERN,");
    sql.AppendLine("VALID_DATE_FLAG,");
    sql.AppendLine("VALIDATION_MESSAGE,");
    sql.AppendLine("FILE_STATUS,");
    sql.AppendLine("AUTO_REJECT_FLAG,");
    sql.AppendLine("APPROVAL_STATUS,");
    sql.AppendLine("RENAME_REQUIRED_FLAG,");
    sql.AppendLine("RENAME_STATUS,");
    sql.AppendLine("INGESTION_STATUS,");
    sql.AppendLine("ROW_COUNT,");
    sql.AppendLine("ERROR_MESSAGE");

    sql.AppendLine(")");

    sql.AppendLine("VALUES");

    bool first = true;

    foreach (DetailRecord r in records)
    {
        if (!first)
        {
            sql.AppendLine(",");
        }

        first = false;

        sql.Append("(");

        sql.Append(r.FolderId);
        sql.Append(",");
        sql.Append(Sql(r.OriginalFileName));
        sql.Append(",");
        sql.Append(Sql(r.CurrentFileName));
        sql.Append(",");
        sql.Append(Sql(r.FileType));
        sql.Append(",");
        sql.Append(Sql(r.FileExtension));
        sql.Append(",");
        sql.Append(Sql(r.OriginalPath));
        sql.Append(",");
        sql.Append(Sql(r.CurrentPath));
        sql.Append(",");
        sql.Append(Sql(r.QuarantinePath));
        sql.Append(",");
        sql.Append(Sql(r.StagePath));
        sql.Append(",");
        sql.Append(Sql(r.ArchivePath));
        sql.Append(",");
        sql.Append(r.FileSizeKb);
        sql.Append(",");
        sql.Append(Sql(r.LastModified));
        sql.Append(",");
        sql.Append(Sql(r.FileHash));
        sql.Append(",");
        sql.Append(Sql(r.DatePattern));
        sql.Append(",");
        sql.Append(Sql(r.ValidDateFlag));
        sql.Append(",");
        sql.Append(Sql(r.ValidationMessage));
        sql.Append(",");
        sql.Append(Sql(r.FileStatus));
        sql.Append(",");
        sql.Append(Sql(r.AutoRejectFlag));
        sql.Append(",");
        sql.Append(Sql(r.ApprovalStatus));
        sql.Append(",");
        sql.Append(Sql(r.RenameRequiredFlag));
        sql.Append(",");
        sql.Append(Sql(r.RenameStatus));
        sql.Append(",");
        sql.Append(Sql(r.IngestionStatus));
        sql.Append(",");
        sql.Append(r.RowCount);
        sql.Append(",");
        sql.Append(Sql(r.ErrorMessage));

        sql.Append(")");
    }

    sql.Append(";");

    return sql.ToString();
}



        public static string GetDetailId(
    SnowflakeConfig cfg,
    long folderId,
    string fileHash)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT DETAIL_ID ");

    sql.Append("FROM ");

    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE ");

    sql.Append("FOLDER_ID=");

    sql.Append(folderId);

    sql.Append(" AND ");

    sql.Append("FILE_HASH=");

    sql.Append(Sql(fileHash));

    sql.Append(" LIMIT 1;");

    return sql.ToString();
}

public static string GetDetailIdsBatch(
    SnowflakeConfig cfg,
    long folderId,
    IEnumerable<string> hashes)
{
    StringBuilder sql =
        new StringBuilder();

    sql.Append("SELECT DETAIL_ID,FILE_HASH ");

    sql.Append("FROM ");

    sql.Append(cfg.FullDetailTable);

    // FOLDER_ID scoping added 2026-08-21 (see notes/Missing_Run5.md) - without it, a hash that
    // ALSO happens to exist under a completely different folder (a byte-identical file in a
    // different client's folder) would have its DETAIL_ID looked up ambiguously, potentially
    // returning another folder's row instead of the one just inserted for THIS folder. See the
    // matching fix on DetailExistsBatch below for the more serious half of this same root cause.
    sql.Append(" WHERE FOLDER_ID=");
    sql.Append(folderId);
    sql.Append(" AND FILE_HASH IN (");

    bool first=true;

    foreach(string hash in hashes)
    {
        if(!first)
            sql.Append(",");

        first=false;

        sql.Append(Sql(hash));
    }

    sql.Append(")");

    return sql.ToString();
}

        public static string DetailExists(
            SnowflakeConfig cfg,
            long folderId,
            string fileHash)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("SELECT COUNT(*) ");

            sql.Append("FROM ");

            sql.Append(cfg.FullDetailTable);

            sql.Append(" WHERE ");

            sql.Append("FOLDER_ID=");
            sql.Append(folderId);

            sql.Append(" AND ");

            sql.Append("FILE_HASH=");
            sql.Append(Sql(fileHash));

            sql.Append(";");

            return sql.ToString();
        }

        /// <summary>
        /// Finds any existing row(s) for these exact filenames in this folder, regardless of hash -
        /// added 2026-08-21 (see notes/Detail_Table_Missing_Entry.md) to detect a "revision": a file
        /// whose CONTENT changed since it was last scanned (same folder + filename, different hash -
        /// e.g. the source file was regenerated/overwritten between two runs). Matches on
        /// ORIGINAL_FILE_NAME specifically (not CURRENT_FILE_NAME), since RenameService only ever
        /// changes CURRENT_FILE_NAME for an SME-approved rename - ORIGINAL_FILE_NAME is a stable
        /// identity for "this physical file slot" that a rename does not disturb.
        /// </summary>
        public static string FindDetailByFilenames(
            SnowflakeConfig cfg,
            long folderId,
            IEnumerable<string> filenames)
        {
            StringBuilder sql =
                new StringBuilder();

            sql.Append("SELECT ORIGINAL_FILE_NAME,DETAIL_ID,FILE_HASH ");
            sql.Append("FROM ");
            sql.Append(cfg.FullDetailTable);
            sql.Append(" WHERE FOLDER_ID=");
            sql.Append(folderId);
            sql.Append(" AND ORIGINAL_FILE_NAME IN (");

            bool first = true;

            foreach (string filename in filenames)
            {
                if (!first)
                {
                    sql.Append(",");
                }

                first = false;

                sql.Append(Sql(filename));
            }

            sql.Append(")");

            return sql.ToString();
        }

        /// <summary>
        /// Refreshes an existing DETAIL row in place for a "revision" (see FindDetailByFilenames) -
        /// added 2026-08-21 (see notes/Detail_Table_Missing_Entry.md) so a file whose content changed
        /// since last scan gets its ONE row updated to reflect the latest state, instead of a second,
        /// duplicate row being inserted alongside the stale original. Refreshes every field that a
        /// fresh scan could plausibly change (paths, size, hash, validation, status) - deliberately
        /// leaves APPROVAL_STATUS/RENAME_STATUS/INGESTION_STATUS history fields
        /// (APPROVED_BY/APPROVED_DATE/RENAMED_BY/etc.) untouched only when the record is moving back
        /// to New/AutoRejected (the caller sets those same New/AutoRejected values on the record being
        /// passed in, same as a fresh insert would), so this intentionally re-opens the workflow for
        /// the revised content rather than preserving a decision that was made against the OLD bytes.
        /// </summary>
        public static string UpdateDetailForRevision(
            SnowflakeConfig cfg,
            long detailId,
            DetailRecord record)
        {
            StringBuilder sql =
                new StringBuilder();

            sql.Append("UPDATE ");
            sql.Append(cfg.FullDetailTable);
            sql.Append(" SET ");

            sql.Append("CURRENT_FILE_NAME=").Append(Sql(record.CurrentFileName)).Append(",");
            sql.Append("FILE_TYPE=").Append(Sql(record.FileType)).Append(",");
            sql.Append("FILE_EXTENSION=").Append(Sql(record.FileExtension)).Append(",");
            sql.Append("ORIGINAL_PATH=").Append(Sql(record.OriginalPath)).Append(",");
            sql.Append("CURRENT_PATH=").Append(Sql(record.CurrentPath)).Append(",");
            sql.Append("QUARANTINE_PATH=").Append(Sql(record.QuarantinePath)).Append(",");
            sql.Append("STAGE_PATH=").Append(Sql(record.StagePath)).Append(",");
            sql.Append("ARCHIVE_PATH=").Append(Sql(record.ArchivePath)).Append(",");
            sql.Append("FILE_SIZE_KB=").Append(record.FileSizeKb).Append(",");
            sql.Append("LAST_MODIFIED=").Append(Sql(record.LastModified)).Append(",");
            sql.Append("FILE_HASH=").Append(Sql(record.FileHash)).Append(",");
            sql.Append("DATE_PATTERN=").Append(Sql(record.DatePattern)).Append(",");
            sql.Append("VALID_DATE_FLAG=").Append(Sql(record.ValidDateFlag)).Append(",");
            sql.Append("VALIDATION_MESSAGE=").Append(Sql(record.ValidationMessage)).Append(",");
            sql.Append("FILE_STATUS=").Append(Sql(record.FileStatus)).Append(",");
            sql.Append("AUTO_REJECT_FLAG=").Append(Sql(record.AutoRejectFlag)).Append(",");
            sql.Append("APPROVAL_STATUS=").Append(Sql(record.ApprovalStatus)).Append(",");
            sql.Append("RENAME_REQUIRED_FLAG=").Append(Sql(record.RenameRequiredFlag)).Append(",");
            sql.Append("RENAME_STATUS=").Append(Sql(record.RenameStatus)).Append(",");
            sql.Append("INGESTION_STATUS=").Append(Sql(record.IngestionStatus)).Append(",");
            sql.Append("ROW_COUNT=").Append(record.RowCount).Append(",");
            sql.Append("ERROR_MESSAGE=").Append(Sql(record.ErrorMessage)).Append(",");
            sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE DETAIL_ID=");
            sql.Append(detailId);
            sql.Append(";");

            return sql.ToString();
        }

        /// <summary>
        /// FOLDER_ID-scoped (2026-08-21, see notes/Missing_Run5.md) - previously this matched
        /// FILE_HASH alone across the WHOLE table, meaning a file that is byte-for-byte identical
        /// to a file already registered under a DIFFERENT client/folder (a common occurrence for
        /// template/boilerplate reports, or zero-byte "no data this period" placeholder files) was
        /// treated as an already-existing duplicate of THIS folder's file and silently, permanently
        /// skipped - never inserted, no error logged, and the folder still checkpointed "done"
        /// (MarkFolderDoneIfClean only looks at FailedFiles/SuspectDuplicateFiles, neither of which
        /// this incremented). Once Snowflake had ANY row with that hash, this stayed true forever,
        /// on every future rerun, independent of deleting organized/quarantine locally - this is the
        /// single best-fitting explanation found so far for files that stayed missing from
        /// FILE_BATCH_DETAIL across many consecutive full reruns despite HEADER/FOLDER rows being
        /// correct and zero WARNING/ERROR lines ever appearing for them. The singular DetailExists
        /// (used by the non-batch path) already correctly scoped by FOLDER_ID - this batch version
        /// had silently diverged from it. See the matching FileInventoryProcessor.DuplicateCache fix
        /// (Services/FileInventoryProcessor.cs) for the in-memory half of the same root cause - the
        /// SQL fix alone is not sufficient, since DuplicateCache is also shared/hash-keyed across
        /// every client processed in the same run, independent of what this query returns.
        /// </summary>
        public static string DetailExistsBatch(
    SnowflakeConfig cfg,
    long folderId,
    IEnumerable<string> hashes)
{
    StringBuilder sql =
        new StringBuilder();

    sql.Append("SELECT FILE_HASH ");
    sql.Append("FROM ");
    sql.Append(cfg.FullDetailTable);
    sql.Append(" WHERE FOLDER_ID=");
    sql.Append(folderId);
    sql.Append(" AND FILE_HASH IN (");

    bool first = true;

    foreach (string hash in hashes)
    {
        if (!first)
        {
            sql.Append(",");
        }

        first = false;

        sql.Append(Sql(hash));
    }

    sql.Append(")");

    return sql.ToString();
}

        public static string UpdateApprovalStatus(
            SnowflakeConfig cfg,
            long detailId,
            string status,
            string approvedBy)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");

            sql.Append(cfg.FullDetailTable);

            sql.Append(" SET ");

            sql.Append("APPROVAL_STATUS=");
            sql.Append(Sql(status));

            sql.Append(",");

            sql.Append("APPROVED_BY=");
            sql.Append(Sql(approvedBy));

            sql.Append(",");

            sql.Append("APPROVED_DATE=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE DETAIL_ID=");

            sql.Append(detailId);

            sql.Append(";");

            return sql.ToString();
        }

        public static string UpdateCurrentFileName(
    SnowflakeConfig cfg,
    long detailId,
    string currentFileName)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("CURRENT_FILE_NAME=");
    sql.Append(Sql(currentFileName));

    sql.Append(",");

    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}

        public static string UpdateCurrentPath(
    SnowflakeConfig cfg,
    long detailId,
    string currentPath)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("CURRENT_PATH=");
    sql.Append(Sql(currentPath));

    sql.Append(",");

    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}


        public static string ClearQuarantinePath(
    SnowflakeConfig cfg,
    long detailId)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("QUARANTINE_PATH=NULL,");

    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}

public static string FinishRename(
    SnowflakeConfig cfg,
    long detailId,
    string currentFileName,
    string currentPath)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("CURRENT_FILE_NAME=");
    sql.Append(Sql(currentFileName));

    sql.Append(",");

    sql.Append("CURRENT_PATH=");
    sql.Append(Sql(currentPath));

    sql.Append(",");

    sql.Append("RENAME_STATUS='COMPLETED'");

    sql.Append(",");

    sql.Append("FILE_STATUS='READY_FOR_UPLOAD'");

    sql.Append(",");

    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}

        public static string CompleteRename(
    SnowflakeConfig cfg,
    long detailId)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("RENAME_STATUS='COMPLETED',");

    sql.Append("FILE_STATUS='PENDING_APPROVAL',");

    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}

public static string GetStageUploadJobs(
    SnowflakeConfig cfg)
{
    StringBuilder sql =
        new StringBuilder();

    sql.Append("SELECT ");

    sql.Append("DETAIL_ID,");

    sql.Append("FOLDER_ID,");

    sql.Append("CURRENT_FILE_NAME,");

    sql.Append("CURRENT_PATH,");

    sql.Append("STAGE_PATH,");

    sql.Append("ARCHIVE_PATH ");

    sql.Append("FROM ");

    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE ");

sql.Append("APPROVAL_STATUS='APPROVED' ");

sql.Append("AND (");

sql.Append("RENAME_STATUS='NOT_REQUIRED' ");

sql.Append("OR ");

sql.Append("RENAME_STATUS='COMPLETED'");

sql.Append(") ");

sql.Append("AND ");

// FAILED is retryable, not terminal (2026-09-01, notes/Issues_Encountered.md). When the
// downstream MDM load rejects a file it sets INGESTION_STATUS='FAILED', FILE_STATUS='NEW',
// APPROVAL_STATUS='PENDING' - putting the row back in front of the SME. Once they re-approve
// it, it has to be uploadable again; with only NOT_STARTED accepted here it never would have
// been, and the file would have sat approved-but-ignored forever.
//
// The APPROVAL_STATUS='APPROVED' and FILE_STATUS conditions still apply, so a FAILED row is
// only re-selected after a human has actually put it back into an approved state.
sql.Append("INGESTION_STATUS IN ('");
sql.Append(StatusConstants.IngestionStatus.NotStarted);
sql.Append("','");
sql.Append(StatusConstants.IngestionStatus.Failed);
sql.Append("') ");

            sql.Append("AND (");

            sql.Append("FILE_STATUS='READY_FOR_UPLOAD'");

            sql.Append("OR ");

            sql.Append("FILE_STATUS='APPROVED'");

            sql.Append(") ");


            sql.Append("ORDER BY DETAIL_ID;");

    return sql.ToString();
}


        public static string GetRenameFiles(
    SnowflakeConfig cfg)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT ");

    sql.Append("DETAIL_ID,");

    sql.Append("ORIGINAL_FILE_NAME,");

    sql.Append("CURRENT_FILE_NAME,");

    sql.Append("ORIGINAL_PATH,");

    sql.Append("CURRENT_PATH,");

    sql.Append("QUARANTINE_PATH,");

    sql.Append("APPROVED_BY ");

    sql.Append("FROM ");

    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE ");

    sql.Append("RENAME_STATUS='READY' ");

    sql.Append("AND ");

    sql.Append("FILE_STATUS='AUTO_REJECTED';");

    return sql.ToString();
}

        public static string GetRenameJobs(
    SnowflakeConfig cfg)
{
    StringBuilder sql =
        new StringBuilder();

    sql.Append("SELECT ");

    sql.Append("DETAIL_ID,");

    sql.Append("FOLDER_ID,");

    sql.Append("ORIGINAL_FILE_NAME,");

    sql.Append("CURRENT_FILE_NAME,");

    sql.Append("ORIGINAL_PATH,");

    sql.Append("CURRENT_PATH,");

    sql.Append("QUARANTINE_PATH,");

    sql.Append("APPROVED_BY ");

    sql.Append("FROM ");

    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE ");

    sql.Append("RENAME_STATUS='READY' ");

    sql.Append("AND ");

    sql.Append("APPROVAL_STATUS='APPROVED' ");

    sql.Append("AND ");

    sql.Append("FILE_STATUS='AUTO_REJECTED';");

    return sql.ToString();
}

/// <summary>
/// Records a successful PUT into the Landing stage - and NOTHING MORE.
///
/// Reworked 2026-09-01 (notes/Issues_Encountered.md). It used to archive the file and declare
/// INGESTION_STATUS='COMPLETED' the moment the PUT succeeded, which claimed the downstream MDM
/// load had happened when all that had actually happened was a file copy into a stage. The row
/// now parks at STAGED/INPIPELINE and the file stays where it is; the AI solution app moves it to
/// COMPLETED or FAILED once it has really loaded the data, and only then does
/// ArchiveCompletedService archive the file (see ArchiveCompleted below).
///
/// STAGE_FILE_NAME is written HERE, where the name is actually computed, so it can never drift
/// from what was really uploaded - that column is what the downstream app joins on.
/// </summary>
/// <summary>
/// Rows the downstream MDM load has finished with successfully, and whose file is therefore now
/// safe to archive. Added 2026-09-01 (notes/Issues_Encountered.md).
///
/// FILE_STATUS is checked as well as INGESTION_STATUS so a row that has already been archived (or
/// purged, or rejected) is never picked up a second time.
/// </summary>
public static string GetCompletedForArchive(
    SnowflakeConfig cfg,
    int limit)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT DETAIL_ID, CURRENT_PATH, CURRENT_FILE_NAME, STAGE_FILE_NAME FROM ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE INGESTION_STATUS='");
    sql.Append(StatusConstants.IngestionStatus.Completed);
    sql.Append("' AND FILE_STATUS='");
    sql.Append(StatusConstants.FileStatus.InPipeline);
    sql.Append("'");

    if (limit > 0)
    {
        sql.Append(" LIMIT ");
        sql.Append(limit);
    }

    return sql.ToString();
}

/// <summary>
/// Archives a row whose downstream load has completed - the second half of what FinishUpload used
/// to do all at once (2026-09-01).
/// </summary>
public static string ArchiveCompleted(
    SnowflakeConfig cfg,
    long detailId,
    string archivePath)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("ARCHIVE_PATH=");
    sql.Append(Sql(archivePath));

    sql.Append(",");

    sql.Append("CURRENT_PATH=");
    sql.Append(Sql(archivePath));

    sql.Append(",");

    sql.Append("FILE_STATUS='");
    sql.Append(StatusConstants.FileStatus.Archived);
    sql.Append("',");

    sql.Append("ARCHIVED_DATE=CURRENT_TIMESTAMP(),");

    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);

    return sql.ToString();
}

public static string FinishUpload(
    SnowflakeConfig cfg,
    long detailId,
    string stagePath,
    string stageFileName)
{
    StringBuilder sql =
        new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("STAGE_PATH=");
    sql.Append(Sql(stagePath));

    sql.Append(",");

    sql.Append("STAGE_FILE_NAME=");
    sql.Append(Sql(stageFileName));

    sql.Append(",");

    sql.Append("FILE_STATUS='");
    sql.Append(StatusConstants.FileStatus.InPipeline);
    sql.Append("',");

    sql.Append("INGESTION_STATUS='");
    sql.Append(StatusConstants.IngestionStatus.Staged);
    sql.Append("',");

    sql.Append("ERROR_MESSAGE=NULL,");

    sql.Append("INGESTION_END_TIME=CURRENT_TIMESTAMP(),");

    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");

    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}



        public static string GetApprovedFiles(
    SnowflakeConfig cfg)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT ");

    sql.Append("DETAIL_ID,");

    sql.Append("CURRENT_FILE_NAME,");

    sql.Append("CURRENT_PATH,");

    sql.Append("STAGE_PATH,");

    sql.Append("ARCHIVE_PATH ");

    sql.Append("FROM ");

    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE ");

    sql.Append("APPROVAL_STATUS='APPROVED' ");

    sql.Append("AND ");

    sql.Append("INGESTION_STATUS='NOT_STARTED';");

    return sql.ToString();
}


        public static string UpdateRename(
    SnowflakeConfig cfg,
    long detailId,
    string currentFileName,
    string currentPath,
    string approvedBy)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");

    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("CURRENT_FILE_NAME=");
    sql.Append(Sql(currentFileName));

    sql.Append(",");

    sql.Append("CURRENT_PATH=");
    sql.Append(Sql(currentPath));

    sql.Append(",");

    sql.Append("RENAME_STATUS='COMPLETED',");

    sql.Append("RENAME_REQUIRED_FLAG='N',");

    sql.Append("AUTO_REJECT_FLAG='N',");

    sql.Append("APPROVAL_STATUS='APPROVED',");

    sql.Append("FILE_STATUS='PENDING_APPROVAL',");

    sql.Append("RENAMED_BY=");
    sql.Append(Sql(approvedBy));

    sql.Append(",");

    sql.Append("RENAMED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");

    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}

        public static string UpdateQuarantinePath(
    SnowflakeConfig cfg,
    long detailId,
    string quarantinePath)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");

    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("QUARANTINE_PATH=");

    sql.Append(Sql(quarantinePath));

    sql.Append(" WHERE DETAIL_ID=");

    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}

        

        public static string UpdateArchivePath(
    SnowflakeConfig cfg,
    long detailId,
    string archivePath)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");

    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("ARCHIVE_PATH=");

    sql.Append(Sql(archivePath));

    sql.Append(",");

    sql.Append("ARCHIVED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");

    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}



        public static string UpdateIngestionStatus(
    SnowflakeConfig cfg,
    long detailId,
    string status,
    long rowCount)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("INGESTION_STATUS=");
    sql.Append(Sql(status));

    sql.Append(",");

    sql.Append("ROW_COUNT=");
    sql.Append(rowCount);

    sql.Append(",");

    sql.Append("INGESTION_END_TIME=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}

        public static string UpdateIngestionStart(
            SnowflakeConfig cfg,
            long detailId)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");

            sql.Append(cfg.FullDetailTable);

            sql.Append(" SET ");

            sql.Append(" INGESTION_STATUS='IN_PROGRESS', ");

            sql.Append("INGESTION_START_TIME=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE DETAIL_ID=");

            sql.Append(detailId);

            sql.Append(";");

            return sql.ToString();
        }

        /// <summary>
        /// Counts rows left at INGESTION_STATUS='IN_PROGRESS' - a row only sits in that status
        /// between UpdateIngestionStart and the upload transaction's commit/rollback, so any row
        /// found there at the START of a run is a leftover from a previous run that was killed
        /// mid-upload (process crash, server restart, ...), not work in progress THIS run.
        /// </summary>
        public static string CountStuckIngestion(
            SnowflakeConfig cfg)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("SELECT COUNT(*) FROM ");

            sql.Append(cfg.FullDetailTable);

            sql.Append(" WHERE INGESTION_STATUS='IN_PROGRESS';");

            return sql.ToString();
        }

        /// <summary>
        /// Resets rows stuck at INGESTION_STATUS='IN_PROGRESS' back to NOT_STARTED so
        /// GetStageUploadJobs picks them up again - see CountStuckIngestion.
        /// </summary>
        public static string ResetStuckIngestion(
            SnowflakeConfig cfg)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");

            sql.Append(cfg.FullDetailTable);

            sql.Append(" SET ");

            sql.Append("INGESTION_STATUS='NOT_STARTED', ");

            sql.Append("INGESTION_START_TIME=NULL");

            sql.Append(" WHERE INGESTION_STATUS='IN_PROGRESS';");

            return sql.ToString();
        }

        /// <summary>
        /// One row back from IN_PROGRESS to NOT_STARTED, leaving FILE_STATUS / APPROVAL_STATUS exactly
        /// as the SME left them (2026-10-15). Used when an upload is postponed because the snow CLI
        /// itself cannot start - nothing is wrong with the file or the approval, so the row must stay
        /// approved and simply be picked up again on the next pass. Guarded on IN_PROGRESS so it can
        /// never undo a row another step has moved on since.
        /// </summary>
        public static string ResetIngestionStart(
            SnowflakeConfig cfg,
            long detailId)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");

            sql.Append(cfg.FullDetailTable);

            sql.Append(" SET ");

            sql.Append("INGESTION_STATUS='NOT_STARTED', ");

            sql.Append("INGESTION_START_TIME=NULL");

            sql.Append(" WHERE DETAIL_ID=");

            sql.Append(detailId);

            sql.Append(" AND INGESTION_STATUS='IN_PROGRESS';");

            return sql.ToString();
        }

        /// <summary>
        /// A Landing-stage upload that failed (after RetryPolicy's own retries) - reworked
        /// 2026-10-14 (notes/enableless.md): "if the file upload gets failed make sure the file is
        /// listed in the approve or reject grid ... and also it should list the file again for
        /// approve".
        ///
        /// It used to set FILE_STATUS='FAILED', a status nothing ever selects again, so a failed
        /// upload simply disappeared from the approval app and the file sat in the normalized tree
        /// forever. It now returns the row to exactly the state the downstream MDM load already uses
        /// for ITS failures (see ArchiveCompletedService): FILE_STATUS='NEW' +
        /// APPROVAL_STATUS='PENDING' puts it back in the approve/reject grid, INGESTION_STATUS='FAILED'
        /// is what the grid colours red, and ERROR_MESSAGE says why. Re-approving it makes it
        /// uploadable again - GetStageUploadJobs already accepts INGESTION_STATUS='FAILED'.
        ///
        /// RENAME_STATUS is left alone: a renamed file keeps its corrected name and
        /// RENAME_STATUS='COMPLETED', which GetStageUploadJobs accepts.
        /// </summary>
        public static string MarkUploadFailed(
    SnowflakeConfig cfg,
    long detailId,
    string error)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("FILE_STATUS='");
    sql.Append(StatusConstants.FileStatus.New);
    sql.Append("',");

    sql.Append("APPROVAL_STATUS='");
    sql.Append(StatusConstants.ApprovalStatus.Pending);
    sql.Append("',");

    sql.Append("INGESTION_STATUS='");
    sql.Append(StatusConstants.IngestionStatus.Failed);
    sql.Append("',");

    sql.Append("ERROR_MESSAGE=");
    sql.Append(Sql(Truncate("Landing stage upload failed: " + (error ?? ""), 2000)));

    sql.Append(",");

    sql.Append("INGESTION_END_TIME=CURRENT_TIMESTAMP(),");

    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);

    sql.Append(";");

    return sql.ToString();
}

        private static string Truncate(string value, int max)
        {
            value = (value ?? "").Replace("\r", " ").Replace("\n", " ");

            return value.Length <= max ? value : value.Substring(0, max);
        }

        /// <summary>
        /// Rows an SME REJECTED in the approval app, whose physical file has NOT yet been moved to
        /// Config.ArchiveRejectRoot. Added 2026-08-28 - see RejectedFileArchiveService.
        ///
        /// Keyed on APPROVAL_STATUS='REJECTED' because that is the SME's actual decision, and it is
        /// what the Streamlit app sets; FILE_STATUS is only used NEGATIVELY here, to exclude rows
        /// this service (or the retention pass after it) has already dealt with. That ordering
        /// matters: a rejected row may still carry whatever FILE_STATUS it had when it was
        /// rejected (NEW, PENDING_APPROVAL, AUTO_REJECTED, ...), so selecting on a positive
        /// FILE_STATUS value would silently miss most rejections.
        ///
        /// Both path columns are returned - a rejected file sits in QUARANTINE_PATH if it was
        /// auto-quarantined, otherwise in CURRENT_PATH (see RejectedFileJob).
        /// </summary>
        public static string GetRejectedFileJobs(
    SnowflakeConfig cfg)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT ");

    sql.Append("DETAIL_ID,");
    sql.Append("CURRENT_FILE_NAME,");
    sql.Append("CURRENT_PATH,");
    sql.Append("QUARANTINE_PATH ");

    sql.Append("FROM ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE ");

    sql.Append("APPROVAL_STATUS='REJECTED' ");

    sql.Append("AND (FILE_STATUS IS NULL OR FILE_STATUS NOT IN (");
    sql.Append("'REJECTED_ARCHIVED','REJECTED_PURGED','ARCHIVED','PURGED','EMPTY_FILE'");
    sql.Append(")) ");

    sql.Append("ORDER BY DETAIL_ID;");

    return sql.ToString();
}

        /// <summary>
        /// Registered empty (0-byte) files (2026-11-05, see EmptyFileCleanupService): FILE_HASH is the
        /// SHA-256 of zero bytes, and the row is not on its way through, or past, the stage. Rows the
        /// 2026-11-05 build marked EMPTY_FILE are included since 2026-11-19, so they are deleted too.
        /// Same columns as GetRejectedFileJobs so RejectedFileJobMapper maps it.
        /// </summary>
        public static string GetEmptyFileJobs(
    SnowflakeConfig cfg,
    string emptyHash)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT ");

    sql.Append("DETAIL_ID,");
    sql.Append("CURRENT_FILE_NAME,");
    sql.Append("CURRENT_PATH,");
    sql.Append("QUARANTINE_PATH ");

    sql.Append("FROM ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE ");

    sql.Append("LOWER(FILE_HASH)=");
    sql.Append(Sql(emptyHash.ToLowerInvariant()));
    sql.Append(" AND COALESCE(FILE_STATUS,'') NOT IN (");
    sql.Append("'STAGED','INPIPELINE','ARCHIVED','PURGED','REJECTED_ARCHIVED','REJECTED_PURGED'");
    sql.Append(") AND COALESCE(INGESTION_STATUS,'') NOT IN (");
    sql.Append("'UPLOADING','SUCCESS','STAGED','COMPLETED'");
    sql.Append(") AND STAGE_FILE_NAME IS NULL ");

    sql.Append("ORDER BY DETAIL_ID;");

    return sql.ToString();
}

        /// <summary>
        /// Deletes the FILE_ACTIVITY_LOG rows of registered empty files (2026-11-19). Re-checks the
        /// empty hash through the detail table, so a stale id list can never delete another row's
        /// activity. Run before <see cref="DeleteEmptyFileRows"/>, in the same transaction.
        /// </summary>
        public static string DeleteEmptyFileActivity(
    SnowflakeConfig cfg,
    IEnumerable<long> detailIds,
    string emptyHash)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("DELETE FROM ");
    sql.Append(cfg.FullActivityTable);
    sql.Append(" WHERE DETAIL_ID IN (SELECT DETAIL_ID FROM ");
    sql.Append(cfg.FullDetailTable);
    sql.Append(" WHERE ");
    sql.Append(EmptyFileRowCondition(detailIds, emptyHash));
    sql.Append(");");

    return sql.ToString();
}

        /// <summary>
        /// Deletes the FILE_BATCH_DETAIL rows of registered empty files (2026-11-19, user request:
        /// "delete them from the tables"; the 2026-11-05 build only marked them EMPTY_FILE). Re-checks
        /// the empty hash and that the row never reached the stage.
        /// </summary>
        public static string DeleteEmptyFileRows(
    SnowflakeConfig cfg,
    IEnumerable<long> detailIds,
    string emptyHash)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("DELETE FROM ");
    sql.Append(cfg.FullDetailTable);
    sql.Append(" WHERE ");
    sql.Append(EmptyFileRowCondition(detailIds, emptyHash));
    sql.Append(";");

    return sql.ToString();
}

private static string EmptyFileRowCondition(
    IEnumerable<long> detailIds,
    string emptyHash)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("LOWER(FILE_HASH)=");
    sql.Append(Sql(emptyHash.ToLowerInvariant()));
    sql.Append(" AND STAGE_FILE_NAME IS NULL");
    sql.Append(" AND COALESCE(FILE_STATUS,'') NOT IN (");
    sql.Append("'STAGED','INPIPELINE','ARCHIVED','PURGED','REJECTED_ARCHIVED','REJECTED_PURGED'");
    sql.Append(") AND DETAIL_ID IN (");

    bool first = true;

    foreach (long id in detailIds)
    {
        if (!first)
        {
            sql.Append(",");
        }

        first = false;

        sql.Append(id);
    }

    sql.Append(")");

    return sql.ToString();
}

        /// <summary>
        /// Records that a rejected file has been moved into Config.ArchiveRejectRoot (2026-08-28).
        ///
        /// Deliberately reuses the EXISTING ARCHIVE_PATH / ARCHIVED_DATE columns rather than adding
        /// reject-specific ones: this needs no schema change to FILE_BATCH_DETAIL, and the two
        /// paths can never collide because a row is either ARCHIVED (uploaded then archived) or
        /// REJECTED_ARCHIVED (rejected then moved aside) - never both. FILE_STATUS is what keeps
        /// the two retention passes from seeing each other's rows.
        /// </summary>
        public static string MarkRejectedArchived(
    SnowflakeConfig cfg,
    long detailId,
    string archiveRejectPath)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("FILE_STATUS='REJECTED_ARCHIVED',");
    sql.Append("ARCHIVE_PATH=");
    sql.Append(Sql(archiveRejectPath));
    sql.Append(",");
    sql.Append("ARCHIVED_DATE=CURRENT_TIMESTAMP(),");
    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID=");
    sql.Append(detailId);
    sql.Append(";");

    return sql.ToString();
}

        /// <summary>
        /// Rows an SME REVOKED in the approval app - added 2026-09-16 (notes/Revoke.md). The button
        /// sets FILE_STATUS='REUPLOAD' on a row that was already ARCHIVED or REJECTED_ARCHIVED,
        /// meaning "the data loaded into MDM was wrong, bring this file back so it can go through
        /// again".
        ///
        /// ARCHIVE_PATH is where the file actually is, for BOTH cases: StageUploadService's archive
        /// path and RejectedFileArchiveService's reject-archive path deliberately share that one
        /// column (see MarkRejectedArchived). CURRENT_PATH and QUARANTINE_PATH are returned too
        /// because ARCHIVE_PATH can legitimately be blank - RejectedFileArchiveService writes an
        /// empty one for a file that was already gone from disk - and because CURRENT_PATH is what
        /// says where the file belongs in the normalized tree for a reject-archived row.
        /// </summary>
        public static string GetRevokedFileJobs(
            SnowflakeConfig cfg)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("SELECT ");

            sql.Append("DETAIL_ID,");
            sql.Append("CURRENT_FILE_NAME,");
            sql.Append("CURRENT_PATH,");
            sql.Append("ARCHIVE_PATH,");
            sql.Append("QUARANTINE_PATH,");
            sql.Append("FILE_HASH ");

            sql.Append("FROM ");
            sql.Append(cfg.FullDetailTable);

            sql.Append(" WHERE FILE_STATUS='");
            sql.Append(StatusConstants.FileStatus.Reupload);
            sql.Append("' ");

            sql.Append("ORDER BY DETAIL_ID;");

            return sql.ToString();
        }

        /// <summary>
        /// Puts a revoked row back at the START of the pipeline, once its file is physically back in
        /// the normalized tree (2026-09-16, notes/Revoke.md).
        ///
        /// Every column that describes the previous trip through the pipeline is cleared, because
        /// each one drives a later stage that must not fire on the strength of the old attempt:
        ///
        ///   FILE_STATUS='NEW' + APPROVAL_STATUS='PENDING'  the row reappears in Pending Review,
        ///                                                  which is the whole point of REVOKE
        ///   INGESTION_STATUS='NOT_STARTED'                 so StageUploadService can select it
        ///                                                  again once the SME re-approves
        ///   ARCHIVE_PATH / ARCHIVED_DATE cleared           the file is NOT archived any more;
        ///                                                  leaving ARCHIVED_DATE set would leave a
        ///                                                  retention clock running on a live file
        ///   QUARANTINE_PATH cleared                        the file is in the normalized tree now,
        ///                                                  not in quarantine
        ///   RENAME_STATUS='NOT_REQUIRED'                   a rename approved for the OLD attempt
        ///                                                  must not be replayed
        ///   ERROR_MESSAGE cleared                          any failure from the previous attempt no
        ///                                                  longer describes this row
        ///
        /// APPROVAL_STATUS is set here even though the UI already sets it, and that is not
        /// belt-and-braces: a REJECTED_ARCHIVED row carries APPROVAL_STATUS='REJECTED', and
        /// GetRejectedFileJobs selects on exactly "APPROVAL_STATUS='REJECTED' AND FILE_STATUS NOT IN
        /// (...archived...)". Setting FILE_STATUS='NEW' while leaving APPROVAL_STATUS='REJECTED'
        /// would therefore make RejectedFileArchiveService immediately archive the file again, in
        /// this same pass - a loop, not a restore.
        ///
        /// STAGE_PATH and STAGE_FILE_NAME are deliberately KEPT. They record the name this file was
        /// last staged under, which is real information for whoever re-approves it, FinishUpload
        /// overwrites both on the next upload, and PlacementReconciler uses "FILE_STATUS='NEW' with
        /// a STAGE_FILE_NAME" to recognise a file that has been through the pipeline before and must
        /// not be treated as a fresh mis-placement.
        /// </summary>
        public static string RestoreRevokedFile(
            SnowflakeConfig cfg,
            long detailId,
            string restoredPath)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");
            sql.Append(cfg.FullDetailTable);

            sql.Append(" SET ");

            sql.Append("FILE_STATUS='");
            sql.Append(StatusConstants.FileStatus.New);
            sql.Append("',");

            sql.Append("APPROVAL_STATUS='");
            sql.Append(StatusConstants.ApprovalStatus.Pending);
            sql.Append("',");

            sql.Append("INGESTION_STATUS='");
            sql.Append(StatusConstants.IngestionStatus.NotStarted);
            sql.Append("',");

            sql.Append("RENAME_STATUS='");
            sql.Append(StatusConstants.RenameStatus.NotRequired);
            sql.Append("',");

            // The file is back in the NORMALIZED tree and needs an approve/reject decision, not a
            // rename (2026-10-14, notes/enableless.md): a file that was auto-quarantined still
            // carried AUTO_REJECT_FLAG/RENAME_REQUIRED_FLAG='Y', which kept it out of the approve or
            // reject grid after a revoke.
            sql.Append("AUTO_REJECT_FLAG='N',");
            sql.Append("RENAME_REQUIRED_FLAG='N',");

            sql.Append("CURRENT_PATH=");
            sql.Append(Sql(restoredPath));
            sql.Append(",");

            // The name the restored file REALLY has: the renamed name for a file an SME renamed
            // before it was archived (the archive kept that name), and "_1"-suffixed when a file of
            // the same name had arrived at the destination in the meantime - CURRENT_FILE_NAME used
            // to keep the old value in that case, so the grid, the stage upload and CURRENT_PATH
            // disagreed about which file this row is.
            sql.Append("CURRENT_FILE_NAME=");
            sql.Append(Sql(System.IO.Path.GetFileName(restoredPath)));
            sql.Append(",");

            sql.Append("ARCHIVE_PATH=NULL,");
            sql.Append("ARCHIVED_DATE=NULL,");
            sql.Append("QUARANTINE_PATH=NULL,");
            sql.Append("ERROR_MESSAGE=NULL,");

            sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE DETAIL_ID=");
            sql.Append(detailId);

            sql.Append(";");

            return sql.ToString();
        }

        /// <summary>
        /// A revoke that cannot be honoured because the file is no longer anywhere on disk - most
        /// plausibly because its retention window elapsed and the cleanup pass deleted it
        /// (2026-09-16, notes/Revoke.md).
        ///
        /// Set to FAILED with the reason rather than left at REUPLOAD: a purged file never comes
        /// back, so leaving the row selectable would retry the same impossible restore on every run
        /// forever while looking, from the app, like a revoke still in progress. FAILED with
        /// ERROR_MESSAGE is terminal, visible to whoever pressed the button, and picked up by no
        /// other stage.
        /// </summary>
        public static string MarkRevokeFailed(
            SnowflakeConfig cfg,
            long detailId,
            string message)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");
            sql.Append(cfg.FullDetailTable);

            sql.Append(" SET ");

            sql.Append("FILE_STATUS='");
            sql.Append(StatusConstants.FileStatus.Failed);
            sql.Append("',");

            sql.Append("ERROR_MESSAGE=");
            sql.Append(Sql(message));
            sql.Append(",");

            sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE DETAIL_ID=");
            sql.Append(detailId);

            sql.Append(";");

            return sql.ToString();
        }

        /// <summary>
        /// Rows whose archived file is past its retention window - FILE_STATUS='ARCHIVED' (not yet
        /// PURGED, so already-cleaned rows are never re-selected) and ARCHIVED_DATE (set by
        /// FinishUpload at the moment StageUploadService moved the file into ArchiveRoot) is older
        /// than archivePeriodDays. See ArchiveCleanupService.
        /// </summary>
        public static string GetArchiveCleanupCandidates(
    SnowflakeConfig cfg,
    int archivePeriodDays)
{
    return GetArchiveCleanupCandidates(
        cfg,
        archivePeriodDays,
        "ARCHIVED");
}

        /// <summary>
        /// As above, but for any terminal "file has been moved somewhere and is now on a retention
        /// clock" status. Added 2026-08-28 so the REJECTED_ARCHIVED retention pass reuses this
        /// query verbatim rather than duplicating it - both passes select on the same
        /// ARCHIVE_PATH/ARCHIVED_DATE columns and differ ONLY in which FILE_STATUS they look for.
        /// </summary>
        public static string GetArchiveCleanupCandidates(
    SnowflakeConfig cfg,
    int archivePeriodDays,
    string fileStatus)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("SELECT ");

    sql.Append("DETAIL_ID,");
    sql.Append("CURRENT_FILE_NAME,");
    sql.Append("ARCHIVE_PATH ");

    sql.Append("FROM ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" WHERE ");

    sql.Append("FILE_STATUS=");
    sql.Append(Sql(fileStatus));
    sql.Append(" ");

    sql.Append("AND ARCHIVED_DATE IS NOT NULL ");

    sql.Append("AND ARCHIVE_PATH IS NOT NULL ");

    sql.Append("AND ARCHIVE_PATH <> '' ");

    sql.Append("AND ARCHIVED_DATE <= DATEADD(day, -");
    sql.Append(archivePeriodDays);
    sql.Append(", CURRENT_TIMESTAMP()) ");

    sql.Append("ORDER BY DETAIL_ID;");

    return sql.ToString();
}

        /// <summary>
        /// Marks rows PURGED once ArchiveCleanupService has deleted their physical file - one batched
        /// UPDATE per cleanup pass instead of one per row, same reasoning as the FILE_BATCH_DETAIL/
        /// FILE_ACTIVITY_LOG bulk-insert changes.
        /// </summary>
        public static string MarkPurgedBatch(
    SnowflakeConfig cfg,
    IEnumerable<long> detailIds)
{
    return MarkPurgedBatch(
        cfg,
        detailIds,
        "PURGED");
}

        /// <summary>
        /// As above, with the terminal status supplied - added 2026-08-28 so the reject-retention
        /// pass can mark its rows REJECTED_PURGED through the same batched UPDATE.
        /// </summary>
        public static string MarkPurgedBatch(
    SnowflakeConfig cfg,
    IEnumerable<long> detailIds,
    string purgedStatus)
{
    StringBuilder sql = new StringBuilder();

    sql.Append("UPDATE ");
    sql.Append(cfg.FullDetailTable);

    sql.Append(" SET ");

    sql.Append("FILE_STATUS=");
    sql.Append(Sql(purgedStatus));
    sql.Append(",");
    sql.Append("UPDATED_DATE=CURRENT_TIMESTAMP()");

    sql.Append(" WHERE DETAIL_ID IN (");

    bool first = true;

    foreach (long id in detailIds)
    {
        if (!first)
        {
            sql.Append(",");
        }

        first = false;

        sql.Append(id);
    }

    sql.Append(");");

    return sql.ToString();
}

        #endregion

                #region ACTIVITY

        /// <summary>
        /// Inserts a processing activity into FILE_ACTIVITY_LOG.
        /// </summary>
        public static string InsertActivity(
            SnowflakeConfig cfg,
            ActivityRecord activity)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("INSERT INTO ");
            sql.Append(cfg.FullActivityTable);

            sql.Append(" (");

            sql.Append("HEADER_ID,");
            sql.Append("FOLDER_ID,");
            sql.Append("DETAIL_ID,");
            sql.Append("ACTIVITY_TYPE,");
            sql.Append("ACTIVITY_STATUS,");
            sql.Append("ACTIVITY_MESSAGE,");
            sql.Append("EXECUTED_BY,");
            sql.Append("DURATION_SECONDS,");
            sql.Append("ERROR_CODE,");
            sql.Append("ERROR_MESSAGE");

            sql.Append(") VALUES (");

            sql.Append(activity.HeaderId);
            sql.Append(",");

            sql.Append(activity.FolderId);
            sql.Append(",");

            sql.Append(activity.DetailId);
            sql.Append(",");

            sql.Append(Sql(activity.ActivityType));
            sql.Append(",");

            sql.Append(Sql(activity.ActivityStatus));
            sql.Append(",");

            sql.Append(Sql(activity.ActivityMessage));
            sql.Append(",");

            sql.Append(Sql(activity.ExecutedBy));
            sql.Append(",");

            sql.Append(activity.DurationSeconds);
            sql.Append(",");

            sql.Append(Sql(activity.ErrorCode));
            sql.Append(",");

            sql.Append(Sql(activity.ErrorMessage));

            sql.Append(");");

            return sql.ToString();
        }

        /// <summary>
        /// Multi-row VALUES insert for FILE_ACTIVITY_LOG - same column set as InsertActivity, one
        /// round trip per chunk instead of one INSERT per record. No generated ID is read back:
        /// ACTIVITY_ID is never looked up anywhere downstream, unlike FILE_BATCH_DETAIL's DETAIL_ID.
        /// </summary>
        public static string InsertActivityBatch(
            SnowflakeConfig cfg,
            IEnumerable<ActivityRecord> activities)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("INSERT INTO ");
            sql.Append(cfg.FullActivityTable);

            sql.AppendLine();
            sql.AppendLine("(");

            sql.AppendLine("HEADER_ID,");
            sql.AppendLine("FOLDER_ID,");
            sql.AppendLine("DETAIL_ID,");
            sql.AppendLine("ACTIVITY_TYPE,");
            sql.AppendLine("ACTIVITY_STATUS,");
            sql.AppendLine("ACTIVITY_MESSAGE,");
            sql.AppendLine("EXECUTED_BY,");
            sql.AppendLine("DURATION_SECONDS,");
            sql.AppendLine("ERROR_CODE,");
            sql.AppendLine("ERROR_MESSAGE");

            sql.AppendLine(")");
            sql.AppendLine("VALUES");

            bool first = true;

            foreach (ActivityRecord activity in activities)
            {
                if (!first)
                {
                    sql.AppendLine(",");
                }

                first = false;

                sql.Append("(");

                sql.Append(activity.HeaderId);
                sql.Append(",");
                sql.Append(activity.FolderId);
                sql.Append(",");
                sql.Append(activity.DetailId);
                sql.Append(",");
                sql.Append(Sql(activity.ActivityType));
                sql.Append(",");
                sql.Append(Sql(activity.ActivityStatus));
                sql.Append(",");
                sql.Append(Sql(activity.ActivityMessage));
                sql.Append(",");
                sql.Append(Sql(activity.ExecutedBy));
                sql.Append(",");
                sql.Append(activity.DurationSeconds);
                sql.Append(",");
                sql.Append(Sql(activity.ErrorCode));
                sql.Append(",");
                sql.Append(Sql(activity.ErrorMessage));

                sql.Append(")");
            }

            sql.Append(";");

            return sql.ToString();
        }

        /// <summary>
        /// Update activity status.
        /// </summary>
        public static string UpdateActivityStatus(
            SnowflakeConfig cfg,
            long activityId,
            string status)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");

            sql.Append(cfg.FullActivityTable);

            sql.Append(" SET ");

            sql.Append("ACTIVITY_STATUS=");
            sql.Append(Sql(status));

            sql.Append(",");

            sql.Append("EXECUTED_TIME=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE ");

            sql.Append("ACTIVITY_ID=");
            sql.Append(activityId);

            sql.Append(";");

            return sql.ToString();
        }

        /// <summary>
        /// Update activity error.
        /// </summary>
        public static string UpdateActivityError(
            SnowflakeConfig cfg,
            long activityId,
            string errorCode,
            string errorMessage)
        {
            StringBuilder sql = new StringBuilder();

            sql.Append("UPDATE ");

            sql.Append(cfg.FullActivityTable);

            sql.Append(" SET ");

            sql.Append("ACTIVITY_STATUS='FAILED',");

            sql.Append("ERROR_CODE=");
            sql.Append(Sql(errorCode));

            sql.Append(",");

            sql.Append("ERROR_MESSAGE=");
            sql.Append(Sql(errorMessage));

            sql.Append(",");

            sql.Append("EXECUTED_TIME=CURRENT_TIMESTAMP()");

            sql.Append(" WHERE ");

            sql.Append("ACTIVITY_ID=");
            sql.Append(activityId);

            sql.Append(";");

            return sql.ToString();
        }

        #endregion

        #region COMMON

        private static string Sql(string value)
        {
            if (value == null)
                return "NULL";

            return "'" +
                   value
                       .Replace("\\", "\\\\")
                       .Replace("'", "''")
                   + "'";
        }

        private static string NormalizeSqlString(string value)
        {
            if (value == null)
                return "";

            value = value.Replace("\r", "");
            value = value.Replace("\n", "");

            value = value.Replace("'", "''");

            return value;
        }

        private static string Sql(DateTime? value)
{
    if (!value.HasValue)
        return "NULL";

    return "'" + value.Value.ToString("yyyy-MM-dd HH:mm:ss") + "'";
}

private static string Sql(bool value)
{
    return value ? "'Y'" : "'N'";
}

        /// <summary>
        /// Builds CLIENT_ID as "{SOURCE_SYSTEM}_{CLEANED_CLIENT_NAME}", all caps, mirroring
        /// StageUploadService's file-name cleanup: non-alphanumeric characters become '_',
        /// runs of '_' collapse to one, and leading/trailing '_' are trimmed - so a client name
        /// already ending in a separator (e.g. "ST JOE EMS -") can't produce a double "__" where
        /// it meets the "{system}_" prefix.
        /// </summary>
        private static string BuildClientId(
    string sourceSystem,
    string clientName)
        {
            string system =
                RemoveSpecialCharacters(sourceSystem)
                    .ToUpperInvariant();

            string client =
                RemoveSpecialCharacters(clientName)
                    .ToUpperInvariant();

            List<string> parts =
                new List<string>();

            if (!string.IsNullOrWhiteSpace(system))
            {
                parts.Add(system);
            }

            if (!string.IsNullOrWhiteSpace(client))
            {
                parts.Add(client);
            }

            return string.Join("_", parts);
        }

        /// <summary>
        /// Same cleanup StageUploadService.RemoveSpecialCharacters applies to stage file names:
        /// non-alphanumeric runs become a single '_', then leading/trailing '_' is trimmed.
        /// </summary>
        private static string RemoveSpecialCharacters(
    string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            value =
                Regex.Replace(
                    value,
                    @"[^A-Za-z0-9]+",
                    "_");

            value =
                Regex.Replace(
                    value,
                    "_+",
                    "_");

            return value.Trim('_');
        }


        #endregion


    }
}