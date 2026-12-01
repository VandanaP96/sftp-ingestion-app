using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;

using Newtonsoft.Json.Linq;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// File name pattern routes - added 2026-11-03 (user request, MCD2 MANKATO CLINIC).
    ///
    /// WHY: one normalized client can send two file layouts under the same enable (MANKATO CLINIC
    /// sends "RMP PM Placements MMDDYY-MMDDYY (DETAIL).xlsx" and "... (export custom).xlsx" every
    /// week). Each layout needs its own staging table, so the client was onboarded twice
    /// (MCD2_MANKATO_CLINIC_A and _B, both CLIENT_NAME MCD2_MANKATO_CLINIC, FILE_TYPE MANNB).
    /// StageFolderMapping cannot tell from (client, enable) which of the two a file is for - it
    /// matched neither and staged under MCD2/MCD2_MANKATO_CLINIC, which the AI app quarantines as
    /// UNKNOWN_CLIENT_FOLDER.
    ///
    /// THE ROUTE: in the Meduit MDM desktop app (File Intake > File review > File patterns) an SME
    /// sends a file name pattern to one of the clients the enable is registered under. It is kept
    /// in CFG_SYSTEM_CONFIG, one row per pattern:
    ///   CONFIG_KEY   intake_route:&lt;FILE_BATCH_HEADER.CLIENT_ID&gt;:&lt;ENABLE&gt;:&lt;hash&gt;
    ///   CONFIG_VALUE {"pattern": "RMP PM Placements ######-###### (DETAIL).xlsx",
    ///                 "targets": [{"client_id": "MCD2_MANKATO_CLINIC_A", "feed": "MANNB"}],
    ///                 "keep_default": false}
    /// A file whose name has the pattern is staged under every target (the first one is recorded
    /// as its STAGE_PATH, the others are logged as STAGE_COPY activity rows). keep_default = the
    /// file ALSO goes where StageFolderMapping puts it without a route (a "Copy" made before any
    /// other route), and that folder is the recorded one.
    ///
    /// THE PATTERN: the file name with its spaces collapsed, a trailing copy suffix " (2)" dropped
    /// and every digit made '#'; files match on that, ignoring case and how many digits a number
    /// has. Key() below MUST stay identical to the desktop app's Core\Stages\IntakeRoutes.cs
    /// FilePattern.Key - both sides compute it.
    ///
    /// Read once per pass (one query for every route, one for the target registrations). Not
    /// thread-safe by design: like StageFolderMapping it runs in PrepareTargets, before the
    /// parallel upload loop.
    /// </summary>
    internal sealed class IntakeRoutes
    {
        internal const string ConfigTable = "CFG_SYSTEM_CONFIG";

        internal const string KeyPrefix = "intake_route:";

        /// <summary>One client a pattern's files are staged under.</summary>
        internal sealed class RouteTarget
        {
            public string ClientId;
            public string Feed;
        }

        /// <summary>One stored route.</summary>
        internal sealed class Route
        {
            public string ConfigKey;
            public string Client;
            public string Enable;
            public string Pattern;
            public string PatternKey;
            public List<RouteTarget> Targets;
            public bool KeepDefault;
        }

        private readonly Config _cfg;
        private readonly Logger _log;
        private readonly ISnowflakeExecutor _executor;

        private List<Route> _routes;
        private string _readError;

        // "CLIENT_ID|FEED" of every active CFG_ENABLE row a route names, read once per pass.
        private HashSet<string> _registered;

        public IntakeRoutes(Config cfg, Logger log, ISnowflakeExecutor executor)
        {
            _cfg = cfg;
            _log = log;
            _executor = executor;
        }

        /// <summary>
        /// The route a file follows, or null. <paramref name="error"/> is set when the routes could
        /// not be read this pass (the caller postpones the file rather than guess its folder) or the
        /// route names a client that is no longer an active registration of that feed (the caller
        /// sends the file back to the approval grid with the reason).
        /// </summary>
        public Route Find(string displayName, string enable, string fileName, out string error, out bool lookupFailed)
        {
            error = null;
            lookupFailed = false;

            EnsureLoaded();

            if (_readError != null)
            {
                lookupFailed = true;
                error = "The file name pattern routes could not be read from " + ConfigTable + " this pass ("
                        + _readError + ").";
                return null;
            }

            string client = Upper(displayName);
            string feed = Upper(enable);
            string key = Key(fileName);

            Route route =
                _routes.FirstOrDefault(r => r.Client == client && r.Enable == feed && r.PatternKey == key);

            if (route == null)
                return null;

            List<string> stale =
                route.Targets.Where(t => !_registered.Contains(Upper(t.ClientId) + "|" + Upper(t.Feed)))
                             .Select(t => t.ClientId + " / " + t.Feed)
                             .ToList();

            if (stale.Count > 0)
            {
                error = "The file name pattern route for '" + route.Pattern + "' sends it to " + string.Join(", ", stale)
                        + ", which is not an active feed registration in " + _cfg.CfgEnableTable
                        + " any more. Change the route in Meduit MDM (File Intake > File patterns), then re-approve the file.";
                return null;
            }

            return route;
        }

        public int Count
        {
            get
            {
                EnsureLoaded();
                return _routes == null ? 0 : _routes.Count;
            }
        }

        // ------------------------------------------------------------------------------------
        // The pattern (keep identical to the desktop app's FilePattern)
        // ------------------------------------------------------------------------------------

        /// <summary>"RMP PM Placements ######-###### (DETAIL).xlsx" from any file of the pattern.</summary>
        internal static string Of(string fileName)
        {
            string name = Regex.Replace(fileName ?? "", "\\s+", " ").Trim();

            string stem = name;
            string ext = "";
            int dot = name.LastIndexOf('.');

            if (dot > 0 && dot >= name.Length - 6 && name.Substring(dot + 1).All(char.IsLetterOrDigit))
            {
                stem = name.Substring(0, dot).TrimEnd();
                ext = name.Substring(dot);
            }

            stem = Regex.Replace(stem, "\\s*\\(\\d+\\)$", "");

            return Regex.Replace(stem, "\\d+", m => new string('#', m.Length)) + ext;
        }

        /// <summary>What every file of one pattern shares: upper case, each run of '#' one '#'.</summary>
        internal static string Key(string fileNameOrPattern)
        {
            return Regex.Replace(Of(fileNameOrPattern), "#+", "#").ToUpperInvariant();
        }

        // ------------------------------------------------------------------------------------
        // Snowflake
        // ------------------------------------------------------------------------------------

        private void EnsureLoaded()
        {
            if (_routes != null || _readError != null)
                return;

            try
            {
                _routes = ReadRoutes();
                _registered = _routes.Count == 0 ? new HashSet<string>(StringComparer.Ordinal) : ReadRegistrations(_routes);

                if (_routes.Count > 0)
                {
                    _log.Log("ROUTES : " + _routes.Count + " file name pattern route(s) read from " + ConfigTable + ".");
                }
            }
            catch (Exception ex)
            {
                _routes = new List<Route>();
                _registered = new HashSet<string>(StringComparer.Ordinal);
                _readError = ex.Message;

                _log.Log("ROUTES : could not read the file name pattern routes from " + ConfigTable + " (" + ex.Message
                         + ") - approved files stay approved and are tried again next pass.");
            }
        }

        private List<Route> ReadRoutes()
        {
            string sql =
                "SELECT CONFIG_KEY, CONFIG_VALUE FROM " + Qualified(ConfigTable)
                + " WHERE STARTSWITH(CONFIG_KEY, " + Sql(KeyPrefix) + ")";

            List<Route> routes = new List<Route>();

            foreach (string[] r in Run(sql))
            {
                Route route = Parse(r.Length > 0 ? r[0] : null, r.Length > 1 ? r[1] : null);

                if (route != null)
                    routes.Add(route);
            }

            return routes;
        }

        /// <summary>A route row, or null when it is not one (an unreadable value is skipped, never guessed at).</summary>
        internal static Route Parse(string configKey, string value)
        {
            if (string.IsNullOrWhiteSpace(configKey) || !configKey.StartsWith(KeyPrefix, StringComparison.Ordinal))
                return null;

            // intake_route:<CLIENT>:<ENABLE>:<hash>
            string[] parts = configKey.Substring(KeyPrefix.Length).Split(':');

            if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0)
                return null;

            try
            {
                JObject o = JObject.Parse(value ?? "");

                string pattern = (string)o["pattern"];

                if (string.IsNullOrWhiteSpace(pattern))
                    return null;

                List<RouteTarget> targets = new List<RouteTarget>();

                JArray list = o["targets"] as JArray;

                if (list != null)
                {
                    foreach (JToken t in list)
                    {
                        string id = ((string)t["client_id"] ?? "").Trim();
                        string feed = ((string)t["feed"] ?? "").Trim();

                        if (id.Length > 0 && feed.Length > 0 &&
                            !targets.Any(x => string.Equals(x.ClientId, id, StringComparison.OrdinalIgnoreCase)))
                        {
                            targets.Add(new RouteTarget { ClientId = id, Feed = feed });
                        }
                    }
                }

                if (targets.Count == 0)
                    return null;

                JToken keep = o["keep_default"];

                return new Route
                {
                    ConfigKey = configKey,
                    Client = Upper(parts[0]),
                    Enable = Upper(parts[1]),
                    Pattern = pattern.Trim(),
                    PatternKey = Key(pattern),
                    Targets = targets,
                    KeepDefault = keep != null && keep.Type == JTokenType.Boolean && (bool)keep
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>"CLIENT_ID|FEED" of the active, non-manual CFG_ENABLE rows the routes name.</summary>
        private HashSet<string> ReadRegistrations(List<Route> routes)
        {
            List<string> ids =
                routes.SelectMany(r => r.Targets).Select(t => Upper(t.ClientId)).Distinct(StringComparer.Ordinal).ToList();

            string sql =
                "SELECT UPPER(TRIM(E.CLIENT_ID)), UPPER(TRIM(E.FILE_TYPE)) FROM " + Qualified(_cfg.CfgEnableTable) + " E"
                + " WHERE COALESCE(E.IS_ACTIVE, TRUE) = TRUE AND COALESCE(E.REGISTERED_VIA_MANUAL_ENTRY, FALSE) = FALSE"
                + " AND UPPER(TRIM(E.CLIENT_ID)) IN (" + string.Join(", ", ids.Select(Sql)) + ")";

            HashSet<string> registered = new HashSet<string>(StringComparer.Ordinal);

            foreach (string[] r in Run(sql))
            {
                if (r.Length > 1)
                    registered.Add((r[0] ?? "").Trim() + "|" + (r[1] ?? "").Trim());
            }

            return registered;
        }

        private List<string[]> Run(string sql)
        {
            // The executor is shared with this service's repositories, which all serialize on it.
            lock (_executor)
            {
                return _executor.ExecuteQueryRows(sql) ?? new List<string[]>();
            }
        }

        private string Qualified(string table)
        {
            string t = (table ?? "").Trim();

            if (t.IndexOf('.') >= 0 ||
                string.IsNullOrWhiteSpace(_cfg.SnowflakeDatabase) ||
                string.IsNullOrWhiteSpace(_cfg.SnowflakeSchema))
            {
                return t;
            }

            return _cfg.SnowflakeDatabase + "." + _cfg.SnowflakeSchema + "." + t;
        }

        private static string Sql(string value)
        {
            return "'" + (value ?? "").Replace("\\", "\\\\").Replace("'", "''") + "'";
        }

        private static string Upper(string value)
        {
            return (value ?? "").Trim().ToUpperInvariant();
        }
    }
}
