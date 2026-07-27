using System;

namespace Meduit.ShareNormalizer.Snowflake.Models
{
    internal sealed class FolderRecord
    {
        public long FolderId { get; set; }

        public long HeaderId { get; set; }

        public long? ParentFolderId { get; set; }

        public string FolderLevel { get; set; }

        public string FolderName { get; set; }

        public string FeedName { get; set; }

        public string YearMonth { get; set; }

        public string FolderPath { get; set; }

        public string FolderHash { get; set; }


        public bool IsEnableFolder
        {
            get
            {
                return FolderLevel == FolderLevels.Enable;
            }
        }

        public bool IsYearMonthFolder
        {
            get
            {
                return FolderLevel == FolderLevels.YearMonth;
            }
        }

        public string DisplayPath
        {
            get
            {
                if (IsEnableFolder)
                    return FolderName;

                return FeedName + "\\" + YearMonth;
            }
        }

        public string CacheKey
        {
            get
            {
                return
                    HeaderId + "|" +
                    ParentFolderId + "|" +
                    FolderLevel + "|" +
                    FolderName;
            }
        }

        public int TotalFiles { get; set; }

        public int ApprovedFiles { get; set; }

        public int RejectedFiles { get; set; }

        public string FolderStatus { get; set; }

        public DateTime ScannedDate { get; set; }

        public string ActiveFlag { get; set; }

        public string CreatedBy { get; set; }

        public DateTime CreatedDate { get; set; }

        public string UpdatedBy { get; set; }

        public DateTime? UpdatedDate { get; set; }

        public string ApprovedBy { get; set; }

        public DateTime? ApprovedDate { get; set; }

        public FolderRecord()
        {
            FolderStatus = "DISCOVERED";

            ActiveFlag = "Y";

            ScannedDate = DateTime.Now;

            CreatedBy = Environment.UserName;

            CreatedDate = DateTime.Now;
        }
    }
}