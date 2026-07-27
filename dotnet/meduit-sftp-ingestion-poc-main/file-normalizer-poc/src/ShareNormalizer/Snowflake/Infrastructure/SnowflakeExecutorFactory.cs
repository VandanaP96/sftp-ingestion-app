using System;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class SnowflakeExecutorFactory
    {
        private readonly SnowflakeContext _context;
        private readonly ProcessRunner _runner;
        private readonly Logger _logger;

        public SnowflakeExecutorFactory(
            SnowflakeContext context,
            ProcessRunner runner,
            Logger logger)
        {
            _context = context;
            _runner = runner;
            _logger = logger;
        }

        /// <summary>
        /// Always create a NEW SQL executor.
        /// Never share one between threads.
        /// </summary>
        public ISnowflakeExecutor CreateSqlExecutor()
        {
            return new SnowflakeConnectorExecutor(
                _context,
                _logger);
        }

        /// <summary>
        /// Stage executor.
        /// </summary>
        public ISnowflakeExecutor CreateStageExecutor()
        {
            return new SnowCliExecutor(
                _context,
                _runner,
                _logger);
        }
    }
}