using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Meduit.ShareNormalizer;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// recover: finishes the runs a cancelled pipeline call left half-done (2026-12-12: five SP_BATCH_PROCESS calls were cut
    /// at 900 s by the loader's own client timeout, leaving files BATCH_CLAIMED or STAGED that nothing picks up again).
    ///
    /// Only runs of files BulkLoader approved (File Intake activity BULKLOADER), on the fast route, untouched for 30 minutes.
    /// Every action is one the pipeline itself takes, through its own procedures; nothing is copied again (a second COPY of
    /// the same file is skipped by Snowflake and would load 0 rows):
    ///   CLAIMED_UNTOUCHED   BATCH_CLAIMED, no trace, no mapping, no landing -> back to PENDING (the next load claims it)
    ///   STAGED_NOT_MERGED   staged, no merge written -> SP_MDM_MERGE (as the MDM_MERGE task), MDM1 DQ gate, SP_RUN_CLOSE,
    ///                       RUN DQ gate; per client oldest first; refused when a mapping of the client is not confirmed (the
    ///                       pipeline's merge gate would hold it); stops the client when the merge writes 0 of the staged rows
    ///   MERGED_NOT_CLOSED   the merge finished, the close did not -> MDM1 DQ gate, SP_RUN_CLOSE, RUN DQ gate
    ///   CUT_OFF             claimed and part-processed (IN_PROGRESS, or BATCH_CLAIMED with work done), nothing merged: the
    ///                       lanes load takes the run over (DEX.SP_BULK_PROCESS FULL: its own column map, landing with
    ///                       FORCE=TRUE, staging, then the feed's merge); this command lists it
    ///   PERSON              anything else: listed with the reason, not touched
    /// Runs of the lanes engine (BATCH_ID = RUN_ID) are the load's own and never swept here.
    /// Dry run by default; --execute --confirm DATABASE writes. Report: recover_report.csv in the run folder.
    /// </summary>
    internal static class Recover
    {
        private sealed class Orphan
        {
            public string RunId = "";
            public string Client = "";
            public string ServiceLine = "";
            public string FileType = "";
            public string Status = "";
            public string Format = "";
            public string BusinessDate = "";
            public string Created = "";
            public long Landed;
            public long Traces;
            public bool MapStarted;
            public bool LandStarted;
            public long MergeStats;
            public long StgComplete;
            public long StgOpenEmpty;
            public long StgOther;
            public bool ClientUnconfirmed;
            public string Kind = "";
            public string Outcome = "";
        }

        public static int Run(BulkSettings bulk, Config cfg, Logger log, string runFolder, bool execute, string confirm)
        {
            log.Log("RECOVER : " + (execute ? "EXECUTE - writes to " + cfg.SnowflakeDatabase : "DRY RUN - nothing is changed") + ". Run folder " + runFolder);
            using (Db db = new Db(cfg, log, readOnly: !execute))
            {
                if (execute && !string.Equals(confirm ?? "", db.Database, StringComparison.OrdinalIgnoreCase))
                {
                    log.Log("STOPPED : --confirm must name the database it writes to (--confirm " + db.Database + ").");
                    return 2;
                }

                if (!string.Equals(db.Database, bulk.ExpectDatabase, StringComparison.OrdinalIgnoreCase) && bulk.ExpectDatabase.Length > 0)
                {
                    log.Log("STOPPED : connected to " + db.Database + " but bulkExpectDatabase is " + bulk.ExpectDatabase + ".");
                    return 2;
                }

                foreach (string p in new[] { "SP_MDM_MERGE", "SP_RUN_CLOSE", "SP_DQ_GATE" })
                {
                    if (db.Select("SHOW PROCEDURES LIKE '" + p + "' IN SCHEMA " + db.Database + ".DEX").Count == 0)
                    {
                        log.Log("STOPPED : the pipeline procedure DEX." + p + " is not in " + db.Database + ".");
                        return 2;
                    }
                }

                List<Orphan> list = Find(db, QuietMinutes, null);
                foreach (Orphan o in list)
                {
                    Classify(o);
                }

                log.Log("RECOVER : " + list.Count + " half-done run(s) of BulkLoader files (no pipeline activity for " + QuietMinutes + " min): " +
                        string.Join(", ", list.GroupBy(o => o.Kind).OrderBy(g => g.Key).Select(g => g.Key + " " + g.Count())));
                foreach (Orphan o in list.OrderBy(o => o.Client).ThenBy(o => o.BusinessDate).ThenBy(o => o.Created))
                {
                    log.Log("RECOVER :   " + o.Kind + " " + o.Client + "/" + o.FileType + " run " + o.RunId + " (" + o.Status + ", business date " + o.BusinessDate +
                            ", landed " + o.Landed + ")" + (o.Kind == "PERSON" ? " - " + o.Outcome : ""));
                }

                if (execute)
                {
                    FixAll(db, log, list.Where(o => o.Kind != "CUT_OFF").ToList());
                }

                string csv = Path.Combine(runFolder, "recover_report.csv");
                StringBuilder sb = new StringBuilder("RUN_ID,CLIENT_ID,FILE_TYPE,STATUS_FOUND,BUSINESS_DATE,ROWS_LANDED,KIND,OUTCOME\r\n");
                foreach (Orphan o in list.OrderBy(o => o.Client).ThenBy(o => o.BusinessDate))
                {
                    sb.Append(string.Join(",", new[] { o.RunId, o.Client, o.FileType, o.Status, o.BusinessDate, o.Landed.ToString(CultureInfo.InvariantCulture), o.Kind,
                        "\"" + (o.Kind == "CUT_OFF" ? Plan(o) : execute ? o.Outcome : (o.Kind == "PERSON" ? o.Outcome : "would " + Plan(o))).Replace("\"", "'") + "\"" })).Append("\r\n");
                }

                File.WriteAllText(csv, sb.ToString(), new UTF8Encoding(false));
                log.Log("OUTPUT : " + csv);

                // 2026-12-26: runs stranded for a day with nothing merged are backed out (see StaleHours)
                List<Stale> stale = FindStale(db, null);
                log.Log("RECOVER : " + stale.Count + " stranded run(s) of BulkLoader files (nothing merged, no pipeline activity and no open review ticket for " +
                        StaleHours + " h)" + (execute ? " - backing them out to File Intake" : " - would be backed out to File Intake (pending again, with the reason)"));
                foreach (Stale s in stale)
                {
                    log.Log("RECOVER :   STALE " + s.Client + " run " + s.RunId + " (" + s.Status + ") " + s.SourceFile);
                    if (execute)
                    {
                        BackOut(db, log, s);
                    }
                }

                if (!execute)
                {
                    log.Log("RECOVER : dry run - to do it: BulkLoader.exe recover --execute --confirm " + db.Database + " (while no load is running). " +
                            "Then double-click BulkLoader.exe: the load follows the recovered files and goes on.");
                }

                return list.Any(o => execute && o.Kind != "PERSON" && o.Kind != "CUT_OFF" && !o.Outcome.StartsWith("DONE", StringComparison.Ordinal)) ? 1 : 0;
            }
        }

        /// <summary>A run is only half-done when nothing of the pipeline has touched it for this long: a call still working on
        /// it (BulkLoader's or the pipeline's own scheduled batch task, up to ~1 hour for 50 files) is never interfered with.</summary>
        public const int QuietMinutes = 120;

        /// <summary>
        /// 2026-12-26: a BulkLoader run with nothing merged, no pipeline activity and no open review ticket for this many hours
        /// is stranded (2026-12-15..18: 93 MCD2_CATHOLIC_HEALTH_SYSTEM_CHS and 22 MCD2_PULMONARY_ASSOC_OF_LANCASTER files staged
        /// into private tables of a halted feed, then left STAGED for days). It is backed out to File Intake - pending again,
        /// with the reason - so nothing stays half-done; a later load takes it up once its feed is fixed. Lanes runs included.
        /// </summary>
        public const int StaleHours = 24;

        private sealed class Stale
        {
            public string RunId = "";
            public string Client = "";
            public string Status = "";
            public string SourceFile = "";
            public string RecordSource = "";
        }

        /// <summary>The load's automatic part (at start and every 15 minutes): stranded runs backed out; returns their run ids.</summary>
        public static List<string> SweepStale(Db db, Logger log, ISet<string> busyClients)
        {
            List<Stale> stale = FindStale(db, busyClients);
            if (stale.Count == 0)
            {
                return new List<string>();
            }

            log.Log("RECOVER : " + stale.Count + " stranded run(s) of BulkLoader files (nothing merged, no pipeline activity and no open review ticket for " +
                    StaleHours + " h): backing them out to File Intake (pending again, with the reason).");
            return stale.Where(s => BackOut(db, log, s)).Select(s => s.RunId).ToList();
        }

        private static List<Stale> FindStale(Db db, ISet<string> busyClients)
        {
            string w = "DATEADD('hour', -" + StaleHours + ", CURRENT_TIMESTAMP())";
            return db.Select(
                    "SELECT c.RUN_ID, c.CLIENT_ID, c.STATUS, COALESCE(c.SOURCE_FILE_NAME, '') AS SRC, COALESCE(c.RECORD_SOURCE, '') AS REC FROM " + db.Dex("CTL_LANDING_LOAD") + " c " +
                    "WHERE c.STATUS IN ('BATCH_CLAIMED', 'STAGED', 'IN_PROGRESS') AND COALESCE(c.ROUTE, 'FAST') = 'FAST' AND c.STARTED_AT < " + w + " " +
                    "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("AUD_DECISION_TRACE") + " t WHERE t.RUN_ID = c.RUN_ID AND t.CREATED_AT >= " + w + ") " +
                    "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("AUD_ERROR_LOG") + " e WHERE e.RUN_ID = c.RUN_ID AND e.CREATED_AT >= " + w + ") " +
                    "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("CTL_STG_LOAD") + " g WHERE g.RUN_ID = c.RUN_ID AND (g.STATUS = 'COMPLETE' OR COALESCE(g.COMPLETED_AT, g.STARTED_AT, g.CREATED_AT) >= " + w + ")) " +
                    "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("AUD_MDM_MERGE_STATS") + " s WHERE s.RUN_ID = c.RUN_ID) " +
                    "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("AUD_PIPELINE_RUN") + " p WHERE p.RUN_ID = c.RUN_ID AND p.PIPELINE_STAGE = 'STG_TO_MDM1' AND p.STATUS = 'COMPLETE') " +
                    "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("HITL_TICKET") + " h WHERE h.RUN_ID = c.RUN_ID AND h.STATUS IN ('OPEN', 'IN_REVIEW')) " +
                    "AND EXISTS (SELECT 1 FROM " + db.Dex("FILE_BATCH_DETAIL") + " d JOIN " + db.Dex("FILE_ACTIVITY_LOG") + " a ON a.DETAIL_ID = d.DETAIL_ID " +
                    "            WHERE a.PROCESS_NAME = 'BULKLOADER' AND d.STAGE_FILE_NAME = c.RECORD_SOURCE) " +
                    "ORDER BY c.CLIENT_ID, c.STARTED_AT")
                .Where(r => busyClients == null || !busyClients.Contains(r.S("CLIENT_ID")))
                .Select(r => new Stale { RunId = r.S("RUN_ID"), Client = r.S("CLIENT_ID"), Status = r.S("STATUS"), SourceFile = r.S("SRC"), RecordSource = r.S("REC") })
                .ToList();
        }

        /// <summary>One stranded run backed out the way the load backs out a failed file: its private staging tables dropped,
        /// SP_ROLLBACK_RUN (or, when that fails on a table that no longer exists, the run-scoped fallback), its stage copy moved to
        /// quarantine, and its File Intake row - if still in the pipeline - back to NEW / PENDING with the reason.</summary>
        private static bool BackOut(Db db, Logger log, Stale s)
        {
            try
            {
                string why = db.Select("SELECT ERROR_CODE || ': ' || LEFT(MESSAGE, 200) AS W FROM " + db.Dex("AUD_ERROR_LOG") + " WHERE RUN_ID = ? " +
                                       "AND COALESCE(ERROR_CLASS, '') NOT IN ('INFO', 'WARNING') AND ERROR_CODE NOT LIKE 'DQ_GATE%' AND ERROR_CODE NOT LIKE 'FACS_PARITY%' " +
                                       "AND ERROR_CODE NOT IN ('BATCH_PROCESS_FAILED', 'LANDING_LAYOUT_NARROWED', 'STG2_COLUMNS_ADDED') ORDER BY CREATED_AT DESC LIMIT 1", s.RunId)
                    .Select(r => r.S("W")).FirstOrDefault() ?? "";
                string reason = "BulkLoader: run " + s.RunId + " was left " + s.Status + " for more than " + StaleHours + " h with nothing merged" +
                                (why.Length > 0 ? " (" + why + ")" : " (its feed was halted)") + "; backed out, the file is pending again";
                try
                {
                    db.Call("CALL " + db.Dex("SP_BULK_PROCESS") + "(?, ?, ?)", "DISCARD", s.RunId, "");
                }
                catch (Exception ex)
                {
                    log.Log("RECOVER : " + s.Client + " run " + s.RunId + " - private staging tables not dropped (" + Short(ex.Message, 150) + "); they hold no live data");
                }

                string rb = db.Call("CALL " + db.Dex("SP_ROLLBACK_RUN") + "(?, ?, ?, ?, TRUE, TRUE, TRUE, FALSE, '')", s.Client, s.RunId, Short(reason, 900), "BULKLOADER_RECOVER");
                System.Text.RegularExpressions.Match st = System.Text.RegularExpressions.Regex.Match(rb ?? "", "\"status\"\\s*:\\s*\"([A-Z_]+)\"");
                string status = st.Success ? st.Groups[1].Value : "";
                bool ok = status == "OK";
                if (!ok && status == "RUN_NOT_FOUND")
                {
                    ok = db.Exec("DELETE FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ? AND COALESCE(ROWS_WRITTEN, 0) = 0", s.RunId) == 1;
                }

                if (!ok && (rb ?? "").IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string done;
                    ok = FallbackDelete(db, s.RunId, s.Client, out done);
                    log.Log("RECOVER : " + s.Client + " run " + s.RunId + " - SP_ROLLBACK_RUN failed on a table that does not exist; fallback: " + done);
                }

                if (!ok)
                {
                    log.Log("RECOVER : " + s.Client + " run " + s.RunId + " - NOT backed out (" + Short(rb, 300) + "); left for a person");
                    return false;
                }

                if (s.SourceFile.Length > 0)
                {
                    try
                    {
                        db.Call("CALL " + db.Dex("SP_STAGE_MOVE") + "(?, ?, ?)", s.SourceFile, "@" + db.Dex("LANDING_STAGE"), "@" + db.Dex("QUARANTINE_STAGE"));
                    }
                    catch (Exception ex)
                    {
                        log.Log("RECOVER : " + s.Client + " run " + s.RunId + " - stage copy not moved (" + Short(ex.Message, 150) + "; already moved?)");
                    }
                }

                List<Dictionary<string, object>> files = db.Select("SELECT d.DETAIL_ID, d.FOLDER_ID, f.HEADER_ID FROM " + db.Dex("FILE_BATCH_DETAIL") + " d JOIN " +
                                                                   db.Dex("FILE_BATCH_FOLDER") + " f ON f.FOLDER_ID = d.FOLDER_ID WHERE d.STAGE_FILE_NAME = ? " +
                                                                   "AND d.FILE_STATUS IN ('INPIPELINE', 'STAGED')", s.RecordSource);
                List<KeyValuePair<string, object[]>> tx = new List<KeyValuePair<string, object[]>>();
                foreach (Dictionary<string, object> f in files)
                {
                    tx.Add(new KeyValuePair<string, object[]>(
                        "UPDATE " + db.Dex("FILE_BATCH_DETAIL") + " SET FILE_STATUS = 'NEW', APPROVAL_STATUS = 'PENDING', INGESTION_STATUS = 'NOT_STARTED', STAGE_PATH = NULL, " +
                        "STAGE_FILE_NAME = NULL, ERROR_MESSAGE = ?, INGESTION_END_TIME = CURRENT_TIMESTAMP(), UPDATED_BY = 'BULKLOADER', UPDATED_DATE = CURRENT_TIMESTAMP() " +
                        "WHERE DETAIL_ID = ? AND FILE_STATUS IN ('INPIPELINE', 'STAGED')",
                        new object[] { Short(reason, 2000), f.L("DETAIL_ID") }));
                    tx.Add(new KeyValuePair<string, object[]>(
                        "UPDATE " + db.Dex("FILE_BATCH_FOLDER") + " SET APPROVED_FILES = (SELECT COUNT(*) FROM " + db.Dex("FILE_BATCH_DETAIL") +
                        " WHERE FOLDER_ID = ? AND APPROVAL_STATUS = 'APPROVED'), UPDATED_BY = 'BULKLOADER', UPDATED_DATE = CURRENT_TIMESTAMP() WHERE FOLDER_ID = ?",
                        new object[] { f.L("FOLDER_ID"), f.L("FOLDER_ID") }));
                    tx.Add(new KeyValuePair<string, object[]>(
                        "INSERT INTO " + db.Dex("FILE_ACTIVITY_LOG") + " (HEADER_ID, FOLDER_ID, DETAIL_ID, PROCESS_NAME, ACTIVITY_TYPE, ACTIVITY_STATUS, ACTIVITY_MESSAGE, EXECUTED_BY) " +
                        "SELECT ?, ?, ?, 'BULKLOADER', 'INGESTION', 'FAILED', ?, 'BULKLOADER'",
                        new object[] { f.L("HEADER_ID"), f.L("FOLDER_ID"), f.L("DETAIL_ID"), Short(reason, 900) }));
                }

                if (tx.Count > 0)
                {
                    db.InTransaction(tx);
                }

                log.Log("RECOVER : " + s.Client + " run " + s.RunId + " - backed out (nothing of it is in MDM); " +
                        (files.Count > 0 ? "its File Intake file is pending again with the reason" : "its File Intake file was already finished by another run and is left as it is"));
                return true;
            }
            catch (Exception ex)
            {
                log.Log("RECOVER : " + s.Client + " run " + s.RunId + " - NOT backed out (" + ex.GetType().Name + ": " + Short(ex.Message, 300) + "); left for a person");
                return false;
            }
        }

        /// <summary>
        /// The run-scoped back-out used when SP_ROLLBACK_RUN fails as a whole on a table its feed's config names but that no
        /// longer exists (a stale CFG_STG_MAPPING pointer). Only when nothing of the run reached MDM: its rows are deleted from
        /// the client's landing and staging tables that exist and carry RUN_ID (every delete is WHERE RUN_ID = this run), then
        /// its control rows; one transaction.
        /// </summary>
        public static bool FallbackDelete(Db db, string runId, string clientId, out string done)
        {
            long merged = db.Select("SELECT COUNT(*) AS N FROM " + db.Dex("AUD_MDM_MERGE_STATS") + " WHERE RUN_ID = ?", runId).First().L("N") +
                          db.Select("SELECT COUNT(*) AS N FROM " + db.Dex("AUD_PIPELINE_RUN") + " WHERE RUN_ID = ? AND PIPELINE_STAGE = 'STG_TO_MDM1' AND STATUS = 'COMPLETE'",
                              runId).First().L("N");
            if (merged > 0)
            {
                done = "refused: part of the run reached MDM";
                return false;
            }

            List<KeyValuePair<string, object[]>> stmts = new List<KeyValuePair<string, object[]>>();
            int n = 0;
            foreach (Dictionary<string, object> t in db.Select(
                         "SELECT TABLE_SCHEMA, TABLE_NAME FROM " + db.Database + ".INFORMATION_SCHEMA.COLUMNS WHERE COLUMN_NAME = 'RUN_ID' " +
                         "AND TABLE_SCHEMA IN ('LANDING', 'STAGING') AND STARTSWITH(TABLE_NAME, ?)", (clientId ?? "").ToUpperInvariant()))
            {
                string schema = t.S("TABLE_SCHEMA");
                string name = t.S("TABLE_NAME");
                if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[A-Z0-9_]+$") || !System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Z0-9_$]+$"))
                {
                    continue;
                }

                stmts.Add(new KeyValuePair<string, object[]>("DELETE FROM " + db.Database + "." + schema + ".\"" + name + "\" WHERE RUN_ID = ?", new object[] { runId }));
                n++;
            }

            stmts.Add(new KeyValuePair<string, object[]>("DELETE FROM " + db.Dex("CTL_STG_LOAD") + " WHERE RUN_ID = ?", new object[] { runId }));
            stmts.Add(new KeyValuePair<string, object[]>("DELETE FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ?", new object[] { runId }));
            db.InTransaction(stmts);
            done = "rows of this run removed from " + n + " landing/staging table(s), control rows deleted";
            return true;
        }

        /// <summary>
        /// The load's automatic sweep (at start and every 15 minutes): the same classification and the same fixes as the
        /// command, for runs no BulkLoader worker holds right now. Returns the run ids it finished (merged and closed, or
        /// put back to PENDING) so the load follows them on; PERSON runs are logged once and left.
        /// </summary>
        public static List<string> Sweep(Db db, Logger log, ISet<string> busyClients, HashSet<string> alreadyReported, out List<string> cutOff)
        {
            List<Orphan> list = Find(db, QuietMinutes, busyClients);
            cutOff = new List<string>();
            if (list.Count == 0)
            {
                return new List<string>();
            }

            foreach (Orphan o in list)
            {
                Classify(o);
            }

            cutOff = list.Where(o => o.Kind == "CUT_OFF").Select(o => o.RunId).ToList();
            list = list.Where(o => o.Kind != "CUT_OFF").ToList();

            foreach (Orphan o in list.Where(o => o.Kind == "PERSON" && alreadyReported.Add(o.RunId)))
            {
                log.Log("RECOVER : left for a person - " + o.Client + "/" + o.FileType + " run " + o.RunId + ": " + o.Outcome);
            }

            List<Orphan> todo = list.Where(o => o.Kind != "PERSON").ToList();
            if (todo.Count == 0)
            {
                return new List<string>();
            }

            log.Log("RECOVER : " + todo.Count + " half-done run(s) found (a pipeline call was cut short): " +
                    string.Join(", ", todo.GroupBy(o => o.Kind).OrderBy(g => g.Key).Select(g => g.Key + " " + g.Count())) +
                    " - finishing them with the pipeline's own procedures.");
            FixAll(db, log, todo);
            return todo.Where(o => o.Outcome.StartsWith("DONE", StringComparison.Ordinal)).Select(o => o.RunId).ToList();
        }

        private static void FixAll(Db db, Logger log, List<Orphan> list)
        {
            foreach (IGrouping<string, Orphan> c in list.Where(o => o.Kind != "PERSON").GroupBy(o => o.Client).OrderBy(g => g.Key))
            {
                foreach (Orphan o in c.OrderBy(o => o.BusinessDate).ThenBy(o => o.Created))
                {
                    bool ok = Fix(db, log, o);
                    if (!ok && o.Kind == "STAGED_NOT_MERGED")
                    {
                        foreach (Orphan later in c.Where(x => x.Kind == "STAGED_NOT_MERGED" && x.Outcome.Length == 0))
                        {
                            later.Outcome = "NOT DONE: an older file of this client did not merge cleanly (" + o.RunId + "); look at that first";
                        }

                        break;
                    }
                }
            }
        }

        private static List<Orphan> Find(Db db, int quietMinutes, ISet<string> busyClients)
        {
            List<Dictionary<string, object>> rows = db.Select(
                "SELECT c.RUN_ID, c.CLIENT_ID, c.SERVICE_LINE, c.FILE_TYPE, c.STATUS, COALESCE(c.FORMAT_TYPE, '') AS FORMAT_TYPE, " +
                "TO_VARCHAR(c.BUSINESS_FILE_DATE, 'YYYY-MM-DD') AS BD, TO_VARCHAR(c.CREATED_AT, 'YYYY-MM-DD HH24:MI:SS.FF3') AS CR, " +
                "COALESCE(m.ROWS_LANDED, 0) AS LANDED, m.MAPPING_STARTED_AT IS NOT NULL AS MAP_STARTED, m.LANDING_STARTED_AT IS NOT NULL AS LAND_STARTED, " +
                "(SELECT COUNT(*) FROM " + db.Dex("AUD_DECISION_TRACE") + " t WHERE t.RUN_ID = c.RUN_ID) AS TRACES, " +
                "(SELECT COUNT(*) FROM " + db.Dex("AUD_MDM_MERGE_STATS") + " s WHERE s.RUN_ID = c.RUN_ID) AS MERGE_STATS, " +
                "(SELECT COUNT(*) FROM " + db.Dex("CTL_STG_LOAD") + " s WHERE s.RUN_ID = c.RUN_ID AND s.STATUS = 'COMPLETE') AS STG_COMPLETE, " +
                "(SELECT COUNT(*) FROM " + db.Dex("CTL_STG_LOAD") + " s WHERE s.RUN_ID = c.RUN_ID AND s.STATUS = 'IN_PROGRESS' AND COALESCE(s.ROWS_WRITTEN, 0) = 0) AS STG_OPEN_EMPTY, " +
                "(SELECT COUNT(*) FROM " + db.Dex("CTL_STG_LOAD") + " s WHERE s.RUN_ID = c.RUN_ID AND NOT (s.STATUS = 'COMPLETE' OR (s.STATUS = 'IN_PROGRESS' AND COALESCE(s.ROWS_WRITTEN, 0) = 0))) AS STG_OTHER, " +
                "(SELECT COUNT(*) FROM " + db.Dex("CFG_MAPPING_MASTER") + " x WHERE x.CLIENT_ID = c.CLIENT_ID AND x.IS_ACTIVE = TRUE AND COALESCE(x.MAPPING_CONFIRMED, FALSE) = FALSE) AS UNCONFIRMED " +
                "FROM " + db.Dex("CTL_LANDING_LOAD") + " c LEFT JOIN " + db.Dex("AUD_PIPELINE_METRICS") + " m ON m.RUN_ID = c.RUN_ID " +
                "WHERE c.STATUS IN ('BATCH_CLAIMED', 'STAGED', 'IN_PROGRESS') AND COALESCE(c.ROUTE, 'FAST') = 'FAST' " +
                "AND COALESCE(c.BATCH_ID, '') <> c.RUN_ID " +
                "AND c.STARTED_AT < DATEADD('minute', -" + quietMinutes + ", CURRENT_TIMESTAMP()) " +
                "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("AUD_DECISION_TRACE") + " t WHERE t.RUN_ID = c.RUN_ID AND t.CREATED_AT >= DATEADD('minute', -" + quietMinutes + ", CURRENT_TIMESTAMP())) " +
                "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("AUD_ERROR_LOG") + " e WHERE e.RUN_ID = c.RUN_ID AND e.CREATED_AT >= DATEADD('minute', -" + quietMinutes + ", CURRENT_TIMESTAMP())) " +
                "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("CTL_STG_LOAD") + " g WHERE g.RUN_ID = c.RUN_ID AND COALESCE(g.COMPLETED_AT, g.STARTED_AT, g.CREATED_AT) >= DATEADD('minute', -" + quietMinutes + ", CURRENT_TIMESTAMP())) " +
                "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("AUD_PIPELINE_METRICS") + " q WHERE q.RUN_ID = c.RUN_ID AND GREATEST(COALESCE(q.MAPPING_COMPLETED_AT, q.CREATED_AT), " +
                "COALESCE(q.LANDING_COMPLETED_AT, q.CREATED_AT), COALESCE(q.STAGING_STARTED_AT, q.CREATED_AT)) >= DATEADD('minute', -" + quietMinutes + ", CURRENT_TIMESTAMP())) " +
                "AND EXISTS (SELECT 1 FROM " + db.Dex("FILE_BATCH_DETAIL") + " d JOIN " + db.Dex("FILE_ACTIVITY_LOG") + " a ON a.DETAIL_ID = d.DETAIL_ID " +
                "            WHERE a.PROCESS_NAME = 'BULKLOADER' AND d.STAGE_FILE_NAME = c.RECORD_SOURCE)");
            return rows.Where(r => busyClients == null || !busyClients.Contains(r.S("CLIENT_ID"))).Select(r => new Orphan
            {
                RunId = r.S("RUN_ID"), Client = r.S("CLIENT_ID"), ServiceLine = r.S("SERVICE_LINE"), FileType = r.S("FILE_TYPE"), Status = r.S("STATUS"),
                Format = r.S("FORMAT_TYPE"), BusinessDate = r.S("BD"), Created = r.S("CR"), Landed = r.L("LANDED"), Traces = r.L("TRACES"),
                MapStarted = Truthy(r.S("MAP_STARTED")), LandStarted = Truthy(r.S("LAND_STARTED")), MergeStats = r.L("MERGE_STATS"),
                StgComplete = r.L("STG_COMPLETE"), StgOpenEmpty = r.L("STG_OPEN_EMPTY"), StgOther = r.L("STG_OTHER"), ClientUnconfirmed = r.L("UNCONFIRMED") > 0
            }).ToList();
        }

        private static bool Truthy(string v)
        {
            return string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || v == "1";
        }

        private static void Classify(Orphan o)
        {
            if (o.Status == "BATCH_CLAIMED" || o.Status == "IN_PROGRESS")
            {
                if (o.Status == "BATCH_CLAIMED" && o.Traces == 0 && !o.MapStarted && !o.LandStarted)
                {
                    o.Kind = "CLAIMED_UNTOUCHED";
                }
                else if (o.MergeStats == 0)
                {
                    // fix 4 (2026-12-13): cut off mid-load. The lanes load takes it over and finishes it with the pipeline's own
                    // steps; its landing is FORCE=TRUE and replaces only this run's rows, so the second COPY is not skipped.
                    o.Kind = "CUT_OFF";
                    o.Outcome = "cut off mid-load (" + o.Status + ", traces " + o.Traces + ", mapping " + (o.MapStarted ? "started" : "not started") +
                                ", landing " + (o.LandStarted ? "started" : "not started") + "), nothing merged";
                }
                else
                {
                    o.Kind = "PERSON";
                    o.Outcome = "cut off with part of its merge written (" + o.MergeStats + " merge stat row(s)): look at DEX.AUD_MDM_MERGE_STATS for this run";
                }

                return;
            }

            // STAGED
            if (o.StgOther > 0)
            {
                o.Kind = "PERSON";
                o.Outcome = "its staging-to-MDM record is in an unexpected state (" + o.StgOther + " row(s)): look at DEX.CTL_STG_LOAD for this run";
            }
            else if (o.MergeStats > 0 || (o.StgComplete > 0 && o.StgOpenEmpty == 0))
            {
                o.Kind = "MERGED_NOT_CLOSED";
            }
            else if (o.StgComplete == 0)
            {
                if (o.ClientUnconfirmed)
                {
                    o.Kind = "PERSON";
                    o.Outcome = "a column mapping of this client is NOT confirmed: the pipeline's MDM_MERGE gate holds the merge until an SME confirms it " +
                                "(Column Mapping), then this command merges it";
                }
                else
                {
                    o.Kind = "STAGED_NOT_MERGED";
                }
            }
            else
            {
                o.Kind = "PERSON";
                o.Outcome = "part of its merge completed and part did not: re-merging could double rows; look at DEX.CTL_STG_LOAD and AUD_MDM_MERGE_STATS";
            }
        }

        private static string Plan(Orphan o)
        {
            switch (o.Kind)
            {
                case "CLAIMED_UNTOUCHED": return "put it back to PENDING (the next load claims and loads it)";
                case "STAGED_NOT_MERGED": return "merge it (SP_MDM_MERGE), run the MDM1 DQ gate, close it (SP_RUN_CLOSE), run the RUN DQ gate";
                case "MERGED_NOT_CLOSED": return "run the MDM1 DQ gate, close it (SP_RUN_CLOSE), run the RUN DQ gate";
                case "CUT_OFF": return "left for the load: a double-click (lanes engine) takes the run over and finishes it with DEX.SP_BULK_PROCESS";
                default: return "leave it";
            }
        }

        private static bool Fix(Db db, Logger log, Orphan o)
        {
            try
            {
                if (o.Kind == "CLAIMED_UNTOUCHED")
                {
                    int k = db.Exec("UPDATE " + db.Dex("CTL_LANDING_LOAD") + " SET STATUS = 'PENDING', BATCH_ID = NULL WHERE RUN_ID = ? AND STATUS = 'BATCH_CLAIMED'", o.RunId);
                    o.Outcome = k == 1 ? "DONE: back to PENDING" : "NOT DONE: its status changed meanwhile";
                    log.Log("RECOVER : " + o.Client + " run " + o.RunId + " - " + o.Outcome);
                    return k == 1;
                }

                if (o.Kind == "STAGED_NOT_MERGED")
                {
                    // the merge's own bookkeeping: an interrupted IN_PROGRESS row that wrote nothing would make the incremental
                    // filter skip the run (SP_RERUN_FROM clears it the same way before a re-merge)
                    db.Exec("DELETE FROM " + db.Dex("CTL_STG_LOAD") + " WHERE RUN_ID = ? AND STATUS = 'IN_PROGRESS' AND COALESCE(ROWS_WRITTEN, 0) = 0", o.RunId);
                    string t0 = db.Select("SELECT TO_VARCHAR(CURRENT_TIMESTAMP(), 'YYYY-MM-DD HH24:MI:SS.FF3') AS T").First().S("T");
                    db.Exec("UPDATE " + db.Dex("AUD_PIPELINE_METRICS") + " SET STAGING_STARTED_AT = CURRENT_TIMESTAMP() WHERE RUN_ID = ?", o.RunId);
                    string res = db.Call("CALL " + db.Dex("SP_MDM_MERGE") + "(?, ?, ?, ?, 0, 1)", o.RunId, o.Client, o.ServiceLine, o.FileType);
                    long failed = db.Select("SELECT COUNT(*) AS N FROM " + db.Dex("AUD_DECISION_TRACE") + " WHERE RUN_ID = ? AND STAGE_NAME = 'MDM_MERGE' " +
                                            "AND DECISION_ACTOR = 'SP_MDM_MERGE' AND OUTCOME = 'FAILED' AND CREATED_AT >= TO_TIMESTAMP_NTZ(?)", o.RunId, t0).First().L("N");
                    // rows the merge read: its CTL_STG_LOAD bookkeeping or its per-entity merge stats, whichever it wrote
                    Dictionary<string, object> w = db.Select(
                        "SELECT GREATEST((SELECT COALESCE(SUM(ROWS_READ), 0) FROM " + db.Dex("CTL_STG_LOAD") + " WHERE RUN_ID = ?), " +
                        "(SELECT COALESCE(SUM(ROWS_STAGED), 0) FROM " + db.Dex("AUD_MDM_MERGE_STATS") + " WHERE RUN_ID = ?)) AS R, " +
                        "GREATEST((SELECT COALESCE(SUM(ROWS_WRITTEN), 0) FROM " + db.Dex("CTL_STG_LOAD") + " WHERE RUN_ID = ?), " +
                        "(SELECT COALESCE(SUM(ROWS_WRITTEN), 0) FROM " + db.Dex("AUD_MDM_MERGE_STATS") + " WHERE RUN_ID = ?)) AS W, 1 AS N",
                        o.RunId, o.RunId, o.RunId, o.RunId).First();
                    if (failed > 0)
                    {
                        o.Outcome = "NOT DONE: the merge reported FAILED (" + Short(res, 200) + "); the run is left STAGED, see DEX.AUD_ERROR_LOG";
                        log.Log("RECOVER : " + o.Client + " run " + o.RunId + " - " + o.Outcome);
                        return false;
                    }

                    if (o.Landed > 0 && w.L("R") == 0)
                    {
                        o.Outcome = "NOT DONE: the merge read 0 of the " + o.Landed + " staged row(s) - not closed, so no file is reported loaded with its rows missing";
                        log.Log("RECOVER : " + o.Client + " run " + o.RunId + " - " + o.Outcome);
                        return false;
                    }

                    o.Outcome = "merged (read " + w.L("R") + ", written " + w.L("W") + "); ";
                }

                Gate(db, o, "MDM1");
                string rec = db.Call("CALL " + db.Dex("SP_RUN_CLOSE") + "(?)", o.RunId);
                Gate(db, o, "RUN");
                string st = db.Select("SELECT STATUS FROM " + db.Dex("CTL_LANDING_LOAD") + " WHERE RUN_ID = ?", o.RunId).Select(r => r.S("STATUS")).FirstOrDefault() ?? "";
                o.Outcome = (st == "COMPLETE" ? "DONE: " : "CLOSED AS " + st + ": ") + o.Outcome + "closed (" + Short(rec, 120) + ")";
                log.Log("RECOVER : " + o.Client + " run " + o.RunId + " - " + o.Outcome);
                return st == "COMPLETE";
            }
            catch (Exception ex)
            {
                o.Outcome = "NOT DONE: " + ex.GetType().Name + ": " + Short(ex.Message, 300);
                log.Log("RECOVER : " + o.Client + " run " + o.RunId + " - " + o.Outcome);
                return false;
            }
        }

        /// <summary>A DQ gate is observe-only in the pipeline: a failure to run it is logged, never fatal.</summary>
        private static void Gate(Db db, Orphan o, string layer)
        {
            try
            {
                db.Call("CALL " + db.Dex("SP_DQ_GATE") + "(?, ?, ?, ?, ?)", o.RunId, o.Client, o.ServiceLine, o.FileType, layer);
            }
            catch (Exception ex)
            {
                o.Outcome += layer + " DQ gate not run (" + Short(ex.Message, 100) + "); ";
            }
        }

        private static string Short(string s, int n)
        {
            s = (s ?? "").Replace('\r', ' ').Replace('\n', ' ');
            return s.Length <= n ? s : s.Substring(0, n);
        }
    }
}
