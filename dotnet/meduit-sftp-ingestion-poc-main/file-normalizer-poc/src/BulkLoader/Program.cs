using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Meduit.ShareNormalizer;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// BulkLoader: load File Intake files into MDM through the SAME process files load by every day, many clients at once.
    ///   plan   read only: decide every file in scope (load or why not), its stage folder and name, its date order.
    ///   load   plan, then load: approve each file in File Intake as the app does, let ShareNormalizer's stage upload and
    ///          the pipeline (its multi-file fast path) load and archive it, and follow every file to MDM - one file per
    ///          client-feed at a time, oldest first, many client-feeds in parallel, with retries, rollback, a checkpoint,
    ///          a STOP file and a report. Dry run unless --execute --confirm &lt;database&gt;.
    /// Usage:
    ///   BulkLoader.exe plan [--config bulkloader.conf]
    ///   BulkLoader.exe load [--config bulkloader.conf]                                     (dry run: what it would do)
    ///   BulkLoader.exe load [--config bulkloader.conf] --execute --confirm MEDUIT_MDM      (does it)
    ///   BulkLoader.exe load [--config bulkloader.conf] --execute --confirm MEDUIT_MDM --resume &lt;run folder&gt;
    /// </summary>
    internal static class Program
    {
        private const string Usage =
            "BulkLoader plan [--config bulkloader.conf]\r\n" +
            "BulkLoader load [--config bulkloader.conf]                                   (dry run)\r\n" +
            "BulkLoader load [--config bulkloader.conf] --execute --confirm <database>    (loads)\r\n" +
            "BulkLoader load [--config bulkloader.conf] --execute --confirm <database> --resume <run folder>\r\n" +
            "BulkLoader recover [--config bulkloader.conf]                                (dry run: half-done runs of BulkLoader files)\r\n" +
            "BulkLoader recover [--config bulkloader.conf] --execute --confirm <database> (finishes them with the pipeline's own procedures)\r\n" +
            "BulkLoader scheduled [--config bulkloader.conf]                              (Task Scheduler: continue or start a load, never waits for a key)";

        private static int Main(string[] args)
        {
            string command = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0].ToLowerInvariant() : "";
            string conf = Arg(args, "--config") ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bulkloader.conf");
            if (command == "probe-upload")
            {
                return ProbeUpload(conf, args);
            }

            if (command == "simulate-lanes")
            {
                return SimulateLanes(args);
            }

            if (command == "probe-watchdog")
            {
                return ProbeWatchdog(conf, args);
            }

            // 2026-12-28: Task Scheduler (twice a day). The same as a double-click, but never waits for Enter, and a load
            // that is still running (its lock held) is left alone: this start just notes it and ends.
            if (command == "scheduled")
            {
                return Scheduled(conf);
            }

            // Double-click (no command): load for real, like ShareNormalizer.exe - continue the last unfinished load,
            // or start a new one. The database confirmation comes from bulkExpectDatabase in the conf.
            bool auto = command.Length == 0;
            if (auto)
            {
                int rc = Auto(conf);
                if (Environment.UserInteractive && !Console.IsInputRedirected)
                {
                    Console.WriteLine();
                    Console.WriteLine("Finished (exit code " + rc + "). Press Enter to close this window.");
                    Console.ReadLine();
                }

                return rc;
            }

            if (command != "plan" && command != "load" && command != "recover")
            {
                Console.WriteLine(Usage);
                return command == "help" || command == "--help" ? 0 : 2;
            }

            if (!File.Exists(conf))
            {
                Console.Error.WriteLine("Config not found: " + conf);
                return 2;
            }

            BulkSettings bulk;
            Config cfg;
            try
            {
                bulk = BulkSettings.Load(conf);
                cfg = ConfigLoader.Load(new[] { "--config", conf });
                UploadDefaults(cfg);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Config error: " + ex.Message);
                return 2;
            }

            // the load's sessions - and so the pipeline procedures they call - run on bulkWarehouse when it is set
            if (bulk.Warehouse.Trim().Length > 0)
            {
                cfg.SnowflakeWarehouse = bulk.Warehouse.Trim();
            }

            bool execute = args.Any(a => string.Equals(a, "--execute", StringComparison.OrdinalIgnoreCase));
            string resume = Arg(args, "--resume");
            string run = resume != null
                ? Path.GetFullPath(resume)
                : Path.Combine(bulk.OutputRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + command + (command == "load" && !execute ? "_dryrun" : ""));
            Directory.CreateDirectory(run);
            using (Logger log = new Logger(run, "bulkloader"))
            {
                // A STOP file left from stopping this load would end the continued load at once: a continue is a new decision.
                string stop = Path.Combine(run, Loader.StopFile);
                if (resume != null && command == "load" && execute && File.Exists(stop))
                {
                    File.Delete(stop);
                    log.Log("RESUME : the STOP file left from stopping this load was removed; the load continues.");
                }

                try
                {
                    if (command == "recover")
                    {
                        return RecoverRun(bulk, cfg, log, run, execute, Arg(args, "--confirm"));
                    }

                    return command == "plan" ? Plan(bulk, cfg, log, run) : Load(bulk, cfg, log, run, execute, Arg(args, "--confirm"), resume != null);
                }
                catch (Exception ex)
                {
                    log.Log("FAILED : " + ex.GetType().Name + ": " + ex.Message);
                    log.Log(ex.StackTrace ?? "");
                    return 1;
                }
            }
        }

        private static int Plan(BulkSettings bulk, Config cfg, Logger log, string run)
        {
            log.Log("BULKLOADER PLAN : read only - nothing is uploaded and no row is changed. Run folder " + run);
            if (!Prepare(bulk, cfg, log, run))
            {
                return 2;
            }

            using (Db db = new Db(cfg, log, readOnly: true))
            {
                if (!SameDatabase(bulk, db, log))
                {
                    return 2;
                }

                BuildPlan(bulk, cfg, log, run, db);
                Outputs(run, log);
            }

            return 0;
        }

        /// <summary>recover: finish the runs a cancelled pipeline call left half-done. Never while a load runs.</summary>
        private static int RecoverRun(BulkSettings bulk, Config cfg, Logger log, string run, bool execute, string confirm)
        {
            LogConfig(bulk, cfg, log);
            string lockPath = Path.Combine(bulk.OutputRoot, "bulkloader.load.lock");
            Directory.CreateDirectory(bulk.OutputRoot);
            try
            {
                using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    // held only for this check; a load started now would wait on the 30-minute age rule anyway
                }
            }
            catch (IOException)
            {
                log.Log("STOPPED : a BulkLoader load is running on this server (" + lockPath + " is held). Close it first, then run recover.");
                return 2;
            }

            return Recover.Run(bulk, cfg, log, run, execute, confirm);
        }

        private static int Load(BulkSettings bulk, Config cfg, Logger log, string run, bool execute, string confirm, bool resume)
        {
            log.Log("BULKLOADER LOAD : " + (execute ? "EXECUTE - files are approved and loaded into " + cfg.SnowflakeDatabase : "DRY RUN - nothing is approved or changed") +
                    ". Run folder " + run);
            if (!Prepare(bulk, cfg, log, run))
            {
                return 2;
            }

            // one load at a time on this server: a second one would approve the same files twice
            string lockPath = Path.Combine(bulk.OutputRoot, "bulkloader.load.lock");
            Directory.CreateDirectory(bulk.OutputRoot);
            FileStream held = null;
            if (execute)
            {
                try
                {
                    held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    using (StreamWriter w = new StreamWriter(held, System.Text.Encoding.UTF8, 1024, leaveOpen: true))
                    {
                        held.SetLength(0);
                        w.Write(Environment.MachineName + " pid " + System.Diagnostics.Process.GetCurrentProcess().Id + " since " +
                                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " run " + run);
                    }
                }
                catch (IOException)
                {
                    log.Log("STOPPED : another BulkLoader load is running on this server (" + lockPath + " is held). Only one load at a time.");
                    return 2;
                }
            }

            try
            {
                using (Db db = new Db(cfg, log, readOnly: !execute))
                {
                    if (!SameDatabase(bulk, db, log))
                    {
                        return 2;
                    }

                    List<LoadItem> items;
                    if (resume)
                    {
                        items = Loader.Load(run);

                        // 2026-12-28: a checkpoint written before this build has no SIZE_KB; without it the watchdog would give every
                        // resumed file only bulkCallBaseMinutes, however big. Read the sizes from File Intake.
                        List<LoadItem> unsized = items.Where(x => x.SizeKb <= 0 && !x.Terminal).ToList();
                        for (int k = 0; k < unsized.Count; k += 500)
                        {
                            List<LoadItem> part = unsized.Skip(k).Take(500).ToList();
                            Dictionary<long, double> kb = db.Query("SELECT DETAIL_ID, COALESCE(FILE_SIZE_KB, 0) AS KB FROM " + db.Dex(cfg.DetailTable) + " WHERE DETAIL_ID IN (" +
                                                                   string.Join(",", part.Select(x => x.DetailId.ToString(CultureInfo.InvariantCulture))) + ")")
                                .ToDictionary(r => r.L("DETAIL_ID"), r => r.D("KB"));
                            foreach (LoadItem x in part)
                            {
                                double v;
                                if (kb.TryGetValue(x.DetailId, out v))
                                {
                                    x.SizeKb = v;
                                }
                            }
                        }

                        if (unsized.Count > 0)
                        {
                            log.Log("RESUME : file sizes read from File Intake for " + unsized.Count(x => x.SizeKb > 0) + " of " + unsized.Count +
                                    " file(s) the checkpoint had none for (the watchdog's time budget).");
                        }
                        // a file that FAILED before the pipeline took it was undone completely (nothing staged, File Intake put
                        // back): it is tried again, and so are the files a client or load stop left out. ROLLED_BACK, STUCK and
                        // the other SKIPPED files stay as they are (a person looks at those).
                        int again = 0;
                        // A ROLLED_BACK file was backed out completely too (SP_ROLLBACK_RUN OK, its run row gone, stage copy in
                        // quarantine, File Intake put back), so it is tried again from the start - the fix that follows a failed
                        // load (2026-12-14: 174 files) would otherwise never reach them. A run this load only took over (Adopted)
                        // kept the earlier load's File Intake row and stays for a person.
                        int rolled = 0;
                        foreach (LoadItem i in items.Where(x => x.State == LoadState.Failed || (x.State == LoadState.RolledBack && !x.Adopted) ||
                                                                (x.State == LoadState.Skipped && (x.Reason.StartsWith("its client stopped", StringComparison.Ordinal) ||
                                                                                                         x.Reason.StartsWith("not ready now", StringComparison.Ordinal) ||
                                                                                                         x.Reason.StartsWith("paused:", StringComparison.Ordinal) ||
                                                                                                         x.Reason.StartsWith("stuck:", StringComparison.Ordinal) ||
                                                                                                         x.Reason.StartsWith("feed paused:", StringComparison.Ordinal)))))
                        {
                            if (i.State == LoadState.RolledBack)
                            {
                                rolled++;
                            }

                            i.State = LoadState.Waiting;
                            i.Reason = "tried again on resume (before: " + i.Reason + ")";
                            i.RunId = "";
                            i.RunStatus = "";
                            i.Attempts = 0;
                            i.Need = "";
                            again++;
                        }

                        if (again > 0)
                        {
                            log.Log("RESUME : " + again + " file(s) that were undone completely are tried again" + (rolled > 0 ? " (" + rolled + " of them rolled back last time)" : "") + ".");
                        }

                        // 2026-12-23: FOR_A_PERSON files whose FEED setup was the cause, once the team has fixed it
                        // (bulkResumeRetryPerson=true). A file whose own content does not fit is never retried here.
                        if (bulk.ResumeRetryPerson)
                        {
                            int person = 0;
                            foreach (LoadItem i in items.Where(x => x.State == LoadState.Person && !x.Adopted && !OwnContent(x.Reason)))
                            {
                                i.State = LoadState.Waiting;
                                i.Reason = "tried again on resume, bulkResumeRetryPerson (before: " + i.Reason + ")";
                                i.RunId = "";
                                i.RunStatus = "";
                                i.Attempts = 0;
                                i.Need = "";
                                person++;
                            }

                            log.Log("RESUME : " + person + " file(s) listed for a person because of their feed's setup are tried again (bulkResumeRetryPerson=true).");
                        }
                        else
                        {
                            log.Log("RESUME : " + items.Count(x => x.State == LoadState.Person) + " file(s) listed for a person stay as they are " +
                                    "(bulkResumeRetryPerson=true tries the setup ones again once the team has fixed them).");
                        }

                        // 2026-12-23: a resume used to load only what the plan held when the load STARTED, so clients
                        // cleared since (and files arrived since) were never taken. Plan again and add what is new.
                        if (bulk.ResumeAddNew)
                        {
                            string sub = Path.Combine(run, "replan_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
                            Directory.CreateDirectory(sub);
                            log.Log("RESUME : planning again (bulkResumeAddNew=true) to add the files in scope that this load does not hold yet; " +
                                    "the new plan's files go to " + sub + ".");
                            HashSet<long> known = new HashSet<long>(items.Select(x => x.DetailId));
                            List<LoadItem> fresh = Loader.FromPlan(BuildPlan(bulk, cfg, log, sub, db), log).Where(x => !known.Contains(x.DetailId)).ToList();
                            items.AddRange(fresh);
                            log.Log("RESUME : " + fresh.Count(x => x.State == LoadState.Waiting) + " new file(s) added to load, for " +
                                    fresh.Where(x => x.State == LoadState.Waiting).Select(x => x.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).Count() +
                                    " client(s); " + fresh.Count(x => x.State != LoadState.Waiting) + " new file(s) left for a person (reasons in the report).");
                        }
                        log.Log("RESUME : " + items.Count + " file(s) from the checkpoint " + Path.Combine(run, Loader.StateFile) + "; the files in flight are followed on, " +
                                "the waiting ones start in order.");
                    }
                    else
                    {
                        PlanResult plan = BuildPlan(bulk, cfg, log, run, db);
                        items = Loader.FromPlan(plan, log);
                    }

                    Func<List<LoadItem>> replan = () =>
                    {
                        string sub = Path.Combine(run, "replan_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
                        Directory.CreateDirectory(sub);
                        using (Db rdb = new Db(cfg, log, readOnly: true))
                        {
                            return Loader.FromPlan(BuildPlan(bulk, cfg, log, sub, rdb), log);
                        }
                    };
                    Loader loader = new Loader(bulk, cfg, log, db, run, execute, items) { Replan = execute ? replan : null };
                    List<string> no = loader.Guards(confirm);
                    foreach (string n in no)
                    {
                        log.Log("GUARD : NOT SAFE TO LOAD - " + n);
                    }

                    if (no.Count > 0 && execute)
                    {
                        loader.Save();
                        log.Log("STOPPED : nothing was approved or changed. Fix the points above and run again.");
                        return 2;
                    }

                    if (no.Count == 0)
                    {
                        log.Log("GUARD : every safety check passed.");
                    }

                    int rc = loader.Run();

                    // 2026-12-26 (bulkKeepPlanning): one double-click loads everything loadable in scope. When every planned file is
                    // done, plan again and load only what is new (files approved, renamed, cleared or arrived meanwhile); a file this
                    // load already tried is never taken again here, so the passes end once a plan finds nothing new.
                    int pass = 1;
                    while (execute && no.Count == 0 && bulk.KeepPlanning && !loader.Stopped && !File.Exists(Path.Combine(run, Loader.StopFile)))
                    {
                        pass++;

                        // a halted feed (the same error on several files in a row) is not taken up again by the next pass: its
                        // files not started yet wait for the next double-click, after the cause is fixed
                        foreach (LoadItem h in loader.Items.Where(x => x.State == LoadState.Waiting &&
                                                                       x.Reason.StartsWith("not started: its feed was halted", StringComparison.Ordinal)))
                        {
                            h.State = LoadState.Skipped;
                            h.Reason = "paused: " + h.Reason;
                        }

                        string sub = Path.Combine(run, "pass" + pass.ToString(CultureInfo.InvariantCulture) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
                        Directory.CreateDirectory(sub);
                        log.Log("NEXT PASS " + pass + " : every planned file is done; planning again for files that are new since (plan in " + sub + ").");
                        List<LoadItem> all = loader.Items;
                        HashSet<long> known = new HashSet<long>(all.Select(x => x.DetailId));
                        List<LoadItem> fresh = Loader.FromPlan(BuildPlan(bulk, cfg, log, sub, db), log).Where(x => !known.Contains(x.DetailId)).ToList();
                        int add = fresh.Count(x => x.State == LoadState.Waiting);
                        if (add == 0)
                        {
                            log.Log("NEXT PASS " + pass + " : nothing new to load - the load is complete" +
                                    (fresh.Count > 0 ? " (" + fresh.Count + " new file(s) are left for a person; reasons in the report)" : "") + ".");
                            all.AddRange(fresh);
                            loader = new Loader(bulk, cfg, log, db, run, execute, all);
                            loader.Save();
                            break;
                        }

                        log.Log("NEXT PASS " + pass + " : " + add + " new file(s) to load for " +
                                fresh.Where(x => x.State == LoadState.Waiting).Select(x => x.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).Count() + " client(s)" +
                                (fresh.Count > add ? "; " + (fresh.Count - add) + " new file(s) left for a person" : "") + ".");
                        all.AddRange(fresh);
                        loader = new Loader(bulk, cfg, log, db, run, execute, all) { Replan = replan };
                        List<string> again = loader.Guards(confirm);
                        if (again.Count > 0)
                        {
                            foreach (string n in again)
                            {
                                log.Log("GUARD : NOT SAFE TO LOAD - " + n);
                            }

                            loader.Save();
                            log.Log("STOPPED : the next pass was not started. Fix the points above and double-click again.");
                            rc = 2;
                            break;
                        }

                        rc = loader.Run();
                    }

                    Outputs(run, log);
                    return no.Count > 0 ? 2 : rc;
                }
            }
            finally
            {
                if (held != null)
                {
                    held.Dispose();
                    try
                    {
                        File.Delete(lockPath);
                    }
                    catch (IOException)
                    {
                        // another load took the lock the moment it was released: theirs now
                    }
                }
            }
        }

        /// <summary>Settings logged, the server folders present, the mapping cache copied (never the live file).</summary>
        private static bool Prepare(BulkSettings bulk, Config cfg, Logger log, string run)
        {
            LogConfig(bulk, cfg, log);
            if (new[] { cfg.NormalizedRoot, cfg.QuarantineRoot, cfg.ArchiveRoot, cfg.ArchiveRejectRoot }.All(string.IsNullOrWhiteSpace))
            {
                log.Log("STOPPED : none of normalizedRoot, quarantineRoot, archiveRoot, archiveRejectRoot is set. A file's client and feed are " +
                        "read from its path below these folders; without them every file is unresolved. Copy them from the server's normalizer.conf.");
                return false;
            }

            string copy = Path.Combine(run, "stage_folder_mapping.csv");
            if (!string.IsNullOrWhiteSpace(cfg.StageFolderMappingPath) && File.Exists(cfg.StageFolderMappingPath) &&
                !string.Equals(Path.GetFullPath(cfg.StageFolderMappingPath), Path.GetFullPath(copy), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(cfg.StageFolderMappingPath, copy, true);
                log.Log("STAGE MAPPING : planning from a copy of " + cfg.StageFolderMappingPath + " (MANUAL rows included).");
            }
            else if (!File.Exists(copy))
            {
                log.Log("STAGE MAPPING : no ShareNormalizer cache file found (stageFolderMappingPath); every client/feed is looked up in CFG_ENABLE.");
            }

            cfg.StageFolderMappingPath = copy;
            return true;
        }

        private static bool SameDatabase(BulkSettings bulk, Db db, Logger log)
        {
            if (bulk.ExpectDatabase.Length > 0 && !string.Equals(bulk.ExpectDatabase, db.Database, StringComparison.OrdinalIgnoreCase))
            {
                log.Log("STOPPED : the conf points at " + db.Database + " but bulkExpectDatabase is " + bulk.ExpectDatabase + ".");
                return false;
            }

            return true;
        }

        /// <summary>A FOR_A_PERSON reason that is about the file's own content (it fails the same way whatever is fixed in the
        /// feed's setup), so bulkResumeRetryPerson never tries it again.</summary>
        internal static bool OwnContent(string reason)
        {
            string r = reason ?? "";
            return Loader.FileShape(r) || r.IndexOf("LANDING_ROWS_SKIPPED", StringComparison.Ordinal) >= 0 ||
                   r.IndexOf("EXCEL_CONVERT_FAILED", StringComparison.Ordinal) >= 0 || r.IndexOf("not on the landing stage", StringComparison.Ordinal) >= 0;
        }

        /// <summary>The plan (read only) and its files, with the summary lines in the log.</summary>
        private static PlanResult BuildPlan(BulkSettings bulk, Config cfg, Logger log, string run, Db db)
        {
            DateTime started = DateTime.Now;
            Scope scope = Scope.Load(bulk.Scope);
            HashSet<string> cleared = null;
            HashSet<string> clearedFeeds = null;
            if (scope.All && bulk.AllMeans == "cleared")
            {
                scope = Eligibility.Apply(db, run, log);
            }
            else if (scope.All && bulk.AllMeans == "cleared-first")
            {
                // 2026-12-28: every client is in scope, and the DQ-cleared clients' files are started first
                cleared = new HashSet<string>(Eligibility.Cleared(db, run, log), StringComparer.OrdinalIgnoreCase);
                clearedFeeds = Eligibility.ClearedFeeds(db);
                log.Log("SCOPE : ALL clients (cleared-first): the " + cleared.Count + " DQ-cleared client(s) above and the " + clearedFeeds.Count +
                        " DQ-clean feed(s) (enable level: its own newest run clean, even when another feed of the client is not) load first, then everything else.");
            }
            else
            {
                log.Log("SCOPE : " + scope.Describe() + (scope.All ? "" : " (" + bulk.Scope + ")") + ".");
                if (!scope.All)
                {
                    log.Log("SCOPE : client column '" + scope.ClientColumn + "', " + (scope.FeedColumn.Length > 0
                        ? "feed column '" + scope.FeedColumn + "' (a row with a feed loads that feed only, an empty cell every feed)"
                        : "no feed column (every feed of each client)") + "; " + scope.ClientCount + " client(s), " + scope.PairCount + " client-feed(s).");
                }
            }

            if (!scope.All && scope.ClientCount <= 50)
            {
                foreach (string line in scope.Lines())
                {
                    log.Log("SCOPE :   " + line);
                }
            }

            PlanResult plan;
            using (Logger naming = new Logger(run, "naming_detail") { FileOnly = true })
            {
                log.Log("NAMING : ShareNormalizer's per-file naming lines go to the naming_detail log in the run folder.");
                plan = new Planner(cfg, bulk, log, db, scope) { NamingLog = naming }.Build();
            }

            if (cleared != null)
            {
                foreach (PlanRow r in plan.Rows)
                {
                    r.Priority = cleared.Contains(r.ClientId) || clearedFeeds.Contains((r.ClientId + "|" + r.Feed).ToUpperInvariant()) ? 0 : 1;
                }

                List<PlanRow> first = plan.Rows.Where(r => r.Decision == Decision.Load && r.Priority == 0).ToList();
                log.Log("PRIORITY : " + first.Count + " file(s) of " + first.Select(r => r.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).Count() +
                        " DQ-cleared client(s) / DQ-clean feeds load first; " + plan.Rows.Count(r => r.Decision == Decision.Load && r.Priority != 0) + " file(s) of other clients after them.");
                foreach (IGrouping<string, PlanRow> g in plan.Rows.Where(r => r.Priority == 0 && r.Decision != Decision.OutOfScope && r.Decision != Decision.Load)
                             .GroupBy(r => r.Decision).OrderByDescending(g => g.Count()))
                {
                    log.Log("PRIORITY : DQ-cleared clients' files NOT loadable now - " + g.Key + " " + g.Count());
                }
            }

            PlanWriter.Write(run, plan, bulk, cfg, scope, db.Database);
            foreach (IGrouping<string, PlanRow> g in plan.Rows.Where(r => r.Decision != Decision.OutOfScope).GroupBy(r => r.Decision).OrderBy(g => g.Key))
            {
                log.Log("PLAN : " + g.Key.PadRight(24) + " " + g.Count() + " file(s)");
            }

            List<PlanRow> shown = plan.Rows.Where(r => r.Decision != Decision.OutOfScope && r.ClientId.Length > 0).ToList();
            foreach (IGrouping<string, PlanRow> c in shown.GroupBy(r => r.ClientId, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                string parts = string.Join(", ", c.GroupBy(r => r.Decision).OrderBy(g => g.Key == Decision.Load ? "" : g.Key).Select(g => g.Key + " " + g.Count()));
                string why = plan.Readiness.WhyNotReady(c.Key);
                log.Log("CLIENT : " + c.Key + " : " + parts + (why != null ? " | not ready: " + why : ""));
            }

            int foreign = plan.Rows.Count(r => r.Decision == Decision.Unresolved && r.Reason.IndexOf("is not under this server", StringComparison.OrdinalIgnoreCase) >= 0);
            if (foreign > 0)
            {
                log.Log("WARNING : " + foreign + " file(s) are not under this server's folders (normalizedRoot, quarantineRoot, archiveRoot, archiveRejectRoot), " +
                        "so their client and feed could not be worked out. On the SFTP server this means a root in bulkloader.conf differs from normalizer.conf.");
            }

            foreach (string missing in plan.UnmatchedScope)
            {
                log.Log("CLIENT : " + missing + " : no File Intake file found for this scope row (check the client and feed spelling, or the client-feed has no file waiting).");
            }

            log.Log("PLAN : merge_keep_every_row flag = " + plan.KeepEveryRowFlag + ".");
            log.Log("PLAN : done in " + (DateTime.Now - started).TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture) + " min.");
            return plan;
        }

        private static void Outputs(string run, Logger log)
        {
            foreach (string f in Directory.GetFiles(run).Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                log.Log("OUTPUT : " + f);
            }
        }

        /// <summary>Every setting the run uses, so the log alone says what it was pointed at. Never the key or a password.</summary>
        private static void LogConfig(BulkSettings bulk, Config cfg, Logger log)
        {
            log.Log("CONFIG : file " + bulk.ConfPath);
            log.Log("CONFIG : database " + cfg.SnowflakeDatabase + " (must be " + (bulk.ExpectDatabase.Length > 0 ? bulk.ExpectDatabase : "anything - bulkExpectDatabase is empty") + "), warehouse " + cfg.SnowflakeWarehouse + ", role " + cfg.SnowflakeRole);
            log.Log("CONFIG : server folders normalized=" + cfg.NormalizedRoot + " quarantine=" + cfg.QuarantineRoot + " archive=" + cfg.ArchiveRoot + " archiveReject=" + cfg.ArchiveRejectRoot);
            log.Log("CONFIG : stage @" + cfg.SnowflakeStage + ", system tokens " + string.Join(",", cfg.SystemTokens ?? new List<string>()));
            log.Log("CONFIG : stage folder mapping " + (cfg.StageFolderMappingEnabled ? "on, cache " + cfg.StageFolderMappingPath + ", when missing: " + cfg.StageFolderMappingMissingAction : "off"));
            log.Log("CONFIG : scope " + bulk.Scope + (string.Equals(bulk.Scope, "ALL", StringComparison.OrdinalIgnoreCase) ? " (" + bulk.AllMeans + ")" : "") +
                    ", output folder " + bulk.OutputRoot + ", max files " + (bulk.MaxFiles == 0 ? "no cap" : bulk.MaxFiles.ToString(CultureInfo.InvariantCulture)) +
                    ", rename-required " + (bulk.IncludeRenameRequired ? "included" : "left out") + ", check files on disk " + (bulk.CheckFiles ? "yes" : "NO"));
            if (string.Equals(bulk.Scope, "ALL", StringComparison.OrdinalIgnoreCase) && bulk.ScopeFile.Trim().Length > 0)
            {
                log.Log("CONFIG : bulkScope=ALL, so bulkScopeFile (" + bulk.ScopeFile + ") is ignored.");
            }

            log.Log("CONFIG : load - approved as '" + bulk.ApprovedBy + "', " + bulk.Workers + " worker(s) (= clients loading at once) x " +
                    bulk.FilesPerClient + " file(s) per client per pipeline call, warehouse " + cfg.SnowflakeWarehouse +
                    (bulk.CreditPriceUsd > 0 ? " ($" + bulk.CreditPriceUsd.ToString("0.00", CultureInfo.InvariantCulture) + " per credit)" : "") +
                    ", cost line every " + bulk.CostEveryMinutes + " min, look every " + bulk.PollSeconds +
                    " s, stuck after " + bulk.StuckMinutes + " min, stop a client after " + bulk.StopClientAfterFailures + " failed file(s), stop the load after " +
                    bulk.StopAfterFailures + "; stage upload with snow.exe " + (string.IsNullOrWhiteSpace(cfg.SnowCliPath) ? "(snowCliPath NOT SET)" : cfg.SnowCliPath) +
                    " connection '" + cfg.SnowConnection + "'");
            log.Log("CONFIG : when every planned file is done - " + (bulk.KeepPlanning ? "plan again and load what is new, until nothing new is found" : "end (bulkKeepPlanning=false)") +
                    "; files left in the pipeline's hands are followed for up to " + bulk.PipelineWaitMinutes + " min without progress (bulkPipelineWaitMinutes)");
            log.Log("CONFIG : while loading - plan again every " + (bulk.ReplanMinutes > 0 ? bulk.ReplanMinutes + " min (bulkReplanMinutes)" : "pass only (bulkReplanMinutes=0)") +
                    "; watchdog budget per pipeline call " + bulk.CallBaseMinutes + " min + " + bulk.CallMinutesPerMb.ToString("0.##", CultureInfo.InvariantCulture) +
                    " min per MB, at most " + bulk.CallMaxMinutes + " min; a file that failed before is tried again when its client's setup changed or after " +
                    (bulk.FailedRetryHours > 0 ? bulk.FailedRetryHours + " h" : "0 h (always)") + " (bulkFailedRetryHours)");
            List<string> ignored = BulkSettings.IgnoredKeys(bulk.ConfPath);
            if (ignored.Count > 0)
            {
                log.Log("CONFIG : " + ignored.Count + " key(s) in the file are NOT used by BulkLoader and were ignored: " + string.Join(", ", ignored));
            }
        }

        /// <summary>
        /// 2026-12-28 Task Scheduler entry point. One line per start goes to scheduled.log in bulkOutputRoot. When a load is
        /// still running (bulkloader.load.lock held) nothing is started - the running load already plans again every
        /// bulkReplanMinutes and picks up newly cleared clients itself. Otherwise the newest unfinished load is continued (it
        /// plans again for new files, bulkResumeAddNew) or a new one starts. Exit code 0 also when there was nothing to do.
        /// </summary>
        private static int Scheduled(string conf)
        {
            BulkSettings bulk;
            try
            {
                bulk = BulkSettings.Load(conf);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Config error: " + ex.Message);
                return 2;
            }

            Directory.CreateDirectory(bulk.OutputRoot);
            string note = Path.Combine(bulk.OutputRoot, "scheduled.log");
            Action<string> say = m =>
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + m;
                Console.WriteLine(line);
                try
                {
                    File.AppendAllText(note, line + Environment.NewLine);
                }
                catch (IOException)
                {
                    // the note is a convenience; the run folder's own log has everything
                }
            };

            string lockPath = Path.Combine(bulk.OutputRoot, "bulkloader.load.lock");
            try
            {
                using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    // free: no load is running
                }
            }
            catch (IOException)
            {
                string who = "";
                try
                {
                    who = File.ReadAllText(lockPath);
                }
                catch (IOException)
                {
                    // held exclusively: its text cannot be read, which is expected
                }

                say("SCHEDULED : a load is still running (" + (who.Length > 0 ? who : lockPath + " is held") + "); it keeps planning every " +
                    bulk.ReplanMinutes + " min by itself, so nothing is started now.");
                return 0;
            }

            say("SCHEDULED : starting (scope " + bulk.Scope + (string.Equals(bulk.Scope, "ALL", StringComparison.OrdinalIgnoreCase) ? " " + bulk.AllMeans : "") +
                ", database " + bulk.ExpectDatabase + ").");
            int rc = Auto(conf);
            say("SCHEDULED : finished with exit code " + rc + " (0 = done, 1 = some files need a person or failed - see the run's report, 2 = stopped by a guard).");
            return rc;
        }

        /// <summary>
        /// Double-click: the newest earlier load (a "_load" run folder) that still has files waiting or in flight is
        /// continued (--resume); otherwise a new load starts. Confirmation = bulkExpectDatabase (required here).
        /// </summary>
        private static int Auto(string conf)
        {
            if (!File.Exists(conf))
            {
                Console.Error.WriteLine("Config not found: " + conf + " (put bulkloader.conf beside BulkLoader.exe).");
                return 2;
            }

            BulkSettings bulk;
            try
            {
                bulk = BulkSettings.Load(conf);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Config error: " + ex.Message);
                return 2;
            }

            if (bulk.ExpectDatabase.Trim().Length == 0)
            {
                Console.Error.WriteLine("bulkExpectDatabase is empty: set it (e.g. MEDUIT_MDM) - a double-click load writes to that database only.");
                return 2;
            }

            string resume = null;
            if (Directory.Exists(bulk.OutputRoot))
            {
                foreach (string dir in Directory.GetDirectories(bulk.OutputRoot, "*_load").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string state = Path.Combine(dir, Loader.StateFile);
                    if (!File.Exists(state))
                    {
                        continue;
                    }

                    List<LoadItem> items = Loader.Load(dir);
                    if (items.Any(i => i.State == LoadState.Waiting || i.InFlight))
                    {
                        resume = dir;
                    }

                    break; // only the newest load is ever continued
                }
            }

            Console.WriteLine(resume != null
                ? "BulkLoader: continuing the unfinished load in " + resume
                : "BulkLoader: starting a new load (scope " + bulk.Scope + ") into " + bulk.ExpectDatabase);
            List<string> a = new List<string> { "load", "--config", conf, "--execute", "--confirm", bulk.ExpectDatabase };
            if (resume != null)
            {
                a.Add("--resume");
                a.Add(resume);
            }

            return Main(a.ToArray());
        }

        /// <summary>Offline rehearsal of the lanes scheduler on a checkpoint's files (no database): simulate-lanes --state
        /// load_state.csv [--workers n] [--land n] [--merge n] [--dq n] [--odd n] [--t-LAND s] [--t-STAGE s] ...</summary>
        private static int SimulateLanes(string[] args)
        {
            BulkSettings b = new BulkSettings();
            Func<string, int, int> n = (k, d) => Arg(args, k) != null ? int.Parse(Arg(args, k), CultureInfo.InvariantCulture) : d;
            b.Workers = n("--workers", 16);
            b.LandLanes = n("--land", b.LandLanes);
            b.MergeBatch = n("--merge", b.MergeBatch);
            b.StagePrivate = n("--private", 1) == 1;
            b.DqLanes = n("--dq", b.DqLanes);
            b.PrepareAhead = n("--ahead", b.PrepareAhead);
            Dictionary<string, double> secs = new Dictionary<string, double>
            {
                // PROD 2026-12-12 per-step timings (AUD_PIPELINE_TIMER): column map ~38 s (skipped by the template), landing ~1 s,
                // staging ~8 s, a feed merge ~30 s per entity, the four DQ gates ~45 s; plus call overhead
                { "PREPARE", 10 }, { "LAND", 45 }, { "PSTAGE", 15 }, { "FULL", 150 }, { "STAGE", 20 }, { "MERGE", 60 }, { "PUBLISH", 5 }, { "CLOSE", 3 },
                { "DQ", 45 }, { "UNSTAGE", 3 }
            };
            foreach (string k in secs.Keys.ToList())
            {
                if (Arg(args, "--t-" + k) != null)
                {
                    secs[k] = double.Parse(Arg(args, "--t-" + k), CultureInfo.InvariantCulture);
                }
            }

            List<LoadItem> items = Loader.Load(Path.GetDirectoryName(Path.GetFullPath(Arg(args, "--state"))));
            return Loader.Simulate(b, items, secs, Console.WriteLine, n("--odd", 0));
        }

        /// <summary>Diagnostics only (2026-12-28): proves the watchdog's cancel reaches Snowflake - runs SELECT SYSTEM$WAIT(--wait
        /// seconds) through the same CallWatched path and cancels it after --cut seconds. Changes nothing.</summary>
        private static int ProbeWatchdog(string conf, string[] args)
        {
            Config cfg = ConfigLoader.Load(new[] { "--config", conf });
            int wait = int.Parse(Arg(args, "--wait") ?? "120", CultureInfo.InvariantCulture);
            int cut = int.Parse(Arg(args, "--cut") ?? "10", CultureInfo.InvariantCulture);
            using (Logger log = new Logger(Path.GetTempPath(), "probe_watchdog"))
            using (Db db = new Db(cfg, log, readOnly: false))
            {
                System.Data.IDbCommand running = null;
                System.Threading.Timer t = new System.Threading.Timer(_ =>
                {
                    Console.WriteLine("PROBE: cancelling after " + cut + " s");
                    if (running != null)
                    {
                        running.Cancel();
                    }
                }, null, cut * 1000, System.Threading.Timeout.Infinite);
                DateTime start = DateTime.Now;
                try
                {
                    string r = db.CallWatched("SELECT SYSTEM$WAIT(?)", c => running = c, wait);
                    Console.WriteLine("PROBE: the call returned '" + r + "' after " + Math.Round((DateTime.Now - start).TotalSeconds) + " s - NOT cancelled");
                    return 1;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("PROBE: the call ended after " + Math.Round((DateTime.Now - start).TotalSeconds) + " s with " + ex.GetType().Name + ": " +
                                      (ex.Message ?? "").Split('\n')[0]);
                    return 0;
                }
                finally
                {
                    t.Dispose();
                }
            }
        }

        /// <summary>Diagnostics only: the upload path for one local file with snow.exe replaced by a harmless program, so nothing
        /// reaches the stage; prints the full exception.</summary>
        private static int ProbeUpload(string conf, string[] args)
        {
            Config cfg = ConfigLoader.Load(new[] { "--config", conf });
            UploadDefaults(cfg);
            cfg.SnowCliPath = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\where.exe");
            using (Logger log = new Logger(Path.GetTempPath(), "probe"))
            using (Meduit.ShareNormalizer.Snowflake.Services.StageUploadService svc =
                   new Meduit.ShareNormalizer.Snowflake.Services.StageUploadService(cfg, log, new Meduit.ShareNormalizer.Snowflake.Infrastructure.WorkflowRuntimeStatistics()))
            {
                Meduit.ShareNormalizer.Snowflake.Models.StageUploadJob job = new Meduit.ShareNormalizer.Snowflake.Models.StageUploadJob
                {
                    DetailId = long.Parse(Arg(args, "--detail"), CultureInfo.InvariantCulture),
                    FolderId = long.Parse(Arg(args, "--folder"), CultureInfo.InvariantCulture),
                    CurrentPath = Arg(args, "--file"),
                    CurrentFileName = Path.GetFileName(Arg(args, "--file"))
                };
                try
                {
                    svc.BulkUpload(job, Arg(args, "--expect"));
                    Console.WriteLine("PROBE: no exception");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("PROBE EXCEPTION: " + ex);
                }
            }

            return 0;
        }

        /// <summary>
        /// The upload's retry settings default to 0 in ShareNormalizer's Config when the conf leaves them out, and with 0
        /// attempts its RetryPolicy never runs the PUT and throws a NullReferenceException (PROD 2026-12-11: every upload
        /// of the first load failed that way). The server's normalizer.conf sets 3 / 2000 / true: the same here.
        /// </summary>
        private static void UploadDefaults(Config cfg)
        {
            if (cfg.RetryMaxAttempts < 1)
            {
                cfg.RetryMaxAttempts = 3;
            }

            if (cfg.RetryDelayMilliseconds < 1)
            {
                cfg.RetryDelayMilliseconds = 2000;
                cfg.RetryUseExponentialBackoff = true;
            }
        }

        private static string Arg(string[] args, string name)
        {
            int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
