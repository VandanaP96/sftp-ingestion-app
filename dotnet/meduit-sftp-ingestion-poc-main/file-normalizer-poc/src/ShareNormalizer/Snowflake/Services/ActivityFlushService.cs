using System.Collections.Generic;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;
using Meduit.ShareNormalizer.Snowflake.Repository;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    internal sealed class ActivityFlushService
    {
        private readonly ActivityBuffer _buffer;

        private readonly SnowflakeExecutorFactory _factory;

        private readonly SnowflakeContext _context;

        private readonly Logger _logger;

        public ActivityFlushService(
            ActivityBuffer buffer,
            SnowflakeExecutorFactory factory,
            SnowflakeContext context,
            Logger logger)
        {
            _buffer = buffer;
            _factory = factory;
            _context = context;
            _logger = logger;
        }

        public void Flush()
        {
            List<ActivityRecord> activities =
                _buffer.Drain();

            if (activities.Count == 0)
                return;

            using (ISnowflakeExecutor executor =
                _factory.CreateSqlExecutor())
            {
                SnowflakeRepositoryContext repository =
                    new SnowflakeRepositoryContext(
                        _context,
                        executor,
                        _logger);

                repository.Activity.InsertBatchTransaction(
                    activities);
            }
        }
    }
}