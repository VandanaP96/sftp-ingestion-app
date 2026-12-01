using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Repository
{
    /// <summary>
    /// Repository responsible for FILE_BATCH_HEADER operations.
    /// </summary>
    internal sealed class HeaderRepository : RepositoryBase
    {


        private static readonly ConcurrentDictionary<string, long>
    _headerCache =
        new ConcurrentDictionary<string,long>();

        private static readonly object
    _headerLock =
        new object();

        /// <summary>
        /// Forgets every memoized HEADER_ID - see FolderRepository.ClearCache (2026-10-14).
        /// </summary>
        public static void ClearCache()
        {
            _headerCache.Clear();
        }

        public HeaderRepository(
    SnowflakeContext context,
    ISnowflakeExecutor executor,
    Logger logger)
    : base(
        context,
        executor,
        logger)
{
}

        // Locked on Executor (2026-08-21, see notes/Detail_Table_Missing_Entry.md) - see the matching
        // remark on FolderRepository for why: all four repositories for one client share one executor
        // instance (SnowflakeRepositoryContext), and SnowflakeConnectorExecutor's connection has no
        // internal synchronization. Header registration itself runs sequentially before a client's
        // enable/year-month fan-out starts, so this specific class was not the primary exposure, but
        // locking here keeps every repository consistently safe for any caller/ordering, present or
        // future, without relying on callers to remember which methods happen to run concurrently.
        public bool Exists(
            string clientCode,
            string sourceSystem,
            string rootFolder)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.HeaderExists(
                        Context.Config,
                        clientCode,
                        sourceSystem,
                        rootFolder);

                string result =
                    Executor.ExecuteScalar(sql);

                return result == "1";
            }
        }

        public bool Insert(
            HeaderRecord record)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.InsertHeader(
                        Context.Config,
                        record);

                Logger.Log(
                    "HEADER      Creating : " +
                    record.ClientCode);

                return Executor.ExecuteSql(sql);
            }
        }

        public long GetHeaderId(
            string clientCode,
            string sourceSystem,
            string rootFolder)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.GetHeaderId(
                        Context.Config,
                        clientCode,
                        sourceSystem,
                        rootFolder);

                string value =
                    Executor.ExecuteScalar(sql);

                long id;

                if (!long.TryParse(value, out id))
                    return 0;

                return id;
            }
        }

        /// <summary>
        /// Creates header if required and always returns HEADER_ID.
        /// </summary>
        public long GetOrCreate(
    HeaderRecord record)
        {
            string key =
                record.ClientCode + "|" +
                record.SourceSystem + "|" +
                record.RootFolder;

            long id;

            if (_headerCache.TryGetValue(
                    key,
                    out id))
            {
                return id;
            }

            lock (_headerLock)
            {
                if (_headerCache.TryGetValue(
                        key,
                        out id))
                {
                    return id;
                }

                if (!Exists(
                        record.ClientCode,
                        record.SourceSystem,
                        record.RootFolder))
                {
                    Insert(record);
                }

                id =
                    GetHeaderId(
                        record.ClientCode,
                        record.SourceSystem,
                        record.RootFolder);

                _headerCache[key] = id;

                return id;
            }
        }

        /// <summary>
        /// Every (SOURCE_SYSTEM, CLIENT_NAME) pair currently in FILE_BATCH_HEADER, as
        /// "SYSTEM|CLIENTNAME" keys (uppercased) - used by InventoryService to reconcile
        /// InventoryFolderCheckpoint against Snowflake's actual current state (2026-08-21, see
        /// notes/Detail_Table_Missing_Entry.md).
        /// </summary>
        public HashSet<string> GetAllClients()
        {
            HashSet<string> result =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.GetAllHeaderClients(
                        Context.Config);

                List<string[]> rows =
                    Executor.ExecuteQueryRows(sql);

                foreach (string[] row in rows)
                {
                    if (row.Length < 2)
                        continue;

                    result.Add(
                        row[0].Trim().ToUpperInvariant() + "|" + row[1].Trim().ToUpperInvariant());
                }
            }

            return result;
        }

        public bool UpdateAudit(
            long headerId,
            string updatedBy)
        {
            lock (Executor)
            {
                string sql =
                    SnowflakeSqlBuilder.UpdateHeaderAudit(
                        Context.Config,
                        headerId,
                        updatedBy);

                return Executor.ExecuteSql(sql);
            }
        }
    }
}