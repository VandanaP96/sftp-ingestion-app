using System;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Copies how each failed or quarantined pipeline run of an approved file ended into that file's own FILE_ACTIVITY_LOG
    /// (2026-12-28, user report MCD3_VALLEY_CHILDRENS VCHELNB DETAIL_ID 785353).
    ///
    /// The run of that file failed at STAGE_SETUP on 2026-11-26 (a layout change). On 2026-12-24 a direct
    /// CALL DEX.SP_CLIENT_PURGE deleted the client's runs and, with them, every AUD_ERROR_LOG / AUD_PIPELINE_RUN row of the
    /// run. The purge never touches the FILE_BATCH_* tables, so the file kept an old FAILED mark with nothing left anywhere
    /// to say why. The activity log is the one place no purge, reset or back-out deletes, so this pass copies each run's
    /// end there while the run still exists: one PIPELINE_RESULT row per (file, run, status), with the run's last real
    /// error (DQ gate warnings and INFO notes skipped). Insert-only and idempotent: a run already copied with the same
    /// status is skipped, so it costs one small INSERT per pass. The Meduit MDM desktop app writes the same row shape before
    /// its own purge/reset and shows these rows under File Intake > Why?. PHI-Zero: run ids, stages, codes and the
    /// pipeline's own (PHI-Zero) messages only.
    /// </summary>
    internal sealed class PipelineResultAuditService
    {
        /// <summary>Only runs created in this window are looked at each pass (the control table keeps every run).</summary>
        private const int LookbackDays = 30;

        private readonly Logger _logger;
        private readonly SnowflakeContext _context;
        private readonly ISnowflakeExecutor _executor;

        public PipelineResultAuditService(Config config, Logger logger)
        {
            _logger = logger;
            _context = new SnowflakeContext(config, logger);

            SnowflakeExecutorFactory factory =
                new SnowflakeExecutorFactory(
                    _context,
                    new ProcessRunner(config, logger),
                    logger);

            _executor = factory.CreateSqlExecutor();
        }

        public void Execute()
        {
            _logger.Log("");
            _logger.Log("==============================================================");
            _logger.Log("PIPELINE RESULT AUDIT");
            _logger.Log("==============================================================");

            string select = CandidateSelect(_context.Config);

            try
            {
                string n = _executor.ExecuteScalar("SELECT COUNT(*) FROM (" + select + ")");

                if (string.IsNullOrWhiteSpace(n) || n.Trim() == "0")
                {
                    _logger.Log("No failed or quarantined run is waiting to be copied to its file's log.");
                    return;
                }

                _executor.ExecuteSql(
                    "INSERT INTO " + _context.Config.FullActivityTable +
                    " (HEADER_ID, FOLDER_ID, DETAIL_ID, PROCESS_NAME, ACTIVITY_TYPE, ACTIVITY_STATUS, ACTIVITY_MESSAGE, EXECUTED_BY, EXECUTED_TIME, ERROR_CODE, ERROR_MESSAGE) " +
                    select + ";");

                _logger.Log("PIPELINE RESULT AUDIT : copied " + n.Trim() + " failed/quarantined run result(s) into FILE_ACTIVITY_LOG.");
            }
            catch (Exception ex)
            {
                // Never stops the pass: the copy is retried on the next one.
                _logger.Log("PIPELINE RESULT AUDIT : could not copy the run results : " + ex.Message);
            }
        }

        /// <summary>The rows to insert (same shape and dedupe key as the desktop app's purge snapshot).</summary>
        internal static string CandidateSelect(SnowflakeConfig cfg)
        {
            string db = cfg.Database + "." + cfg.Schema + ".";

            return
                "SELECT f.HEADER_ID, d.FOLDER_ID, d.DETAIL_ID, 'SFTP_INGESTION', 'PIPELINE_RESULT', LEFT(l.STATUS, 30), " +
                "LEFT('Run ' || l.RUN_ID || ' (' || l.CLIENT_ID || ') ' || l.STATUS || COALESCE(' - ' || l.QUARANTINE_REASON, '') || " +
                "COALESCE(' - last error at ' || e.PIPELINE_STAGE || ' [' || e.ERROR_CODE || ']: ' || REGEXP_REPLACE(e.MESSAGE, '\\\\s+', ' '), ''), 4000), " +
                "'ShareNormalizer', COALESCE(e.CREATED_AT, l.COMPLETED_AT, l.CREATED_AT), LEFT(COALESCE(e.ERROR_CODE, l.QUARANTINE_REASON), 100), LEFT(e.MESSAGE, 4000) " +
                "FROM " + db + "CTL_LANDING_LOAD l " +
                "JOIN " + cfg.FullDetailTable + " d ON d.STAGE_FILE_NAME = l.RECORD_SOURCE " +
                "JOIN " + cfg.FullFolderTable + " f ON f.FOLDER_ID = d.FOLDER_ID " +
                "LEFT JOIN (SELECT RUN_ID, PIPELINE_STAGE, ERROR_CODE, MESSAGE, CREATED_AT FROM " + db + "AUD_ERROR_LOG " +
                "WHERE ERROR_CODE <> 'DQ_GATE_WARNING' AND COALESCE(ERROR_CLASS, '') <> 'INFO' AND CREATED_AT >= DATEADD(day, -" + (LookbackDays + 5) + ", CURRENT_TIMESTAMP()) " +
                "QUALIFY ROW_NUMBER() OVER (PARTITION BY RUN_ID ORDER BY CREATED_AT DESC, ERROR_LOG_ID DESC) = 1) e ON e.RUN_ID = l.RUN_ID " +
                "WHERE l.STATUS IN ('FAILED', 'QUARANTINED') AND l.CREATED_AT >= DATEADD(day, -" + LookbackDays + ", CURRENT_TIMESTAMP()) " +
                "AND COALESCE(d.STAGE_FILE_NAME, '') <> '' " +
                "AND NOT EXISTS (SELECT 1 FROM " + cfg.FullActivityTable + " a WHERE a.DETAIL_ID = d.DETAIL_ID AND a.ACTIVITY_TYPE = 'PIPELINE_RESULT' " +
                "AND STARTSWITH(a.ACTIVITY_MESSAGE, 'Run ' || l.RUN_ID) AND a.ACTIVITY_STATUS = LEFT(l.STATUS, 30))";
        }
    }
}
