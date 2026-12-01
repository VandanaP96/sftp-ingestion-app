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

        private readonly InventoryFolderCheckpoint _folderCheckpoint;

        private readonly InventoryFileHashCache _hashCache;

        public InventoryService(
    Config config,
    Logger logger,
    WorkflowRuntimeStatistics statistics,
    FileListCatalog catalog)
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

            string checkpointPath =
                string.IsNullOrWhiteSpace(config.InventoryCheckpointPath)
                    ? Path.Combine(config.OutputRoot, "inventory-checkpoint.txt")
                    : config.InventoryCheckpointPath;

            _folderCheckpoint =
                new InventoryFolderCheckpoint(
                    checkpointPath,
                    config.InventoryCheckpointEnabled,
                    InventoryFolderCheckpoint.ComputeFingerprint(config));

            _discoveryHelper =
    new FileDiscoveryHelper(
        config,
        logger,
        _folderCheckpoint);

            // The catalog is handed in (2026-09-02, notes/Quarantine_Issues.md) so FileValidator can
            // apply the SAME workbook-beats-dataExtensions override Scanner already applies - see
            // FileValidator's remarks for the reported TRINITY MFT case the disagreement caused.
            _validator =
                new FileValidator(config, catalog);

            string hashCachePath =
                string.IsNullOrWhiteSpace(config.InventoryFileHashCachePath)
                    ? Path.Combine(config.OutputRoot, "inventory-file-hash-cache.txt")
                    : config.InventoryFileHashCachePath;

            _hashCache =
                new InventoryFileHashCache(
                    hashCachePath,
                    config.InventoryFileHashCacheEnabled);

            if (_hashCache.KnownFileCount > 0)
            {
                _logger.Log(
                    string.Format(
                        "INVENTORY FILE HASH CACHE loaded : {0:N0} file(s) already known (path='{1}').",
                        _hashCache.KnownFileCount,
                        hashCachePath));
            }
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

            ReconcileCheckpointAgainstSnowflake();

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
        _statistics,
        _folderCheckpoint,
        _hashCache);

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

                    FlushActivitiesIfThresholdReached();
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

        /// <summary>
        /// Reconciles the local, permanent InventoryFolderCheckpoint against Snowflake's ACTUAL
        /// current HEADER/FOLDER state before Discovery runs (2026-08-21, see
        /// notes/Detail_Table_Missing_Entry.md) - see InventoryFolderCheckpoint.ReconcileAgainstSnowflake
        /// for why this is necessary: a client or folder record deleted from Snowflake after being
        /// checkpointed "done" would otherwise stay permanently invisible to every future run, since
        /// nothing else (disk state, the checkpoint's own fingerprint) would ever notice. Uses its own
        /// short-lived executor (this runs once, before any per-client executor exists) and is
        /// best-effort: if Snowflake is unreachable or this reconciliation query itself fails, the
        /// existing checkpoint is trusted as before rather than blocking the whole Inventory pass -
        /// this is defense-in-depth layered on top of the checkpoint's normal fingerprint mechanism,
        /// not a replacement for it.
        /// </summary>
        private void ReconcileCheckpointAgainstSnowflake()
        {
            if (!_config.InventoryCheckpointEnabled)
            {
                return;
            }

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

                    HashSet<string> liveClients =
                        repository.Header.GetAllClients();

                    HashSet<string> liveFolders =
                        repository.Folder.GetAllYearMonthFolderPaths();

                    // A folder whose FILE_BATCH_DETAIL rows were deleted while its files stayed on
                    // disk is reprocessed too (2026-11-12). Best effort: without the counts the
                    // header/folder check still runs.
                    Dictionary<string, int> detailRows = null;

                    try
                    {
                        detailRows =
                            repository.Folder.GetYearMonthDetailCounts();
                    }
                    catch (Exception countEx)
                    {
                        _logger.Log(
                            "WARNING : could not count FILE_BATCH_DETAIL rows per folder - "
                            + "deleted rows are not checked this pass. " + countEx.Message);
                    }

                    _folderCheckpoint.ReconcileAgainstSnowflake(
                        liveClients,
                        liveFolders,
                        detailRows,
                        _config.NormalizedRoot,
                        _logger);
                }
            }
            catch (Exception ex)
            {
                _logger.Log(
                    "WARNING : could not reconcile inventory checkpoint against Snowflake - "
                    + "continuing with the existing checkpoint as-is. " + ex);
            }
        }


        private void FlushActivities()
        {
            _activityFlushService.Flush();
        }

        /// <summary>
        /// Called after EVERY client finishes (from potentially many concurrent
        /// Parallel.ForEach worker threads - see Execute() above), so the in-memory
        /// <see cref="ActivityBuffer"/> never grows past roughly
        /// <see cref="Config.ActivityFlushThreshold"/> entries for the whole Inventory pass, however
        /// many clients/files it covers - see notes/Date_Pattern_Fail_Issue_Auto_Close.md for why
        /// letting it grow completely unbounded for hours is a real problem, not just a memory nicety.
        /// The cheap unlocked check keeps this a no-op on the common case (buffer below threshold);
        /// the lock + re-check inside only engages right at the threshold, so at most one of several
        /// threads that cross it around the same time actually performs the flush.
        /// </summary>
        private void FlushActivitiesIfThresholdReached()
        {
            if (_config.ActivityFlushThreshold <= 0)
                return;

            if (_activityBuffer.Count < _config.ActivityFlushThreshold)
                return;

            lock (_activityLock)
            {
                if (_activityBuffer.Count >= _config.ActivityFlushThreshold)
                {
                    FlushActivities();
                }
            }
        }



    }
	
}