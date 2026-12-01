using System;
using System.Data;
using Snowflake.Data.Client;
using System.Data.Common;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal sealed class SnowflakeConnectorConnection
        : IDisposable
    {
        private readonly SnowflakeDbConnection _connection;

        private readonly int _commandTimeoutSeconds;

        public SnowflakeDbConnection Connection
        {
            get
            {
                return _connection;
            }
        }

        /// <summary>
        /// Every command created through here gets Config.SnowflakeCommandTimeoutSeconds applied -
        /// a genuinely stuck query (warehouse suspended/resizing, network partition to the
        /// Snowflake endpoint) now fails after this timeout instead of blocking the calling thread
        /// forever with no way to recover.
        /// </summary>
        public DbCommand CreateCommand()
{
    DbCommand cmd =
        _connection.CreateCommand();

    if (_commandTimeoutSeconds > 0)
    {
        cmd.CommandTimeout = _commandTimeoutSeconds;
    }

    return cmd;
}

public IDbTransaction BeginTransaction()
{
    return _connection.BeginTransaction();
}

public bool IsOpen
{
    get
    {
        return _connection.State == ConnectionState.Open;
    }
}

        public SnowflakeConnectorConnection(
            SnowflakeContext context)
        {
            _commandTimeoutSeconds =
                context.Config.CommandTimeoutSeconds;

            string connectionString =
    SnowflakeConnectionFactory
        .BuildConnectionString(
            context);

context.Logger.Log("");
context.Logger.Log("Opening Snowflake connection : "
    + SnowflakeConnectionFactory.BuildLogSafeSummary(context));

try
{
    _connection =
        new SnowflakeDbConnection(
            connectionString);

    _connection.Open();

                using (var cmd = CreateCommand())
                {
                    cmd.CommandText =
                        "USE DATABASE " + context.Config.Database;
                    cmd.ExecuteNonQuery();
                }

                using (var cmd = CreateCommand())
                {
                    cmd.CommandText =
                        "USE SCHEMA " + context.Config.Schema;
                    cmd.ExecuteNonQuery();
                }

                context.Logger.Log(
        "Snowflake .NET connection opened successfully.");
}
catch (Exception ex)
{
    context.Logger.Log(
        "Snowflake connection failed:");

    context.Logger.Log(
        ex.ToString());

    throw;
}
        }

        public void Dispose()
        {
            if (_connection != null)
            {
                _connection.Close();
                _connection.Dispose();
            }
        }
    }
}