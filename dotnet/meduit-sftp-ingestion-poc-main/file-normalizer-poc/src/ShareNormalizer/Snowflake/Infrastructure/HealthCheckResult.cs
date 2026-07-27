namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class HealthCheckResult
    {
        public bool Success
        {
            get;
            set;
        }

        public string CheckName
        {
            get;
            set;
        }

        public string Message
        {
            get;
            set;
        }
    }
}