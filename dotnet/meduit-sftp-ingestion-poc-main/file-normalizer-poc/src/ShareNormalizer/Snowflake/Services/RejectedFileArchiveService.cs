using System;
using System.Collections.Generic;
using System.IO;

using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Moves SME-REJECTED files out of the live tree into <see cref="Config.ArchiveRejectRoot"/>
    /// (added 2026-08-28). Runs in the Rename/StageUpload phase, immediately after Stage Upload.
    ///
    /// WHY IT EXISTS: rejecting a file in the Streamlit approval app only updates
    /// FILE_BATCH_DETAIL - the physical file stays exactly where it was, so rejected files
    /// accumulate in the normalized tree indefinitely and keep being re-discovered by every later
    /// Inventory pass. This is the reject-side mirror of what StageUploadService does for an
    /// approved file once its upload succeeds: move the file aside, record where it went, and put
    /// it on a retention clock.
    ///
    /// A rejected file can be in one of two places, and both are handled: if it was auto-quarantined
    /// during validation it is under QuarantineRoot (QUARANTINE_PATH), otherwise it is still in the
    /// normalized tree (CURRENT_PATH). Whichever root it came from, the relative folder structure
    /// below that root is preserved underneath ArchiveRejectRoot, exactly as ArchiveRoot preserves
    /// it for uploaded files - so a file's origin stays readable from its archived path.
    ///
    /// Disabled (skipped entirely, with a log line) when ArchiveRejectRoot is blank, so an existing
    /// deployment that has not configured it behaves exactly as it did before this feature existed.
    /// </summary>
    internal sealed class RejectedFileArchiveService : IDisposable
    {
        private readonly Config _config;

        private readonly Logger _logger;

        private readonly SnowflakeContext _context;

        private readonly ISnowflakeExecutor _executor;

        private readonly SnowflakeRepositoryContext _repository;

        private int _moved;

        private int _missing;

        private int _failed;

        public RejectedFileArchiveService(
            Config config,
            Logger logger)
        {
            _config = config;

            _logger = logger;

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
            _moved = 0;
            _missing = 0;
            _failed = 0;

            if (string.IsNullOrWhiteSpace(_config.ArchiveRejectRoot))
            {
                _logger.Log(
                    "Rejected-file archive disabled (archiveRejectRoot is not set).");

                return;
            }

            List<RejectedFileJob> jobs =
                _repository.Detail.GetRejectedFileJobs();

            _logger.Log(
                "Rejected files to archive : " + jobs.Count);

            if (jobs.Count == 0)
            {
                return;
            }

            foreach (RejectedFileJob job in jobs)
            {
                ProcessJob(job);
            }

            _logger.Log(
                "Rejected-file archive completed. Moved : "
                + _moved
                + ", Already gone : "
                + _missing
                + ", Failed : "
                + _failed);
        }

        /// <summary>
        /// Moves one rejected file and records where it went. A file that is already gone from disk
        /// is still marked REJECTED_ARCHIVED: the row must not stay selectable forever, and there is
        /// nothing left to move - the same "already gone counts as done" tolerance
        /// ArchiveCleanupService applies to a file it was about to delete.
        /// </summary>
        private void ProcessJob(
            RejectedFileJob job)
        {
            string sourcePath =
                ResolveSourcePath(job);

            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                _logger.Log(
                    "REJECT ARCHIVE : no path recorded for DETAIL_ID "
                    + job.DetailId
                    + " ('"
                    + job.CurrentFileName
                    + "') - marking archived so it is not re-selected every run.");

                MarkArchived(job, "");

                System.Threading.Interlocked.Increment(ref _missing);

                return;
            }

            // A row registered by another server or configuration (2026-10-15,
            // notes/enableless_issue.md). Production moved a dev server's rejected file out of the
            // dev tree into E:\...\ArchiveReject\Newbusiness.rmp.local\NewBusinessProcessing\...,
            // because the old StripRoot only stripped a root it recognised and otherwise grafted the
            // whole UNC path on. Not this server's file - left exactly where it is, row untouched.
            if (!PathHelper.IsUnderServerRoot(_config, sourcePath))
            {
                _logger.Log(
                    "REJECT ARCHIVE : DETAIL_ID " + job.DetailId + " left untouched - "
                    + PathHelper.ForeignPathMessage(sourcePath));

                System.Threading.Interlocked.Increment(ref _failed);

                return;
            }

            if (!File.Exists(LongPath.ToLongPathSafe(sourcePath)))
            {
                _logger.Log(
                    "REJECT ARCHIVE : file already gone : " + sourcePath);

                MarkArchived(job, "");

                System.Threading.Interlocked.Increment(ref _missing);

                return;
            }

            try
            {
                string targetFolder =
                    BuildArchiveRejectFolder(sourcePath);

                // Already in archiveRejectRoot - nothing to move. FileMovementHelper would otherwise
                // "uniquify" it into a copy of itself.
                if (string.Equals(
                        Path.GetFullPath(Path.GetDirectoryName(sourcePath)).TrimEnd('\\'),
                        Path.GetFullPath(targetFolder).TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase))
                {
                    MarkArchived(job, sourcePath);

                    System.Threading.Interlocked.Increment(ref _moved);

                    return;
                }

                string targetFile =
                    Path.Combine(
                        targetFolder,
                        Path.GetFileName(sourcePath));

                // FileMovementHelper.MoveFile creates the folder and uniquifies the name if
                // something is already there, so a repeat rejection of the same filename never
                // silently overwrites an earlier one.
                targetFile =
                    FileMovementHelper.MoveFile(
                        sourcePath,
                        targetFile);

                if (!File.Exists(LongPath.ToLongPathSafe(targetFile)))
                {
                    throw new ApplicationException(
                        "Reject-archive verification failed for '" + targetFile + "'.");
                }

                MarkArchived(job, targetFile);

                // Same as the archive path: if that was the last file in its year-month folder, the
                // empty folder goes, but its FILE_BATCH_FOLDER row stays (detail rows reference it).
                PathHelper.DeleteFolderIfEmpty(sourcePath, _logger);

                System.Threading.Interlocked.Increment(ref _moved);

                _logger.Log(
                    "REJECT ARCHIVE : moved '"
                    + sourcePath
                    + "' -> '"
                    + targetFile
                    + "'");
            }
            catch (Exception ex)
            {
                System.Threading.Interlocked.Increment(ref _failed);

                _logger.Log(
                    "REJECT ARCHIVE : failed to move '"
                    + sourcePath
                    + "' : "
                    + ex.Message);
            }
        }

        /// <summary>
        /// QUARANTINE_PATH wins when set AND the file is actually there - a file that failed
        /// validation was physically moved there, so CURRENT_PATH no longer points at anything.
        ///
        /// "Actually there" was added 2026-10-14 (notes/enableless.md, revoke after rename): a file
        /// an SME RENAMED has been moved back out of quarantine into the normalized tree, but
        /// RenameService leaves QUARANTINE_PATH set. Rejecting it afterwards looked only at that
        /// stale path, found nothing, marked the row REJECTED_ARCHIVED with no archive path - and
        /// left the renamed file sitting in the normalized tree, where a later REVOKE could not find
        /// it in the archive and failed it as "purged".
        /// </summary>
        private static string ResolveSourcePath(
            RejectedFileJob job)
        {
            string quarantine = (job.QuarantinePath ?? "").Trim();
            string current = (job.CurrentPath ?? "").Trim();

            if (quarantine.Length > 0 &&
                (File.Exists(LongPath.ToLongPathSafe(quarantine)) || current.Length == 0))
            {
                return quarantine;
            }

            return current.Length > 0 ? current : quarantine;
        }

        private void MarkArchived(
            RejectedFileJob job,
            string archivePath)
        {
            try
            {
                _repository.Detail.MarkRejectedArchived(
                    job.DetailId,
                    archivePath);
            }
            catch (Exception ex)
            {
                System.Threading.Interlocked.Increment(ref _failed);

                _logger.Log(
                    "REJECT ARCHIVE : moved the file but could NOT update DETAIL_ID "
                    + job.DetailId
                    + " : "
                    + ex.Message);
            }
        }

        /// <summary>
        /// Strip whichever of this server's roots the file currently lives under (normalized,
        /// quarantine, or archive for a re-approved-then-rejected file) and graft the remaining
        /// relative path onto ArchiveRejectRoot, so the System\Client\Enable\yyyy_MM shape is
        /// preserved. Uses PathHelper.RelativeToServerRoot (2026-10-15): the previous StripRoot was
        /// a plain prefix test that left an unrecognised path whole, so a foreign UNC path was
        /// grafted onto ArchiveRejectRoot in full. ProcessJob refuses those before getting here.
        /// </summary>
        private string BuildArchiveRejectFolder(
            string sourcePath)
        {
            string folder =
                Path.GetDirectoryName(sourcePath) ?? "";

            string root;

            string relativePath =
                PathHelper.RelativeToServerRoot(_config, folder, out root);

            if (relativePath == null)
            {
                throw new ApplicationException(PathHelper.ForeignPathMessage(sourcePath));
            }

            return Path.Combine(
                _config.ArchiveRejectRoot,
                relativePath);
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
