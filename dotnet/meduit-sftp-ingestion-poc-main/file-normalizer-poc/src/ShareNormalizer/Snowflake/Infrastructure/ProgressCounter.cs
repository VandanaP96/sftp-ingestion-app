using System.Threading;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class ProgressCounter
    {
        private long _processed;

        private long _failed;

        public void IncrementProcessed()
        {
            Interlocked.Increment(ref _processed);
        }

        public void IncrementFailed()
        {
            Interlocked.Increment(ref _failed);
        }

        public long Processed
        {
            get
            {
                return Interlocked.Read(ref _processed);
            }
        }

        public long Failed
        {
            get
            {
                return Interlocked.Read(ref _failed);
            }
        }
    }
}