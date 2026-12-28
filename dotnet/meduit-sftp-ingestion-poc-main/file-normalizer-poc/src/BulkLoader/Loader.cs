using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Meduit.ShareNormalizer;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Services;

namespace Meduit.BulkLoader
{
    /// <summary>One file of a load and where it stands.</summary>
    internal sealed class LoadItem
    {
        public long DetailId;
        public long FolderId;
        public long HeaderId;
        public string ClientId = "";
        public string Feed = "";
        public int Seq;
        public string BusinessDate = "";
        public string FileName = "";
        public string CurrentPath = "";
        public string StageFolder = "";
        public string StageFileName = "";

        /// <summary>Rename-required file: where the loader moves it from Quarantine, under its new name (MMddyyyy of its folder's
        /// 1st of the month in front of the old one). "" once renamed, or when no rename is needed.</summary>
        public string RenameTo = "";

        /// <summary>2026-12-28: File Intake's FILE_SIZE_KB - sizes the watchdog's time budget for a pipeline call.</summary>
        public double SizeKb;

        /// <summary>2026-12-28: 0 = DQ-cleared client, loaded first (bulkAllMeans=cleared-first); 1 = any other.</summary>
        public int Priority = 1;

        /// <summary>2026-12-28: how many times the watchdog cut this file's call for running far longer than its size explains.</summary>
        public int StuckCuts;

        public string OrigFileStatus = "";
        public string OrigApproval = "";
        public string OrigIngestion = "";
        public int Shard = -1;
        public string State = LoadState.Waiting;
        public string RunId = "";
        public string RunStatus = "";
        public long Rows;
        public string Archived = "";
        public string Reason = "";
        public string StartedAt = "";
        public string UpdatedAt = "";
        public double Seconds;
        public DateTime Started = DateTime.MinValue;
        public DateTime LastChange = DateTime.Now;

        /// <summary>Lanes engine: the DQ gates of the loaded file ("" = not yet, DONE).</summary>
        public string Dq = "";

        /// <summary>Lanes engine: tries of the current step that failed for a passing reason.</summary>
        public int Attempts;

        /// <summary>Lanes engine: why the file needs the serial step (FULL), as the pipeline said.</summary>
        public string Need = "";

        /// <summary>Lanes engine: a run an earlier, cut-off pipeline call left half-done, taken over and finished by this
        /// load. Its File Intake row was not claimed by this load, so it is never "put back" from here.</summary>
        public bool Adopted;

        /// <summary>Lanes engine: not before this time (a retry waits a little).</summary>
        public DateTime NotBefore = DateTime.MinValue;

        /// <summary>Lanes engine: when the file became staged and ready to merge (the merge batch waits at most
        /// bulkMergeWaitSeconds for it).</summary>
        public DateTime ReadyAt = DateTime.MinValue;

        public string RelativePath { get { return StageFolder + "/" + StageFileName; } }

        public bool InFlight { get { return LoadState.InFlight.Contains(State); } }

        public bool Terminal { get { return LoadState.Terminal.Contains(State); } }

        public string Order { get { return BusinessDate + "|" + Feed + "|" + Seq.ToString("D6", CultureInfo.InvariantCulture) + "|" + DetailId.ToString("D12", CultureInfo.InvariantCulture); } }
    }

    internal static class LoadState
    {
        public const string Waiting = "WAITING";         // not started
        public const string Claimed = "CLAIMED";         // File Intake row approved + marked BULK_IN_PROGRESS (no other upload takes it)
        public const string Registered = "REGISTERED";   // its pipeline run is registered, held (BULK_QUEUED) until the upload is done
        public const string Staged = "STAGED";           // uploaded to the Landing stage, File Intake updated
        public const string Pending = "PENDING";         // released to the pipeline; its batch call loads it
        public const string Exception = "EXCEPTION";     // the pipeline routed it to its exception path (full task graph); followed to the end
        public const string Held = "HELD";               // its run waits on a HITL ticket
        public const string Loaded = "LOADED";           // run COMPLETE: every row of the file is in MDM
        public const string Failed = "FAILED";           // did not load; nothing of it is in MDM (or see the reason)
        public const string RolledBack = "ROLLED_BACK";  // its run failed and was backed out (SP_ROLLBACK_RUN); file back in File Intake
        public const string Stuck = "STUCK";             // no progress for bulkStuckMinutes, or a clean-up that could not finish: needs a person
        public const string Skipped = "SKIPPED";         // not loaded by this run (reason given)

        // lanes engine (DEX.SP_BULK_PROCESS); STAGED above = uploaded and held (BULK_QUEUED) until a landing lane takes it
        public const string Landed = "LANDED";           // landed into its landing table; next: staged by its client's serial lane
        public const string NeedsFull = "NEEDS_FULL";    // needs the serial step (first file of a column layout, a FACS feed...)
        public const string Ready = "READY";             // staged (STG2); next: merged with its feed, oldest first
        public const string Person = "FOR_A_PERSON";     // a file issue: backed out cleanly (nothing of it in MDM), File Intake has the reason

        public static readonly HashSet<string> InFlight = new HashSet<string> { Claimed, Registered, Staged, Pending, Exception, Held, Landed, NeedsFull, Ready };
        public static readonly HashSet<string> Terminal = new HashSet<string> { Loaded, Failed, RolledBack, Stuck, Skipped, Person };
        public static readonly HashSet<string> Bad = new HashSet<string> { Failed, RolledBack, Stuck };

        /// <summary>What counts toward bulkStopAfterFailures: real failures. A STUCK file waits for a person but says
        /// nothing about the other clients, so it no longer stops the whole load (2026-12-12: 45 files stranded by
        /// cancelled calls would have stopped every client).</summary>
        public static readonly HashSet<string> StopsLoad = new HashSet<string> { Failed, RolledBack };
    }

    /// <summary>
    /// The load. Every file goes through the pipeline's OWN steps - nothing of the pipeline is copied:
    ///   claim    File Intake approval exactly as the app writes it (detail, folder and header counters, activity row),
    ///            plus INGESTION_STATUS BULK_IN_PROGRESS so this server's scheduled stage upload never takes the file too;
    ///   register the pipeline run, as LANDING_REGISTER would (same columns, DEX.UDF_BUSINESS_FILE_DATE), but with its
    ///            FILE_TYPE set and held as BULK_QUEUED - registration then skips the file, and with FILE_TYPE set the
    ///            pipeline's multi-file fast path can take it (registered by LANDING_REGISTER, FILE_TYPE is empty and every
    ///            file falls to the one-at-a-time task graph - why a file takes 15 minutes);
    ///   upload   ShareNormalizer's own stage upload code (same folder, name, PUT and File Intake write-back);
    ///   load     released to PENDING, then DEX.SP_BATCH_PROCESS - the pipeline's set-based load: detect, resolve, config,
    ///            map, land, stage, merge (keep every row), close, DQ gates - called at once instead of waiting for the
    ///            scheduled tasks, on this worker's slice of clients (the pipeline's own client hash);
    ///   finish   the STAGING DQ gate the batch path skips (DEX.SP_DQ_GATE), then ARCHIVE_SWEEP (moves the file to the
    ///            archive stage and writes COMPLETED back to File Intake; ShareNormalizer's archive service then archives
    ///            the server copy, as for every file).
    /// One file per client in flight (each file is landed, staged and merged whole under its own run); many clients at
    /// once across bulkWorkers workers. A file that fails is rolled back (SP_ROLLBACK_RUN + its stage copy moved to
    /// quarantine + File Intake back to NEW/PENDING with the reason); anything undone before release is undone exactly.
    /// </summary>
    internal sealed partial class Loader
    {
        public const string StateFile = "load_state.csv";
        public const string StopFile = "STOP";
        public const string BulkMark = "BULK_IN_PROGRESS";
        public const string Held = "BULK_QUEUED";

        private static readonly string[] StateColumns =
        {
            "DETAIL_ID", "FOLDER_ID", "HEADER_ID", "CLIENT_ID", "FEED", "SEQ", "BUSINESS_DATE", "FILE_NAME", "CURRENT_PATH", "STAGE_FOLDER",
            "STAGE_FILE_NAME", "ORIG_FILE_STATUS", "ORIG_APPROVAL", "ORIG_INGESTION", "SHARD", "STATE", "RUN_ID", "RUN_STATUS", "ROWS",
            "ARCHIVED", "STARTED_AT", "UPDATED_AT", "SECONDS", "REASON", "DQ", "ATTEMPTS", "NEED", "ADOPTED", "RENAME_TO", "SIZE_KB", "PRIORITY", "STUCK_CUTS"
        };

        private readonly BulkSettings _bulk;
        private readonly Config _cfg;
        private readonly Logger _log;
        private readonly Db _db;
        private readonly string _run;
        private readonly bool _execute;
        private readonly List<LoadItem> _items;
        private readonly string _who;
        private readonly object _gate = new object();
        private readonly object _profiling = new object();
        private readonly string _batchTag;
        private DateTime _startedAt = DateTime.Now;
        private int _loadedAtStart;

        /// <summary>Client buckets for the pipeline's own claim filter MOD(ABS(HASH(CLIENT_ID)), n) = shard: with n this large
        /// a bucket holds one client, so a call claims exactly the client it was made for.</summary>
        private const long Buckets = 1048576;

        private readonly HashSet<string> _leased = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<int> _leasedBuckets = new HashSet<int>();
        private readonly Dictionary<string, DateTime> _notBefore = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private CostMeter _cost;
        private readonly HashSet<string> _recoverReported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _paused = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // CLIENT/FEED
        private readonly HashSet<string> _late = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // CLIENT/FEED, lanes: tried after every other file
        private readonly Dictionary<string, int> _oddInARow = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastProgress = DateTime.Now;
        private int _failedInARow;

        // lanes (2026-12-23): the load-wide breaker counts FEEDS that failed since the last loaded file, not files - one
        // feed's ten-file pipeline call failing together is one problem, not ten.
        private readonly HashSet<string> _failedFeeds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _clientFailedInARow = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private bool Lanes { get { return _bulk.Engine == "lanes"; } }
        private volatile bool _finished;
        private volatile bool _stop;
        private string _stopWhy = "";

        /// <summary>True once the load was asked to stop (STOP file, Ctrl+C, a safety breaker): no next pass is planned.</summary>
        public bool Stopped { get { return _stop; } }

        /// <summary>Every file of this load (the checkpoint's list), for the next pass of bulkKeepPlanning.</summary>
        public List<LoadItem> Items { get { return _items; } }

        /// <summary>2026-12-28: plans again (read only, its own connection) and returns the plan's loadable files; set by the
        /// load command, called every bulkReplanMinutes while the load runs (lanes engine).</summary>
        public Func<List<LoadItem>> Replan;

        public Loader(BulkSettings bulk, Config cfg, Logger log, Db db, string runFolder, bool execute, List<LoadItem> items)
        {
            _bulk = bulk;
            _cfg = cfg;
            _log = log;
            _db = db;
            _run = runFolder;
            _execute = execute;
            _items = items;
            _who = bulk.ApprovedBy;
            _batchTag = "BulkLoader " + Path.GetFileName(runFolder);
        }

        // ================================================================================================ the work list

        public static List<LoadItem> FromPlan(PlanResult plan, Logger log)
        {
            List<LoadItem> items = new List<LoadItem>();
            foreach (PlanRow r in plan.Rows.Where(x => x.Decision == Decision.Load))
            {
                LoadItem i = new LoadItem
                {
                    DetailId = r.DetailId, FolderId = r.FolderId, HeaderId = r.HeaderId, ClientId = r.ClientId, Feed = r.Feed, Seq = r.Seq,
                    BusinessDate = r.BusinessDate.HasValue ? r.BusinessDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "",
                    FileName = r.CurrentFileName, CurrentPath = r.CurrentPath, StageFolder = r.StageFolder, StageFileName = r.StageFileName,
                    OrigFileStatus = r.FileStatus, OrigApproval = r.ApprovalStatus, OrigIngestion = r.IngestionStatus, RenameTo = r.RenameTo,
                    SizeKb = r.SizeKb, Priority = r.Priority
                };
                if (r.RenameRequired && r.RenameTo.Length == 0)
                {
                    Skip(i, "rename required and the plan found no name that carries its folder's date: rename it in the app (File Intake's rename step)");
                }
                else if (r.Copies.Length > 0)
                {
                    Skip(i, "a file name route copies it to several clients (" + r.Copies + "): approve it in the app");
                }
                else if (!(r.RenameStatus.Length == 0 || r.RenameStatus == "NOT_REQUIRED" || r.RenameStatus == "COMPLETED") ||
                         !(r.IngestionStatus.Length == 0 || r.IngestionStatus == "NOT_STARTED" || r.IngestionStatus == "FAILED"))
                {
                    Skip(i, "File Intake rename/ingestion status " + r.RenameStatus + "/" + r.IngestionStatus + " is not one a stage upload takes");
                }
                else if (!Regex.IsMatch(i.RelativePath, "^[A-Za-z0-9_./ ()&+,#@=$!-]+$"))
                {
                    Skip(i, "its stage path has characters this loader does not handle: " + i.RelativePath);
                }

                items.Add(i);
            }

            log.Log("LOAD : " + items.Count(i => i.State == LoadState.Waiting) + " file(s) to load for " +
                    items.Where(i => i.State == LoadState.Waiting).Select(i => i.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).Count() +
                    " client(s); " + items.Count(i => i.State == LoadState.Skipped) + " left for a person (reasons in the report).");
            return items;
        }

        private static void Skip(LoadItem i, string why)
        {
            i.State = LoadState.Skipped;
            i.Reason = why;
        }

        // ================================================================================================ guards

        public List<string> Guards(string confirm)
        {
            List<string> no = new List<string>();
            if (_execute && !string.Equals(confirm ?? "", _db.Database, StringComparison.OrdinalIgnoreCase))
            {
                no.Add("--confirm must name the database it writes to (--confirm " + _db.Database + ").");
            }

            if (_execute && _who.Length == 0)
            {
                no.Add("bulkApprovedBy is empty: set it to the person the approvals are written as.");
            }

            // keep-every-row merge: no row of a file is folded
            List<Dictionary<string, object>> keep = _db.Select(
                "SELECT CONFIG_KEY, CONFIG_VALUE FROM " + _db.Dex("CFG_SYSTEM_CONFIG") +
                " WHERE CONFIG_GROUP = 'pipeline' AND (CONFIG_KEY = 'merge_keep_every_row' OR CONFIG_KEY LIKE 'merge_keep_every_row:%')");
            string global = keep.Where(k => k.S("CONFIG_KEY") == "merge_keep_every_row").Select(k => k.S("CONFIG_VALUE")).FirstOrDefault() ?? "true";
            HashSet<string> clients = new HashSet<string>(_items.Select(i => i.ClientId), StringComparer.OrdinalIgnoreCase);
            List<string> offFor = keep.Where(k => k.S("CONFIG_KEY").StartsWith("merge_keep_every_row:", StringComparison.OrdinalIgnoreCase)
                                                  && !Truthy(k.S("CONFIG_VALUE")) && clients.Contains(k.S("CONFIG_KEY").Substring(21)))
                .Select(k => k.S("CONFIG_KEY")).ToList();
            if (!Truthy(global))
            {
                no.Add("the pipeline's keep-every-row merge is switched off (CFG_SYSTEM_CONFIG pipeline/merge_keep_every_row): a load would fold rows.");
            }

            if (offFor.Count > 0)
            {
                no.Add("keep-every-row is switched off for client(s) in scope: " + string.Join(", ", offFor));
            }

            // the pipeline objects the load calls
            List<string> procs = new List<string> { "SP_ROLLBACK_RUN", "SP_DQ_GATE", "SP_STAGE_MOVE", "SP_MDM_MERGE", "SP_RUN_CLOSE" };
            procs.Add(Lanes ? "SP_BULK_PROCESS" : "SP_BATCH_PROCESS");
            if (Lanes && _db.Select("SHOW PROCEDURES LIKE 'SP_BULK_PROCESS' IN SCHEMA " + _db.Database + ".DEX").Count == 0)
            {
                no.Add("the pipeline procedure DEX.SP_BULK_PROCESS (the lanes engine: one client's files side by side) is not in " + _db.Database +
                       ". Deploy it first, or set bulkEngine=batch to load the slow way (one file after another per client).");
                procs.Remove("SP_BULK_PROCESS");
            }

            else if (Lanes && _execute)
            {
                // before any file is touched: the procedure imports its code and can open a transaction (PROBE reads nothing)
                try
                {
                    string probe = _db.Call("CALL " + _db.Dex("SP_BULK_PROCESS") + "('PROBE', '', '')");
                    if (probe.IndexOf("\"OK\"", StringComparison.Ordinal) < 0)
                    {
                        no.Add("DEX.SP_BULK_PROCESS answered its check with " + Short(probe, 300));
                    }
                    else if (probe.IndexOf("\"transactions\": false", StringComparison.Ordinal) >= 0)
                    {
                        _noTransactions = true;
                        _log.Log("LANES : SP_BULK_PROCESS cannot open a transaction (" + Short(probe, 200) + "): every file takes the serial step " +
                                 "(correct, slower).");
                    }
                }
                catch (Exception ex)
                {
                    no.Add("DEX.SP_BULK_PROCESS does not run (" + Short(ex.Message, 300) + "): deploy it again, or set bulkEngine=batch.");
                }
            }

            foreach (string p in procs)
            {
                if (_db.Select("SHOW PROCEDURES LIKE '" + p + "' IN SCHEMA " + _db.Database + ".DEX").Count == 0)
                {
                    no.Add("the pipeline procedure DEX." + p + " is not in " + _db.Database + ".");
                }
            }

            if (_db.Select("SHOW USER FUNCTIONS LIKE 'UDF_BUSINESS_FILE_DATE' IN SCHEMA " + _db.Database + ".DEX").Count == 0)
            {
                no.Add("the pipeline function DEX.UDF_BUSINESS_FILE_DATE is not in " + _db.Database + ".");
            }

            if (_db.Select("SHOW TASKS LIKE 'ARCHIVE_SWEEP' IN SCHEMA " + _db.Database + ".DEX").Count == 0)
            {
                no.Add("the pipeline task DEX.ARCHIVE_SWEEP is not in " + _db.Database + ".");
            }

            // the stage upload's snow.exe (ShareNormalizer PUTs with it)
            if (_execute && (string.IsNullOrWhiteSpace(_cfg.SnowCliPath) || !File.Exists(_cfg.SnowCliPath)))
            {
                no.Add("snowCliPath (snow.exe, as in normalizer.conf) is not set or not found: " + _cfg.SnowCliPath);
            }

            if (_execute && string.IsNullOrWhiteSpace(_cfg.SnowConnection))
            {
                no.Add("snowConnection (the snow.exe connection name, as in normalizer.conf) is not set.");
            }

            if (_items.All(i => i.State != LoadState.Waiting && !i.InFlight))
            {
                no.Add("nothing to load in this scope (see plan_report.xlsx for why each file is left out).");
            }

            return no;
        }

        private static bool Truthy(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            return v == "true" || v == "1" || v == "yes" || v == "on";
        }

        // ================================================================================================ run

        public int Run()
        {
            Shards();
            // the whole work list, said up front: EVERY file of every client in scope, not a first file
            foreach (IGrouping<string, LoadItem> c in _items.GroupBy(i => i.ClientId, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                List<LoadItem> todo = c.Where(i => i.State == LoadState.Waiting).OrderBy(i => i.Order, StringComparer.Ordinal).ToList();
                _log.Log("CLIENT : " + c.Key + " - " + todo.Count + " file(s) to load (ALL of them, oldest business date first" +
                         (todo.Count > 0 ? ": " + todo.First().BusinessDate + " to " + todo.Last().BusinessDate : "") + ", up to " + _bulk.FilesPerClient +
                         " per pipeline call, the next ones as soon as those are in MDM)" +
                         (c.Count(i => i.State == LoadState.Skipped) > 0 ? "; " + c.Count(i => i.State == LoadState.Skipped) + " left for a person (see the report)" : "") +
                         (c.Count(i => i.State == LoadState.Loaded) > 0 ? "; " + c.Count(i => i.State == LoadState.Loaded) + " already loaded" : ""));
            }

            if (!_execute)
            {
                DryRun();
                Save();
                return 0;
            }

            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                RequestStop("Ctrl+C");
            };

            if (Lanes)
            {
                return RunLanes();
            }

            Reconcile();
            Ready();
            ResyncStuck(_db);
            StartBackground();
            Save();
            _startedAt = DateTime.Now;
            _loadedAtStart = Count(LoadState.Loaded);
            int waiting = _items.Count(i => i.State == LoadState.Waiting);
            _log.Log("LOAD : started - " + waiting + " file(s) for " + _items.Where(i => i.State == LoadState.Waiting).Select(i => i.ClientId)
                         .Distinct(StringComparer.OrdinalIgnoreCase).Count() + " client(s), " + _bulk.Workers + " worker(s) = up to " + _bulk.Workers + " clients at once, " + _bulk.FilesPerClient +
                     " file(s) per client per pipeline call, warehouse " + _cfg.SnowflakeWarehouse + ". To stop safely create a file named " + StopFile +
                     " in " + _run + ".");

            _cost = new CostMeter(_db, _log, _cfg.SnowflakeWarehouse, _bulk.CreditPriceUsd, _run);
            _cost.Metered();
            _cost.Sample(0, 0);

            Thread profiler = new Thread(Profiler) { IsBackground = true, Name = "PROFILE" };
            profiler.Start();

            List<Thread> threads = new List<Thread>();
            for (int w = 0; w < _bulk.Workers; w++)
            {
                int n = w;
                Thread t = new Thread(() => Worker(n)) { IsBackground = false, Name = "W" + n.ToString("D2", CultureInfo.InvariantCulture) };
                threads.Add(t);
                t.Start();
            }

            // This thread follows the files no worker holds (exception path, HITL holds, files left PENDING), samples the
            // warehouse every minute and writes the COST line. When the workers are done it keeps following the files still
            // in the pipeline's hands - unless the load was stopped: those then carry on inside the pipeline on their own,
            // and --resume (or the next double-click) follows them.
            DateTime lastStatus = DateTime.Now;
            DateTime lastFollow = DateTime.MinValue;
            DateTime lastSample = DateTime.Now;
            DateTime lastCost = DateTime.Now;
            while (threads.Any(t => t.IsAlive) || (!_stop && _items.Any(i => i.InFlight)))
            {
                Thread.Sleep(5000);
                if (File.Exists(Path.Combine(_run, StopFile)))
                {
                    RequestStop("the " + StopFile + " file");
                }

                lock (_gate)
                {
                    Save();
                }

                if ((DateTime.Now - lastFollow).TotalSeconds >= FollowEvery())
                {
                    FollowUnheld();
                    lastFollow = DateTime.Now;
                }

                if ((DateTime.Now - lastSample).TotalSeconds >= 60)
                {
                    _cost.Sample(Count(LoadState.Loaded), LoadedRows());
                    lastSample = DateTime.Now;
                }

                if ((DateTime.Now - lastCost).TotalMinutes >= _bulk.CostEveryMinutes)
                {
                    _cost.Metered();
                    _log.Log(_cost.Line(Count(LoadState.Loaded), LoadedRows()));
                    lastCost = DateTime.Now;
                }

                if ((DateTime.Now - lastStatus).TotalSeconds >= Math.Max(30, _bulk.PollSeconds))
                {
                    Status();
                    lastStatus = DateTime.Now;
                }
            }

            _finished = true;
            _cost.Sample(Count(LoadState.Loaded), LoadedRows());
            _cost.Metered();
            _log.Log(_cost.Line(Count(LoadState.Loaded), LoadedRows()));
            if (_paused.Count > 0)
            {
                _log.Log("PAUSED : " + _paused.Count + " feed(s) (" + string.Join(", ", _paused) + "): " + _bulk.FeedPauseAfter + " or more of their files in a row " +
                         "could not take the fast path, so their other files were not started. Look at the files listed for a person, then double-click again.");
            }

            foreach (LoadItem i in _items.Where(x => x.State == LoadState.Waiting && _stop))
            {
                i.Reason = "not started: the load was stopped (" + _stopWhy + "); load --resume continues";
            }

            if (_stop && _items.Any(i => i.InFlight))
            {
                _log.Log("STOP : " + _items.Count(i => i.InFlight) + " file(s) are still in the pipeline's hands (exception path, HITL hold or not yet " +
                         "merged); they carry on inside the pipeline on their own. Double-click BulkLoader.exe (or load --resume) to follow them and load the rest.");
            }

            Report();
            return _items.Any(i => LoadState.Bad.Contains(i.State)) ? 1 : 0;
        }

        /// <summary>The plan's readiness rule again at every start and resume (a client's mapping can be un-confirmed, a ticket
        /// opened or a catalog sent back since the plan): a client the pipeline would hold is left for a person, not loaded.</summary>
        private void Ready()
        {
            Readiness r = Readiness.Read(_db);
            foreach (IGrouping<string, LoadItem> c in _items.Where(i => i.State == LoadState.Waiting).GroupBy(i => i.ClientId, StringComparer.OrdinalIgnoreCase).ToList())
            {
                string why = r.WhyNotReady(c.Key);
                if (why == null)
                {
                    continue;
                }

                foreach (LoadItem i in c)
                {
                    i.State = LoadState.Skipped;
                    i.Reason = "not ready now (checked at start): " + why;
                }

                _log.Log("NOT READY : " + c.Key + " - " + c.Count() + " waiting file(s) left for a person: " + why + ". Fix it, then double-click again: they are taken up.");
            }
        }

        /// <summary>
        /// Runs a cut-short pipeline call left half-done (BATCH_CLAIMED untouched, STAGED not merged, merged not closed) are
        /// finished with the pipeline's own procedures - at start (an earlier load, a closed window) and every 15 minutes.
        /// Only runs with no pipeline activity for Recover.QuietMinutes and whose client no worker holds; never fatal.
        /// </summary>
        private void RecoverNow(Db db)
        {
            if (!_execute)
            {
                return;
            }

            try
            {
                HashSet<string> busy;
                lock (_gate)
                {
                    busy = new HashSet<string>(_leased, StringComparer.OrdinalIgnoreCase);
                }

                List<string> cutOff;
                List<string> done = Recover.Sweep(db, _log, busy, _recoverReported, out cutOff);

                // 2026-12-26: runs stranded for Recover.StaleHours with nothing merged are backed out to File Intake (never a client a
                // lane is working on right now)
                HashSet<string> working;
                lock (_gate)
                {
                    working = new HashSet<string>(busy.Concat(_items.Where(x => _busy.Contains(x)).Select(x => x.ClientId)), StringComparer.OrdinalIgnoreCase);
                }

                HashSet<string> backed = new HashSet<string>(Recover.SweepStale(db, _log, working), StringComparer.OrdinalIgnoreCase);
                if (backed.Count > 0)
                {
                    lock (_gate)
                    {
                        foreach (LoadItem i in _items.Where(x => x.RunId.Length > 0 && backed.Contains(x.RunId) && !LoadState.Terminal.Contains(x.State)))
                        {
                            i.State = LoadState.Person;
                            i.Reason = "backed out by the recovery sweep: its run was stranded for " + Recover.StaleHours + " h with nothing merged; File Intake has it pending again";
                            i.LastChange = DateTime.Now;
                        }
                    }
                }
                foreach (string r in cutOff)
                {
                    if (Lanes)
                    {
                        Adopt(db, r);
                    }
                    else if (_recoverReported.Add(r))
                    {
                        _log.Log("RECOVER : run " + r + " was cut off mid-load (nothing merged): the lanes engine takes it over; with bulkEngine=batch it is left for a person.");
                    }
                }

                if (done.Count == 0)
                {
                    return;
                }

                HashSet<string> ids = new HashSet<string>(done, StringComparer.OrdinalIgnoreCase);
                lock (_gate)
                {
                    foreach (LoadItem i in _items.Where(i => ids.Contains(i.RunId) && (i.State == LoadState.Stuck || i.InFlight) && !Lanes))
                    {
                        i.State = LoadState.Pending; // followed on: COMPLETE -> LOADED, PENDING -> the next call takes it
                        i.RunStatus = "";
                        i.Reason = "recovered after a cut-short pipeline call";
                        i.LastChange = DateTime.Now;
                    }
                }

                _log.Log("RECOVER : " + done.Count + " run(s) finished or put back; the load follows them on.");
            }
            catch (Exception ex)
            {
                _log.Log("RECOVER : skipped this time (" + ex.GetType().Name + ": " + Short(ex.Message, 300) + "); tried again in 15 minutes.");
            }
        }

        /// <summary>
        /// The pre-ingestion file profile (SP_DQ_PROFILE_FILE, the per-run graph's DQ_PROFILE_FILE task), on its own thread
        /// and session every 20 seconds while files are released - it profiles every file still on the Landing stage, so the
        /// workers never wait for it and the STAGING gate's FILE_PRE_* checks have their numbers.
        /// </summary>
        private void Profiler()
        {
            try
            {
                using (Db db = new Db(_cfg, _log, readOnly: false))
                {
                    while (!_finished)
                    {
                        bool released;
                        lock (_gate)
                        {
                            released = _items.Any(i => i.State == LoadState.Pending || i.State == LoadState.Staged || i.State == LoadState.Landed ||
                                                       i.State == LoadState.NeedsFull || i.State == LoadState.Ready);
                        }

                        if (released)
                        {
                            Profile(db, "PROFILE");
                        }

                        for (int k = 0; k < 20 && !_finished; k++)
                        {
                            Thread.Sleep(1000);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Log("PROFILE : the file profiler stopped (" + ex.GetType().Name + ": " + Short(ex.Message, 200) + "); the FILE_PRE_* checks of later files read SKIP.");
            }
        }

        /// <summary>Fix 1 (2026-12-13): one odd file never pauses a client. A feed is paused only when bulkFeedPauseAfter of
        /// its files IN A ROW could not take the fast path; a file that loads resets the count.</summary>
        private void CountOdd(LoadItem i, string why)
        {
            int n;
            lock (_gate)
            {
                _oddInARow.TryGetValue(FeedKey(i), out n);
                n++;
                _oddInARow[FeedKey(i)] = n;
            }

            if (n >= _bulk.FeedPauseAfter && Lanes)
            {
                // lanes: nothing is held - the feed's remaining files are simply tried after every other file
                bool first;
                lock (_gate)
                {
                    first = _late.Add(FeedKey(i));
                }

                if (first && _log != null)
                {
                    _log.Log("FEED LAST : " + FeedKey(i) + " - " + n + " files in a row need a person (last: " + Short(why, 160) + "); its other files are still " +
                             "loaded, after every other client's files, so they never hold anything up.");
                }
            }
            else if (n >= _bulk.FeedPauseAfter && _bulk.SlowPathClients == "pause")
            {
                PauseFeed(i, n + " files in a row could not take the fast path (last: " + Short(why, 160) + ")");
            }
        }

        private void ResetOdd(LoadItem i)
        {
            lock (_gate)
            {
                _oddInARow[FeedKey(i)] = 0;
                _late.Remove(FeedKey(i));
            }
        }

        private static string FeedKey(LoadItem i)
        {
            return (i.ClientId + "/" + i.Feed).ToUpperInvariant();
        }

        /// <summary>No new file of the feed is started; the ones already in the pipeline finish. Taken up again on the next
        /// double-click once a person has looked at the files listed for them.</summary>
        private void PauseFeed(LoadItem i, string why)
        {
            string key = FeedKey(i);
            int n = 0;
            lock (_gate)
            {
                if (!_paused.Add(key))
                {
                    return;
                }

                foreach (LoadItem x in _items.Where(x => FeedKey(x) == key && x.State == LoadState.Waiting))
                {
                    x.State = LoadState.Skipped;
                    x.Reason = "feed paused: " + why + "; look at the files listed for a person, then double-click again";
                    n++;
                }
            }

            if (_log != null) _log.Log("FEED PAUSED : " + key + " - " + why + ". " + n + " waiting file(s) of this feed not started; the client's other feeds go on.");
        }

        /// <summary>Fix 5: look at files in the pipeline's hands every bulkPollSeconds while something moves, else every
        /// bulkIdlePollSeconds (the loader ran ~1,275 queries an hour doing nothing on 2026-12-12).</summary>
        private int FollowEvery()
        {
            return (DateTime.Now - _lastProgress).TotalSeconds < _bulk.IdlePollSeconds ? _bulk.PollSeconds : _bulk.IdlePollSeconds;
        }

        /// <summary>Fixes 2 and 3: the recovery sweep and the re-check of files against the database run on their own
        /// thread and session (at once, then every 15 minutes), so they never hold up the loading.</summary>
        private void StartBackground()
        {
            Thread t = new Thread(() =>
            {
                try
                {
                    using (Db db = new Db(_cfg, _log, readOnly: false))
                    {
                        while (!_finished)
                        {
                            RecoverNow(db);
                            if (Lanes)
                            {
                                Resync(db, false);
                            }
                            else
                            {
                                ResyncStuck(db);
                            }

                            for (int k = 0; k < 900 && !_finished; k++)
                            {
                                Thread.Sleep(1000);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.Log("RECOVER : the background check stopped (" + ex.GetType().Name + ": " + Short(ex.Message, 200) + "); the load goes on without it.");
                }
            }) { IsBackground = true, Name = "RECOVER" };
            t.Start();
        }

        /// <summary>Fix 3 (batch engine): a file marked STUCK is looked at again; a run that finished meanwhile is LOADED (25
        /// loaded files were reported stuck on 2026-12-12), one still in the pipeline is followed again.</summary>
        private void ResyncStuck(Db db)
        {
            List<LoadItem> stuck;
            lock (_gate)
            {
                stuck = _items.Where(i => i.State == LoadState.Stuck && i.RunId.Length > 0 && !_leased.Contains(i.ClientId)).ToList();
            }

            foreach (List<LoadItem> chunk in Chunks(stuck, 200))
            {
                Dictionary<string, Dictionary<string, object>> runs = Runs(db, chunk);
                foreach (LoadItem i in chunk)
                {
                    Dictionary<string, object> run;
                    if (!runs.TryGetValue(i.RunId, out run))
                    {
                        continue;
                    }

                    string st = run.S("STATUS").ToUpperInvariant();
                    if (st == "COMPLETE" || st == "OK")
                    {
                        i.Rows = run.L("ROWS_WRITTEN");
                        Set(i, LoadState.Loaded, "found loaded on a re-check (it was marked stuck)");
                        _log.Log("RESYNC : " + Name(i) + " is COMPLETE in " + db.Database + " - LOADED.");
                    }
                    else if (st == "PENDING" || st == "BATCH_CLAIMED" || st == "STAGED" || st == "IN_PROGRESS")
                    {
                        Set(i, LoadState.Pending, "followed again after a re-check (run " + st + ")");
                    }
                }
            }
        }

        private static Dictionary<string, Dictionary<string, object>> Runs(Db db, List<LoadItem> chunk)
        {
            return db.Select("SELECT c.RUN_ID, c.STATUS, COALESCE(c.ROUTE, 'FAST') AS ROUTE, c.ROWS_WRITTEN, c.BATCH_ID, c.CLIENT_ID, c.SERVICE_LINE, c.FILE_TYPE, " +
                             "m.LANDING_COMPLETED_AT IS NOT NULL AS LANDED, " +
                             "(SELECT COUNT(*) FROM " + db.Dex("AUD_MDM_MERGE_STATS") + " s WHERE s.RUN_ID = c.RUN_ID) AS MERGE_STATS FROM " +
                             db.Dex("CTL_LANDING_LOAD") + " c LEFT JOIN " + db.Dex("AUD_PIPELINE_METRICS") + " m ON m.RUN_ID = c.RUN_ID WHERE c.RUN_ID IN (" +
                             Marks(chunk.Count) + ")", chunk.Select(i => (object)i.RunId).ToArray())
                .GroupBy(r => r.S("RUN_ID"), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }

        private void RequestStop(string why)
        {
            if (!_stop)
            {
                _stop = true;
                _stopWhy = why;
                _log.Log("STOP : " + why + " - no new file is started; the pipeline calls running now finish, then the load ends.");
            }
        }

        private void Status()
        {
            lock (_gate)
            {
                int done = Count(LoadState.Loaded);
                double secs = _items.Where(i => i.State == LoadState.Loaded && i.Seconds > 0).Select(i => i.Seconds).DefaultIfEmpty(0).Average();
                double hours = (DateTime.Now - _startedAt).TotalHours;
                int sinceStart = done - _loadedAtStart;
                int left = Count(LoadState.Waiting) + _items.Count(i => i.InFlight);
                string eta = "";
                if (sinceStart > 0 && hours > 0.05)
                {
                    double perHour = sinceStart / hours;
                    IGrouping<string, LoadItem> biggest = _items.Where(i => i.State == LoadState.Waiting || i.InFlight)
                        .GroupBy(i => i.ClientId, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).FirstOrDefault();
                    eta = ", " + Math.Round(perHour) + " files/hour, about " + Math.Round(left / perHour, 1) + " h to go" +
                          (biggest != null ? " (largest client left: " + biggest.Key + " " + biggest.Count() + " files)" : "");
                }
                _log.Log("STATUS : loaded " + done + " (" + _items.Where(i => i.State == LoadState.Loaded).Sum(i => i.Rows) + " rows), in flight " +
                         _items.Count(i => i.InFlight) + " (exception path " + Count(LoadState.Exception) + ", held " + Count(LoadState.Held) + "), waiting " +
                         Count(LoadState.Waiting) + ", failed/rolled back/stuck " + _items.Count(i => LoadState.Bad.Contains(i.State)) + ", skipped " +
                         Count(LoadState.Skipped) + (secs > 0 ? ", average " + Math.Round(secs) + " s per file" : "") + eta +
                         ", " + _leased.Count + " client(s) loading now" + (_stop ? " - stopping" : ""));
            }
        }

        private long LoadedRows()
        {
            lock (_gate)
            {
                return _items.Where(i => i.State == LoadState.Loaded).Sum(i => i.Rows);
            }
        }

        private int Count(string state)
        {
            return _items.Count(i => i.State == state);
        }

        // ================================================================================================ shards

        /// <summary>Each client's bucket in the pipeline's own claim filter (batch_processor._claim_batch:
        /// MOD(ABS(HASH(CLIENT_ID)), n) = shard) with n = 1,048,576, so SP_BATCH_PROCESS(k, bucket, n) claims exactly that
        /// client's files. Two of our clients in one bucket (rare) are never loaded at the same time.</summary>
        private void Shards()
        {
            List<string> clients = _items.Select(i => i.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Dictionary<string, int> bucket = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (List<string> chunk in Chunks(clients, 200))
            {
                string sql = string.Join(" UNION ALL ", chunk.Select(c =>
                    "SELECT ? AS C, MOD(ABS(HASH(COALESCE((SELECT MAX(CLIENT_ID) FROM " + _db.Dex("CFG_CLIENT") +
                    " WHERE UPPER(CLIENT_ID) = UPPER(?)), ?)::VARCHAR)), ?) AS S"));
                object[] args = chunk.SelectMany(c => new object[] { c, c, c, Buckets }).ToArray();
                foreach (Dictionary<string, object> r in _db.Select(sql, args))
                {
                    bucket[r.S("C")] = (int)r.L("S");
                }
            }

            foreach (LoadItem i in _items)
            {
                int b;
                i.Shard = bucket.TryGetValue(i.ClientId, out b) ? b : 0;
            }

            int shared = bucket.Values.GroupBy(b => b).Count(g => g.Count() > 1);
            _log.Log("SCHEDULE : " + clients.Count + " client(s). Each of the " + _bulk.Workers + " worker(s) takes the next client with files waiting " +
                     "(the client with the most files first), loads up to " + _bulk.FilesPerClient + " of its files (oldest business date first) in one " +
                     "pipeline call, then takes the next client - so up to " + _bulk.Workers + " clients load at the same time and no worker sits idle " +
                     "while a client has files waiting." + (shared > 0 ? " " + shared + " bucket(s) hold two clients: those never load at the same time." : ""));
        }

        private void DryRun()
        {
            _log.Log("DRY RUN : nothing is claimed, uploaded or loaded. With --execute the " + _bulk.Workers + " worker(s) would start with these clients " +
                     "(the most files first), " + _bulk.FilesPerClient + " file(s) each per pipeline call:");
            foreach (IGrouping<string, LoadItem> c in _items.Where(i => i.State == LoadState.Waiting).GroupBy(i => i.ClientId, StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(g => g.Count()).Take(_bulk.Workers))
            {
                foreach (LoadItem i in c.OrderBy(x => x.Order, StringComparer.Ordinal).Take(_bulk.FilesPerClient))
                {
                    _log.Log("DRY RUN :   " + Name(i) + " business date " + i.BusinessDate + " -> @" + _cfg.SnowflakeStage + "/" + i.RelativePath);
                }
            }
        }

        // ================================================================================================ the worker

        /// <summary>
        /// The next client for a free worker: one with files released to the pipeline but not loaded yet (left PENDING by an
        /// interrupted call or a resume), else one with nothing in flight and files waiting - the most files first, so the
        /// biggest client starts at once and does not become the tail. A client on the exception path or a HITL hold waits
        /// (its next file must not overtake the one in the pipeline). Taken under the lock: never two workers on one client.
        /// </summary>
        private bool Lease(out string client, out int bucket)
        {
            client = null;
            bucket = 0;
            lock (_gate)
            {
                DateTime now = DateTime.Now;
                var best = _items.GroupBy(i => i.ClientId, StringComparer.OrdinalIgnoreCase)
                    .Where(g => !_leased.Contains(g.Key) && !_leasedBuckets.Contains(g.First().Shard))
                    .Where(g => { DateTime nb; return !_notBefore.TryGetValue(g.Key, out nb) || nb <= now; })
                    .Select(g => new
                    {
                        Client = g.Key,
                        Bucket = g.First().Shard,
                        Pending = g.Count(i => i.State == LoadState.Pending),
                        Waiting = g.Count(i => i.State == LoadState.Waiting),
                        Busy = g.Any(i => i.InFlight && i.State != LoadState.Pending && i.State != LoadState.Exception)
                    })
                    .Where(c => (c.Pending > 0 && !c.Busy) || (!_stop && !c.Busy && c.Pending == 0 && c.Waiting > 0))
                    .OrderByDescending(c => c.Pending > 0).ThenByDescending(c => c.Waiting)
                    .FirstOrDefault();
                if (best == null)
                {
                    return false;
                }

                client = best.Client;
                bucket = best.Bucket;
                _leased.Add(client);
                _leasedBuckets.Add(bucket);
                return true;
            }
        }

        private void Unlease(string client, int bucket, int waitSeconds)
        {
            lock (_gate)
            {
                _leased.Remove(client);
                _leasedBuckets.Remove(bucket);
                if (waitSeconds > 0)
                {
                    _notBefore[client] = DateTime.Now.AddSeconds(waitSeconds);
                }
                else
                {
                    _notBefore.Remove(client);
                }
            }
        }

        /// <summary>Nothing left a worker could start: no file waiting and none released but not loaded.</summary>
        private bool NothingForWorkers()
        {
            lock (_gate)
            {
                return !_items.Any(i => i.State == LoadState.Waiting || i.State == LoadState.Pending);
            }
        }

        private void Worker(int w)
        {
            string me = "W" + w.ToString("D2", CultureInfo.InvariantCulture);
            int callErrors = 0;
            try
            {
                using (Db db = new Db(_cfg, _log, readOnly: false))
                using (StageUploadService upload = new StageUploadService(_cfg, _log, new WorkflowRuntimeStatistics()))
                {
                    while (true)
                    {
                        if (!_stop && StopCount() >= _bulk.StopAfterFailures)
                        {
                            RequestStop(StopCount() + " file(s) in a row failed or were rolled back (bulkStopAfterFailures=" + _bulk.StopAfterFailures + ")");
                        }

                        string client;
                        int bucket;
                        if (!Lease(out client, out bucket))
                        {
                            if (_stop || NothingForWorkers())
                            {
                                break;
                            }

                            Sleep(Math.Min(10, _bulk.PollSeconds)); // clients busy on the exception path / held: look again shortly
                            continue;
                        }

                        int wait = 0;
                        try
                        {
                            wait = LoadClient(db, upload, client, bucket, me, ref callErrors);
                        }
                        catch (Exception ex)
                        {
                            wait = _bulk.PollSeconds;
                            _log.Log(me + " CLIENT : " + client + " - " + ex.GetType().Name + ": " + Short(ex.Message, 300) + " (taken up again shortly)");
                        }
                        finally
                        {
                            Unlease(client, bucket, wait);
                        }

                        if (callErrors > Math.Max(3, _bulk.MaxRetries + 1))
                        {
                            RequestStop("worker " + me + ": the pipeline's batch call failed " + callErrors + " times in a row");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Log(me + " STOPPED : " + ex.GetType().Name + ": " + ex.Message + " - its files in flight stay as they are; load --resume follows them.");
                RequestStop("worker " + me + " stopped: " + ex.Message);
            }

            _log.Log(me + " : done.");
        }

        /// <summary>
        /// One client, one round: prepare (claim, register, upload) its next bulkFilesPerClient files oldest first, release
        /// them to the pipeline together, load them in ONE SP_BATCH_PROCESS call aimed at this client's bucket, and follow
        /// them to their end. Returns seconds this client should rest before the next round (0 = at once).
        /// </summary>
        private int LoadClient(Db db, StageUploadService upload, string client, int bucket, string me, ref int callErrors)
        {
            List<LoadItem> mine;
            lock (_gate)
            {
                mine = _items.Where(i => string.Equals(i.ClientId, client, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            int released = 0;
            if (!_stop && !mine.Any(i => i.InFlight))
            {
                List<LoadItem> ready = new List<LoadItem>();
                foreach (LoadItem i in mine.Where(i => i.State == LoadState.Waiting).OrderBy(i => i.Order, StringComparer.Ordinal).Take(_bulk.FilesPerClient))
                {
                    if (_stop)
                    {
                        break;
                    }

                    Prepare(db, upload, i, me);
                    if (i.State != LoadState.Staged)
                    {
                        break; // date order: a newer file never goes ahead of an older one that could not be prepared
                    }

                    ready.Add(i);
                }

                released = Release(db, ready, me);
            }

            bool swept = false;
            for (int round = 0; round < 3; round++)
            {
                // the runs' state right now: only a run still PENDING is the call's to take (one the pipeline's own scheduled
                // task claimed, or one an interrupted call left BATCH_CLAIMED / STAGED, is not - those are followed, not re-called)
                swept |= FollowMany(db, mine.Where(i => i.InFlight).ToList(), me);
                List<LoadItem> pending = mine.Where(i => i.State == LoadState.Pending && (i.RunStatus.Length == 0 || i.RunStatus == "PENDING")).ToList();
                if (pending.Count == 0)
                {
                    break;
                }

                string res;
                try
                {
                    DateTime t0 = DateTime.Now;
                    res = db.Call("CALL " + db.Dex("SP_BATCH_PROCESS") + "(?, ?, ?)", (long)Math.Min(500, pending.Count + 5), (long)bucket, Buckets);
                    callErrors = 0;
                    _log.Log(me + " BATCH : " + client + " " + pending.Count + " file(s), " + Math.Round((DateTime.Now - t0).TotalSeconds) + " s - " + Short(res, 300));
                }
                catch (Exception ex)
                {
                    callErrors++;
                    _log.Log(me + " BATCH : " + client + " - call failed (" + ex.GetType().Name + ": " + Short(ex.Message, 300) + "); asked again shortly (" +
                             callErrors + " in a row).");
                    return _bulk.PollSeconds;
                }

                swept |= FollowMany(db, mine.Where(i => i.InFlight).ToList(), me);
                if (res.Contains("NO_WORK"))
                {
                    // the pipeline's own scheduled batch task claimed them first: it loads them; follow them a little later
                    break;
                }
            }

            if (swept)
            {
                Sweep(db, me);
            }

            return mine.Any(i => i.State == LoadState.Pending) ? _bulk.PollSeconds : 0;
        }

        /// <summary>The prepared files, released to the pipeline in ONE statement (held BULK_QUEUED -> PENDING) right before the
        /// call, so the pipeline's own scheduled batch task cannot take part of a client's round and leave the rest.</summary>
        private int Release(Db db, List<LoadItem> ready, string me)
        {
            if (ready.Count == 0)
            {
                return 0;
            }

            try
            {
                db.Exec("UPDATE " + db.Dex("CTL_LANDING_LOAD") + " SET STATUS = 'PENDING' WHERE STATUS = ? AND RUN_ID IN (" + Marks(ready.Count) + ")",
                    new object[] { Held }.Concat(ready.Select(i => (object)i.RunId)).ToArray());
                Dictionary<string, string> now = db.Select("SELECT RUN_ID, STATUS FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID IN (" + Marks(ready.Count) + ")",
                        ready.Select(i => (object)i.RunId).ToArray())
                    .ToDictionary(r => r.S("RUN_ID"), r => r.S("STATUS"), StringComparer.OrdinalIgnoreCase);
                int n = 0;
                foreach (LoadItem i in ready)
                {
                    string st;
                    if (now.TryGetValue(i.RunId, out st) && st != Held)
                    {
                        Set(i, LoadState.Pending, "");
                        _log.Log(me + " READY : " + Name(i) + " run " + i.RunId + " -> @" + _cfg.SnowflakeStage + "/" + i.RelativePath);
                        n++;
                    }
                    else
                    {
                        Set(i, LoadState.Stuck, "its held run " + i.RunId + " was changed or removed by someone before release");
                    }
                }

                return n;
            }
            catch (Exception ex)
            {
                _log.Log(me + " RELEASE : " + Short(ex.Message, 200) + "; released next round.");
                return 0;
            }
        }

        /// <summary>Failures IN A ROW (a loaded file resets it): a passing problem early in a long load no longer adds up to
        /// a stop hours later, and files waiting for a person are not failures at all.</summary>
        private int StopCount()
        {
            lock (_gate)
            {
                return Lanes ? _failedFeeds.Count : _failedInARow;
            }
        }

        private void Sleep(int seconds)
        {
            for (int s = 0; s < seconds && !File.Exists(Path.Combine(_run, StopFile)); s++)
            {
                Thread.Sleep(1000);
            }
        }

        // ================================================================================================ prepare one file

        private void Prepare(Db db, StageUploadService upload, LoadItem i, string me)
        {
            i.Started = DateTime.Now;
            i.StartedAt = Now();

            // 0. a rename-required file gets its new name first, exactly as File Intake's rename step would leave it
            if (i.RenameTo.Length > 0 && !Rename(db, i, me))
            {
                return;
            }

            // a. claim (the app's approval + the bulk mark), one transaction
            int[] n;
            try
            {
                n = db.InTransaction(ClaimStatements(db, i));
            }
            catch (Exception ex)
            {
                _log.Log(me + " CLAIM : " + Name(i) + " - not written (" + Short(ex.Message, 200) + "); tried again next round.");
                return;
            }

            if (n[0] != 1)
            {
                Set(i, LoadState.Skipped, "its File Intake row changed since the plan (approved, rejected or renamed by someone): left exactly as it is");
                _log.Log(me + " SKIP : " + Name(i) + " - " + i.Reason);
                return;
            }

            Set(i, LoadState.Claimed, "");

            // b. register the run, held
            string rel = i.RelativePath;
            try
            {
                if (db.Select("SELECT 1 FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE SOURCE_FILE_NAME = ? LIMIT 1", rel).Count > 0)
                {
                    Unclaim(db, i, "a pipeline run already exists for " + rel);
                    Set(i, LoadState.Skipped, "a pipeline run already exists for " + rel + " (loaded before, or by someone else)");
                    return;
                }

                string[] seg = rel.Split('/');
                string client = db.Select("SELECT CLIENT_ID FROM " + db.Dex("CFG_CLIENT") + " WHERE UPPER(CLIENT_ID) = UPPER(?) LIMIT 1", seg[1])
                    .Select(r => r.S("CLIENT_ID")).FirstOrDefault();
                if (client == null)
                {
                    Unclaim(db, i, "client folder not configured");
                    Set(i, LoadState.Skipped, "the stage folder's client " + seg[1] + " is not a CFG_CLIENT (LANDING_REGISTER would quarantine it)");
                    return;
                }

                i.RunId = Guid.NewGuid().ToString();
                db.Exec("INSERT INTO " + db.Dex("CTL_LANDING_LOAD") + " (RUN_ID, CLIENT_ID, SERVICE_LINE, FILE_TYPE, RECORD_SOURCE, SOURCE_FILE_NAME, " +
                        "BUSINESS_FILE_DATE, ROWS_RECEIVED, STATUS, STARTED_AT) SELECT ?, ?, ?, ?, ?, ?, " + db.Dex("UDF_BUSINESS_FILE_DATE") + "(?), 0, ?, CURRENT_TIMESTAMP()",
                    i.RunId, client, seg[0], seg.Length > 2 ? seg[2] : i.Feed, i.StageFileName, rel, rel, Held);
                string date = db.Select("SELECT TO_VARCHAR(BUSINESS_FILE_DATE, 'YYYY-MM-DD') AS D FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ?", i.RunId)
                    .Select(r => r.S("D")).FirstOrDefault() ?? "";
                if (date.Length == 0)
                {
                    db.Exec("DELETE FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ? AND STATUS = ?", i.RunId, Held);
                    i.RunId = "";
                    Unclaim(db, i, "no business date");
                    Set(i, LoadState.Skipped, "the pipeline's date function finds no business date in " + rel + " (LANDING_REGISTER would quarantine it)");
                    return;
                }

                Set(i, LoadState.Registered, "");
            }
            catch (Exception ex)
            {
                Abandon(db, i, me, "registration failed: " + ex.Message, uploaded: false);
                return;
            }

            // c. upload with ShareNormalizer's code
            StageUploadJob job = new StageUploadJob { DetailId = i.DetailId, FolderId = i.FolderId, CurrentFileName = i.FileName, CurrentPath = i.CurrentPath };
            string full = "@" + _cfg.SnowflakeStage + "/" + rel;
            try
            {
                upload.BulkUpload(job, full);
                if (!OnStage(db, i))
                {
                    throw new ApplicationException("after the upload the file is not on the stage at exactly " + full);
                }
            }
            catch (Exception ex)
            {
                Abandon(db, i, me, "upload failed: " + ex.GetType().Name + ": " + ex.Message, uploaded: true);
                return;
            }

            for (int t = 0; ; t++)
            {
                try
                {
                    upload.BulkFinishUpload(job, full, i.StageFileName);
                    break;
                }
                catch (Exception ex)
                {
                    if (t >= 2)
                    {
                        // the file is staged and its run registered: the load goes on; File Intake's stage columns are set by hand later
                        _log.Log(me + " WARNING : " + Name(i) + " - File Intake's upload write-back failed (" + Short(ex.Message, 200) + "); the load continues.");
                        break;
                    }

                    Thread.Sleep(2000);
                }
            }

            // uploaded, File Intake updated, run still held: the round releases all its files together (Release)
            Set(i, LoadState.Staged, "");
        }

        /// <summary>
        /// A rename-required file renamed the way the app's rename step and ShareNormalizer's rename service do it: moved from
        /// Quarantine into its normalized folder (the folder of ORIGINAL_PATH) under the planned name, then File Intake's row
        /// written to match - CURRENT_FILE_NAME, CURRENT_PATH, RENAME_STATUS 'COMPLETED', RENAMED_BY/DATE and a RENAME activity row.
        /// The row is left as a renamed file waiting for approval (NEW / PENDING), never 'READY' or 'APPROVED': nothing else
        /// picks it up, and the claim right after approves it as for any other file. The write is guarded on the row the plan
        /// read; if it does not apply, the file is moved back. Returns false when the file is not to be claimed now.
        /// </summary>
        private bool Rename(Db db, LoadItem i, string me)
        {
            string quarantine = i.CurrentPath;
            string dest = i.RenameTo;
            string name = Path.GetFileName(dest);
            bool moved = false;

            // 2026-12-26: a file planned before the future-folder guard (its folder date after today) is not renamed or loaded.
            DateTime planned;
            if (DateTime.TryParseExact(i.BusinessDate ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out planned) && planned > DateTime.Today)
            {
                Set(i, LoadState.Skipped, "rename: its folder date " + i.BusinessDate + " is in the future, so it gives no business date; rename it with its real date in File Intake");
                _log.Log(me + " SKIP : " + Name(i) + " - " + i.Reason);
                return false;
            }

            try
            {
                bool inQuarantine = File.Exists(LongPath.ToLongPathSafe(quarantine));
                bool atDest = File.Exists(LongPath.ToLongPathSafe(dest));
                if (inQuarantine && atDest)
                {
                    Set(i, LoadState.Skipped, "rename: a file named " + name + " is already in its normalized folder; left in Quarantine for a person");
                    _log.Log(me + " SKIP : " + Name(i) + " - " + i.Reason);
                    return false;
                }

                if (!inQuarantine && !atDest)
                {
                    Set(i, LoadState.Skipped, "rename: the file is no longer in Quarantine (" + quarantine + ")");
                    _log.Log(me + " SKIP : " + Name(i) + " - " + i.Reason);
                    return false;
                }

                if (inQuarantine)
                {
                    Directory.CreateDirectory(LongPath.ToLongPathSafe(Path.GetDirectoryName(dest)));
                    File.Move(LongPath.ToLongPathSafe(quarantine), LongPath.ToLongPathSafe(dest));
                    moved = true;
                }
            }
            catch (Exception ex)
            {
                _log.Log(me + " RENAME : " + Name(i) + " - the file could not be moved (" + Short(ex.Message, 200) + "); tried again next round.");
                return false;
            }

            string detail = db.Dex(_cfg.DetailTable);
            string why = null;
            try
            {
                int[] n = db.InTransaction(new List<KeyValuePair<string, object[]>>
                {
                    Stmt("UPDATE " + detail + " SET CURRENT_FILE_NAME = ?, CURRENT_PATH = ?, RENAME_STATUS = 'COMPLETED', FILE_STATUS = 'NEW', " +
                         "APPROVAL_STATUS = 'PENDING', RENAMED_BY = ?, RENAMED_DATE = CURRENT_TIMESTAMP(), UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() " +
                         "WHERE DETAIL_ID = ? AND FILE_STATUS = 'AUTO_REJECTED' AND APPROVAL_STATUS = 'RENAME_REQUIRED' " +
                         "AND COALESCE(RENAME_STATUS, 'NOT_REQUIRED') = 'NOT_REQUIRED' AND COALESCE(INGESTION_STATUS, 'NOT_STARTED') = 'NOT_STARTED' AND CURRENT_PATH = ?",
                        name, dest, _who, _who, i.DetailId, quarantine),
                    // the activity row only when the rename above applied (inside the transaction it sees its own write)
                    Stmt("INSERT INTO " + db.Dex(_cfg.ActivityTable) + " (HEADER_ID, FOLDER_ID, DETAIL_ID, PROCESS_NAME, ACTIVITY_TYPE, ACTIVITY_STATUS, " +
                         "ACTIVITY_MESSAGE, EXECUTED_BY) SELECT ?, ?, ?, 'BULKLOADER', 'RENAME', 'SUCCESS', ?, ? FROM " + detail +
                         " WHERE DETAIL_ID = ? AND CURRENT_PATH = ? AND RENAME_STATUS = 'COMPLETED'",
                        i.HeaderId, i.FolderId, i.DetailId, Short("Renamed by " + _batchTag + " with its folder's date (1st of the month): " + name, 1000), _who,
                        i.DetailId, dest)
                });
                if (n[0] != 1)
                {
                    // a cut-off earlier pass of this load may have renamed it already: then it is done, not changed by someone
                    bool ours = db.Select("SELECT 1 FROM " + detail + " WHERE DETAIL_ID = ? AND CURRENT_PATH = ? AND RENAME_STATUS = 'COMPLETED' " +
                                          "AND FILE_STATUS = 'NEW' AND APPROVAL_STATUS = 'PENDING'", i.DetailId, dest).Count > 0;
                    if (!ours)
                    {
                        why = "its File Intake row changed since the plan (renamed, approved or rejected by someone)";
                    }
                }
            }
            catch (Exception ex)
            {
                why = "File Intake could not be written (" + Short(ex.Message, 200) + ")";
            }

            if (why != null)
            {
                string back = "";
                if (moved)
                {
                    try
                    {
                        File.Move(LongPath.ToLongPathSafe(dest), LongPath.ToLongPathSafe(quarantine));
                        back = "; the file is back in Quarantine";
                    }
                    catch (Exception ex)
                    {
                        Set(i, LoadState.Stuck, "rename: " + why + "; and the file could not be moved back to Quarantine (" + Short(ex.Message, 150) +
                                                "): it is at " + dest);
                        _log.Log(me + " STUCK : " + Name(i) + " - " + i.Reason);
                        return false;
                    }
                }

                if (why.StartsWith("File Intake could not", StringComparison.Ordinal))
                {
                    _log.Log(me + " RENAME : " + Name(i) + " - " + why + back + "; tried again next round.");
                    return false;
                }

                Set(i, LoadState.Skipped, "rename: " + why + back + ": left exactly as it is");
                _log.Log(me + " SKIP : " + Name(i) + " - " + i.Reason);
                return false;
            }

            // renamed: from here the file is an ordinary renamed file waiting for approval, and a put-back returns it to that
            i.FileName = name;
            i.CurrentPath = dest;
            i.OrigFileStatus = "NEW";
            i.OrigApproval = "PENDING";
            i.OrigIngestion = "NOT_STARTED";
            i.RenameTo = "";
            _log.Log(me + " RENAME : " + Name(i) + " - renamed with its folder's date and moved out of Quarantine.");
            return true;
        }

        /// <summary>The uploaded file is on LANDING_STAGE at exactly its registered path - the path the pipeline reads it from
        /// and the one LANDING_REGISTER compares to skip an already-registered file.</summary>
        private bool OnStage(Db db, LoadItem i)
        {
            string wanted = (_cfg.SnowflakeStage + "/" + i.RelativePath).ToLowerInvariant();
            return db.Select("LIST '@" + db.Database + ".DEX." + _cfg.SnowflakeStage + "/" + i.StageFolder + "/'")
                .Any(r => r.S("name").ToLowerInvariant().EndsWith(wanted, StringComparison.Ordinal) &&
                          r.S("name").EndsWith(i.StageFileName, StringComparison.Ordinal));
        }

        /// <summary>The app's approval statements (FileIntakeService.ApproveAsync, partial path) + the bulk mark.</summary>
        private List<KeyValuePair<string, object[]>> ClaimStatements(Db db, LoadItem i)
        {
            string detail = db.Dex(_cfg.DetailTable);
            string folder = db.Dex(_cfg.FolderTable);
            return new List<KeyValuePair<string, object[]>>
            {
                Stmt("UPDATE " + detail + " SET APPROVAL_STATUS = 'APPROVED', FILE_STATUS = 'APPROVED', APPROVED_BY = ?, APPROVED_DATE = CURRENT_TIMESTAMP(), " +
                     "INGESTION_STATUS = ?, INGESTION_START_TIME = CURRENT_TIMESTAMP(), UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() WHERE DETAIL_ID = ? " +
                     "AND FILE_STATUS IN ('NEW', 'PENDING_APPROVAL', 'REUPLOAD', 'FAILED') AND COALESCE(APPROVAL_STATUS, '') NOT IN ('APPROVED', 'REJECTED') " +
                     "AND COALESCE(RENAME_STATUS, 'NOT_REQUIRED') IN ('NOT_REQUIRED', 'COMPLETED') AND COALESCE(INGESTION_STATUS, 'NOT_STARTED') IN ('NOT_STARTED', 'FAILED')",
                    _who, BulkMark, _who, i.DetailId),
                Stmt("UPDATE " + folder + " SET FOLDER_STATUS = 'IN_REVIEW', " +
                     "APPROVED_FILES = (SELECT COUNT(*) FROM " + detail + " WHERE FOLDER_ID = ? AND APPROVAL_STATUS = 'APPROVED'), " +
                     "REJECTED_FILES = (SELECT COUNT(*) FROM " + detail + " WHERE FOLDER_ID = ? AND APPROVAL_STATUS = 'REJECTED'), " +
                     "APPROVED_BY = ?, APPROVED_DATE = CURRENT_TIMESTAMP(), UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() WHERE FOLDER_ID = ?",
                    i.FolderId, i.FolderId, _who, _who, i.FolderId),
                Stmt("UPDATE " + db.Dex(_cfg.HeaderTable) + " SET " +
                     "TOTAL_FOLDER_COUNT = (SELECT COUNT(*) FROM " + folder + " WHERE HEADER_ID = ? AND ACTIVE_FLAG = 'Y'), " +
                     "TOTAL_FILE_COUNT = (SELECT COUNT(*) FROM " + detail + " D INNER JOIN " + folder + " F ON D.FOLDER_ID = F.FOLDER_ID WHERE F.HEADER_ID = ?), " +
                     "UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() WHERE HEADER_ID = ?",
                    i.HeaderId, i.HeaderId, _who, i.HeaderId),
                Activity(db, i, "APPROVAL", "SUCCESS", "File Approved (" + _batchTag + ")")
            };
        }

        private KeyValuePair<string, object[]> Activity(Db db, LoadItem i, string type, string status, string message)
        {
            return Stmt("INSERT INTO " + db.Dex(_cfg.ActivityTable) + " (HEADER_ID, FOLDER_ID, DETAIL_ID, PROCESS_NAME, ACTIVITY_TYPE, ACTIVITY_STATUS, " +
                        "ACTIVITY_MESSAGE, EXECUTED_BY) SELECT ?, ?, ?, 'BULKLOADER', ?, ?, ?, ?",
                i.HeaderId, i.FolderId, i.DetailId, type, status, Short(message, 1000), _who);
        }

        /// <summary>The File Intake row back exactly as the plan found it: its statuses, no stage path, the reason kept.</summary>
        private KeyValuePair<string, object[]> Restore(Db db, LoadItem i, string reason)
        {
            return Stmt("UPDATE " + db.Dex(_cfg.DetailTable) + " SET FILE_STATUS = ?, APPROVAL_STATUS = ?, INGESTION_STATUS = ?, STAGE_PATH = NULL, " +
                        "STAGE_FILE_NAME = NULL, ERROR_MESSAGE = ?, INGESTION_END_TIME = CURRENT_TIMESTAMP(), UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() " +
                        "WHERE DETAIL_ID = ?",
                i.OrigFileStatus, i.OrigApproval, i.OrigIngestion.Length > 0 ? i.OrigIngestion : "NOT_STARTED", Short(reason, 2000), _who, i.DetailId);
        }

        /// <summary>The folder's approved count after a file is put back.</summary>
        private KeyValuePair<string, object[]> Refresh(Db db, LoadItem i)
        {
            return Stmt("UPDATE " + db.Dex(_cfg.FolderTable) + " SET APPROVED_FILES = (SELECT COUNT(*) FROM " + db.Dex(_cfg.DetailTable) +
                        " WHERE FOLDER_ID = ? AND APPROVAL_STATUS = 'APPROVED'), UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() WHERE FOLDER_ID = ?",
                i.FolderId, _who, i.FolderId);
        }

        /// <summary>Put the File Intake row back exactly as the plan found it (nothing was staged).</summary>
        private void Unclaim(Db db, LoadItem i, string why)
        {
            db.InTransaction(new List<KeyValuePair<string, object[]>>
            {
                Stmt("UPDATE " + db.Dex(_cfg.DetailTable) + " SET FILE_STATUS = ?, APPROVAL_STATUS = ?, INGESTION_STATUS = ?, UPDATED_BY = ?, " +
                     "UPDATED_DATE = CURRENT_TIMESTAMP() WHERE DETAIL_ID = ? AND INGESTION_STATUS = ?",
                    i.OrigFileStatus, i.OrigApproval, i.OrigIngestion.Length > 0 ? i.OrigIngestion : "NOT_STARTED", _who, i.DetailId, BulkMark),
                Stmt("UPDATE " + db.Dex(_cfg.FolderTable) + " SET APPROVED_FILES = (SELECT COUNT(*) FROM " + db.Dex(_cfg.DetailTable) +
                     " WHERE FOLDER_ID = ? AND APPROVAL_STATUS = 'APPROVED'), UPDATED_BY = ?, UPDATED_DATE = CURRENT_TIMESTAMP() WHERE FOLDER_ID = ?",
                    i.FolderId, _who, i.FolderId),
                Activity(db, i, "APPROVAL", "REVERTED", _batchTag + " left the file as it was: " + why)
            });
        }

        /// <summary>Before release something failed: undo exactly what this load did (stage copy, held run, claim) and
        /// give the file back to File Intake with the reason, the way a failed stage upload does.</summary>
        private void Abandon(Db db, LoadItem i, string me, string why, bool uploaded)
        {
            List<string> left = new List<string>();
            if (uploaded)
            {
                try
                {
                    db.Exec("REMOVE '@" + db.Database + ".DEX." + _cfg.SnowflakeStage + "/" + i.RelativePath + "'");
                }
                catch (Exception ex)
                {
                    left.Add("the stage copy could not be removed (" + Short(ex.Message, 150) + ")");
                }
            }

            if (i.RunId.Length > 0 && left.Count == 0)
            {
                try
                {
                    db.Exec("DELETE FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ? AND STATUS = ?", i.RunId, Held);
                }
                catch (Exception ex)
                {
                    left.Add("the held run " + i.RunId + " could not be deleted (" + Short(ex.Message, 150) + ")");
                }
            }

            try
            {
                db.InTransaction(new List<KeyValuePair<string, object[]>>
                {
                    Restore(db, i, "BulkLoader: " + why),
                    Refresh(db, i),
                    Activity(db, i, "UPLOAD", "FAILED", why + " - file put back as it was")
                });
            }
            catch (Exception ex)
            {
                left.Add("File Intake could not be updated (" + Short(ex.Message, 150) + ")");
            }

            if (left.Count > 0)
            {
                // the held run (if any) stays BULK_QUEUED: nothing picks it up, and it blocks LANDING_REGISTER from registering a stray copy
                Set(i, LoadState.Stuck, why + "; CLEAN-UP INCOMPLETE: " + string.Join("; ", left));
            }
            else
            {
                i.RunId = "";
                Set(i, LoadState.Failed, why + " (undone: nothing of it is in the pipeline; its File Intake row is back as it was, with the reason)");
            }

            _log.Log(me + " " + i.State + " : " + Name(i) + " - " + i.Reason);
            ClientBreaker(i);
        }

        // ================================================================================================ follow one file

        /// <summary>The files no worker holds (exception path, HITL holds, released but not loaded), followed by this thread
        /// with the clients taken like a worker would, so a worker never handles the same file at the same moment.</summary>
        private void FollowUnheld()
        {
            List<string> taken = new List<string>();
            List<LoadItem> list;
            lock (_gate)
            {
                foreach (string c in _items.Where(i => i.InFlight && !_leased.Contains(i.ClientId)).Select(i => i.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                {
                    _leased.Add(c);
                    taken.Add(c);
                }

                HashSet<string> t = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
                list = _items.Where(i => i.InFlight && t.Contains(i.ClientId)).ToList();
            }

            try
            {
                if (FollowMany(_db, list, "MAIN"))
                {
                    Sweep(_db, "MAIN");
                }
            }
            catch (Exception ex)
            {
                _log.Log("MAIN FOLLOW : " + ex.GetType().Name + ": " + Short(ex.Message, 300) + " (looked at again next round)");
            }
            finally
            {
                lock (_gate)
                {
                    foreach (string c in taken)
                    {
                        _leased.Remove(c);
                    }
                }
            }
        }

        /// <summary>Follow many files with two queries (their runs, their open tickets) instead of two per file. Returns true
        /// when one closed (the archive sweep should run).</summary>
        private bool FollowMany(Db db, List<LoadItem> list, string me)
        {
            bool swept = false;
            List<LoadItem> withRun = new List<LoadItem>();
            foreach (LoadItem i in list)
            {
                if (i.State == LoadState.Claimed || i.State == LoadState.Registered || i.State == LoadState.Staged)
                {
                    // interrupted mid-prepare in this process (an exception after a step): put it right
                    if (i.State == LoadState.Staged && i.RunId.Length > 0 &&
                        db.Exec("UPDATE " + db.Dex("CTL_LANDING_LOAD") + " SET STATUS = 'PENDING' WHERE RUN_ID = ? AND STATUS = ?", i.RunId, Held) == 1)
                    {
                        Set(i, LoadState.Pending, "");
                    }

                    continue;
                }

                if (i.RunId.Length > 0)
                {
                    withRun.Add(i);
                }
            }

            foreach (List<LoadItem> chunk in Chunks(withRun, 200))
            {
                object[] ids = chunk.Select(i => (object)i.RunId).ToArray();
                Dictionary<string, Dictionary<string, object>> runs = db.Select(
                        "SELECT RUN_ID, STATUS, ROUTE, ROWS_WRITTEN, CLIENT_ID, SERVICE_LINE, FILE_TYPE FROM " + db.Dex("CTL_LANDING_LOAD") +
                        " WHERE RUN_ID IN (" + Marks(chunk.Count) + ")", ids)
                    .GroupBy(r => r.S("RUN_ID"), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> tickets = db.Select(
                        "SELECT RUN_ID, MAX(TICKET_TYPE) AS TICKET_TYPE FROM " + db.Dex("HITL_TICKET") + " WHERE STATUS IN ('OPEN', 'IN_REVIEW') AND RUN_ID IN (" +
                        Marks(chunk.Count) + ") GROUP BY RUN_ID", ids)
                    .ToDictionary(r => r.S("RUN_ID"), r => r.S("TICKET_TYPE"), StringComparer.OrdinalIgnoreCase);
                foreach (LoadItem i in chunk)
                {
                    try
                    {
                        Dictionary<string, object> run;
                        string ticket;
                        runs.TryGetValue(i.RunId, out run);
                        tickets.TryGetValue(i.RunId, out ticket);
                        swept |= Apply(db, i, run, ticket ?? "", me);
                    }
                    catch (Exception ex)
                    {
                        _log.Log(me + " FOLLOW : " + Name(i) + " - " + ex.GetType().Name + ": " + Short(ex.Message, 300) + " (looked at again next round)");
                    }
                }
            }

            return swept;
        }

        /// <summary>One file against its run's state. Returns true when the file closed (the archive sweep should run).</summary>
        private bool Apply(Db db, LoadItem i, Dictionary<string, object> run, string ticket, string me)
        {
            double idle = (DateTime.Now - i.LastChange).TotalMinutes;
            if (run == null)
            {
                Set(i, LoadState.Stuck, "its run " + i.RunId + " is gone (purged or rolled back by someone)");
                _log.Log(me + " STUCK : " + Name(i) + " - " + i.Reason);
                return false;
            }

            string status = run.S("STATUS").ToUpperInvariant();
            if (status != i.RunStatus)
            {
                i.RunStatus = status;
                i.LastChange = DateTime.Now;
            }

            if (status == "COMPLETE" || status == "OK")
            {
                i.Rows = run.L("ROWS_WRITTEN");
                if (!Lanes)
                {
                    StagingDq(db, i, run, me);
                }
                else
                {
                    i.Dq = "PIPELINE"; // loaded by the pipeline's own path, which runs its DQ gates itself
                }

                ResetOdd(i);
                i.Seconds = (DateTime.Now - i.Started).TotalSeconds;
                Set(i, LoadState.Loaded, "");
                _log.Log(me + " LOADED : " + Name(i) + " run " + i.RunId + ", " + i.Rows + " row(s), " + Math.Round(i.Seconds) + " s");
                return true;
            }

            if (status == "FAILED" || status == "QUARANTINED")
            {
                Rollback(db, i, me, status);
                return true;
            }

            if (run.S("ROUTE").Equals("EXCEPTION", StringComparison.OrdinalIgnoreCase) && i.State != LoadState.Exception && ticket.Length == 0)
            {
                string why = db.Select("SELECT ERROR_CODE, MESSAGE FROM " + db.Dex("AUD_ERROR_LOG") + " WHERE RUN_ID = ? ORDER BY CREATED_AT DESC LIMIT 1", i.RunId)
                    .Select(r => r.S("ERROR_CODE") + ": " + Short(r.S("MESSAGE"), 200)).FirstOrDefault() ?? "";
                Set(i, LoadState.Exception, "the pipeline routed it to its exception path (the one-at-a-time task graph)" + (why.Length > 0 ? " - " + why : ""));
                _log.Log(me + " EXCEPTION : " + Name(i) + " - " + i.Reason + ". Followed to the end.");
                CountOdd(i, why);
                return false;
            }

            if (ticket.Length > 0)
            {
                if (i.State != LoadState.Held)
                {
                    Set(i, LoadState.Held, "waiting on a HITL " + ticket + " ticket; it carries on by itself once someone resolves it");
                    _log.Log(me + " HELD : " + Name(i) + " - " + i.Reason + ". Its client's next file waits.");
                }

                return false;
            }

            // only a file the fast path holds can be stuck: the exception queue and HITL holds move at their own pace
            if (i.State == LoadState.Pending && idle > _bulk.StuckMinutes)
            {
                Set(i, LoadState.Stuck, "run " + i.RunId + " has stayed " + status + " for " + Math.Round(idle) + " min; left as it is for a person " +
                                        "(BulkLoader.exe recover lists it)");
                _log.Log(me + " STUCK : " + Name(i) + " - " + i.Reason);
            }

            return false;
        }

        /// <summary>
        /// The pre-ingestion file profile the per-run graph takes right after FILE_RECEIVE (task DQ_PROFILE_FILE) and the
        /// batch path does not: SP_DQ_PROFILE_FILE profiles every not-yet-profiled file still on the Landing stage, so the
        /// STAGING gate's FILE_PRE_* checks have their numbers. Idempotent and observe-only; one worker at a time (another
        /// worker's call profiles our files too); a failure never stops a load.
        /// </summary>
        private void Profile(Db db, string me)
        {
            if (!Monitor.TryEnter(_profiling))
            {
                return;
            }

            try
            {
                db.Call("CALL " + db.Dex("SP_DQ_PROFILE_FILE") + "()");
            }
            catch (Exception ex)
            {
                _log.Log(me + " DQ : the file profiler did not run (" + Short(ex.Message, 200) + "); the FILE_PRE_* checks of these files will read SKIP.");
            }
            finally
            {
                Monitor.Exit(_profiling);
            }
        }

        /// <summary>The STAGING DQ layer the per-run graph runs in STAGE_FINISH and the batch path does not: the same
        /// procedure call, so the run carries all four layers (LANDING, STAGING, MDM1, RUN).</summary>
        private void StagingDq(Db db, LoadItem i, Dictionary<string, object> run, string me)
        {
            try
            {
                if (db.Select("SELECT 1 FROM " + db.Dex("AUD_DQ_CHECK") + " WHERE RUN_ID = ? AND LAYER = 'STAGING' LIMIT 1", i.RunId).Count == 0)
                {
                    db.Call("CALL " + db.Dex("SP_DQ_GATE") + "(?, ?, ?, ?, 'STAGING')", i.RunId, run.S("CLIENT_ID"), run.S("SERVICE_LINE"), run.S("FILE_TYPE"));
                }
            }
            catch (Exception ex)
            {
                _log.Log(me + " DQ : " + Name(i) + " - the STAGING DQ gate did not run (" + Short(ex.Message, 200) + "); the file is loaded.");
            }
        }

        private void Rollback(Db db, LoadItem i, string me, string status)
        {
            Rollback(db, i, me, status, LoadState.RolledBack, null);
        }

        /// <summary>Back a run out with the pipeline's own SP_ROLLBACK_RUN (its MDM, staging and landing rows), move its stage
        /// copy to quarantine and put its File Intake row back with the reason. target = ROLLED_BACK (a failure) or
        /// FOR_A_PERSON (a file issue: not a failure of the load). A run this load took over (Adopted) keeps its File Intake
        /// row as the earlier load left it.</summary>
        private void Rollback(Db db, LoadItem i, string me, string status, string target, string given)
        {
            if (Lanes && i.RunId.Length > 0)
            {
                try
                {
                    Bulk(db, "DISCARD", new[] { i.RunId }, ""); // its private staging tables, if any (nothing else)
                }
                catch (Exception ex)
                {
                    _log.Log(me + " ROLLBACK : " + Name(i) + " - private staging tables not dropped (" + Short(ex.Message, 150) + "); they hold no live data");
                }
            }

            List<Dictionary<string, object>> errs = db.Select(
                "SELECT ERROR_CODE, MESSAGE FROM " + db.Dex("AUD_ERROR_LOG") + " WHERE RUN_ID = ? AND COALESCE(ERROR_CLASS, '') NOT IN ('INFO', 'WARNING') " +
                "AND ERROR_CODE NOT LIKE 'DQ_GATE%' ORDER BY CREATED_AT DESC LIMIT 1", i.RunId);
            string why = given ?? (errs.Count > 0 ? errs[0].S("ERROR_CODE") + ": " + Short(errs[0].S("MESSAGE"), 300) : "run " + status + " with no error logged");
            string rb = db.Call("CALL " + db.Dex("SP_ROLLBACK_RUN") + "(?, ?, ?, ?, TRUE, TRUE, TRUE, FALSE, '')", i.ClientId, i.RunId,
                Short(_batchTag + ": file failed (" + why + ")", 900), "BULKLOADER_" + _who);
            Match st = Regex.Match(rb, "\"status\"\\s*:\\s*\"([A-Z_]+)\"");
            bool backedOut = st.Success && st.Groups[1].Value == "OK";
            if (st.Success && st.Groups[1].Value == "RUN_NOT_FOUND" && i.RunId.Length > 0)
            {
                // a run this load registered and claimed but the pipeline never started: SP_ROLLBACK_RUN does not know it,
                // and its claim row alone kept it alive (2026-12-13: BANTIMS 0202 RECALL, 57 times). Nothing of it was
                // landed, staged or merged, so removing that one control row is the whole back-out.
                backedOut = db.Exec("DELETE FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ? AND BATCH_ID = RUN_ID AND STATUS IN ('BATCH_CLAIMED', ?) " +
                                    "AND COALESCE(ROWS_WRITTEN, 0) = 0", i.RunId, Held) == 1;
                if (backedOut)
                {
                    _log.Log(me + " ROLLBACK : " + Name(i) + " - run " + i.RunId + " was claimed but never started by the pipeline; its control row was removed.");
                }
                else if (db.Select("SELECT 1 FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ? AND STATUS IN ('QUARANTINED', 'FAILED') AND COALESCE(ROWS_WRITTEN, 0) = 0",
                             i.RunId).Count > 0)
                {
                    // 2026-12-26: the pipeline quarantined (or failed) the run before any step it audits (an Excel file it could not
                    // open: EXCEL_CONVERT_FAILED): nothing was written anywhere, and its control row is the pipeline's own record of
                    // that. Nothing to back out - this is not a ROLLBACK INCOMPLETE.
                    backedOut = true;
                    _log.Log(me + " ROLLBACK : " + Name(i) + " - run " + i.RunId + " was stopped by the pipeline before any step (nothing written); nothing to back out.");
                }
            }

            if (!backedOut && i.RunId.Length > 0 && rb.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                backedOut = FallbackBackout(db, i, me, rb);
            }

            List<string> left = new List<string>();
            if (!backedOut)
            {
                left.Add("rollback: " + Short(rb, 300));
            }

            // its stage copy out of LANDING_STAGE (the pipeline's own move, as ARCHIVE_SWEEP does for a quarantined file),
            // so registration can never pick it up again; already moved by the sweep = fine
            try
            {
                // stage names with the database: SP_STAGE_MOVE runs as the caller, and this session has no current database
                // ("Cannot perform STAGE GET. This session does not have a current database", 2026-12-13)
                db.Call("CALL " + db.Dex("SP_STAGE_MOVE") + "(?, ?, ?)", i.RelativePath, "@" + db.Dex(_cfg.SnowflakeStage), "@" + db.Dex("QUARANTINE_STAGE"));
            }
            catch (Exception ex)
            {
                _log.Log(me + " ROLLBACK : " + Name(i) + " - stage copy not moved (" + Short(ex.Message, 150) + "; already moved by the archive sweep?)");
            }

            bool person = target == LoadState.Person;
            string what = person ? "needs a person (" + why + ")" : "failed (" + why + ")";
            try
            {
                if (i.Adopted)
                {
                    db.InTransaction(new List<KeyValuePair<string, object[]>>
                    {
                        Activity(db, i, "INGESTION", "FAILED", "Run " + i.RunId + " " + what + "; " + (backedOut ? "rolled back" : "ROLLBACK INCOMPLETE"))
                    });
                }
                else
                {
                    db.InTransaction(new List<KeyValuePair<string, object[]>>
                    {
                        Restore(db, i, "BulkLoader: run " + i.RunId + " " + what + (backedOut ? "; rolled back" : "; ROLLBACK INCOMPLETE")),
                        Refresh(db, i),
                        Activity(db, i, "INGESTION", "FAILED", "Run " + i.RunId + " " + what + "; " + (backedOut ? "rolled back, file put back as it was" : "ROLLBACK INCOMPLETE"))
                    });
                }
            }
            catch (Exception ex)
            {
                left.Add("File Intake not updated (" + Short(ex.Message, 150) + ")");
            }

            i.Seconds = (DateTime.Now - i.Started).TotalSeconds;
            if (left.Count == 0)
            {
                Set(i, person ? LoadState.Person : LoadState.RolledBack, "run " + i.RunId + " " + what + "; rolled back (SP_ROLLBACK_RUN: nothing of it is in MDM), " +
                    "its stage copy moved to quarantine" + (i.Adopted ? "" : ", and its File Intake row is back as it was, with the reason"));
            }
            else
            {
                Set(i, LoadState.Stuck, "run " + i.RunId + " failed (" + why + "); CLEAN-UP INCOMPLETE: " + string.Join("; ", left));
            }

            _log.Log(me + " " + i.State + " : " + Name(i) + " - " + i.Reason);
            ClientBreaker(i);
        }

        /// <summary>
        /// 2026-12-26: SP_ROLLBACK_RUN fails as a whole when one table its feed's config names does not exist (a stale
        /// CFG_STG_MAPPING pointer; 31 runs were left ROLLBACK INCOMPLETE on 2026-12-24 and had to be backed out by hand).
        /// When nothing of the run reached MDM (no merge statistics, no completed MDM step), its rows are removed here from
        /// the client's landing and staging tables that exist and carry RUN_ID - every delete is scoped to this one run - and
        /// its control rows go, which is what SP_ROLLBACK_RUN would have removed. Anything that reached MDM stays for a person.
        /// </summary>
        private bool FallbackBackout(Db db, LoadItem i, string me, string rb)
        {
            try
            {
                string done;
                bool ok = Recover.FallbackDelete(db, i.RunId, i.ClientId, out done);
                _log.Log(me + " ROLLBACK : " + Name(i) + " - SP_ROLLBACK_RUN failed on a table that does not exist (" + Short(rb, 160) + "); BulkLoader fallback: " + done +
                         (ok ? "" : "; left for a person"));
                return ok;
            }
            catch (Exception ex)
            {
                _log.Log(me + " ROLLBACK : " + Name(i) + " - the fallback back-out failed too (" + ex.GetType().Name + ": " + Short(ex.Message, 200) + "); left for a person.");
                return false;
            }
        }

        /// <summary>A client whose files keep failing is stopped (its other files are not started); the rest go on.</summary>
        private void ClientBreaker(LoadItem i)
        {
            if (Lanes)
            {
                return; // lanes: one client's failures never stop its other files (bulkStopAfterFailures still guards the load)
            }

            lock (_gate)
            {
                int failed;
                _clientFailedInARow.TryGetValue(i.ClientId, out failed);
                if (failed < _bulk.StopClientAfterFailures)
                {
                    return;
                }

                int n = 0;
                foreach (LoadItem x in _items.Where(x => string.Equals(x.ClientId, i.ClientId, StringComparison.OrdinalIgnoreCase) && x.State == LoadState.Waiting))
                {
                    x.State = LoadState.Skipped;
                    x.Reason = "its client stopped after " + failed + " failed file(s) in a row (bulkStopClientAfterFailures): look at those first";
                    n++;
                }

                if (n > 0)
                {
                    _log.Log("CLIENT STOPPED : " + i.ClientId + " - " + failed + " failed file(s); its " + n + " other file(s) are not started.");
                }
            }
        }

        private void Sweep(Db db, string me)
        {
            try
            {
                db.Exec("EXECUTE TASK " + db.Dex("ARCHIVE_SWEEP"));
            }
            catch (Exception ex)
            {
                // already running (another worker or the pipeline kicked it): that run sweeps our files too
                if (ex.Message.IndexOf("already", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    _log.Log(me + " SWEEP : " + Short(ex.Message, 200) + " (the next sweep archives the files)");
                }
            }
        }

        private void Set(LoadItem i, string state, string reason)
        {
            lock (_gate)
            {
                if (i.State != state)
                {
                    _lastProgress = DateTime.Now;
                    int c;
                    _clientFailedInARow.TryGetValue(i.ClientId, out c);
                    if (LoadState.StopsLoad.Contains(state))
                    {
                        _failedInARow++;
                        _failedFeeds.Add(FeedKey(i));
                        _clientFailedInARow[i.ClientId] = c + 1;
                    }
                    else if (state == LoadState.Loaded)
                    {
                        _failedInARow = 0;
                        _failedFeeds.Clear();
                        _clientFailedInARow[i.ClientId] = 0;
                    }
                }

                if (state == LoadState.Ready && i.State != LoadState.Ready)
                {
                    i.ReadyAt = DateTime.Now;
                }

                i.State = state;
                i.Reason = reason;
                i.LastChange = DateTime.Now;
                i.UpdatedAt = Now();
            }
        }

        // ================================================================================================ resume

        /// <summary>
        /// Before anything starts: every file this load (or an interrupted one) left half-prepared is put right from the
        /// database's state - a claim without a run is undone, a held run whose upload is not known is undone (stage copy
        /// removed, run deleted, claim undone), an uploaded held run is released. Files already released are followed.
        /// </summary>
        private void Reconcile(bool lanes = false)
        {
            List<LoadItem> check = _items.Where(i => i.State != LoadState.Skipped && !LoadState.Terminal.Contains(i.State)).ToList();
            Dictionary<long, string> ingest = new Dictionary<long, string>();
            foreach (List<LoadItem> chunk in Chunks(check, 200))
            {
                foreach (Dictionary<string, object> r in _db.Select("SELECT DETAIL_ID, INGESTION_STATUS FROM " + _db.Dex(_cfg.DetailTable) + " WHERE DETAIL_ID IN (" +
                                                                    Marks(chunk.Count) + ")", chunk.Select(i => (object)i.DetailId).ToArray()))
                {
                    ingest[r.L("DETAIL_ID")] = r.S("INGESTION_STATUS");
                }
            }

            int fixedN = 0;
            foreach (LoadItem i in check)
            {
                string ing;
                ingest.TryGetValue(i.DetailId, out ing);
                if (i.State == LoadState.Waiting && ing != BulkMark)
                {
                    continue;
                }

                Dictionary<string, object> run = _db.Select("SELECT RUN_ID, STATUS FROM " + _db.Dex("CTL_LANDING_LOAD") + " WHERE SOURCE_FILE_NAME = ? ORDER BY CREATED_AT DESC LIMIT 1",
                    i.RelativePath).FirstOrDefault();

                if (run == null && (ing == BulkMark || i.State == LoadState.Claimed))
                {
                    Unclaim(_db, i, "an interrupted load claimed it; put back before it was registered");
                    Set(i, LoadState.Waiting, "");
                    fixedN++;
                    continue;
                }

                if (run != null && run.S("STATUS") == Held)
                {
                    i.RunId = run.S("RUN_ID");
                    if (i.State == LoadState.Staged && lanes)
                    {
                        // the lanes engine keeps uploaded files held until a landing lane takes them
                    }
                    else if (i.State == LoadState.Staged)
                    {
                        _db.Exec("UPDATE " + _db.Dex("CTL_LANDING_LOAD") + " SET STATUS = 'PENDING' WHERE RUN_ID = ? AND STATUS = ?", i.RunId, Held);
                        Set(i, LoadState.Pending, "");
                    }
                    else
                    {
                        try
                        {
                            _db.Exec("REMOVE '@" + _db.Database + ".DEX." + _cfg.SnowflakeStage + "/" + i.RelativePath + "'");
                            _db.Exec("DELETE FROM " + _db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ? AND STATUS = ?", i.RunId, Held);
                            i.RunId = "";
                            Unclaim(_db, i, "an interrupted load left it half-prepared; put back");
                            Set(i, LoadState.Waiting, "");
                        }
                        catch (Exception ex)
                        {
                            Set(i, LoadState.Stuck, "an interrupted load left it half-prepared and it could not be put back: " + Short(ex.Message, 200));
                        }
                    }

                    fixedN++;
                    continue;
                }

                if (run != null && i.InFlight)
                {
                    i.RunId = run.S("RUN_ID");
                    if (lanes)
                    {
                        continue; // Resync maps it from its run
                    }

                    if (i.State == LoadState.Claimed || i.State == LoadState.Registered || i.State == LoadState.Staged)
                    {
                        Set(i, LoadState.Pending, "");
                    }

                    i.LastChange = DateTime.Now;
                }
            }

            if (fixedN > 0)
            {
                _log.Log("RESUME : " + fixedN + " half-prepared file(s) put right from the database before starting.");
            }
        }

        // ================================================================================================ checkpoint + report

        public void Save()
        {
            string path = Path.Combine(_run, StateFile);
            string tmp = path + ".tmp";
            using (StreamWriter w = new StreamWriter(tmp, false, new UTF8Encoding(false)))
            {
                w.WriteLine(string.Join(",", StateColumns));
                foreach (LoadItem i in _items)
                {
                    w.WriteLine(string.Join(",", new[]
                    {
                        L(i.DetailId), L(i.FolderId), L(i.HeaderId), i.ClientId, i.Feed, L(i.Seq), i.BusinessDate, i.FileName, i.CurrentPath, i.StageFolder,
                        i.StageFileName, i.OrigFileStatus, i.OrigApproval, i.OrigIngestion, L(i.Shard), i.State, i.RunId, i.RunStatus, L(i.Rows), i.Archived,
                        i.StartedAt, i.UpdatedAt, Math.Round(i.Seconds).ToString(CultureInfo.InvariantCulture), i.Reason, i.Dq, L(i.Attempts), i.Need,
                        i.Adopted ? "Y" : "", i.RenameTo, Math.Round(i.SizeKb).ToString(CultureInfo.InvariantCulture), L(i.Priority), L(i.StuckCuts)
                    }.Select(Csv)));
                }
            }

            if (File.Exists(path))
            {
                File.Replace(tmp, path, null);
            }
            else
            {
                File.Move(tmp, path);
            }
        }

        public static List<LoadItem> Load(string folder)
        {
            string path = Path.Combine(folder, StateFile);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("No " + StateFile + " in " + folder + " - --resume needs the folder of an earlier load.");
            }

            List<string[]> rows = CsvRead(File.ReadAllText(path));
            string[] h = rows[0];
            Func<string[], string, string> col = (r, n) =>
            {
                int k = Array.IndexOf(h, n);
                return k >= 0 && k < r.Length ? r[k] : "";
            };
            return rows.Skip(1).Select(r => new LoadItem
            {
                DetailId = long.Parse(col(r, "DETAIL_ID"), CultureInfo.InvariantCulture), FolderId = long.Parse(col(r, "FOLDER_ID"), CultureInfo.InvariantCulture),
                HeaderId = long.Parse(col(r, "HEADER_ID"), CultureInfo.InvariantCulture), ClientId = col(r, "CLIENT_ID"), Feed = col(r, "FEED"),
                Seq = int.Parse("0" + col(r, "SEQ"), CultureInfo.InvariantCulture), BusinessDate = col(r, "BUSINESS_DATE"), FileName = col(r, "FILE_NAME"),
                CurrentPath = col(r, "CURRENT_PATH"), StageFolder = col(r, "STAGE_FOLDER"), StageFileName = col(r, "STAGE_FILE_NAME"),
                OrigFileStatus = col(r, "ORIG_FILE_STATUS"), OrigApproval = col(r, "ORIG_APPROVAL"), OrigIngestion = col(r, "ORIG_INGESTION"),
                State = col(r, "STATE"), RunId = col(r, "RUN_ID"), RunStatus = col(r, "RUN_STATUS"), Rows = long.Parse("0" + col(r, "ROWS"), CultureInfo.InvariantCulture),
                Archived = col(r, "ARCHIVED"), StartedAt = col(r, "STARTED_AT"), UpdatedAt = col(r, "UPDATED_AT"),
                Seconds = double.Parse("0" + col(r, "SECONDS"), CultureInfo.InvariantCulture), Reason = col(r, "REASON"),
                Dq = col(r, "DQ"), Attempts = int.Parse("0" + col(r, "ATTEMPTS"), CultureInfo.InvariantCulture), Need = col(r, "NEED"),
                Adopted = col(r, "ADOPTED") == "Y", RenameTo = col(r, "RENAME_TO"),
                SizeKb = double.Parse("0" + col(r, "SIZE_KB"), CultureInfo.InvariantCulture),
                // an older checkpoint has no PRIORITY column: every file counts as priority 1 (the order it had)
                Priority = col(r, "PRIORITY").Length > 0 ? int.Parse(col(r, "PRIORITY"), CultureInfo.InvariantCulture) : 1,
                StuckCuts = int.Parse("0" + col(r, "STUCK_CUTS"), CultureInfo.InvariantCulture),
                Started = DateTime.Now, LastChange = DateTime.Now
            }).ToList();
        }

        private void Report()
        {
            // archive: the sweep writes COMPLETED back to File Intake and moves the stage copy; ShareNormalizer then archives the server copy
            List<LoadItem> loaded = _items.Where(i => i.State == LoadState.Loaded).ToList();
            foreach (List<LoadItem> chunk in Chunks(loaded, 200))
            {
                foreach (Dictionary<string, object> r in _db.Select("SELECT DETAIL_ID, INGESTION_STATUS, FILE_STATUS, ARCHIVE_PATH FROM " + _db.Dex(_cfg.DetailTable) +
                                                                    " WHERE DETAIL_ID IN (" + Marks(chunk.Count) + ")", chunk.Select(i => (object)i.DetailId).ToArray()))
                {
                    LoadItem i = chunk.First(it => it.DetailId == r.L("DETAIL_ID"));
                    string fs = r.S("FILE_STATUS").ToUpperInvariant();
                    i.Archived = fs == "ARCHIVED" || r.S("ARCHIVE_PATH").Length > 0 ? "Y (server copy archived)"
                        : r.S("INGESTION_STATUS").ToUpperInvariant() == "COMPLETED" ? "COMPLETED in File Intake; ShareNormalizer's archive service moves the server copy"
                        : "not yet (the archive sweep writes it back)";
                }
            }

            Save();
            XlsxWriter x = new XlsxWriter();
            XlsxWriter.Sheet sum = x.AddSheet("Summary");
            sum.Headers.AddRange(new[] { "Item", "Value" });
            sum.AddRow("Database", _db.Database);
            sum.AddRow("Run folder", _run);
            sum.AddRow("Approved as", _who);
            sum.AddRow("Engine", Lanes ? "lanes (DEX.SP_BULK_PROCESS): " + _bulk.Workers + " lanes, " + _bulk.LandLanes + " landing per client, merge " +
                                         _bulk.MergeBatch + " per call, " + _bulk.DqLanesEffective + " DQ lanes"
                : "batch (DEX.SP_BATCH_PROCESS): " + _bulk.Workers + " workers, " + _bulk.FilesPerClient + " files per client per call");
            sum.AddRow("Warehouse", _cfg.SnowflakeWarehouse);
            foreach (IGrouping<string, LoadItem> g in _items.GroupBy(i => i.State).OrderBy(g => g.Key))
            {
                sum.AddRow(g.Key, g.Count());
            }

            sum.AddRow("Rows loaded into MDM", loaded.Sum(i => i.Rows));
            sum.AddRow("Loaded files whose DQ gates have run", loaded.Count(i => i.Dq.Length > 0));
            if (loaded.Count > 0)
            {
                sum.AddRow("Average seconds per file", Math.Round(loaded.Average(i => i.Seconds)));
            }

            if (_stop)
            {
                sum.AddRow("Stopped because", _stopWhy);
            }

            XlsxWriter.Sheet clients = x.AddSheet("Clients");
            clients.Headers.AddRange(new[] { "CLIENT_ID", "Files", "Loaded", "Rows", "In flight", "Waiting", "Failed / rolled back / stuck", "Skipped" });
            foreach (IGrouping<string, LoadItem> g in _items.GroupBy(i => i.ClientId, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
            {
                clients.AddRow(g.Key, g.Count(), g.Count(i => i.State == LoadState.Loaded), g.Where(i => i.State == LoadState.Loaded).Sum(i => i.Rows),
                    g.Count(i => i.InFlight), g.Count(i => i.State == LoadState.Waiting), g.Count(i => LoadState.Bad.Contains(i.State)), g.Count(i => i.State == LoadState.Skipped));
            }

            XlsxWriter.Sheet person = x.AddSheet("For a person");
            person.Headers.AddRange(new[] { "CLIENT_ID", "FEED", "BUSINESS_DATE", "FILE_NAME", "DETAIL_ID", "STATE", "RUN_ID", "WHAT TO DO" });
            foreach (LoadItem i in _items.Where(i => i.State == LoadState.Person || LoadState.Bad.Contains(i.State) ||
                                                     (i.State == LoadState.Skipped && !i.Reason.StartsWith("not started", StringComparison.Ordinal)))
                         .OrderBy(i => i.ClientId).ThenBy(i => i.Order, StringComparer.Ordinal))
            {
                person.AddRow(i.ClientId, i.Feed, i.BusinessDate, i.FileName, i.DetailId, i.State, i.RunId, i.Reason);
            }

            XlsxWriter.Sheet files = x.AddSheet("Files");
            files.Headers.AddRange(StateColumns);
            foreach (LoadItem i in _items)
            {
                files.AddRow(i.DetailId, i.FolderId, i.HeaderId, i.ClientId, i.Feed, i.Seq, i.BusinessDate, i.FileName, i.CurrentPath, i.StageFolder, i.StageFileName,
                    i.OrigFileStatus, i.OrigApproval, i.OrigIngestion, i.Shard, i.State, i.RunId, i.RunStatus, i.Rows, i.Archived, i.StartedAt, i.UpdatedAt,
                    Math.Round(i.Seconds), i.Reason, i.Dq, i.Attempts, i.Need, i.Adopted ? "Y" : "", i.RenameTo);
            }

            if (_cost != null)
            {
                _cost.Report(x, loaded.Count, loaded.Sum(i => i.Rows));
            }

            string report = Path.Combine(_run, "load_report.xlsx");
            x.Save(report);
            Status();
            _log.Log("REPORT : " + report);
        }

        // ================================================================================================ helpers

        private static KeyValuePair<string, object[]> Stmt(string sql, params object[] args)
        {
            return new KeyValuePair<string, object[]>(sql, args);
        }

        private static string Name(LoadItem i)
        {
            return i.ClientId + "/" + i.Feed + " " + i.FileName + " (DETAIL_ID " + i.DetailId + ")";
        }

        private static string Now()
        {
            return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static string L(long v)
        {
            return v.ToString(CultureInfo.InvariantCulture);
        }

        private static string Short(string s, int n)
        {
            s = (s ?? "").Replace('\r', ' ').Replace('\n', ' ');
            return s.Length <= n ? s : s.Substring(0, n);
        }

        private static string Marks(int n)
        {
            return string.Join(", ", Enumerable.Repeat("?", n));
        }

        private static IEnumerable<List<T>> Chunks<T>(List<T> list, int size)
        {
            for (int k = 0; k < list.Count; k += size)
            {
                yield return list.Skip(k).Take(size).ToList();
            }
        }

        private static string Csv(string v)
        {
            v = v ?? "";
            return v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }

        private static List<string[]> CsvRead(string text)
        {
            List<string[]> rows = new List<string[]>();
            List<string> field = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool quoted = false;
            for (int k = 0; k < text.Length; k++)
            {
                char c = text[k];
                if (quoted)
                {
                    if (c == '"' && k + 1 < text.Length && text[k + 1] == '"')
                    {
                        cur.Append('"');
                        k++;
                    }
                    else if (c == '"')
                    {
                        quoted = false;
                    }
                    else
                    {
                        cur.Append(c);
                    }
                }
                else if (c == '"')
                {
                    quoted = true;
                }
                else if (c == ',')
                {
                    field.Add(cur.ToString());
                    cur.Clear();
                }
                else if (c == '\n' || c == '\r')
                {
                    if (c == '\r' && k + 1 < text.Length && text[k + 1] == '\n')
                    {
                        k++;
                    }

                    field.Add(cur.ToString());
                    cur.Clear();
                    if (field.Any(f => f.Length > 0))
                    {
                        rows.Add(field.ToArray());
                    }

                    field = new List<string>();
                }
                else
                {
                    cur.Append(c);
                }
            }

            field.Add(cur.ToString());
            if (field.Any(f => f.Length > 0))
            {
                rows.Add(field.ToArray());
            }

            return rows;
        }
    }
}
