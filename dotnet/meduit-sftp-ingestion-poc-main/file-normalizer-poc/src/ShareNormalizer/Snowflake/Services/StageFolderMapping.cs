using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using Meduit.ShareNormalizer.Snowflake.Infrastructure;
using Meduit.ShareNormalizer.Snowflake.Models;

namespace Meduit.ShareNormalizer.Snowflake.Services
{
    /// <summary>
    /// Decides the CLIENT and FEED segments of a file's Landing-stage path from the AI solution
    /// app's own feed registry, CFG_ENABLE - added 2026-10-14 (notes/enableless.md), lookup rules
    /// replaced 2026-10-29.
    ///
    /// WHY: the AI app identifies a staged file's client from the stage folder (the second segment
    /// must equal CFG_CLIENT.CLIENT_ID - tasks/landing_register.sql) and its feed from the third
    /// segment and the file-name prefix (tasks/file_receive.sql, tasks/feed_resolve.sql). Both are
    /// what the user registered while onboarding, which need not be the normalized folder names.
    ///
    /// THE KEY: "client" below is FILE_BATCH_HEADER.CLIENT_ID - "&lt;SYSTEM&gt;_&lt;CLIENT&gt;", built
    /// from the normalized folder - and "enable" the enable folder. Onboarding stores that client
    /// value as CFG_CLIENT.DISPLAY_NAME, and copies it onto every CFG_ENABLE row as CLIENT_NAME
    /// (shared/processing/config/client_config.py, upsert_enable).
    ///
    /// THE RULES (the user's, 2026-10-29), on active CFG_ENABLE rows with
    /// REGISTERED_VIA_MANUAL_ENTRY = FALSE (a manually registered client is by definition not one
    /// of ours):
    ///   SCOPED_BY_FEED = TRUE  -> the row belongs to the client when CLIENT_NAME = client. Its
    ///                             CLIENT_ID is &lt;CLIENT&gt;_&lt;FEED&gt;, so CLIENT_ID cannot be compared.
    ///   SCOPED_BY_FEED = FALSE -> the row belongs to the client when CLIENT_ID = client.
    ///   Then FILE_TYPE = enable picks the feed. When no FILE_TYPE matches, the client's only feed is
    ///   used - but only when it cannot be another feed: see FeedForUnmatchedEnable.
    ///
    /// WHAT THE DATA ADDS TO THE RULES (prod CFG_ENABLE, checked 2026-10-29):
    ///  - SCOPED_BY_FEED was added by V152 with default FALSE and is only written by the NEXT
    ///    onboarding save, so 27 rows registered earlier are feed-scoped (CLIENT_ID =
    ///    CLIENT_NAME_FILE_TYPE) but still read FALSE. Those count as scoped by their shape.
    ///  - Older feed-scoped registrations carry a malformed CLIENT_NAME (e.g. MCD1_GUTHRIE_GUTHRI
    ///    with CLIENT_NAME GUTHRIE_GUTHRI), but their CLIENT_ID is exactly client_enable - that
    ///    matches too.
    ///  - 8 feeds are registered TWICE, under the plain CLIENT_ID and the feed-scoped one (MICHIGAN
    ///    ORTHOPEDIC MOCNB, RUSH COPLEY RUSHCWDL, ...) - the "maps to 2 different CLIENT_IDs" error.
    ///    The feed-scoped registration wins (user decision): it is the deliberate "keep this feed
    ///    separate" choice, made later than or alongside the plain row in every case.
    ///  - An operator who picked our enable on Step 1 and then typed another feed name keeps the
    ///    pick in CLIENT_STEP_FEED_PICK, so that matches the enable as well.
    ///  - FILE_TYPE is stored as the pipeline's feed key - the name up to the first '_' - so an
    ///    enable like RMR10_NB is registered as RMR10, and rows saved before that rule hold longer
    ///    values (PREVNWNB_PREVENTICE). Both are compared by that same key as a last resort.
    ///
    /// NOT ONBOARDED - the client has no row, or this enable is not one of its feeds - is returned
    /// with NotOnboarded set, so StageUploadService applies stageFolderMappingMissingAction
    /// (Fallback = the previous folder structure, Fail = back to the approval grid).
    ///
    /// THE MAPPING FILE (stageFolderMappingPath, CSV) is read first, so Snowflake is only asked
    /// about combinations it does not know yet - and it can be edited by hand to stage a client or
    /// feed under a different folder: change ClientId / FeedName and set Origin to MANUAL, and that
    /// row is never overwritten or refreshed. Rows learned from Snowflake (Origin DB) are re-checked
    /// after stageFolderMappingRefreshHours, and dropped when they were written under an older
    /// RuleVersion. A combination that does not resolve is never written to the file - it is asked
    /// again on the next pass, so a client onboarded later is picked up without anyone touching it.
    ///
    /// Not thread-safe by design: StageUploadService resolves every job up front, on one thread,
    /// before its parallel upload loop starts.
    /// </summary>
    internal sealed class StageFolderMapping
    {
        public const string OriginDb = "DB";
        public const string OriginManual = "MANUAL";

        // Bump whenever the lookup rules change: a DB row in the mapping file written under another
        // version is dropped on load and looked up again, so a cached answer never outlives the rule
        // that produced it (the old rule had cached ELGIN's two CLIENT_IDs). MANUAL rows are kept.
        private const string RuleVersion = "2026-10-29";

        /// <summary>The answer for one file.</summary>
        internal sealed class Target
        {
            /// <summary>Second stage-folder segment - CFG_ENABLE.CLIENT_ID. Null = not resolved.</summary>
            public string ClientId;

            /// <summary>Third stage-folder segment AND file-name prefix - CFG_ENABLE.FILE_TYPE.</summary>
            public string Feed;

            /// <summary>Where the answer came from (DB / MANUAL), for the log.</summary>
            public string Origin;

            /// <summary>Set when the file must NOT be uploaded; the text becomes its ERROR_MESSAGE.</summary>
            public string Error;

            /// <summary>
            /// True when the client is not onboarded, or this enable is not one of its feeds - the
            /// caller applies stageFolderMappingMissingAction.
            /// </summary>
            public bool NotOnboarded;

            /// <summary>Short reason for the log when the caller falls back (no instructions in it).</summary>
            public string Reason;

            /// <summary>
            /// True when CFG_ENABLE could not be read this pass and nothing is on file for the client:
            /// nothing is known either way, so the caller leaves the file approved and tries again
            /// next pass instead of staging it under a guessed folder or sending it back to the grid.
            /// </summary>
            public bool LookupFailed;
        }

        private sealed class Row
        {
            public string SourceSystem;
            public string DisplayName;
            public string EnableName;
            public string ClientId;
            public string FeedName;
            public string Origin;
            public DateTime LastRefreshedUtc;
            public string RuleVersion;
        }

        /// <summary>One active, non-manual CFG_ENABLE row read for a client.</summary>
        private sealed class Candidate
        {
            public string ClientId;
            public string ClientName;
            public string FileType;
            public string FeedPick;

            /// <summary>SCOPED_BY_FEED, or a pre-V152 row whose CLIENT_ID is CLIENT_NAME_FILE_TYPE.</summary>
            public bool Scoped;
        }

        private static readonly string[] Header =
        {
            "SourceSystem", "DisplayName", "EnableName", "ClientId", "FeedName", "Origin", "LastRefreshedUtc",
            "RuleVersion"
        };

        private readonly Config _cfg;
        private readonly Logger _log;
        private readonly ISnowflakeExecutor _executor;
        private readonly string _path;

        private readonly List<Row> _rows = new List<Row>();

        // Keys already asked about in THIS pass (hit or miss), so one pass never asks twice.
        private readonly HashSet<string> _queriedThisPass =
            new HashSet<string>(StringComparer.Ordinal);

        // CFG_ENABLE rows per client, read at most once per pass however many enables it has.
        private readonly Dictionary<string, List<Candidate>> _candidatesThisPass =
            new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);

        // Why a (client, enable) did not resolve this pass. Never written to the file.
        private readonly Dictionary<string, Target> _failuresThisPass =
            new Dictionary<string, Target>(StringComparer.Ordinal);

        // (client, enable) keys whose CFG_ENABLE query failed this pass.
        private readonly HashSet<string> _lookupFailedThisPass =
            new HashSet<string>(StringComparer.Ordinal);

        private bool _dirty;
        private int _queries;

        public StageFolderMapping(Config cfg, Logger log, ISnowflakeExecutor executor)
        {
            _cfg = cfg;
            _log = log;
            _executor = executor;

            _path =
                string.IsNullOrWhiteSpace(cfg.StageFolderMappingPath)
                    ? Path.Combine(cfg.OutputRoot ?? "", "stage-folder-mapping.csv")
                    : cfg.StageFolderMappingPath.Trim();

            Load();
        }

        public string FilePath { get { return _path; } }

        public int QueryCount { get { return _queries; } }

        /// <summary>
        /// Resolves the client/feed for one file. <paramref name="displayName"/> is
        /// FILE_BATCH_HEADER.CLIENT_ID (SYSTEM_CLIENT); <paramref name="enableName"/> is the
        /// normalized enable folder, or null/blank for an enable-less file.
        /// </summary>
        public Target Resolve(string sourceSystem, string displayName, string enableName, string fileName)
        {
            string display = Key(displayName);
            string enable = Key(enableName);

            if (display.Length == 0)
                return new Target { Error = "Cannot build the Landing stage folder: the client folder name is empty." };

            Refresh(sourceSystem, display, enable);

            List<Row> rows =
                _rows.Where(r => Key(r.DisplayName) == display && Key(r.EnableName) == enable).ToList();

            // A hand-written row always wins over anything learned from Snowflake.
            List<Row> manual =
                rows.Where(r => string.Equals(r.Origin, OriginManual, StringComparison.OrdinalIgnoreCase)).ToList();

            if (manual.Count > 0)
                rows = manual;

            List<Row> withFeed =
                rows.Where(r => !string.IsNullOrWhiteSpace(r.FeedName) &&
                                !string.IsNullOrWhiteSpace(r.ClientId)).ToList();

            if (withFeed.Count == 0)
            {
                Target failure;

                if (_failuresThisPass.TryGetValue(display + "|" + enable, out failure))
                    return failure;

                if (_lookupFailedThisPass.Contains(display + "|" + enable))
                {
                    return new Target
                    {
                        LookupFailed = true,
                        Error =
                            "The Landing stage folder for client '" + displayName + "' could not be looked up in "
                            + _cfg.CfgEnableTable + " this pass - see the log."
                    };
                }

                return NotOnboardedTarget(
                    displayName,
                    "client '" + display + "' has no CLIENT_ID / feed in " + _cfg.CfgEnableTable);
            }

            string error;
            Row chosen = ResolveFeed(withFeed, fileName, displayName, out error);

            if (chosen == null)
                return new Target { Error = error };

            // Rows for the chosen feed must agree on the client. Only a hand edit can make them
            // disagree - every DB row is written already resolved.
            List<string> clientIds =
                withFeed.Where(r => Key(r.FeedName) == Key(chosen.FeedName))
                        .Select(r => r.ClientId.Trim())
                        .Distinct(StringComparer.Ordinal)
                        .ToList();

            if (clientIds.Count != 1)
            {
                return new Target
                {
                    Error =
                        "Client '" + displayName + "' maps feed '" + chosen.FeedName.Trim() + "' to "
                        + clientIds.Count + " different CLIENT_IDs (" + string.Join(", ", clientIds)
                        + ") in " + _path + " - keep one row for it, then re-approve the file."
                };
            }

            return new Target
            {
                ClientId = chosen.ClientId.Trim(),
                Feed = chosen.FeedName.Trim(),
                Origin = chosen.Origin
            };
        }

        private Target NotOnboardedTarget(string displayName, string reason)
        {
            return new Target
            {
                NotOnboarded = true,
                Reason = reason,
                Error =
                    "Client '" + displayName + "' is not onboarded for this file: " + reason + ". Onboard it "
                    + "in the AI solution app (or add a MANUAL row to " + _path + ") and re-approve the file."
            };
        }

        /// <summary>
        /// One feed: use it. Several (an enable-less client with more than one user-defined feed):
        /// pick the one the AI app itself derives from this file's name (FeedKey - its feed-resolve
        /// key), or failing that the one feed the name STARTS with. Anything still ambiguous is
        /// refused rather than guessed, because a file staged under the wrong feed is loaded against
        /// the wrong layout.
        /// </summary>
        private static Row ResolveFeed(List<Row> rows, string fileName, string displayName, out string error)
        {
            error = null;

            List<Row> distinct =
                rows.GroupBy(r => Key(r.FeedName)).Select(g => g.First()).ToList();

            if (distinct.Count == 1)
                return distinct[0];

            string fileKey = FeedKey(fileName);
            string stem = Normalize(Path.GetFileNameWithoutExtension(fileName ?? ""));

            List<Row> byKey =
                distinct.Where(r => fileKey.Length > 0 && FeedKey(r.FeedName) == fileKey).ToList();

            if (byKey.Count == 1)
                return byKey[0];

            List<Row> byPrefix =
                distinct.Where(r =>
                {
                    string feed = Normalize(r.FeedName);
                    return feed.Length > 0 && (stem == feed || stem.StartsWith(feed + "_", StringComparison.Ordinal));
                }).ToList();

            if (byPrefix.Count == 1)
                return byPrefix[0];

            error =
                "Client '" + displayName + "' has " + distinct.Count + " feeds ("
                + string.Join(", ", distinct.Select(r => r.FeedName.Trim())) + ") and the file name '"
                + fileName + "' does not identify one of them. Add a MANUAL row for it to the stage "
                + "folder mapping file, or rename the file, then re-approve it.";

            return null;
        }

        /// <summary>
        /// The pipeline's feed key, a port of shared/processing/config/client_config.py
        /// normalize_feed_key (and tasks/feed_resolve.sql): basename, everything from the first '.'
        /// dropped, upper-cased, cut at the first '_', other punctuation made '_'. This is the value
        /// onboarding stores as CFG_ENABLE.FILE_TYPE and the one the app reads off a staged file's
        /// name. Blank stays blank (the pipeline's DELIMITED fallback is not needed for a comparison).
        /// </summary>
        internal static string FeedKey(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "";

            string s = Regex.Replace(raw, "^.*[/\\\\]", "");
            s = Regex.Replace(s, "\\..*$", "").ToUpperInvariant();

            int underscore = s.IndexOf('_');

            if (underscore >= 0)
                s = s.Substring(0, underscore);

            return Regex.Replace(s, "[^A-Z0-9_]", "_").Trim('_');
        }

        /// <summary>
        /// The pipeline's CLIENT_ID canonical form (client_config.py normalize_client_id): upper-cased,
        /// every run of other characters one '_'. FILE_BATCH_HEADER.CLIENT_ID is already in this form;
        /// a few CFG rows saved before onboarding normalized ids are not.
        /// </summary>
        private static string Normalize(string value)
        {
            return Regex.Replace((value ?? "").Trim().ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_');
        }

        private static string Key(string value)
        {
            return Regex.Replace((value ?? "").Trim(), "\\s+", " ").ToUpperInvariant();
        }

        // ------------------------------------------------------------------------------------
        // The rules
        // ------------------------------------------------------------------------------------

        /// <summary>The user's client rule: a scoped row by CLIENT_NAME, any other row by CLIENT_ID.</summary>
        private static bool BelongsToClient(Candidate c, string client)
        {
            return c.Scoped
                ? Normalize(c.ClientName) == client
                : Normalize(c.ClientId) == client;
        }

        /// <summary>
        /// A feed-scoped CLIENT_ID for exactly this client and enable (client_enable). Catches the
        /// older scoped registrations whose CLIENT_NAME is not the client at all.
        /// </summary>
        private static bool IsScopedIdFor(Candidate c, string client, string enable)
        {
            if (enable.Length == 0)
                return false;

            string id = Normalize(c.ClientId);

            return id == client + "_" + Normalize(enable) || id == client + "_" + FeedKey(enable);
        }

        /// <summary>
        /// The rows whose feed is this enable, strongest evidence first: FILE_TYPE equal to it, then
        /// the Step 1 pick equal to it (the operator picked our enable and then typed another feed
        /// name), then the same pipeline feed key on both sides.
        /// </summary>
        private static List<Candidate> MatchEnable(List<Candidate> rows, string enable)
        {
            List<Candidate> match =
                rows.Where(c => Key(c.FileType) == enable).ToList();

            if (match.Count > 0)
                return match;

            match = rows.Where(c => Key(c.FeedPick) == enable).ToList();

            if (match.Count > 0)
                return match;

            string key = FeedKey(enable);

            match = rows.Where(c => key.Length > 0 && FeedKey(c.FileType) == key).ToList();

            if (match.Count > 0)
                return match;

            // Last: the same letters and digits (2026-11-06, MCD2_ST_ELIZABETH_EPIC - enable "EPIC STE",
            // feed typed on Step 3 as EPICSTE with nothing picked on Step 1, so every file was staged
            // under the fallback MCD2_ST_ELIZABETH_EPIC_EPIC_STE / EPIC and quarantined). The Meduit MDM
            // app compares the same way (Core\Stages\EnableFolderMatch.cs); change both together.
            string loose = Loose(enable);

            return rows.Where(c => loose.Length > 0 && (Loose(c.FileType) == loose || Loose(c.FeedPick) == loose)).ToList();
        }

        /// <summary>Upper-case letters and digits only: "EPIC STE" / "EPIC_STE" / "EPICSTE" -> "EPICSTE".</summary>
        internal static string Loose(string value)
        {
            return Regex.Replace((value ?? "").ToUpperInvariant(), "[^A-Z0-9]", "");
        }

        /// <summary>
        /// When one feed has rows under more than one CLIENT_ID, the feed-scoped one wins (user
        /// decision 2026-10-29); the plain row is reported so it can be removed in onboarding. Rows
        /// that still disagree are returned as they are, and the caller refuses them.
        /// </summary>
        private List<Candidate> PreferScoped(List<Candidate> rows, string client, string enable, string display)
        {
            if (rows.Select(c => Normalize(c.ClientId)).Distinct().Count() < 2)
                return rows;

            List<Candidate> scoped =
                rows.Where(c => c.Scoped || IsScopedIdFor(c, client, enable)).ToList();

            if (scoped.Count == 0 || scoped.Select(c => Normalize(c.ClientId)).Distinct().Count() != 1)
                return rows;

            _log.Log(
                "STAGE MAPPING : WARNING - '" + display + "' feed '" + scoped[0].FileType + "' is registered under "
                + "both " + string.Join(", ", rows.Except(scoped).Select(c => c.ClientId).Distinct())
                + " and the feed-scoped " + scoped[0].ClientId + " in " + _cfg.CfgEnableTable
                + " - using the feed-scoped one. Remove the other registration in onboarding.");

            return scoped;
        }

        /// <summary>
        /// Applies the rules to one (client, enable). Returns the resolved rows (one for an enable,
        /// one per feed for an enable-less file), or none with <paramref name="failure"/> set.
        /// </summary>
        private List<Candidate> Classify(
            string client,
            string enable,
            string displayName,
            List<Candidate> candidates,
            out Target failure)
        {
            failure = null;

            List<Candidate> clientRows =
                candidates.Where(c => BelongsToClient(c, client)).ToList();

            if (enable.Length == 0)
            {
                if (clientRows.Count == 0)
                {
                    failure = NotOnboardedTarget(
                        displayName,
                        "no feed in " + _cfg.CfgEnableTable + " has CLIENT_ID (or, feed-scoped, CLIENT_NAME) '"
                        + client + "' - define the feed name for this enable-less client");

                    return new List<Candidate>();
                }

                return clientRows
                    .GroupBy(c => Key(c.FileType))
                    .SelectMany(g => PreferScoped(g.ToList(), client, enable, client))
                    .ToList();
            }

            List<Candidate> matched =
                MatchEnable(
                    candidates.Where(c => BelongsToClient(c, client) || IsScopedIdFor(c, client, enable)).ToList(),
                    enable);

            if (matched.Count > 0)
            {
                matched = PreferScoped(matched, client, enable, client + "' / '" + enable);

                List<string> ids =
                    matched.Select(c => c.ClientId.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                List<string> feeds =
                    matched.Select(c => c.FileType.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                if (ids.Count == 1 && feeds.Count == 1)
                    return new List<Candidate> { matched[0] };

                failure = new Target
                {
                    Error =
                        "Enable '" + enable + "' of client '" + displayName + "' matches " + matched.Count
                        + " feed registrations in " + _cfg.CfgEnableTable + " (CLIENT_ID " + string.Join(", ", ids)
                        + "; FILE_TYPE " + string.Join(", ", feeds) + ") - it is not safe to guess which one the "
                        + "AI app expects. Remove the extra registration in onboarding (or add a MANUAL row to "
                        + _path + "), then re-approve the file."
                };

                return new List<Candidate>();
            }

            if (clientRows.Count == 0)
            {
                failure = NotOnboardedTarget(
                    displayName,
                    "no feed in " + _cfg.CfgEnableTable + " has CLIENT_ID (or, feed-scoped, CLIENT_NAME) '"
                    + client + "'");

                return new List<Candidate>();
            }

            Candidate single = FeedForUnmatchedEnable(clientRows, client, enable);

            if (single != null)
                return new List<Candidate> { single };

            failure = NotOnboardedTarget(
                displayName,
                "enable '" + enable + "' is not one of the client's feeds in " + _cfg.CfgEnableTable + " ("
                + string.Join(", ", clientRows.Select(c => c.FileType.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
                + ")");

            return new List<Candidate>();
        }

        /// <summary>
        /// The user's rare case: no feed is named after the enable, typically because the operator
        /// typed the feed name instead of picking the enable. The client's only feed is used - but
        /// only when the client also has just ONE enable in FILE_BATCH_FOLDER (user decision
        /// 2026-10-29). With several enables the lone feed is usually a DIFFERENT enable already
        /// onboarded while this one is not: on 2026-10-29 that rule as first written would have sent
        /// ABBEVILLE's AMCRTN withdrawals into ATHENANB and McFARLAND's MCNB placements into the MCCNL
        /// cancels. Returns null when the feed cannot be used.
        /// </summary>
        private Candidate FeedForUnmatchedEnable(List<Candidate> clientRows, string client, string enable)
        {
            List<Candidate> feeds =
                clientRows.GroupBy(c => Normalize(c.ClientId) + "|" + Key(c.FileType))
                          .Select(g => g.First())
                          .ToList();

            if (feeds.Count != 1)
                return null;

            int enables;

            try
            {
                enables = CountEnables(client);
            }
            catch (Exception ex)
            {
                _log.Log("STAGE MAPPING : could not count the enables of '" + client + "' in "
                         + _cfg.FolderTable + " (" + ex.Message + ") - its only feed is not used for '"
                         + enable + "'.");

                return null;
            }

            if (enables != 1)
                return null;

            _log.Log(
                "STAGE MAPPING : '" + client + "' / '" + enable + "' - no feed is named '" + enable + "', and "
                + "the client has exactly one feed (" + feeds[0].ClientId + " / " + feeds[0].FileType + ") and one "
                + "enable, so that feed is used.");

            return feeds[0];
        }

        // ------------------------------------------------------------------------------------
        // Snowflake
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Asks Snowflake about (client, enable) when the file holds nothing for it, or only DB rows
        /// older than the refresh window. MANUAL rows are never touched. At most once per key per
        /// pass. A failed query leaves whatever the file already had in place.
        /// </summary>
        private void Refresh(string sourceSystem, string display, string enable)
        {
            string passKey = display + "|" + enable;

            if (!_queriedThisPass.Add(passKey))
                return;

            List<Row> existing =
                _rows.Where(r => Key(r.DisplayName) == display && Key(r.EnableName) == enable).ToList();

            if (existing.Any(r => string.Equals(r.Origin, OriginManual, StringComparison.OrdinalIgnoreCase)))
                return;

            bool fresh =
                existing.Count > 0 &&
                (_cfg.StageFolderMappingRefreshHours <= 0 ||
                 existing.All(r => (DateTime.UtcNow - r.LastRefreshedUtc).TotalHours < _cfg.StageFolderMappingRefreshHours));

            if (fresh)
                return;

            string client = Normalize(display);

            List<Candidate> candidates;

            try
            {
                candidates = CandidatesFor(client);
            }
            catch (Exception ex)
            {
                _lookupFailedThisPass.Add(passKey);

                _log.Log("STAGE MAPPING : could not query " + _cfg.CfgEnableTable
                         + " for '" + display + "' / '" + enable + "' : " + ex.Message
                         + (existing.Count > 0
                             ? " - keeping the mapping already on file."
                             : " - its files stay approved and are tried again next pass."));
                return;
            }

            Target failure;

            List<Candidate> resolved =
                Classify(client, enable, display, candidates, out failure);

            DateTime now = DateTime.UtcNow;

            List<Row> replacement =
                resolved.Select(c => new Row
                {
                    SourceSystem = sourceSystem ?? "",
                    DisplayName = display,
                    EnableName = enable,
                    ClientId = c.ClientId.Trim(),
                    FeedName = c.FileType.Trim(),
                    Origin = OriginDb,
                    LastRefreshedUtc = now,
                    RuleVersion = RuleVersion
                })
                .ToList();

            bool changed =
                existing.Count != replacement.Count ||
                existing.Any(e => !replacement.Any(r => r.ClientId == e.ClientId && r.FeedName == e.FeedName));

            foreach (Row r in existing)
                _rows.Remove(r);

            _rows.AddRange(replacement);
            _dirty = true;

            if (failure != null)
            {
                _failuresThisPass[passKey] = failure;

                _log.Log("STAGE MAPPING : '" + display + "' / '" + (enable.Length == 0 ? "(no enable)" : enable)
                         + "' - " + (failure.NotOnboarded ? "not onboarded: " + failure.Reason : failure.Error));
            }
            else if (changed)
            {
                _log.Log("STAGE MAPPING : '" + display + "' / '" + (enable.Length == 0 ? "(no enable)" : enable)
                         + "' -> " + string.Join("; ", replacement.Select(r => r.ClientId + " / " + r.FeedName)));
            }
        }

        /// <summary>
        /// Every active, non-manual CFG_ENABLE row that could belong to the client: CLIENT_ID equal
        /// to it or starting with it (a feed-scoped id), or CLIENT_NAME equal to it - compared in the
        /// pipeline's canonical CLIENT_ID form on both sides. The rules then run on these in code.
        /// </summary>
        private List<Candidate> CandidatesFor(string client)
        {
            List<Candidate> cached;

            if (_candidatesThisPass.TryGetValue(client, out cached))
                return cached;

            string feeds = Qualified(_cfg.CfgEnableTable);

            string canonicalId = "TRIM(REGEXP_REPLACE(UPPER(TRIM(E.CLIENT_ID)), '[^A-Z0-9]+', '_'), '_')";
            string canonicalName = "TRIM(REGEXP_REPLACE(UPPER(TRIM(E.CLIENT_NAME)), '[^A-Z0-9]+', '_'), '_')";

            string sql =
                "SELECT E.CLIENT_ID, E.CLIENT_NAME, E.FILE_TYPE, E.SCOPED_BY_FEED, E.CLIENT_STEP_FEED_PICK"
                + " FROM " + feeds + " E"
                + " WHERE COALESCE(E.IS_ACTIVE, TRUE) = TRUE"
                + " AND COALESCE(E.REGISTERED_VIA_MANUAL_ENTRY, FALSE) = FALSE"
                + " AND COALESCE(TRIM(E.CLIENT_ID), '') <> '' AND COALESCE(TRIM(E.FILE_TYPE), '') <> ''"
                + " AND (" + canonicalId + " = " + Sql(client)
                + " OR STARTSWITH(" + canonicalId + ", " + Sql(client + "_") + ")"
                + " OR " + canonicalName + " = " + Sql(client) + ")";

            List<Candidate> rows = new List<Candidate>();

            foreach (string[] r in Run(sql))
            {
                Candidate c = new Candidate
                {
                    ClientId = r.Length > 0 ? (r[0] ?? "").Trim() : "",
                    ClientName = r.Length > 1 ? (r[1] ?? "").Trim() : "",
                    FileType = r.Length > 2 ? (r[2] ?? "").Trim() : "",
                    FeedPick = r.Length > 4 ? (r[4] ?? "").Trim() : ""
                };

                bool flag;
                bool scopedFlag = r.Length > 3 && bool.TryParse((r[3] ?? "").Trim(), out flag) && flag;

                // SCOPED_BY_FEED is FALSE on every row saved before V152 added it, feed-scoped or not,
                // so the shape the scoped CLIENT_ID is built with counts as well.
                c.Scoped =
                    scopedFlag ||
                    (Normalize(c.ClientName).Length > 0 &&
                     Normalize(c.ClientId) == Normalize(c.ClientName) + "_" + Normalize(c.FileType));

                rows.Add(c);
            }

            _candidatesThisPass[client] = rows;

            return rows;
        }

        /// <summary>How many distinct enables the client has in FILE_BATCH_FOLDER (enable-less folders not counted).</summary>
        private int CountEnables(string client)
        {
            string sql =
                "SELECT COUNT(DISTINCT UPPER(TRIM(F.FEED_NAME))) FROM " + Qualified(_cfg.FolderTable) + " F"
                + " INNER JOIN " + Qualified(_cfg.HeaderTable) + " H ON H.HEADER_ID = F.HEADER_ID"
                + " WHERE F.FOLDER_LEVEL = " + Sql(FolderLevels.Enable)
                + " AND COALESCE(TRIM(F.FEED_NAME), '') <> ''"
                + " AND UPPER(TRIM(H.CLIENT_ID)) = " + Sql(client);

            List<string[]> rows = Run(sql);

            int count;

            if (rows.Count == 0 || rows[0].Length == 0 ||
                !int.TryParse(rows[0][0], NumberStyles.Integer, CultureInfo.InvariantCulture, out count))
            {
                throw new InvalidOperationException("no count returned");
            }

            return count;
        }

        private List<string[]> Run(string sql)
        {
            _queries++;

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

        // ------------------------------------------------------------------------------------
        // File
        // ------------------------------------------------------------------------------------

        private void Load()
        {
            try
            {
                if (!File.Exists(_path))
                    return;

                string[] lines;

                using (FileStream fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (StreamReader reader = new StreamReader(fs))
                {
                    lines = reader.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                }

                int outdated = 0;

                for (int i = 1; i < lines.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(lines[i]))
                        continue;

                    string[] c = NormalizedSourceRegistry.SplitCsvLine(lines[i]);

                    if (c.Length < 5)
                        continue;

                    DateTime refreshed;

                    if (c.Length < 7 ||
                        !DateTime.TryParse(c[6], CultureInfo.InvariantCulture,
                                           DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                                           out refreshed))
                    {
                        refreshed = DateTime.MinValue;
                    }

                    string origin = c.Length > 5 && !string.IsNullOrWhiteSpace(c[5]) ? c[5].Trim() : OriginManual;

                    string version = c.Length > 7 ? c[7].Trim() : "";

                    // Learned under another rule - look it up again rather than trust it.
                    if (!string.Equals(origin, OriginManual, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(version, RuleVersion, StringComparison.Ordinal))
                    {
                        outdated++;
                        continue;
                    }

                    _rows.Add(new Row
                    {
                        SourceSystem = c[0].Trim(),
                        DisplayName = c[1].Trim(),
                        EnableName = c[2].Trim(),
                        ClientId = c[3].Trim(),
                        FeedName = c[4].Trim(),
                        Origin = origin,
                        LastRefreshedUtc = refreshed,
                        RuleVersion = version
                    });
                }

                if (outdated > 0)
                    _dirty = true;

                _log.Log("STAGE MAPPING : " + _rows.Count + " client/feed mapping row(s) loaded from " + _path
                         + (outdated > 0
                             ? " (" + outdated + " row(s) learned under an older lookup rule dropped - looked up again)"
                             : ""));
            }
            catch (Exception ex)
            {
                _log.Log("STAGE MAPPING : could not read " + _path + " (" + ex.Message
                         + ") - every client is looked up in Snowflake this pass.");
            }
        }

        /// <summary>Rewrites the file when this pass learned anything. Atomic; a failure only costs a re-query next pass.</summary>
        public void Save()
        {
            if (!_dirty)
                return;

            try
            {
                string folder = Path.GetDirectoryName(_path);

                if (!string.IsNullOrWhiteSpace(folder))
                    Directory.CreateDirectory(folder);

                StringBuilder sb = new StringBuilder();

                sb.AppendLine(string.Join(",", Header));

                foreach (Row r in _rows
                    .OrderBy(x => x.SourceSystem, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.EnableName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.FeedName, StringComparer.OrdinalIgnoreCase))
                {
                    sb.Append(Csv(r.SourceSystem)).Append(',');
                    sb.Append(Csv(r.DisplayName)).Append(',');
                    sb.Append(Csv(r.EnableName)).Append(',');
                    sb.Append(Csv(r.ClientId)).Append(',');
                    sb.Append(Csv(r.FeedName)).Append(',');
                    sb.Append(Csv(r.Origin)).Append(',');
                    sb.Append(r.LastRefreshedUtc == DateTime.MinValue
                        ? ""
                        : r.LastRefreshedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    sb.Append(',');
                    sb.Append(Csv(r.RuleVersion));
                    sb.AppendLine();
                }

                string temp = _path + ".saving_" + Guid.NewGuid().ToString("N");

                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));

                if (File.Exists(_path))
                    File.Delete(_path);

                File.Move(temp, _path);

                _dirty = false;
            }
            catch (Exception ex)
            {
                _log.Log("STAGE MAPPING : could not save " + _path + " (" + ex.Message
                         + ") - it may be open in Excel. The mappings are still used this pass and "
                         + "will be looked up again next pass.");
            }
        }

        private static string Csv(string value)
        {
            value = value ?? "";

            if (value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0)
                return value;

            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
