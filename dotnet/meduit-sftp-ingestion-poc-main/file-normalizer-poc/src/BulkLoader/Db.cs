using System;
using System.Collections.Generic;
using System.Data;
using Meduit.ShareNormalizer;
using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Snowflake.Data.Client;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// One Snowflake connection for BulkLoader's own reads, opened with ShareNormalizer's key-pair connection string
    /// (never logged). In plan mode it refuses anything that is not a SELECT / WITH, so a plan can never write.
    /// </summary>
    internal sealed class Db : IDisposable
    {
        private SnowflakeDbConnection _conn;
        private readonly bool _readOnly;
        private readonly string _connString;
        private readonly Logger _logger;

        public Db(Config cfg, Logger logger, bool readOnly)
        {
            _readOnly = readOnly;
            _logger = logger;
            SnowflakeContext context = new SnowflakeContext(cfg, logger);
            _connString = SnowflakeConnectionFactory.BuildConnectionString(context);
            _conn = new SnowflakeDbConnection { ConnectionString = _connString };
            _conn.Open();
            Database = context.Config.Database;
            logger.Log("DB : connected (" + SnowflakeConnectionFactory.BuildLogSafeSummary(context) + ")" + (readOnly ? ", read only" : ""));
        }

        public string Database { get; private set; }

        /// <summary>Client-side limit on a CALL: 24 hours, so in practice the warehouse's own statement timeout decides.</summary>
        public const int CallTimeoutSeconds = 86400;

        /// <summary>DEX table name, fully qualified with the configured database.</summary>
        public string Dex(string table)
        {
            return Database + ".DEX." + table;
        }

        public List<Dictionary<string, object>> Query(string sql, int timeoutSeconds = 600)
        {
            string head = sql.TrimStart().Split(new[] { ' ', '\r', '\n', '\t', '(' }, 2)[0].ToUpperInvariant();
            if (_readOnly && head != "SELECT" && head != "WITH")
            {
                throw new InvalidOperationException("Read-only run: refused a " + head + " statement.");
            }

            return Retry(() =>
            {
                IDbCommand cmd = _conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.CommandTimeout = timeoutSeconds;
                return Read(cmd);
            });
        }

        /// <summary>A SELECT with bound ? parameters (named Select, not Query, so an int argument is never taken for Query's timeout).</summary>
        public List<Dictionary<string, object>> Select(string sql, params object[] args)
        {
            return Retry(() => Read(Command(sql, null, args)));
        }

        /// <summary>One statement with bound ? parameters; returns the rows it changed. Refused in a read-only run.</summary>
        public int Exec(string sql, params object[] args)
        {
            Writable(sql);
            return Retry(() =>
            {
                using (IDbCommand cmd = Command(sql, null, args))
                {
                    return cmd.ExecuteNonQuery();
                }
            });
        }

        /// <summary>A CALL returning one VARCHAR (the pipeline's procedures return JSON). Refused in a read-only run.</summary>
        public string Call(string sql, params object[] args)
        {
            Writable(sql);
            return Retry(() =>
            {
            using (IDbCommand cmd = Command(sql, null, args))
            {
                // NEVER cut a pipeline procedure short from this side. A client timeout cancels the CALL part-way: its files
                // are left BATCH_CLAIMED or STAGED with no merge, and nothing picks them up again (2026-12-12: five calls
                // cancelled at 900 s stranded 45 files). The server's STATEMENT_TIMEOUT_IN_SECONDS still bounds it.
                cmd.CommandTimeout = CallTimeoutSeconds;
                object v = cmd.ExecuteScalar();
                return v == null || v is DBNull ? "" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            }
            });
        }

        /// <summary>2026-12-28: Call, handing the running command to <paramref name="started"/> first, so the watchdog can
        /// cancel a call that runs far longer than its files' size explains (never retried after a cancel).</summary>
        public string CallWatched(string sql, Action<IDbCommand> started, params object[] args)
        {
            Writable(sql);
            using (IDbCommand cmd = Command(sql, null, args))
            {
                cmd.CommandTimeout = CallTimeoutSeconds;
                started(cmd);
                object v = cmd.ExecuteScalar();
                return v == null || v is DBNull ? "" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        /// <summary>
        /// Several statements in ONE transaction: all commit or none does (an approval's detail row, folder and header
        /// counters and activity row land together, as the app writes them). Returns the rows each statement changed.
        /// </summary>
        public int[] InTransaction(IList<KeyValuePair<string, object[]>> statements)
        {
            foreach (KeyValuePair<string, object[]> s in statements)
            {
                Writable(s.Key);
            }

            return Retry(() => Transaction(statements));
        }

        private int[] Transaction(IList<KeyValuePair<string, object[]>> statements)
        {
            int[] counts = new int[statements.Count];
            using (IDbTransaction tx = _conn.BeginTransaction())
            {
                try
                {
                    for (int i = 0; i < statements.Count; i++)
                    {
                        using (IDbCommand cmd = Command(statements[i].Key, tx, statements[i].Value))
                        {
                            counts[i] = cmd.ExecuteNonQuery();
                        }
                    }

                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }

            return counts;
        }

        private void Writable(string sql)
        {
            if (_readOnly)
            {
                throw new InvalidOperationException("Read-only run: refused a write (" + sql.TrimStart().Split(' ')[0] + ").");
            }
        }

        private IDbCommand Command(string sql, IDbTransaction tx, object[] args)
        {
            IDbCommand cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 900;
            if (tx != null)
            {
                cmd.Transaction = tx;
            }

            for (int i = 0; i < (args ?? new object[0]).Length; i++)
            {
                IDbDataParameter p = cmd.CreateParameter();
                p.ParameterName = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                object v = args[i];
                if (v is long || v is int)
                {
                    p.DbType = DbType.Int64;
                    p.Value = Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (v is bool)
                {
                    p.DbType = DbType.Boolean;
                    p.Value = v;
                }
                else
                {
                    p.DbType = DbType.String;
                    p.Value = v == null ? (object)DBNull.Value : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
                }

                cmd.Parameters.Add(p);
            }

            return cmd;
        }

        private static List<Dictionary<string, object>> Read(IDbCommand cmd)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            using (cmd)
            using (IDataReader r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    Dictionary<string, object> row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
                    }

                    rows.Add(row);
                }
            }

            return rows;
        }

        /// <summary>
        /// A statement refused because the session's sign-in ran out (an idle lane, 2026-12-13: "Authentication token has
        /// expired", 390114, after which every call of that lane failed until the load stopped) is run once more on a new
        /// connection. Snowflake refuses such a statement before running it, so running it again cannot do anything twice.
        /// Any other error is thrown as before.
        /// </summary>
        private T Retry<T>(Func<T> work)
        {
            try
            {
                return work();
            }
            catch (Exception ex) when (SessionGone(ex))
            {
                _logger.Log("DB : the Snowflake session expired (" + ex.Message.Split('\n')[0].Trim() + "); connected again and the statement is run once more.");
                Reconnect();
                return work();
            }
        }

        internal static bool SessionGone(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                SnowflakeDbException sf = e as SnowflakeDbException;
                if (sf != null && (sf.ErrorCode == 390114 || sf.ErrorCode == 390112 || sf.ErrorCode == 390111))
                {
                    return true;
                }

                string m = e.Message ?? "";
                if (m.IndexOf("Authentication token has expired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    m.IndexOf("Session no longer exists", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private void Reconnect()
        {
            try
            {
                _conn.Dispose();
            }
            catch (Exception)
            {
                // the old connection is unusable anyway
            }

            _conn = new SnowflakeDbConnection { ConnectionString = _connString };
            _conn.Open();
        }

        public void Dispose()
        {
            _conn.Dispose();
        }
    }

    internal static class Row
    {
        public static string S(this Dictionary<string, object> r, string key)
        {
            object v;
            return r.TryGetValue(key, out v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture).Trim() : "";
        }

        public static long L(this Dictionary<string, object> r, string key)
        {
            object v;
            if (!r.TryGetValue(key, out v) || v == null)
            {
                return 0;
            }

            long l;
            return long.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out l) ? l : (long)Convert.ToDecimal(v);
        }

        public static double D(this Dictionary<string, object> r, string key)
        {
            object v;
            return r.TryGetValue(key, out v) && v != null ? Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture) : 0;
        }

        public static DateTime? Date(this Dictionary<string, object> r, string key)
        {
            object v;
            if (!r.TryGetValue(key, out v) || v == null)
            {
                return null;
            }

            if (v is DateTime)
            {
                return (DateTime)v;
            }

            DateTime d;
            return DateTime.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out d) ? d : (DateTime?)null;
        }
    }
}
