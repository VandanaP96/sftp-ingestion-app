using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Repository
{
    internal sealed class FolderRepository : RepositoryBase
    {

        private static readonly ConcurrentDictionary<string, long>
    _folderCache =
        new ConcurrentDictionary<string, long>();

        private static readonly object
    _folderLock =
        new object();

        /// <summary>
        /// Forgets every memoized FOLDER_ID - called after rows are deleted (2026-10-14,
        /// EmptyFolderCleanup.CleanupOrphanFolderRowsOnRun) so a long-lived loop-mode process
        /// cannot hand out the id of a row that no longer exists; GetOrCreate simply recreates it.
        /// </summary>
        public static void ClearCache()
        {
            _folderCache.Clear();
        }

        public FolderRepository(
    SnowflakeContext context,
    ISnowflakeExecutor executor,
    Logger logger)
    : base(
        context,
        executor,
        logger)
{
}

        // Every method below locks on Executor (2026-08-21, see notes/Detail_Table_Missing_Entry.md) -
        // SnowflakeRepositoryContext's own doc comment already states "All repositories share the same
        // executor instance", and InventoryExecutionEngine.ExecuteEnables/ExecuteYearMonths run MANY
        // enable/year-month folders of the SAME client concurrently (up to InventoryFolderThreads) all
        // sharing that ONE executor/connection - yet SnowflakeConnectorExecutor's underlying ADO.NET
        // connection and its _transaction field have no internal synchronization at all. Only
        // DetailRepository.InsertChunkWithFallback defensively locked on Executor before this round;
        // every other call site (including this whole class) did not, so a FolderRepository.Insert
        // from one thread could interleave mid-flight with another thread's multi-statement
        // transaction on the exact same connection - silently corrupting/losing whichever statement
        // lost the race, with no exception and no distinguishing symptom from a genuine insert gap.
        // Locking here (in addition to the existing static _folderLock, which only makes THIS class's
        // own check-then-act GetOrCreate atomic against itself) closes the actual cross-repository
        // connection-sharing hazard.
        public bool Exists(
    FolderRecord record)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.FolderExists(
                        Context.Config,
                        record);

                string result =
                    Executor.ExecuteScalar(sql);

                return result == "1";
            }
        }

        public bool Insert(
            FolderRecord record)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.InsertFolder(
                        Context.Config,
                        record);

                Logger.Log(
        "FOLDER REGISTER" +
        Environment.NewLine +
        "    Level      : " + record.FolderLevel +
        Environment.NewLine +
        "    Name       : " + record.FolderName +
        Environment.NewLine +
        "    Feed       : " + record.FeedName +
        Environment.NewLine +
        "    Parent Id  : " +
        (record.ParentFolderId.HasValue
            ? record.ParentFolderId.Value.ToString()
            : "ROOT"));

                return Executor.ExecuteSql(sql);
            }
        }

        public long GetFolderId(
    FolderRecord record)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.GetFolderId(
                        Context.Config,
                        record);

                string value =
                    Executor.ExecuteScalar(sql);

                long id;

                if (!long.TryParse(value, out id))
                    return 0;

                return id;
            }
        }

        /// <summary>
        /// Creates folder if required and always returns FOLDER_ID.
        /// </summary>
        public long GetOrCreate(
    FolderRecord record)
        {
            string key =
                record.HeaderId +
                "|" +
                record.ParentFolderId +
                "|" +
                record.FolderLevel +
                "|" +
                record.FolderName;

            long id;

            if (_folderCache.TryGetValue(
                    key,
                    out id))
            {
                return id;
            }

            lock (_folderLock)
            {
                if (_folderCache.TryGetValue(
                        key,
                        out id))
                {
                    return id;
                }

                if (!Exists(record))
                {
                    Insert(record);
                }

                id =
                    GetFolderId(record);

                _folderCache[key] = id;

                return id;
            }
        }


        


        /// <summary>
        /// Every FOLDER_PATH currently in FILE_BATCH_FOLDER at the YEAR_MONTH level - used by
        /// InventoryService to reconcile InventoryFolderCheckpoint against Snowflake's actual current
        /// state (2026-08-21, see notes/Detail_Table_Missing_Entry.md), catching a folder record
        /// deleted while its client's HEADER row still exists.
        /// </summary>
        public HashSet<string> GetAllYearMonthFolderPaths()
        {
            HashSet<string> result =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.GetAllYearMonthFolderPaths(
                        Context.Config);

                List<string[]> rows =
                    Executor.ExecuteQueryRows(sql);

                foreach (string[] row in rows)
                {
                    if (row.Length < 1)
                        continue;

                    result.Add(row[0]);
                }
            }

            return result;
        }

        /// <summary>Every year-month folder path with its FILE_BATCH_DETAIL row count.</summary>
        public Dictionary<string, int> GetYearMonthDetailCounts()
        {
            Dictionary<string, int> result =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            lock (Executor)
            {
                List<string[]> rows =
                    Executor.ExecuteQueryRows(
                        SnowflakeSqlBuilder.GetYearMonthDetailCounts(
                            Context.Config));

                foreach (string[] row in rows)
                {
                    int count;

                    if (row.Length < 2 ||
                        string.IsNullOrEmpty(row[0]) ||
                        !int.TryParse(row[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out count))
                    {
                        continue;
                    }

                    int before;
                    result[row[0]] = result.TryGetValue(row[0], out before) ? before + count : count;
                }
            }

            return result;
        }

        public bool UpdateStatus(
            long folderId,
            string status)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.UpdateFolderStatus(
                        Context.Config,
                        folderId,
                        status);

                return Executor.ExecuteSql(sql);
            }
        }

        public bool UpdateApproval(
            long folderId,
            string status,
            string approvedBy)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.UpdateFolderApproval(
                        Context.Config,
                        folderId,
                        status,
                        approvedBy);

                return Executor.ExecuteSql(sql);
            }
        }
    }
}