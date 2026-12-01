
using System;
using System.IO;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Meduit.ShareNormalizer;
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

        private readonly InventoryFolderCheckpoint _folderCheckpoint;

        private readonly InventoryFileHashCache _hashCache;


        public ClientInventoryProcessor(
    Config config,
    Logger logger,
    FileValidator validator,
    ActivityBuffer activityBuffer,
    WorkflowRuntimeStatistics statistics,
    InventoryFolderCheckpoint folderCheckpoint,
    InventoryFileHashCache hashCache)
        {
            _folderCheckpoint = folderCheckpoint;
            _hashCache = hashCache;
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
        _duplicateCache,
        _hashCache);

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

            MarkFolderDoneIfClean(
                yearMonth);
        }

        /// <summary>
        /// Once this folder finished with zero failures, remember how many files THIS PASS actually
        /// accounted for, so the next Inventory pass can skip re-hashing it entirely - see
        /// InventoryFolderCheckpoint.
        ///
        /// <b>No longer a fresh Directory.GetFiles() re-read (2026-08-23, see
        /// notes/Missing_Run8.md) - this was a real, structural race that caused silent, permanent
        /// data loss, root-caused against a real production run</b>: Scanner scans multiple source
        /// roots CONCURRENTLY, and the interleaved-per-source-completion design (see Program.cs)
        /// triggers a WHOLE-TREE Inventory Discover() pass the moment ANY ONE source finishes -
        /// including client folders under a DIFFERENT source that is still actively being scanned at
        /// that exact moment. RegisterFiles processes the discovery-time snapshot (yearMonth.Files,
        /// yearMonth.TotalFiles) correctly - but the OLD code then re-read the folder's file count
        /// FRESH, AFTER processing, to decide what to checkpoint. If Scanner kept adding files to that
        /// SAME folder while Inventory was mid-pass (or in the gap between RegisterFiles finishing and
        /// this fresh read running), the fresh count could be LARGER than what was actually
        /// discovered/validated/inserted - and the folder would be checkpointed "done" at that
        /// INFLATED count. Since the checkpoint then matches the (unchanged-from-here-on) disk state
        /// forever, IsFolderUnchanged trusts it permanently, and the extra files - genuinely present
        /// on disk, never discovered, never validated, never inserted - are never revisited again, with
        /// zero error or warning anywhere. Confirmed directly against a real case: client 002598_FEMA's
        /// 2026_03 folder was discovered ONCE with FILES=1083 (the only such log line in the entire
        /// run), yet its checkpoint entry recorded 5174 - a number that never appears anywhere in the
        /// log as an actual discovery/registration count - and exactly ~5163 files under that one
        /// folder showed up as missing from FILE_BATCH_DETAIL despite being genuinely present on disk.
        ///
        /// The fix: compute the checkpointed count purely from this pass's OWN in-memory counters,
        /// which cannot be polluted by a concurrent process - TotalFiles (the discovery-time snapshot
        /// count, captured before any race window) minus QuarantinedFiles (files this SAME pass
        /// explicitly moved OUT of the folder into Quarantine - the original reason a fresh read was
        /// used at all, per the entry this replaces: "a file just quarantined during this same pass
        /// has already physically left the folder"). This handles that original shrinkage case exactly
        /// as before, while no longer trusting a disk state that a concurrent Scanner thread can
        /// silently inflate. A folder that legitimately grows after this checkpoint is written will
        /// now correctly show a fresh-count/checkpoint MISMATCH on the next pass (since the checkpoint
        /// reflects only what was actually processed), forcing exactly the rediscovery that should
        /// happen - instead of the old behavior, which married the checkpoint to the SAME inflated
        /// count the race produced, permanently masking the gap.
        /// </summary>
        private void MarkFolderDoneIfClean(
            YearMonthInventoryContext yearMonth)
        {
            if (yearMonth.FailedFiles != 0)
            {
                return;
            }

            // A folder is NOT "clean" just because nothing threw - a file silently skipped via the
            // hash-based Snowflake duplicate check (AlreadyExists) that would FAIL validation today
            // means a stale/incorrect FILE_BATCH_DETAIL row is masking a file that should be
            // quarantined. Checkpointing this folder as "done" would hide that forever behind
            // InventoryFolderCheckpoint - exactly what happened with DSG47587.dat/RIVERSIDE SBO NB RPT
            // (see notes/Date_Check_Failure_Reopen_Again.md): the folder was checkpointed "done" while
            // the bad file was still physically present, and deleting organized/quarantine plus
            // truncating Snowflake afterward could never undo that, since this LOCAL checkpoint file
            // is neither of those things. Leaving the folder un-checkpointed means it keeps getting
            // rediscovered and re-flagged every pass instead.
            if (yearMonth.SuspectDuplicateFiles != 0)
            {
                return;
            }

            int expectedRemainingCount =
                yearMonth.TotalFiles - yearMonth.QuarantinedFiles;

            _folderCheckpoint.MarkFolderDone(
                yearMonth.FolderPath,
                expectedRemainingCount);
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