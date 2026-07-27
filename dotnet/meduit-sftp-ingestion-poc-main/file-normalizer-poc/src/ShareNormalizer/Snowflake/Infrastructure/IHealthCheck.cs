namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal interface IHealthCheck
    {
        HealthCheckResult Execute();
    }
}