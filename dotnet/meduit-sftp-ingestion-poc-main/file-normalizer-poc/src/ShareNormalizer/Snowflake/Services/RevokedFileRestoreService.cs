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
    /// Brings a REVOKED file back out of the archive and into the normalized tree, so it can go
    /// through approval and load into MDM again - added 2026-09-16 (notes/Revoke.md).
    ///
    /// WHY IT EXISTS: a file can be loaded into MDM against a WRONG MAPPING. When that is noticed
    /// the data is purged from MDM, and the same file then has to be re-loaded. By that point the
    /// pipeline has already finished with it: the physical file has been moved out to
    /// <see cref="Config.ArchiveRoot"/> (uploaded then archived) or
    /// <see cref="Config.ArchiveRejectRoot"/> (rejected then archived), and its row is terminal.
    /// Nothing in the pipeline could reverse that, so there was no way back short of editing the
    /// table and copying the file by hand.
    ///
    /// The REVOKE button in the approval app now writes the request:
    ///
    ///   UI press          FILE_STATUS=REUPLOAD, APPROVAL_STATUS=PENDING,
    ///                     INGESTION_STATUS=NOT_STARTED   (by DETAIL_ID)
    ///   THIS service      finds the file under ArchiveRoot / ArchiveRejectRoot, moves it back into
    ///                     the normalized tree, then FILE_STATUS=NEW - which is what puts the row
    ///                     back in the app's Pending Review list
    ///   SME              re-approves it exactly like any other pending file
    ///   StageUploadService uploads it again, unchanged - no special case anywhere downstream
    ///
    /// Runs FIRST in the Rename/StageUpload phase. That ordering is deliberate: a restored row
    /// needs a human decision before anything else can act on it, so the earlier it lands the
    /// sooner it is visible; and going first means the restore is done even if a later stage in the
    /// same pass fails.
    ///
    /// Deliberately NOT gated behind a new config key - there is nothing to configure. It reads
    /// ArchiveRoot / ArchiveRejectRoot / NormalizedRoot, which already exist, and does nothing at
    /// all when no row is at REUPLOAD.
    /// </summary>
    internal sealed class RevokedFileRestoreService : IDisposable
    {
        private readonly Config _config;

        private readonly Logger _logger;

        private readonly SnowflakeContext _context;

        private readonly ISnowflakeExecutor _executor;

        private readonly SnowflakeRepositoryContext _repository;

        private int _restored;

        private int _missing;

        private int _failed;

        public RevokedFileRestoreService(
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
            _restored = 0;
            _missing = 0;
            _failed = 0;

            _logger.Log("");
            _logger.Log("==============================================================");
            _logger.Log("RESTORE REVOKED FILES");
            _logger.Log("==============================================================");

            if (string.IsNullOrWhiteSpace(_config.NormalizedRoot))
            {
                _logger.Log(
                    "REVOKE RESTORE : normalizedRoot is not configured - cannot work out where a "
                    + "revoked file should go back to. Skipped.");

                return;
            }

            List<RevokedFileJob> jobs;

            try
            {
                jobs = _repository.Detail.GetRevokedFileJobs();
            }
            catch (Exception ex)
            {
                _logger.Log(
                    "REVOKE RESTORE : could not read the revoked rows : " + ex.Message);

                return;
            }

            _logger.Log(
                "Revoked files to restore : " + jobs.Count);

            if (jobs.Count == 0)
            {
                return;
            }

            foreach (RevokedFileJob job in jobs)
            {
                ProcessJob(job);
            }

            _logger.Log(
                "REVOKE RESTORE completed. Restored : "
                + _restored
                + ", File gone from disk : "
                + _missing
                + ", Failed : "
                + _failed);
        }

        private void ProcessJob(
            RevokedFileJob job)
        {
            string sourcePath =
                ResolveArchivedFile(job);

            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                // Not in either archive - but possibly already back in (or never out of) the
                // normalized tree. Two real ways (2026-10-14, notes/enableless.md):
                //   - a renamed file rejected by the SME before this build: RejectedFileArchiveService
                //     only looked at the stale QUARANTINE_PATH, found nothing, and marked the row
                //     REJECTED_ARCHIVED while the renamed file stayed in the normalized tree;
                //   - an earlier pass moved the file back but could not update the row.
                // Marking those FAILED as "purged" would throw away a file that is right there.
                string inPlace =
                    ResolveAlreadyInNormalizedTree(job);

                if (inPlace != null)
                {
                    try
                    {
                        if (_repository.Detail.RestoreRevokedFile(job.DetailId, inPlace))
                        {
                            _restored++;

                            _logger.Log(
                                "REVOKE RESTORE : DETAIL_ID " + job.DetailId + " - the file is already "
                                + "in the normalized tree at '" + inPlace + "'; set FILE_STATUS="
                                + StatusConstants.FileStatus.New + " / APPROVAL_STATUS="
                                + StatusConstants.ApprovalStatus.Pending + " - it is back in Pending Review.");

                            return;
                        }

                        _failed++;

                        _logger.Log(
                            "REVOKE RESTORE : DETAIL_ID " + job.DetailId + " - file found in place at '"
                            + inPlace + "' but the row could not be updated; it is retried next pass.");

                        return;
                    }
                    catch (Exception ex)
                    {
                        _failed++;

                        _logger.Log(
                            "REVOKE RESTORE : DETAIL_ID " + job.DetailId + " - could not update the row : "
                            + ex.Message);

                        return;
                    }
                }

                // Most plausibly the retention sweep already deleted it (archivePeriodDays /
                // archiveRejectPeriodDays), which is unrecoverable - there is no copy left to
                // restore. Closed out as FAILED with the reason rather than left selectable, so it
                // does not retry an impossible restore on every future pass.
                string reason =
                    "REVOKE could not be completed: the archived file was not found under "
                    + "archiveRoot or archiveRejectRoot. It was most likely deleted by the "
                    + "retention cleanup. Re-normalize it from the source share instead.";

                _logger.Log(
                    "REVOKE RESTORE : DETAIL_ID " + job.DetailId + " ('" + job.CurrentFileName
                    + "') - no archived file found. Marked "
                    + StatusConstants.FileStatus.Failed + ".");

                try
                {
                    _repository.Detail.MarkRevokeFailed(job.DetailId, reason);
                }
                catch (Exception ex)
                {
                    _logger.Log(
                        "REVOKE RESTORE : could not update DETAIL_ID " + job.DetailId + " : "
                        + ex.Message);
                }

                _missing++;

                return;
            }

            string destinationPath =
                ResolveRestoreDestination(job, sourcePath);

            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                _failed++;

                _logger.Log(
                    "REVOKE RESTORE : DETAIL_ID " + job.DetailId + " - found '" + sourcePath
                    + "' but could not work out where it belongs in the normalized tree; left "
                    + "alone for review.");

                return;
            }

            try
            {
                // MoveFile creates the destination folder (archiving deleted the year-month folder
                // if the file was the last one in it) and uniquifies the name if something is
                // already sitting there, so a revoke can never silently overwrite a file that has
                // arrived in the meantime.
                string restoredPath =
                    FileMovementHelper.MoveFile(
                        sourcePath,
                        destinationPath);

                if (!File.Exists(LongPath.ToLongPathSafe(restoredPath)))
                {
                    throw new ApplicationException(
                        "Restore verification failed for '" + restoredPath + "'.");
                }

                if (!_repository.Detail.RestoreRevokedFile(job.DetailId, restoredPath))
                {
                    // The file is back but the row still says REUPLOAD. Safe to retry: the next
                    // pass finds the file at the destination, MoveFile's source no longer exists,
                    // and the missing-file branch above would wrongly mark it FAILED - so say
                    // plainly what to check rather than leaving it to be discovered.
                    _failed++;

                    _logger.Log(
                        "REVOKE RESTORE : moved '" + sourcePath + "' -> '" + restoredPath
                        + "' but could NOT update DETAIL_ID " + job.DetailId
                        + ". The file is in place; its row still reads "
                        + StatusConstants.FileStatus.Reupload + " and needs setting to "
                        + StatusConstants.FileStatus.New + " by hand.");

                    return;
                }

                // The archive folder this file just left may now be empty - same tidy-up the
                // archive and reject-archive paths do when a file leaves a year-month folder. The
                // FILE_BATCH_FOLDER row is untouched: it describes the NORMALIZED tree, where the
                // file has just gone back to.
                PathHelper.DeleteFolderIfEmpty(sourcePath, _logger);

                _restored++;

                _logger.Log(
                    "REVOKE RESTORE : DETAIL_ID " + job.DetailId + " - moved '" + sourcePath
                    + "' -> '" + restoredPath + "' and set FILE_STATUS="
                    + StatusConstants.FileStatus.New + " / APPROVAL_STATUS="
                    + StatusConstants.ApprovalStatus.Pending
                    + " - it is back in Pending Review.");
            }
            catch (Exception ex)
            {
                _failed++;

                _logger.Log(
                    "REVOKE RESTORE : failed to restore '" + sourcePath + "' : " + ex.Message);
            }
        }

        /// <summary>
        /// Where the archived file actually is on disk, or null when it is nowhere to be found.
        ///
        /// ARCHIVE_PATH is the authoritative answer and is tried first - both the upload-archive and
        /// the reject-archive paths write that one column. It can legitimately be blank though
        /// (RejectedFileArchiveService records an empty one for a file that was already gone when it
        /// ran, and rows written by older builds may not have it), so both archive roots are then
        /// probed using the file's own relative position in the normalized tree.
        /// </summary>
        private string ResolveArchivedFile(
            RevokedFileJob job)
        {
            string recorded = (job.ArchivePath ?? "").Trim();

            if (recorded.Length > 0 &&
                File.Exists(LongPath.ToLongPathSafe(recorded)))
            {
                return recorded;
            }

            if (recorded.Length > 0)
            {
                _logger.Log(
                    "REVOKE RESTORE : ARCHIVE_PATH '" + recorded + "' does not exist - probing the "
                    + "archive roots for DETAIL_ID " + job.DetailId + ".");
            }

            string relative =
                RelativeToNormalizedTree(job);

            if (string.IsNullOrWhiteSpace(relative))
            {
                return null;
            }

            foreach (string root in new[] { _config.ArchiveRoot, _config.ArchiveRejectRoot })
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                string candidate =
                    Path.Combine(root.TrimEnd('\\', '/'), relative);

                if (File.Exists(LongPath.ToLongPathSafe(candidate)))
                {
                    return candidate;
                }

                // ArchiveCompletedService.BuildArchivePath falls back to the bare file name when a
                // path is outside the normalized root, so a flat copy is a real possibility.
                string flat =
                    Path.Combine(root.TrimEnd('\\', '/'), Path.GetFileName(relative));

                if (File.Exists(LongPath.ToLongPathSafe(flat)))
                {
                    return flat;
                }
            }

            return null;
        }

        /// <summary>
        /// Where the file has to go back to: its own place in the normalized tree.
        ///
        /// Derived from the ARCHIVE path's relative shape rather than from CURRENT_PATH, because for
        /// an uploaded-then-archived row CURRENT_PATH has been OVERWRITTEN with the archive path
        /// (see SnowflakeSqlBuilder.ArchiveCompleted) and no longer says where the file belongs.
        /// Both archive roots preserve System\Client\Enable\yyyy_MM underneath themselves, so
        /// stripping the root and grafting the remainder onto NormalizedRoot is an exact inverse.
        ///
        /// CURRENT_PATH is used only as a fallback, and only when it genuinely points into the
        /// normalized tree - which is the case for a reject-archived row, where
        /// MarkRejectedArchived left it alone.
        /// </summary>
        private string ResolveRestoreDestination(
            RevokedFileJob job,
            string sourcePath)
        {
            string normalizedRoot =
                (_config.NormalizedRoot ?? "").TrimEnd('\\', '/');

            foreach (string root in new[] { _config.ArchiveRoot, _config.ArchiveRejectRoot })
            {
                string relative =
                    StripRoot(sourcePath, root);

                if (relative == null)
                {
                    continue;
                }

                // A bare file name means the archive copy is flat (see ResolveArchivedFile), so it
                // carries no structure to restore - fall through to CURRENT_PATH below instead of
                // dropping the file at the root of the normalized tree.
                if (relative.IndexOf('\\') < 0 && relative.IndexOf('/') < 0)
                {
                    break;
                }

                return Path.Combine(normalizedRoot, relative);
            }

            string current = (job.CurrentPath ?? "").Trim();

            if (current.Length > 0 &&
                current.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }

            // Last resort: a quarantined file's path mirrors the normalized tree exactly (see
            // PathHelper.BuildQuarantinePath), so it maps across cleanly.
            string quarantined =
                StripRoot((job.QuarantinePath ?? "").Trim(), _config.QuarantineRoot);

            if (!string.IsNullOrWhiteSpace(quarantined))
            {
                return Path.Combine(normalizedRoot, quarantined);
            }

            return null;
        }

        /// <summary>
        /// The file's path when it is ALREADY in the normalized tree - where the archive path says it
        /// belongs, or CURRENT_PATH - and it is provably THIS row's file (same SHA-256 as FILE_HASH).
        /// Null when there is no such file. The hash check is what makes this safe: a newer file of
        /// the same name in the same folder is a different file, and must not be claimed by this row.
        /// </summary>
        private string ResolveAlreadyInNormalizedTree(
            RevokedFileJob job)
        {
            List<string> candidates = new List<string>();

            string recorded = (job.ArchivePath ?? "").Trim();

            if (recorded.Length > 0)
            {
                string destination = ResolveRestoreDestination(job, recorded);

                if (!string.IsNullOrWhiteSpace(destination))
                    candidates.Add(destination);
            }

            string normalizedRoot =
                (_config.NormalizedRoot ?? "").TrimEnd('\\', '/');

            string current = (job.CurrentPath ?? "").Trim();

            if (current.Length > 0 && StripRoot(current, normalizedRoot) != null)
                candidates.Add(current);

            string expectedHash = (job.FileHash ?? "").Trim();

            foreach (string candidate in candidates)
            {
                try
                {
                    if (!File.Exists(LongPath.ToLongPathSafe(candidate)))
                        continue;

                    if (expectedHash.Length == 0)
                    {
                        _logger.Log(
                            "REVOKE RESTORE : DETAIL_ID " + job.DetailId + " - '" + candidate + "' exists "
                            + "but the row has no FILE_HASH to prove it is the same file; not adopted.");

                        continue;
                    }

                    if (string.Equals(
                            HashUtil.Sha256File(candidate), expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }
                catch (Exception ex)
                {
                    _logger.Log(
                        "REVOKE RESTORE : DETAIL_ID " + job.DetailId + " - could not check '" + candidate
                        + "' : " + ex.Message);
                }
            }

            return null;
        }

        /// <summary>
        /// The file's path relative to the normalized (or quarantine) tree, used to probe the
        /// archive roots when ARCHIVE_PATH is not usable.
        /// </summary>
        private string RelativeToNormalizedTree(
            RevokedFileJob job)
        {
            string fromCurrent =
                StripRoot((job.CurrentPath ?? "").Trim(), _config.NormalizedRoot);

            if (!string.IsNullOrWhiteSpace(fromCurrent))
            {
                return fromCurrent;
            }

            string fromQuarantine =
                StripRoot((job.QuarantinePath ?? "").Trim(), _config.QuarantineRoot);

            if (!string.IsNullOrWhiteSpace(fromQuarantine))
            {
                return fromQuarantine;
            }

            return null;
        }

        /// <summary>
        /// <paramref name="path"/> with <paramref name="root"/> removed, or null when it is not
        /// under that root. Null rather than the unchanged path, so a caller can tell "not under
        /// this root" from "under it, at the top".
        /// </summary>
        /// <remarks>
        /// The match must land on a FOLDER BOUNDARY, not just a string prefix. This is not
        /// hypothetical tidiness - it is the production configuration:
        ///
        ///   archiveRoot       = E:\Meduit_Normalized\Archive
        ///   archiveRejectRoot = E:\Meduit_Normalized\ArchiveReject
        ///
        /// "...\ArchiveReject\MCD1\..." starts with "...\Archive", so a plain StartsWith left
        /// "Reject\MCD1\..." and every reject-archived file would have been restored to
        /// "organized\Reject\MCD1\..." - a folder that means nothing, with the file effectively
        /// lost. Caught by the self-test, not by reading this.
        /// </remarks>
        private static string StripRoot(
            string path,
            string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            string trimmed =
                root.TrimEnd('\\', '/');

            if (path.Length <= trimmed.Length)
            {
                return null;
            }

            if (!path.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            char boundary = path[trimmed.Length];

            if (boundary != '\\' && boundary != '/')
            {
                return null;
            }

            string relative =
                path.Substring(trimmed.Length).TrimStart('\\', '/');

            return relative.Length == 0 ? null : relative;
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
