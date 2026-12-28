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
    /// plan.csv (one line per file in scope, the stage phase reads it back) and plan_report.xlsx (Summary, Clients, Lanes,
    /// Not ready, Files) in the run folder. File names and counts only.
    /// </summary>
    internal static class PlanWriter
    {
        public static readonly string[] Columns =
        {
            "DETAIL_ID", "DECISION", "REASON", "CLIENT_ID", "FEED", "LANE", "SEQ", "BUSINESS_DATE", "DATE_FROM_FOLDER", "OLDER_THAN_LOADED",
            "STAGE_FOLDER", "STAGE_FILE_NAME", "ORIGIN", "ROUTED", "COPIES", "DUPLICATE_OF", "FILE_STATUS", "APPROVAL_STATUS",
            "YEAR_MONTH", "SIZE_KB", "FILE_HASH", "CURRENT_FILE_NAME", "CURRENT_PATH", "INTAKE_CLIENT", "RENAME_TO"
        };

        public static void Write(string folder, PlanResult plan, BulkSettings bulk, Config cfg, Scope scope, string database)
        {
            List<PlanRow> shown = plan.Rows.Where(r => r.Decision != Decision.OutOfScope)
                .OrderBy(r => r.Decision == Decision.Load ? 0 : 1).ThenBy(r => r.Lane).ThenBy(r => r.ClientId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Feed, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Seq).ThenBy(r => r.DetailId).ToList();
            WriteCsv(Path.Combine(folder, "plan.csv"), shown);

            XlsxWriter x = new XlsxWriter();
            XlsxWriter.Sheet sum = x.AddSheet("Summary");
            sum.Headers.AddRange(new[] { "Item", "Value" });
            sum.AddRow("Database", database);
            sum.AddRow("Scope", scope.Describe());
            sum.AddRow("Conf", bulk.ConfPath);
            sum.AddRow("Lanes", bulk.Lanes);
            sum.AddRow("Rename-required files loaded", bulk.IncludeRenameRequired ? "yes: renamed with their year_month folder's 1st of the month (MMddyyyy_name), moved out of Quarantine, then loaded" : "no");
            sum.AddRow("Max files", bulk.MaxFiles == 0 ? "no cap" : bulk.MaxFiles.ToString(CultureInfo.InvariantCulture));
            sum.AddRow("merge_keep_every_row flag", plan.KeepEveryRowFlag);
            sum.AddRow("Files read from FILE_BATCH_DETAIL", plan.Rows.Count);
            sum.AddRow("Files in scope", shown.Count);
            foreach (IGrouping<string, PlanRow> g in shown.GroupBy(r => r.Decision).OrderBy(g => g.Key == Decision.Load ? "" : g.Key))
            {
                sum.AddRow(g.Key, g.Count() + " file(s), " + Gb(g.Sum(r => r.SizeKb)) + " GB");
            }

            int clientFeeds = shown.Where(r => r.Decision == Decision.Load).Select(r => r.FeedKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            sum.AddRow("Client-feeds to load", clientFeeds);
            sum.AddRow("Files older than the newest already-loaded file of their feed (D6)", shown.Count(r => r.Decision == Decision.Load && r.OlderThanLoaded));
            if (plan.UnmatchedScope.Count > 0)
            {
                // an Excel cell holds at most 32,767 characters: a long list is cut (the log lists every one)
                string list = plan.UnmatchedScope.Count + ": " + string.Join(", ", plan.UnmatchedScope);
                sum.AddRow("Scope rows with no file", list.Length > 32000 ? list.Substring(0, 32000) + " ... (see the log)" : list);
            }

            XlsxWriter.Sheet clients = x.AddSheet("Clients");
            List<string> decisions = shown.Select(r => r.Decision).Distinct().OrderBy(d => d == Decision.Load ? "" : d).ToList();
            clients.Headers.Add("CLIENT_ID");
            clients.Headers.Add("GB to load");
            clients.Headers.AddRange(decisions);
            clients.Headers.Add("Not ready because");
            foreach (IGrouping<string, PlanRow> g in shown.Where(r => r.ClientId.Length > 0).GroupBy(r => r.ClientId, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key))
            {
                List<object> row = new List<object> { g.Key, Gb(g.Where(r => r.Decision == Decision.Load).Sum(r => r.SizeKb)) };
                row.AddRange(decisions.Select(d => (object)g.Count(r => r.Decision == d)));
                row.Add(plan.Readiness.WhyNotReady(g.Key) ?? "");
                clients.AddRow(row.ToArray());
            }

            XlsxWriter.Sheet lanes = x.AddSheet("Lanes");
            lanes.Headers.AddRange(new[] { "Lane", "Client-feeds", "Files", "GB" });
            for (int i = 0; i < plan.LaneFiles.Length; i++)
            {
                lanes.AddRow(i, shown.Where(r => r.Lane == i && r.Decision == Decision.Load).Select(r => r.FeedKey).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    plan.LaneFiles[i], Gb(plan.LaneKb[i]));
            }

            XlsxWriter.Sheet files = x.AddSheet("Files");
            files.Headers.AddRange(Columns);
            foreach (PlanRow r in shown)
            {
                files.AddRow(Values(r).Cast<object>().ToArray());
            }

            x.Save(Path.Combine(folder, "plan_report.xlsx"));
        }

        private static string Gb(double kb)
        {
            return (kb / 1048576.0).ToString("0.00", CultureInfo.InvariantCulture);
        }

        private static IEnumerable<string> Values(PlanRow r)
        {
            return new[]
            {
                r.DetailId.ToString(CultureInfo.InvariantCulture), r.Decision, r.Reason, r.ClientId, r.Feed,
                r.Lane >= 0 ? r.Lane.ToString(CultureInfo.InvariantCulture) : "", r.Seq > 0 ? r.Seq.ToString(CultureInfo.InvariantCulture) : "",
                r.BusinessDate.HasValue ? r.BusinessDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "",
                r.DateFromFolder ? "Y" : "", r.OlderThanLoaded ? "Y" : "", r.StageFolder, r.StageFileName, r.Origin, r.Routed ? "Y" : "", r.Copies,
                r.DuplicateOf > 0 ? r.DuplicateOf.ToString(CultureInfo.InvariantCulture) : "", r.FileStatus, r.ApprovalStatus, r.YearMonth,
                r.SizeKb.ToString("0.##", CultureInfo.InvariantCulture), r.FileHash, r.CurrentFileName, r.CurrentPath, r.IntakeClient, r.RenameTo
            };
        }

        private static void WriteCsv(string path, IEnumerable<PlanRow> rows)
        {
            using (StreamWriter w = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                w.WriteLine(string.Join(",", Columns));
                foreach (PlanRow r in rows)
                {
                    w.WriteLine(string.Join(",", Values(r).Select(Csv)));
                }
            }
        }

        private static string Csv(string v)
        {
            v = v ?? "";
            return v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }
    }
}
