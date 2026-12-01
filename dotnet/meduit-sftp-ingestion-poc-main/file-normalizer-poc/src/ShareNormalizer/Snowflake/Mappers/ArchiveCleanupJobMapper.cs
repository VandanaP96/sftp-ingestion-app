using System.Collections.Generic;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Mappers
{
    internal static class ArchiveCleanupJobMapper
    {
        public static List<ArchiveCleanupJob> Map(
            List<string[]> rows)
        {
            List<ArchiveCleanupJob> jobs =
                new List<ArchiveCleanupJob>();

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

                if (row.Length < 3)
                {
                    continue;
                }

                ArchiveCleanupJob job =
                    new ArchiveCleanupJob();

                long value;

                long.TryParse(
                    row[0],
                    out value);

                job.DetailId =
                    value;

                job.CurrentFileName =
                    row[1];

                job.ArchivePath =
                    row[2];

                jobs.Add(job);
            }

            return jobs;
        }
    }
}
