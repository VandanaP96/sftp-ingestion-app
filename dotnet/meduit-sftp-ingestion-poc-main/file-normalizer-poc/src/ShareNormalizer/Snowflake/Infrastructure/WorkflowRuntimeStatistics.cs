namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class WorkflowRuntimeStatistics
    {
        public InventoryStatistics Inventory
        {
            get;
        }

        public RenameStatistics Rename
        {
            get;
        }

        public UploadStatistics Upload
        {
            get;
        }

        public ArchiveCleanupStatistics ArchiveCleanup
        {
            get;
        }

        public WorkflowRuntimeStatistics()
        {
            Inventory =
                new InventoryStatistics();

            Rename =
                new RenameStatistics();

            Upload =
                new UploadStatistics();

            ArchiveCleanup =
                new ArchiveCleanupStatistics();
        }
    }
}