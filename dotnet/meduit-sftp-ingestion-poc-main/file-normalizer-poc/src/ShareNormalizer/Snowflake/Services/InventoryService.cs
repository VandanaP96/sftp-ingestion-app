using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Threading;

using Meduit.ShareNormalizer.Snowflake.Constants;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Executes the Inventory workflow after normalization.
    ///
    /// Responsibilities
    /// ----------------
    /// 1. Discover normalized folders.
    /// 2. Register Header.
    /// 3. Register Folder.
    /// 4. Validate every file.
    /// 5. Auto reject invalid files.
    /// 6. Move invalid files to Quarantine.
    /// 7. Register every file in Snowflake.
    /// </summary>
    internal sealed class InventoryService
    {

        private readonly object _activityLock = new object();

        private readonly ActivityBuffer _activityBuffer =
    new ActivityBuffer();

        private readonly ActivityFlushService _activityFlushService;


        private readonly ConcurrentDictionary<string, bool>
    _duplicateCache =
        new ConcurrentDictionary<string, bool>();

        private readonly Config _config;

        private readonly Logger _logger;

        private readonly WorkflowRuntimeStatistics
    _statistics;

        private readonly SnowflakeContext _context;

        //private readonly SnowCliExecutor _executor;

        //private readonly ISnowflakeExecutor _executor;

        //private readonly SnowflakeRepositoryContext _repository;

        private readonly SnowflakeExecutorFactory _factory;

        private readonly FileDiscoveryHelper _discoveryHelper;
    
        private readonly FileValidator _validator;

        public InventoryService(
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

            _factory =
                new SnowflakeExecutorFactory(
                    _context,
                    runner,
                    logger);

            _activityFlushService =
    new ActivityFlushService(
        _activityBuffer,
        _factory,
        _context,
        _logger);

            _discoveryHelper =
    new FileDiscoveryHelper(
        config,
        logger);

            _validator =
                new FileValidator(config);
        }

        /// <summary>
        /// Entry point after normalization.
        /// </summary>
        public void Execute()
        {
            _logger.Log("");
            _logger.Log("=====================================================");
            _logger.Log("STARTING INVENTORY PROCESS");
            _logger.Log("=====================================================");

            List<DiscoveredFolder> folders =
                _discoveryHelper.Discover();

            InventoryGroupingHelper grouping =
                new InventoryGroupingHelper();

            List<ClientInventoryContext> clients =
                grouping.Group(folders);

            _logger.Log(
                "Clients discovered : " +
                clients.Count);

            ClientInventoryProcessor processor =
    new ClientInventoryProcessor(
        _config,
        _logger,
        _validator,
        _activityBuffer,
        _statistics);

            Parallel.ForEach(
                clients,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism =
                        Math.Max(
                            2,
                            _config.InventoryFolderThreads)
                },
                client =>
                {
                    try
                    {
                        using (ISnowflakeExecutor executor =
    _factory.CreateSqlExecutor())
                        {
                            SnowflakeRepositoryContext repository =
                                new SnowflakeRepositoryContext(
                                    _context,
                                    executor,
                                    _logger);

                            processor.Execute(
                                repository,
                                client);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Log(ex.ToString());
                    }
                });

            FlushActivities();

            _logger.Log("");
            _logger.Log("=====================================================");
            _logger.Log("Inventory Completed");
            _logger.Log("=====================================================");
        }

        private SnowflakeRepositoryContext CreateRepository(
    out ISnowflakeExecutor executor)
        {
            executor =
                _factory.CreateSqlExecutor();

            return new SnowflakeRepositoryContext(
                _context,
                executor,
                _logger);
        }


        private void FlushActivities()
        {
            _activityFlushService.Flush();
        }



    }
	
}