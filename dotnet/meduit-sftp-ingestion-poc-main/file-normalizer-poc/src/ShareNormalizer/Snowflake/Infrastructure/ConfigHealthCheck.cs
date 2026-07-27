using System;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class ConfigHealthCheck : IHealthCheck
    {
        private readonly string _name;

        private readonly string _value;

        public ConfigHealthCheck(
            string name,
            string value)
        {
            _name = name;
            _value = value;
        }

        public HealthCheckResult Execute()
        {
            HealthCheckResult result =
                new HealthCheckResult();

            result.CheckName = _name;

            if (string.IsNullOrWhiteSpace(_value))
            {
                result.Success = false;
                result.Message =
                    "Configuration value is empty.";
            }
            else
            {
                result.Success = true;
                result.Message = "OK";
            }

            return result;
        }
    }
}