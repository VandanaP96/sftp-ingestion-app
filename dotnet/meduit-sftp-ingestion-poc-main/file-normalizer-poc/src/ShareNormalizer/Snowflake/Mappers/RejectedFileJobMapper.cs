using System.Collections.Generic;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Mappers
{
    /// <summary>
    /// Maps SnowflakeSqlBuilder.GetRejectedFileJobs rows onto <see cref="RejectedFileJob"/>.
    /// Column order must match that query's SELECT list:
    /// DETAIL_ID, CURRENT_FILE_NAME, CURRENT_PATH, QUARANTINE_PATH.
    /// </summary>
    internal static class RejectedFileJobMapper
    {
        public static List<RejectedFileJob> Map(
            List<string[]> rows)
        {
            List<RejectedFileJob> jobs =
                new List<RejectedFileJob>();

            if (rows == null)
                return jobs;

            for (int i = 0; i < rows.Count; i++)
            {
                string[] row =
                    rows[i];

                if (row == null)
                {
                    continue;
                }

                if (row.Length < 4)
                {
                    continue;
                }

                RejectedFileJob job =
                    new RejectedFileJob();

                long value;

                long.TryParse(
                    row[0],
                    out value);

                job.DetailId =
                    value;

                job.CurrentFileName =
                    row[1];

                job.CurrentPath =
                    row[2];

                job.QuarantinePath =
                    row[3];

                jobs.Add(job);
            }

            return jobs;
        }
    }
}
