using System;
using System.Collections.Generic;
using System.IO;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Retires every 0-byte file this server already normalized and registered (added 2026-11-05).
    ///
    /// WHY IT EXISTS: until <see cref="Config.SkipEmptyFiles"/> an empty file was copied into the
    /// normalized tree like any other and registered in FILE_BATCH_DETAIL as NEW / PENDING - 2,143 rows
    /// on production, 1,860 on dev, none of which can ever be loaded (there is nothing in them). The
    /// scanner and Inventory now skip empty files, so no new ones arrive; this pass removes the ones
    /// already here, from the normalized tree and quarantine (none had reached the stage or the
    /// archive), and marks their rows so nothing picks them up again.
    ///
    /// A row is identified by its FILE_HASH being the SHA-256 of zero bytes - the one hash every empty
    /// file shares - never by FILE_SIZE_KB, which rounds a small real file down to 0. Before a file is
    /// deleted it is checked to still be 0 bytes on disk; one that now has content is left alone, row
    /// and all. A row whose path is under another server's trees is left untouched (the owning server
    /// retires it), exactly as <see cref="RejectedFileArchiveService"/> treats a foreign row.
    ///
    /// Since 2026-11-19 (user request: "delete the file from normalization as well as from the
    /// tables") the row is DELETED, with its FILE_ACTIVITY_LOG rows, in one transaction - including
    /// the rows the 2026-11-05 build had kept and marked FILE_STATUS='EMPTY_FILE'. A row that has
    /// reached the stage (STAGE_FILE_NAME set, or a staged/archived status) is never touched: that is
    /// the record of something that was actually sent.
    /// </summary>
    internal sealed class EmptyFileCleanupService : IDisposable
    {
        /// <summary>SHA-256 of zero bytes, lower case as FILE_HASH is compared.</summary>
        public const string EmptyFileSha256 =
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        private const int MarkBatchSize = 500;

        private readonly Config _config;
        private readonly Logger _logger;
        private readonly ISnowflakeExecutor _executor;
        private readonly SnowflakeRepositoryContext _repository;
        private int _deleted;
        private int _gone;
        private int _foreign;
        private int _hasData;
        private int _failed;

        public EmptyFileCleanupService(
            Config config,
            Logger logger)
        {
            _config = config;
            _logger = logger;

            SnowflakeContext context =
                new SnowflakeContext(
                    config,
                    logger);

            SnowflakeExecutorFactory factory =
                new SnowflakeExecutorFactory(
                    context,
                    new ProcessRunner(
                        config,
                        logger),
                    logger);

            _executor =
                factory.CreateSqlExecutor();

            _repository =
                new SnowflakeRepositoryContext(
                    context,
                    _executor,
                    logger);
        }

        public void Execute()
        {
            _deleted = 0;
            _gone = 0;
            _foreign = 0;
            _hasData = 0;
            _failed = 0;

            if (!_config.SkipEmptyFiles)
            {
                _logger.Log("Empty-file cleanup disabled (skipEmptyFiles=false).");

                return;
            }

            List<RejectedFileJob> jobs =
                _repository.Detail.GetEmptyFileJobs(EmptyFileSha256);

            _logger.Log("Empty (0-byte) files to retire : " + jobs.Count);

            if (jobs.Count == 0)
            {
                return;
            }

            List<long> retired = new List<long>();

            foreach (RejectedFileJob job in jobs)
            {
                if (ProcessJob(job))
                {
                    retired.Add(job.DetailId);
                }
            }

            int deletedRows = 0;

            for (int i = 0; i < retired.Count; i += MarkBatchSize)
            {
                List<long> batch =
                    retired.GetRange(i, Math.Min(MarkBatchSize, retired.Count - i));

                try
                {
                    // Deleted, not marked (2026-11-19, user request): "delete the file from
                    // normalization as well as from the tables". Their FILE_ACTIVITY_LOG rows go in
                    // the same transaction; an emptied folder row is cleared by the orphan folder-row
                    // cleanup of the next Inventory run.
                    _repository.Detail.DeleteEmptyFileRows(batch, EmptyFileSha256);

                    deletedRows += batch.Count;
                }
                catch (Exception ex)
                {
                    _failed += batch.Count;

                    _logger.Log(
                        "EMPTY FILE : could not delete " + batch.Count
                        + " row(s) (they are retried next run) : " + ex.Message);
                }
            }

            _logger.Log(
                "Empty-file cleanup completed. FILE_BATCH_DETAIL rows deleted (with their activity rows) : " + deletedRows
                + ", files deleted : " + _deleted
                + ", already gone : " + _gone
                + ", left (another server's path) : " + _foreign
                + ", left (file now has data) : " + _hasData
                + ", failed : " + _failed);
        }

        /// <summary>
        /// Deletes the row's empty copies (normalized tree and quarantine). True when the row can be
        /// marked: every recorded path is this server's and holds no file or a 0-byte file now gone.
        /// </summary>
        private bool ProcessJob(
            RejectedFileJob job)
        {
            List<string> paths = new List<string>();

            foreach (string p in new[] { job.CurrentPath, job.QuarantinePath })
            {
                string path = (p ?? "").Trim();

                if (path.Length > 0 && !paths.Contains(path))
                {
                    paths.Add(path);
                }
            }

            foreach (string path in paths)
            {
                if (!PathHelper.IsUnderServerRoot(_config, path))
                {
                    _foreign++;

                    _logger.Log(
                        "EMPTY FILE : DETAIL_ID " + job.DetailId + " left untouched - "
                        + PathHelper.ForeignPathMessage(path));

                    return false;
                }
            }

            foreach (string path in paths)
            {
                string longPath = LongPath.ToLongPathSafe(path);

                try
                {
                    if (!File.Exists(longPath))
                    {
                        _gone++;

                        continue;
                    }

                    if (new FileInfo(longPath).Length > 0)
                    {
                        _hasData++;

                        _logger.Log(
                            "EMPTY FILE : DETAIL_ID " + job.DetailId + " left alone - '" + path
                            + "' has data now, though its row recorded an empty file.");

                        return false;
                    }

                    File.Delete(longPath);

                    _deleted++;

                    _logger.Log("EMPTY FILE : deleted the 0-byte copy '" + path + "'");

                    PathHelper.DeleteFolderIfEmpty(path, _logger);
                }
                catch (Exception ex)
                {
                    _failed++;

                    _logger.Log(
                        "EMPTY FILE : could not delete '" + path + "' (DETAIL_ID " + job.DetailId
                        + ", retried next run) : " + ex.Message);

                    return false;
                }
            }

            return true;
        }

        public void Dispose()
        {
            if (_executor != null)
            {
                _executor.Dispose();
            }
        }
    }
}
