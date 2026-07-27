
using System;
using System.IO;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    internal sealed class ClientInventoryProcessor
    {
        private readonly Config _config;

        private readonly Logger _logger;

        //private readonly SnowflakeContext _context;

        //private readonly FileInventoryProcessor _fileProcessor;

        //private readonly SnowflakeExecutorFactory _factory;

        private readonly FileValidator _validator;
        private readonly ActivityLogger _activityLogger;

        private readonly object _activityLock =
    new object();

        private readonly InventoryExecutionContext _executionContext;

        private readonly InventoryExecutionEngine _executionEngine;

        private readonly FileInventoryProcessor _fileProcessor;

        private readonly FolderInventoryProcessor _folderProcessor;

        private readonly ConcurrentDictionary<string, bool>
            _duplicateCache =
                new ConcurrentDictionary<string, bool>();

        private readonly ActivityBuffer _activityBuffer;

        private readonly WorkflowRuntimeStatistics
    _statistics;




        public ClientInventoryProcessor(
    Config config,
    Logger logger,
    FileValidator validator,
    ActivityBuffer activityBuffer,
    WorkflowRuntimeStatistics statistics)
        {
            _config = config;

            _logger = logger;

            //_context = context;

            //_factory = factory;

            _validator = validator;

            _activityBuffer =
    activityBuffer;

            _statistics = statistics;

            _activityLogger =
                new ActivityLogger(
                    activityBuffer);

            _executionContext =
    new InventoryExecutionContext(
        _config,
        _logger,
        _validator,
        _activityLogger,
        _activityLock,
        _duplicateCache);

            _executionEngine =
    new InventoryExecutionEngine(
        _config);

            _fileProcessor =
                new FileInventoryProcessor(
                    _executionContext);

            _folderProcessor =
                new FolderInventoryProcessor(
                    _executionContext);

        }


        public void Execute(
    ISnowflakeRepository repository,
    ClientInventoryContext client)
        {
            _folderProcessor.RegisterHeader(
    repository,
    client);

            _executionEngine.ExecuteEnables(
    client.Enables,
    enable =>
    {
        ProcessEnable(
            repository,
            client,
            enable);
    });
        }

        private void ProcessEnable(
    ISnowflakeRepository repository,
    ClientInventoryContext client,
    EnableInventoryContext enable)
        {
            _folderProcessor.RegisterEnableFolder(
    repository,
    client,
    enable);

            _executionEngine.ExecuteYearMonths(
    enable.YearMonths,
    yearMonth =>
    {
        yearMonth.EnableFolderId =
            enable.EnableFolderId;

        ProcessYearMonth(
            repository,
            yearMonth);
    });

        }


        private void ProcessYearMonth(
      ISnowflakeRepository repository,
      YearMonthInventoryContext yearMonth)
        {
            _folderProcessor.RegisterYearMonthFolder(
    repository,
    yearMonth);

            _fileProcessor.RegisterFiles(
    repository,
    yearMonth);

            UpdateStatistics(
                yearMonth);

            LogFolderSummary(
                yearMonth);
        }


        private void UpdateStatistics(
    YearMonthInventoryContext context)
        {
            _statistics.Inventory.AddTotal(
                context.TotalFiles);

            _statistics.Inventory.AddRegistered(
                context.SuccessfulFiles);

            _statistics.Inventory.AddFailed(
                context.FailedFiles);

            _statistics.Inventory.AddQuarantined(
                context.QuarantinedFiles);
        }


        private void LogFolderSummary(
   YearMonthInventoryContext context)
        {
            _logger.Log("");

            _logger.Log("==========================================");

            _logger.Log("Inventory Summary");

            _logger.Log("==========================================");

            _logger.Log(
                "Client              : " +
                context.ClientName);

            _logger.Log(
                "Folder              : " +
                context.FolderName);

            _logger.Log(
                "Total Files         : " +
                context.TotalFiles);

            _logger.Log(
                "Registered          : " +
                context.SuccessfulFiles);

            _logger.Log(
                "Auto Rejected       : " +
                context.AutoRejectedFiles);

            _logger.Log(
                "Quarantined         : " +
                context.QuarantinedFiles);

            _logger.Log(
                "Failed              : " +
                context.FailedFiles);

            _logger.Log(
            "Duplicate Files     : "
            + (_duplicateCache.Count));

            _logger.Log(
    "Activity Buffered   : "
    + _activityLogger.Count);



            _logger.Log("==========================================");
        }



    }
}