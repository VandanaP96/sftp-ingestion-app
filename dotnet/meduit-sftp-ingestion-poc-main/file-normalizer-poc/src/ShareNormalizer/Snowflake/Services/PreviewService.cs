using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Onboarding's file preview (added 2026-11-11, Meduit MDM app 2.20.16).
    ///
    /// WHY IT EXISTS: while a client is onboarded, the SME wants to read its first file - and that file is
    /// usually still PENDING in File review, so it is on this server only (the normalized tree, or
    /// quarantine) and not in any Snowflake stage. Approving it just to look at it would load it; keeping a
    /// sample of every client in a stage was ruled out. So the app ASKS: it writes one FILE_ACTIVITY_LOG row,
    /// ACTIVITY_TYPE='PREVIEW_REQUEST', ACTIVITY_STATUS='PENDING', for the file's DETAIL_ID.
    ///
    /// This service answers within seconds (its own thread, see <see cref="PreviewWatcher"/>; the 3-4
    /// minute workflow loop is not involved): it claims the request (IN_PROGRESS, with a token only this
    /// copy wrote, so two servers or two processes never both copy one file), PUTs a COPY of the file to
    /// @REVIEW_STAGE/INTAKE_PREVIEW/&lt;DETAIL_ID&gt;/ and marks the row SUCCESS (or FAILED with the reason).
    /// The file itself is never moved, renamed or changed, and its FILE_BATCH_DETAIL row is never written:
    /// its approval and ingestion stay exactly as they were. REVIEW_STAGE is no pipeline input.
    ///
    /// A request whose file is not on THIS server (another server's tree) is left PENDING for the server
    /// that has it. A copy is removed after <see cref="Config.PreviewKeepHours"/> (the app also removes it
    /// once the feed is registered) and its request row is marked EXPIRED.
    /// </summary>
    internal sealed class PreviewService : IDisposable
    {
        public const string RequestType = "PREVIEW_REQUEST";
        public const string Folder = "INTAKE_PREVIEW";

        private readonly Config _config;
        private readonly Logger _logger;
        private readonly SnowflakeContext _context;
        private readonly ISnowflakeExecutor _sql;
        private readonly ISnowflakeExecutor _stage;
        private readonly string _stageName;

        public PreviewService(
            Config config,
            Logger logger)
        {
            _config = config;
            _logger = logger;

            _context =
                new SnowflakeContext(
                    config,
                    logger);

            // The copies go to their own stage (REVIEW_STAGE by default), through the same SnowCLI upload the
            // stage upload uses - only the stage differs, so the context's stage is pointed at it.
            _stageName =
                string.IsNullOrWhiteSpace(config.PreviewStage)
                    ? "REVIEW_STAGE"
                    : config.PreviewStage.Trim();

            _context.Config.Stage = _stageName;

            ProcessRunner runner =
                new ProcessRunner(
                    config,
                    logger);

            SnowflakeExecutorFactory factory =
                new SnowflakeExecutorFactory(
                    _context,
                    runner,
                    logger);

            _sql = factory.CreateSqlExecutor();
            _stage = factory.CreateStageExecutor();
        }

        /// <summary>Answers the open requests of the last 30 minutes. Returns how many copies were made.</summary>
        public int ServeOnce()
        {
            string activity = _context.Config.FullActivityTable;
            string detail = _context.Config.FullDetailTable;

            List<string[]> rows =
                _sql.ExecuteQueryRows(
                    "SELECT a.ACTIVITY_ID, a.DETAIL_ID, COALESCE(d.CURRENT_PATH, ''), COALESCE(d.QUARANTINE_PATH, ''), "
                    + "COALESCE(d.ARCHIVE_PATH, ''), COALESCE(d.ORIGINAL_PATH, ''), COALESCE(d.CURRENT_FILE_NAME, d.ORIGINAL_FILE_NAME, '') "
                    + "FROM " + activity + " a JOIN " + detail + " d ON d.DETAIL_ID = a.DETAIL_ID "
                    + "WHERE a.ACTIVITY_TYPE = '" + RequestType + "' AND a.ACTIVITY_STATUS = 'PENDING' "
                    + "AND a.EXECUTED_TIME >= DATEADD(minute, -30, CURRENT_TIMESTAMP()::TIMESTAMP_NTZ) "
                    + "ORDER BY a.ACTIVITY_ID LIMIT 10");

            int made = 0;

            foreach (string[] row in rows)
            {
                long activityId;
                long detailId;

                if (row.Length < 7
                    || !long.TryParse(row[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out activityId)
                    || !long.TryParse(row[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out detailId))
                {
                    continue;
                }

                // The file as it sits on this server now: normalized tree, quarantine, archive, then where it came from.
                string local = null;

                for (int i = 2; i <= 5 && local == null; i++)
                {
                    if (!string.IsNullOrWhiteSpace(row[i]) && File.Exists(LongPath.ToLongPathSafe(row[i])))
                    {
                        local = row[i];
                    }
                }

                if (local == null)
                {
                    continue; // another server's file: that server answers
                }

                if (Serve(activity, activityId, detailId, local, row[6]))
                {
                    made++;
                }
            }

            return made;
        }

        private bool Serve(string activity, long activityId, long detailId, string local, string fileName)
        {
            string token =
                "Copying on " + Environment.MachineName + " " + Guid.NewGuid().ToString("N");

            _sql.ExecuteSql(
                "UPDATE " + activity + " SET ACTIVITY_STATUS = 'IN_PROGRESS', ACTIVITY_MESSAGE = " + Sql(token)
                + " WHERE ACTIVITY_ID = " + activityId.ToString(CultureInfo.InvariantCulture) + " AND ACTIVITY_STATUS = 'PENDING'");

            string owner =
                _sql.ExecuteScalar(
                    "SELECT ACTIVITY_MESSAGE FROM " + activity + " WHERE ACTIVITY_ID = " + activityId.ToString(CultureInfo.InvariantCulture));

            if (!string.Equals(owner, token, StringComparison.Ordinal))
            {
                return false; // another copy of this service claimed it first
            }

            DateTime started = DateTime.UtcNow;
            string tempFolder = null;

            try
            {
                long size = new FileInfo(LongPath.ToLongPathSafe(local)).Length;
                long max = (long)Math.Max(1, _config.PreviewMaxMb) * 1024L * 1024L;

                if (size > max)
                {
                    throw new ApplicationException(
                        "The file is " + (size / 1048576L).ToString(CultureInfo.InvariantCulture) + " MB, larger than the "
                        + _config.PreviewMaxMb.ToString(CultureInfo.InvariantCulture) + " MB a preview copy may be. Download it from the share instead.");
                }

                // The copy keeps the file's name, made safe for a stage path the app may read (no quote, backslash or
                // semicolon). A folder per request, so two copies never share a temp path.
                string name = SafeName(string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(local) : fileName);

                tempFolder =
                    Path.Combine(
                        Path.GetTempPath(),
                        "ShareNormalizerPreview",
                        activityId.ToString(CultureInfo.InvariantCulture));

                Directory.CreateDirectory(tempFolder);

                string tempFile = Path.Combine(tempFolder, name);

                File.Copy(
                    LongPath.ToLongPathSafe(local),
                    tempFile,
                    true);

                string stageFolder = Folder + "/" + detailId.ToString(CultureInfo.InvariantCulture);

                // Same name, same folder: a copy from an earlier request is overwritten (the app reads the newest).
                if (!_stage.PutFile(tempFile, stageFolder))
                {
                    throw new ApplicationException("PUT returned FALSE.");
                }

                double seconds = (DateTime.UtcNow - started).TotalSeconds;

                // Only while the request is still ours: the app CANCELS it when the person leaves
                // onboarding before the copy arrives (2026-11-12), and then the copy is not wanted.
                _sql.ExecuteSql(
                    "UPDATE " + activity + " SET ACTIVITY_STATUS = 'SUCCESS', ACTIVITY_MESSAGE = "
                    + Sql("Preview copy: @" + _stageName + "/" + stageFolder + "/" + name)
                    + ", DURATION_SECONDS = " + seconds.ToString("0.###", CultureInfo.InvariantCulture)
                    + " WHERE ACTIVITY_ID = " + activityId.ToString(CultureInfo.InvariantCulture)
                    + " AND ACTIVITY_STATUS = 'IN_PROGRESS'");

                string status =
                    _sql.ExecuteScalar(
                        "SELECT ACTIVITY_STATUS FROM " + activity + " WHERE ACTIVITY_ID = " + activityId.ToString(CultureInfo.InvariantCulture));

                if (!string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                {
                    _stage.RemoveStageFile(stageFolder + "/");

                    _logger.Log(
                        "PREVIEW : DETAIL_ID " + detailId.ToString(CultureInfo.InvariantCulture) + " request was " + (status ?? "removed")
                        + " while copying - the copy was removed again.");

                    return false;
                }

                _logger.Log(
                    "PREVIEW : DETAIL_ID " + detailId.ToString(CultureInfo.InvariantCulture) + " copied to @" + _stageName + "/" + stageFolder
                    + " in " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s.");

                return true;
            }
            catch (Exception ex)
            {
                _logger.Log(
                    "PREVIEW : DETAIL_ID " + detailId.ToString(CultureInfo.InvariantCulture) + " FAILED : " + ex.Message);

                string reason = ex.Message ?? "";

                if (reason.Length > 900)
                {
                    reason = reason.Substring(0, 900);
                }

                try
                {
                    _sql.ExecuteSql(
                        "UPDATE " + activity + " SET ACTIVITY_STATUS = 'FAILED', ACTIVITY_MESSAGE = 'Preview copy failed', ERROR_MESSAGE = "
                        + Sql(reason) + " WHERE ACTIVITY_ID = " + activityId.ToString(CultureInfo.InvariantCulture));
                }
                catch (Exception inner)
                {
                    _logger.Log("PREVIEW : could not mark the request FAILED : " + inner.Message);
                }

                return false;
            }
            finally
            {
                if (tempFolder != null)
                {
                    try
                    {
                        Directory.Delete(tempFolder, true);
                    }
                    catch
                    {
                        // A temp folder left behind is harmless; the next request uses its own.
                    }
                }
            }
        }

        /// <summary>Removes copies older than <see cref="Config.PreviewKeepHours"/> and marks their requests EXPIRED.</summary>
        public int RemoveOld()
        {
            string activity = _context.Config.FullActivityTable;

            List<string[]> rows =
                _sql.ExecuteQueryRows(
                    "SELECT ACTIVITY_ID, DETAIL_ID FROM " + activity + " WHERE ACTIVITY_TYPE = '" + RequestType + "' AND ACTIVITY_STATUS = 'SUCCESS' "
                    + "AND EXECUTED_TIME < DATEADD(hour, -" + Math.Max(1, _config.PreviewKeepHours).ToString(CultureInfo.InvariantCulture)
                    + ", CURRENT_TIMESTAMP()::TIMESTAMP_NTZ) ORDER BY ACTIVITY_ID LIMIT 50");

            int removed = 0;

            foreach (string[] row in rows)
            {
                long activityId;
                long detailId;

                if (row.Length < 2
                    || !long.TryParse(row[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out activityId)
                    || !long.TryParse(row[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out detailId))
                {
                    continue;
                }

                // A newer request of the same file may have made a fresh copy: keep the folder then.
                string newer =
                    _sql.ExecuteScalar(
                        "SELECT COUNT(*) FROM " + activity + " WHERE ACTIVITY_TYPE = '" + RequestType + "' AND DETAIL_ID = "
                        + detailId.ToString(CultureInfo.InvariantCulture) + " AND ACTIVITY_ID > " + activityId.ToString(CultureInfo.InvariantCulture)
                        + " AND ACTIVITY_STATUS IN ('PENDING', 'IN_PROGRESS', 'SUCCESS')");

                if (newer != "0")
                {
                    _sql.ExecuteSql("UPDATE " + activity + " SET ACTIVITY_STATUS = 'EXPIRED' WHERE ACTIVITY_ID = " + activityId.ToString(CultureInfo.InvariantCulture));
                    continue;
                }

                _stage.RemoveStageFile(Folder + "/" + detailId.ToString(CultureInfo.InvariantCulture) + "/");

                _sql.ExecuteSql(
                    "UPDATE " + activity + " SET ACTIVITY_STATUS = 'EXPIRED', ACTIVITY_MESSAGE = 'Preview copy removed after "
                    + Math.Max(1, _config.PreviewKeepHours).ToString(CultureInfo.InvariantCulture) + " hours' WHERE ACTIVITY_ID = "
                    + activityId.ToString(CultureInfo.InvariantCulture));

                removed++;
            }

            if (removed > 0)
            {
                _logger.Log("PREVIEW : " + removed.ToString(CultureInfo.InvariantCulture) + " old preview copies removed.");
            }

            return removed;
        }

        /// <summary>The name a stage path the app reads may carry: no quote, backslash, semicolon or control character.</summary>
        internal static string SafeName(string name)
        {
            StringBuilder sb = new StringBuilder();

            foreach (char c in name ?? "")
            {
                sb.Append(c == '\'' || c == '\\' || c == ';' || c == '/' || char.IsControl(c) ? '_' : c);
            }

            string safe = sb.ToString().Trim();

            return safe.Length == 0 ? "file" : safe;
        }

        private static string Sql(string value)
        {
            return "'" + (value ?? "").Replace("\\", "\\\\").Replace("'", "''") + "'";
        }

        public void Dispose()
        {
            _sql.Dispose();
            _stage.Dispose();
        }
    }

    /// <summary>
    /// Runs <see cref="PreviewService"/> on its own background thread for as long as this process lives
    /// (every <see cref="Config.PreviewPollSeconds"/> seconds; old copies are cleared once an hour), so a
    /// request is answered in seconds whatever the workflow loop is doing. Errors are logged and the
    /// next poll tries again; nothing here can stop the workflow.
    /// </summary>
    internal static class PreviewWatcher
    {
        public static Thread Start(
            Config config,
            Logger logger)
        {
            if (config == null || !config.SnowflakeEnabled || config.PreviewPollSeconds <= 0)
            {
                return null;
            }

            Thread thread =
                new Thread(() => Run(config, logger))
                {
                    IsBackground = true,
                    Name = "PreviewWatcher",
                };

            thread.Start();

            logger.Log(
                "PREVIEW watcher started : answers onboarding's preview requests every "
                + config.PreviewPollSeconds.ToString(CultureInfo.InvariantCulture) + " s (stage "
                + (string.IsNullOrWhiteSpace(config.PreviewStage) ? "REVIEW_STAGE" : config.PreviewStage) + ").");

            return thread;
        }

        private static void Run(
            Config config,
            Logger logger)
        {
            PreviewService service = null;
            DateTime nextCleanup = DateTime.UtcNow.AddMinutes(1);
            int failures = 0;

            while (true)
            {
                try
                {
                    if (service == null)
                    {
                        service = new PreviewService(config, logger);
                    }

                    service.ServeOnce();

                    if (DateTime.UtcNow >= nextCleanup)
                    {
                        nextCleanup = DateTime.UtcNow.AddHours(1);
                        service.RemoveOld();
                    }

                    failures = 0;
                }
                catch (Exception ex)
                {
                    failures++;

                    // A dead connection is rebuilt on the next poll; the log gets the first failures of a run, not one per poll.
                    if (failures <= 3)
                    {
                        logger.Log("PREVIEW watcher : poll FAILED : " + ex.Message);
                    }

                    try
                    {
                        if (service != null)
                        {
                            service.Dispose();
                        }
                    }
                    catch
                    {
                    }

                    service = null;
                }

                Thread.Sleep(
                    Math.Max(1, config.PreviewPollSeconds) * 1000 * (failures > 3 ? 6 : 1));
            }
        }
    }
}
