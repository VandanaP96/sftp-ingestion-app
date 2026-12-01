using Meduit.ShareNormalizer.Snowflake.Helpers;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    internal sealed class InventoryExecutionContext
    {
        public Config Config { get; }

        public Logger Logger { get; }

        public FileValidator Validator { get; }

        public ActivityLogger ActivityLogger { get; }

        public object ActivityLock { get; }

        public System.Collections.Concurrent.ConcurrentDictionary<string, bool>
            DuplicateCache
        { get; }

        public Meduit.ShareNormalizer.Snowflake.Infrastructure.InventoryFileHashCache
            HashCache
        { get; }

        public InventoryExecutionContext(
            Config config,
            Logger logger,
            FileValidator validator,
            ActivityLogger activityLogger,
            object activityLock,
            System.Collections.Concurrent.ConcurrentDictionary<string, bool> duplicateCache,
            Meduit.ShareNormalizer.Snowflake.Infrastructure.InventoryFileHashCache hashCache)
        {
            Config = config;

            Logger = logger;

            Validator = validator;

            ActivityLogger = activityLogger;

            ActivityLock = activityLock;

            DuplicateCache = duplicateCache;

            HashCache = hashCache;
        }
    }
}