using System;

namespace Meduit.BulkLoader
{
    /// <summary>What the plan decides for one FILE_BATCH_DETAIL row.</summary>
    internal static class Decision
    {
        public const string Load = "LOAD";
        public const string InPipeline = "SKIP_IN_PIPELINE";
        public const string NoFile = "SKIP_NO_FILE";
        public const string Rejected = "SKIP_REJECTED";
        public const string Empty = "SKIP_EMPTY";
        public const string Missing = "SKIP_FILE_MISSING";
        public const string Duplicate = "SKIP_DUPLICATE";
        public const string Registered = "SKIP_ALREADY_REGISTERED";
        public const string NotReady = "SKIP_NOT_READY";
        public const string NotOnboarded = "SKIP_NOT_ONBOARDED";
        public const string Unresolved = "SKIP_UNRESOLVED";
        public const string NoDate = "SKIP_NO_DATE";
        public const string Collision = "SKIP_NAME_COLLISION";
        public const string NormalizerQueue = "SKIP_NORMALIZER_QUEUE";
        public const string Cap = "SKIP_CAP";
        public const string FailedRecently = "SKIP_FAILED_RECENTLY";
        public const string OutOfScope = "OUT_OF_SCOPE";
    }

    internal sealed class PlanRow
    {
        // FILE_BATCH_DETAIL / FOLDER / HEADER
        public long DetailId;
        public long FolderId;
        public long HeaderId;
        public string RenameStatus = "";
        public string IngestionStatus = "";
        public string IntakeClient = "";
        public string CurrentFileName = "";
        public string CurrentPath = "";
        public string OriginalPath = "";
        public string YearMonth = "";
        public string FolderFeed = "";
        public string FileStatus = "";
        public string ApprovalStatus = "";
        public bool RenameRequired;
        public string FileHash = "";
        public double SizeKb;
        public string KnownStagePath = "";

        // stage target (ShareNormalizer's own code)
        public string StageFolder = "";
        public string StageFileName = "";
        public string ClientId = "";
        public string Feed = "";
        public DateTime? BusinessDate;
        public bool DateFromFolder;
        public string Origin = "";
        public bool Routed;
        public string Copies = "";

        // rename-required: the name the loader gives the file (its folder's 1st of the month, MMddyyyy) and where it goes
        public string RenameName = "";
        public string RenameTo = "";

        // decision
        public string Decision = "";
        public string Reason = "";
        public long DuplicateOf;
        public bool OlderThanLoaded;
        public int Lane = -1;
        public int Seq;

        /// <summary>2026-12-28: 0 = its client is DQ-cleared (bulkAllMeans=cleared-first loads these first), 1 = any other client.</summary>
        public int Priority = 1;

        public string StageRelativePath
        {
            get { return StageFolder.Length == 0 ? "" : StageFolder + "/" + StageFileName; }
        }

        public string FeedKey
        {
            get { return ClientId + "|" + Feed; }
        }
    }
}
