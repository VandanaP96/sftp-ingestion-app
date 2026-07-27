using System;
using System.Collections.Generic;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class HealthCheckRunner
    {
        private readonly Logger _logger;

        private readonly List<IHealthCheck> _checks =
            new List<IHealthCheck>();

        public HealthCheckRunner(
            Logger logger)
        {
            _logger = logger;
        }

        public void Add(
            IHealthCheck check)
        {
            _checks.Add(check);
        }

        public void Execute()
        {
            foreach (IHealthCheck check in _checks)
            {
                HealthCheckResult result =
                    check.Execute();

                _logger.Log(
                    result.CheckName +
                    " : " +
                    result.Message);

                if (!result.Success)
                {
                    throw new ApplicationException(
                        "Health check failed : " +
                        result.CheckName);
                }
            }
        }
    }
}