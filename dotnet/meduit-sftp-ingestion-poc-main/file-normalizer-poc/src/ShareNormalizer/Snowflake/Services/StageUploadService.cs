using Meduit.ShareNormalizer;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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

            RecoverStuckIngestion();

            List<StageUploadJob> jobs =
                _detailRepository.GetStageUploadJobs();

            _logger.Log(
                "Pending Upload Jobs : "
                + jobs.Count);

            _cliProblem = null;
            _postponedFiles = 0;

            // Can snow.exe start at all? (2026-10-15) - checked once per pass, only when there is
            // something to upload, so an idle loop pass costs nothing. When the CLI is broken (it
            // cannot write its own log, a first-run bootstrap race ...) every PUT of the pass would
            // fail, and each failure used to send the SME's approval back to the grid. Nothing is
            // wrong with those files, so they now stay approved and are retried next pass.
            if (jobs.Count > 0)
            {
                SnowCliExecutor cli =
                    _stageExecutor as SnowCliExecutor;

                string cliProblem =
                    cli == null ? null : cli.CheckCliCanStart();

                if (cliProblem != null)
                {
                    LogUploadsPostponed(cliProblem, jobs.Count);

                    LogServiceCompleted();

                    return;
                }
            }

            // Every job's stage folder and name are decided ONCE, up front, on this thread - the
            // client/feed lookup (StageFolderMapping) reads and writes its mapping file and queries
            // Snowflake, neither of which belongs inside the parallel loop. It also means the folder
            // and name logged, uploaded and recorded can never differ from each other.
            Dictionary<long, StageTarget> targets =
                PrepareTargets(jobs);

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
                        StageTarget target;
                        targets.TryGetValue(job.DetailId, out target);

                        ProcessUpload(job, target);
                    }
                    catch (Exception ex) when (SnowCliExecutor.IsCliEnvironmentFailure(ex.Message))
                    {
                        // snow.exe broke DURING the pass (the pre-check above passed). Same rule as
                        // the pre-check: the file and the approval are fine, so the row goes back to
                        // NOT_STARTED - still approved - and the rest of the pass is skipped.
                        PostponeUpload(job, ex.Message);
                    }
                    catch (Exception ex)
                    {
                        LogFailure(job, ex);

                        // Back to the approval grid, flagged FAILED with the reason (2026-10-14) -
                        // see SnowflakeSqlBuilder.MarkUploadFailed. Under _databaseLock so it cannot
                        // land inside another thread's upload transaction on the shared connection.
                        try
                        {
                            lock (_databaseLock)
                            {
                                _detailRepository.MarkUploadFailed(
                                    job.DetailId,
                                    ex.Message);
                            }
                        }
                        catch (Exception markEx)
                        {
                            // The row stays IN_PROGRESS and RecoverStuckIngestion re-queues it next
                            // pass - never lost, just retried.
                            _logger.Log("UPLOAD FAILED and the row could not be updated (DETAIL_ID "
                                        + job.DetailId + ") : " + markEx.Message);
                        }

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

            if (_cliProblem != null)
            {
                LogUploadsPostponed(_cliProblem, _postponedFiles);
            }

            LogServiceCompleted();
        }

        // Set when snow.exe cannot start (2026-10-15); every job after that is postponed, not tried.
        private volatile string _cliProblem;

        private int _postponedFiles;

        /// <summary>
        /// An upload postponed because snow.exe itself cannot start: the row goes back from
        /// IN_PROGRESS to NOT_STARTED with its approval untouched, so the next pass retries it. No
        /// FAILED activity row - nothing failed about this file.
        /// </summary>
        private void PostponeUpload(
            StageUploadJob job,
            string error)
        {
            if (_cliProblem == null)
            {
                _cliProblem =
                    error.IndexOf("SNOW CLI CANNOT START", StringComparison.Ordinal) >= 0
                        ? error
                        : SnowCliExecutor.DescribeCliFailure(error, -1);
            }

            System.Threading.Interlocked.Increment(ref _postponedFiles);

            try
            {
                lock (_databaseLock)
                {
                    _detailRepository.ResetIngestionStart(job.DetailId);
                }
            }
            catch (Exception resetEx)
            {
                // Still IN_PROGRESS - RecoverStuckIngestion resets it at the start of the next pass.
                _logger.Log("UPLOAD POSTPONED but DETAIL_ID " + job.DetailId
                            + " could not be reset now (" + resetEx.Message
                            + ") - the next pass recovers it.");
            }

            _logger.Log("UPLOAD POSTPONED (snow CLI cannot start) : DETAIL_ID " + job.DetailId
                        + " '" + job.CurrentFileName + "' - stays approved, retried next pass.");
        }

        private void LogUploadsPostponed(
            string cliProblem,
            int files)
        {
            _logger.Log("");
            _logger.Log("==================== STAGE UPLOAD POSTPONED ====================");
            _logger.Log(cliProblem);
            _logger.Log(files + " approved file(s) were NOT uploaded and were NOT sent back to the "
                        + "approval grid - they stay approved and are retried automatically on the next "
                        + "pass, once snow.exe can start.");
            _logger.Log("================================================================");
        }

        /// <summary>
        /// Re-queues rows left at INGESTION_STATUS='IN_PROGRESS' by a previous run that was
        /// interrupted (crash, server restart, exe replaced mid-run) between UpdateIngestionStart
        /// and the upload transaction committing. Without this, GetStageUploadJobs' WHERE clause
        /// (INGESTION_STATUS='NOT_STARTED') would never select those rows again - they would sit
        /// there forever, neither uploaded nor retried nor flagged failed. Safe to run at the start
        /// of every pass: jobs are fetched once per Execute() call, so any row already IN_PROGRESS
        /// at that point cannot belong to this run.
        /// </summary>
        private void RecoverStuckIngestion()
        {
            int stuck =
                _detailRepository.CountStuckIngestion();

            if (stuck == 0)
            {
                return;
            }

            _logger.Log(
                "RECOVERY : " + stuck +
                " row(s) found stuck at INGESTION_STATUS='IN_PROGRESS' from a previous interrupted run - resetting to NOT_STARTED so they are retried.");

            _detailRepository.ResetStuckIngestion();
        }

        private void ProcessUpload(
    StageUploadJob job,
    StageTarget target)
        {
            // snow.exe already failed to start earlier in this pass - do not try (and fail) again.
            string cliProblem = _cliProblem;

            if (cliProblem != null)
            {
                throw new ApplicationException(cliProblem);
            }

            // The stage folder lookup itself failed this pass (Snowflake unreachable for it). The row
            // is still NOT_STARTED / FAILED and APPROVED, so the next pass selects it again unchanged.
            if (target != null && target.Postpone)
            {
                _logger.Log("UPLOAD POSTPONED : DETAIL_ID " + job.DetailId + " '" + job.CurrentFileName
                            + "' - " + target.Error + " It stays approved and is tried again next pass.");

                return;
            }

            ValidateJob(job);

            // The stage folder could not be resolved (client not onboarded under Fail, an
            // enable-less client with no feed, an ambiguous feed...). Failing here sends the file
            // back to the approval grid with the reason, instead of staging it where the AI app
            // cannot recognise it.
            if (target == null || target.Error != null)
            {
                throw new ApplicationException(
                    target == null ? "The Landing stage folder could not be resolved." : target.Error);
            }

            LogUploadJob(job, target);

            lock (_databaseLock)
            {
                _detailRepository.UpdateIngestionStart(
                    job.DetailId);
            }

            UploadToStage(job, target);

            // A pattern route with several clients (IntakeRoutes, 2026-11-03): the same file, same name,
            // in each of their folders - before the row is marked staged, so a failed copy sends the
            // file back to the grid exactly as a failed upload does.
            if (target.Copies != null)
            {
                foreach (StageTarget copy in target.Copies)
                {
                    UploadToStage(job, copy);
                }
            }

            // The file is NOT archived here any more (2026-09-01, notes/Issues_Encountered.md).
            // A successful PUT only means the file reached the Landing stage; whether the MDM load
            // actually consumed it is not known yet. Archiving at this point moved the file out of
            // the normalized tree before anyone could tell, and left no way back if the load failed.
            // The row parks at STAGED/INPIPELINE and ArchiveCompletedService picks it up once the
            // downstream app reports INGESTION_STATUS='COMPLETED'.
            lock (_databaseLock)
            {
                _sqlExecutor.BeginTransaction();

                try
                {
                    UpdateDatabase(job, target);

                    _activityBuffer.Add(
                        CreateActivity(
                            job.DetailId,
                            "UPLOAD",
                            "SUCCESS",
                            "Upload completed"));

                    // A file placed by a file name pattern route says so (2026-11-04): Meduit MDM reads these
                    // rows as the proof that this service applies routes, and warns before approving routed
                    // files while no such row exists (the server still ran the build without routes on
                    // 2026-11-03 and the Mankato files went to the intake client's own folder).
                    if (target.Routed)
                    {
                        _activityBuffer.Add(
                            CreateActivity(
                                job.DetailId,
                                "STAGE_ROUTE",
                                "SUCCESS",
                                "Staged by file name pattern route: " + target.FullPath));
                    }

                    // Meduit MDM's revoke reads these to remove every copy, not only STAGE_PATH.
                    if (target.Copies != null)
                    {
                        foreach (StageTarget copy in target.Copies)
                        {
                            _activityBuffer.Add(
                                CreateActivity(
                                    job.DetailId,
                                    "STAGE_COPY",
                                    "SUCCESS",
                                    "Staged copy: " + copy.FullPath));
                        }
                    }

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
    StageUploadJob job,
    StageTarget target)
        {
            string stageFolder =
                target.Folder;

            // A folder per job: two jobs staged under the same name in parallel used to share one
            // temp path and could upload each other's bytes. The PUT keeps the LOCAL file name, so
            // the name itself must stay exactly target.FileName.
            string tempFolder =
                Path.Combine(
                    Path.GetTempPath(),
                    "ShareNormalizerStage",
                    job.DetailId.ToString(System.Globalization.CultureInfo.InvariantCulture));

            Directory.CreateDirectory(tempFolder);

            ClearUnregisteredStageCopy(target);

            string tempFile =
                Path.Combine(
                    tempFolder,
                    target.FileName);

            File.Copy(
                LongPath.ToLongPathSafe(job.CurrentPath),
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

                try { Directory.Delete(tempFolder); }
                catch { }
            }
        }

        /// <summary>
        /// 2026-12-28 (user report MCD3_VALLEY_CHILDRENS VCHELNB DETAIL_ID 785353): the stage's directory table still held
        /// this exact path from an earlier upload (2026-11-25) whose run had since been deleted by a client purge. The PUT
        /// of the same bytes changed nothing the directory refresh could see (same path, same MD5), so the stream never
        /// raised an INSERT, LANDING_REGISTER never registered the file, and it sat STAGED with no landing run and no audit.
        /// When the directory table already knows this path and no landing run is registered for it, the stale copy is
        /// removed and the directory refreshed BEFORE the PUT, so the upload arrives as a new file. A path a run is
        /// registered for is left alone (re-sending a registered file is not a new load - unchanged behaviour). Best
        /// effort: a failed check is logged and the upload goes ahead as before.
        /// </summary>
        private void ClearUnregisteredStageCopy(
    StageTarget target)
        {
            if (target == null || string.IsNullOrEmpty(target.Folder) || string.IsNullOrEmpty(target.FileName))
            {
                return;
            }

            SnowflakeConfig cfg = _context.Config;
            string stage = (cfg.Stage ?? "").Contains(".") ? cfg.Stage : cfg.Database + "." + cfg.Schema + "." + cfg.Stage;
            string relative = target.Folder.Trim('/') + "/" + target.FileName;
            string literal = relative.Replace("'", "''");

            try
            {
                string known;
                string registered;

                lock (_databaseLock)
                {
                    known = _sqlExecutor.ExecuteScalar(
                        "SELECT COUNT(*) FROM DIRECTORY(@" + stage + ") WHERE RELATIVE_PATH = '" + literal + "'");

                    if ((known ?? "0").Trim() == "0")
                    {
                        return;
                    }

                    registered = _sqlExecutor.ExecuteScalar(
                        "SELECT COUNT(*) FROM " + cfg.Database + "." + cfg.Schema + ".CTL_LANDING_LOAD WHERE SOURCE_FILE_NAME = '" + literal + "'");
                }

                if ((registered ?? "0").Trim() != "0")
                {
                    return;
                }

                _logger.Log("STAGE COPY : " + relative + " is already in the Landing stage with no landing run registered for it "
                            + "(an earlier upload whose run was removed). Removing it and refreshing the stage first, so this upload "
                            + "is seen as a new file.");

                lock (_databaseLock)
                {
                    _sqlExecutor.ExecuteSql(
                        "REMOVE @" + stage + "/" + target.Folder.Trim('/') + "/ PATTERN = '.*/" + RegexLiteral(target.FileName).Replace("'", "''") + "'");
                    _sqlExecutor.ExecuteSql("ALTER STAGE " + stage + " REFRESH");
                }
            }
            catch (Exception ex)
            {
                _logger.Log("STAGE COPY : could not check " + relative + " for an earlier unregistered copy (" + ex.Message
                            + "); uploading as before.");
            }
        }

        /// <summary>A file name as a POSIX regex matching only itself (Snowflake PATTERN), backslashes doubled for the SQL literal.</summary>
        internal static string RegexLiteral(
    string name)
        {
            StringBuilder sb = new StringBuilder();

            foreach (char c in name ?? "")
            {
                if (".[]{}()*+?^$|\\".IndexOf(c) >= 0)
                {
                    sb.Append("\\\\");
                }

                sb.Append(c);
            }

            return sb.ToString() + "$";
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

            if (File.Exists(LongPath.ToLongPathSafe(archiveFile)))
{
    File.Delete(
        LongPath.ToLongPathSafe(archiveFile));
}

archiveFile =
    FileMovementHelper.MoveFile(
        job.CurrentPath,
        archiveFile);

        if (!File.Exists(LongPath.ToLongPathSafe(archiveFile)))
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
    StageUploadJob job,
    string stageFolder)
        {
            string originalName =
                Path.GetFileNameWithoutExtension(
                    job.CurrentFileName);

            string extension =
                Path.GetExtension(
                    job.CurrentFileName);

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

            //
            // MMDD.YY / MMDD_YY / MMDD-YY (2026-12-28, MCD3_APSMED "FOOH0112.26": the year is the file's extension). The
            // intake scan already read these (DATE_PATTERN 0112.26); the stage name fell back to the file's modified date.
            // PROD census 2026-12-28: only APSMED's 85 files have a name that no rule above reads and this one does.
            //
            AddDatesFromRegex(
                dates,
                fileName,
                @"(?<!\d)(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])[._-](\d{2})(?!\d)",
                "MMdd-yy",
                true);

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
        ///
        /// <b>Every segment is upper-cased (2026-08-22, see notes/Config_Driven_Process.txt)</b> -
        /// previously this was built directly from the file's raw physical path on disk, so the
        /// client/enable segments carried whatever mixed case the local `organized` folder happens to
        /// use (the Excel's canonical spelling, e.g. "Banner Air" - see
        /// notes/Normalization_Folder_Creation_Rule.md), even though FILE_BATCH_HEADER's own
        /// CLIENT_NAME/CLIENT_CODE/CLIENT_ID are ALL already stored upper case
        /// (SnowflakeSqlBuilder.InsertHeader/InventoryGroupingHelper/BuildClientId) - this was the one
        /// place that had silently diverged from that convention. Deliberately does NOT touch the
        /// LOCAL `organized`/`Quarantine`/`ArchiveRoot` folder structures, which are unaffected and
        /// keep the Excel's canonical spelling as before - only the logical Snowflake STAGE path
        /// string built here changes. System (parts[0], e.g. "MCD1") and year-month segments are
        /// already upper case/digits, so upper-casing them is a harmless no-op; it's the client and
        /// enable segments that actually needed it.
        ///
        /// Takes the folder's segments BELOW whichever of this server's roots it lives under
        /// (2026-10-15, notes/enableless_issue.md) - it used to cut NormalizedRoot's length off the
        /// front of CURRENT_PATH blindly, which built SING/SING_MEDUIT_NORMALIZED/... for rows a
        /// dev server registered and DRICKS LEGACY/... for re-approved files already in archiveRoot.
        /// See ResolveStageSegments.
        /// </summary>
        private string BuildStageFolder(
    string[] folderSegments)
        {
            string[] parts =
                (string[])folderSegments.Clone();

            string relativePath;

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

            for (int i = 0; i < parts.Length; i++)
            {
                parts[i] =
                    parts[i].ToUpperInvariant();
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
    StageTarget target)
        {
            _logger.Log(
                "Updating database...");

            bool updated =
                _detailRepository.FinishUpload(
                    job.DetailId,
                    target.FullPath,
                    target.FileName);

            if (!updated)
            {
                throw new ApplicationException(
                    "Unable to update upload metadata.");
            }

            _logger.Log(
                "Database updated.");
        }

        // ------------------------------------------------------------------------------------
        // Landing-stage folder + file name (2026-10-14, notes/enableless.md)
        // ------------------------------------------------------------------------------------

        /// <summary>Where one file goes in the Landing stage, decided once per pass.</summary>
        private sealed class StageTarget
        {
            public string Folder;      // e.g. MCD2/MCD2_CATHOLIC_HEALTH_SYSTEM_CHS/CHSHBRI/2026_08
            public string FileName;    // e.g. CHSHBRI_Inventory_20260815.csv
            public string FullPath;    // @LANDING_STAGE/<Folder>/<FileName>
            public string Origin;      // CFG (DB / MANUAL) or LEGACY
            public string Error;       // non-null = do not upload; becomes ERROR_MESSAGE
            public bool Postpone;      // with Error: not known this pass - leave the row approved, retry next pass
            public bool Routed;        // placed by a file name pattern route (IntakeRoutes, 2026-11-03)
            public List<StageTarget> Copies; // the route's other clients: the same file, same name, their folders
        }

        /// <summary>The pieces of a file's normalized location the stage path is built from.</summary>
        private sealed class StagePathParts
        {
            public string System;        // MCD2
            public string DiskClient;    // CATHOLIC HEALTH SYSTEM-CHS (normalized folder)
            public string DisplayName;   // MCD2_CATHOLIC_HEALTH_SYSTEM_CHS - FILE_BATCH_HEADER.CLIENT_ID, the CFG lookup key
            public string Enable;        // CHSHBRI, or "" for an enable-less file
            public string YearMonth;     // 2026_08
            public string[] Deeper;      // anything below year_month (not expected)
            public bool EnableLess;
        }

        /// <summary>A stage target as BulkLoader sees it (StageTarget is private to this service).</summary>
        internal sealed class PlannedTarget
        {
            public string Folder;
            public string FileName;
            public string FullPath;
            public string Origin;
            public string Error;
            public bool Postpone;
            public bool Routed;
            public List<string> CopyFolders = new List<string>();
        }

        /// <summary>
        /// The stage folder and file name each job would be uploaded to, built by exactly the code the upload
        /// uses (PrepareTargets: routes, CFG_ENABLE mapping, legacy fallback), with nothing uploaded and no row
        /// changed. Used by BulkLoader's plan (2026-12-09).
        /// </summary>
        /// <summary>
        /// BulkLoader: stage ONE file the caller has already claimed (INGESTION_STATUS BULK_IN_PROGRESS, so this
        /// server's scheduled pass never selects or recovers it) and registered. The same target resolution,
        /// validation, temp copy and PUT as ProcessUpload; refuses when the target is not the one the caller planned
        /// (the plan and the upload must agree on the folder and name) or when a route copies the file to several
        /// clients. Returns the stage path. The caller owns the claim, the File Intake write-back and any failure.
        /// </summary>
        internal string BulkUpload(
            StageUploadJob job,
            string expectedFullPath)
        {
            Dictionary<long, StageTarget> targets =
                PrepareTargets(new List<StageUploadJob> { job });

            StageTarget target;
            targets.TryGetValue(job.DetailId, out target);
            if (target == null || target.Error != null)
            {
                throw new ApplicationException(
                    target == null ? "The Landing stage folder could not be resolved." : target.Error);
            }

            if (target.Copies != null && target.Copies.Count > 0)
            {
                throw new ApplicationException("A name route copies this file to several clients; approve it in the app.");
            }

            if (!string.Equals(target.FullPath, expectedFullPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new ApplicationException(
                    "The stage target changed since the plan (" + target.FullPath + " instead of " + expectedFullPath + ").");
            }

            ValidateJob(job);
            UploadToStage(job, target);
            return target.FullPath;
        }

        /// <summary>BulkLoader: File Intake's upload write-back (STAGE_PATH, STAGE_FILE_NAME, INPIPELINE / STAGED) plus
        /// the UPLOAD activity row, exactly as a finished ProcessUpload writes them.</summary>
        internal void BulkFinishUpload(
            StageUploadJob job,
            string fullPath,
            string fileName)
        {
            lock (_databaseLock)
            {
                if (!_detailRepository.FinishUpload(job.DetailId, fullPath, fileName))
                {
                    throw new ApplicationException("Unable to update upload metadata.");
                }

                _activityRepository.InsertBatchTransaction(
                    new List<ActivityRecord> { CreateActivity(job.DetailId, "UPLOAD", "SUCCESS", "Upload completed (BulkLoader)") });
            }
        }

        internal Dictionary<long, PlannedTarget> PlanTargets(
            List<StageUploadJob> jobs)
        {
            return PrepareTargets(jobs).ToDictionary(
                kv => kv.Key,
                kv => new PlannedTarget
                {
                    Folder = kv.Value.Folder,
                    FileName = kv.Value.FileName,
                    FullPath = kv.Value.FullPath,
                    Origin = kv.Value.Origin,
                    Error = kv.Value.Error,
                    Postpone = kv.Value.Postpone,
                    Routed = kv.Value.Routed,
                    CopyFolders = (kv.Value.Copies ?? new List<StageTarget>()).Select(c => c.Folder).ToList()
                });
        }

        private Dictionary<long, StageTarget> PrepareTargets(
            List<StageUploadJob> jobs)
        {
            Dictionary<long, StageTarget> targets =
                new Dictionary<long, StageTarget>();

            if (jobs == null || jobs.Count == 0)
            {
                return targets;
            }

            StageFolderMapping mapping = null;

            if (_config.StageFolderMappingEnabled)
            {
                try
                {
                    mapping = new StageFolderMapping(_config, _logger, _sqlExecutor);
                }
                catch (Exception ex)
                {
                    _logger.Log("STAGE MAPPING : unavailable this pass (" + ex.Message + ").");
                }
            }

            // File name pattern routes (2026-11-03) apply where the CFG_ENABLE mapping does.
            IntakeRoutes routes =
                mapping == null ? null : new IntakeRoutes(_config, _logger, _sqlExecutor);

            int mapped = 0;
            int legacy = 0;
            int unresolved = 0;
            int postponed = 0;
            int routed = 0;

            foreach (StageUploadJob job in jobs)
            {
                StageTarget target;

                try
                {
                    target = BuildTarget(job, mapping, routes);
                }
                catch (Exception ex)
                {
                    target = new StageTarget
                    {
                        Error = "The Landing stage folder could not be built: " + ex.Message
                    };
                }

                if (target.Postpone)
                    postponed++;
                else if (target.Error != null)
                    unresolved++;
                else if (target.Origin == "LEGACY")
                    legacy++;
                else
                    mapped++;

                if (target.Routed)
                    routed++;

                targets[job.DetailId] = target;
            }

            if (mapping != null)
            {
                mapping.Save();
            }

            _logger.Log(
                "STAGE TARGETS : " + mapped + " from CFG_CLIENT/CFG_ENABLE, " + legacy
                + " with the previous folder structure, " + unresolved + " unresolved (returned to the "
                + "approval grid)" + (postponed > 0 ? ", " + postponed + " postponed (lookup failed, stay approved)" : "")
                + (routed > 0 ? ", " + routed + " placed by a file name pattern route" : "")
                + (mapping != null ? ", " + mapping.QueryCount + " Snowflake lookup(s)" : ""));

            return targets;
        }

        private StageTarget BuildTarget(
            StageUploadJob job,
            StageFolderMapping mapping,
            IntakeRoutes routes)
        {
            if (string.IsNullOrWhiteSpace(job.CurrentPath) ||
                string.IsNullOrWhiteSpace(job.CurrentFileName))
            {
                return new StageTarget { Error = "Current path is empty." };
            }

            string stageError;

            string[] folderSegments =
                ResolveStageSegments(job, out stageError);

            if (folderSegments == null)
            {
                _logger.Log("STAGE PATH : DETAIL_ID " + job.DetailId + " NOT staged - " + stageError);

                return new StageTarget { Error = stageError };
            }

            string legacyFolder =
                BuildStageFolder(folderSegments);

            StagePathParts parts =
                mapping == null ? null : SplitStagePath(folderSegments);

            // Mapping switched off, or a path this layout does not describe: the structure this
            // service has always used, byte for byte.
            if (parts == null)
            {
                return Legacy(job, legacyFolder);
            }

            // A file name pattern route decides the client before the CFG_ENABLE lookup does
            // (IntakeRoutes): the one case that lookup cannot answer, one enable registered under two
            // clients for two file layouts.
            if (routes != null)
            {
                string routeError;
                bool routeLookupFailed;

                IntakeRoutes.Route route =
                    routes.Find(parts.DisplayName, parts.Enable, job.CurrentFileName, out routeError, out routeLookupFailed);

                if (routeError != null)
                {
                    _logger.Log("ROUTES : DETAIL_ID " + job.DetailId + " '" + job.CurrentFileName + "' - " + routeError);

                    return new StageTarget { Error = routeError, Postpone = routeLookupFailed };
                }

                if (route != null)
                {
                    return RoutedTarget(job, parts, route, mapping);
                }
            }

            StageFolderMapping.Target t =
                mapping.Resolve(parts.System, parts.DisplayName, parts.Enable, job.CurrentFileName);

            if (t.Error != null)
            {
                // CFG_ENABLE could not be read and nothing is on file: neither the previous structure
                // nor a refusal would be a decision based on anything, so the file waits a pass.
                if (t.LookupFailed)
                {
                    return new StageTarget { Error = t.Error, Postpone = true };
                }

                bool fallback =
                    t.NotOnboarded &&
                    !parts.EnableLess &&
                    !string.Equals(_config.StageFolderMappingMissingAction, "Fail", StringComparison.OrdinalIgnoreCase);

                if (fallback)
                {
                    _logger.Log("STAGE MAPPING : '" + parts.DisplayName + "' / '" + parts.Enable + "' - "
                                + t.Reason + " - '" + job.CurrentFileName + "' is staged "
                                + "under the previous folder structure (stageFolderMappingMissingAction="
                                + _config.StageFolderMappingMissingAction + ").");

                    return Legacy(job, legacyFolder);
                }

                return new StageTarget { Error = t.Error };
            }

            List<string> segments = new List<string>
            {
                parts.System,
                SafeSegment(t.ClientId),
                SafeSegment(t.Feed),
                parts.YearMonth
            };

            segments.AddRange(parts.Deeper);

            string folder =
                string.Join("/", segments);

            string fileName =
                BuildMappedStageFileName(job, parts, t);

            _logger.Log(
                "Stage Folder = " + folder + "  (client/feed from " + t.Origin + ")");

            return new StageTarget
            {
                Folder = folder,
                FileName = fileName,
                FullPath = string.Format("@{0}/{1}/{2}", _config.SnowflakeStage, folder, fileName),
                Origin = t.Origin
            };
        }

        /// <summary>
        /// Where a routed file goes: every client of its route, under ONE file name (built for the
        /// first), so the AI app's write-back by STAGE_FILE_NAME reaches the row from any copy. The
        /// first is recorded as STAGE_PATH; with keep_default it is the folder the CFG_ENABLE lookup
        /// gives (when it gives one), and the routed clients are copies.
        /// </summary>
        private StageTarget RoutedTarget(
            StageUploadJob job,
            StagePathParts parts,
            IntakeRoutes.Route route,
            StageFolderMapping mapping)
        {
            List<StageFolderMapping.Target> targets =
                route.Targets.Select(r => new StageFolderMapping.Target { ClientId = r.ClientId, Feed = r.Feed, Origin = "ROUTE" }).ToList();

            if (route.KeepDefault)
            {
                StageFolderMapping.Target today =
                    mapping.Resolve(parts.System, parts.DisplayName, parts.Enable, job.CurrentFileName);

                if (today.Error == null)
                {
                    if (!targets.Any(x => string.Equals(x.ClientId, today.ClientId, StringComparison.OrdinalIgnoreCase)))
                        targets.Insert(0, today);
                }
                else
                {
                    _logger.Log("ROUTES : '" + job.CurrentFileName + "' - its route keeps today's folder as well, but '"
                                + parts.DisplayName + "' / '" + parts.Enable + "' does not resolve ("
                                + (today.Reason ?? today.Error) + ") - staged under the routed client(s) only.");
                }
            }

            string fileName =
                BuildMappedStageFileName(job, parts, targets[0]);

            StageTarget main =
                MappedTarget(parts, targets[0], fileName);

            main.Routed = true;
            main.Copies = targets.Skip(1).Select(x => MappedTarget(parts, x, fileName)).ToList();

            _logger.Log("ROUTES : DETAIL_ID " + job.DetailId + " '" + job.CurrentFileName + "' follows pattern '"
                        + route.Pattern + "' -> " + string.Join(", ", new[] { main }.Concat(main.Copies).Select(x => x.Folder)));

            return main;
        }

        private StageTarget MappedTarget(
            StagePathParts parts,
            StageFolderMapping.Target t,
            string fileName)
        {
            List<string> segments = new List<string>
            {
                parts.System,
                SafeSegment(t.ClientId),
                SafeSegment(t.Feed),
                parts.YearMonth
            };

            segments.AddRange(parts.Deeper);

            string folder =
                string.Join("/", segments);

            return new StageTarget
            {
                Folder = folder,
                FileName = fileName,
                FullPath = string.Format("@{0}/{1}/{2}", _config.SnowflakeStage, folder, fileName),
                Origin = t.Origin
            };
        }

        private StageTarget Legacy(
            StageUploadJob job,
            string legacyFolder)
        {
            string fileName =
                BuildStageFileName(job, legacyFolder);

            return new StageTarget
            {
                Folder = legacyFolder,
                FileName = fileName,
                FullPath = string.Format("@{0}/{1}/{2}", _config.SnowflakeStage, legacyFolder, fileName),
                Origin = "LEGACY"
            };
        }

        /// <summary>
        /// The folder segments (System, Client, [Enable,] yyyy_MM ...) of the file's CURRENT_PATH,
        /// below whichever of this server's roots it lives under - or null, with the reason, when a
        /// Landing stage folder must NOT be derived from it. Added 2026-10-15
        /// (notes/enableless_issue.md, logs/Data_Cleans/SFTP_UNC_ROOT_BUILDS_WRONG_STAGE_PATH.md).
        ///
        /// Two refusals, both of which used to produce a wrong stage path silently:
        ///   - the file is under none of normalizedRoot / quarantineRoot / archiveRoot /
        ///     archiveRejectRoot: the row was registered by another server or configuration, and
        ///     nothing about its path can be trusted to describe this server's layout;
        ///   - the first segment is not a source system (systemTokens, or a configured source's
        ///     system): the AI app takes stage segment 1 as the service line and segment 2 as the
        ///     client, so a shifted path quarantines as UNKNOWN_CLIENT_FOLDER - and, because the
        ///     app never re-registers a path it has already seen, every later re-approval of the
        ///     same row re-uploads to the same dead path while the row reads STAGED.
        /// The refusal sends the row back to the approval grid with the reason in ERROR_MESSAGE
        /// (MarkUploadFailed), instead of staging it where the AI app cannot recognise it.
        /// </summary>
        private string[] ResolveStageSegments(
            StageUploadJob job,
            out string error)
        {
            error = null;

            string folder =
                Path.GetDirectoryName(job.CurrentPath.Trim());

            string root;

            string relative =
                PathHelper.RelativeToServerRoot(_config, folder, out root);

            if (relative == null)
            {
                error = "Not staged: " + PathHelper.ForeignPathMessage(job.CurrentPath);
                return null;
            }

            string[] segments =
                relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length < 2 || !IsSourceSystem(segments[0]))
            {
                error = "Not staged: '" + job.CurrentPath + "' does not have the "
                        + "System\\Client\\[Enable\\]yyyy_MM layout below '" + root + "' (first folder '"
                        + (segments.Length > 0 ? segments[0] : "") + "' is not a source system: "
                        + string.Join(", ", KnownSourceSystems()) + ").";
                return null;
            }

            return segments;
        }

        private bool IsSourceSystem(
            string segment)
        {
            return KnownSourceSystems().Any(
                s => string.Equals(s, segment, StringComparison.OrdinalIgnoreCase));
        }

        private IEnumerable<string> KnownSourceSystems()
        {
            HashSet<string> systems =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_config.SystemTokens != null)
            {
                foreach (string token in _config.SystemTokens)
                {
                    if (!string.IsNullOrWhiteSpace(token))
                        systems.Add(token.Trim());
                }
            }

            if (_config.Sources != null)
            {
                foreach (SourceSpec source in _config.Sources)
                {
                    if (source != null && !string.IsNullOrWhiteSpace(source.System))
                        systems.Add(source.System.Trim());
                }
            }

            return systems;
        }

        /// <summary>
        /// Splits the folder segments into System\Client\[Enable\]yyyy_MM, or null when they do not
        /// have that shape (the caller then keeps the previous structure). The segments are already
        /// relative to this server's root - see ResolveStageSegments.
        /// </summary>
        private StagePathParts SplitStagePath(
            string[] p)
        {
            StagePathParts parts;

            if (p.Length == 3 && IsYearMonth(p[2]))
            {
                // <System>\<Client>\<yyyy_MM> - an ENABLE-LESS file: FILE_LIST resolved no enable,
                // so the feed has to come from what the user defined while onboarding.
                parts = new StagePathParts
                {
                    System = p[0],
                    DiskClient = p[1],
                    Enable = "",
                    YearMonth = p[2],
                    Deeper = new string[0],
                    EnableLess = true
                };
            }
            else if (p.Length >= 4 && IsYearMonth(p[3]))
            {
                parts = new StagePathParts
                {
                    System = p[0],
                    DiskClient = p[1],
                    Enable = p[2].ToUpperInvariant(),
                    YearMonth = p[3],
                    Deeper = p.Skip(4).Select(s => s.ToUpperInvariant()).ToArray(),
                    EnableLess = false
                };
            }
            else
            {
                return null;
            }

            parts.System = parts.System.ToUpperInvariant();
            parts.YearMonth = parts.YearMonth.ToUpperInvariant();

            // The same "SYSTEM_CLIENT" value this service has always staged under, and that
            // FILE_BATCH_HEADER.CLIENT_ID and onboarding's DISPLAY_NAME are both built from.
            parts.DisplayName =
                (parts.System + "_" + RemoveSpecialCharacters(parts.DiskClient)).ToUpperInvariant();

            return parts;
        }

        /// <summary>
        /// "{FEED}_{cleaned file name}_{business date yyyyMMdd}{extension}" - the user's format.
        /// The feed is the prefix the AI app reads; a client name, CLIENT_ID, enable or feed the
        /// file name ALREADY starts with is removed first so it is not doubled
        /// ("CHSHBRI_CHSHBRI_..." - the previous code did not strip the enable at all).
        /// </summary>
        private string BuildMappedStageFileName(
            StageUploadJob job,
            StagePathParts parts,
            StageFolderMapping.Target target)
        {
            string originalName =
                RemoveSpecialCharacters(
                    Path.GetFileNameWithoutExtension(job.CurrentFileName));

            string extension =
                Path.GetExtension(job.CurrentFileName);

            List<string> leading = new List<string>();

            // Client name without its "SYSTEM_" prefix - what the previous code stripped.
            string display = parts.DisplayName;
            int underscore = display.IndexOf('_');

            leading.Add(underscore >= 0 ? display.Substring(underscore + 1) : display);
            leading.Add(target.ClientId);

            string systemPrefix = parts.System + "_";

            if (target.ClientId.StartsWith(systemPrefix, StringComparison.OrdinalIgnoreCase))
                leading.Add(target.ClientId.Substring(systemPrefix.Length));

            leading.Add(target.Feed);

            if (!string.IsNullOrEmpty(parts.Enable))
                leading.Add(parts.Enable);

            string cleaned = originalName;

            for (int pass = 0; pass < 5; pass++)
            {
                string before = cleaned;

                foreach (string token in leading)
                {
                    cleaned = RemoveClientPrefix(cleaned, token);
                }

                if (cleaned == before)
                    break;
            }

            DateTime businessDate =
                job.BusinessDateOverride ?? ExtractBestDate(
                    job.CurrentFileName,
                    File.GetLastWriteTime(LongPath.ToLongPathSafe(job.CurrentPath)));

            List<string> nameParts = new List<string> { SafeSegment(target.Feed) };

            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                nameParts.Add(cleaned);
            }

            nameParts.Add(businessDate.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));

            return string.Join("_", nameParts) + extension;
        }

        /// <summary>A CFG value used as one stage path segment - trimmed, with no path separators in it.</summary>
        private static string SafeSegment(string value)
        {
            return (value ?? "").Trim().Replace('/', '_').Replace('\\', '_');
        }

        private static bool IsYearMonth(string name)
        {
            return !string.IsNullOrEmpty(name) &&
                   Regex.IsMatch(name, "^[0-9]{4}_[0-9]{2}$");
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
            StageUploadJob job,
            StageTarget target)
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
                target.FullPath +
                "  (" + target.Origin + ")");

            if (target.Copies != null)
            {
                foreach (StageTarget copy in target.Copies)
                {
                    _logger.Log(
                        "STAGE COPY     : " +
                        copy.FullPath +
                        "  (" + copy.Origin + ")");
                }
            }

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
        "STAGED - awaiting the downstream MDM load before archiving");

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
                LongPath.ToLongPathSafe(job.CurrentPath)))
            {
                throw new FileNotFoundException(
                    "Upload file not found.",
                    job.CurrentPath);
            }

            if (new FileInfo(LongPath.ToLongPathSafe(job.CurrentPath)).Length == 0)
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

