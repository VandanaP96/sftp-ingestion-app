using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Text;
using System.Data.Common;
using Snowflake.Data.Client;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class SnowflakeConnectorExecutor :
        ISnowflakeExecutor
    {
        private readonly SnowflakeContext _context;

        private readonly Logger _logger;

        // Not readonly (2026-08-22, see notes/Config_Driven_Process.txt) - Reconnect() below replaces
        // this with a fresh connection/session when the current one's auth token has expired.
        private SnowflakeConnectorConnection _connection;

        private IDbTransaction _transaction;

        public SnowflakeConnectorExecutor(
            SnowflakeContext context,
            Logger logger)
        {
            _context = context;
            _logger = logger;

            _connection =
                new SnowflakeConnectorConnection(
                    context);
        }

        /// <summary>
        /// A long-running Inventory pass against a large share can take several hours (confirmed in a
        /// real run: over 7 hours) - well past a JWT session token's validity window. Once that
        /// happens, EVERY subsequent call on the affected client's executor throws
        /// "Authentication token has expired. The user must authenticate again." (confirmed directly
        /// in a real log, repeating for the remainder of that client's processing with zero recovery)
        /// - silently caught by InventoryService.Execute()'s outer per-client try/catch, which means
        /// every enable/year-month folder for that client not yet processed at that moment is simply
        /// abandoned for the rest of the pass, with no error visible beyond a single logged exception.
        /// Confirmed as the actual explanation for the largest, longest-running clients (e.g. USACS)
        /// showing the most persistently missing files across multiple otherwise-correct fix rounds -
        /// their own processing window is the most likely to still be running when the token expires.
        /// See notes/Config_Driven_Process.txt.
        /// </summary>
        private static bool IsAuthTokenExpired(Exception ex)
        {
            if (ex == null || ex.Message == null)
                return false;

            return
                ex.Message.IndexOf("Authentication token has expired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ex.Message.IndexOf("must authenticate again", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Opens a fresh connection/session (a fresh JWT is derived from the private key at connect
        /// time) and swaps it in for the stale one. Any in-flight transaction on the stale connection
        /// is no longer usable once this runs - callers mid-transaction get the exception rethrown
        /// (see ExecuteNonQueryCore/ExecuteScalarCore/ExecuteReaderCore below) so their EXISTING
        /// fallback logic (DetailRepository.InsertChunkWithFallback -&gt; InsertRecordsIndividually)
        /// retries with a fresh Begin/Insert/Commit sequence against the now-working connection,
        /// rather than this method trying to resume something that can no longer be resumed safely.
        /// </summary>
        private void Reconnect()
        {
            _logger.Log(
                "WARNING : Snowflake session token expired - reconnecting with a fresh session.");

            SnowflakeConnectorConnection stale = _connection;

            _transaction = null;

            _connection =
                new SnowflakeConnectorConnection(_context);

            try { stale.Dispose(); } catch { /* best-effort - the old connection is being discarded */ }

            _logger.Log(
                "Snowflake session reconnected successfully.");
        }

        public bool TestConnection()
{
    try
    {
        using (var cmd =
            _connection.CreateCommand())
        {
            cmd.CommandText =
                "SELECT CURRENT_VERSION()";

            cmd.ExecuteScalar();

            return true;
        }
    }
    catch(Exception ex)
{
    _logger.Log(ex.ToString());

    throw;
}
}

        public bool ExecuteSql(string sql)
{
    return ExecuteNonQuery(sql);
}

        public string ExecuteScalar(string sql)
{
    return ExecuteScalarInternal(sql);
}

        public List<string[]> ExecuteQueryRows(string sql)
{
    return ExecuteReaderInternal(sql);
}

public HashSet<string> ExecuteHashSet(
    string sql)
{
    try
    {
        return ExecuteHashSetCore(sql);
    }
    catch (Exception ex)
    {
        if (!IsAuthTokenExpired(ex) || _transaction != null)
            throw;

        Reconnect();

        return ExecuteHashSetCore(sql);
    }
}

private HashSet<string> ExecuteHashSetCore(
    string sql)
{
    HashSet<string> result =
        new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

    using (var cmd =
        _connection.CreateCommand())
    {
        cmd.CommandText = sql;

        using (var reader =
            cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                result.Add(
                    reader.GetString(0));
            }
        }
    }

    return result;
}

        public bool ExecuteBatch(params string[] sqlStatements)
{
    foreach (string sql in sqlStatements)
    {
        ExecuteNonQuery(sql);
    }

    return true;
}

        public bool ExecuteTransaction(params string[] sqlStatements)
{
    using (IDbTransaction transaction = _connection.BeginTransaction())
    {
        try
        {
            foreach (string sql in sqlStatements)
            {
                using (IDbCommand cmd = _connection.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }
            }

            transaction.Commit();

            return true;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }
}

        public bool PutFile(
    string localFile,
    string stageFolder)
{
    if (!File.Exists(localFile))
        throw new FileNotFoundException(localFile);

            string sql =
            string.Format(
                "PUT 'file://{0}' @{1}/{2} AUTO_COMPRESS=FALSE OVERWRITE=TRUE",
                localFile.Replace("\\", "/"),
                _context.Config.Stage,
                stageFolder.Replace("\\", "/"));

            ExecuteNonQuery(sql);

    return true;
}

        /// <summary>
        /// Reconnect-and-retry-once wrappers (see Reconnect() above) - ONLY retried when there is no
        /// in-flight explicit transaction (_transaction == null): a call that's part of a
        /// Begin/Insert/Commit sequence can't safely resume against a swapped-out connection, so those
        /// still reconnect (clearing the now-unusable _transaction) but rethrow instead of retrying -
        /// the caller's own existing fallback (DetailRepository.InsertChunkWithFallback -&gt;
        /// InsertRecordsIndividually) already handles retrying via a fresh transaction sequence, which
        /// will succeed against the now-reconnected session.
        /// </summary>
        private string ExecuteScalarInternal(string sql)
        {
            try
            {
                return ExecuteScalarCore(sql);
            }
            catch (Exception ex)
            {
                if (!IsAuthTokenExpired(ex))
                    throw;

                bool midTransaction = _transaction != null;

                Reconnect();

                if (midTransaction)
                    throw;

                return ExecuteScalarCore(sql);
            }
        }

        private string ExecuteScalarCore(string sql)
{
    using (var cmd = _connection.CreateCommand())
    {
        if (_transaction != null)
        {
            cmd.Transaction =
                (System.Data.Common.DbTransaction)_transaction;
        }

        cmd.CommandText = sql;

        object value =
            cmd.ExecuteScalar();

        if (value == null ||
            value == DBNull.Value)
        {
            return "";
        }

        return Convert.ToString(value);
    }
}

private List<string[]> ExecuteReaderInternal(string sql)
        {
            try
            {
                return ExecuteReaderCore(sql);
            }
            catch (Exception ex)
            {
                if (!IsAuthTokenExpired(ex))
                    throw;

                bool midTransaction = _transaction != null;

                Reconnect();

                if (midTransaction)
                    throw;

                return ExecuteReaderCore(sql);
            }
        }

private List<string[]> ExecuteReaderCore(string sql)
{
    List<string[]> rows =
        new List<string[]>();

    using (var cmd = _connection.CreateCommand())
    {
        if (_transaction != null)
{
    cmd.Transaction =
        (System.Data.Common.DbTransaction)_transaction;
}

        cmd.CommandText = sql;

        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string[] values =
                    new string[reader.FieldCount];

                for (int i = 0; i < reader.FieldCount; i++)
                {
                    values[i] =
                        reader.IsDBNull(i)
                            ? ""
                            : reader.GetValue(i).ToString();
                }

                rows.Add(values);
            }
        }
    }

    return rows;
}

        private bool ExecuteNonQuery(string sql)
        {
            try
            {
                return ExecuteNonQueryCore(sql);
            }
            catch (Exception ex)
            {
                if (!IsAuthTokenExpired(ex))
                    throw;

                bool midTransaction = _transaction != null;

                Reconnect();

                if (midTransaction)
                    throw;

                return ExecuteNonQueryCore(sql);
            }
        }

        private bool ExecuteNonQueryCore(string sql)
        {
            EnsureConnection();

            LogSql(sql);

            using (var cmd =
                _connection.CreateCommand())
            {
                if (_transaction != null)
                {
                    cmd.Transaction =
                        (DbTransaction)_transaction;
                }

                cmd.CommandText = sql;

                int rows =
                    cmd.ExecuteNonQuery();

                return rows >= 0;
            }
        }

        public string ListStage(
    string folder)
{
    string sql =
        string.Format(
            "LIST @{0}/{1}",
            _context.Config.Stage,
            folder);

    List<string[]> rows =
        ExecuteReaderInternal(sql);

    StringBuilder builder =
        new StringBuilder();

    foreach (string[] row in rows)
    {
        builder.AppendLine(
            string.Join("|", row));
    }

    return builder.ToString();
}

private void LogSql(
    string sql)
{
    if (string.IsNullOrWhiteSpace(sql))
        return;

    _logger.Log(
        "SQL -> " +
        sql);
}


private void EnsureConnection()
{
    if (_connection.IsOpen)
        return;

    throw new InvalidOperationException(
        "Snowflake connection is closed.");
}

        public bool RemoveStageFile(
    string stageFile)
{
    string sql =
        string.Format(
            "REMOVE @{0}/{1}",
            _context.Config.Stage,
            stageFile);

    ExecuteNonQuery(sql);

    return true;
}

        public bool StageFileExists(
    string stageFolder,
    string fileName)
{
    string sql =
        string.Format(
            "LIST @{0}/{1}",
            _context.Config.Stage,
            stageFolder);

    List<string[]> rows =
        ExecuteReaderInternal(sql);

    foreach (string[] row in rows)
    {
        if (row.Length == 0)
            continue;

        if (row[0].EndsWith(
            "/" + fileName,
            StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    return false;
}

        public void Dispose()
{
    if (_connection != null)
    {
        _connection.Dispose();
    }
}

public void BeginTransaction()
{
    if (_transaction != null)
        return;

    try
    {
        _transaction =
            _connection.BeginTransaction();
    }
    catch (Exception ex)
    {
        if (!IsAuthTokenExpired(ex))
            throw;

        // Never actually established - nothing to clear beyond what Reconnect() already does.
        // Rethrown so the caller's existing fallback (InsertChunkWithFallback -&gt;
        // InsertRecordsIndividually) retries via a fresh Begin/Insert/Commit sequence against the
        // now-reconnected session.
        Reconnect();

        throw;
    }
}

public void CommitTransaction()
{
    if (_transaction == null)
        return;

    try
    {
        _transaction.Commit();

        _transaction.Dispose();

        _transaction = null;
    }
    catch (Exception ex)
    {
        if (!IsAuthTokenExpired(ex))
            throw;

        // Whether the commit actually landed server-side before the client noticed the expired
        // token is genuinely ambiguous - NOT treated as success. Reconnecting (which also clears
        // _transaction) and rethrowing lets the caller's existing per-record fallback re-verify via
        // DetailRepository.GetDetailIds (folder+hash scoped) before deciding anything succeeded, so
        // an ambiguous commit can never produce a false "succeeded" without also being independently
        // confirmed against Snowflake.
        Reconnect();

        throw;
    }
}

public void RollbackTransaction()
{
    if (_transaction == null)
        return;

    try
    {
        _transaction.Rollback();

        _transaction.Dispose();

        _transaction = null;
    }
    catch (Exception ex)
    {
        if (!IsAuthTokenExpired(ex))
            throw;

        // A rollback failing because the session is already gone is fine to treat as "already
        // rolled back" from this process's perspective - reconnect (clears _transaction) and swallow
        // rather than rethrow, since the caller (InsertChunkWithFallback's catch block) is usually
        // ALREADY inside exception handling at this point and a second exception here would mask the
        // original one.
        Reconnect();
    }
}


    }
}