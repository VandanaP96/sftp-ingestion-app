namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class IntegerHealthCheck : IHealthCheck
    {
        private readonly string _name;

        private readonly int _value;

        private readonly int _minimum;

        public IntegerHealthCheck(
            string name,
            int value,
            int minimum)
        {
            _name = name;
            _value = value;
            _minimum = minimum;
        }

        public HealthCheckResult Execute()
        {
            HealthCheckResult result =
                new HealthCheckResult();

            result.CheckName = _name;

            if (_value < _minimum)
            {
                result.Success = false;

                result.Message =
                    "Value must be >= " + _minimum;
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