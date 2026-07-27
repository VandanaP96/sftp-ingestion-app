using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Globalization;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// The last of the three Snowflake pipeline stages (after InventoryService, RenameService):
    /// for every detail row that's ready (validated by InventoryService, or approved via
    /// RenameService after a quarantine round-trip), PUTs the file to the configured Snowflake
    /// stage via the SnowCLI-backed executor (with retry, see RetryPolicy), moves the local file
    /// into ArchiveRoot, and updates FILE_BATCH_DETAIL inside a SQL transaction. Also derives the
    /// uploaded file's STAGE name (see BuildStageFileName): "{enable}_{cleaned file name}_{best-
    /// guess business date}{extension}" - the client/system prefix used to build the stage FOLDER
    /// path is intentionally NOT repeated in the file name itself.
    /// </summary>
    internal sealed class StageUploadService : IDisposable
    {
        private readonly Config _config;

        private readonly Logger _logger;

        private readonly WorkflowRuntimeStatistics
    _statistics;

        private readonly SnowflakeContext _context;

        private readonly ISnowflakeExecutor _sqlExecutor;

        private readonly ISnowflakeExecutor _stageExecutor;

        private readonly DetailRepository _detailRepository;

        private readonly ActivityRepository _activityRepository;

        private readonly object _activityLock =
            new object();

        private readonly object _databaseLock =
        new object();

        private readonly ActivityBuffer _activityBuffer =
            new ActivityBuffer();

        private readonly RetryPolicy _retryPolicy;

        private readonly object _statisticsLock =
            new object();

        private int _uploadedFiles;

        private int _failedFiles;

        private int _skippedFiles;

        private DateTime _started;

        public StageUploadService(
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

            _sqlExecutor =
                factory.CreateSqlExecutor();

            _stageExecutor =
    factory.CreateStageExecutor();

            _detailRepository =
                new DetailRepository(
                    _context,
                    _sqlExecutor,
                    logger);

            _activityRepository =
                new ActivityRepository(
                    _context,
                    _sqlExecutor,
                    logger);

            RetryOptions retryOptions =
    new RetryOptions();

            retryOptions.MaxAttempts =
                _config.RetryMaxAttempts;

            retryOptions.DelayMilliseconds =
                _config.RetryDelayMilliseconds;

            retryOptions.UseExponentialBackoff =
    _config.RetryUseExponentialBackoff;

            _retryPolicy =
                new RetryPolicy(
                    logger,
                    retryOptions);


        }

        /// <summary>
        /// Entry point.
        /// </summary>
        public void Execute()
        {
            LogServiceStart();

            _started = DateTime.Now;

            List<StageUploadJob> jobs =
                _detailRepository.GetStageUploadJobs();

            _logger.Log(
                "Pending Upload Jobs : "
                + jobs.Count);

            Parallel.ForEach(
                jobs,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism =
                        _config.StageUploadThreads
                },
                job =>
                {
                    try
                    {
                        ProcessUpload(job);
                    }
                    catch (Exception ex)
                    {
                        LogFailure(job, ex);

                        _detailRepository.UpdateError(
                            job.DetailId,
                            ex.Message);

                        lock (_activityLock)
                        {
                            _failedFiles++;

                            _statistics.Upload.IncrementFailed();

                            _activityBuffer.Add(
                                    CreateActivity(
                                    job.DetailId,
                                    "UPLOAD",
                                    "FAILED",
                                    ex.Message));
                        }
                    }
                });

            List<ActivityRecord> activities =
                _activityBuffer.Drain();

            if (activities.Count > 0)
            {
                _activityRepository
                    .InsertBatchTransaction(
                        activities);
            }

            LogServiceCompleted();
        }

        private void ProcessUpload(
    StageUploadJob job)
        {
            ValidateJob(job);

            LogUploadJob(job);

            _detailRepository.UpdateIngestionStart(
    job.DetailId);

            UploadToStage(job);

            string archiveFile =
                MoveToArchive(job);

            lock (_databaseLock)
            {
                _sqlExecutor.BeginTransaction();

                try
                {
                    UpdateDatabase(
                        job,
                        archiveFile);

                    _activityBuffer.Add(
                        CreateActivity(
                            job.DetailId,
                            "UPLOAD",
                            "SUCCESS",
                            "Upload completed"));

                    _sqlExecutor.CommitTransaction();
                }
                catch
                {
                    _sqlExecutor.RollbackTransaction();
                    throw;
                }
            }

            System.Threading.Interlocked.Increment(
    ref _uploadedFiles);

            _statistics.Upload.IncrementUploaded();

            LogSuccess(job);
        }

        private bool StageAlreadyContainsFile(
    StageUploadJob job)
        {
            // No longer used.
            return false;
        }


        /// <summary>
        /// Determines whether the file already exists
        /// in the configured Snowflake stage.
        /// </summary>
        //    private bool StageAlreadyContainsFile(
        //StageUploadJob job)
        //    {
        //        string stageFolder =
        //            BuildStageFolder(job);

        //        return
        //            _stageExecutor.StageFileExists(
        //                stageFolder,
        //                job.CurrentFileName);
        //    }



        /// <summary>
        /// Uploads one file into Snowflake stage.
        /// </summary>
        private void UploadToStage(
    StageUploadJob job)
        {
            string stageFolder =
     BuildStageFolder(job);

            string tempFile =
                Path.Combine(
                    Path.GetTempPath(),
                    BuildStageFileName(job));

            File.Copy(
                job.CurrentPath,
                tempFile,
                true);

            try
            {
                _retryPolicy.Execute(
                    () => UploadFileToStage(
                        tempFile,
                        stageFolder),
                    "Snowflake PUT");
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
        }

        private void UploadFileToStage(
    string tempFile,
    string stageFolder)
        {
            _logger.Log(
                "Uploading to Snowflake Stage...");

            bool uploaded =
                _stageExecutor.PutFile(
                    tempFile,
                    stageFolder);

            if (!uploaded)
            {
                throw new ApplicationException(
                    "PUT returned FALSE.");
            }
        }

        /// <summary>
        /// Verifies that the uploaded file exists
        /// inside the Snowflake stage.
        /// </summary>
        private void VerifyUpload(
    StageUploadJob job)
        {
            // Disabled.
            // SnowCLI 3.x no longer supports the old
            // stage list implementation used here.
        }

        /// <summary>
        /// Moves uploaded file into archive.
        /// </summary>
        private string MoveToArchive(
            StageUploadJob job)
        {
            _logger.Log(
                "Moving file to archive...");

            string archiveFolder =
                BuildArchiveFolder(job);

            string archiveFile =
                Path.Combine(
                    archiveFolder,
                    job.CurrentFileName);

            if (File.Exists(archiveFile))
{
    File.Delete(
        archiveFile);
}

archiveFile =
    FileMovementHelper.MoveFile(
        job.CurrentPath,
        archiveFile);

        if (!File.Exists(archiveFile))
{
    throw new ApplicationException(
        "Archive verification failed.");
}

        _logger.Log(
    "Archive completed.");

_logger.Log(
    archiveFile);    

            return archiveFile;
        }


        /// <summary>
        /// Converts a folder/file name into Snowflake stage format.
        /// Only replaces spaces with underscore.
        /// </summary>
        private string ToStageName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return value;

            return value.Replace(" ", "_");
        }

        /// <summary>
        /// Builds the uploaded file's name: {enable}_{fileName}_{businessDate}{extension}. The
        /// system/client prefix is only used internally, to strip a leading client name the source
        /// file may already carry (e.g. "1787 ..." for ST JOE EMS - 1787) - it is not part of the
        /// uploaded name itself, which starts with the enable name.
        /// </summary>
        private string BuildStageFileName(
    StageUploadJob job)
        {
            string originalName =
                Path.GetFileNameWithoutExtension(
                    job.CurrentFileName);

            string extension =
                Path.GetExtension(
                    job.CurrentFileName);

            string stageFolder =
                BuildStageFolder(job);

            string[] folderParts =
                stageFolder.Split('/');

            string clientPrefix = "";
            string enable = "";

            if (folderParts.Length >= 2)
            {
                clientPrefix = folderParts[1];
            }

            if (folderParts.Length >= 3)
            {
                enable = folderParts[2];
            }

            //
            // Extract actual client name from
            // MCD1_ST_JOE_EMS_1787
            //
            string clientName = clientPrefix;

            int firstUnderscore =
                clientName.IndexOf('_');

            if (firstUnderscore >= 0)
            {
                clientName =
                    clientName.Substring(
                        firstUnderscore + 1);
            }

            originalName =
                RemoveClientPrefix(
                    originalName,
                    clientName);

            originalName =
                RemoveSpecialCharacters(
                    originalName);

            DateTime businessDate =
                ExtractBestDate(
                    job.CurrentFileName,
                    File.GetLastWriteTime(
                        job.CurrentPath));

            List<string> parts =
                new List<string>();

            if (!string.IsNullOrWhiteSpace(enable))
            {
                parts.Add(enable);
            }

            if (!string.IsNullOrWhiteSpace(originalName))
            {
                parts.Add(originalName);
            }

            parts.Add(
                businessDate.ToString("yyyyMMdd"));

            return
                string.Join("_", parts)
                + extension;
        }

        private string RemoveSpecialCharacters(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            //
            // Replace every non-alphanumeric character with '_'
            //
            value = Regex.Replace(
                value,
                @"[^A-Za-z0-9]+",
                "_");

            //
            // Collapse multiple underscores
            //
            value = Regex.Replace(
                value,
                "_+",
                "_");

            //
            // Remove leading/trailing underscores
            //
            return value.Trim('_');
        }

        private static string RemoveClientPrefix(
    string fileName,
    string clientName)
        {
            if (string.IsNullOrWhiteSpace(fileName) ||
                string.IsNullOrWhiteSpace(clientName))
            {
                return fileName;
            }

            fileName =
                Regex.Replace(
                    fileName,
                    @"[^A-Za-z0-9]+",
                    "_");

            fileName =
                Regex.Replace(
                    fileName,
                    "_+",
                    "_")
                .Trim('_');

            clientName =
                Regex.Replace(
                    clientName,
                    @"[^A-Za-z0-9]+",
                    "_");

            clientName =
                Regex.Replace(
                    clientName,
                    "_+",
                    "_")
                .Trim('_');

            //
            // Try progressively removing trailing numeric
            // client codes until we find a match.
            //
            while (true)
            {
                if (fileName.StartsWith(
                        clientName + "_",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return fileName.Substring(
                        clientName.Length + 1);
                }

                Match match =
                    Regex.Match(
                        clientName,
                        @"^(.*)_\d+$");

                if (!match.Success)
                {
                    break;
                }

                clientName =
                    match.Groups[1].Value;
            }

            return fileName;
        }


        private DateTime ExtractBestDate(
    string fileName,
    DateTime fallback)
        {
            List<DateTime> dates =
                new List<DateTime>();

            AddDatesFromRegex(
                dates,
                fileName,
                @"(?<!\d)(20\d{2})(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(?!\d)",
                "yyyyMMdd");

            AddDatesFromRegex(
                dates,
                fileName,
                @"(?<!\d)(20\d{2})[-_.](0?[1-9]|1[0-2])[-_.](0?[1-9]|[12]\d|3[01])(?!\d)",
                "yyyy-M-d",
                true);

            //
            // MMDDYYYY
            //
            AddDatesFromRegex(
                dates,
                fileName,
                @"(?<!\d)(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(20\d{2})(?!\d)",
                "MMddyyyy");

            //
            // MMDDYY
            //
            AddDatesFromRegex(
                dates,
                fileName,
                @"(?<!\d)(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(\d{2})(?!\d)",
                "MMddyy");

            AddMonthNameDates(
                dates,
                fileName);

            if (dates.Count == 0)
                return fallback;

            //
            // Return the first valid date found.
            // (Healthcare filenames almost always contain only one business date.)
            //
            return dates[0];
        }

        private void AddDatesFromRegex(
    List<DateTime> dates,
    string text,
    string pattern,
    string format,
    bool normalizeSeparators = false)
        {
            MatchCollection matches =
                Regex.Matches(
                    text,
                    pattern,
                    RegexOptions.IgnoreCase);

            foreach (Match match in matches)
            {
                string value =
                    match.Value;

                if (normalizeSeparators)
                {
                    value =
                        value.Replace('_', '-')
                             .Replace('.', '-');
                }

                DateTime dt;

                if (DateTime.TryParseExact(
                    value,
                    format,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out dt))
                {
                    dates.Add(dt);
                }
            }
        }

        private void AddMonthNameDates(
    List<DateTime> dates,
    string fileName)
        {
            MatchCollection matches;

            //
            // 04 Apr 26
            // 04-Apr-26
            // 04_Apr_26
            //
            matches =
                Regex.Matches(
                    fileName,
                    @"(?<!\d)(0?[1-9]|[12]\d|3[01])[-_. ](Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[-_. ](\d{2}|\d{4})(?!\d)",
                    RegexOptions.IgnoreCase);

            foreach (Match match in matches)
            {
                string value =
                    Regex.Replace(
                        match.Value,
                        @"[-_.]+",
                        " ");

                DateTime dt;

                if (DateTime.TryParseExact(
                    value,
                    new[]
                    {
                "d MMM yy",
                "dd MMM yy",
                "d MMM yyyy",
                "dd MMM yyyy"
                    },
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out dt))
                {
                    dates.Add(dt);
                }
            }

            //
            // March 2025
            // Apr 2026
            //
            matches =
                Regex.Matches(
                    fileName,
                    @"(January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[-_ ]?(20\d{2}|\d{2})",
                    RegexOptions.IgnoreCase);

            foreach (Match match in matches)
            {
                string value =
                    Regex.Replace(
                        match.Value,
                        @"[-_]+",
                        " ");

                DateTime dt;

                if (DateTime.TryParseExact(
                    "01 " + value,
                    new[]
                    {
                "dd MMM yyyy",
                "dd MMM yy",
                "dd MMMM yyyy"
                    },
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out dt))
                {
                    dates.Add(dt);
                }
            }
        }




        private DateTime ResolveFileDate(
    string fileName)
        {
            System.Globalization.CultureInfo culture =
                System.Globalization.CultureInfo.InvariantCulture;

            //
            // YYYYMMDD
            //
            System.Text.RegularExpressions.Match match =
                System.Text.RegularExpressions.Regex.Match(
                    fileName,
                    @"(?<!\d)(20\d{2})(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])(?!\d)");

            if (match.Success)
            {
                return DateTime.ParseExact(
                    match.Value,
                    "yyyyMMdd",
                    culture);
            }

            //
            // YYYY-MM-DD
            //
            match =
                System.Text.RegularExpressions.Regex.Match(
                    fileName,
                    @"(20\d{2})[-_](0[1-9]|1[0-2])[-_](0[1-9]|[12]\d|3[01])");

            if (match.Success)
            {
                return DateTime.ParseExact(
                    match.Value.Replace("_", "-"),
                    "yyyy-MM-dd",
                    culture);
            }

            //
            // MMDDYYYY
            //
            match =
                System.Text.RegularExpressions.Regex.Match(
                    fileName,
                    @"(?<!\d)(0[1-9]|1[0-2])([0-2]\d|3[01])(20\d{2})(?!\d)");

            if (match.Success)
            {
                return DateTime.ParseExact(
                    match.Value,
                    "MMddyyyy",
                    culture);
            }

            //
            // MMDDYY
            //
            match =
                System.Text.RegularExpressions.Regex.Match(
                    fileName,
                    @"(?<!\d)(0[1-9]|1[0-2])([0-2]\d|3[01])(\d{2})(?!\d)");

            if (match.Success)
            {
                return DateTime.ParseExact(
                    match.Value,
                    "MMddyy",
                    culture);
            }

            //
            // Month YYYY
            //
            match =
                System.Text.RegularExpressions.Regex.Match(
                    fileName,
                    @"(?i)(January|February|March|April|May|June|July|August|September|October|November|December)\s+(20\d{2})");

            if (match.Success)
            {
                DateTime dt =
                    DateTime.ParseExact(
                        match.Value,
                        "MMMM yyyy",
                        culture);

                return new DateTime(
                    dt.Year,
                    dt.Month,
                    1);
            }

            //
            // YYYY_MM
            //
            match =
                System.Text.RegularExpressions.Regex.Match(
                    fileName,
                    @"(20\d{2})[-_](0[1-9]|1[0-2])");

            if (match.Success)
            {
                int year =
                    int.Parse(
                        match.Groups[1].Value);

                int month =
                    int.Parse(
                        match.Groups[2].Value);

                return new DateTime(
                    year,
                    month,
                    1);
            }

            //
            // No date found.
            // Use today's date.
            //
            return DateTime.Today;
        }

        /// <summary>
        /// Builds the stage folder preserving the directory structure
        /// but prefixes the client folder with the source system.
        ///
        //// Example:
        /// MCD1/MOMI CLIENT/2026_07
        ///
        /// becomes
        ///
        /// MCD1/MCD1_MOMI_CLIENT/2026_07
        /// </summary>
        private string BuildStageFolder(
    StageUploadJob job)
        {
            string normalizedRoot =
                Path.GetFullPath(
                    _config.NormalizedRoot);

            string currentFolder =
                Path.GetFullPath(
                    Path.GetDirectoryName(
                        job.CurrentPath));

            string relativePath =
                currentFolder.Substring(
                    normalizedRoot.Length);

            relativePath =
                relativePath.TrimStart('\\');

            string[] parts =
                relativePath.Split('\\');

            if (parts.Length >= 2)
            {
                string system =
                    parts[0];

                string client =
                    parts[1];

                //
                // Remove all special characters from client name
                //
                client =
                    RemoveSpecialCharacters(client);

                parts[1] =
                    system + "_" + client;
            }

            relativePath =
                string.Join(
                    "/",
                    parts);

            _logger.Log(
                "Stage Folder = " +
                relativePath);

            return relativePath;
        }

        /// <summary>
        /// Builds archive folder preserving
        /// normalized folder hierarchy.
        /// </summary>
        private string BuildArchiveFolder(
            StageUploadJob job)
        {
            string relativePath =
                Path.GetDirectoryName(
                    job.CurrentPath);

            relativePath =
                relativePath.Replace(
                    _config.NormalizedRoot,
                    "");

            relativePath =
                relativePath.TrimStart('\\');

            return Path.Combine(
                _config.ArchiveRoot,
                relativePath);
        }


        /// <summary>
        /// Updates metadata after successful upload
        /// and archive.
        /// </summary>
        private void UpdateDatabase(
    StageUploadJob job,
    string archiveFile)
        {
            _logger.Log(
                "Updating database...");

            bool updated =
                _detailRepository.FinishUpload(
                    job.DetailId,
                    BuildStageFullPath(job),
                    archiveFile);

            if (!updated)
            {
                throw new ApplicationException(
                    "Unable to update upload metadata.");
            }

            _logger.Log(
                "Database updated.");
        }

        /// <summary>
        /// Returns the full stage path stored in DB.
        /// </summary>
        private string BuildStageFullPath(
    StageUploadJob job)
        {
            string folder =
                BuildStageFolder(job);

            string fullPath =
                string.Format(
                    "@{0}/{1}/{2}",
                    _config.SnowflakeStage,
                    folder,
                    BuildStageFileName(job));

            _logger.Log(
                "Stage Full Path : "
                + fullPath);

            return fullPath;
        }

        /// <summary>
        /// Creates upload activity.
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
        /// Logs upload job.
        /// </summary>
        private void LogUploadJob(
            StageUploadJob job)
        {
            _logger.Log("");

            _logger.Log(
                "======================================");

            _logger.Log(
                "DETAIL_ID      : " +
                job.DetailId);

            _logger.Log(
                "FILE           : " +
                job.CurrentFileName);

            _logger.Log(
                "CURRENT PATH   : " +
                job.CurrentPath);

            _logger.Log(
                "STAGE PATH     : " +
                BuildStageFullPath(job));

            _logger.Log(
                "======================================");
        }

        /// <summary>
        /// Logs upload success.
        /// </summary>
        private void LogSuccess(
    StageUploadJob job)
{
    _logger.Log("");

    _logger.Log(
        "======================================");

    _logger.Log(
        "UPLOAD SUCCESS");

    _logger.Log(
        "DETAIL ID : "
        + job.DetailId);

    _logger.Log(
        "FILE      : "
        + job.CurrentFileName);

    _logger.Log(
        "ARCHIVED");

    _logger.Log(
        "======================================");
}

        /// <summary>
        /// Logs upload failure.
        /// </summary>
        private void LogFailure(
    StageUploadJob job,
    Exception ex)
{
    _logger.Log("");

    _logger.Log(
        "UPLOAD FAILED");

    _logger.Log(
        "DETAIL ID : " +
        job.DetailId);

    _logger.Log(
        "FILE      : " +
        job.CurrentFileName);

    _logger.Log(
        "ERROR     : " +
        ex.Message);

    if (ex.InnerException != null)
    {
        _logger.Log(
            ex.InnerException.Message);
    }

    _logger.Log(
        "======================================");
}

        /// <summary>
        /// Validates upload job.
        /// </summary>
        private void ValidateJob(
            StageUploadJob job)
        {
            if (job == null)
            {
                throw new ArgumentNullException(
                    "job");
            }

            if (string.IsNullOrWhiteSpace(
                job.CurrentPath))
            {
                throw new ApplicationException(
                    "Current path is empty.");
            }

            if (!File.Exists(
                job.CurrentPath))
            {
                throw new FileNotFoundException(
                    "Upload file not found.",
                    job.CurrentPath);
            }

            if (new FileInfo(job.CurrentPath).Length == 0)
{
    throw new ApplicationException(
        "Cannot upload an empty file.");
}

            if (string.IsNullOrWhiteSpace(
                job.CurrentFileName))
            {
                throw new ApplicationException(
                    "Current file name is empty.");
            }
        }

        /// <summary>
        /// Service started.
        /// </summary>
        private void LogServiceStart()
        {
            _logger.Log("");

            _logger.Log(
                "======================================");

            _logger.Log(
                "Stage Upload Service Started");

            _logger.Log(
                "======================================");
        }

        private void LogStatistics()
{
    _logger.Log("");

    _logger.Log(
        "Upload Statistics");

    _logger.Log(
        "Uploaded : "
        + _uploadedFiles);

    _logger.Log(
        "Skipped  : "
        + _skippedFiles);

    _logger.Log(
        "Failed   : "
        + _failedFiles);
}

        /// <summary>
        /// Service completed.
        /// </summary>
        private void LogServiceCompleted()
{
    TimeSpan elapsed =
        DateTime.Now - _started;

    _logger.Log("");

    _logger.Log("======================================");

    _logger.Log("Stage Upload Service Completed");

    _logger.Log("Uploaded Files : " +
        _uploadedFiles);

    _logger.Log("Failed Files   : " +
        _failedFiles);

    _logger.Log("Duration       : " +
        elapsed);

    _logger.Log("======================================");
}



        public void Dispose()
        {
            if (_sqlExecutor != null)
            {
                _sqlExecutor.Dispose();
            }

            if (_stageExecutor != null)
            {
                _stageExecutor.Dispose();
            }
        }


    }
}

