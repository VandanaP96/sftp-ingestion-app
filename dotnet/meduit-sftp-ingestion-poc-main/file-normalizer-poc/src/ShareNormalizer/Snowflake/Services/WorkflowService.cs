
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Services.RuleEngine;
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Executes the complete Snowflake ingestion workflow.
    ///
    /// Execution Order
    /// ---------------------------------------------------------
    /// 1. Inventory Service
    /// 2. Rename Service
    /// 3. Stage Upload Service
    ///
    /// Each service executes independently.
    /// Failure of one service should not prevent the remaining
    /// services from executing.
    /// </summary>
    internal sealed class WorkflowService
    {
        private readonly Config _config;

private readonly Logger _logger;

private readonly InventoryService _inventoryService;

        private readonly EnableRuleCache _ruleCache;

        private readonly RenameService _renameService;

private readonly StageUploadService _stageUploadService;

        private readonly ArchiveCleanupService _archiveCleanupService;

        private readonly RejectedFileArchiveService _rejectedFileArchiveService;

        private readonly EmptyFileCleanupService _emptyFileCleanupService;

        private readonly ArchiveCompletedService _archiveCompletedService;

        private readonly PipelineResultAuditService _pipelineResultAuditService;

        private readonly RevokedFileRestoreService _revokedFileRestoreService;

        private readonly ApplicationLifetime _lifetime;

        private readonly WorkflowMetrics _metrics;

        private readonly WorkflowRuntimeStatistics
    _statistics;

        private readonly HealthCheckRunner _healthCheckRunner;

        /// <param name="catalog">
        /// FILE_LIST.xlsx, forwarded to InventoryService -&gt; FileValidator so validation applies the
        /// same workbook-beats-dataExtensions override Scanner does (2026-09-02). May be null (the
        /// workbook failed to load, or runProcess skips the Inventory half entirely), in which case
        /// FileValidator falls back to the plain dataExtensions check - identical to Scanner's own
        /// null-catalog behavior.
        /// </param>
        public WorkflowService(
            Config config,
            Logger logger,
            FileListCatalog catalog)
        {
            if (config == null)
                throw new ArgumentNullException("config");

            if (logger == null)
                throw new ArgumentNullException("logger");

            _config = config;
            _logger = logger;

            _lifetime =
    new ApplicationLifetime();

            _metrics =
    new WorkflowMetrics();

            _statistics =
    new WorkflowRuntimeStatistics();

            _healthCheckRunner =
    new HealthCheckRunner(
        logger);

            _healthCheckRunner.Add(
    new ConfigHealthCheck(
        "Snowflake Account",
        _config.SnowflakeAccount));

            _healthCheckRunner.Add(
                new ConfigHealthCheck(
                    "Snowflake User",
                    _config.SnowflakeUser));

            // 2026-10-08 (see repo notes/Snowflake_Credit_RCA_DEX_REVIEW.md): a blank
            // snowflakeWarehouse does not fail - the connector silently falls back to the user's
            // DEFAULT_WAREHOUSE - and which warehouse this loop polls on is the single biggest
            // driver of its credit cost. Fail fast instead of guessing.
            _healthCheckRunner.Add(
                new ConfigHealthCheck(
                    "Snowflake Warehouse",
                    _config.SnowflakeWarehouse));

            _healthCheckRunner.Add(
                new ConfigHealthCheck(
                    "Snowflake Database",
                    _config.SnowflakeDatabase));

            _healthCheckRunner.Add(
                new ConfigHealthCheck(
                    "Snowflake Schema",
                    _config.SnowflakeSchema));

            _healthCheckRunner.Add(
                new ConfigHealthCheck(
                    "Snowflake Stage",
                    _config.SnowflakeStage));

            _healthCheckRunner.Add(
                new ConfigHealthCheck(
                    "Snow Connection",
                    _config.SnowConnection));

            _healthCheckRunner.Add(
                new ConfigHealthCheck(
                    "Snow CLI Path",
                    _config.SnowCliPath));



            _healthCheckRunner.Add(
    new IntegerHealthCheck(
        "Inventory Threads",
        _config.InventoryThreads,
        1));

            _healthCheckRunner.Add(
                new IntegerHealthCheck(
                    "Rename Threads",
                    _config.RenameThreads,
                    1));

            _healthCheckRunner.Add(
                new IntegerHealthCheck(
                    "Stage Upload Threads",
                    _config.StageUploadThreads,
                    1));

            _healthCheckRunner.Add(
                new IntegerHealthCheck(
                    "SnowCLI Threads",
                    _config.SnowCliThreads,
                    1));

            _healthCheckRunner.Add(
                new IntegerHealthCheck(
                    "Retry Attempts",
                    _config.RetryMaxAttempts,
                    1));

            _healthCheckRunner.Add(
                new IntegerHealthCheck(
                    "Retry Delay",
                    _config.RetryDelayMilliseconds,
                    0));

            // Each sub-service is only constructed when Execute() will actually call it, gated by the
            // SAME two RunProcess checks Execute() itself uses below (2026-08-22, see
            // notes/Config_Driven_Process.txt) - previously ALL FOUR were constructed unconditionally
            // regardless of runProcess, and InventoryService's OWN constructor eagerly reads
            // inventory-checkpoint.txt (via InventoryFolderCheckpoint) at construction time, before
            // Execute() is ever called - so a runProcess=RenameAndStageUpload process (which never
            // calls RunInventory) was still trying to read that file, and could throw
            // "being used by another process" if a concurrently-running runProcess=Inventory process
            // (sharing the same outputRoot, exactly the two-process split this feature exists to
            // support) happened to have it open for writing at that exact moment - confirmed as the
            // actual mechanism behind the analogous, ALREADY-reported Scanner/scan-folder-cache.txt
            // crash (see Program.Main below) - same root shape, different file. Leaving the unused
            // service(s) as null is safe: Execute()'s own RunProcess checks already guarantee
            // RunInventory/RunRename/RunStageUpload/RunArchiveCleanup are never invoked when the
            // corresponding service wasn't constructed.
            if (config.RunProcessIncludesScanAndInventory())
            {
                _logger.Log("Creating InventoryService...");

                _inventoryService =
        new InventoryService(
            config,
            logger,
            _statistics,
            catalog);

                _logger.Log("InventoryService created.");
            }
            else
            {
                _logger.Log(
                    "InventoryService not constructed (runProcess=" + config.RunProcess
                    + ") - inventory-checkpoint.txt is never touched by this process.");
            }

            if (config.RunProcessIncludesRenameAndStageUpload())
            {
                _logger.Log("Creating RevokedFileRestoreService...");

                _revokedFileRestoreService =
                    new RevokedFileRestoreService(
                        config,
                        logger);

                _logger.Log("RevokedFileRestoreService created.");

                _logger.Log("Creating RenameService...");

                _renameService =
                    new RenameService(
                        config,
                        logger,
                        _statistics);

                EnableRuleLoader loader =
                    new EnableRuleLoader(config);

                _ruleCache =
                    loader.Load();

                _logger.Log("RenameService created.");

                _logger.Log("Creating StageUploadService...");

                _stageUploadService =
                    new StageUploadService(
                        config,
                        logger,
                        _statistics);

                _logger.Log("StageUploadService created.");

                _logger.Log("Creating ArchiveCompletedService...");

                _archiveCompletedService =
                    new ArchiveCompletedService(
                        config,
                        logger);

                _logger.Log("ArchiveCompletedService created.");

                _pipelineResultAuditService =
                    new PipelineResultAuditService(
                        config,
                        logger);

                _logger.Log("Creating RejectedFileArchiveService...");

                _rejectedFileArchiveService =
                    new RejectedFileArchiveService(
                        config,
                        logger);

                _logger.Log("RejectedFileArchiveService created.");

                _logger.Log("Creating ArchiveCleanupService...");

                _archiveCleanupService =
                    new ArchiveCleanupService(
                        config,
                        logger,
                        _statistics);

                _logger.Log("ArchiveCleanupService created.");
            }
            else
            {
                _logger.Log(
                    "RevokedFileRestoreService / RenameService / StageUploadService / "
                    + "RejectedFileArchiveService / ArchiveCleanupService not constructed "
                    + "(runProcess=" + config.RunProcess + ").");
            }

            // Either phase (2026-11-05): an Inventory-only server must retire the empty files it
            // registered, and a Rename/StageUpload server must never upload one.
            if (config.SkipEmptyFiles &&
                (config.RunProcessIncludesScanAndInventory() || config.RunProcessIncludesRenameAndStageUpload()))
            {
                _logger.Log("Creating EmptyFileCleanupService...");

                _emptyFileCleanupService =
                    new EmptyFileCleanupService(
                        config,
                        logger);

                _logger.Log("EmptyFileCleanupService created.");
            }

            System.Console.CancelKeyPress +=
    OnCancelKeyPress;

        }

        private void OnCancelKeyPress(
    object sender,
    ConsoleCancelEventArgs e)
        {
            e.Cancel = true;

            _logger.Log("");

            _logger.Log(
                "Shutdown requested.");

            _logger.Log(
                "Waiting for running operations to complete...");

            _lifetime.RequestShutdown();
        }

        /// <summary>
        /// Executes the complete workflow.
        /// </summary>
        public void Execute()
{
            Stopwatch watch =
            Stopwatch.StartNew();

            LogWorkflowStart();

            _logger.Log("");
            _logger.Log("Running startup health checks...");

            _healthCheckRunner.Execute();

            _logger.Log("Health checks completed successfully.");

            // RunProcess-gated (2026-08-22, see notes/Config_Driven_Process.txt) - "Inventory" mode
            // runs only this; "RenameAndStageUpload" mode skips it entirely (relying on whatever is
            // already registered in Snowflake from a prior Inventory pass); "ALL" runs everything,
            // unchanged from before this feature existed. ArchiveCleanup travels with Rename/
            // StageUpload below, not with Inventory - it only acts on rows StageUploadService already
            // marked ARCHIVED, independent of a fresh Inventory pass.
            if (_config.RunProcessIncludesScanAndInventory())
            {
                RunService(
        "Inventory",
        RunInventory);
            }
            else
            {
                _logger.Log(
                    "Inventory skipped (runProcess=" + _config.RunProcess + ").");
            }

            if (_lifetime.IsShutdownRequested)
            {
                return;
            }

            // After Inventory, before anything is renamed or uploaded (2026-11-05): registered empty
            // files are retired (copies deleted; since 2026-11-19 their DETAIL and activity rows are
            // deleted too) so no later stage sees one.
            if (_emptyFileCleanupService != null)
            {
                RunService(
                    "Empty File Cleanup",
                    RunEmptyFileCleanup);

                if (_lifetime.IsShutdownRequested)
                {
                    return;
                }
            }

            if (_config.RunProcessIncludesRenameAndStageUpload())
            {
                // FIRST in the phase (2026-09-16, notes/Revoke.md). A revoked file needs a human to
                // re-approve it before any later stage can touch it, so the sooner it is back in the
                // tree and back in Pending Review the better; and going first means the restore is
                // done even if a later stage in this same pass fails.
                RunService(
                    "Revoke Restore",
                    RunRevokedFileRestore);

                if (_lifetime.IsShutdownRequested)
                {
                    return;
                }

                RunService(
                    "Rename",
                    RunRename);

                if (_lifetime.IsShutdownRequested)
                {
                    return;
                }

                RunService(
                    "Stage Upload",
                    RunStageUpload);

                if (_lifetime.IsShutdownRequested)
                {
                    return;
                }

                // Runs AFTER Stage Upload so a file the downstream load completed between the two
                // is archived in the same pass, and BEFORE Archive Cleanup so anything archived here
                // is immediately eligible for the retention sweep - the same ordering the old
                // archive-inside-StageUpload behaviour effectively had (2026-09-01).
                RunService(
                    "Archive Completed",
                    RunArchiveCompleted);

                if (_lifetime.IsShutdownRequested)
                {
                    return;
                }

                // 2026-12-28: copy each failed/quarantined run's end into its file's own log while the run still exists,
                // so a later purge/reset (which deletes the run and its audit rows) cannot leave a FAILED file unexplained.
                RunService(
                    "Pipeline Result Audit",
                    RunPipelineResultAudit);

                if (_lifetime.IsShutdownRequested)
                {
                    return;
                }

                RunService(
                    "Reject Archive",
                    RunRejectedFileArchive);

                if (_lifetime.IsShutdownRequested)
                {
                    return;
                }

                RunService(
                    "Archive Cleanup",
                    RunArchiveCleanup);
            }
            else
            {
                _logger.Log(
                    "Revoke Restore / Rename / Stage Upload / Reject Archive / Archive Cleanup skipped (runProcess=" + _config.RunProcess + ").");
            }

            watch.Stop();

            LogMetrics();

            LogRuntimeStatistics();

            LogWorkflowCompleted(
                watch.Elapsed);
        }


        private ProgressCounter GetProgress(
    string service)
        {
            return _metrics.GetProgress(
                service);
        }

        private void RunService(
    string serviceName,
    Action action)
{
    Stopwatch watch =
        Stopwatch.StartNew();

            if (_lifetime.IsShutdownRequested)
            {
                _logger.Log(
                    serviceName +
                    " skipped because shutdown was requested.");

                return;
            }

            try
    {
        _logger.Log("");
        _logger.Log("------------------------------------------");
        _logger.Log(serviceName + " Started");
        _logger.Log("------------------------------------------");

        action();

                watch.Stop();

                _metrics.Add(
                    serviceName,
                    watch.Elapsed);

                _logger.Log(
                    serviceName +
                    " Completed (" +
                    watch.Elapsed +
                    ")");
            }
    catch (Exception ex)
    {
        watch.Stop();

        _logger.Log(
            serviceName +
            " FAILED");

        _logger.Log(
            ex.ToString());
    }
}


private void RunInventory()
{
    _inventoryService.Execute();
}

private void RunRevokedFileRestore()
{
    _revokedFileRestoreService.Execute();
}

private void RunRename()
{
    _renameService.Execute();
}

private void RunStageUpload()
{
    _stageUploadService.Execute();
}

private void RunArchiveCompleted()
{
    _archiveCompletedService.Execute();
}

private void RunPipelineResultAudit()
{
    _pipelineResultAuditService.Execute();
}

private void RunRejectedFileArchive()
{
    _rejectedFileArchiveService.Execute();
}

private void RunArchiveCleanup()
{
    _archiveCleanupService.Execute();
}

private void RunEmptyFileCleanup()
{
    _emptyFileCleanupService.Execute();
}

        private void LogMetrics()
        {
            _logger.Log("");
            _logger.Log("============= Workflow Metrics =============");

            foreach (var metric in _metrics.Durations)
            {
                _logger.Log(
                    metric.Key.PadRight(20) +
                    metric.Value);
            }

            _logger.Log("============================================");
        }

        private void LogRuntimeStatistics()
        {
            _logger.Log("");

            _logger.Log("============= Runtime Statistics =============");

            _logger.Log("");

            _logger.Log("Inventory");

            _logger.Log(
                "Total Files      : " +
                _statistics.Inventory.TotalFiles);

            _logger.Log(
                "Registered       : " +
                _statistics.Inventory.RegisteredFiles);

            _logger.Log(
                "Quarantined      : " +
                _statistics.Inventory.QuarantinedFiles);

            _logger.Log(
                "Failed           : " +
                _statistics.Inventory.FailedFiles);

            _logger.Log("");

            _logger.Log("Rename");

            _logger.Log(
                "Success          : " +
                _statistics.Rename.Success);

            _logger.Log(
                "Failed           : " +
                _statistics.Rename.Failed);

            _logger.Log("");

            _logger.Log("Stage Upload");

            _logger.Log(
                "Uploaded         : " +
                _statistics.Upload.Uploaded);

            _logger.Log(
                "Skipped          : " +
                _statistics.Upload.Skipped);

            _logger.Log(
                "Failed           : " +
                _statistics.Upload.Failed);

            _logger.Log("");

            _logger.Log("Archive Cleanup");

            _logger.Log(
                "Files Deleted    : " +
                _statistics.ArchiveCleanup.FilesDeleted);

            _logger.Log(
                "Folders Deleted  : " +
                _statistics.ArchiveCleanup.FoldersDeleted);

            _logger.Log(
                "Failed           : " +
                _statistics.ArchiveCleanup.Failed);

            _logger.Log("");

            _logger.Log("==============================================");
        }



        /// <summary>
        /// Logs workflow start.
        /// </summary>
        private void LogWorkflowStart()
        {
            _logger.Log("");
_logger.Log("==================================================");
_logger.Log("MEDUIT INGESTION WORKFLOW STARTED");
_logger.Log("==================================================");
_logger.Log("Started : " + DateTime.Now);
// Which warehouse each half bills to: SQL via the connector uses snowflakeWarehouse; snow.exe
// (stage copy/list/remove) uses the warehouse in the snowConnection profile of config.toml.
_logger.Log("Warehouse (SQL) : " + _config.SnowflakeWarehouse);
_logger.Log("Snow CLI connection : " + _config.SnowConnection + " (warehouse from that config.toml profile)");
_logger.Log("");
        }

        /// <summary>
        /// Logs workflow completion.
        /// </summary>
        private void LogWorkflowCompleted(
            TimeSpan elapsed)
        {
            _logger.Log("");

_logger.Log("==================================================");
_logger.Log("MEDUIT INGESTION WORKFLOW COMPLETED");
_logger.Log("==================================================");

_logger.Log("Duration : " + elapsed);

_logger.Log("Completed : " + DateTime.Now);

_logger.Log("==================================================");
        }

        
    }
}