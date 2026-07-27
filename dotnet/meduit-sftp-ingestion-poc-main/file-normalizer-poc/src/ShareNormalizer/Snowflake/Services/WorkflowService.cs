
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

        private readonly ApplicationLifetime _lifetime;

        private readonly WorkflowMetrics _metrics;

        private readonly WorkflowRuntimeStatistics
    _statistics;

        private readonly HealthCheckRunner _healthCheckRunner;

        public WorkflowService(
            Config config,
            Logger logger)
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

            _logger.Log("Creating InventoryService...");

            _inventoryService =
    new InventoryService(
        config,
        logger,
        _statistics);

            _logger.Log("InventoryService created.");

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

            System.Console.CancelKeyPress +=
    OnCancelKeyPress;

            _logger.Log("StageUploadService created.");
        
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

            RunService(
    "Inventory",
    RunInventory);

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

private void RunRename()
{
    _renameService.Execute();
}

private void RunStageUpload()
{
    _stageUploadService.Execute();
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