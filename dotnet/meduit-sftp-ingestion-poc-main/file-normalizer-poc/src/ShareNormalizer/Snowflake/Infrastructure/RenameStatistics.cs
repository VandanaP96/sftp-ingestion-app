using System.Threading;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class RenameStatistics
    {
        private long _success;

        private long _failed;

        public void IncrementSuccess()
        {
            Interlocked.Increment(
                ref _success);
        }

        public void IncrementFailed()
        {
            Interlocked.Increment(
                ref _failed);
        }

        public long Success
        {
            get
            {
                return Interlocked.Read(
                    ref _success);
            }
        }

        public long Failed
        {
            get
            {
                return Interlocked.Read(
                    ref _failed);
            }
        }
    }
}