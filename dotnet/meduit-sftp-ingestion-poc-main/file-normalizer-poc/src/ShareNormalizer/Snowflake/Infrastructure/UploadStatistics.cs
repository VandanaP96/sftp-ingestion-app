using System.Threading;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class UploadStatistics
    {
        private long _uploaded;

        private long _failed;

        private long _skipped;

        public void IncrementUploaded()
        {
            Interlocked.Increment(
                ref _uploaded);
        }

        public void IncrementFailed()
        {
            Interlocked.Increment(
                ref _failed);
        }

        public void IncrementSkipped()
        {
            Interlocked.Increment(
                ref _skipped);
        }

        public long Uploaded
        {
            get
            {
                return Interlocked.Read(
                    ref _uploaded);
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

        public long Skipped
        {
            get
            {
                return Interlocked.Read(
                    ref _skipped);
            }
        }
    }
}