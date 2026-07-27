using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Repository
{
    internal interface ISnowflakeRepository
    {
        HeaderRepository Header { get; }

        FolderRepository Folder { get; }

        DetailRepository Detail { get; }

        ActivityRepository Activity { get; }
    }
}