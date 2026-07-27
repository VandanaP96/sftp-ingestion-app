using System.Collections.Generic;

namespace Meduit.ShareNormalizer.Snowflake.Models
{
    internal sealed class EnableInventoryContext
    {
        public string EnableName
        {
            get;
            set;
        }

        public string FolderPath
        {
            get;
            set;
        }

        public string FolderHash
        {
            get;
            set;
        }

        public long HeaderId
        {
            get;
            set;
        }

        public long EnableFolderId
        {
            get;
            set;
        }

        public List<YearMonthInventoryContext> YearMonths
        {
            get;
            set;
        }

        public EnableInventoryContext()
        {
            YearMonths =
                new List<YearMonthInventoryContext>();
        }
    }
}