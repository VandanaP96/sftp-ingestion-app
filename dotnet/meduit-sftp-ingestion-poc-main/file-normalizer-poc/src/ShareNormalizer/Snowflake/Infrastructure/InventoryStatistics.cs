using System.Threading;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class InventoryStatistics
    {
        private long _totalFiles;

        private long _registeredFiles;

        private long _failedFiles;

        private long _quarantinedFiles;

        public void AddTotal(long value)
        {
            Interlocked.Add(
                ref _totalFiles,
                value);
        }

        public void AddRegistered(long value)
        {
            Interlocked.Add(
                ref _registeredFiles,
                value);
        }

        public void AddFailed(long value)
        {
            Interlocked.Add(
                ref _failedFiles,
                value);
        }

        public void AddQuarantined(long value)
        {
            Interlocked.Add(
                ref _quarantinedFiles,
                value);
        }

        public long TotalFiles
        {
            get
            {
                return Interlocked.Read(
                    ref _totalFiles);
            }
        }

        public long RegisteredFiles
        {
            get
            {
                return Interlocked.Read(
                    ref _registeredFiles);
            }
        }

        public long FailedFiles
        {
            get
            {
                return Interlocked.Read(
                    ref _failedFiles);
            }
        }

        public long QuarantinedFiles
        {
            get
            {
                return Interlocked.Read(
                    ref _quarantinedFiles);
            }
        }
    }
}