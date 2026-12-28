using System;
using System.Collections.Generic;
using System.Linq;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// Whether a client's files can go through the pipeline with nobody needed (D2): every active mapping confirmed (the
    /// MDM_MERGE gate holds a run while any is not), no open review ticket, and every multi-record enable's catalog
    /// reviewed (the FACS gate). A client with no mapping at all has never had a first file reviewed.
    /// </summary>
    internal sealed class Readiness
    {
        private readonly Dictionary<string, string> _why = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _withMapping = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public int ClientsWithMapping { get { return _withMapping.Count; } }

        public static Readiness Read(Db db)
        {
            Readiness r = new Readiness();
            foreach (Dictionary<string, object> x in db.Query(
                         "SELECT CLIENT_ID, COUNT(*) AS N, COUNT_IF(NOT COALESCE(MAPPING_CONFIRMED, FALSE)) AS U, " +
                         "LISTAGG(IFF(NOT COALESCE(MAPPING_CONFIRMED, FALSE), FILE_TYPE, NULL), ', ') WITHIN GROUP (ORDER BY FILE_TYPE) AS UL " +
                         "FROM (SELECT CLIENT_ID, FILE_TYPE, COALESCE(FEED_FILE_TYPE, '') AS FEED, MAPPING_CONFIRMED FROM " + db.Dex("CFG_MAPPING_MASTER") +
                         " WHERE IS_ACTIVE QUALIFY ROW_NUMBER() OVER (PARTITION BY CLIENT_ID, SERVICE_LINE, FILE_TYPE, COALESCE(FEED_FILE_TYPE, '') ORDER BY VERSION DESC) = 1) " +
                         "GROUP BY CLIENT_ID"))
            {
                string c = x.S("CLIENT_ID");
                r._withMapping.Add(c);
                if (x.L("U") > 0)
                {
                    r.Add(c, x.L("U") + " of " + x.L("N") + " mapping(s) not confirmed: " + x.S("UL"));
                }
            }

            // 2026-12-27: only a ticket that can still hold a run blocks the client. A ticket whose run is gone (rolled back or
            // backed out, the ticket never closed), finished (COMPLETE / FAILED / QUARANTINED), or followed by a later COMPLETE run of
            // the client stops nothing in the pipeline - yet it held 2,702 files of DQ-clear clients (MCD3_COLLABORATIVE_IMAGING_...:
            // 2,539 behind one orphan TRANSFORM ticket of 2026-12-15). A ticket with no run at all still blocks (client-level).
            foreach (Dictionary<string, object> x in db.Query(
                         "SELECT t.CLIENT_ID, COUNT(*) AS N, LISTAGG(DISTINCT t.TICKET_TYPE, ', ') AS T FROM " + db.Dex("HITL_TICKET") + " t " +
                         "LEFT JOIN " + db.Dex("CTL_LANDING_LOAD") + " c ON c.RUN_ID = t.RUN_ID " +
                         "WHERE t.STATUS IN ('OPEN', 'IN_REVIEW') AND (" +
                         "  (COALESCE(t.RUN_ID, '') = '') OR " +
                         "  (c.RUN_ID IS NOT NULL AND UPPER(COALESCE(c.STATUS, '')) NOT IN ('COMPLETE', 'OK', 'FAILED', 'QUARANTINED', 'ROLLED_BACK', 'PURGED', 'CANCELLED', 'COMPLETED') " +
                         "   AND NOT EXISTS (SELECT 1 FROM " + db.Dex("CTL_LANDING_LOAD") + " l WHERE l.CLIENT_ID = t.CLIENT_ID AND l.STATUS = 'COMPLETE' AND l.CREATED_AT > c.CREATED_AT))) " +
                         "GROUP BY t.CLIENT_ID"))
            {
                r.Add(x.S("CLIENT_ID"), x.L("N") + " open review ticket(s) on a run still waiting: " + x.S("T"));
            }

            // The pipeline's first-load catalog gate (facs_multi_stage._catalog_gate_cleared): it stops - or, for a file
            // without record codes, FAILS - every multi-record file of a client while ANY active enable of the client is
            // not CATALOG_REVIEWED, whatever the enable's DECLARED_FORMAT says, unless the confirmed-config flag is on.
            // (PROD 2026-12-10: MCD2_HELEN_NEWBERRY_MY_HEALTH, enables 'headerless', files delimited_multi, failed.)
            foreach (Dictionary<string, object> x in db.Query(
                         "SELECT e.CLIENT_ID, LISTAGG(DISTINCT e.FILE_TYPE, ', ') AS F FROM " + db.Dex("CFG_ENABLE") + " e " +
                         "WHERE e.IS_ACTIVE AND NOT COALESCE(e.CATALOG_REVIEWED, FALSE) " +
                         "AND (LOWER(COALESCE(e.DECLARED_FORMAT, '')) = 'multi_record' OR EXISTS (SELECT 1 FROM " + db.Dex("CTL_LANDING_LOAD") +
                         " l WHERE l.CLIENT_ID = e.CLIENT_ID AND (LOWER(COALESCE(l.FORMAT_TYPE, '')) LIKE '%multi%' OR LOWER(COALESCE(l.FORMAT_TYPE, '')) LIKE '%keyed%'))) " +
                         "AND NOT EXISTS (SELECT 1 FROM " + db.Dex("CFG_SYSTEM_CONFIG") + " c WHERE c.CONFIG_GROUP = 'pipeline' " +
                         "AND c.CONFIG_KEY IN ('ai_first_confirmed', 'ai_first_confirmed:' || UPPER(e.CLIENT_ID)) " +
                         "AND LOWER(TRIM(c.CONFIG_VALUE)) IN ('true', '1', 'yes', 'on')) " +
                         "GROUP BY e.CLIENT_ID"))
            {
                r.Add(x.S("CLIENT_ID"), "record-type catalog not signed off (enable(s) " + x.S("F") +
                                        "): the pipeline stops or fails its multi-record files until an SME approves it, or Backfill signs it off");
            }

            return r;
        }

        private void Add(string client, string why)
        {
            string had;
            _why[client] = _why.TryGetValue(client, out had) ? had + "; " + why : why;
        }

        /// <summary>Null when the client is ready.</summary>
        public string WhyNotReady(string clientId)
        {
            if (!_withMapping.Contains(clientId ?? ""))
            {
                return "No mapping yet: the client's first file has not been reviewed in Column Mapping.";
            }

            string why;
            return _why.TryGetValue(clientId ?? "", out why) ? why : null;
        }

        public IEnumerable<KeyValuePair<string, string>> NotReady()
        {
            return _why.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase);
        }
    }
}
