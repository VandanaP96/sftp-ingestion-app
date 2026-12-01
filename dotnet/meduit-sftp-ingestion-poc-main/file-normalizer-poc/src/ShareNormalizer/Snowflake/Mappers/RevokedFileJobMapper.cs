using System.Collections.Generic;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Mappers
{
    /// <summary>
    /// Maps SnowflakeSqlBuilder.GetRevokedFileJobs rows onto <see cref="RevokedFileJob"/>.
    /// Column order must match that query's SELECT list:
    /// DETAIL_ID, CURRENT_FILE_NAME, CURRENT_PATH, ARCHIVE_PATH, QUARANTINE_PATH, FILE_HASH.
    /// </summary>
    internal static class RevokedFileJobMapper
    {
        public static List<RevokedFileJob> Map(
            List<string[]> rows)
        {
            List<RevokedFileJob> jobs =
                new List<RevokedFileJob>();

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

                if (row.Length < 5)
                {
                    continue;
                }

                RevokedFileJob job =
                    new RevokedFileJob();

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

                job.ArchivePath =
                    row[3];

                job.QuarantinePath =
                    row[4];

                job.FileHash =
                    row.Length > 5 ? row[5] : "";

                jobs.Add(job);
            }

            return jobs;
        }
    }
}
