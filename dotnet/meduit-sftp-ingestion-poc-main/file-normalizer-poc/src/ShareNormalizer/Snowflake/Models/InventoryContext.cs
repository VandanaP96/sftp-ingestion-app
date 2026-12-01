using System.Collections.Generic;
using System.IO;

namespace Meduit.ShareNormalizer.Snowflake.Models
{
    /// <summary>
    /// Represents one Year-Month folder being processed.
    /// </summary>
    internal class InventoryContext
    {
        // Discovery

        public string SourceSystem { get; set; }

        public string ClientCode { get; set; }

        public string ClientName { get; set; }

        public string EnableName { get; set; }

        public string YearMonth { get; set; }

        public string FolderName { get; set; }

        public string FolderPath { get; set; }

        public string ClientRootFolder { get; set; }

        public string FolderHash { get; set; }

        public List<FileInfo> Files { get; set; }

        // Database

        public long HeaderId { get; set; }

        public long EnableFolderId { get; set; }

        public long FolderId { get; set; }

        // Statistics

        public int TotalFiles { get; set; }

        public int SuccessfulFiles { get; set; }

        public int FailedFiles { get; set; }

        public int QuarantinedFiles { get; set; }

        public int ApprovedFiles { get; set; }

        public int AutoRejectedFiles { get; set; }

        /// <summary>
        /// A file skipped via the hash-based Snowflake duplicate check (AlreadyExists) whose FRESH
        /// validation this pass would actually REJECT - i.e. the existing FILE_BATCH_DETAIL row may
        /// be stale/incorrect (e.g. inserted by an older, buggier build) and is masking a file that
        /// should be in quarantine. See ClientInventoryProcessor.MarkFolderDoneIfClean - a folder with
        /// any of these is deliberately never checkpointed as "done", so it keeps getting rediscovered
        /// and re-flagged every pass instead of being silently hidden forever by
        /// InventoryFolderCheckpoint. See notes/Date_Check_Failure_Reopen_Again.md.
        /// </summary>
        public int SuspectDuplicateFiles { get; set; }

        public int UploadedFiles { get; set; }

        public int ArchivedFiles { get; set; }

        // Runtime

        public string CurrentUser { get; set; }

        public bool FolderAlreadyExists { get; set; }
    }
}