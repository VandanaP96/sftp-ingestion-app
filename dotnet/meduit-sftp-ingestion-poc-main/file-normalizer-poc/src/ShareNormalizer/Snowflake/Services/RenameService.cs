using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Meduit.ShareNormalizer;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Processes files that were automatically quarantined,
    /// renamed by SME and approved in Streamlit.
    ///
    /// Workflow
    ///
    /// Read READY rename jobs
    ///          │
    ///          ▼
    /// Validate record
    ///          │
    ///          ▼
    /// Move + Rename
    /// (Quarantine → Normalized)
    ///          │
    ///          ▼
    /// Update metadata
    ///          │
    ///          ▼
    /// Insert Activity
    /// </summary>
    internal sealed class RenameService : IDisposable
    {
        private readonly Config _config;

        private readonly Logger _logger;

        private readonly SnowflakeContext _context;

        private readonly WorkflowRuntimeStatistics
    _statistics;

        //private readonly SnowCliExecutor _executor;

        private readonly ISnowflakeExecutor _executor;

        private readonly SnowflakeRepositoryContext
    _repository;

        //private readonly object _fileMoveLock = new object();

    private readonly ActivityBuffer _activityBuffer =
    new ActivityBuffer();

        private readonly object _activityLock =
    new object();

        public RenameService(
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

        /// <summary>
        /// Entry point.
        /// </summary>
        public void Execute()
        {
            LogServiceStart();

            List<RenameJob> jobs =
                _repository.Detail.GetRenameJobs();

            _logger.Log(
                "Rename Jobs Returned : "
                + jobs.Count);

            _logger.Log(
                string.Format(
                    "Rename jobs found : {0}",
                    jobs.Count));

            // Rows registered by another server or configuration (2026-10-15,
            // notes/enableless_issue.md): their quarantine and normalized paths are in someone
            // else's tree, so moving the file is not this server's job. Filtered out BEFORE the
            // loop, so a skipped row neither fails every pass nor writes a FAILED activity row each
            // time the loop runs.
            // A BLANK path is not "foreign" - ValidateJob still reports that as before.
            Func<string, bool> isForeign = p =>
                !string.IsNullOrWhiteSpace(p) && !PathHelper.IsUnderServerRoot(_config, p);

            jobs = jobs.Where(job =>
            {
                if (job == null)
                    return false;

                string foreign =
                    isForeign(job.QuarantinePath) ? job.QuarantinePath
                    : isForeign(job.OriginalPath) ? job.OriginalPath
                    : null;

                if (foreign == null)
                    return true;

                _logger.Log("RENAME : DETAIL_ID " + job.DetailId + " left untouched - "
                            + PathHelper.ForeignPathMessage(foreign));

                return false;
            }).ToList();

            Parallel.ForEach(

    jobs,

    new ParallelOptions
    {
        MaxDegreeOfParallelism =
            _config.RenameThreads
    },

    job =>
    {
        try
        {
            ProcessRenameJob(job);
        }
        catch (Exception ex)
        {
            _logger.Log(
                "RENAME ERROR : " +
                ex.Message);

            _statistics.Rename.IncrementFailed();

            ActivityRecord activity =
                CreateActivity(
                    job.DetailId,
                    "RENAME",
                    "FAILED",
                    ex.Message);

            _activityBuffer.Add(activity);
        }

    });

            List<ActivityRecord> activities =
    _activityBuffer.Drain();

if (activities.Count > 0)
{
    _repository.Activity
        .InsertBatchTransaction(
            activities);
}

LogServiceCompleted();
        }

        /// <summary>
        /// Processes one rename request.
        /// </summary>
        private void ProcessRenameJob(
            RenameJob job)
        {
            ValidateJob(job);

            if (!IsJobValid(job))
{
    throw new ApplicationException(
        "Invalid rename job.");
}

EnsureDestinationFolder(job);

            LogRenameJob(job);

            string destinationFile =
                ComputeDestinationPath(job);

            string normalizedFile;

            if (File.Exists(LongPath.ToLongPathSafe(job.QuarantinePath)))
            {
                normalizedFile =
                    MoveAndRename(job, destinationFile);
            }
            else if (File.Exists(LongPath.ToLongPathSafe(destinationFile)))
            {
                // A previous run already moved the file but was killed before the database
                // update below committed - RENAME_STATUS is still 'READY', which is why this
                // job was picked up again. The physical move is done; finish the database
                // update instead of failing forever on a quarantine file that is gone.
                _logger.Log("");

                _logger.Log(
                    "RECOVERY : quarantine file is gone but the destination file already exists - " +
                    "a previous run must have completed the move before being interrupted. Finishing the database update only.");

                normalizedFile = destinationFile;
            }
            else
            {
                throw new FileNotFoundException(
                    "Quarantined file not found.",
                    job.QuarantinePath);
            }

            UpdateDatabase(
                job,
                normalizedFile);

            ActivityRecord activity =
    CreateActivity(
        job.DetailId,
        "RENAME",
        "SUCCESS",
        "Rename completed successfully.");

_activityBuffer.Add(activity);

            _statistics.Rename.IncrementSuccess();

        }

        /// <summary>
        /// Validates rename request.
        /// </summary>
        private void ValidateJob(
            RenameJob job)
        {
            if (job == null)
            {
                throw new ArgumentNullException(
                    "job");
            }

            if (string.IsNullOrWhiteSpace(
                job.QuarantinePath))
            {
                throw new ApplicationException(
                    "Quarantine path is empty.");
            }

            // NOTE: whether the quarantine file still physically exists is checked in
            // ProcessRenameJob, not here - a missing file there can mean either a genuine
            // problem, or that a previous interrupted run already completed the move (see the
            // RECOVERY path in ProcessRenameJob).

            if (string.IsNullOrWhiteSpace(
                job.CurrentFileName))
            {
                throw new ApplicationException(
                    "Current file name is empty.");
            }

            if (string.IsNullOrWhiteSpace(
                job.OriginalPath))
            {
                throw new ApplicationException(
                    "Original path is empty.");
            }
        }

        /// <summary>
        /// The path a rename job's file should end up at in the Normalized tree - computed
        /// separately from the actual move so ProcessRenameJob can check it (recovery path)
        /// before deciding whether a move is still needed.
        /// </summary>
        private string ComputeDestinationPath(
            RenameJob job)
        {
            string normalizedFolder =
                Path.GetDirectoryName(
                    job.OriginalPath);

            if (string.IsNullOrWhiteSpace(
                normalizedFolder))
            {
                throw new ApplicationException(
                    "Unable to determine normalized folder.");
            }

            return
                Path.Combine(
                    normalizedFolder,
                    job.CurrentFileName);
        }

        /// <summary>
        /// Moves the file from Quarantine back to the
        /// Normalized folder while renaming it.
        /// </summary>
        private string MoveAndRename(
            RenameJob job,
            string destinationFile)
        {
            _logger.Log("");

            _logger.Log(
                "Moving file from Quarantine to Normalized...");

            _logger.Log(
                "SOURCE      : " +
                job.QuarantinePath);

            _logger.Log(
                "DESTINATION : " +
                destinationFile);

            destinationFile =
    FileMovementHelper.MoveFile(
        job.QuarantinePath,
        destinationFile);

            _logger.Log(
                "File moved successfully.");

            return destinationFile;
        }

        /// <summary>
        /// Updates metadata after successful rename.
        /// </summary>
        private void UpdateDatabase(
            RenameJob job,
            string normalizedFile)
        {
            _logger.Log(
                "Updating metadata...");

            bool updated;

            // The name the file ACTUALLY has now (2026-10-14, notes/enableless.md). MoveFile adds
            // "_1" when a file of the approved name is already in the folder, and recording the
            // approved name instead left CURRENT_FILE_NAME disagreeing with CURRENT_PATH - which the
            // stage upload, the archive and a later REVOKE all read.
updated =
    _repository.Detail.FinishRename(
        job.DetailId,
        Path.GetFileName(normalizedFile),
        normalizedFile);

            if (!updated)
            {
                throw new ApplicationException(
                    "Unable to update FILE_BATCH_DETAIL.");
            }

            _logger.Log(
                "Metadata updated successfully.");
        }

        /// <summary>
        /// Creates an activity record.
        /// </summary>
        private ActivityRecord CreateActivity(
            long detailId,
            string activityType,
            string status,
            string message)
        {
            ActivityRecord activity =
                new ActivityRecord();

            activity.DetailId =
                detailId;

            activity.ActivityType =
                activityType;

            activity.ActivityStatus =
                status;

            activity.ActivityMessage =
                message;

            activity.ExecutedBy =
                Environment.UserName;

            activity.DurationSeconds =
                0;

            activity.ErrorCode =
                "";

            activity.ErrorMessage =
                "";

            return activity;
        }

        /// <summary>
        /// Writes job information into the log.
        /// </summary>
        private void LogRenameJob(
            RenameJob job)
        {
            _logger.Log("");

            _logger.Log(
                "========================================");

            _logger.Log(
                "DETAIL_ID      : " +
                job.DetailId);

            _logger.Log(
                "ORIGINAL NAME  : " +
                job.OriginalFileName);

            _logger.Log(
                "CURRENT NAME   : " +
                job.CurrentFileName);

            _logger.Log(
                "QUARANTINE     : " +
                job.QuarantinePath);

            _logger.Log(
                "ORIGINAL PATH  : " +
                job.OriginalPath);

            _logger.Log(
                "========================================");
        }

        

                /// <summary>
        /// Determines whether the rename job is still valid.
        /// This prevents processing stale records.
        /// </summary>
        private bool IsJobValid(
            RenameJob job)
        {
            if (job == null)
                return false;

            if (job.DetailId <= 0)
                return false;

            if (string.IsNullOrWhiteSpace(
                job.CurrentFileName))
                return false;

            if (string.IsNullOrWhiteSpace(
                job.QuarantinePath))
                return false;

            return true;
        }

        /// <summary>
        /// Ensures the normalized destination folder exists.
        /// </summary>
        private void EnsureDestinationFolder(
            RenameJob job)
        {
            string folder =
                Path.GetDirectoryName(
                    job.OriginalPath);

            if (string.IsNullOrWhiteSpace(folder))
            {
                throw new ApplicationException(
                    "Unable to determine destination folder.");
            }

            string longFolder =
                LongPath.ToLongPathSafe(folder);

            if (!Directory.Exists(longFolder))
            {
                Directory.CreateDirectory(longFolder);
            }
        }

        /// <summary>
        /// Writes start banner.
        /// </summary>
        private void LogServiceStart()
        {
            _logger.Log("");
            _logger.Log("==========================================");
            _logger.Log("Rename Service Started");
            _logger.Log("==========================================");
        }

        /// <summary>
        /// Writes completion banner.
        /// </summary>
        private void LogServiceCompleted()
        {
            _logger.Log("");
            _logger.Log("==========================================");
            _logger.Log("Rename Service Completed");
            _logger.Log("==========================================");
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