namespace Meduit.ShareNormalizer.Snowflake.Models
{
    /// <summary>
    /// Represents one approved file waiting
    /// for upload to Snowflake stage.
    /// </summary>
    internal sealed class StageUploadJob
    {
        public long DetailId
        {
            get;
            set;
        }

        public long FolderId
        {
            get;
            set;
        }

        public string CurrentFileName
        {
            get;
            set;
        }

        public string CurrentPath
        {
            get;
            set;
        }

        public string StagePath
        {
            get;
            set;
        }

        public string ArchivePath
        {
            get;
            set;
        }

        /// <summary>
        /// The business date to stamp in the stage file name instead of the one read from the name. Set only by
        /// BulkLoader for a rename-required file (first day of its year_month folder, decision D5 2026-12-09); null
        /// everywhere else, where the name is built exactly as before.
        /// </summary>
        public System.DateTime? BusinessDateOverride
        {
            get;
            set;
        }
    }
}