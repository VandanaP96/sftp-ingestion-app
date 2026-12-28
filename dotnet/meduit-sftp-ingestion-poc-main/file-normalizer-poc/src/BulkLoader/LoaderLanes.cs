using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Services;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// The lanes engine (bulkEngine=lanes, 2026-12-13). The batch engine loaded one client's files one after another inside
    /// one SP_BATCH_PROCESS call (about 3.5 minutes each, so BVHS's 1,096 files alone took days). Here the same pipeline
    /// steps run through DEX.SP_BULK_PROCESS, one step per call, so the steps of one client overlap:
    ///   PREPARE  claim in File Intake, register the run held (BULK_QUEUED), upload - as before
    ///   LAND     up to bulkLandLanes files of a client at once: detect, resolve, config, the column map of the feed's first
    ///            file reused (the template), land into the landing table (copy + run stamp in one transaction) and - same
    ///            call - stage into the file's OWN private copy of the STG2 table (bulkStagePrivate), so nothing shared is
    ///            altered while files of one client run side by side
    ///   FULL     the serial step for the first file of every column layout (the real column map and its gate), FACS and
    ///            copy-over feeds (merged and closed there), and a run taken over from a cut-off call; the client's other
    ///            files do not land meanwhile
    ///   STAGE    landing table -> STG2 on the serial lane, only for a file that cannot stage privately (its STG2 does not
    ///            exist yet); PSTAGE = a landed file staged privately on a landing lane (after a restart)
    ///   MERGE    the client's serial lane: publishes each staged file's private rows into the real STG2 (one transaction per
    ///            file), then merges up to bulkMergeBatch staged files of a feed together (keep every row) and closes each.
    ///            Date order is NOT required (2026-12-13): any staged files go, oldest first inside the call, and a file
    ///            that is late or failed never holds the others back. Every file's rows go in whole, each by one statement.
    ///   DQ       the four DQ gates of loaded files on their own lanes (observe-only, so they are off the critical path)
    /// A file the fast path cannot load (columns not covered by a confirmed mapping, no single enable, FACS layout not
    /// confirmed) is backed out and listed FOR_A_PERSON; nothing else waits for it. bulkFeedPauseAfter such files in a row
    /// move the feed's other files to the end of the queue (still loaded). A step that fails for a passing reason is tried
    /// again (bulkMaxRetries); a file issue goes to a person at once.
    /// </summary>
    internal sealed partial class Loader
    {
        private sealed class Job
        {
            public string Kind = "";
            public string Client = "";
            public List<LoadItem> Items = new List<LoadItem>();
        }

        private static readonly HashSet<string> SerialKinds = new HashSet<string> { "FULL", "STAGE", "MERGE" };

        // steps that read the client's landing table and must not overlap its FULL (counted in _landBusy)
        private static readonly HashSet<string> LandKinds = new HashSet<string> { "LAND", "PSTAGE" };

        private readonly HashSet<LoadItem> _busy = new HashSet<LoadItem>();

        // 2026-12-28 watchdog: the pipeline call each lane is in, so a call that runs far past its size budget can be cut
        private sealed class CallWatch
        {
            public IDbCommand Cmd;
            public DateTime Start = DateTime.Now;
            public string Mode = "";
            public double Kb;
            public int BudgetMinutes;
            public volatile bool Cut;
        }

        private readonly Dictionary<Job, CallWatch> _watches = new Dictionary<Job, CallWatch>();

        [ThreadStatic]
        private static Job _laneJob;

        // 2026-12-28: the hourly plan running in the background, and whether one is under way (the lanes stay up meanwhile)
        private System.Threading.Tasks.Task<List<LoadItem>> _replanTask;
        private volatile bool _replanning;
        private readonly HashSet<string> _serialBusy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _landBusy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _primed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _serialOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _wantFull = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int _dqBusy;
        private int _prepBusy;
        private int _callErrorsInARow;
        private volatile bool _sweepDue;

        // Team first (2026-12-18): no new bulk file starts while the team's own approved files wait for the pipeline.
        private volatile bool _teamHold;
        private string _teamWhy = "";
        private string _teamSig = "";
        private DateTime _teamSigSince = DateTime.Now;
        private DateTime _teamHoldSince = DateTime.Now;
        private bool _teamStalled;
        private volatile bool _noTransactions;

        // A feed whose files keep failing with the SAME error is halted for this load: no further file of it is started
        // (2026-12-13: BVHNB rolled back 64 files and BTIMSCNL 60 over ten hours on one error each, until the load-wide
        // breaker stopped everything). The client's other feeds go on; a double-click takes the feed up again.
        private const int FeedHaltAfter = 2;
        private readonly Dictionary<string, string> _halted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _feedErr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _feedErrCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _sameErr = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        private int PrepLanes { get { return Math.Max(2, _bulk.Workers / 4); } }

        private bool Private { get { return _bulk.StagePrivate && !_noTransactions; } }

        // ================================================================================================ run

        private int RunLanes()
        {
            Reconcile(lanes: true);
            Resync(_db, true);
            Ready();
            Save();
            _startedAt = DateTime.Now;
            _loadedAtStart = Count(LoadState.Loaded);
            List<LoadItem> todo = _items.Where(i => i.State == LoadState.Waiting || i.InFlight).ToList();
            _log.Log("LOAD : started (lanes engine, DEX.SP_BULK_PROCESS) - " + todo.Count + " file(s) for " +
                     todo.Select(i => i.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).Count() + " client(s); " + _bulk.Workers + " lane(s): up to " +
                     _bulk.LandLanes + " files of one client landing" + (_bulk.StagePrivate ? " and staging (each into its own table)" : "") + " at once, one merge lane per client (" +
                     "up to " + _bulk.MergeBatch + " staged files per merge, any order), " + _bulk.DqLanesEffective + " DQ lane(s). Files the fast path cannot load go to a person (" + _bulk.ExceptionFiles +
                     "). Warehouse " + _cfg.SnowflakeWarehouse + ". To stop safely create a file named " + StopFile + " in " + _run + ".");

            _cost = new CostMeter(_db, _log, _cfg.SnowflakeWarehouse, _bulk.CreditPriceUsd, _run);
            _cost.Metered();
            _cost.Sample(0, 0);
            StartBackground();
            new Thread(Profiler) { IsBackground = true, Name = "PROFILE" }.Start();
            new Thread(Watchdog) { IsBackground = true, Name = "WATCH" }.Start();
            _log.Log("WATCHDOG : a pipeline call may run " + _bulk.CallBaseMinutes + " min + " + _bulk.CallMinutesPerMb.ToString("0.##", CultureInfo.InvariantCulture) +
                     " min per MB of its files (at most " + _bulk.CallMaxMinutes + " min); a call over that is cut, its files backed out to File Intake and tried " +
                     "again by a later run (a second cut lists the file for a person).");

            List<Thread> lanes = new List<Thread>();
            for (int w = 0; w < _bulk.Workers; w++)
            {
                int n = w;
                Thread t = new Thread(() => Lane(n)) { IsBackground = false, Name = "L" + n.ToString("D2", CultureInfo.InvariantCulture) };
                lanes.Add(t);
                t.Start();
            }

            DateTime lastStatus = DateTime.Now;
            DateTime lastFollow = DateTime.MinValue;
            DateTime lastSample = DateTime.Now;
            DateTime lastCost = DateTime.Now;
            DateTime lastSweep = DateTime.MinValue;
            DateTime lastTeam = DateTime.MinValue;
            if (_bulk.TeamFirst)
            {
                TeamCheck(_db); // before the lanes take their first new file
                lastTeam = DateTime.Now;
            }

            // 2026-12-26: once the lanes are done, files left in the pipeline's hands (a HITL ticket, the exception path) are
            // followed for at most bulkPipelineWaitMinutes without progress, then the load ends and says so. Before, it waited
            // for them forever - the window kept printing STATUS lines for two days while nothing could move without a person.
            DateTime lanesEndedAt = DateTime.MinValue;
            DateTime lastReplan = DateTime.Now;
            while (true)
            {
                ReplanStep(ref lastReplan);
                bool lanesAlive = lanes.Any(t => t.IsAlive);
                if (!lanesAlive)
                {
                    List<LoadItem> inPipeline;
                    lock (_gate)
                    {
                        inPipeline = _items.Where(i => i.State == LoadState.Exception || i.State == LoadState.Held).ToList();
                    }

                    if (_stop || inPipeline.Count == 0)
                    {
                        break;
                    }

                    if (lanesEndedAt == DateTime.MinValue)
                    {
                        lanesEndedAt = DateTime.Now;
                        _log.Log("WAITING : every file this load can move is done; " + inPipeline.Count + " file(s) are in the pipeline's hands (a HITL ticket or its " +
                                 "exception path). They are followed for up to " + _bulk.PipelineWaitMinutes + " min without progress, then the load ends " +
                                 "(the pipeline finishes them by itself once someone acts; the next double-click follows them again).");
                    }

                    DateTime lastMove = inPipeline.Max(i => i.LastChange);
                    if (lastMove < lanesEndedAt)
                    {
                        lastMove = lanesEndedAt;
                    }

                    if ((DateTime.Now - lastMove).TotalMinutes >= _bulk.PipelineWaitMinutes)
                    {
                        _log.Log("WAITING : no progress for " + _bulk.PipelineWaitMinutes + " min on the " + inPipeline.Count + " file(s) in the pipeline's hands; " +
                                 "the load ends here and leaves them to the pipeline: " +
                                 string.Join("; ", inPipeline.Take(20).Select(i => Name(i) + " (" + i.State + ": " + Short(i.Reason, 120) + ")")) +
                                 (inPipeline.Count > 20 ? "; ..." : ""));
                        break;
                    }
                }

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
                    FollowPipelineHeld();
                    lastFollow = DateTime.Now;
                }

                if (_bulk.TeamFirst && (DateTime.Now - lastTeam).TotalSeconds >= _bulk.TeamFirstCheckSeconds)
                {
                    TeamCheck(_db);
                    lastTeam = DateTime.Now;
                }

                if (_sweepDue && (DateTime.Now - lastSweep).TotalSeconds >= 60)
                {
                    _sweepDue = false;
                    Sweep(_db, "MAIN");
                    lastSweep = DateTime.Now;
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

                if ((DateTime.Now - lastStatus).TotalSeconds >= 60)
                {
                    LanesStatus();
                    lastStatus = DateTime.Now;
                }
            }

            if (_sweepDue)
            {
                Sweep(_db, "MAIN");
            }

            BackOutHalted();
            _finished = true;
            _cost.Sample(Count(LoadState.Loaded), LoadedRows());
            _cost.Metered();
            _log.Log(_cost.Line(Count(LoadState.Loaded), LoadedRows()));
            if (_paused.Count > 0)
            {
                _log.Log("PAUSED : " + _paused.Count + " feed(s) (" + string.Join(", ", _paused) + "): " + _bulk.FeedPauseAfter + " or more of their files in a row " +
                         "need a person, so their other files were not started. Look at the files FOR_A_PERSON in the report, then double-click again.");
            }

            foreach (KeyValuePair<string, string> h in _halted)
            {
                _log.Log("HALTED : " + h.Key + " - " + h.Value + ". Its files not loaded yet are left as they are (nothing half-done); fix the cause, then " +
                         "double-click to continue them.");
                foreach (LoadItem i in _items.Where(x => x.State == LoadState.Waiting && string.Equals(FeedKey(x), h.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    i.Reason = "not started: its feed was halted (" + Short(h.Value, 200) + "); a double-click continues";
                }
            }

            foreach (LoadItem i in _items.Where(x => x.State == LoadState.Waiting && _stop && !_halted.ContainsKey(FeedKey(x))))
            {
                i.Reason = "not started: the load was stopped (" + _stopWhy + "); a double-click continues";
            }

            if (_items.Any(i => i.InFlight))
            {
                _log.Log("STOP : " + _items.Count(i => i.InFlight) + " file(s) are part-way (uploaded, landed or staged and held for this load; nothing else " +
                         "takes them). A double-click continues each from where it is.");
            }

            Report();
            LanesStatus();
            return _items.Any(i => LoadState.Bad.Contains(i.State)) ? 1 : 0;
        }

        private void Lane(int w)
        {
            string me = "L" + w.ToString("D2", CultureInfo.InvariantCulture);
            try
            {
                using (Db db = new Db(_cfg, _log, readOnly: false))
                using (StageUploadService upload = new StageUploadService(_cfg, _log, new WorkflowRuntimeStatistics()))
                {
                    while (true)
                    {
                        if (!_stop && StopCount() >= _bulk.StopAfterFailures)
                        {
                            RequestStop(StopCount() + " different feed(s) in a row failed or were rolled back, with no file loaded in between (bulkStopAfterFailures=" + _bulk.StopAfterFailures + ")");
                        }

                        Job j = Next();
                        if (j == null)
                        {
                            if (_stop || (LanesDone() && !_replanning))
                            {
                                break;
                            }

                            Thread.Sleep(2000);
                            continue;
                        }

                        try
                        {
                            _laneJob = j;
                            Do(db, upload, j, me);
                            _callErrorsInARow = 0;
                        }
                        catch (Exception ex)
                        {
                            CallWatch cut;
                            lock (_watches)
                            {
                                _watches.TryGetValue(j, out cut);
                            }

                            if (cut != null && cut.Cut)
                            {
                                CutByWatchdog(db, j, cut, me);
                            }
                            else
                            {
                                CallFailed(j, ex, me);
                            }
                        }
                        finally
                        {
                            _laneJob = null;
                            lock (_watches)
                            {
                                _watches.Remove(j);
                            }

                            Done(j);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Log(me + " STOPPED : " + ex.GetType().Name + ": " + Short(ex.Message, 300) + " - its files stay where they are; a double-click continues them.");
                RequestStop("lane " + me + " stopped: " + Short(ex.Message, 200));
            }
        }

        /// <summary>
        /// Team first: looks at the team's queue - PENDING runs that are not this load's (the one-at-a-time FILE_RECEIVE path the
        /// team's files take) and files approved in File Intake in the last day that are not uploaded yet - and holds new bulk
        /// files while there are any. Read only. A failed look never holds the load; a queue that has not moved for
        /// bulkTeamFirstStallMinutes releases the hold until it moves again.
        /// </summary>
        private void TeamCheck(Db db)
        {
            int pending;
            int approved;
            string oldestRun;
            string oldestAt;
            try
            {
                HashSet<string> mine;
                lock (_gate)
                {
                    mine = new HashSet<string>(_items.Where(i => !string.IsNullOrEmpty(i.RunId)).Select(i => i.RunId), StringComparer.OrdinalIgnoreCase);
                }

                List<Dictionary<string, object>> runs = db.Query(
                    "SELECT l.RUN_ID, TO_VARCHAR(l.CREATED_AT, 'YYYY-MM-DD HH24:MI') AT_ FROM " + db.Dex("CTL_LANDING_LOAD") +
                    " l WHERE l.STATUS = 'PENDING' AND l.BATCH_ID IS NULL AND l.CREATED_AT >= DATEADD(day, -3, CURRENT_TIMESTAMP())" +
                    // a second registration of a file a bulk run already took (an Excel workbook registered again after its bulk run
                    // was renamed to the converted CSV) is the load's own leftover, not a team file
                    " AND NOT EXISTS (SELECT 1 FROM " + db.Dex("CTL_LANDING_LOAD") + " p WHERE p.CLIENT_ID = l.CLIENT_ID AND p.RECORD_SOURCE = l.RECORD_SOURCE" +
                    " AND p.BATCH_ID = p.RUN_ID AND p.RUN_ID <> l.RUN_ID) ORDER BY l.CREATED_AT LIMIT 1000", 120);
                List<Dictionary<string, object>> team = runs.Where(r => !mine.Contains(r.S("RUN_ID"))).ToList();
                pending = team.Count;
                oldestRun = pending > 0 ? team[0].S("RUN_ID") : "";
                oldestAt = pending > 0 ? team[0].S("AT_") : "";
                approved = Convert.ToInt32(db.Query(
                    "SELECT COUNT(*) N FROM " + db.Dex("FILE_BATCH_DETAIL") +
                    " WHERE FILE_STATUS = 'APPROVED' AND APPROVAL_STATUS = 'APPROVED' AND INGESTION_STATUS IN ('NOT_STARTED', 'IN_PROGRESS')" +
                    " AND APPROVED_DATE >= DATEADD(day, -1, CURRENT_TIMESTAMP())", 120)[0]["N"], CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                _log.Log("TEAM FIRST : could not look at the team's queue (" + Short(ex.Message, 200) + "); bulk files are not held this time.");
                SetTeamHold(false, "");
                return;
            }

            string sig = oldestRun + "|" + pending + "|" + approved;
            if (sig != _teamSig)
            {
                _teamSig = sig;
                _teamSigSince = DateTime.Now;
                if (_teamStalled)
                {
                    _teamStalled = false;
                    _log.Log("TEAM FIRST : the team's queue is moving again.");
                }
            }

            int waiting = pending + approved;
            if (waiting == 0)
            {
                SetTeamHold(false, "");
                return;
            }

            if (!_teamStalled && (DateTime.Now - _teamSigSince).TotalMinutes >= _bulk.TeamFirstStallMinutes)
            {
                _teamStalled = true;
                _log.Log("TEAM FIRST : the team's queue has not moved for " + _bulk.TeamFirstStallMinutes + " min (" + pending + " PENDING run(s), oldest " + oldestRun +
                         " since " + oldestAt + "; " + approved + " approved file(s) not uploaded) - something else holds it, so bulk files start again. " +
                         "Look at that run; the hold comes back when the queue moves.");
            }

            string why = pending + " team run(s) waiting for the pipeline" + (pending > 0 ? " (oldest since " + oldestAt + ")" : "") +
                         (approved > 0 ? ", " + approved + " approved file(s) not uploaded yet" : "");
            SetTeamHold(!_teamStalled, why);
        }

        private void SetTeamHold(bool hold, string why)
        {
            if (hold && !_teamHold)
            {
                _teamHoldSince = DateTime.Now;
                _log.Log("TEAM FIRST : " + why + " - no new bulk file is started until they are through; the bulk files already under way go on.");
            }
            else if (!hold && _teamHold)
            {
                _log.Log("TEAM FIRST : the team's files are through" + (_teamStalled ? " (or their queue is stuck)" : "") + " - bulk files start again (held " +
                         Math.Round((DateTime.Now - _teamHoldSince).TotalMinutes) + " min).");
            }

            _teamWhy = why;
            _teamHold = hold;
        }

        private bool LanesDone()
        {
            lock (_gate)
            {
                // a halted feed's files wait for the next double-click, except its held uploads, which are put back first
                return _busy.Count == 0 && !_items.Any(i =>
                    i.State == LoadState.Claimed || i.State == LoadState.Registered || i.State == LoadState.Staged || (i.State == LoadState.Loaded && i.Dq.Length == 0) ||
                    (!_halted.ContainsKey(FeedKey(i)) && (i.State == LoadState.Waiting || i.State == LoadState.Landed || i.State == LoadState.NeedsFull || i.State == LoadState.Ready)));
            }
        }

        // ================================================================================================ the scheduler

        /// <summary>The next step for a free lane, under the lock. Order: each client's serial lane (the critical path:
        /// FULL, a merge that is due, the oldest landed file to stage, a merge of what is ready), uploads ahead of the landing
        /// lanes, landing, putting back files of paused feeds, DQ.</summary>
        private Job Next()
        {
            lock (_gate)
            {
                if (_stop)
                {
                    return null;
                }

                DateTime now = DateTime.Now;
                Func<LoadItem, bool> free = i => !_busy.Contains(i) && i.NotBefore <= now;
                Func<LoadItem, bool> go = i => free(i) && !_halted.ContainsKey(FeedKey(i)); // new work: never for a halted feed
                List<IGrouping<string, LoadItem>> clients = _items.Where(i => !LoadState.Terminal.Contains(i.State) || (i.State == LoadState.Loaded && i.Dq.Length == 0))
                    .GroupBy(i => i.ClientId, StringComparer.OrdinalIgnoreCase)
                    // 2026-12-28: a DQ-cleared client (priority 0, bulkAllMeans=cleared-first) is served before any other client
                    .OrderBy(g => g.Min(i => i.Priority))
                    .ThenByDescending(g => g.Count(i => i.State != LoadState.Loaded)).ToList();

                // 2026-12-23: bulkDqReservedLanes lanes run DQ BEFORE new loading work. Otherwise DQ only runs on a lane with
                // nothing else to do, which a long load never has: on 2026-12-23 9,433 of 9,532 loaded files had no DQ, so their
                // clients no longer counted as DQ-cleared and the next plan left their new files out. 0 = as before.
                if (_bulk.DqReservedLanes > 0 && _dqBusy < _bulk.DqReservedLanes)
                {
                    List<LoadItem> owed = clients.SelectMany(g => g).Where(i => i.State == LoadState.Loaded && i.Dq.Length == 0 && free(i))
                        .OrderBy(i => i.Order, StringComparer.Ordinal).Take(5).ToList();
                    if (owed.Count > 0)
                    {
                        return Take(new Job { Kind = "DQ", Client = owed[0].ClientId, Items = owed });
                    }
                }

                foreach (IGrouping<string, LoadItem> g in clients)
                {
                    if (_serialBusy.Contains(g.Key))
                    {
                        continue;
                    }

                    Job s = SerialJob(g.Key, g.OrderBy(i => i.Order, StringComparer.Ordinal).ToList(), go);
                    if (s != null)
                    {
                        return Take(s);
                    }
                }

                if (_prepBusy < PrepLanes && !_teamHold) // team first: a held load starts no new file; files under way go on
                {
                    foreach (IGrouping<string, LoadItem> g in clients)
                    {
                        int ahead = g.Count(i => i.State == LoadState.Staged || i.State == LoadState.Claimed || i.State == LoadState.Registered);
                        if (ahead >= _bulk.PrepareAhead)
                        {
                            continue;
                        }

                        LoadItem next = g.Where(i => i.State == LoadState.Waiting && go(i) && !_paused.Contains(FeedKey(i)))
                            .OrderBy(i => _late.Contains(FeedKey(i)) ? 1 : 0).ThenBy(i => i.Order, StringComparer.Ordinal).FirstOrDefault();
                        if (next != null && _late.Contains(FeedKey(next)) && clients.Any(c => c.Any(x => x.State == LoadState.Waiting && !_late.Contains(FeedKey(x)))))
                        {
                            continue; // a late feed's file waits until no other file is waiting to start
                        }

                        if (next != null)
                        {
                            return Take(new Job { Kind = "PREPARE", Client = g.Key, Items = { next } });
                        }
                    }
                }

                if (!_noTransactions)
                {
                    foreach (IGrouping<string, LoadItem> g in clients)
                    {
                        int busy;
                        _landBusy.TryGetValue(g.Key, out busy);
                        // landing stays at most about three rounds ahead of the client's staging lane, so a landed run never
                        // waits long for its next step (the pipeline's watchdog flags runs idle for 2 hours)
                        int backlog = busy + g.Count(i => i.State == LoadState.Landed);
                        if (_wantFull.Contains(g.Key) || busy >= _bulk.LandLanes || backlog >= _bulk.LandLanes * 3 ||
                            g.Count(i => i.State == LoadState.Ready) >= Math.Max(_bulk.MergeBatch * 4, 60))
                        {
                            continue;
                        }

                        if (Private)
                        {
                            LoadItem landed = g.Where(i => i.State == LoadState.Landed && go(i) && !i.Need.StartsWith("stage_alone", StringComparison.Ordinal))
                                .OrderBy(i => i.Order, StringComparer.Ordinal).FirstOrDefault();
                            if (landed != null)
                            {
                                return Take(new Job { Kind = "PSTAGE", Client = g.Key, Items = { landed } });
                            }
                        }

                        LoadItem next = g.Where(i => i.State == LoadState.Staged && go(i) && _primed.Contains(FeedKey(i)) && !_serialOnly.Contains(FeedKey(i)) &&
                                                     !_paused.Contains(FeedKey(i)))
                            .OrderBy(i => _late.Contains(FeedKey(i)) ? 1 : 0).ThenBy(i => i.Order, StringComparer.Ordinal).FirstOrDefault();
                        if (next != null)
                        {
                            return Take(new Job { Kind = "LAND", Client = g.Key, Items = { next } });
                        }
                    }
                }

                LoadItem unstage = clients.SelectMany(g => g).FirstOrDefault(i => i.State == LoadState.Staged && free(i) &&
                                                                                 (_paused.Contains(FeedKey(i)) || _halted.ContainsKey(FeedKey(i))));
                if (unstage != null)
                {
                    return Take(new Job { Kind = "UNSTAGE", Client = unstage.ClientId, Items = { unstage } });
                }

                bool loading = clients.SelectMany(g => g).Any(i => i.State != LoadState.Loaded);
                if (_dqBusy < _bulk.DqLanesEffective || !loading)
                {
                    List<LoadItem> dq = clients.SelectMany(g => g).Where(i => i.State == LoadState.Loaded && i.Dq.Length == 0 && free(i))
                        .OrderBy(i => i.Order, StringComparer.Ordinal).Take(5).ToList();
                    if (dq.Count > 0)
                    {
                        return Take(new Job { Kind = "DQ", Client = dq[0].ClientId, Items = dq });
                    }
                }

                return null;
            }
        }

        private Job SerialJob(string client, List<LoadItem> items, Func<LoadItem, bool> free)
        {
            // 2026-12-24: an OVERDUE merge goes before a new serial step. ATHENANB 23-24 Dec: a stream of files needing the serial
            // step (each 20-40 min, then sent to a person) held the client's serial lane for hours while 105 staged files of the
            // same feed never merged - step a always won over step b. A merge whose oldest staged file has waited
            // bulkMergeWaitSeconds now runs first; one that is merely due keeps its old place after the serial step.
            bool overdue;
            Job merge = DueMerge(client, items, free, out overdue);

            // a. FULL: the oldest file needing the serial step; it runs only with no file of the client landing
            LoadItem full = null;
            foreach (IGrouping<string, LoadItem> f in items.GroupBy(FeedKey))
            {
                LoadItem cand;
                bool paused = _paused.Contains(f.Key);
                if (_serialOnly.Contains(f.Key))
                {
                    // FACS / copy-over: merged and closed inside FULL, one file after another (any order: a file that is not
                    // ready yet never holds the next one back)
                    cand = f.FirstOrDefault(i => free(i) && (i.State == LoadState.NeedsFull || (i.State == LoadState.Staged && !paused)));
                }
                else
                {
                    cand = f.FirstOrDefault(i => i.State == LoadState.NeedsFull && free(i));
                    if (cand == null && !paused && (!_primed.Contains(f.Key) || _noTransactions))
                    {
                        cand = f.FirstOrDefault(i => i.State == LoadState.Staged && free(i));
                    }
                }

                if (cand != null && (full == null || string.CompareOrdinal(cand.Order, full.Order) < 0))
                {
                    full = cand;
                }
            }

            if (merge != null && overdue)
            {
                if (full != null)
                {
                    _wantFull.Add(client); // the serial step is still owed: no new file of the client lands meanwhile
                }

                return merge;
            }

            int landing;
            _landBusy.TryGetValue(client, out landing);
            if (full != null && landing == 0)
            {
                _wantFull.Remove(client);
                return new Job { Kind = "FULL", Client = client, Items = { full } };
            }

            if (full != null)
            {
                _wantFull.Add(client); // no new file of the client lands until the serial step has run
            }
            else
            {
                _wantFull.Remove(client);
            }

            // b. a merge that is due (worked out above)
            if (merge != null)
            {
                return merge;
            }

            // c. a landed file that must stage alone (its STG2 does not exist yet), or every landed file when private
            //    staging is off
            LoadItem stage = items.FirstOrDefault(i => i.State == LoadState.Landed && free(i) && (!Private || i.Need.StartsWith("stage_alone", StringComparison.Ordinal)));
            if (stage != null)
            {
                return new Job { Kind = "STAGE", Client = client, Items = { stage } };
            }

            return null;
        }

        /// <summary>The merge due for one of the client's feeds - a full batch, or staged files that waited bulkMergeWaitSeconds,
        /// or a feed with nothing more on its way - oldest staged first; <paramref name="overdue"/> when its oldest staged file
        /// has waited bulkMergeWaitSeconds.</summary>
        private Job DueMerge(string client, List<LoadItem> items, Func<LoadItem, bool> free, out bool overdue)
        {
            overdue = false;
            DateTime now = DateTime.Now;
            foreach (IGrouping<string, LoadItem> f in items.GroupBy(FeedKey).OrderBy(f => f.Where(i => i.State == LoadState.Ready).Select(i => i.ReadyAt).DefaultIfEmpty(DateTime.MaxValue).Min()))
            {
                List<LoadItem> ready = ReadySet(f, free);
                if (ready.Count == 0)
                {
                    continue;
                }

                bool more = f.Any(i => !LoadState.Terminal.Contains(i.State) && i.State != LoadState.Ready && i.State != LoadState.Waiting) ||
                            f.Any(i => i.State == LoadState.Ready && _busy.Contains(i));
                bool waited = ready.Min(i => i.ReadyAt) <= now.AddSeconds(-_bulk.MergeWaitSeconds);
                if (ready.Count >= _bulk.MergeBatch || waited || !more)
                {
                    overdue = waited;
                    return new Job { Kind = "MERGE", Client = client, Items = ready };
                }
            }

            return null;
        }

        /// <summary>A feed's staged files that can merge now, oldest first, at most bulkMergeBatch. Any staged files: one that
        /// is not staged yet (or failed) never holds the others back. Each file's rows go in whole.</summary>
        private List<LoadItem> ReadySet(IEnumerable<LoadItem> feed, Func<LoadItem, bool> free)
        {
            return feed.Where(i => i.State == LoadState.Ready && free(i)).OrderBy(i => i.Order, StringComparer.Ordinal).Take(_bulk.MergeBatch).ToList();
        }

        private Job Take(Job j)
        {
            foreach (LoadItem i in j.Items)
            {
                _busy.Add(i);
            }

            if (SerialKinds.Contains(j.Kind))
            {
                _serialBusy.Add(j.Client);
            }
            else if (LandKinds.Contains(j.Kind))
            {
                int n;
                _landBusy.TryGetValue(j.Client, out n);
                _landBusy[j.Client] = n + 1;
            }
            else if (j.Kind == "DQ")
            {
                _dqBusy++;
            }
            else if (j.Kind == "PREPARE")
            {
                _prepBusy++;
            }

            return j;
        }

        private void Done(Job j)
        {
            lock (_gate)
            {
                foreach (LoadItem i in j.Items)
                {
                    _busy.Remove(i);
                }

                if (SerialKinds.Contains(j.Kind))
                {
                    _serialBusy.Remove(j.Client);
                }
                else if (LandKinds.Contains(j.Kind))
                {
                    _landBusy[j.Client] = Math.Max(0, _landBusy[j.Client] - 1);
                }
                else if (j.Kind == "DQ")
                {
                    _dqBusy--;
                }
                else if (j.Kind == "PREPARE")
                {
                    _prepBusy--;
                }
            }
        }

        // ================================================================================================ the steps

        private void Do(Db db, StageUploadService upload, Job j, string me)
        {
            switch (j.Kind)
            {
                case "PREPARE":
                    Prepare(db, upload, j.Items[0], me);
                    if (j.Items[0].State == LoadState.Waiting)
                    {
                        j.Items[0].NotBefore = DateTime.Now.AddMinutes(1); // not written this time: tried again in a minute
                    }

                    break;
                case "LAND":
                case "FULL":
                    if (ExcelNotRegisteredYet(db, j.Items[0], me))
                    {
                        break; // tried again shortly; the item stays uploaded
                    }

                    DoLand(db, j.Items[0], j.Kind, me);
                    break;
                case "STAGE":
                    DoStage(db, j.Items[0], me, false);
                    break;
                case "PSTAGE":
                    DoStage(db, j.Items[0], me, true);
                    break;
                case "MERGE":
                    DoMerge(db, j.Items, me);
                    break;
                case "UNSTAGE":
                    Unstage(db, j.Items[0], me);
                    break;
                case "DQ":
                    DoDq(db, j.Items, me);
                    break;
            }
        }

        private readonly Dictionary<string, DateTime> _excelWaitSince = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 2026-12-18: an Excel workbook must not be landed before the pipeline's LANDING_REGISTER has seen its upload. Landing
        /// converts the workbook and renames the run's SOURCE_FILE_NAME to the converted CSV; when that happened first,
        /// LANDING_REGISTER no longer found the workbook's path among the runs and registered it AGAIN as a new PENDING run.
        /// That duplicate went down the one-at-a-time path (25-45 min each, ahead of the team's files), added no rows, was
        /// quarantined MDM_EMPTY and flipped the File Intake row back to NEW/FAILED (60 such runs 12-15..12-17). So a workbook
        /// lands only once its path is in the stage directory AND no longer waiting in DEX.LANDING_STAGE_STREAM (read only; a
        /// SELECT never consumes a stream). After 15 minutes it lands anyway and says so.
        /// </summary>
        private bool ExcelNotRegisteredYet(Db db, LoadItem i, string me)
        {
            if (!Regex.IsMatch(i.RelativePath, @"\.(xls|xlsx|xlsm|xlsb)$", RegexOptions.IgnoreCase))
            {
                return false;
            }

            DateTime since;
            lock (_gate)
            {
                if (!_excelWaitSince.TryGetValue(i.RunId, out since))
                {
                    since = DateTime.Now;
                    _excelWaitSince[i.RunId] = since;
                }
            }

            try
            {
                Dictionary<string, object> r = db.Select(
                    "SELECT (SELECT COUNT(*) FROM DIRECTORY(@" + db.Dex(_cfg.SnowflakeStage) + ") WHERE RELATIVE_PATH = ?) D, " +
                    "(SELECT COUNT(*) FROM " + db.Dex("LANDING_STAGE_STREAM") + " WHERE RELATIVE_PATH = ?) S", i.RelativePath, i.RelativePath)[0];
                bool listed = Convert.ToInt32(r["D"], CultureInfo.InvariantCulture) > 0;
                bool waiting = Convert.ToInt32(r["S"], CultureInfo.InvariantCulture) > 0;
                if (listed && !waiting)
                {
                    lock (_gate)
                    {
                        _excelWaitSince.Remove(i.RunId);
                    }

                    return false;
                }

                if ((DateTime.Now - since).TotalMinutes >= 15)
                {
                    _log.Log(me + " EXCEL : " + Name(i) + " - the pipeline has not registered the upload after 15 min (" + (listed ? "still in the stage stream" : "not in the stage directory yet") +
                             "); landed anyway - watch for a duplicate PENDING run of this workbook.");
                    lock (_gate)
                    {
                        _excelWaitSince.Remove(i.RunId);
                    }

                    return false;
                }
            }
            catch (Exception ex)
            {
                _log.Log(me + " EXCEL : " + Name(i) + " - could not check the stage stream (" + Short(ex.Message, 200) + "); tried again shortly.");
                if ((DateTime.Now - since).TotalMinutes >= 15)
                {
                    return false;
                }
            }

            i.NotBefore = DateTime.Now.AddSeconds(30);
            return true;
        }

        private string Bulk(Db db, string mode, IEnumerable<string> runIds, string options)
        {
            Job job = _laneJob;
            string sql = "CALL " + db.Dex("SP_BULK_PROCESS") + "(?, ?, ?)";
            string ids = string.Join(",", runIds);
            string res;
            if (job == null || mode == "DISCARD")
            {
                res = db.Call(sql, mode, ids, options ?? "");
            }
            else
            {
                double kb = job.Items.Sum(i => i.SizeKb);
                CallWatch w = new CallWatch
                {
                    Mode = mode, Kb = kb,
                    BudgetMinutes = (int)Math.Min(_bulk.CallMaxMinutes, Math.Ceiling(_bulk.CallBaseMinutes + _bulk.CallMinutesPerMb * kb / 1024.0))
                };
                res = db.CallWatched(sql, cmd =>
                {
                    w.Cmd = cmd;
                    w.Start = DateTime.Now;
                    lock (_watches)
                    {
                        _watches[job] = w;
                    }
                }, mode, ids, options ?? "");
                lock (_watches)
                {
                    _watches.Remove(job);
                }
            }

            // RETURNS VARCHAR gives the JSON as is; a VARIANT string would come back quoted once more
            if (res.StartsWith("\"", StringComparison.Ordinal) && res.EndsWith("\"", StringComparison.Ordinal) && res.Length > 1)
            {
                res = Regex.Unescape(res.Substring(1, res.Length - 2));
            }

            return res;
        }

        private string Options(LoadItem i, bool stagePrivate)
        {
            bool restage = i.Attempts > 0 || i.Adopted;
            return "{\"on_exception\": \"" + (_bulk.ExceptionFiles == "person" ? "hold" : "route") + "\"" + (restage ? ", \"restage\": true" : "") +
                   (stagePrivate ? ", \"stage\": \"private\"" : "") + "}";
        }

        private void DoLand(Db db, LoadItem i, string mode, string me)
        {
            if (i.Started == DateTime.MinValue)
            {
                i.Started = DateTime.Now;
            }

            if (i.Adopted && !OnStage(db, i))
            {
                Set(i, LoadState.Stuck, "taken over from a cut-off call, but its file is no longer on the landing stage at " + i.RelativePath + ": look at run " + i.RunId);
                _log.Log(me + " STUCK : " + Name(i) + " - " + i.Reason);
                return;
            }

            DateTime t0 = DateTime.Now;
            string res = Bulk(db, mode, new[] { i.RunId }, Options(i, mode == "LAND" && Private));
            string st = J(res, "status");
            string took = Math.Round((DateTime.Now - t0).TotalSeconds) + " s";
            switch (st)
            {
                case "LANDED":
                case "STAGED":
                    lock (_gate)
                    {
                        _primed.Add(FeedKey(i));
                    }

                    ResetOdd(i);
                    i.Attempts = 0;
                    string alone = J(res, "stage_alone");
                    i.Need = alone.Length > 0 ? "stage_alone:" + alone : "";
                    Set(i, st == "LANDED" ? LoadState.Landed : LoadState.Ready, "");
                    _log.Log(me + " " + mode + " : " + Name(i) + " " + (st == "STAGED" && mode == "LAND" ? "landed and staged" : st.ToLowerInvariant()) +
                             (alone.Length > 0 ? " (stages on the serial lane: " + alone + ")" : "") + ", " + took);
                    if (mode == "FULL")
                    {
                        TemplateRecorded(i, me);
                    }

                    break;
                case "CLOSED":
                    lock (_gate)
                    {
                        _primed.Add(FeedKey(i));
                    }

                    ResetOdd(i);
                    _log.Log(me + " " + mode + " : " + Name(i) + " merged and closed in the serial step, " + took);
                    Follow(db, new List<LoadItem> { i }, me);
                    break;
                case "NEEDS_SERIAL":
                    string reason = J(res, "reason");
                    if (mode == "FULL")
                    {
                        Fail(db, i, me, "the serial step itself asked for a serial step (" + reason + ")");
                        break;
                    }

                    lock (_gate)
                    {
                        if (reason == "NOT_COLLAPSIBLE")
                        {
                            _serialOnly.Add(FeedKey(i));
                        }

                        if (reason == "NO_TRANSACTION" && !_noTransactions)
                        {
                            _noTransactions = true;
                            _log.Log("LANES : the pipeline cannot run a transaction inside SP_BULK_PROCESS, so files of one client can not land side by side; " +
                                     "every file takes the serial step (correct, slower).");
                        }
                    }

                    i.Need = reason;
                    Set(i, LoadState.NeedsFull, "needs the serial step: " + reason + " " + J(res, "detail"));
                    _log.Log(me + " LAND : " + Name(i) + " needs the serial step (" + reason + "), " + took);
                    break;
                case "NEEDS_PERSON":
                    ToPerson(db, i, me, J(res, "reason"));
                    break;
                case "ROUTED_EXCEPTION":
                    Set(i, LoadState.Exception, "the pipeline's exception path (" + J(res, "reason") + "); followed to the end");
                    _log.Log(me + " EXCEPTION : " + Name(i) + " - " + i.Reason);
                    CountOdd(i, J(res, "reason"));
                    break;
                case "ERROR":
                    Fail(db, i, me, J(res, "error"));
                    break;
                case "NO_FILE":
                    ToPerson(db, i, me, "its file is not on the landing stage at " + i.RelativePath);
                    break;
                default:
                    _log.Log(me + " " + mode + " : " + Name(i) + " - the pipeline said " + Short(res, 200) + "; looked up");
                    Follow(db, new List<LoadItem> { i }, me);
                    break;
            }
        }

        /// <summary>A serial step that landed a file records its column layout's template. The feed's other files that
        /// were sent to the serial step only because no template existed yet (NO_TEMPLATE) go back to landing side by side:
        /// the pipeline's LAND replays the template now. (2026-12-13: 1,018 BVHNB files queued one by one behind the serial
        /// lane.) A file of another layout is simply told NO_TEMPLATE again and waits for its own first file.</summary>
        private void TemplateRecorded(LoadItem i, string me)
        {
            int n = 0;
            lock (_gate)
            {
                foreach (LoadItem x in _items.Where(x => !ReferenceEquals(x, i) && x.State == LoadState.NeedsFull && x.Need == "NO_TEMPLATE" && !_busy.Contains(x) &&
                                                         string.Equals(FeedKey(x), FeedKey(i), StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    x.Need = "";
                    Set(x, LoadState.Staged, "");
                    n++;
                }
            }

            if (n > 0 && _log != null)
            {
                _log.Log(me + " FULL : " + FeedKey(i) + " - its column layout is recorded; " + n + " file(s) that waited for it land side by side now.");
            }
        }

        private void DoStage(Db db, LoadItem i, string me, bool stagePrivate)
        {
            DateTime t0 = DateTime.Now;
            List<string> opt = new List<string>();
            if (i.Attempts > 0)
            {
                opt.Add("\"restage\": true");
            }

            if (stagePrivate)
            {
                opt.Add("\"stage\": \"private\"");
            }

            string res = Bulk(db, "STAGE", new[] { i.RunId }, opt.Count > 0 ? "{" + string.Join(", ", opt) + "}" : "");
            string st = J(res, "status");
            if (st == "STAGED")
            {
                i.Attempts = 0;
                Set(i, LoadState.Ready, "");
                _log.Log(me + (stagePrivate ? " PSTAGE : " : " STAGE : ") + Name(i) + " staged, " + Math.Round((DateTime.Now - t0).TotalSeconds) + " s");
            }
            else if (st == "LANDED")
            {
                i.Need = "stage_alone:" + J(res, "stage_alone");
                _log.Log(me + " PSTAGE : " + Name(i) + " stages on the serial lane (" + J(res, "stage_alone") + ")");
            }
            else if (st == "NOT_LANDED")
            {
                Set(i, LoadState.Staged, "landed again (the landing was not recorded)");
            }
            else if (st == "ERROR")
            {
                Fail(db, i, me, J(res, "error"));
            }
            else if (st == "NO_FILE")
            {
                ToPerson(db, i, me, "its file is not on the landing stage at " + i.RelativePath);
            }
            else
            {
                Follow(db, new List<LoadItem> { i }, me);
            }
        }

        private void DoMerge(Db db, List<LoadItem> items, string me)
        {
            DateTime t0 = DateTime.Now;
            string res = Bulk(db, "MERGE", items.Select(i => i.RunId), "");
            if (J(res, "status") != "OK")
            {
                throw new ApplicationException("MERGE answered " + Short(res, 300));
            }

            Dictionary<string, string> runs = RunResults(res);
            List<LoadItem> failed = new List<LoadItem>();
            Dictionary<LoadItem, string> why = new Dictionary<LoadItem, string>();
            string error = "";
            foreach (LoadItem i in items)
            {
                string v;
                runs.TryGetValue(i.RunId, out v);
                v = v ?? "";
                if (v.StartsWith("MERGE_ERROR", StringComparison.Ordinal) || v.StartsWith("CLOSE_ERROR", StringComparison.Ordinal) ||
                    v.StartsWith("PUBLISH_ERROR", StringComparison.Ordinal))
                {
                    failed.Add(i);
                    why[i] = v;
                    error = v;
                }
            }

            _log.Log(me + " MERGE : " + items[0].ClientId + "/" + items[0].Feed + " " + items.Count + " file(s) (" + items[0].BusinessDate + " to " +
                     items[items.Count - 1].BusinessDate + "), " + Math.Round((DateTime.Now - t0).TotalSeconds) + " s" +
                     (failed.Count > 0 ? " - " + failed.Count + " not merged: " + Short(error, 200) : ""));
            Follow(db, items.Where(i => !failed.Contains(i)).ToList(), me);
            foreach (LoadItem i in failed)
            {
                string e = why[i];
                if (e.IndexOf("MERGE_KEY_MISSING", StringComparison.Ordinal) >= 0)
                {
                    // the feed's merge key is not in its mapping: no retry can fix that (2026-12-13: BANTIMS, 16 tries each).
                    // Backed out cleanly and listed for a person, as a file without a confirmed mapping is.
                    FeedFailed(i, e, me);
                    ToPerson(db, i, me, "its feed's merge key is not in its confirmed mapping (" + Short(e, 300) + "); confirm the mapping with its merge key " +
                                        "in Column Mapping, then approve the file again in File Intake");
                    continue;
                }

                if (SetupIssue(e))
                {
                    // 2026-12-23: any other setup error of the feed (a date column with no declared format...) is the same on every
                    // try - 2026-12-23 01:04 PULMONAR files were merged 8 times each and then left STAGED, out of the team's sight.
                    // Backed out cleanly and listed for a person with the reason, as above; the feed halts after FeedHaltAfter.
                    FeedFailed(i, e, me);
                    ToPerson(db, i, me, "feed setup stops the merge (" + Short(e, 300) + "); fix it in Column Mapping / Data Prep, then approve the " +
                                        "file again in File Intake");
                    continue;
                }

                int max = Deterministic(e) ? Math.Min(1, _bulk.MaxRetries) : _bulk.MaxRetries;
                i.Attempts++;
                if (i.Attempts <= max)
                {
                    i.NotBefore = DateTime.Now.AddSeconds(60 * i.Attempts);
                    Set(i, LoadState.Ready, "merge tried again after: " + Short(e, 300));
                    continue;
                }

                FeedFailed(i, e, me);
                // the run stays STAGED for a person (recover lists it); the feed's other files go on (order is not required)
                Set(i, LoadState.Stuck, "the merge of its feed failed " + i.Attempts + " times (" + Short(e, 300) + "); its run stays STAGED " +
                                        "for a person (BulkLoader.exe recover lists it); the feed's other files went on");
                lock (_gate)
                {
                    _failedInARow++;
                    _failedFeeds.Add(FeedKey(i));
                }

                _log.Log(me + " STUCK : " + Name(i) + " - " + i.Reason);
            }
        }

        private void DoDq(Db db, List<LoadItem> items, string me)
        {
            string res = Bulk(db, "DQ", items.Select(i => i.RunId), "");
            foreach (LoadItem i in items)
            {
                lock (_gate)
                {
                    if (res.IndexOf("\"" + i.RunId + "\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        i.Dq = "DONE";
                    }
                    else if (++i.Attempts > 3)
                    {
                        i.Dq = "NOT RUN";
                    }
                    else
                    {
                        i.NotBefore = DateTime.Now.AddMinutes(2);
                    }
                }
            }
        }

        /// <summary>A file the fast path cannot load: backed out cleanly (SP_ROLLBACK_RUN, stage copy to quarantine, File
        /// Intake back with the reason) and listed for a person. Its feed goes on unless several in a row need a person.</summary>
        private void ToPerson(Db db, LoadItem i, string me, string reason)
        {
            Rollback(db, i, me, i.RunStatus, LoadState.Person, PersonText(reason));
            CountOdd(i, reason);
        }

        private static string PersonText(string reason)
        {
            switch (reason)
            {
                case "mapping_not_deterministic":
                    return "its columns are not covered by a confirmed column mapping of its feed (confirm the mapping for this layout in Column Mapping, " +
                           "then approve the file again in File Intake)";
                case "enable_not_tier0_resolved":
                    return "no single enable matches its client and file type (fix the enable / file type, then approve the file again)";
                case "facs_layout_not_confirmed":
                    return "its FACS layout is not confirmed (confirm it, then approve the file again)";
                default:
                    return reason;
            }
        }

        /// <summary>A step failed. A file issue goes to a person at once; anything else is tried again bulkMaxRetries times
        /// (a minute apart, then two...), then rolled back and counted as a failure.</summary>
        private void Fail(Db db, LoadItem i, string me, string error)
        {
            if (FileIssue(db, i, error))
            {
                ToPerson(db, i, me, "file issue: " + Short(error, 400));
                return;
            }

            // 2026-12-23: a SETUP error of the feed (a date column with no declared format, a merge key not mapped, no mapping
            // master, an invalid record-type split...) is the same on every try and on every file of that feed. It goes to a
            // person at once, halts that one feed after FeedHaltAfter files, and never counts toward bulkStopAfterFailures:
            // on 2026-12-22 47 DATE_FORMAT_UNDECLARED files of two clients stopped the whole load inside two minutes.
            if (SetupIssue(error))
            {
                FeedFailed(i, error, me);
                ToPerson(db, i, me, "feed setup: " + Short(error, 400));
                return;
            }

            // an error that comes back the same every time (a compile error, a missing merge key) gets one more try - enough
            // for a table another lane was rebuilding at that moment - instead of bulkMaxRetries
            int max = Deterministic(error) ? Math.Min(1, _bulk.MaxRetries) : _bulk.MaxRetries;
            i.Attempts++;
            if (i.Attempts <= max)
            {
                i.NotBefore = DateTime.Now.AddSeconds(60 * i.Attempts);
                Set(i, i.State, "tried again (" + i.Attempts + " of " + max + ") after: " + Short(error, 300));
                _log.Log(me + " RETRY : " + Name(i) + " - " + Short(error, 300));
                return;
            }

            FeedFailed(i, error, me);
            if (Deterministic(error))
            {
                // the same compile error / invalid identifier twice: the feed's mapping or staging table, not the load.
                // Many clients failing with the very same text is the pipeline itself instead (a broken deploy): SameError
                // stops the load then, as bulkStopAfterFailures did before.
                SameError(i, error);
                ToPerson(db, i, me, "feed setup (the same error on " + i.Attempts + " tries): " + Short(error, 400));
                return;
            }

            Rollback(db, i, me, "ERROR", LoadState.RolledBack, "the pipeline failed " + i.Attempts + " times: " + Short(error, 300));
        }

        /// <summary>2026-12-23: an error that only a change to the feed's setup (Column Mapping, Data Prep, the enable, the
        /// record-type catalog) can clear - retrying spends warehouse time and, counted as a failure, stopped every client.</summary>
        internal static bool SetupIssue(string error)
        {
            string e = error ?? "";
            foreach (string code in SetupCodes)
            {
                if (e.IndexOf(code, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static readonly string[] SetupCodes =
        {
            "DATE_FORMAT_UNDECLARED", "DATE_HINT_UNREADABLE", "MERGE_KEY_MISSING", "RECORD_TYPE_SPLIT_INVALID", "SPLIT_MARKER_MISSING",
            "MISSING_MAPPING_CONFIG", "No active CFG_MAPPING_MASTER", "not enough arguments for function", "EXCEL_CONVERT_FAILED",
        };

        /// <summary>The same error text from bulkSameErrorClients different clients is not one feed's setup: stop the load.</summary>
        private void SameError(LoadItem i, string error)
        {
            string sig = Signature(error);
            int n;
            lock (_gate)
            {
                HashSet<string> clients;
                if (!_sameErr.TryGetValue(sig, out clients))
                {
                    clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _sameErr[sig] = clients;
                }

                clients.Add(i.ClientId ?? "");
                n = clients.Count;
            }

            if (n >= _bulk.SameErrorClients)
            {
                RequestStop(n + " different clients failed with the same error (" + Short(error, 200) + ") - that is the pipeline, not one feed " +
                            "(bulkSameErrorClients=" + _bulk.SameErrorClients + ")");
            }
        }

        /// <summary>The same answer on every try: retrying only spends warehouse time.</summary>
        internal static bool Deterministic(string error)
        {
            string e = error ?? "";
            return e.IndexOf("SQL compilation error", StringComparison.OrdinalIgnoreCase) >= 0 || e.IndexOf("invalid identifier", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   e.IndexOf("MERGE_KEY_MISSING", StringComparison.Ordinal) >= 0;
        }

        /// <summary>An error with its ids and numbers taken out, so two files failing for the same reason compare equal.</summary>
        internal static string Signature(string error)
        {
            string s = Regex.Replace(error ?? "", "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "#");
            s = Regex.Replace(s, "[0-9]+", "#");
            s = Regex.Replace(s, "\\s+", " ").Trim();
            return s.Length > 160 ? s.Substring(0, 160) : s;
        }

        /// <summary>A file of the feed was given up. FeedHaltAfter files in a row with the same error halt the feed for this
        /// load: no further file of it is started; what is already in the pipeline stays as it is for the next double-click.</summary>
        private void FeedFailed(LoadItem i, string error, string me)
        {
            string key = FeedKey(i);
            string sig = Signature(error);
            int n;
            lock (_gate)
            {
                string last;
                _feedErr.TryGetValue(key, out last);
                _feedErrCount.TryGetValue(key, out n);
                n = last == sig ? n + 1 : 1;
                _feedErr[key] = sig;
                _feedErrCount[key] = n;
                if (n < FeedHaltAfter || _halted.ContainsKey(key))
                {
                    return;
                }

                _halted[key] = n + " files in a row failed with the same error: " + Short(error, 300);
            }

            _log.Log(me + " FEED HALTED : " + key + " - " + n + " files in a row failed with the same error (" + Short(error, 200) + "). No further file of this " +
                     "feed is started in this load; the client's other feeds go on. Fix the cause, then double-click to continue it.");
        }

        /// <summary>
        /// 2026-12-26: a halted feed's files that were already landed or staged but not merged are backed out to a person
        /// (SP_ROLLBACK_RUN, File Intake back to pending with the reason), not left half-done. Before, they stayed STAGED in the
        /// pipeline for days (93 MCD2_CATHOLIC_HEALTH_SYSTEM_CHS and 22 MCD2_PULMONARY_ASSOC_OF_LANCASTER files since 2026-12-15)
        /// and every double-click merged them again into the same setup error. Nothing of them is in MDM.
        /// </summary>
        private void BackOutHalted()
        {
            List<LoadItem> left;
            Dictionary<string, string> halted;
            lock (_gate)
            {
                halted = new Dictionary<string, string>(_halted, StringComparer.OrdinalIgnoreCase);
                left = _items.Where(x => !_busy.Contains(x) && halted.ContainsKey(FeedKey(x)) && x.RunId.Length > 0 &&
                                         (x.State == LoadState.Ready || x.State == LoadState.Landed || x.State == LoadState.NeedsFull)).ToList();
            }

            if (left.Count == 0)
            {
                return;
            }

            _log.Log("HALTED : " + left.Count + " file(s) of halted feeds were landed or staged but not merged; they are backed out to a person " +
                     "(nothing of them is in MDM) so no run is left half-done.");
            foreach (LoadItem i in left)
            {
                try
                {
                    ToPerson(_db, i, "MAIN", "its feed was halted before this file was merged (" + Short(halted[FeedKey(i)], 300) + ")");
                }
                catch (Exception ex)
                {
                    _log.Log("MAIN HALTED : " + Name(i) + " - could not be backed out (" + ex.GetType().Name + ": " + Short(ex.Message, 200) +
                             "); left as it is, a double-click continues it");
                }
            }

            lock (_gate)
            {
                Save();
            }
        }

        private void FeedLoaded(LoadItem i)
        {
            lock (_gate)
            {
                _feedErr.Remove(FeedKey(i));
                _feedErrCount.Remove(FeedKey(i));
            }
        }

        /// <summary>The file itself does not fit (its quoting, its column count, its layout against what is landed): the same
        /// file fails the same way every time, so it goes to a person at once (2026-12-13: CMNB, APL and BVHS files were tried
        /// four times each on these).</summary>
        internal static bool FileShape(string error)
        {
            string e = error ?? "";
            return e.IndexOf("LANDING_QUOTING_IGNORED", StringComparison.Ordinal) >= 0 || e.IndexOf("LANDING_LAYOUT_CHANGED", StringComparison.Ordinal) >= 0 ||
                   e.IndexOf("soft limit on objects of type 'Column'", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   e.IndexOf("failed on column DETECTED_COLUMNS", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool FileIssue(Db db, LoadItem i, string error)
        {
            if (FileShape(error))
            {
                return true;
            }

            return db.Select("SELECT 1 FROM " + db.Dex("AUD_ERROR_LOG") + " WHERE RUN_ID = ? AND (ERROR_CODE = 'LANDING_ROWS_SKIPPED' OR ERROR_CLASS = 'DATA_LOSS') LIMIT 1",
                i.RunId).Count > 0;
        }

        /// <summary>
        /// 2026-12-28: every bulkReplanMinutes the plan is built again in the background (read only, its own connection) and the
        /// files that became loadable since are added to this load - the DQ-cleared clients' first (bulkAllMeans=cleared-first).
        /// A file this load already holds is never added twice; a file still waiting takes the new plan's priority (a client
        /// cleared since goes to the front). The lanes stay up while a plan is being built.
        /// </summary>
        private void ReplanStep(ref DateTime lastReplan)
        {
            if (Replan == null || _bulk.ReplanMinutes <= 0 || _stop)
            {
                return;
            }

            if (_replanTask == null)
            {
                if ((DateTime.Now - lastReplan).TotalMinutes < _bulk.ReplanMinutes)
                {
                    return;
                }

                lastReplan = DateTime.Now;
                _replanning = true;
                _log.Log("REPLAN : planning again in the background for files that became loadable since (every " + _bulk.ReplanMinutes + " min).");
                _replanTask = System.Threading.Tasks.Task.Run(() => Replan());
                return;
            }

            if (!_replanTask.IsCompleted)
            {
                return;
            }

            try
            {
                List<LoadItem> plan = _replanTask.Result;
                int added = 0;
                int raised = 0;
                lock (_gate)
                {
                    Dictionary<long, LoadItem> held = _items.GroupBy(i => i.DetailId).ToDictionary(g => g.Key, g => g.First());
                    foreach (LoadItem p in plan)
                    {
                        LoadItem mine;
                        if (held.TryGetValue(p.DetailId, out mine))
                        {
                            if (mine.State == LoadState.Waiting && mine.Priority != p.Priority)
                            {
                                mine.Priority = p.Priority;
                                raised++;
                            }

                            continue;
                        }

                        if (p.State == LoadState.Waiting)
                        {
                            _items.Add(p);
                            held[p.DetailId] = p;
                            added++;
                        }
                    }

                    Save();
                }

                _log.Log("REPLAN : " + added + " new file(s) added to this load" + (raised > 0 ? ", " + raised + " waiting file(s) moved to their client's new priority" : "") +
                         " (" + plan.Count(p => p.State == LoadState.Waiting && p.Priority == 0) + " of the plan's loadable files belong to DQ-cleared clients).");
            }
            catch (Exception ex)
            {
                Exception e = ex is AggregateException && ex.InnerException != null ? ex.InnerException : ex;
                _log.Log("REPLAN : the plan could not be built (" + e.GetType().Name + ": " + Short(e.Message, 300) + "); tried again in " + _bulk.ReplanMinutes + " min.");
            }
            finally
            {
                _replanTask = null;
                _replanning = false;
            }
        }

        /// <summary>
        /// 2026-12-28 watchdog: every minute, a pipeline call past its budget (bulkCallBaseMinutes + bulkCallMinutesPerMb per MB of
        /// its files, at most bulkCallMaxMinutes) is cancelled. A big file gets the time its size needs; a small file whose call
        /// sits for hours does not hold a lane (the lane then backs its files out - CutByWatchdog).
        /// </summary>
        private void Watchdog()
        {
            while (!_finished)
            {
                Thread.Sleep(60000);
                List<KeyValuePair<Job, CallWatch>> over;
                lock (_watches)
                {
                    over = _watches.Where(kv => !kv.Value.Cut && kv.Value.Cmd != null && (DateTime.Now - kv.Value.Start).TotalMinutes > kv.Value.BudgetMinutes).ToList();
                }

                foreach (KeyValuePair<Job, CallWatch> kv in over)
                {
                    CallWatch w = kv.Value;
                    w.Cut = true;
                    _log.Log("WATCHDOG : " + w.Mode + " of " + (kv.Key.Items.Count > 0 ? Name(kv.Key.Items[0]) + (kv.Key.Items.Count > 1 ? " and " + (kv.Key.Items.Count - 1) + " more" : "") : kv.Key.Client) +
                             " has run " + Math.Round((DateTime.Now - w.Start).TotalMinutes) + " min, over its budget of " + w.BudgetMinutes + " min for " +
                             (w.Kb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB - cancelling the call; its file(s) are backed out and tried again later.");
                    try
                    {
                        w.Cmd.Cancel();
                    }
                    catch (Exception ex)
                    {
                        _log.Log("WATCHDOG : the cancel was not accepted (" + Short(ex.Message, 200) + "); the lane is released when the call returns.");
                    }
                }
            }
        }

        /// <summary>
        /// A call the watchdog cut: its files are backed out the pipeline's way (SP_ROLLBACK_RUN, stage copy to quarantine, File
        /// Intake pending again). First cut: SKIPPED "stuck:" - the next run (or a resume) tries the file again. Second cut:
        /// listed for a person. Never counted as a load failure (bulkStopAfterFailures) and never halts the feed.
        /// </summary>
        private void CutByWatchdog(Db db, Job j, CallWatch w, string me)
        {
            Thread.Sleep(30000); // let the cancelled statement end on the server before backing its run out
            foreach (LoadItem i in j.Items)
            {
                if (i.Terminal && i.State != LoadState.Loaded)
                {
                    continue;
                }

                i.StuckCuts++;
                string why = "stuck: its " + w.Mode + " call ran " + Math.Round((DateTime.Now - w.Start).TotalMinutes) + " min, over the " + w.BudgetMinutes +
                             " min its " + (w.Kb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB allow";
                try
                {
                    if (i.StuckCuts >= 2)
                    {
                        Rollback(db, i, me, "STUCK", LoadState.Person, why + " (the second time): look at the feed, then approve the file again");
                    }
                    else
                    {
                        Rollback(db, i, me, "STUCK", LoadState.Skipped, why + "; backed out, the next run tries it again");
                    }
                }
                catch (Exception ex)
                {
                    Set(i, LoadState.Stuck, why + "; and it could not be backed out (" + Short(ex.Message, 200) + ")");
                }

                _log.Log(me + " WATCHDOG : " + Name(i) + " - " + i.State + ": " + i.Reason);
            }

            lock (_gate)
            {
                Save();
            }
        }

        /// <summary>A call that did not answer (connection, timeout, the procedure itself gone): the files stay where they
        /// are and are tried again later. SP_BULK_PROCESS missing or broken stops the load cleanly.</summary>
        private void CallFailed(Job j, Exception ex, string me)
        {
            string m = ex.Message ?? "";
            if (m.IndexOf("SP_BULK_PROCESS", StringComparison.OrdinalIgnoreCase) >= 0 &&
                (m.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0 || m.IndexOf("not authorized", StringComparison.OrdinalIgnoreCase) >= 0) ||
                m.IndexOf("No module named", StringComparison.Ordinal) >= 0 || m.IndexOf("bulk_processor", StringComparison.Ordinal) >= 0 && m.IndexOf("ImportError", StringComparison.Ordinal) >= 0)
            {
                RequestStop("DEX.SP_BULK_PROCESS cannot run (" + Short(m, 200) + ") - a pipeline deploy may have replaced it. Every file stays where it is; " +
                            "once it is deployed again a double-click continues");
                return;
            }

            int n = Interlocked.Increment(ref _callErrorsInARow);
            _log.Log(me + " " + j.Kind + " : " + (j.Items.Count > 0 ? Name(j.Items[0]) : j.Client) + " - call failed (" + ex.GetType().Name + ": " + Short(m, 300) +
                     "); tried again shortly (" + n + " in a row)");
            lock (_gate)
            {
                foreach (LoadItem i in j.Items)
                {
                    i.NotBefore = DateTime.Now.AddSeconds(Math.Min(600, 30 * n));
                }
            }

            if (n >= 20)
            {
                RequestStop("20 pipeline calls in a row did not answer (last: " + Short(m, 200) + ")");
            }
        }

        /// <summary>A held, uploaded file of a paused feed: undone exactly (stage copy removed, held run deleted, File Intake
        /// back as it was) so nothing is left half-done; taken up again on the next double-click.</summary>
        private void Unstage(Db db, LoadItem i, string me)
        {
            try
            {
                if (db.Exec("DELETE FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ? AND STATUS = ?", i.RunId, Held) != 1)
                {
                    Follow(db, new List<LoadItem> { i }, me);
                    if (i.State == LoadState.Staged)
                    {
                        // not held any more (its run is in the pipeline's hands): it cannot be put back, and picking it again
                        // would loop. It finishes through the serial step - for a halted feed, on the next double-click.
                        Set(i, LoadState.NeedsFull, "its run had started when its feed was " + (_halted.ContainsKey(FeedKey(i)) ? "halted" : "paused") +
                                                    "; finished by the serial step");
                    }

                    return;
                }

                db.Exec("REMOVE '@" + db.Database + ".DEX." + _cfg.SnowflakeStage + "/" + i.RelativePath + "'");
                i.RunId = "";
                Unclaim(db, i, _halted.ContainsKey(FeedKey(i)) ? "its feed was halted (the same error on several files in a row)" : "its feed was paused (several files in a row need a person)");
                Set(i, LoadState.Skipped, "paused: its feed was " + (_halted.ContainsKey(FeedKey(i)) ? "halted" : "paused") + " before this file was loaded; put back as " +
                                          "it was; taken up again on the next double-click");
            }
            catch (Exception ex)
            {
                Set(i, LoadState.Stuck, "its feed was paused and it could not be put back: " + Short(ex.Message, 200));
                _log.Log(me + " STUCK : " + Name(i) + " - " + i.Reason);
            }
        }

        // ================================================================================================ following runs

        /// <summary>Each file's state from its run in the database (COMPLETE -> LOADED, FAILED -> rolled back, held/landed/
        /// staged -> the step that comes next). Used after a step whose answer was not the expected one, and by Resync.</summary>
        private void Follow(Db db, List<LoadItem> items, string me)
        {
            foreach (List<LoadItem> chunk in Chunks(items.Where(i => i.RunId.Length > 0).ToList(), 200))
            {
                Dictionary<string, Dictionary<string, object>> runs = Runs(db, chunk);
                foreach (LoadItem i in chunk)
                {
                    Dictionary<string, object> run;
                    runs.TryGetValue(i.RunId, out run);
                    try
                    {
                        ApplyRun(db, i, run, me);
                    }
                    catch (Exception ex)
                    {
                        _log.Log(me + " FOLLOW : " + Name(i) + " - " + ex.GetType().Name + ": " + Short(ex.Message, 300) + " (looked at again later)");
                    }
                }
            }
        }

        private void ApplyRun(Db db, LoadItem i, Dictionary<string, object> run, string me)
        {
            if (run == null)
            {
                if (i.State != LoadState.Stuck)
                {
                    Set(i, LoadState.Stuck, "its run " + i.RunId + " is gone (purged or rolled back by someone)");
                    _log.Log(me + " STUCK : " + Name(i) + " - " + i.Reason);
                }

                return;
            }

            string st = run.S("STATUS").ToUpperInvariant();
            bool ours = string.Equals(run.S("BATCH_ID"), i.RunId, StringComparison.OrdinalIgnoreCase);
            i.RunStatus = st;
            if (me == "RESYNC" && i.State == LoadState.Stuck && st != "COMPLETE" && st != "OK")
            {
                // the 15-minute background check only notices a STUCK file that finished meanwhile; it never sets one going
                // again (2026-12-13: four BANTIMS files were revived every 15 minutes, 131 times, each failing the same way).
                // A double-click (RESUME) still takes them up.
                return;
            }
            switch (st)
            {
                case "COMPLETE":
                case "OK":
                    if (i.State != LoadState.Loaded)
                    {
                        i.Rows = run.L("ROWS_WRITTEN");
                        i.Seconds = i.Started == DateTime.MinValue ? 0 : (DateTime.Now - i.Started).TotalSeconds;
                        if (run.S("ROUTE").Equals("EXCEPTION", StringComparison.OrdinalIgnoreCase))
                        {
                            i.Dq = "PIPELINE";
                        }

                        ResetOdd(i);
                        FeedLoaded(i);
                        Set(i, LoadState.Loaded, "");
                        _sweepDue = true;
                        _log.Log(me + " LOADED : " + Name(i) + " run " + i.RunId + ", " + i.Rows + " row(s)");
                    }

                    return;
                case "FAILED":
                case "QUARANTINED":
                    Rollback(db, i, me, st);
                    return;
                case Held:
                    Set(i, LoadState.Staged, "");
                    return;
                case "PENDING":
                    if (run.S("ROUTE").Equals("EXCEPTION", StringComparison.OrdinalIgnoreCase))
                    {
                        Set(i, LoadState.Exception, "on the pipeline's exception path; followed to the end");
                    }
                    else if (db.Exec("UPDATE " + db.Dex("CTL_LANDING_LOAD") + " SET STATUS = ?, BATCH_ID = NULL WHERE RUN_ID = ? AND STATUS = 'PENDING' " +
                                     "AND COALESCE(ROUTE, 'FAST') = 'FAST'", Held, i.RunId) == 1)
                    {
                        Set(i, LoadState.Staged, "held again for this load");
                    }

                    return;
                case "BATCH_CLAIMED":
                case "IN_PROGRESS":
                    if (!ours)
                    {
                        Set(i, LoadState.Stuck, "an older pipeline call holds its run (" + st + "); the background check takes it over once that call has been quiet " +
                                                Recover.QuietMinutes + " minutes");
                        return;
                    }

                    lock (_gate)
                    {
                        _primed.Add(FeedKey(i)); // the bulk took this feed's files before: its template is recorded
                    }

                    if (Truthy(run.S("LANDED")))
                    {
                        i.Attempts = Math.Max(1, i.Attempts); // staged again from scratch: a cut-short staging may have written part of it
                        Set(i, LoadState.Landed, "");
                    }
                    else
                    {
                        // a file sent to the serial step only for want of a template is landed normally: the feed's first file
                        // takes the serial step (no template / not primed yet) and records it; the others land side by side
                        bool serial = i.State == LoadState.NeedsFull && i.Need != "NO_TEMPLATE";
                        if (!serial)
                        {
                            i.Need = i.Need == "NO_TEMPLATE" ? "" : i.Need;
                        }

                        Set(i, serial ? LoadState.NeedsFull : LoadState.Staged, "");
                    }

                    return;
                case "STAGED":
                    if (ours)
                    {
                        lock (_gate)
                        {
                            _primed.Add(FeedKey(i));
                        }

                        Set(i, LoadState.Ready, "");
                    }
                    else
                    {
                        Set(i, LoadState.Stuck, "staged by an older pipeline call and not merged; the background check finishes it");
                    }

                    return;
                default:
                    Set(i, LoadState.Stuck, "its run is " + st + ": left as it is for a person");
                    _log.Log(me + " STUCK : " + Name(i) + " - " + i.Reason);
                    return;
            }
        }

        /// <summary>
        /// Fix 3: every file this load holds, looked at against the database - at start (a stopped or crashed load, a run
        /// marked STUCK that finished meanwhile) and every 15 minutes in the background. Files a lane works on are left alone.
        /// </summary>
        private void Resync(Db db, bool atStart)
        {
            List<LoadItem> look;
            lock (_gate)
            {
                look = _items.Where(i => i.RunId.Length > 0 && !_busy.Contains(i) && i.State != LoadState.Exception && i.State != LoadState.Held &&
                                         (atStart ? i.InFlight || i.State == LoadState.Stuck : i.State == LoadState.Stuck)).ToList();
                foreach (LoadItem i in look)
                {
                    _busy.Add(i);
                }
            }

            try
            {
                int loaded = Count(LoadState.Loaded);
                Follow(db, look, atStart ? "RESUME" : "RESYNC");
                int now = Count(LoadState.Loaded);
                if (look.Count > 0)
                {
                    _log.Log((atStart ? "RESUME" : "RESYNC") + " : " + look.Count + " file(s) looked at against " + db.Database + (now > loaded ? ", " + (now - loaded) + " found loaded" : "") + ".");
                }
            }
            finally
            {
                lock (_gate)
                {
                    foreach (LoadItem i in look)
                    {
                        _busy.Remove(i);
                    }
                }
            }
        }

        /// <summary>
        /// Fix 4: a run an earlier, cut-off pipeline call left part-done (IN_PROGRESS, nothing merged, no activity for
        /// Recover.QuietMinutes) is taken over by this load: marked the bulk's own (BATCH_ID = RUN_ID) and finished with the
        /// serial step, which re-lands it with FORCE=TRUE (replacing only its own landing rows) and stages it afresh.
        /// </summary>
        private void Adopt(Db db, string runId)
        {
            LoadItem mine;
            lock (_gate)
            {
                mine = _items.FirstOrDefault(i => string.Equals(i.RunId, runId, StringComparison.OrdinalIgnoreCase));
                if (mine != null && _busy.Contains(mine))
                {
                    return;
                }

                // A run this load already ended (backed out, listed for a person, or stuck after a clean-up that could
                // not finish) is never taken over again: its run can stay IN_PROGRESS when the rollback could not
                // complete, and re-taking it every sweep repeated the same failure (2026-12-13: four BANTIMS files 10-13
                // times each, holding BANNER_TIMS's serial lane for hours).
                if (mine != null && (mine.State == LoadState.Stuck || LoadState.Terminal.Contains(mine.State)))
                {
                    if (_recoverReported.Add(runId))
                    {
                        _log.Log("RECOVER : run " + runId + " (" + Name(mine) + ") is " + mine.State + " in this load: left for a person, not taken over again.");
                    }

                    return;
                }
            }

            int n = db.Exec("UPDATE " + db.Dex("CTL_LANDING_LOAD") + " SET BATCH_ID = RUN_ID WHERE RUN_ID = ? AND STATUS IN ('IN_PROGRESS', 'BATCH_CLAIMED') " +
                            "AND COALESCE(BATCH_ID, '') <> RUN_ID AND COALESCE(ROUTE, 'FAST') = 'FAST'", runId);
            if (n != 1)
            {
                return;
            }

            if (mine == null)
            {
                Dictionary<string, object> r = db.Select(
                    "SELECT c.CLIENT_ID, c.FILE_TYPE, c.SOURCE_FILE_NAME, TO_VARCHAR(c.BUSINESS_FILE_DATE, 'YYYY-MM-DD') AS BD, d.DETAIL_ID, d.FOLDER_ID, f.HEADER_ID, " +
                    "d.CURRENT_FILE_NAME, d.CURRENT_PATH FROM " + db.Dex("CTL_LANDING_LOAD") + " c LEFT JOIN " + db.Dex(_cfg.DetailTable) + " d ON d.STAGE_FILE_NAME = c.RECORD_SOURCE " +
                    "AND EXISTS (SELECT 1 FROM " + db.Dex(_cfg.ActivityTable) + " a WHERE a.DETAIL_ID = d.DETAIL_ID AND a.PROCESS_NAME = 'BULKLOADER') " +
                    "LEFT JOIN " + db.Dex(_cfg.FolderTable) + " f ON f.FOLDER_ID = d.FOLDER_ID WHERE c.RUN_ID = ? LIMIT 1", runId).FirstOrDefault();
                if (r == null)
                {
                    return;
                }

                string src = r.S("SOURCE_FILE_NAME");
                int cut = src.LastIndexOf('/');
                mine = new LoadItem
                {
                    DetailId = r.L("DETAIL_ID"), FolderId = r.L("FOLDER_ID"), HeaderId = r.L("HEADER_ID"), ClientId = r.S("CLIENT_ID"), Feed = r.S("FILE_TYPE"),
                    BusinessDate = r.S("BD"), FileName = r.S("CURRENT_FILE_NAME"), CurrentPath = r.S("CURRENT_PATH"),
                    StageFolder = cut > 0 ? src.Substring(0, cut) : "", StageFileName = cut > 0 ? src.Substring(cut + 1) : src, RunId = runId,
                    Adopted = true, StartedAt = Now(), Started = DateTime.Now
                };
                lock (_gate)
                {
                    _items.Add(mine);
                }
            }

            mine.Attempts = Math.Max(1, mine.Attempts);
            mine.Need = "TAKEN_OVER";
            Set(mine, LoadState.NeedsFull, "taken over: an earlier pipeline call was cut off with this run part-done; finished by this load");
            _log.Log("ADOPT : " + Name(mine) + " run " + runId + " - cut off mid-load by an earlier call; this load finishes it (serial step, landed again, staged afresh).");
        }

        /// <summary>The files in the pipeline's own hands (its exception path, a HITL hold), followed as before.</summary>
        private void FollowPipelineHeld()
        {
            List<LoadItem> list;
            lock (_gate)
            {
                list = _items.Where(i => i.State == LoadState.Exception || i.State == LoadState.Held).ToList();
            }

            if (list.Count == 0)
            {
                return;
            }

            try
            {
                if (FollowMany(_db, list, "MAIN"))
                {
                    _sweepDue = true;
                }
            }
            catch (Exception ex)
            {
                _log.Log("MAIN FOLLOW : " + ex.GetType().Name + ": " + Short(ex.Message, 300) + " (looked at again next round)");
            }
        }

        // ================================================================================================ status

        private void LanesStatus()
        {
            lock (_gate)
            {
                int done = Count(LoadState.Loaded);
                int sinceStart = done - _loadedAtStart;
                double hours = (DateTime.Now - _startedAt).TotalHours;
                int left = _items.Count(i => i.State == LoadState.Waiting || i.InFlight);
                string eta = "";
                if (sinceStart > 0 && hours > 0.05)
                {
                    double perHour = sinceStart / hours;
                    eta = ", " + Math.Round(perHour) + " files/hour, about " + Math.Round(left / perHour, 1) + " h to go";
                }

                _log.Log("STATUS : loaded " + done + " (" + _items.Where(i => i.State == LoadState.Loaded).Sum(i => i.Rows) + " rows; DQ done " +
                         _items.Count(i => i.State == LoadState.Loaded && i.Dq.Length > 0) + "), staged " + Count(LoadState.Ready) + ", landed " + Count(LoadState.Landed) +
                         ", serial step " + Count(LoadState.NeedsFull) + ", uploaded " + Count(LoadState.Staged) + ", waiting " + Count(LoadState.Waiting) +
                         ", for a person " + Count(LoadState.Person) + ", failed/stuck " + _items.Count(i => LoadState.Bad.Contains(i.State)) +
                         (Count(LoadState.Exception) + Count(LoadState.Held) > 0 ? ", in the pipeline's hands " + (Count(LoadState.Exception) + Count(LoadState.Held)) : "") +
                         eta + ", lanes busy " + _busy.Count + (_stop ? " - stopping" : "") +
                         (_teamHold ? " - TEAM FIRST: no new file started (" + _teamWhy + ")" : ""));
                foreach (IGrouping<string, LoadItem> c in _items.Where(i => i.State == LoadState.Waiting || i.InFlight)
                             .GroupBy(i => i.ClientId, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(3))
                {
                    int cl = _items.Count(i => string.Equals(i.ClientId, c.Key, StringComparison.OrdinalIgnoreCase) && i.State == LoadState.Loaded && i.UpdatedAt.Length > 0);
                    _log.Log("STATUS :   " + c.Key + " " + c.Count() + " left" + (hours > 0.05 && cl > 0 ? ", " + Math.Round(cl / hours) + " files/hour" : ""));
                }
            }
        }

        // ================================================================================================ offline simulation

        /// <summary>
        /// simulate-lanes: the REAL scheduler (Next / SerialJob / ReadyPrefix / Take / Done) driven by a simulated pipeline
        /// with the given step times, on a virtual clock. Nothing connects to a database. Checks that every file ends loaded
        /// with its DQ run, that no step of a client overlaps a step it must not (FULL with landing, two serial steps), and
        /// that only staged files merge, each once. Prints the virtual hours. A rehearsal of the schedule, not a measurement.
        /// </summary>
        internal static int Simulate(BulkSettings bulk, List<LoadItem> items, Dictionary<string, double> secs, Action<string> say, int oddEvery)
        {
            foreach (LoadItem i in items)
            {
                i.State = LoadState.Waiting;
                i.RunId = "";
                i.Dq = "";
                i.Attempts = 0;
                i.NotBefore = DateTime.MinValue;
            }

            Loader l = new Loader(bulk, null, null, null, "", true, items);
            double clock = 0;
            List<KeyValuePair<double, KeyValuePair<int, Job>>> running = new List<KeyValuePair<double, KeyValuePair<int, Job>>>();
            Dictionary<string, string> lastMerged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, double> clientDone = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            List<string> errors = new List<string>();
            int seq = 0;
            int maxLandedBacklog = 0;
            bool[] laneBusy = new bool[bulk.Workers];
            Func<Job, double> cost = j =>
            {
                switch (j.Kind)
                {
                    case "MERGE": return secs["MERGE"] + (secs["CLOSE"] + (bulk.StagePrivate ? secs["PUBLISH"] : 0)) * j.Items.Count;
                    case "DQ": return secs["DQ"] * j.Items.Count;
                    default: return secs[j.Kind];
                }
            };

            while (true)
            {
                for (int w = 0; w < laneBusy.Length; w++)
                {
                    if (laneBusy[w])
                    {
                        continue;
                    }

                    Job j = l.Next();
                    if (j == null)
                    {
                        break;
                    }

                    // invariants at dispatch
                    if (j.Kind == "FULL" && l._landBusy.ContainsKey(j.Client) && l._landBusy[j.Client] > 0)
                    {
                        errors.Add("FULL started while " + j.Client + " was landing");
                    }

                    if (l._serialBusy.Count(c => string.Equals(c, j.Client, StringComparison.OrdinalIgnoreCase)) > 1)
                    {
                        errors.Add("two serial steps at once for " + j.Client);
                    }

                    laneBusy[w] = true;
                    running.Add(new KeyValuePair<double, KeyValuePair<int, Job>>(clock + cost(j), new KeyValuePair<int, Job>(w, j)));
                }

                if (running.Count == 0)
                {
                    break;
                }

                running.Sort((a, b) => a.Key.CompareTo(b.Key));
                KeyValuePair<double, KeyValuePair<int, Job>> next = running[0];
                running.RemoveAt(0);
                clock = next.Key;
                Job done = next.Value.Value;
                laneBusy[next.Value.Key] = false;
                foreach (LoadItem i in done.Items)
                {
                    switch (done.Kind)
                    {
                        case "PREPARE":
                            i.RunId = Guid.NewGuid().ToString();
                            i.State = LoadState.Staged;
                            break;
                        case "LAND":
                            i.State = bulk.StagePrivate ? LoadState.Ready : LoadState.Landed;
                            if (i.State == LoadState.Ready)
                            {
                                i.ReadyAt = DateTime.Now;
                            }

                            break;
                        case "PSTAGE":
                            i.State = LoadState.Ready;
                            break;
                        case "FULL":
                            if (oddEvery > 0 && ++seq % oddEvery == 0)
                            {
                                i.State = LoadState.Person; // a file the fast path cannot load
                                l.CountOdd(i, "simulated odd file");
                            }
                            else
                            {
                                l._primed.Add(FeedKey(i));
                                l.ResetOdd(i);
                                i.State = LoadState.Ready;
                                i.ReadyAt = DateTime.Now;
                            }

                            break;
                        case "STAGE":
                            i.State = LoadState.Ready;
                            i.ReadyAt = DateTime.Now;
                            break;
                        case "MERGE":
                            if (i.State != LoadState.Ready)
                            {
                                errors.Add("merged a file that was not staged: " + FeedKey(i) + " " + i.Order + " (" + i.State + ")");
                            }

                            if (lastMerged.ContainsKey(i.DetailId + "|" + i.Order))
                            {
                                errors.Add("merged twice: " + FeedKey(i) + " " + i.Order);
                            }

                            lastMerged[i.DetailId + "|" + i.Order] = FeedKey(i);
                            i.State = LoadState.Loaded;
                            clientDone[i.ClientId] = clock;
                            break;
                        case "DQ":
                            i.Dq = "DONE";
                            break;
                        case "UNSTAGE":
                            i.State = LoadState.Skipped;
                            break;
                    }
                }

                l.Done(done);
                maxLandedBacklog = Math.Max(maxLandedBacklog, items.GroupBy(i => i.ClientId).Max(g => g.Count(i => i.State == LoadState.Landed)));
            }

            int notDone = items.Count(i => !(i.State == LoadState.Loaded && i.Dq == "DONE") && i.State != LoadState.Person && i.State != LoadState.Skipped);
            if (notDone > 0)
            {
                errors.Add(notDone + " file(s) never finished: " + string.Join(", ", items.Where(i => !(i.State == LoadState.Loaded && i.Dq == "DONE") &&
                    i.State != LoadState.Person && i.State != LoadState.Skipped).GroupBy(i => i.State).Select(g => g.Key + " " + g.Count())));
            }

            double lastLoad = clientDone.Values.DefaultIfEmpty(0).Max();
            say("SIMULATE : " + items.Count + " file(s), " + bulk.Workers + " lanes, " + bulk.LandLanes + " landing per client, merge " + bulk.MergeBatch +
                ", DQ lanes " + bulk.DqLanesEffective + ". All in MDM after " + Math.Round(lastLoad / 3600, 2) + " h; DQ finished after " + Math.Round(clock / 3600, 2) +
                " h. Loaded " + items.Count(i => i.State == LoadState.Loaded) + ", for a person " + items.Count(i => i.State == LoadState.Person) +
                ", skipped (feed paused) " + items.Count(i => i.State == LoadState.Skipped) + ". Most landed files waiting in one client: " + maxLandedBacklog + ".");
            foreach (KeyValuePair<string, double> c in clientDone.OrderByDescending(c => c.Value))
            {
                say("SIMULATE :   " + c.Key + " " + items.Count(i => string.Equals(i.ClientId, c.Key, StringComparison.OrdinalIgnoreCase)) + " files, in MDM after " +
                    Math.Round(c.Value / 3600, 2) + " h");
            }

            foreach (string e in errors.Distinct().Take(20))
            {
                say("SIMULATE ERROR : " + e);
            }

            return errors.Count == 0 ? 0 : 1;
        }

        // ================================================================================================ helpers

        private static string J(string json, string key)
        {
            Match m = Regex.Match(json ?? "", "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Regex.Unescape(m.Groups[1].Value) : "";
        }

        /// <summary>MERGE's {"runs": {"&lt;run id&gt;": "CLOSED:OK", ...}}.</summary>
        private static Dictionary<string, string> RunResults(string json)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int at = (json ?? "").IndexOf("\"runs\"", StringComparison.Ordinal);
            if (at < 0)
            {
                return d;
            }

            foreach (Match m in Regex.Matches(json.Substring(at), "\"([0-9A-Fa-f-]{36})\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\""))
            {
                d[m.Groups[1].Value] = Regex.Unescape(m.Groups[2].Value);
            }

            return d;
        }
    }
}
