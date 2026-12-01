namespace Meduit.ShareNormalizer.Snowflake.Constants
{
    /// <summary>
    /// Central location for all workflow statuses.
    /// Never hardcode status strings anywhere else.
    /// </summary>
    internal static class StatusConstants
    {
        internal static class FileStatus
        {
            public const string New = "NEW";

            public const string PendingApproval = "PENDING_APPROVAL";

            public const string AutoRejected = "AUTO_REJECTED";

            public const string Approved = "APPROVED";

            public const string Rejected = "REJECTED";

            public const string Renamed = "RENAMED";

            public const string Staged = "STAGED";

            /// <summary>
            /// Uploaded to the Landing stage and handed over to the downstream MDM load, which has
            /// not reported back yet (2026-09-01, notes/Issues_Encountered.md). The file deliberately
            /// stays where it is - archiving now would move it before anyone knows the load worked.
            /// </summary>
            public const string InPipeline = "INPIPELINE";

            public const string Archived = "ARCHIVED";

            public const string Failed = "FAILED";

            /// <summary>Archived file's retention period elapsed and ArchiveCleanupService deleted it from disk.</summary>
            public const string Purged = "PURGED";

            /// <summary>
            /// An SME pressed REVOKE in the approval app on a file that had already been loaded into
            /// MDM and archived - added 2026-09-16 (notes/Revoke.md). The mapping turned out to be
            /// wrong, the data has been purged from MDM, and the same file needs to go through the
            /// pipeline again from the beginning.
            ///
            /// This is a REQUEST, not a resting state: the UI sets it (along with
            /// APPROVAL_STATUS='PENDING' and INGESTION_STATUS='NOT_STARTED') and
            /// RevokedFileRestoreService acts on it - it brings the physical file back out of
            /// <see cref="Config.ArchiveRoot"/> or <see cref="Config.ArchiveRejectRoot"/> into the
            /// normalized tree and then sets the row to <see cref="New"/>, which is what puts it
            /// back in the app's Pending Review list. A row is only ever REUPLOAD in the window
            /// between the button press and the next RenameAndStageUpload pass.
            /// </summary>
            public const string Reupload = "REUPLOAD";

            /// <summary>
            /// An SME-REJECTED file whose physical copy RejectedFileArchiveService has moved out of
            /// the normalized/quarantine tree into Config.ArchiveRejectRoot (2026-08-28). Distinct
            /// from <see cref="Rejected"/>, which is the decision itself: a REJECTED row still has
            /// its file sitting in place, and is what the move service looks for. Once moved, the
            /// row is REJECTED_ARCHIVED so it is never re-selected for moving again - exactly the
            /// role ARCHIVED plays for the approved/upload path.
            /// </summary>
            public const string RejectedArchived = "REJECTED_ARCHIVED";

            /// <summary>
            /// Rejected file's retention period (Config.ArchiveRejectPeriodDays) elapsed and the
            /// cleanup pass deleted it from ArchiveRejectRoot - the reject-side equivalent of
            /// <see cref="Purged"/>.
            /// </summary>
            public const string RejectedPurged = "REJECTED_PURGED";
        }

        internal static class ApprovalStatus
        {
            public const string Pending = "PENDING";

            public const string Approved = "APPROVED";

            public const string Rejected = "REJECTED";

            public const string RenameRequired = "RENAME_REQUIRED";
        }

        internal static class RenameStatus
        {
            public const string NotRequired = "NOT_REQUIRED";

            public const string Ready = "READY";

            public const string Completed = "COMPLETED";

            public const string Failed = "FAILED";
        }

        internal static class IngestionStatus
        {
            public const string NotStarted = "NOT_STARTED";

            public const string Uploading = "UPLOADING";

            public const string Success = "SUCCESS";

            public const string Failed = "FAILED";

            /// <summary>
            /// The file is in the Landing stage and the downstream MDM load has not reported back
            /// yet (2026-09-01, notes/Issues_Encountered.md). Set by StageUploadService in place of
            /// the old "PUT succeeded = COMPLETED"; the AI solution app moves it on to
            /// <see cref="Completed"/> or <see cref="Failed"/> once it has actually loaded the data.
            /// </summary>
            public const string Staged = "STAGED";

            /// <summary>
            /// The downstream MDM load succeeded. ONLY now may the file be archived - see
            /// ArchiveCompletedService.
            /// </summary>
            public const string Completed = "COMPLETED";
        }

        internal static class ActivityType
        {
            public const string Header = "HEADER";

            public const string Folder = "FOLDER";

            public const string Validation = "VALIDATION";

            public const string AutoReject = "AUTO_REJECT";

            public const string Rename = "RENAME";

            public const string Upload = "UPLOAD";

            public const string Archive = "ARCHIVE";

            /// <summary>Moving an SME-rejected file into Config.ArchiveRejectRoot (2026-08-28).</summary>
            public const string RejectArchive = "REJECT_ARCHIVE";

            public const string Cleanup = "CLEANUP";

            public const string Error = "ERROR";
        }
    }
}