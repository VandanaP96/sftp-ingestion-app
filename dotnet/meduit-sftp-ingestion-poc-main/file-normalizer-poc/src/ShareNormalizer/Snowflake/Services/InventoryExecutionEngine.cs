using System;
using System.Threading.Tasks;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    internal sealed class InventoryExecutionEngine
    {
        private readonly Config _config;

        public InventoryExecutionEngine(
            Config config)
        {
            _config = config;
        }

        public void ExecuteEnables<T>(
            System.Collections.Generic.IEnumerable<T> enables,
            Action<T> action)
        {
            Parallel.ForEach(
                enables,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism =
                        Math.Max(
                            2,
                            _config.InventoryFolderThreads)
                },
                action);
        }

        public void ExecuteYearMonths<T>(
            System.Collections.Generic.IEnumerable<T> folders,
            Action<T> action)
        {
            Parallel.ForEach(
                folders,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism =
                        Math.Max(
                            2,
                            _config.InventoryFolderThreads)
                },
                action);
        }
    }
}