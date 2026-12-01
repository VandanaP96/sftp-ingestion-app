using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Executes a .sql file against Snowflake through the SAME .NET connector the rest of this
    /// application already uses for every INSERT/UPDATE it performs.
    ///
    /// WHY (2026-08-24, notes/Enable_Delete_Error2.md): the cleanup SQL produced by
    /// PlacementVerifier had to be run through the external `snow` CLI, which on the production
    /// server fails before it even connects with "Unable to configure handler 'file'" - a Python
    /// logging problem inside the CLI, unrelated to the SQL, the credentials or the network. The
    /// connector path has no such dependency and is already proven working on that machine (it is
    /// what registers every header/folder/detail row), so routing the file through it removes an
    /// entire class of failure rather than trying to repair the CLI's logging.
    ///
    /// Statements are split on ';' at end of line, comments (-- ...) are ignored, and each statement
    /// is executed in order. A failure is reported with its statement and the run continues, so one
    /// bad row cannot abandon the remaining hundreds - the same philosophy as
    /// DetailRepository.InsertChunkWithFallback.
    ///
    /// USAGE
    ///   ShareNormalizer.exe --run-sql "E:\...\misplaced_files_cleanup.sql"
    /// </summary>
    internal static class SqlFileRunner
    {
        public static int Run(Config cfg, Logger log, string sqlPath)
        {
            if (string.IsNullOrWhiteSpace(sqlPath) || !File.Exists(sqlPath))
            {
                log.Log("RUN SQL : file not found : " + sqlPath);
                return 1;
            }

            if (!cfg.SnowflakeEnabled)
            {
                log.Log("RUN SQL : snowflakeEnabled=false - refusing to run (set it to true first).");
                return 1;
            }

            List<string> statements =
                ParseStatements(sqlPath);

            log.Log("");
            log.Log("==============================================================");
            log.Log("RUN SQL");
            log.Log("==============================================================");
            log.Log("File       : " + sqlPath);
            log.Log("Statements : " + statements.Count);

            if (statements.Count == 0)
            {
                log.Log("Nothing to execute.");
                return 0;
            }

            SnowflakeContext context =
                new SnowflakeContext(cfg, log);

            ProcessRunner runner =
                new ProcessRunner(cfg, log);

            SnowflakeExecutorFactory factory =
                new SnowflakeExecutorFactory(context, runner, log);

            ISnowflakeExecutor executor =
                factory.CreateSqlExecutor();

            int ok = 0;
            int failed = 0;

            try
            {
                for (int i = 0; i < statements.Count; i++)
                {
                    string sql = statements[i];

                    try
                    {
                        if (executor.ExecuteSql(sql))
                        {
                            ok++;
                        }
                        else
                        {
                            failed++;
                            log.Log("RUN SQL : statement " + (i + 1) + " reported failure : " + Trim(sql));
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        log.Log("RUN SQL : statement " + (i + 1) + " FAILED : " + ex.Message);
                        log.Log("          " + Trim(sql));
                    }

                    if ((i + 1) % 100 == 0)
                    {
                        log.Log("RUN SQL : " + (i + 1) + " / " + statements.Count + " executed...");
                    }
                }
            }
            finally
            {
                try { executor.Dispose(); }
                catch { }
            }

            log.Log("");
            log.Log("RUN SQL completed. Succeeded : " + ok + ", Failed : " + failed);

            return failed == 0 ? 0 : 1;
        }

        /// <summary>
        /// Runs one SELECT through the same connector and returns its first column as a set, or
        /// null when Snowflake is disabled or the query fails. Added 2026-09-10
        /// (notes/Cleansing_Issue.md) so PlacementReconciler can honour the explicit instruction
        /// that a file/row is only removed while its FILE_BATCH_DETAIL row is still FILE_STATUS
        /// 'NEW' - i.e. before anyone has acted on it - "so that our file deletion and record
        /// deletion from the table wont cause any road blocks for them".
        ///
        /// NULL means "could not tell", and every caller must treat that as "protect nothing extra"
        /// or "protect everything" deliberately, never silently.
        /// </summary>
        public static HashSet<string> QueryStrings(Config cfg, Logger log, string sql)
        {
            if (!cfg.SnowflakeEnabled || string.IsNullOrWhiteSpace(sql))
                return null;

            ISnowflakeExecutor executor = null;

            try
            {
                SnowflakeContext context =
                    new SnowflakeContext(cfg, log);

                ProcessRunner runner =
                    new ProcessRunner(cfg, log);

                SnowflakeExecutorFactory factory =
                    new SnowflakeExecutorFactory(context, runner, log);

                executor = factory.CreateSqlExecutor();

                return executor.ExecuteHashSet(sql);
            }
            catch (Exception ex)
            {
                log.Log("QUERY : failed (" + ex.Message + ") : " + Trim(sql));
                return null;
            }
            finally
            {
                if (executor != null)
                {
                    try { executor.Dispose(); }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Runs one SELECT and returns every row (all columns as text), or null when Snowflake is
        /// disabled or the query fails - the multi-column sibling of <see cref="QueryStrings"/>.
        /// </summary>
        public static List<string[]> QueryRows(Config cfg, Logger log, string sql)
        {
            if (!cfg.SnowflakeEnabled || string.IsNullOrWhiteSpace(sql))
                return null;

            ISnowflakeExecutor executor = null;

            try
            {
                SnowflakeContext context =
                    new SnowflakeContext(cfg, log);

                ProcessRunner runner =
                    new ProcessRunner(cfg, log);

                SnowflakeExecutorFactory factory =
                    new SnowflakeExecutorFactory(context, runner, log);

                executor = factory.CreateSqlExecutor();

                return executor.ExecuteQueryRows(sql);
            }
            catch (Exception ex)
            {
                log.Log("QUERY : failed (" + ex.Message + ") : " + Trim(sql));
                return null;
            }
            finally
            {
                if (executor != null)
                {
                    try { executor.Dispose(); }
                    catch { }
                }
            }
        }

        private static string Trim(string sql)
        {
            sql = (sql ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return sql.Length <= 200 ? sql : sql.Substring(0, 200) + "...";
        }

        /// <summary>
        /// Splits the file into statements on ';', dropping '--' comment lines and blank lines.
        /// Deliberately simple - the files this runs are generated by this same application, one
        /// statement per line, not arbitrary hand-written SQL with string literals containing
        /// semicolons.
        /// </summary>
        private static List<string> ParseStatements(string path)
        {
            List<string> statements = new List<string>();

            StringBuilder current = new StringBuilder();

            foreach (string raw in File.ReadAllLines(path))
            {
                string line = (raw ?? "").Trim();

                if (line.Length == 0)
                    continue;

                if (line.StartsWith("--", StringComparison.Ordinal))
                    continue;

                current.Append(line);

                if (line.EndsWith(";", StringComparison.Ordinal))
                {
                    string sql =
                        current.ToString().TrimEnd(';', ' ', '\t');

                    if (sql.Length > 0)
                        statements.Add(sql);

                    current.Length = 0;
                }
                else
                {
                    current.Append(' ');
                }
            }

            string tail =
                current.ToString().TrimEnd(';', ' ', '\t');

            if (tail.Length > 0)
                statements.Add(tail);

            return statements;
        }
    }
}
