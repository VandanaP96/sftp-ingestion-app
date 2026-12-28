using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// The bulk keys of bulkloader.conf. The same file also carries every ShareNormalizer key (Snowflake connection,
    /// roots, systemTokens, stageFolderMapping...), read by ShareNormalizer's own ConfigLoader, so one file points the
    /// tool at a database and the server's folders; ConfigLoader ignores the bulk* keys and this class ignores the rest.
    /// </summary>
    internal sealed class BulkSettings
    {
        /// <summary>ALL, or the path of an .xlsx / .csv with a client column ('Client ID' / CLIENT_ID) and an optional feed column ('Enable' / FEED_NAME).</summary>
        public string Scope = "ALL";

        /// <summary>Folder the run folders (plan, logs, report) are written under.</summary>
        public string OutputRoot = "";

        /// <summary>Rename-required files are loaded, dated from their year_month folder (D5).</summary>
        public bool IncludeRenameRequired = true;

        /// <summary>Number of parallel lanes the plan spreads the client-feeds over.</summary>
        public int Lanes = 16;

        /// <summary>0 = no cap; otherwise at most this many files are planned for loading (for the staged roll-out, D8).</summary>
        public int MaxFiles;

        /// <summary>The DB the tool must be pointed at; the tool refuses to run when snowflakeDatabase differs (guards a wrong conf).</summary>
        public string ExpectDatabase = "";

        /// <summary>The plan checks each file exists at its CURRENT_PATH (true on the SFTP server; false only to rehearse elsewhere).</summary>
        public bool CheckFiles = true;

        public string ConfPath = "";

        // ---- ALL scope and the load command ----------------------------------------------------------------------

        /// <summary>What bulkScope=ALL covers: cleared (closed and DQ-clean clients, the default), every, or cleared-first
        /// (2026-12-28: every client, the DQ-cleared clients' files started before any other client's).</summary>
        public string AllMeans = "cleared";

        /// <summary>The person the approvals are written as (APPROVED_BY / UPDATED_BY): required to execute.</summary>
        public string ApprovedBy = "";

        /// <summary>bulkScope=FILE: the .xlsx / .csv listing the clients ('Client ID' / CLIENT_ID, optional 'Enable' / FEED_NAME).</summary>
        public string ScopeFile = "";

        /// <summary>Parallel workers: each takes the next client that has files waiting (the biggest first), loads up to
        /// bulkFilesPerClient of its files in one pipeline call through its own Snowflake session, then takes the next client.</summary>
        public int Workers = 16;

        /// <summary>Clients one worker hands the pipeline per SP_BATCH_PROCESS call.</summary>
        public int BatchSize = 10;

        /// <summary>Files of ONE client in the same call, oldest first (the pipeline stages each whole under its own run, then
        /// one keep-every-row merge per feed where the oldest file wins a shared key). 1 = one file per client per call.</summary>
        public int FilesPerClient = 5;

        /// <summary>The warehouse the load's sessions (and so the pipeline procedures they call) run on.</summary>
        public string Warehouse = "";

        /// <summary>Price of one Snowflake credit in USD, for the cost lines of the log and report (0 = credits only).</summary>
        public double CreditPriceUsd;

        /// <summary>Minutes between two COST lines in the log (credits used so far, credits per hour, per 1,000 files).</summary>
        public int CostEveryMinutes = 15;

        /// <summary>pause (default) = when the pipeline sends a client's files to its one-at-a-time exception path, the client's
        /// other files are not started (they would queue for days in the task graph every PROD file shares); continue = keep
        /// feeding them.</summary>
        public string SlowPathClients = "pause";

        /// <summary>Seconds between two looks at the files in flight.</summary>
        public int PollSeconds = 30;

        /// <summary>A file that fails for a passing reason is tried again this many times before it is rolled back.</summary>
        public int MaxRetries = 2;

        /// <summary>A file with no progress for this long is marked STUCK (left as it is, its feed stops).</summary>
        public int StuckMinutes = 120;


        /// <summary>This many files failed, rolled back or stuck in one load: no new approvals (in-flight files finish).</summary>
        public int StopAfterFailures = 5;

        /// <summary>A client with this many failed files in one load is stopped (its other files are not started).</summary>
        public int StopClientAfterFailures = 2;

        // ---- the lanes engine (DEX.SP_BULK_PROCESS) ------------------------------------------------------------------

        /// <summary>lanes (default) = one client's files load side by side through DEX.SP_BULK_PROCESS: many landing
        /// lanes, one staging/merge lane per client (oldest file first), DQ gates off the critical path. batch = the
        /// earlier engine (DEX.SP_BATCH_PROCESS, one file after another per client); only when SP_BULK_PROCESS is absent.</summary>
        public string Engine = "lanes";

        /// <summary>Files of ONE client landing (and staging into their own private table) at the same time (lanes engine).</summary>
        public int LandLanes = 8;

        /// <summary>Staged files of one feed merged together in one call (lanes engine). Order is not required: any staged
        /// files of the feed go together, oldest first inside the call; each file's rows go in whole, by one statement.</summary>
        public int MergeBatch = 25;

        /// <summary>A staged file waits at most this long for its feed's merge batch to fill up (lanes engine).</summary>
        public int MergeWaitSeconds = 120;

        /// <summary>true (default): each landed file is staged at once, in the same call, into its own private copy of the
        /// STG2 table, so many files of one client stage side by side; the merge publishes it first. false: one file at a
        /// time per client stages into the real STG2 (the earlier, slower way).</summary>
        public bool StagePrivate = true;

        /// <summary>Lanes running the DQ gates of loaded files while files are still loading (all lanes once loading is done).
        /// 0 = a quarter of bulkWorkers (at least 3).</summary>
        public int DqLanes = 0;

        public int DqLanesEffective { get { return DqLanes > 0 ? DqLanes : Math.Max(3, Workers / 4); } }

        /// <summary>Files per client uploaded ahead of the landing lanes (held, nothing processes them until landed).</summary>
        public int PrepareAhead = 8;

        /// <summary>person (default) = a file the fast path cannot load (mapping not confirmed for its columns, enable not
        /// resolved, FACS layout not confirmed) is backed out and listed for a person; its feed goes on. pipeline = hand it
        /// to the pipeline's one-at-a-time exception path (its feed waits until it is done).</summary>
        public string ExceptionFiles = "person";

        /// <summary>This many files IN A ROW of one feed needing a person: the feed's remaining files are moved to the end of
        /// the queue (lanes engine; nothing is skipped or held) - every other file goes first. Batch engine: the feed is paused.</summary>
        public int FeedPauseAfter = 3;

        /// <summary>2026-12-23: the same setup error from this many different clients is the pipeline itself (a broken
        /// deploy), not one feed: the load stops.</summary>
        public int SameErrorClients = 8;

        /// <summary>2026-12-23: true = a resumed load also plans again (bulkScope, today's eligibility) and adds every file
        /// in scope that its checkpoint does not hold yet - clients cleared, and files arrived, since the load started.</summary>
        public bool ResumeAddNew = true;

        /// <summary>2026-12-23: true = a resumed load also tries again the files listed FOR_A_PERSON because of their feed's
        /// setup (mapping, merge key, date format...) - set it once the team has fixed them. Files whose own content does
        /// not fit (layout changed, quoting, too many columns, rows skipped) are never retried by it.</summary>
        public bool ResumeRetryPerson = false;

        /// <summary>2026-12-23: this many lanes run DQ on loaded files before any new loading work (0 = DQ only on lanes with
        /// nothing else to do, as before). About 2 minutes per file; each DQ lane covers ~30 files an hour.</summary>
        public int DqReservedLanes = 0;

        /// <summary>Seconds between two looks at the files in the pipeline's hands while nothing is moving (the look is
        /// every bulkPollSeconds while files move).</summary>
        public int IdlePollSeconds = 300;

        /// <summary>Team first (2026-12-18): while files the team approved in File Intake are waiting for the pipeline (a PENDING
        /// run on the one-at-a-time FILE_RECEIVE path, or an approved file not uploaded yet), no new bulk file is started; the bulk
        /// files already under way go on. The load continues by itself once the team's files are through.</summary>
        public bool TeamFirst = true;

        /// <summary>Seconds between two looks at the team's queue.</summary>
        public int TeamFirstCheckSeconds = 60;

        /// <summary>The team queue not moving for this many minutes (same oldest run, same counts) releases the hold, so a run
        /// that is stuck for another reason never stops the bulk load for good; the hold comes back when the queue moves.</summary>
        public int TeamFirstStallMinutes = 90;

        /// <summary>2026-12-26: once nothing else can move, the files left in the pipeline's hands (a HITL ticket, its exception
        /// path) are followed for at most this many minutes without progress; then the load ends and lists them. They finish in
        /// the pipeline by themselves once someone acts, and the next double-click follows them again.</summary>
        public int PipelineWaitMinutes = 60;

        /// <summary>2026-12-26: true = when a load has done every file it planned, it plans again at once and loads what is new
        /// (files approved, renamed, cleared or arrived meanwhile), until a plan finds nothing new. One double-click then loads
        /// everything loadable in scope; it never takes a file it has already tried in this load.</summary>
        public bool KeepPlanning = true;

        /// <summary>2026-12-28 watchdog: a pipeline call may run for bulkCallBaseMinutes + bulkCallMinutesPerMb per MB of its
        /// files (capped at bulkCallMaxMinutes). A call over that budget is cut, its files are backed out to File Intake and
        /// tried again by a later run (once; a second cut lists the file for a person). A big file gets the time its size
        /// needs; a small file that sits for hours is not allowed to hold a lane.</summary>
        public int CallBaseMinutes = 45;

        public double CallMinutesPerMb = 2;

        public int CallMaxMinutes = 600;

        /// <summary>2026-12-28: a file whose earlier load failed (File Intake FAILED) is approved again only when its client's
        /// setup (mapping, enable, catalog) changed since that failure, or bulkFailedRetryHours have passed; a failure in the
        /// file's own content is never retried by itself. 0 = always try again (as before).</summary>
        public int FailedRetryHours = 72;

        /// <summary>2026-12-28: while a load runs, plan again every this many minutes and add the files that became loadable
        /// (a client cleared, a mapping confirmed, a file arrived). Before, a load only planned again once EVERY file of the
        /// pass was done, so one slow client (MCD1_PRIME_HB_EPIC, 27 Dec) kept 10,000+ loadable files of 96 DQ-free clients
        /// waiting for a day. 0 = only between passes, as before.</summary>
        public int ReplanMinutes = 60;

        /// <summary>Every key BulkLoader reads (its own bulk* keys and the ShareNormalizer keys its plan uses). Any
        /// other key in bulkloader.conf is ignored and named in the log, so a pasted normalizer.conf is called out.</summary>
        public static readonly string[] UsedKeys =
        {
            // Snowflake connection (read by ShareNormalizer's connection code)
            "snowflakeAccount", "snowflakeHost", "snowflakeUser", "snowflakeRole", "snowflakeWarehouse",
            "snowflakeAuthenticator", "snowflakePrivateKeyFile", "snowflakeDatabase", "snowflakeSchema",
            "snowflakeCommandTimeoutSeconds", "snowflakeEnabled",
            // file naming (ShareNormalizer's stage-name code)
            "snowflakeStage", "systemTokens", "stageFolderMappingEnabled", "stageFolderMappingMissingAction",
            "stageFolderMappingPath",
            // the server's folders: a file's client and feed are read from its path below one of these
            "normalizedRoot", "quarantineRoot", "archiveRoot", "archiveRejectRoot",
            // File Intake table names (defaults are right; only set when the tables were renamed)
            "headerTable", "folderTable", "detailTable",
            // BulkLoader
            "bulkScope", "bulkOutputRoot", "bulkExpectDatabase", "bulkLanes", "bulkIncludeRenameRequired",
            "bulkMaxFiles", "bulkCheckFiles", "bulkAllMeans", "bulkApprovedBy", "bulkPollSeconds",
            "bulkMaxRetries", "bulkStuckMinutes", "bulkStopAfterFailures", "bulkScopeFile", "bulkWorkers", "bulkBatchSize",
            "bulkWarehouse", "bulkStopClientAfterFailures", "bulkFilesPerClient", "bulkCreditPriceUsd", "bulkCostEveryMinutes", "bulkSlowPathClients",
            "bulkEngine", "bulkLandLanes", "bulkMergeBatch", "bulkDqLanes", "bulkPrepareAhead", "bulkExceptionFiles", "bulkFeedPauseAfter",
            "bulkIdlePollSeconds", "bulkMergeWaitSeconds", "bulkStagePrivate", "bulkTeamFirst", "bulkTeamFirstCheckSeconds", "bulkTeamFirstStallMinutes",
            "bulkSameErrorClients", "bulkResumeAddNew", "bulkResumeRetryPerson", "bulkDqReservedLanes", "bulkPipelineWaitMinutes", "bulkKeepPlanning",
            "bulkCallBaseMinutes", "bulkCallMinutesPerMb", "bulkCallMaxMinutes", "bulkFailedRetryHours", "bulkReplanMinutes",
            // the stage upload (ShareNormalizer's snow.exe PUT, as on this server)
            "snowCliPath", "snowConnection", "snowCliTimeoutSeconds", "maxSnowCliProcesses", "stageUploadThreads",
            "RetryMaxAttempts", "RetryDelayMilliseconds", "RetryUseExponentialBackoff",
        };

        /// <summary>Keys present in the conf that BulkLoader does not read.</summary>
        public static List<string> IgnoredKeys(string confPath)
        {
            HashSet<string> used = new HashSet<string>(UsedKeys, StringComparer.OrdinalIgnoreCase);
            List<string> ignored = new List<string>();
            foreach (string raw in File.ReadAllLines(confPath))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || eq <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, eq).Trim();
                if (!used.Contains(key) && !ignored.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    ignored.Add(key);
                }
            }

            return ignored;
        }

        public static BulkSettings Load(string confPath)
        {
            BulkSettings s = new BulkSettings { ConfPath = Path.GetFullPath(confPath) };
            Dictionary<string, string> kv = Read(confPath);
            string v;
            if (kv.TryGetValue("bulkscope", out v) && v.Length > 0) s.Scope = v;
            if (kv.TryGetValue("bulkscopefile", out v)) s.ScopeFile = v;
            if (kv.TryGetValue("bulkoutputroot", out v)) s.OutputRoot = v;
            if (kv.TryGetValue("bulkincluderenamerequired", out v)) s.IncludeRenameRequired = Bool(v, "bulkIncludeRenameRequired");
            if (kv.TryGetValue("bulklanes", out v)) s.Lanes = Int(v, "bulkLanes", 1, 128);
            if (kv.TryGetValue("bulkmaxfiles", out v)) s.MaxFiles = Int(v, "bulkMaxFiles", 0, int.MaxValue);
            if (kv.TryGetValue("bulkexpectdatabase", out v)) s.ExpectDatabase = v;
            if (kv.TryGetValue("bulkcheckfiles", out v)) s.CheckFiles = Bool(v, "bulkCheckFiles");
            if (kv.TryGetValue("bulkallmeans", out v) && v.Length > 0)
            {
                s.AllMeans = v.ToLowerInvariant();
                if (s.AllMeans != "cleared" && s.AllMeans != "every" && s.AllMeans != "cleared-first")
                {
                    throw new InvalidOperationException("bulkAllMeans must be cleared, cleared-first or every (it is '" + v + "').");
                }
            }

            if (kv.TryGetValue("bulkapprovedby", out v)) s.ApprovedBy = v;
            if (kv.TryGetValue("bulkworkers", out v)) s.Workers = Int(v, "bulkWorkers", 1, 64);
            if (kv.TryGetValue("bulkbatchsize", out v)) s.BatchSize = Int(v, "bulkBatchSize", 1, 50);
            if (kv.TryGetValue("bulkfilesperclient", out v)) s.FilesPerClient = Int(v, "bulkFilesPerClient", 1, 50);
            if (kv.TryGetValue("bulkwarehouse", out v)) s.Warehouse = v;
            if (kv.TryGetValue("bulkslowpathclients", out v) && v.Trim().Length > 0)
            {
                s.SlowPathClients = v.Trim().ToLowerInvariant();
                if (s.SlowPathClients != "pause" && s.SlowPathClients != "continue")
                {
                    throw new InvalidOperationException("bulkSlowPathClients must be pause or continue (it is '" + v + "').");
                }
            }

            if (kv.TryGetValue("bulkcosteveryminutes", out v)) s.CostEveryMinutes = Int(v, "bulkCostEveryMinutes", 1, 1440);
            if (kv.TryGetValue("bulkcreditpriceusd", out v) && v.Trim().Length > 0)
            {
                double price;
                if (!double.TryParse(v.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out price) || price < 0)
                {
                    throw new InvalidOperationException("bulkCreditPriceUsd must be a number like 3.00 (it is '" + v + "').");
                }

                s.CreditPriceUsd = price;
            }
            if (kv.TryGetValue("bulkstopclientafterfailures", out v)) s.StopClientAfterFailures = Int(v, "bulkStopClientAfterFailures", 1, 1000);
            if (kv.TryGetValue("bulkpollseconds", out v)) s.PollSeconds = Int(v, "bulkPollSeconds", 5, 600);
            if (kv.TryGetValue("bulkmaxretries", out v)) s.MaxRetries = Int(v, "bulkMaxRetries", 0, 5);
            if (kv.TryGetValue("bulkstuckminutes", out v)) s.StuckMinutes = Int(v, "bulkStuckMinutes", 10, 1440);
            if (kv.TryGetValue("bulkstopafterfailures", out v)) s.StopAfterFailures = Int(v, "bulkStopAfterFailures", 1, 10000);
            if (kv.TryGetValue("bulkengine", out v) && v.Trim().Length > 0) s.Engine = OneOf(v, "bulkEngine", "lanes", "batch");
            if (kv.TryGetValue("bulklandlanes", out v)) s.LandLanes = Int(v, "bulkLandLanes", 1, 32);
            if (kv.TryGetValue("bulkmergebatch", out v)) s.MergeBatch = Int(v, "bulkMergeBatch", 1, 100);
            if (kv.TryGetValue("bulkdqlanes", out v)) s.DqLanes = Int(v, "bulkDqLanes", 0, 32);
            if (kv.TryGetValue("bulkprepareahead", out v)) s.PrepareAhead = Int(v, "bulkPrepareAhead", 1, 50);
            if (kv.TryGetValue("bulkexceptionfiles", out v) && v.Trim().Length > 0) s.ExceptionFiles = OneOf(v, "bulkExceptionFiles", "person", "pipeline");
            if (kv.TryGetValue("bulkfeedpauseafter", out v)) s.FeedPauseAfter = Int(v, "bulkFeedPauseAfter", 1, 100);
            if (kv.TryGetValue("bulkidlepollseconds", out v)) s.IdlePollSeconds = Int(v, "bulkIdlePollSeconds", 30, 3600);
            if (kv.TryGetValue("bulkmergewaitseconds", out v)) s.MergeWaitSeconds = Int(v, "bulkMergeWaitSeconds", 10, 3600);
            if (kv.TryGetValue("bulkstageprivate", out v) && v.Trim().Length > 0) s.StagePrivate = OneOf(v, "bulkStagePrivate", "true", "false") == "true";
            if (kv.TryGetValue("bulkteamfirst", out v) && v.Trim().Length > 0) s.TeamFirst = OneOf(v, "bulkTeamFirst", "true", "false") == "true";
            if (kv.TryGetValue("bulkteamfirstcheckseconds", out v)) s.TeamFirstCheckSeconds = Int(v, "bulkTeamFirstCheckSeconds", 15, 3600);
            if (kv.TryGetValue("bulkteamfirststallminutes", out v)) s.TeamFirstStallMinutes = Int(v, "bulkTeamFirstStallMinutes", 10, 1440);
            if (kv.TryGetValue("bulksameerrorclients", out v)) s.SameErrorClients = Int(v, "bulkSameErrorClients", 2, 1000);
            if (kv.TryGetValue("bulkdqreservedlanes", out v)) s.DqReservedLanes = Int(v, "bulkDqReservedLanes", 0, 16);
            if (kv.TryGetValue("bulkresumeaddnew", out v) && v.Trim().Length > 0) s.ResumeAddNew = OneOf(v, "bulkResumeAddNew", "true", "false") == "true";
            if (kv.TryGetValue("bulkresumeretryperson", out v) && v.Trim().Length > 0) s.ResumeRetryPerson = OneOf(v, "bulkResumeRetryPerson", "true", "false") == "true";
            if (kv.TryGetValue("bulkpipelinewaitminutes", out v)) s.PipelineWaitMinutes = Int(v, "bulkPipelineWaitMinutes", 5, 1440);
            if (kv.TryGetValue("bulkkeepplanning", out v) && v.Trim().Length > 0) s.KeepPlanning = OneOf(v, "bulkKeepPlanning", "true", "false") == "true";
            if (kv.TryGetValue("bulkcallbaseminutes", out v)) s.CallBaseMinutes = Int(v, "bulkCallBaseMinutes", 10, 1440);
            if (kv.TryGetValue("bulkcallmaxminutes", out v)) s.CallMaxMinutes = Int(v, "bulkCallMaxMinutes", 30, 2880);
            if (kv.TryGetValue("bulkfailedretryhours", out v)) s.FailedRetryHours = Int(v, "bulkFailedRetryHours", 0, 8760);
            if (kv.TryGetValue("bulkreplanminutes", out v)) s.ReplanMinutes = Int(v, "bulkReplanMinutes", 0, 1440);
            if (kv.TryGetValue("bulkcallminutespermb", out v) && v.Trim().Length > 0)
            {
                double m;
                if (!double.TryParse(v.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out m) || m < 0 || m > 60)
                {
                    throw new InvalidOperationException("bulkCallMinutesPerMb must be a number from 0 to 60 (it is '" + v + "').");
                }

                s.CallMinutesPerMb = m;
            }

            if (s.CallMaxMinutes < s.CallBaseMinutes)
            {
                throw new InvalidOperationException("bulkCallMaxMinutes (" + s.CallMaxMinutes + ") must not be below bulkCallBaseMinutes (" + s.CallBaseMinutes + ").");
            }

            if (s.OutputRoot.Length == 0)
            {
                s.OutputRoot = Path.Combine(Path.GetDirectoryName(s.ConfPath) ?? ".", "bulk_runs");
            }

            // forward or back slashes both work: the log writer needs Windows separators (a / path failed to open, 2026-12-11)
            s.OutputRoot = Path.GetFullPath(s.OutputRoot);

            string mode = s.Scope.Trim().ToUpperInvariant();
            if (mode == "ALL")
            {
                s.Scope = "ALL"; // bulkScopeFile, if filled, is ignored (said in the log)
            }
            else
            {
                if (mode == "FILE" || mode == "EXCEL" || mode == "LIST")
                {
                    if (s.ScopeFile.Trim().Length == 0)
                    {
                        throw new InvalidOperationException("bulkScope=" + s.Scope + " needs bulkScopeFile (the .xlsx / .csv with the clients).");
                    }

                    s.Scope = s.ScopeFile.Trim();
                }

                if (!Path.IsPathRooted(s.Scope))
                {
                    s.Scope = Path.Combine(Path.GetDirectoryName(s.ConfPath) ?? ".", s.Scope);
                }
            }

            return s;
        }

        private static Dictionary<string, string> Read(string path)
        {
            Dictionary<string, string> kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                kv[line.Substring(0, eq).Trim().ToLowerInvariant()] = line.Substring(eq + 1).Trim();
            }

            return kv;
        }

        private static string OneOf(string v, string key, params string[] allowed)
        {
            string x = v.Trim().ToLowerInvariant();
            if (Array.IndexOf(allowed, x) < 0)
            {
                throw new InvalidOperationException(key + " must be " + string.Join(" or ", allowed) + " (it is '" + v + "').");
            }

            return x;
        }

        private static bool Bool(string v, string key)
        {
            bool b;
            if (bool.TryParse(v, out b))
            {
                return b;
            }

            throw new InvalidOperationException(key + " must be true or false (it is '" + v + "').");
        }

        private static int Int(string v, string key, int min, int max)
        {
            int i;
            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out i) && i >= min && i <= max)
            {
                return i;
            }

            throw new InvalidOperationException(key + " must be a whole number from " + min + " to " + max + " (it is '" + v + "').");
        }
    }
}
