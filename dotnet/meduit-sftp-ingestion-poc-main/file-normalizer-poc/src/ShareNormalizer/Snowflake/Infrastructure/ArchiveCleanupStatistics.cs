using System.Threading;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class ArchiveCleanupStatistics
    {
        private long _filesDeleted;

        private long _foldersDeleted;

        private long _failed;

        public void IncrementFilesDeleted()
        {
            Interlocked.Increment(
                ref _filesDeleted);
        }

        public void IncrementFoldersDeleted()
        {
            Interlocked.Increment(
                ref _foldersDeleted);
        }

        public void IncrementFailed()
        {
            Interlocked.Increment(
                ref _failed);
        }

        public long FilesDeleted
        {
            get
            {
                return Interlocked.Read(
                    ref _filesDeleted);
            }
        }

        public long FoldersDeleted
        {
            get
            {
                return Interlocked.Read(
                    ref _foldersDeleted);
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
