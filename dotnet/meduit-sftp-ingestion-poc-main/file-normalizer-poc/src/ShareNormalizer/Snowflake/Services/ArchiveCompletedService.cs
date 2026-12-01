using System;
using System.Collections.Generic;
using System.IO;

using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Repository;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Archives the files whose downstream MDM load has actually SUCCEEDED - the second half of what
    /// StageUploadService used to do in one step (2026-09-01, notes/Issues_Encountered.md).
    ///
    /// The old flow archived a file and wrote INGESTION_STATUS='COMPLETED' the moment the PUT into
    /// the Landing stage returned. That claimed something nobody knew yet: a successful PUT means a
    /// file arrived in a stage, not that MDM consumed it. If the load then failed, the file had
    /// already been moved out of the normalized tree and its row said COMPLETED.
    ///
    /// The flow is now:
    ///
    ///   StageUploadService  PUT succeeded    -> INGESTION_STATUS=STAGED, FILE_STATUS=INPIPELINE
    ///                                          (file stays exactly where it is)
    ///   AI solution app     load succeeded   -> INGESTION_STATUS=COMPLETED, ERROR_MESSAGE=NULL
    ///                       load failed      -> INGESTION_STATUS=FAILED, FILE_STATUS=NEW,
    ///                                          APPROVAL_STATUS=PENDING, ERROR_MESSAGE=&lt;reason&gt;
    ///   THIS service        sees COMPLETED   -> moves the file to ArchiveRoot,
    ///                                          FILE_STATUS=ARCHIVED, ARCHIVED_DATE=now
    ///
    /// A failed load therefore leaves the file in place and the row back in the approval queue,
    /// which is what makes it retryable at all. The existing ArchiveCleanupService retention sweep
    /// is unchanged: it still keys off ARCHIVED_DATE, which is still only ever set here.
    /// </summary>
    internal sealed class ArchiveCompletedService
    {
        private readonly Config _config;
        private readonly Logger _logger;
        private readonly SnowflakeContext _context;
        private readonly DetailRepository _detailRepository;

        public ArchiveCompletedService(Config config, Logger logger)
        {
            _config = config;
            _logger = logger;

            _context = new SnowflakeContext(config, logger);

            SnowflakeExecutorFactory factory =
                new SnowflakeExecutorFactory(
                    _context,
                    new ProcessRunner(config, logger),
                    logger);

            _detailRepository =
                new SnowflakeRepositoryContext(
                    _context,
                    factory.CreateSqlExecutor(),
                    logger).Detail;
        }

        public void Execute()
        {
            _logger.Log("");
            _logger.Log("==============================================================");
            _logger.Log("ARCHIVE COMPLETED FILES");
            _logger.Log("==============================================================");

            if (string.IsNullOrWhiteSpace(_config.ArchiveRoot))
            {
                _logger.Log("archiveRoot is not configured - nothing to archive.");
                return;
            }

            List<string[]> rows;

            try
            {
                rows = _detailRepository.GetCompletedForArchive(0);
            }
            catch (Exception ex)
            {
                _logger.Log("ARCHIVE COMPLETED : could not read the pending rows : " + ex.Message);
                return;
            }

            if (rows == null || rows.Count == 0)
            {
                _logger.Log("No files are waiting to be archived "
                            + "(nothing at INGESTION_STATUS='COMPLETED' with FILE_STATUS='"
                            + StatusConstants.FileStatus.InPipeline + "').");
                return;
            }

            _logger.Log(rows.Count + " file(s) reported COMPLETED by the downstream load.");

            int archived = 0;
            int missing = 0;
            int failed = 0;

            foreach (string[] row in rows)
            {
                if (row == null || row.Length < 2)
                    continue;

                long detailId;

                if (!long.TryParse((row[0] ?? "").Trim(), out detailId))
                    continue;

                string currentPath = (row[1] ?? "").Trim();

                // A row registered by another server or configuration (2026-10-15,
                // notes/enableless_issue.md): its file is not in any of this server's trees, so it
                // is not this server's to move. It used to be moved into archiveRoot under just its
                // file name. Left untouched; the row stays selectable and is logged every pass until
                // it is cleaned up.
                if (currentPath.Length > 0 && !PathHelper.IsUnderServerRoot(_config, currentPath))
                {
                    _logger.Log("ARCHIVE COMPLETED : DETAIL_ID " + detailId + " left untouched - "
                                + PathHelper.ForeignPathMessage(currentPath));
                    failed++;
                    continue;
                }

                try
                {
                    string archivePath = BuildArchivePath(currentPath);

                    if (string.IsNullOrEmpty(archivePath))
                    {
                        _logger.Log("ARCHIVE COMPLETED : DETAIL_ID " + detailId
                                    + " has no usable CURRENT_PATH - skipped.");
                        failed++;
                        continue;
                    }

                    bool moved = MoveFile(currentPath, archivePath);

                    if (moved)
                    {
                        // Archiving the LAST file out of a year-month folder leaves it empty; drop
                        // the folder, but never its FILE_BATCH_FOLDER row - detail rows still
                        // reference it (see PathHelper.DeleteFolderIfEmpty).
                        PathHelper.DeleteFolderIfEmpty(currentPath, _logger);
                    }

                    if (!moved)
                    {
                        // Already gone from disk. The row must still be closed out, or it is
                        // re-selected on every future pass forever - the same tolerance
                        // ArchiveCleanupService applies.
                        missing++;
                    }

                    if (!_detailRepository.ArchiveCompleted(detailId, archivePath))
                    {
                        _logger.Log("ARCHIVE COMPLETED : DETAIL_ID " + detailId
                                    + " - the file moved but the row could not be updated; it will "
                                    + "be retried on the next pass.");
                        failed++;
                        continue;
                    }

                    archived++;
                }
                catch (Exception ex)
                {
                    failed++;
                    _logger.Log("ARCHIVE COMPLETED : DETAIL_ID " + detailId + " failed : "
                                + ex.Message);
                }
            }

            _logger.Log(string.Format(
                "ARCHIVE COMPLETED : archived {0}, already gone from disk {1}, failed {2}.",
                archived, missing, failed));
        }

        /// <summary>
        /// Mirrors the layout StageUploadService's own MoveToArchive used: the file's path relative
        /// to the normalized root is preserved underneath ArchiveRoot, so
        /// System\Client\Enable\yyyy_MM survives the move and ArchiveCleanupService's empty-folder
        /// cascade still works unchanged.
        /// </summary>
        private string BuildArchivePath(string currentPath)
        {
            if (string.IsNullOrWhiteSpace(currentPath))
                return null;

            // Relative to whichever of this server's trees the file is in, matched on a folder
            // boundary (2026-10-15) - it used to be a plain prefix test against normalizedRoot
            // only, so a quarantined file lost its System\Client\Enable\yyyy_MM structure.
            string root;

            string relative =
                PathHelper.RelativeToServerRoot(_config, currentPath, out root);

            if (string.IsNullOrEmpty(relative))
            {
                // Outside the normalized root (a quarantined file, or a path from an older layout) -
                // keep just the file name rather than guessing at a structure.
                relative = Path.GetFileName(currentPath);
            }

            return Path.Combine(_config.ArchiveRoot, relative);
        }

        private bool MoveFile(string source, string destination)
        {
            string longSource = LongPath.ToLongPathSafe(source);

            if (!File.Exists(longSource))
                return false;

            // Already where it is going - a file re-approved from archiveRoot (its CURRENT_PATH was
            // overwritten with the archive path the first time round). The "already archived"
            // branch below would otherwise DELETE it as a duplicate of itself.
            if (string.Equals(
                    Path.GetFullPath(source).TrimEnd('\\'),
                    Path.GetFullPath(destination).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
                return true;

            string folder = Path.GetDirectoryName(destination);

            if (!string.IsNullOrEmpty(folder))
                Directory.CreateDirectory(LongPath.ToLongPathSafe(folder));

            string longDestination = LongPath.ToLongPathSafe(destination);

            if (File.Exists(longDestination))
            {
                // Same file already archived by an earlier interrupted pass - drop the duplicate
                // rather than failing the row.
                try { File.Delete(longSource); } catch { }
                return true;
            }

            File.Move(longSource, longDestination);
            return true;
        }
    }
}
