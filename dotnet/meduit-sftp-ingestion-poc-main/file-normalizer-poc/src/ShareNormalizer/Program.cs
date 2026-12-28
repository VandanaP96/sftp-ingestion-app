// -----------------------------------------------------------------------------------------------
// Meduit MDM - share file normalizer (POC, Phase 1: input-file discovery + normalization).
//
// Crawls a Windows share (the customer's "processed" tree), copies the files it finds into one
// stable, normalized folder layout, and writes an inventory CSV the team uses to drive manual
// loading. Read-only against the source (copy, never move/delete).
//
// Scope (kept deliberately small - see README.md):
//   - Surface and organize the INPUT files. No enable mapping, no Snowflake load yet.
//   - In-flight working folders (e.g. "to process") are skipped (they hold files mid-flight).
//   - Input-vs-output is a HINT only ("Kind" column); the SME confirms later. Nothing is dropped:
//     every file is inventoried, and by default every file is copied.
//
// Zero downloadable dependencies: targets .NET Framework 4.x (in-box on Windows Server) and uses
// only the core BCL - no NuGet, no non-default assembly references - so the build is a single,
// self-contained .exe. Build it in Visual Studio (ShareNormalizer.sln) or with the in-box C#
// compiler via build.bat (no SDK, no NuGet, no internet).
// -----------------------------------------------------------------------------------------------



// -----------------------------------------------------------------------------------------------
// Meduit MDM - Share File Normalizer
//
// Execution Flow
// -------------------------------------------------------
// 1. Load Configuration
// 2. Validate Sources
// 3. Load FILE_LIST.xlsx
// 4. Execute Normalization (Scanner)
// 5. Execute Snowflake Workflow
//      a. Inventory Service
//      b. Rename Service
//      c. Stage Upload Service
//
// Loop Mode
// -------------------------------------------------------
// Scanner
//      ↓
// Workflow
//      ↓
// Sleep
//      ↓
// Repeat
// -----------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Meduit.ShareNormalizer.SharePoint;
using Meduit.ShareNormalizer.Snowflake.Services;

namespace Meduit.ShareNormalizer
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            // Kept outside the try so the catch below can still write a FATAL entry to normalize.log -
            // otherwise an unhandled exception only went to Console.Error, which is invisible on an
            // unattended server run (no one watching the console, output not redirected anywhere), and
            // the log file would just stop cold with no indication of why.
            Logger log = null;
            PatternRowLockRegistry lockRegistry = null;
            SingleInstanceGuard instanceGuard = null;

            // The pattern-change window, with made-up clients (2026-12-24) - needs no config, saves nothing.
            for (int a = 0; a < args.Length; a++)
            {
                if (string.Equals(args[a], "--pattern-change-demo", StringComparison.OrdinalIgnoreCase))
                    return PatternChangeDialog.Demo();

                if (string.Equals(args[a], "--pattern-change-preview", StringComparison.OrdinalIgnoreCase) && a + 1 < args.Length)
                    return PatternChangeDialog.Preview(args[a + 1]);
            }

            try
            {
                Config cfg =
                    ConfigLoader.Load(args);

                ValidateConfiguration(cfg);

                Directory.CreateDirectory(
                    cfg.OutputRoot);

                // The log can now live somewhere other than OutputRoot (2026-08-29,
                // notes/Dedup_Issue.md). It could not before, because OutputRoot is ALSO where
                // "organized" is created - so moving it to put logs in their own folder would have
                // moved the whole normalized tree in there too.
                string logFolder =
                    string.IsNullOrWhiteSpace(cfg.LogFolder)
                        ? cfg.OutputRoot
                        : cfg.LogFolder.Trim();

                Directory.CreateDirectory(logFolder);

                log =
                    new Logger(
                        logFolder,
                        cfg.LogFileName);

                log.Log("");
                log.Log("==============================================================");
                log.Log("Meduit MDM Share Normalizer Started");
                log.Log("==============================================================");

                // Where this run's log really is - the dated file, or a fallback when that could not
                // be opened (2026-10-15, see Logger.OpenAppender) - plus who is running it, since a
                // scheduled task and a manual run can differ in both.
                log.Log("Log file    : " + log.CurrentLogPath);
                log.Log("Run as      : " + Environment.UserDomainName + "\\" + Environment.UserName
                        + "  (PID " + System.Diagnostics.Process.GetCurrentProcess().Id + ")");

                RaiseThreadPoolMinimum(cfg, log);

                System.Collections.Generic.List<SourceSpec> configuredSources =
                    new System.Collections.Generic.List<SourceSpec>(cfg.Sources);

                cfg.Sources =
                    ValidSources(
                        cfg.Sources,
                        log);

                // catalog/scanner are only built when this process will actually scan (2026-08-22,
                // see notes/Config_Driven_Process.txt) - Scanner's own constructor eagerly reads
                // checkpoint.txt/copied-hashes.txt/scan-folder-cache.txt (via ScanCheckpoint/
                // ScanFolderCache), which previously happened even for runProcess=RenameAndStageUpload
                // (which never calls scanner.RunOnce() at all - see ExecuteWorkflow below) - confirmed
                // as the actual cause of a real "being used by another process" crash when a
                // runProcess=RenameAndStageUpload process and a runProcess=Inventory process were run
                // concurrently against the same outputRoot (exactly the two-process split this
                // feature exists to support), since the Inventory-side process had scan-folder-cache.txt
                // open for writing at that moment. LoadCatalog (FILE_LIST.xlsx, and its SharePoint
                // download/local-cache-write path when sharePointEnabled=true) is skipped for the same
                // reason - catalog is only ever used to construct Scanner.
                FileListCatalog catalog =
                    cfg.RunProcessIncludesScanAndInventory()
                        ? LoadCatalog(cfg, log)
                        : null;

                // Everything that decides this run's output, in one block that can be compared
                // between servers (2026-10-14, notes/enableless.md) - see RunFingerprint.
                RunFingerprint.Write(
                    cfg,
                    log,
                    catalog,
                    logFolder,
                    s_loadedFileListPath ?? ResolveLocalFileListPath(cfg),
                    ConfigPath(args),
                    configuredSources);

                // PatternRowLockRegistry (2026-08-25, notes/Fuzzy_Confirm.md) - same
                // scan-only-when-actually-scanning reasoning as catalog/Scanner directly above: a
                // runProcess=RenameAndStageUpload process never calls FileListCatalog.ResolveEnable
                // at all, so it has no business touching pattern-row-lock.txt either.
                if (catalog != null)
                {
                    string patternRowLockPath =
                        string.IsNullOrWhiteSpace(cfg.PatternRowLockPath)
                            ? Path.Combine(cfg.OutputRoot, "pattern-row-lock.txt")
                            : cfg.PatternRowLockPath;

                    lockRegistry =
                        new PatternRowLockRegistry(
                            patternRowLockPath,
                            cfg.PatternRowLockEnabled,
                            cfg.DuplicateExtensionPriorityOrder);

                    catalog.LockRegistry = lockRegistry;

                    // Archive extraction and password removal (2026-12-15, see ArchiveIntake.cs).
                    ArchiveMemberRegistry.Current =
                        ArchiveMemberRegistry.Open(cfg.ResolveArchiveMemberRegistryPath(), log);

                    PasswordClients.Current =
                        cfg.PasswordRemovalEnabled
                            ? PasswordClients.Load(cfg.ResolvePasswordClientsPath(), catalog, log)
                            : null;
                }

                // What changed in the sources of truth since the last run, and what that does to files
                // already normalized (2026-12-24, see TruthSources).
                if (catalog != null)
                {
                    try { TruthSources.Report(cfg, log, s_loadedFileListPath ?? ResolveLocalFileListPath(cfg), ConfigPath(args)); }
                    catch (Exception ex) { log.Log("WARNING : truth-source check failed : " + ex.Message); }
                }

                // Opt-in, non-destructive-by-default placement audit (2026-08-24, see
                // PlacementVerifier's class remarks for why this is a deliberate separate mode
                // rather than something the normal scan does on every run). Runs INSTEAD of the
                // scan/workflow and exits.
                bool verifyPlacement = false;
                bool applyPlacement = false;
                bool deleteRows = false;
                bool cleanupFolders = false;
                bool cleanupReportOnly = false;
                string runSqlPath = null;

                // placementMode in normalizer.conf does the same job as the command-line flags, so
                // the correction can be run by editing one config value instead of remembering a
                // sequence of arguments (2026-08-25). CLI args are parsed after this and therefore
                // win.
                string placementMode =
                    (cfg.PlacementMode ?? "").Trim();

                if (placementMode.Length > 0 &&
                    !placementMode.Equals("Inventory", StringComparison.OrdinalIgnoreCase))
                {
                    string mode =
                        placementMode.ToLowerInvariant();

                    if (mode.Contains("verify-placement"))
                        verifyPlacement = true;

                    if (mode.Contains("--apply"))
                        applyPlacement = true;

                    if (mode.Contains("--delete"))
                    {
                        applyPlacement = true;
                        deleteRows = true;
                    }

                    // placementMode=Cleanup - the one-time empty-folder + orphaned-row cleanup
                    // (2026-09-03, notes/Folder_Cleanup.md). "Cleanup --report" previews it.
                    if (mode.Contains("cleanup"))
                    {
                        cleanupFolders = true;

                        if (mode.Contains("--report"))
                            cleanupReportOnly = true;
                    }

                    log.Log("placementMode=" + placementMode
                            + "  ->  verify=" + verifyPlacement
                            + " apply=" + applyPlacement
                            + " deleteRows=" + deleteRows
                            + " cleanupFolders=" + cleanupFolders
                            + " cleanupReportOnly=" + cleanupReportOnly);
                }

                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--verify-placement", StringComparison.OrdinalIgnoreCase))
                        verifyPlacement = true;
                    else if (string.Equals(args[i], "--apply", StringComparison.OrdinalIgnoreCase))
                        applyPlacement = true;
                    else if (string.Equals(args[i], "--delete", StringComparison.OrdinalIgnoreCase))
                    {
                        applyPlacement = true;
                        deleteRows = true;
                    }
                    else if (string.Equals(args[i], "--cleanup-folders", StringComparison.OrdinalIgnoreCase))
                        cleanupFolders = true;
                    else if (string.Equals(args[i], "--report", StringComparison.OrdinalIgnoreCase))
                        cleanupReportOnly = true;
                    else if (string.Equals(args[i], "--run-sql", StringComparison.OrdinalIgnoreCase)
                             && i + 1 < args.Length)
                        runSqlPath = args[++i];
                }

                // Runs a .sql file through the .NET connector instead of the external `snow` CLI -
                // see SqlFileRunner's remarks. Runs INSTEAD of the scan/workflow and exits.
                if (!string.IsNullOrWhiteSpace(runSqlPath))
                {
                    int sqlCode = SqlFileRunner.Run(cfg, log, runSqlPath);

                    log.Log("");
                    log.Log("SQL file execution completed.");

                    return sqlCode;
                }

                // One-time cleanup of empty folders and the orphaned FOLDER/HEADER rows behind them.
                // Runs INSTEAD of the scan/workflow and exits, like the other placement modes.
                if (cleanupFolders)
                {
                    int code = EmptyFolderCleanup.Run(cfg, log, cleanupReportOnly);

                    log.Log("");
                    log.Log("Empty folder cleanup completed.");

                    return code;
                }

                if (verifyPlacement)
                {
                    int code = PlacementVerifier.Run(cfg, log, catalog, applyPlacement, deleteRows);

                    log.Log("");
                    log.Log("Placement verification completed.");

                    return code;
                }

                // One copy of this pipeline process at a time (2026-10-15, see SingleInstanceGuard):
                // a second copy could not write the log the first one holds, and would upload the
                // same approved files a second time. Checked here, after the one-shot utility modes
                // above have already returned, so --run-sql / placement runs are never blocked.
                instanceGuard =
                    SingleInstanceGuard.Acquire(cfg, logFolder);

                if (!instanceGuard.Acquired)
                {
                    log.Log("");
                    log.Log("ANOTHER COPY OF THIS PROCESS IS ALREADY RUNNING - " + instanceGuard.Conflict + ".");
                    log.Log("This run exits without doing anything: two copies would fight over the same "
                            + "log file and upload/register the same files twice. If that copy is stuck, end it "
                            + "(Task Manager, or Stop-Process -Id <PID> in PowerShell) and run again.");

                    return 3;
                }

                Scanner scanner =
                    cfg.RunProcessIncludesScanAndInventory()
                        ? new Scanner(cfg, log, catalog)
                        : null;

                if (scanner == null)
                {
                    log.Log(
                        "Scanner not constructed (runProcess=" + cfg.RunProcess + ") - "
                        + "checkpoint.txt/copied-hashes.txt/scan-folder-cache.txt and FILE_LIST.xlsx "
                        + "are never touched by this process.");
                }


                // Constructing WorkflowService eagerly opens a live Snowflake connection for each
                // of its four sub-services (InventoryService/RenameService/StageUploadService/
                // ArchiveCleanupService each build their own SnowflakeContext in their constructor)
                // - so honoring snowflakeEnabled=false means never constructing it at all, not just
                // skipping calls to it later. Previously snowflakeEnabled was read into SnowflakeConfig
                // but nothing ever checked it, so setting it to false did not actually skip the
                // Snowflake half (known gap, see CLAUDE.md).
                WorkflowService workflow =
                    cfg.SnowflakeEnabled
                        ? new WorkflowService(cfg, log, catalog)
                        : null;

                if (workflow == null)
                {
                    log.Log(
                        "Snowflake half disabled (snowflakeEnabled=false) - normalizer will run without it.");
                }

                // Onboarding's file preview (2026-11-11): answers the app's PREVIEW_REQUEST rows in seconds, on its own
                // background thread, for as long as this process runs (see PreviewService). Off with previewPollSeconds=0.
                PreviewWatcher.Start(
                    cfg,
                    log);



                if (cfg.LoopSeconds > 0)
                {
                    log.Log(
                        string.Format(
                            "LOOP mode enabled. Interval : {0} seconds.",
                            cfg.LoopSeconds));

                    string loadedWorkbook = s_loadedFileListPath;
                    DateTime loadedWorkbookTime =
                        loadedWorkbook != null && File.Exists(loadedWorkbook)
                            ? File.GetLastWriteTimeUtc(loadedWorkbook)
                            : DateTime.MinValue;

                    while (true)
                    {
                        // FILE_LIST.xlsx is read once per PROCESS (2026-11-24): a loop-mode process
                        // keeps using the workbook it started with. Say so, every pass, the moment the
                        // file on disk changes - replacing the workbook otherwise looked like it had
                        // no effect at all.
                        if (catalog != null && loadedWorkbook != null &&
                            File.Exists(loadedWorkbook) &&
                            File.GetLastWriteTimeUtc(loadedWorkbook) != loadedWorkbookTime)
                        {
                            log.Log(
                                "WARNING : FILE_LIST.xlsx has changed since this process started ('"
                                + loadedWorkbook + "'). This loop keeps using the version it loaded - "
                                + "restart the process to use the new one.");
                        }

                        log.Log("DEBUG : About to call ExecuteWorkflow()");

                        ExecuteWorkflow(
                            cfg,
                            scanner,
                            workflow,
                            log,
                            catalog);

                        Thread.Sleep(
                            cfg.LoopSeconds * 1000);

                        // Fresh-start boundary for this loop (2026-08-23, see
                        // notes/Fuzzy_Match_Enhance.md): the previous pass has fully finished and the
                        // configured pause has elapsed - if the calendar date has moved on since the
                        // current log file was opened, the NEXT pass gets its own file for today.
                        // Deliberately placed here (once per loop iteration), never inside Log()
                        // itself - a pass already in progress must never be interrupted mid-run, only
                        // a pass that hasn't started yet gets a fresh file.
                        log.RolloverIfDateChanged();
                    }
                }

                ExecuteWorkflow(
                    cfg,
                    scanner,
                    workflow,
                    log,
                    catalog);

                log.Log("");
                log.Log("Application completed successfully.");

                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    "FATAL : " + ex);

                if (log != null)
                {
                    log.Log("");
                    log.Log("FATAL : " + ex);
                }
                else
                {
                    // Failed before the log existed (bad normalizer.conf, unreachable outputRoot,
                    // ...). Under Task Scheduler nobody sees the console, so this used to leave no
                    // trace at all - write it beside the exe (2026-10-15).
                    WriteStartupError(ex);
                }

                return 1;
            }
            finally
            {
                if (instanceGuard != null)
                {
                    instanceGuard.Dispose();
                }

                if (lockRegistry != null)
                {
                    lockRegistry.Dispose();
                }

                if (ArchiveMemberRegistry.Current != null)
                {
                    ArchiveMemberRegistry.Current.Dispose();
                }

                if (log != null)
                {
                    log.Dispose();
                }
            }
        }

        /// <summary>
        /// Executes normalization followed by the complete Snowflake workflow.
        ///
        /// The Snowflake workflow is also kicked off incrementally, once per source root, as soon as
        /// that root's own scan finishes - it does not wait for every configured source (e.g.
        /// MCD1+MCD2+MCD3) to finish before quarantine/table-inserts start appearing. This is safe
        /// because InventoryService re-discovers the whole normalized tree fresh on every call and
        /// pre-checks Snowflake by hash before registering anything (see
        /// FileInventoryProcessor.RegisterFiles) - calling it more than once per run cannot create
        /// duplicate rows. A <see cref="SingleFlightRunner"/> guards against two overlapping passes:
        /// if a source finishes while a pass is already running, it just coalesces into "run once more
        /// after this one finishes" instead of starting a second concurrent WorkflowService run. A
        /// final synchronous pass after the scan completes catches anything normalized after the last
        /// background pass started.
        ///
        /// When runProcess excludes scan+inventory (i.e. runProcess=RenameAndStageUpload - see
        /// Config.RunProcess, added 2026-08-22, notes/Config_Driven_Process.txt) the Scanner is never
        /// touched at all and <paramref name="workflow"/> is simply executed once, directly: no
        /// interleaved per-source machinery and no waiting on a scan that isn't happening. This check
        /// deliberately mirrors the one WorkflowService.Execute() makes internally, so the two always
        /// agree by construction rather than by convention.
        /// </summary>
        private static void ExecuteWorkflow(
            Config cfg,
            Scanner scanner,
            WorkflowService workflow,
            Logger log,
            FileListCatalog catalog)
        {
            if (!cfg.RunProcessIncludesScanAndInventory())
            {
                log.Log("");
                log.Log("==============================================================");
                log.Log("SCAN + NORMALIZATION SKIPPED (runProcess=" + cfg.RunProcess + ")");
                log.Log("==============================================================");

                if (workflow == null)
                {
                    log.Log(
                        "Snowflake half disabled (snowflakeEnabled=false) - nothing to run for runProcess="
                        + cfg.RunProcess + ".");

                    return;
                }

                log.Log("");
                log.Log("==============================================================");
                log.Log("SNOWFLAKE WORKFLOW STARTED (runProcess=" + cfg.RunProcess + ")");
                log.Log("==============================================================");

                workflow.Execute();

                log.Log("");
                log.Log("Snowflake workflow completed.");

                return;
            }

            // Re-decide what is already on disk BEFORE this run's scan starts (2026-09-02, see
            // PlacementReconciler and notes/Quarantine_Issues.md). Deliberately here and not
            // interleaved with the scan: at this exact point nothing else is touching the normalized
            // or quarantine trees, so removing a file cannot race the incremental Inventory pass
            // that starts below - the specific risk that kept this correction opt-in until now.
            //
            // It runs before the scan so the very same run re-copies and re-registers whatever it
            // removes; a rerun is therefore self-correcting, with no separate mode to remember.
            // Files already in the tree: remove passwords, extract archives (2026-12-15, see
            // ContentSweep). Before the reconcile, so it sees the extracted files and the decrypted
            // content.
            // A loop-mode process picks up a saved password list on its next pass (2026-12-24).
            try { PasswordClients.ReloadIfChanged(cfg, catalog, log); }
            catch (Exception ex) { log.Log("WARNING : could not reload the password list : " + ex.Message); }

            if (catalog != null && (cfg.PasswordRemovalEnabled || cfg.ArchiveExtractionEnabled))
            {
                try
                {
                    ContentSweep.Run(cfg, log, catalog);
                }
                catch (Exception ex)
                {
                    log.Log("WARNING : content sweep (passwords / archives already in the tree) failed and was skipped : " + ex);
                }
            }

            if (cfg.ReconcilePlacementOnRun)
            {
                try
                {
                    PlacementReconciler.Run(
                        cfg,
                        log,
                        catalog,
                        new Meduit.ShareNormalizer.Snowflake.Helpers.FileValidator(cfg, catalog),
                        // A removed file's SOURCE is re-decided by this very scan under the
                        // current rules, instead of staying "already normalized" forever on this
                        // server only (2026-10-14) - see Scanner.ForgetSourcesOfNormalizedFiles.
                        removed => scanner.ForgetSourcesOfNormalizedFiles(removed));
                }
                catch (Exception ex)
                {
                    // Never let reconciliation failure block the run it precedes - normalizing is
                    // the primary job, and a leftover file is a far smaller problem than no scan.
                    log.Log("WARNING : placement reconciliation failed and was skipped : " + ex);
                }
            }

            // FILE_BATCH_FOLDER rows left pointing at nothing - by the reconciliation above, by
            // archiving, or by an older build - are cleared before this run registers anything
            // (2026-10-14, notes/enableless.md: ENT & ALLERGY SPECIALISTS showed many empty folders
            // in the approval app). See EmptyFolderCleanup.CleanupOrphanFolderRowsOnRun for the
            // guards that keep a just-created or still-referenced row safe.
            if (cfg.OrphanFolderRowCleanupOnRun && cfg.SnowflakeEnabled)
            {
                try
                {
                    EmptyFolderCleanup.CleanupOrphanFolderRowsOnRun(cfg, log);
                }
                catch (Exception ex)
                {
                    log.Log("WARNING : orphan folder-row cleanup failed and was skipped : " + ex.Message);
                }
            }

            log.Log("");
            log.Log("==============================================================");
            log.Log("NORMALIZATION STARTED");
            log.Log("==============================================================");

            // null when snowflakeEnabled=false (see Main) - normalization still runs, just without
            // ever triggering or waiting on any Snowflake ingestion pass.
            SingleFlightRunner ingestionRunner =
                workflow == null
                    ? null
                    : new SingleFlightRunner(
                        workflow.Execute,
                        log,
                        "SNOWFLAKE INGESTION (incremental)");

            scanner.RunOnce(
                source =>
                {
                    if (ingestionRunner == null)
                    {
                        return;
                    }

                    log.Log(
                        "Source scan completed - triggering incremental Snowflake ingestion pass : "
                        + source.Path);

                    ingestionRunner.Trigger();
                });

            log.Log("");
            log.Log("Normalization completed.");

            if (workflow == null)
            {
                ReconcileWeakEnableClients(cfg, log, catalog, scanner);
                return;
            }

            log.Log("");
            log.Log("Waiting for any in-flight incremental ingestion pass to finish...");

            ingestionRunner.WaitForIdle();

            log.Log("");
            log.Log("==============================================================");
            log.Log("SNOWFLAKE INGESTION STARTED (final pass)");
            log.Log("==============================================================");

            workflow.Execute();

            log.Log("");
            log.Log("Snowflake ingestion completed.");

            ReconcileWeakEnableClients(cfg, log, catalog, scanner);
        }

        /// <summary>
        /// Removes, in the SAME run, the condition-only files of the enables this run's scan has just
        /// given an accurate older file (2026-11-19, Config.MinYearFallbackForWeakEnables) - instead
        /// of leaving both side by side until the next run's reconcile.
        ///
        /// Runs only here, after the final ingestion pass: nothing else is touching the trees or the
        /// tables any more, so a removal cannot race Inventory (the reason the main reconcile runs
        /// before the scan). Limited to the clients concerned, with every rule of the main pass -
        /// including leaving alone any row somebody has acted on.
        /// </summary>
        private static void ReconcileWeakEnableClients(
            Config cfg,
            Logger log,
            FileListCatalog catalog,
            Scanner scanner)
        {
            if (!cfg.ReconcilePlacementOnRun || scanner == null)
                return;

            IList<string> clients = scanner.ClientsWithWeakEnablesReplaced;

            if (clients.Count == 0)
                return;

            try
            {
                PlacementReconciler.Run(
                    cfg,
                    log,
                    catalog,
                    new Meduit.ShareNormalizer.Snowflake.Helpers.FileValidator(cfg, catalog),
                    removed => scanner.ForgetSourcesOfNormalizedFiles(removed),
                    clients,
                    pruneCopiedHashes: false);
            }
            catch (Exception ex)
            {
                // The next run's reconcile does the same work, so this must never fail the run.
                log.Log("WARNING : end-of-run reconcile for condition-only enables failed : " + ex.Message);
            }
        }

        /// <summary>
        /// Runs <c>_action</c> in the background, at most one execution in flight at a time. A
        /// <see cref="Trigger"/> call that arrives while a run is already in progress does not start a
        /// second, overlapping run - it coalesces into "run once more right after this one finishes",
        /// so a burst of source-completion callbacks (e.g. MCD1/MCD2/MCD3 finishing close together)
        /// never results in two <see cref="WorkflowService"/> instances hitting Snowflake concurrently.
        /// </summary>
        private sealed class SingleFlightRunner
        {
            private readonly object _lock = new object();
            private readonly Action _action;
            private readonly Logger _log;
            private readonly string _name;
            private bool _runPending;
            private Task _currentTask;

            public SingleFlightRunner(Action action, Logger log, string name)
            {
                _action = action;
                _log = log;
                _name = name;
            }

            public void Trigger()
            {
                lock (_lock)
                {
                    if (_currentTask != null && !_currentTask.IsCompleted)
                    {
                        _runPending = true;
                        return;
                    }

                    _currentTask = Task.Run(new Action(RunLoop));
                }
            }

            private void RunLoop()
            {
                while (true)
                {
                    try
                    {
                        _log.Log(_name + " : background pass starting.");
                        _action();
                        _log.Log(_name + " : background pass finished.");
                    }
                    catch (Exception ex)
                    {
                        _log.Log(_name + " : background pass FAILED : " + ex);
                    }

                    lock (_lock)
                    {
                        if (_runPending)
                        {
                            _runPending = false;
                            continue;
                        }

                        return;
                    }
                }
            }

            /// <summary>Blocks until any currently in-flight (or coalesced) pass has finished. Safe to call when nothing is running.</summary>
            public void WaitForIdle()
            {
                Task task;

                lock (_lock)
                {
                    task = _currentTask;
                }

                if (task != null)
                {
                    task.Wait();
                }
            }
        }

        /// <summary>
        /// Validates mandatory configuration.
        /// </summary>
        private static void ValidateConfiguration(
            Config cfg)
        {
            if (cfg == null)
                throw new ArgumentNullException(
                    "cfg");

            if (cfg.Sources == null ||
                cfg.Sources.Count == 0)
            {
                throw new ArgumentException(
                    "At least one source root is required.");
            }

            if (string.IsNullOrWhiteSpace(
                cfg.OutputRoot))
            {
                throw new ArgumentException(
                    "OutputRoot is required.");
            }

            // An unrecognized runProcess fails the run here rather than silently defaulting to
            // "run everything" or silently skipping work (2026-08-22, notes/Config_Driven_Process.txt).
            string normalizedRunProcess =
                Config.NormalizeAndValidateRunProcess(cfg.RunProcess);

            if (normalizedRunProcess == null)
            {
                throw new ArgumentException(
                    "runProcess='" + cfg.RunProcess + "' is not recognized - expected one of: "
                    + Config.RunProcessAll + ", " + Config.RunProcessInventory + ", "
                    + Config.RunProcessRenameAndStageUpload + " (case/space-insensitive).");
            }

            cfg.RunProcess = normalizedRunProcess;
        }

        // Load FILE_LIST.xlsx (the system-bucketing authority). Missing/unreadable is non-fatal:
        // we log a warning and fall back to folder-token detection (which yields UNKNOWN on the
        // real share - that is the symptom the catalog exists to fix).
        private static FileListCatalog LoadCatalog(
            Config cfg,
            Logger log)
        {
            // When sharePointEnabled=true, the workbook is downloaded (with retry + fallback to the
            // last cached copy - see SharePointFileListDownloader) into a local file first; either
            // way, from here on this is just a local path, same as the plain-local-path case below.
            string path =
                cfg.SharePointEnabled
                    ? SharePointFileListDownloader.EnsureLocalCopy(cfg, log)
                    : ResolveLocalFileListPath(cfg);

            s_loadedFileListPath = path;

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                log.Log(
                    "WARNING : FILE_LIST.xlsx not found : " + path);

                return null;
            }

            try
            {
                FileListCatalog catalog =
                    FileListCatalog.Load(
                        path);

                catalog.FuzzyMatchEnabled = cfg.ClientFuzzyMatchEnabled;
                catalog.FuzzyMatchThresholdPercent = cfg.ClientFuzzyMatchThresholdPercent;
                catalog.FileEnableMatchEnabled = cfg.FileEnableMatchEnabled;
                catalog.FileEnableMatchThresholdPercent = cfg.FileEnableMatchThresholdPercent;
                catalog.ExtensionPriorityOrder = cfg.DuplicateExtensionPriorityOrder;
                catalog.Logger = log;

                // A workbook that opens but yields no usable row (unreadable sheets, wrong layout,
                // an empty file) used to be reported as "loaded successfully" and every file was then
                // judged against an empty list. Treat it like a missing workbook instead (2026-12-15):
                // the scan files nothing new and the placement reconcile skips, rather than acting on
                // nothing. The pattern history is not touched either.
                if (catalog.RowCount == 0)
                {
                    log.Log(
                        string.Format(
                            "WARNING : FILE_LIST.xlsx was opened but no usable row was read (Systems={0} Clients={1}) : {2} - treated as NOT loaded. Re-save the workbook in Excel and check the sheet names and headers.",
                            catalog.DirCount,
                            catalog.ClientCount,
                            path));

                    return null;
                }

                log.Log(
                    string.Format(
                        "FILELIST loaded successfully. Systems={0} Clients={1} Rows={2} File='{3}' LastModified={4:yyyy-MM-dd HH:mm:ss}",
                        catalog.DirCount,
                        catalog.ClientCount,
                        catalog.RowCount,
                        path,
                        File.GetLastWriteTime(path)));

                // confirmedFilePatterns, then the pattern history (2026-12-15, FilePatternControl.cs) -
                // in that order, so a confirmed client is recorded with the pattern it really uses.
                List<string> problems = new List<string>();

                List<FileListCatalog.ConfirmedPattern> confirmed =
                    FileListCatalog.ParseConfirmedPatterns(cfg.ConfirmedFilePatterns, problems);

                foreach (string problem in problems)
                    log.Log("WARNING : confirmedFilePatterns - " + problem + "; ignored.");

                if (confirmed.Count > 0)
                    catalog.ApplyConfirmedPatterns(confirmed, log);

                // A changed client is asked about in a window when a person runs the exe (2026-12-24,
                // PatternChangeDialog); unattended runs keep "from this month on".
                catalog.ApplyPatternHistory(
                    cfg.ResolvePatternHistoryPath(),
                    cfg.PatternChangeForwardOnly,
                    DateTime.Now,
                    log,
                    changes => PatternChangeDialog.Decide(cfg, log, changes),
                    cfg.ReviewPatternChanges);

                if (cfg.ReviewPatternChanges && catalog.ForwardOnlyClientCount == 0)
                    log.Log("PATTERN CHANGE : --review-pattern-changes - no client keeps older patterns for earlier months; nothing to review.");

                return catalog;
            }
            catch (Exception ex)
            {
                log.Log(
                    "WARNING : Unable to load FILE_LIST.xlsx");

                log.Log(
                    ex.Message);

                return null;
            }
        }

        /// <summary>
        /// Raises the .NET ThreadPool's MINIMUM worker-thread count to cover this run's own
        /// configured concurrency (2026-08-15, see notes/Table_Insert_Missing.md). This app starts a
        /// large number of LONG-RUNNING Task.Run/Parallel.ForEach workers at once
        /// (ScannerFolderThreads * ScannerTraversalThreads traversal workers alone), while the pool
        /// only grows past ProcessorCount at a deliberately throttled rate (~1 thread/sec) - a poor
        /// fit for long-lived workers that all start together, and a real starvation risk for any
        /// other pool work queued behind them.
        ///
        /// This only raises the FLOOR (threads kept warm and ready immediately); it does not cap or
        /// otherwise change growth beyond that floor, so it is purely additive safety margin.
        /// </summary>
        private static void RaiseThreadPoolMinimum(
            Config cfg,
            Logger log)
        {
            int desired =
                Math.Max(
                    Environment.ProcessorCount,
                    cfg.ScannerFolderThreads * cfg.ScannerTraversalThreads
                        + cfg.InventoryFolderThreads
                        + 16);

            int workerThreads;
            int completionPortThreads;

            ThreadPool.GetMinThreads(
                out workerThreads,
                out completionPortThreads);

            if (desired > workerThreads)
            {
                ThreadPool.SetMinThreads(
                    desired,
                    completionPortThreads);
            }

            int appliedWorkerThreads;
            int ignored;

            ThreadPool.GetMinThreads(
                out appliedWorkerThreads,
                out ignored);

            log.Log(
                "THREADPOOL min worker threads : " + appliedWorkerThreads
                + " (was " + workerThreads + ")");
        }

        /// <summary>
        /// A failure before the Logger exists goes to "startup-errors.log" beside the exe, or %TEMP%
        /// when the exe folder is not writable. Best-effort - never throws.
        /// </summary>
        private static void WriteStartupError(Exception ex)
        {
            string line =
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  FATAL (before the log could be opened) as "
                + Environment.UserDomainName + "\\" + Environment.UserName + " : " + ex
                + Environment.NewLine;

            foreach (string folder in new[] { AppDomain.CurrentDomain.BaseDirectory, Path.GetTempPath() })
            {
                try
                {
                    File.AppendAllText(Path.Combine(folder, "startup-errors.log"), line);
                    Console.Error.WriteLine("(written to " + Path.Combine(folder, "startup-errors.log") + ")");
                    return;
                }
                catch
                {
                    // try the next folder
                }
            }
        }

        // The workbook LoadCatalog actually read (the SharePoint cache copy when that is enabled) -
        // reported by RunFingerprint.
        private static string s_loadedFileListPath;

        /// <summary>The normalizer.conf this run read - same resolution as ConfigLoader.Load.</summary>
        private static string ConfigPath(string[] args)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }

            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "normalizer.conf");
        }

        /// <summary>
        /// The plain local/UNC path for FILE_LIST.xlsx - <c>fileListPath</c> when set, otherwise
        /// FILE_LIST.xlsx beside the exe. Used only when sharePointEnabled is false (see LoadCatalog).
        /// </summary>
        private static string ResolveLocalFileListPath(
            Config cfg)
        {
            return cfg.ResolveLocalFileListPath();
        }

        // Keep only roots that exist; warn on the rest. Fatal only if none are reachable.
        private static System.Collections.Generic.List<SourceSpec> ValidSources(
            System.Collections.Generic.List<SourceSpec> sources,
            Logger log)
        {
            System.Collections.Generic.List<SourceSpec> valid =
                new System.Collections.Generic.List<SourceSpec>();

            foreach (SourceSpec source in sources)
            {
                if (Directory.Exists(source.Path))
                {
                    valid.Add(source);
                }
                else
                {
                    log.Log(
                        "WARNING : Source root not found : "
                        + source.Path);
                }
            }

            if (valid.Count == 0)
            {
                throw new DirectoryNotFoundException(
                    "None of the configured source roots exist.");
            }

            return valid;
        }

    }
}
