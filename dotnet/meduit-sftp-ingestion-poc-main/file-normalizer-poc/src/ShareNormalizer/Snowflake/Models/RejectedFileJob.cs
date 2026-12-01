namespace Meduit.ShareNormalizer.Snowflake.Models
{
    /// <summary>
    /// One FILE_BATCH_DETAIL row an SME REJECTED in the approval app - the rejection only updated
    /// the table, so the physical file is still sitting wherever it was. Added 2026-08-28 for
    /// RejectedFileArchiveService, which moves that file into Config.ArchiveRejectRoot.
    ///
    /// Both path columns are carried because a rejected file can legitimately be in either place:
    /// a file that failed validation was already moved to QuarantineRoot (QUARANTINE_PATH set),
    /// while a file that validated cleanly and was rejected on review is still in the normalized
    /// tree (CURRENT_PATH). The service prefers QUARANTINE_PATH when present and falls back to
    /// CURRENT_PATH.
    /// </summary>
    internal sealed class RejectedFileJob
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

        public string CurrentPath
        {
            get;
            set;
        }

        public string QuarantinePath
        {
            get;
            set;
        }
    }
}
