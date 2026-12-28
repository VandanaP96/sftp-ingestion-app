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
    /// What bulkScope=ALL means (bulkAllMeans=cleared, the default): only the clients whose loads are finished and
    /// clean, so a bulk load never piles more files on a client someone is still fixing. A client qualifies when it
    /// has rows in MDM (MDM_1 tables, by SOURCE_CLIENT) and, for EVERY feed it has loaded, the newest run:
    ///   1. closed COMPLETE (the file reached MDM),
    ///   2. has DQ results on all four layers (LANDING, STAGING, MDM1, RUN),
    ///   3. has no failing DQ check left without an APPROVED justification, and no justification still waiting
    ///      for approval (the Load Audit "Cleared" state).
    /// Every other client is listed in eligibility.csv with the reason it was left out.
    /// </summary>
    internal static class Eligibility
    {
        public static Scope Apply(Db db, string runFolder, Logger log)
        {
            List<string> eligible = Cleared(db, runFolder, log);
            return Scope.FromClients(eligible, "ALL closed and DQ-clean clients (" + eligible.Count + ")");
        }

        /// <summary>The closed and DQ-clean clients (the rule above); eligibility.csv lists every client and why.</summary>
        public static List<string> Cleared(Db db, string runFolder, Logger log)
        {
            string sql =
                "WITH latest AS (SELECT CLIENT_ID, FILE_TYPE, RUN_ID, UPPER(STATUS) AS STATUS FROM " + db.Dex("CTL_LANDING_LOAD") +
                " WHERE CLIENT_ID IS NOT NULL AND FILE_TYPE IS NOT NULL AND UPPER(COALESCE(STATUS, '')) NOT IN ('PURGED') " +
                "QUALIFY ROW_NUMBER() OVER (PARTITION BY CLIENT_ID, FILE_TYPE ORDER BY CREATED_AT DESC) = 1), " +
                "layers AS (SELECT l.RUN_ID, COUNT(DISTINCT c.LAYER) AS N FROM latest l LEFT JOIN " + db.Dex("AUD_DQ_CHECK") +
                " c ON c.RUN_ID = l.RUN_ID AND c.LAYER IN ('LANDING', 'STAGING', 'MDM1', 'RUN') GROUP BY l.RUN_ID), " +
                "fails AS (SELECT c.RUN_ID, COUNT(*) AS N FROM " + db.Dex("AUD_DQ_CHECK") + " c JOIN latest l ON l.RUN_ID = c.RUN_ID " +
                "WHERE c.STATUS = 'FAIL' AND NOT EXISTS (SELECT 1 FROM " + db.Dex("DQ_LOAD_JUSTIFICATION") +
                " j WHERE j.RUN_ID = c.RUN_ID AND j.KIND = 'CHECK' AND j.CHECK_CODE = c.CHECK_CODE AND j.DECISION = 'APPROVED') GROUP BY c.RUN_ID), " +
                "waiting AS (SELECT j.RUN_ID, COUNT(*) AS N FROM " + db.Dex("DQ_LOAD_JUSTIFICATION") + " j JOIN latest l ON l.RUN_ID = j.RUN_ID " +
                "WHERE j.DECISION = 'PENDING' GROUP BY j.RUN_ID) " +
                "SELECT l.CLIENT_ID, COUNT(*) AS FEEDS, " +
                "COUNT_IF(l.STATUS NOT IN ('COMPLETE', 'OK')) AS NOT_CLOSED, " +
                "LISTAGG(IFF(l.STATUS NOT IN ('COMPLETE', 'OK'), l.FILE_TYPE || '=' || l.STATUS, NULL), ', ') AS NOT_CLOSED_LIST, " +
                "COUNT_IF(COALESCE(y.N, 0) < 4) AS LAYERS_MISSING, " +
                "COALESCE(SUM(f.N), 0) AS FAILS, COALESCE(SUM(w.N), 0) AS WAITING " +
                "FROM latest l LEFT JOIN layers y ON y.RUN_ID = l.RUN_ID LEFT JOIN fails f ON f.RUN_ID = l.RUN_ID " +
                "LEFT JOIN waiting w ON w.RUN_ID = l.RUN_ID GROUP BY l.CLIENT_ID ORDER BY l.CLIENT_ID";
            List<Dictionary<string, object>> rows = db.Query(sql, 1800);

            // rows in MDM: every MDM_1 table that carries SOURCE_CLIENT (backup copies excluded)
            HashSet<string> inMdm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> tables = db.Query(
                    "SELECT TABLE_NAME FROM " + db.Database + ".INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'MDM_1' AND COLUMN_NAME = 'SOURCE_CLIENT' " +
                    "AND TABLE_NAME NOT LIKE '%BKP%' AND TABLE_NAME NOT LIKE '%BACKUP%' AND TABLE_NAME NOT LIKE '%BYPASS_RECORDS%'")
                .Select(t => t.S("TABLE_NAME")).Where(t => System.Text.RegularExpressions.Regex.IsMatch(t, "^[A-Z0-9_]+$")).ToList();
            if (tables.Count > 0)
            {
                string union = string.Join(" UNION ", tables.Select(t => "SELECT DISTINCT SOURCE_CLIENT AS C FROM " + db.Database + ".MDM_1." + t));
                foreach (Dictionary<string, object> r in db.Query("SELECT DISTINCT C FROM (" + union + ") WHERE C IS NOT NULL", 1800))
                {
                    inMdm.Add(r.S("C"));
                }
            }

            List<string> eligible = new List<string>();
            StringBuilder csv = new StringBuilder("CLIENT_ID,ELIGIBLE,FEEDS,REASON\r\n");
            foreach (Dictionary<string, object> r in rows)
            {
                List<string> why = new List<string>();
                if (!inMdm.Contains(r.S("CLIENT_ID")))
                {
                    why.Add("no rows in MDM");
                }

                if (r.L("NOT_CLOSED") > 0)
                {
                    why.Add("newest run not COMPLETE (" + r.S("NOT_CLOSED_LIST") + ")");
                }

                if (r.L("LAYERS_MISSING") > 0)
                {
                    why.Add(r.L("LAYERS_MISSING") + " feed(s) without DQ results on all 4 layers");
                }

                if (r.L("FAILS") > 0)
                {
                    why.Add(r.L("FAILS") + " failing DQ check(s) without an approved justification");
                }

                if (r.L("WAITING") > 0)
                {
                    why.Add(r.L("WAITING") + " justification(s) waiting for approval");
                }

                string client = r.S("CLIENT_ID");
                if (why.Count == 0)
                {
                    eligible.Add(client);
                }

                csv.Append(Csv(client)).Append(',').Append(why.Count == 0 ? "Y" : "N").Append(',')
                    .Append(r.L("FEEDS").ToString(CultureInfo.InvariantCulture)).Append(',').Append(Csv(string.Join("; ", why))).Append("\r\n");
            }

            File.WriteAllText(Path.Combine(runFolder, "eligibility.csv"), csv.ToString(), new UTF8Encoding(false));
            log.Log("SCOPE : ALL = the " + eligible.Count + " of " + rows.Count + " loaded clients with rows in MDM (" + tables.Count +
                    " MDM_1 tables) and every DQ error cleared (newest run of every feed COMPLETE, DQ on all 4 layers, no failing " +
                    "check without an approved justification, none waiting for approval). The others and why: eligibility.csv.");
            return eligible;
        }

        /// <summary>
        /// 2026-12-28 (cleared-first): the FEEDS (CLIENT_ID|FILE_TYPE, upper case) whose own newest run is COMPLETE, has DQ on all
        /// four layers, no failing check without an approved justification and none waiting - DQ-clean at enable level, even
        /// when another feed of the same client is not. These load first too.
        /// </summary>
        public static HashSet<string> ClearedFeeds(Db db)
        {
            string sql =
                "WITH latest AS (SELECT CLIENT_ID, FILE_TYPE, RUN_ID, UPPER(STATUS) AS STATUS FROM " + db.Dex("CTL_LANDING_LOAD") +
                " WHERE CLIENT_ID IS NOT NULL AND FILE_TYPE IS NOT NULL AND UPPER(COALESCE(STATUS, '')) NOT IN ('PURGED') " +
                "QUALIFY ROW_NUMBER() OVER (PARTITION BY CLIENT_ID, FILE_TYPE ORDER BY CREATED_AT DESC) = 1) " +
                "SELECT UPPER(l.CLIENT_ID) || '|' || UPPER(l.FILE_TYPE) AS K FROM latest l WHERE l.STATUS IN ('COMPLETE', 'OK') " +
                "AND (SELECT COUNT(DISTINCT c.LAYER) FROM " + db.Dex("AUD_DQ_CHECK") + " c WHERE c.RUN_ID = l.RUN_ID AND c.LAYER IN ('LANDING', 'STAGING', 'MDM1', 'RUN')) = 4 " +
                "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("AUD_DQ_CHECK") + " c WHERE c.RUN_ID = l.RUN_ID AND c.STATUS = 'FAIL' AND NOT EXISTS (SELECT 1 FROM " +
                db.Dex("DQ_LOAD_JUSTIFICATION") + " j WHERE j.RUN_ID = c.RUN_ID AND j.KIND = 'CHECK' AND j.CHECK_CODE = c.CHECK_CODE AND j.DECISION = 'APPROVED')) " +
                "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("DQ_LOAD_JUSTIFICATION") + " j WHERE j.RUN_ID = l.RUN_ID AND j.DECISION = 'PENDING')";
            return new HashSet<string>(db.Query(sql, 1800).Select(r => r.S("K")), StringComparer.Ordinal);
        }

        private static string Csv(string v)
        {
            v = v ?? "";
            return v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }
    }
}
