namespace Meduit.ShareNormalizer.Snowflake.Models
{
    /// <summary>
    /// One FILE_BATCH_DETAIL row whose ARCHIVED_DATE is older than Config.ArchivePeriodDays -
    /// eligible for ArchiveCleanupService to delete the physical file (and cascade-delete any
    /// now-empty year-month/enable/client folder above it).
    /// </summary>
    internal sealed class ArchiveCleanupJob
    {
        public long DetailId
        {
            get;
            set;
        }

        public string CurrentFileName
        {
            get;
            set;
        }

        public string ArchivePath
        {
            get;
            set;
        }
    }
}
