using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Meduit.ShareNormalizer;
using Meduit.ShareNormalizer.Snowflake.Helpers;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Services;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// The plan (phase 1, read only): every FILE_BATCH_DETAIL row in scope gets a decision - LOAD, or why not - its stage
    /// folder and file name exactly as ShareNormalizer's stage upload would build them, its business date, its place in
    /// its client-feed's date order and its lane. Nothing is uploaded, no row is changed.
    /// </summary>
    internal sealed class Planner
    {
        private const string EmptySha256 = "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855";

        private static readonly Regex TrailingDate = new Regex(@"_(\d{8})(\.[^.]*)?$", RegexOptions.Compiled);

        private readonly Config _cfg;
        private readonly BulkSettings _bulk;
        private readonly Logger _log;
        private readonly Db _db;
        private readonly Scope _scope;

        /// <summary>Where ShareNormalizer's per-file naming lines go (naming_detail log), so the main log stays a summary.</summary>
        public Logger NamingLog { get; set; }

        public Planner(Config cfg, BulkSettings bulk, Logger log, Db db, Scope scope)
        {
            _cfg = cfg;
            _bulk = bulk;
            _log = log;
            _db = db;
            _scope = scope;
        }

        public PlanResult Build()
        {
            PlanResult result = new PlanResult();
            List<PlanRow> rows = ReadIntake();
            _log.Log("PLAN : " + rows.Count + " FILE_BATCH_DETAIL rows read.");

            List<PlanRow> candidates = new List<PlanRow>();
            foreach (PlanRow r in rows)
            {
                string why = StatusDecision(r);
                if (why == null)
                {
                    candidates.Add(r);
                }
                else
                {
                    r.Decision = why;
                }
            }

            _log.Log("PLAN : " + candidates.Count + " file(s) not yet loaded; building their stage targets with ShareNormalizer's code.");
            Targets(candidates);

            // Rows already in the pipeline carry their stage path: their client and feed come from it.
            foreach (PlanRow r in rows.Where(x => x.Decision.Length > 0 && x.KnownStagePath.Length > 0))
            {
                FromStagePath(r);
            }

            // Scope: out-of-scope rows are counted, never planned. A scope row names the onboarded client exactly (the
            // pipeline's CLIENT_ID, e.g. MCD1_CENTRAL_MAINE_HEALTHCARE_CMNB): only that client's files are planned.
            foreach (PlanRow r in rows)
            {
                if (r.ClientId.Length > 0 && !_scope.Covers(r.ClientId, r.Feed))
                {
                    r.Decision = Decision.OutOfScope;
                }
                else if (r.ClientId.Length == 0 && !_scope.All)
                {
                    // no client could be worked out (an unresolved target): a scoped run cannot attribute it
                    r.Decision = Decision.OutOfScope;
                }
            }

            RenameNames(candidates.Where(x => x.Decision.Length == 0 && x.RenameRequired).ToList());

            Readiness readiness = Readiness.Read(_db);
            result.Readiness = readiness;
            HashSet<string> registered = RegisteredPaths();
            Dictionary<string, DateTime> newestLoaded = NewestLoadedDates();

            foreach (PlanRow r in candidates.Where(x => x.Decision.Length == 0))
            {
                if (_bulk.CheckFiles && !File.Exists(LongPath.ToLongPathSafe(r.CurrentPath)))
                {
                    r.Decision = Decision.Missing;
                    r.Reason = "The file is not at its CURRENT_PATH on this server.";
                    continue;
                }

                if (registered.Contains(r.StageRelativePath.ToUpperInvariant()))
                {
                    r.Decision = Decision.Registered;
                    r.Reason = "A run already exists for " + r.StageRelativePath + ".";
                    continue;
                }

                string notReady = readiness.WhyNotReady(r.ClientId);
                if (notReady != null)
                {
                    r.Decision = Decision.NotReady;
                    r.Reason = notReady;
                    continue;
                }

                DateTime newest;
                if (r.BusinessDate.HasValue && newestLoaded.TryGetValue(r.FeedKey.ToUpperInvariant(), out newest) && r.BusinessDate.Value < newest)
                {
                    r.OlderThanLoaded = true;
                }

                r.Decision = Decision.Load;
            }

            FailedBefore(candidates.Where(x => x.Decision == Decision.Load && x.IngestionStatus == "FAILED").ToList());
            Duplicates(rows);
            Collisions(rows);
            OrderAndLanes(rows, result);
            result.Rows = rows;
            result.UnmatchedScope = _scope.Unmatched(rows.Where(r => r.ClientId.Length > 0).Select(r => new KeyValuePair<string, string>(r.ClientId, r.Feed))).ToList();
            result.KeepEveryRowFlag = KeepFlag();
            return result;
        }

        private List<PlanRow> ReadIntake()
        {
            string sql =
                "SELECT d.DETAIL_ID, d.FOLDER_ID, f.HEADER_ID, h.CLIENT_ID AS INTAKE_CLIENT, d.CURRENT_FILE_NAME, d.CURRENT_PATH, d.ORIGINAL_PATH, f.YEAR_MONTH, f.FEED_NAME, " +
                "d.FILE_STATUS, d.APPROVAL_STATUS, d.RENAME_REQUIRED_FLAG, d.RENAME_STATUS, d.INGESTION_STATUS, UPPER(d.FILE_HASH) AS FILE_HASH, " +
                "d.FILE_SIZE_KB, d.STAGE_PATH " +
                "FROM " + _db.Dex(_cfg.DetailTable) + " d " +
                "JOIN " + _db.Dex(_cfg.FolderTable) + " f ON f.FOLDER_ID = d.FOLDER_ID " +
                "JOIN " + _db.Dex(_cfg.HeaderTable) + " h ON h.HEADER_ID = f.HEADER_ID " +
                "ORDER BY d.DETAIL_ID";
            return _db.Query(sql, 1800).Select(x => new PlanRow
            {
                DetailId = x.L("DETAIL_ID"),
                FolderId = x.L("FOLDER_ID"),
                HeaderId = x.L("HEADER_ID"),
                RenameStatus = x.S("RENAME_STATUS").ToUpperInvariant(),
                IngestionStatus = x.S("INGESTION_STATUS").ToUpperInvariant(),
                IntakeClient = x.S("INTAKE_CLIENT"),
                CurrentFileName = x.S("CURRENT_FILE_NAME"),
                CurrentPath = x.S("CURRENT_PATH"),
                OriginalPath = x.S("ORIGINAL_PATH"),
                YearMonth = x.S("YEAR_MONTH"),
                FolderFeed = x.S("FEED_NAME"),
                FileStatus = x.S("FILE_STATUS").ToUpperInvariant(),
                ApprovalStatus = x.S("APPROVAL_STATUS").ToUpperInvariant(),
                RenameRequired = x.S("APPROVAL_STATUS").Equals("RENAME_REQUIRED", StringComparison.OrdinalIgnoreCase),
                FileHash = x.S("FILE_HASH"),
                SizeKb = x.D("FILE_SIZE_KB"),
                KnownStagePath = x.S("STAGE_PATH")
            }).ToList();
        }

        /// <summary>Why a row is not a candidate, from its File Intake status; null = not loaded yet.</summary>
        private string StatusDecision(PlanRow r)
        {
            if (r.FileHash == EmptySha256 || r.FileStatus == "EMPTY_FILE")
            {
                r.Reason = "Empty (0-byte) file.";
                return Decision.Empty;
            }

            switch (r.FileStatus)
            {
                case "INPIPELINE":
                case "STAGED":
                case "ARCHIVED":
                case "COMPLETED":
                    r.Reason = "File Intake shows it " + r.FileStatus + ".";
                    return Decision.InPipeline;
                case "PURGED":
                    r.Reason = "Purged: the file is no longer on the server.";
                    return Decision.NoFile;
                case "REJECTED":
                case "REJECTED_ARCHIVED":
                case "REJECTED_PURGED":
                    r.Reason = "Rejected in File Intake.";
                    return Decision.Rejected;
                case "APPROVED":
                case "READY_FOR_UPLOAD":
                case "RENAMED":
                    r.Reason = "Already approved: ShareNormalizer's stage upload takes it.";
                    return Decision.NormalizerQueue;
                case "AUTO_REJECTED":
                    if (!r.RenameRequired)
                    {
                        r.Reason = "Auto-rejected for another reason than its name.";
                        return Decision.Rejected;
                    }

                    if (!_bulk.IncludeRenameRequired)
                    {
                        r.Reason = "Rename required (bulkIncludeRenameRequired=false).";
                        return Decision.NoDate;
                    }

                    return null;
                case "NEW":
                case "PENDING_APPROVAL":
                case "REUPLOAD":
                case "FAILED":
                    return null;
                default:
                    r.Reason = "Unknown File Intake status " + r.FileStatus + ".";
                    return Decision.Rejected;
            }
        }

        private void Targets(List<PlanRow> candidates)
        {
            List<StageUploadJob> jobs = new List<StageUploadJob>();
            foreach (PlanRow r in candidates)
            {
                StageUploadJob job = new StageUploadJob { DetailId = r.DetailId, CurrentFileName = r.CurrentFileName, CurrentPath = r.CurrentPath };
                if (r.RenameRequired)
                {
                    DateTime first;
                    if (!FirstOfYearMonth(r.YearMonth, out first))
                    {
                        r.Decision = Decision.NoDate;
                        r.Reason = "Rename required and its folder year_month '" + r.YearMonth + "' is not yyyy_MM.";
                        continue;
                    }

                    // 2026-12-26: a year_month folder in the future (2027_03 on 2026-12-24, ATHENA) is not a business date: the file
                    // would be renamed 03012027_... and load with a date that has not happened. It goes to a person instead.
                    if (first > DateTime.Today)
                    {
                        r.Decision = Decision.NoDate;
                        r.Reason = "Rename required and its folder year_month '" + r.YearMonth + "' is in the future, so it gives no business date; " +
                                   "rename the file with its real date in File Intake.";
                        continue;
                    }

                    job.BusinessDateOverride = first;
                    r.DateFromFolder = true;
                }

                jobs.Add(job);
            }

            Dictionary<long, StageUploadService.PlannedTarget> targets;
            using (StageUploadService svc = new StageUploadService(_cfg, NamingLog ?? _log, new WorkflowRuntimeStatistics()))
            {
                targets = svc.PlanTargets(jobs);
            }

            Dictionary<long, PlanRow> byId = candidates.ToDictionary(r => r.DetailId);
            foreach (KeyValuePair<long, StageUploadService.PlannedTarget> kv in targets)
            {
                PlanRow r = byId[kv.Key];
                StageUploadService.PlannedTarget t = kv.Value;
                if (t.Error != null)
                {
                    r.Decision = Decision.Unresolved;
                    r.Reason = (t.Postpone ? "Lookup failed (retry the plan): " : "") + t.Error;
                    continue;
                }

                r.StageFolder = t.Folder;
                r.StageFileName = t.FileName;
                r.Origin = t.Origin;
                r.Routed = t.Routed;
                r.Copies = string.Join("; ", t.CopyFolders);
                SplitFolder(r);
                if (t.Origin == "LEGACY")
                {
                    r.Decision = Decision.NotOnboarded;
                    r.Reason = "No onboarded client/feed matches this folder (CFG_ENABLE); the stage upload would use the old folder layout.";
                    continue;
                }

                Match m = TrailingDate.Match(t.FileName);
                DateTime d;
                if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) && d.Year < 1900)
                {
                    // no date in the name and none on disk: Windows reports 1601-01-01 as the modified date of a file it
                    // cannot see, and the stage name would carry it (_16010101) into the pipeline's BUSINESS_FILE_DATE
                    r.Decision = Decision.NoDate;
                    r.Reason = "No business date: the name has none and the file's modified date could not be read (stage name would end _" +
                               m.Groups[1].Value + ").";
                }
                else if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) &&
                         d > DateTime.Today.AddDays(1))
                {
                    // 2026-12-26: a business date after today (ATHENA 03012027_298828_..., renamed from a 2027_03 folder) is not a
                    // real one: loaded, it would sort after every real file and win the latest-date rules. A person renames it.
                    r.Decision = Decision.NoDate;
                    r.Reason = "Its business date " + d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " is in the future; rename the file with its real date in File Intake.";
                }
                else if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                {
                    r.BusinessDate = d;
                }
                else
                {
                    r.Decision = Decision.NoDate;
                    r.Reason = "The stage name carries no yyyyMMdd date.";
                }
            }
        }

        /// <summary>
        /// Rename-required files (File Intake found no date in the name): the loader renames each one the way an SME does in
        /// the app's rename step, putting its folder's 1st of the month in the name as MMddyyyy - '05012026_name.txt' for
        /// 2026_05 - and loads it under that name. A name is taken only when all of these hold: ShareNormalizer's own date
        /// reading gets exactly that date from it, the stage folder is the one the original name resolved to (a file name
        /// route is not thrown off), no file of that name is already in its normalized folder, and the pipeline's
        /// UDF_BUSINESS_FILE_DATE reads the same date from the stage path. The date first; then the date before the
        /// extension; neither = the file is left for a person.
        /// </summary>
        private void RenameNames(List<PlanRow> rows)
        {
            if (rows.Count == 0)
            {
                return;
            }

            Dictionary<long, DateTime> firsts = new Dictionary<long, DateTime>();
            foreach (PlanRow r in rows)
            {
                DateTime first;
                if (!FirstOfYearMonth(r.YearMonth, out first))
                {
                    r.Decision = Decision.NoDate;
                    r.Reason = "Rename required and its folder year_month '" + r.YearMonth + "' is not yyyy_MM.";
                }
                else if (first > DateTime.Today)
                {
                    r.Decision = Decision.NoDate;
                    r.Reason = "Rename required and its folder year_month '" + r.YearMonth + "' is in the future, so it gives no business date; " +
                               "rename the file with its real date in File Intake.";
                }
                else if (r.OriginalPath.Length == 0 || string.IsNullOrEmpty(Path.GetDirectoryName(r.OriginalPath)))
                {
                    r.Decision = Decision.NoDate;
                    r.Reason = "Rename required and File Intake has no ORIGINAL_PATH (its normalized folder) for it.";
                }
                else
                {
                    firsts[r.DetailId] = first;
                }
            }

            for (int placement = 0; placement < 2; placement++)
            {
                List<PlanRow> pending = rows.Where(r => r.Decision.Length == 0 && r.RenameName.Length == 0).ToList();
                if (pending.Count == 0)
                {
                    break;
                }

                Dictionary<long, string> names = pending.ToDictionary(r => r.DetailId, r => RenamedName(r.CurrentFileName, firsts[r.DetailId], placement));
                List<StageUploadJob> jobs = pending.Select(r => new StageUploadJob
                {
                    DetailId = r.DetailId, FolderId = r.FolderId, CurrentFileName = names[r.DetailId], CurrentPath = r.CurrentPath
                }).ToList();

                Dictionary<long, StageUploadService.PlannedTarget> targets;
                using (StageUploadService svc = new StageUploadService(_cfg, NamingLog ?? _log, new WorkflowRuntimeStatistics()))
                {
                    targets = svc.PlanTargets(jobs);
                }

                List<KeyValuePair<PlanRow, StageUploadService.PlannedTarget>> fit = new List<KeyValuePair<PlanRow, StageUploadService.PlannedTarget>>();
                foreach (PlanRow r in pending)
                {
                    StageUploadService.PlannedTarget t;
                    if (!targets.TryGetValue(r.DetailId, out t) || t.Error != null || t.Origin == "LEGACY" || t.CopyFolders.Count > 0 ||
                        !string.Equals(t.Folder, r.StageFolder, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Match m = TrailingDate.Match(t.FileName);
                    DateTime d;
                    if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) ||
                        d != firsts[r.DetailId])
                    {
                        continue;
                    }

                    if (_bulk.CheckFiles && File.Exists(LongPath.ToLongPathSafe(Path.Combine(Path.GetDirectoryName(r.OriginalPath), names[r.DetailId]))))
                    {
                        continue;
                    }

                    fit.Add(new KeyValuePair<PlanRow, StageUploadService.PlannedTarget>(r, t));
                }

                Dictionary<string, string> udf = PipelineDates(fit.Select(x => x.Value.Folder + "/" + x.Value.FileName).Distinct().ToList());
                foreach (KeyValuePair<PlanRow, StageUploadService.PlannedTarget> x in fit)
                {
                    PlanRow r = x.Key;
                    string d;
                    if (!udf.TryGetValue(x.Value.Folder + "/" + x.Value.FileName, out d) ||
                        d != firsts[r.DetailId].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    {
                        continue;
                    }

                    r.RenameName = names[r.DetailId];
                    r.RenameTo = Path.Combine(Path.GetDirectoryName(r.OriginalPath), r.RenameName);
                    r.StageFileName = x.Value.FileName;
                    r.BusinessDate = firsts[r.DetailId];
                    r.DateFromFolder = true;
                }
            }

            int renamed = 0;
            foreach (PlanRow r in rows.Where(x => x.Decision.Length == 0))
            {
                if (r.RenameName.Length > 0)
                {
                    renamed++;
                    continue;
                }

                r.Decision = Decision.NoDate;
                r.Reason = "Rename required: neither '" + RenamedName(r.CurrentFileName, firsts[r.DetailId], 0) + "' nor '" +
                           RenamedName(r.CurrentFileName, firsts[r.DetailId], 1) + "' gives the 1st of " + r.YearMonth +
                           " to both ShareNormalizer and UDF_BUSINESS_FILE_DATE in the same stage folder (or the name is taken in its folder): rename it in the app.";
            }

            _log.Log("PLAN : " + renamed + " rename-required file(s) get their folder's 1st of the month in the name (MMddyyyy); " +
                     rows.Count(x => x.Decision == Decision.NoDate) + " left for a person.");
        }

        /// <summary>The name with the date (MMddyyyy) in front (placement 0) or before the extension (placement 1).</summary>
        internal static string RenamedName(string name, DateTime date, int placement)
        {
            string stamp = date.ToString("MMddyyyy", CultureInfo.InvariantCulture);
            if (placement == 0)
            {
                return stamp + "_" + name;
            }

            string ext = Path.GetExtension(name) ?? "";
            return name.Substring(0, name.Length - ext.Length) + "_" + stamp + ext;
        }

        /// <summary>UDF_BUSINESS_FILE_DATE of each stage path (read only), as yyyy-MM-dd; a path it finds no date in is absent.</summary>
        private Dictionary<string, string> PipelineDates(List<string> paths)
        {
            Dictionary<string, string> dates = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string[] chunk in paths.Select((p, k) => new { p, k }).GroupBy(x => x.k / 200).Select(g => g.Select(x => x.p).ToArray()))
            {
                string sql = "SELECT COLUMN1 AS P, TO_VARCHAR(" + _db.Dex("UDF_BUSINESS_FILE_DATE") + "(COLUMN1), 'YYYY-MM-DD') AS D FROM VALUES " +
                             string.Join(", ", chunk.Select(_ => "(?)"));
                foreach (Dictionary<string, object> row in _db.Select(sql, chunk.Cast<object>().ToArray()))
                {
                    if (row.S("D").Length > 0)
                    {
                        dates[row.S("P")] = row.S("D");
                    }
                }
            }

            return dates;
        }

        private static bool FirstOfYearMonth(string yearMonth, out DateTime first)
        {
            first = DateTime.MinValue;
            Match m = Regex.Match(yearMonth ?? "", @"^(\d{4})_(\d{2})$");
            if (!m.Success)
            {
                return false;
            }

            int y = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int mo = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (y < 1990 || y > 2100 || mo < 1 || mo > 12)
            {
                return false;
            }

            first = new DateTime(y, mo, 1);
            return true;
        }

        /// <summary>SYSTEM/CLIENT_ID/FEED/yyyy_MM -> client and feed.</summary>
        private static void SplitFolder(PlanRow r)
        {
            string[] p = r.StageFolder.Split('/');
            if (p.Length >= 3)
            {
                r.ClientId = p[1];
                r.Feed = p[2];
            }
        }

        private static void FromStagePath(PlanRow r)
        {
            // @LANDING_STAGE/SYSTEM/CLIENT_ID/FEED/yyyy_MM/name
            string[] p = r.KnownStagePath.TrimStart('@').Split('/');
            if (p.Length >= 4)
            {
                r.ClientId = p[2];
                r.Feed = p[3];
            }
        }

        /// <summary>
        /// 2026-12-28 (scheduled runs twice a day): a file whose earlier load FAILED is approved again only when it can now go
        /// differently - its client's setup (mapping, enable, a resolved review ticket) changed since the failure, or
        /// bulkFailedRetryHours have passed. A failure in the file's own content (its shape, rows it drops, an Excel that does
        /// not convert) waits for a person. Otherwise every run would send the same file into the same failure again.
        /// </summary>
        private void FailedBefore(List<PlanRow> failed)
        {
            if (failed.Count == 0 || _bulk.FailedRetryHours <= 0)
            {
                return;
            }

            Dictionary<long, Dictionary<string, object>> last = new Dictionary<long, Dictionary<string, object>>();
            foreach (Dictionary<string, object> x in _db.Query(
                         "SELECT d.DETAIL_ID, TO_VARCHAR(COALESCE(a.EXECUTED_TIME, d.INGESTION_END_TIME, d.UPDATED_DATE)::TIMESTAMP_NTZ, 'YYYY-MM-DD HH24:MI:SS') AS T, " +
                         "COALESCE(a.ACTIVITY_MESSAGE, d.ERROR_MESSAGE, '') AS M, TO_VARCHAR(CURRENT_TIMESTAMP()::TIMESTAMP_NTZ, 'YYYY-MM-DD HH24:MI:SS') AS NOW_ " +
                         "FROM " + _db.Dex(_cfg.DetailTable) + " d LEFT JOIN (SELECT DETAIL_ID, EXECUTED_TIME, ACTIVITY_MESSAGE FROM " + _db.Dex("FILE_ACTIVITY_LOG") +
                         " WHERE ACTIVITY_STATUS = 'FAILED' AND ACTIVITY_TYPE IN ('INGESTION', 'UPLOAD') QUALIFY ROW_NUMBER() OVER (PARTITION BY DETAIL_ID ORDER BY EXECUTED_TIME DESC) = 1) a " +
                         "ON a.DETAIL_ID = d.DETAIL_ID WHERE d.INGESTION_STATUS = 'FAILED'", 1800))
            {
                last[x.L("DETAIL_ID")] = x;
            }

            Dictionary<string, string> setup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Dictionary<string, object> x in _db.Query(
                         "SELECT UPPER(C) AS C, TO_VARCHAR(MAX(T)::TIMESTAMP_NTZ, 'YYYY-MM-DD HH24:MI:SS') AS T FROM (" +
                         "SELECT CLIENT_ID AS C, COALESCE(UPDATED_AT, CREATED_AT)::TIMESTAMP_NTZ AS T FROM " + _db.Dex("CFG_MAPPING_MASTER") +
                         " UNION ALL SELECT CLIENT_ID, COALESCE(UPDATED_AT, CREATED_AT)::TIMESTAMP_NTZ FROM " + _db.Dex("CFG_ENABLE") +
                         " UNION ALL SELECT CLIENT_ID, RESOLVED_AT::TIMESTAMP_NTZ FROM " + _db.Dex("HITL_TICKET") + " WHERE RESOLVED_AT IS NOT NULL" +
                         ") WHERE C IS NOT NULL AND T IS NOT NULL GROUP BY 1", 1800))
            {
                setup[x.S("C")] = x.S("T");
            }

            int held = 0;
            int retried = 0;
            foreach (PlanRow r in failed)
            {
                Dictionary<string, object> f;
                DateTime failedAt;
                DateTime now;
                if (!last.TryGetValue(r.DetailId, out f) || !DateTime.TryParse(f.S("T"), CultureInfo.InvariantCulture, DateTimeStyles.None, out failedAt) ||
                    !DateTime.TryParse(f.S("NOW_"), CultureInfo.InvariantCulture, DateTimeStyles.None, out now))
                {
                    continue; // nothing known about the failure: tried as before
                }

                string msg = f.S("M");
                if (Program.OwnContent(msg))
                {
                    r.Decision = Decision.FailedRecently;
                    r.Reason = "Its last load failed on the file's own content (" + Short(msg, 200) + "): a person fixes or replaces the file, then approves it.";
                    held++;
                    continue;
                }

                string s;
                DateTime changed;
                if (setup.TryGetValue(r.ClientId, out s) && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out changed) && changed > failedAt)
                {
                    retried++;
                    continue; // the client's setup changed after the failure: worth another try
                }

                double hours = (now - failedAt).TotalHours;
                if (hours >= _bulk.FailedRetryHours)
                {
                    retried++;
                    continue;
                }

                r.Decision = Decision.FailedRecently;
                r.Reason = "Its last load failed " + Math.Round(hours) + " h ago (" + Short(msg, 200) + ") and nothing in its client's setup changed since; tried again " +
                           "once the setup changes or after " + _bulk.FailedRetryHours + " h (bulkFailedRetryHours).";
                held++;
            }

            _log.Log("PLAN : " + failed.Count + " file(s) failed before: " + retried + " tried again (setup changed since, or bulkFailedRetryHours passed), " +
                     held + " left until something changes (SKIP_FAILED_RECENTLY).");
        }

        private static string Short(string s, int n)
        {
            s = (s ?? "").Replace("\r", " ").Replace("\n", " ");
            return s.Length <= n ? s : s.Substring(0, n) + "...";
        }

        private HashSet<string> RegisteredPaths()
        {
            return new HashSet<string>(
                _db.Query("SELECT DISTINCT UPPER(SOURCE_FILE_NAME) AS P FROM " + _db.Dex("CTL_LANDING_LOAD") + " WHERE SOURCE_FILE_NAME IS NOT NULL")
                    .Select(x => x.S("P")),
                StringComparer.Ordinal);
        }

        private Dictionary<string, DateTime> NewestLoadedDates()
        {
            Dictionary<string, DateTime> d = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (Dictionary<string, object> x in _db.Query(
                         "SELECT UPPER(CLIENT_ID) AS C, UPPER(FILE_TYPE) AS F, MAX(BUSINESS_FILE_DATE) AS D FROM " + _db.Dex("CTL_LANDING_LOAD") +
                         " WHERE STATUS IN ('COMPLETE', 'OK') AND BUSINESS_FILE_DATE IS NOT NULL GROUP BY 1, 2"))
            {
                DateTime? dt = x.Date("D");
                if (dt.HasValue)
                {
                    d[x.S("C") + "|" + x.S("F")] = dt.Value;
                }
            }

            return d;
        }

        private string KeepFlag()
        {
            List<Dictionary<string, object>> r = _db.Query(
                "SELECT CONFIG_VALUE FROM " + _db.Dex("CFG_SYSTEM_CONFIG") + " WHERE CONFIG_KEY = 'merge_keep_every_row'");
            return r.Count == 0 ? "(not set)" : r[0].S("CONFIG_VALUE");
        }

        /// <summary>
        /// Same content twice for one client and feed (D4): the copy earliest by business date (then DETAIL_ID) is loaded,
        /// the others are skipped; a copy of a file this client-feed already loaded is skipped too. The same content under
        /// two different clients is two loads (a routed copy, or two clients sharing a file).
        /// </summary>
        private static void Duplicates(List<PlanRow> rows)
        {
            Dictionary<string, PlanRow> loaded = new Dictionary<string, PlanRow>(StringComparer.Ordinal);
            foreach (PlanRow r in rows.Where(x => x.Decision == Decision.InPipeline && x.FileHash.Length > 0 && x.ClientId.Length > 0))
            {
                string k = r.FeedKey.ToUpperInvariant() + "|" + r.FileHash;
                if (!loaded.ContainsKey(k))
                {
                    loaded[k] = r;
                }
            }

            Dictionary<string, PlanRow> first = new Dictionary<string, PlanRow>(StringComparer.Ordinal);
            foreach (PlanRow r in rows.Where(x => x.Decision == Decision.Load)
                         .OrderBy(x => x.BusinessDate ?? DateTime.MaxValue).ThenBy(x => x.DetailId))
            {
                string k = r.FeedKey.ToUpperInvariant() + "|" + r.FileHash;
                PlanRow had;
                if (r.FileHash.Length > 0 && loaded.TryGetValue(k, out had))
                {
                    r.Decision = Decision.Duplicate;
                    r.DuplicateOf = had.DetailId;
                    r.Reason = "Same content as DETAIL_ID " + had.DetailId + ", already loaded for this client and feed.";
                }
                else if (r.FileHash.Length > 0 && first.TryGetValue(k, out had))
                {
                    r.Decision = Decision.Duplicate;
                    r.DuplicateOf = had.DetailId;
                    r.Reason = "Same content as DETAIL_ID " + had.DetailId + " (" + had.CurrentFileName + "), which is loaded instead.";
                }
                else
                {
                    first[k] = r;
                }
            }
        }

        /// <summary>Two files that would get the same stage path (the upload would overwrite one with the other): only the first is loaded.</summary>
        private static void Collisions(List<PlanRow> rows)
        {
            Dictionary<string, PlanRow> seen = new Dictionary<string, PlanRow>(StringComparer.OrdinalIgnoreCase);
            foreach (PlanRow r in rows.Where(x => x.Decision == Decision.Load).OrderBy(x => x.BusinessDate).ThenBy(x => x.DetailId))
            {
                PlanRow had;
                if (seen.TryGetValue(r.StageRelativePath, out had))
                {
                    r.Decision = Decision.Collision;
                    r.Reason = "Its stage name " + r.StageFileName + " is the same as DETAIL_ID " + had.DetailId + "'s; renaming one of them is a decision for a person.";
                }
                else
                {
                    seen[r.StageRelativePath] = r;
                }
            }
        }

        /// <summary>
        /// Files of one client-feed in business-date order (then DETAIL_ID), numbered 1..n; whole client-feeds spread over the
        /// lanes, biggest first onto the least loaded lane. bulkMaxFiles keeps whole client-feeds (never half a feed).
        /// </summary>
        private void OrderAndLanes(List<PlanRow> rows, PlanResult result)
        {
            List<IGrouping<string, PlanRow>> feeds = rows.Where(x => x.Decision == Decision.Load)
                .GroupBy(x => x.FeedKey, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Sum(x => x.SizeKb)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            double[] laneKb = new double[_bulk.Lanes];
            int[] laneFiles = new int[_bulk.Lanes];
            int planned = 0;
            foreach (IGrouping<string, PlanRow> g in feeds)
            {
                List<PlanRow> ordered = g.OrderBy(x => x.BusinessDate).ThenBy(x => x.DetailId).ToList();
                if (_bulk.MaxFiles > 0 && planned + ordered.Count > _bulk.MaxFiles)
                {
                    foreach (PlanRow r in ordered)
                    {
                        r.Decision = Decision.Cap;
                        r.Reason = "Beyond bulkMaxFiles=" + _bulk.MaxFiles + " (whole client-feeds only).";
                    }

                    continue;
                }

                int lane = 0;
                for (int i = 1; i < laneKb.Length; i++)
                {
                    if (laneKb[i] < laneKb[lane])
                    {
                        lane = i;
                    }
                }

                int seq = 0;
                foreach (PlanRow r in ordered)
                {
                    r.Lane = lane;
                    r.Seq = ++seq;
                    laneKb[lane] += r.SizeKb;
                    laneFiles[lane]++;
                }

                planned += ordered.Count;
            }

            result.LaneKb = laneKb;
            result.LaneFiles = laneFiles;
        }
    }

    internal sealed class PlanResult
    {
        public List<PlanRow> Rows = new List<PlanRow>();
        public Readiness Readiness;
        public List<string> UnmatchedScope = new List<string>();
        public string KeepEveryRowFlag = "";
        public double[] LaneKb = new double[0];
        public int[] LaneFiles = new int[0];
    }
}
