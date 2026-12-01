namespace Meduit.ShareNormalizer.Snowflake.Models
{
    /// <summary>
    /// One FILE_BATCH_DETAIL row an SME pressed REVOKE on in the approval app - added 2026-09-16
    /// (notes/Revoke.md). The button only updates the table (FILE_STATUS='REUPLOAD'), so the
    /// physical file is still sitting in the archive; RevokedFileRestoreService brings it back.
    ///
    /// All three path columns are carried because the file's whereabouts, and where it has to go
    /// back to, are recorded differently depending on which way it left the tree:
    ///
    ///   uploaded then archived   ArchiveCompleted sets ARCHIVE_PATH *and overwrites CURRENT_PATH
    ///                            with the same value*, so CURRENT_PATH alone cannot say where the
    ///                            file belongs - the destination has to be derived from the archive
    ///                            path's own relative shape.
    ///   rejected then archived   MarkRejectedArchived sets ARCHIVE_PATH and leaves CURRENT_PATH
    ///                            (and QUARANTINE_PATH, if it was auto-quarantined) untouched, so
    ///                            CURRENT_PATH still points at the normalized tree.
    /// </summary>
    internal sealed class RevokedFileJob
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

        public string ArchivePath
        {
            get;
            set;
        }

        public string QuarantinePath
        {
            get;
            set;
        }

        /// <summary>
        /// FILE_HASH (SHA-256) - added 2026-10-14 so a file found in place in the normalized tree is
        /// only adopted by the revoke when it is genuinely THIS row's file, not a newer file that
        /// happens to have the same name and folder.
        /// </summary>
        public string FileHash
        {
            get;
            set;
        }
    }
}
