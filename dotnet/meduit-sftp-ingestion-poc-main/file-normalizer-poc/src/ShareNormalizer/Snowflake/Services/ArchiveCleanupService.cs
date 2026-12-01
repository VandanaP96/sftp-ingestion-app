using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Fourth and last workflow stage (after Inventory, Rename, Stage Upload): deletes archived
    /// files whose FILE_BATCH_DETAIL.ARCHIVED_DATE is older than Config.ArchivePeriodDays, then
    /// walks upward from each deleted file's folder deleting any now-empty year-month folder, then
    /// its enable folder if that in turn has no year-month folders left, then its client folder if
    /// that has no enable folders left - stopping at (never deleting) the system-level folder.
    ///
    /// ARCHIVED_DATE, not filesystem timestamps, is the retention clock: StageUploadService moves
    /// files into ArchiveRoot with a plain File.Move, which (same-volume case) preserves the
    /// original file's LastWriteTime/CreationTime rather than recording when it actually landed in
    /// the archive - a same-volume move of a file from 2020 would otherwise look 6 years old the
    /// instant it arrived.
    /// </summary>
    internal sealed class ArchiveCleanupService : IDisposable
    {
        private readonly Config _config;

        private readonly Logger _logger;

        private readonly SnowflakeContext _context;

        private readonly ISnowflakeExecutor _executor;

        private readonly SnowflakeRepositoryContext _repository;

        private readonly WorkflowRuntimeStatistics _statistics;

        private int _filesDeleted;

        private int _foldersDeleted;

        private int _failed;

        public ArchiveCleanupService(
    Config config,
    Logger logger,
    WorkflowRuntimeStatistics statistics)
        {
            _config = config;

            _logger = logger;

            _statistics = statistics;

            _context =
                new SnowflakeContext(
                    config,
                    logger);

            ProcessRunner runner =
                new ProcessRunner(
                    config,
                    logger);

            SnowflakeExecutorFactory factory =
                new SnowflakeExecutorFactory(
                    _context,
                    runner,
                    logger);

            _executor =
                factory.CreateSqlExecutor();

            _repository =
                new SnowflakeRepositoryContext(
                    _context,
                    _executor,
                    logger);
        }

        public void Execute()
        {
            _filesDeleted = 0;
            _foldersDeleted = 0;
            _failed = 0;

            // Pass 1 - successfully uploaded files under ArchiveRoot (original behavior).
            RunPass(
                "Archive cleanup",
                _config.ArchiveRoot,
                _config.ArchivePeriodDays,
                StatusConstants.FileStatus.Archived,
                StatusConstants.FileStatus.Purged,
                "ArchivePeriodDays");

            // Pass 2 - SME-rejected files under ArchiveRejectRoot (2026-08-28). Identical retention
            // mechanics, a different root and a different pair of statuses; see
            // RejectedFileArchiveService for how rows get into REJECTED_ARCHIVED in the first place.
            RunPass(
                "Reject archive cleanup",
                _config.ArchiveRejectRoot,
                _config.ArchiveRejectPeriodDays,
                StatusConstants.FileStatus.RejectedArchived,
                StatusConstants.FileStatus.RejectedPurged,
                "ArchiveRejectPeriodDays");
        }

        /// <summary>
        /// One retention pass: select rows of <paramref name="fileStatus"/> whose ARCHIVED_DATE is
        /// older than <paramref name="periodDays"/>, delete each file under
        /// <paramref name="root"/>, cascade-delete any folder that is now empty, then mark the rows
        /// <paramref name="purgedStatus"/> in batches.
        /// </summary>
        private void RunPass(
            string label,
            string root,
            int periodDays,
            string fileStatus,
            string purgedStatus,
            string periodSettingName)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                _logger.Log(
                    label + " skipped (its root is not configured).");

                return;
            }

            if (periodDays <= 0)
            {
                _logger.Log(
                    label + " disabled (" + periodSettingName + " <= 0).");

                return;
            }

            List<ArchiveCleanupJob> jobs =
                _repository.Detail.GetArchiveCleanupCandidates(
                    periodDays,
                    fileStatus);

            _logger.Log(
                label
                + " candidates : "
                + jobs.Count
                + " (older than "
                + periodDays
                + " day(s))");

            if (jobs.Count == 0)
            {
                return;
            }

            List<long> purgedIds =
                new List<long>(jobs.Count);

            foreach (ArchiveCleanupJob job in jobs)
            {
                if (ProcessJob(job, root, label))
                {
                    purgedIds.Add(job.DetailId);
                }
            }

            const int BatchSize = 250;

            for (int i = 0; i < purgedIds.Count; i += BatchSize)
            {
                List<long> batch =
                    purgedIds
                        .Skip(i)
                        .Take(BatchSize)
                        .ToList();

                _repository.Detail.MarkPurgedBatch(batch, purgedStatus);
            }

            _logger.Log(
                label
                + " completed. Files deleted : "
                + _filesDeleted
                + ", Folders deleted : "
                + _foldersDeleted
                + ", Failed : "
                + _failed);
        }

        /// <summary>
        /// Deletes one archived file (tolerating "already gone" as success, so a run interrupted
        /// after the file delete but before MarkPurgedBatch simply finishes the job next time) and
        /// cascades the empty-folder cleanup upward from its containing folder. Returns true if the
        /// row should be marked PURGED.
        /// </summary>
        private bool ProcessJob(
            ArchiveCleanupJob job,
            string root,
            string label)
        {
            if (string.IsNullOrWhiteSpace(job.ArchivePath))
            {
                // A REJECTED_ARCHIVED row can legitimately have no path: RejectedFileArchiveService
                // records an empty ARCHIVE_PATH when the file was already gone from disk. There is
                // nothing to delete, but the row must still reach its terminal status rather than
                // being re-selected on every future run.
                return true;
            }

            string longPath =
                LongPath.ToLongPathSafe(job.ArchivePath);

            try
            {
                if (File.Exists(longPath))
                {
                    File.Delete(longPath);

                    _logger.Log(
                        label + " : deleted file : "
                        + job.ArchivePath);
                }

                System.Threading.Interlocked.Increment(ref _filesDeleted);
                _statistics.ArchiveCleanup.IncrementFilesDeleted();
            }
            catch (Exception ex)
            {
                System.Threading.Interlocked.Increment(ref _failed);
                _statistics.ArchiveCleanup.IncrementFailed();

                _logger.Log(
                    label + " : failed to delete file '"
                    + job.ArchivePath
                    + "' : "
                    + ex.Message);

                return false;
            }

            CascadeDeleteEmptyFolders(
                job.ArchivePath,
                root,
                label);

            return true;
        }

        /// <summary>
        /// Walks upward from the deleted file's containing (year-month) folder, deleting each
        /// folder in turn as long as it is now empty, stopping at the system-level folder directly
        /// under ArchiveRoot (never deleted, even if empty).
        /// </summary>
        private void CascadeDeleteEmptyFolders(
            string archivePath,
            string root,
            string label)
        {
            // Deliberately no Path.GetFullPath here - archivePath is already absolute (built via
            // Path.Combine from ArchiveRoot, see StageUploadService.BuildArchiveFolder), and
            // GetFullPath performs its own legacy length check that throws PathTooLongException for
            // an already-over-260-character path, before LongPath.ToLongPathSafe below would even
            // get a chance to fix that (same reasoning as LongPath.cs itself). Only the actual OS
            // calls (Directory.Exists/EnumerateFileSystemEntries/Delete) need the safe prefix.
            string startFolder =
                Path.GetDirectoryName(archivePath);

            string stopAtFolder =
                GetSystemFolder(archivePath, root);

            if (string.IsNullOrEmpty(startFolder) ||
                string.IsNullOrEmpty(stopAtFolder))
            {
                return;
            }

            string current =
                startFolder.TrimEnd('\\', '/');

            string stop =
                stopAtFolder.TrimEnd('\\', '/');

            while (!string.IsNullOrEmpty(current) &&
                   current.Length > stop.Length &&
                   current.StartsWith(stop, StringComparison.OrdinalIgnoreCase))
            {
                string longCurrent =
                    LongPath.ToLongPathSafe(current);

                if (!Directory.Exists(longCurrent))
                {
                    // Already removed - another file processed earlier this pass shared (and
                    // already emptied/deleted) this same folder. Keep ascending: the parent may
                    // still need checking.
                    current = Path.GetDirectoryName(current);
                    continue;
                }

                bool notEmpty;

                try
                {
                    notEmpty =
                        Directory.EnumerateFileSystemEntries(longCurrent).Any();
                }
                catch (Exception ex)
                {
                    _logger.Log(
                        label + " : could not check folder '"
                        + current
                        + "' : "
                        + ex.Message);

                    return;
                }

                if (notEmpty)
                {
                    return;
                }

                try
                {
                    Directory.Delete(longCurrent);

                    _logger.Log(
                        label + " : deleted empty folder : "
                        + current);

                    System.Threading.Interlocked.Increment(ref _foldersDeleted);
                    _statistics.ArchiveCleanup.IncrementFoldersDeleted();
                }
                catch (Exception ex)
                {
                    _logger.Log(
                        label + " : could not delete empty folder '"
                        + current
                        + "' : "
                        + ex.Message);

                    return;
                }

                current = Path.GetDirectoryName(current);
            }
        }

        /// <summary>
        /// The system-level folder directly under ArchiveRoot (e.g. "&lt;ArchiveRoot&gt;\MCD1") that
        /// contains this archived file - the cascade in <see cref="CascadeDeleteEmptyFolders"/> must
        /// never delete this folder or anything above it.
        /// </summary>
        private string GetSystemFolder(
            string archivePath,
            string archiveRootForPath)
        {
            string root =
                (archiveRootForPath ?? "").TrimEnd('\\', '/');

            if (root.Length == 0 ||
                archivePath.Length <= root.Length ||
                !archivePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return root;
            }

            string relative =
                archivePath.Substring(root.Length).TrimStart('\\', '/');

            string[] parts =
                relative.Split(
                    new[] { '\\', '/' },
                    StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 0)
            {
                return root;
            }

            return Path.Combine(root, parts[0]);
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
