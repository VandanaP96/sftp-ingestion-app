using System.Threading;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class ApplicationLifetime
    {
        private int _shutdownRequested;

        public bool IsShutdownRequested
        {
            get
            {
                return _shutdownRequested == 1;
            }
        }

        public void RequestShutdown()
        {
            Interlocked.Exchange(
                ref _shutdownRequested,
                1);
        }
    }
}