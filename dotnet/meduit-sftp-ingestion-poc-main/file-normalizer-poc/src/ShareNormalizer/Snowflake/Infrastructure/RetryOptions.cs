namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class RetryOptions
    {
        public int MaxAttempts
        {
            get;
            set;
        }

        public int DelayMilliseconds
        {
            get;
            set;
        }

        public bool UseExponentialBackoff
        {
            get;
            set;
        }

        public RetryOptions()
        {
            MaxAttempts = 3;
            DelayMilliseconds = 2000;
            UseExponentialBackoff = true;
        }
    }
}