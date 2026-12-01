using System;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Infrastructure
{
    internal static class SnowflakeConnectionFactory
    {
        public static string BuildConnectionString(
            SnowflakeContext context)
        {
            if (context == null)
                throw new ArgumentNullException("context");

            SnowflakeConfig cfg =
                context.Config;

            return string.Format(
    "account={0};" +
    "host={1};" +
    "user={2};" +
    "authenticator={3};" +
    "private_key_file={4};" +
    "warehouse={5};" +
    "role={6};",

    cfg.Account,
    cfg.Host,
    cfg.User,
    cfg.Authenticator,
    cfg.PrivateKeyFile,
    cfg.Warehouse,
    cfg.Role);
        }

        /// <summary>
        /// Log-safe summary of a connection attempt - deliberately omits account/host/user/
        /// private_key_file (see CLAUDE.md: those are treated as sensitive even though they sit in
        /// a plain-text conf file on disk). The full connection string built by
        /// <see cref="BuildConnectionString"/> must never be logged - it used to be, and a real run's
        /// log ended up with 195 copies of the account/host/user/private-key-file-path in one day
        /// (one per connection open, i.e. once per client in Inventory alone).
        /// </summary>
        public static string BuildLogSafeSummary(
            SnowflakeContext context)
        {
            if (context == null)
                throw new ArgumentNullException("context");

            SnowflakeConfig cfg =
                context.Config;

            return string.Format(
                "authenticator={0}; warehouse={1}; role={2}; database={3}; schema={4} " +
                "(account/host/user/private_key_file redacted - see CLAUDE.md)",
                cfg.Authenticator,
                cfg.Warehouse,
                cfg.Role,
                cfg.Database,
                cfg.Schema);
        }
    }
}