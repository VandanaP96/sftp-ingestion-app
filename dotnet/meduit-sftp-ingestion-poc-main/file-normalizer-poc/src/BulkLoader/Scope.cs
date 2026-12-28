using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Meduit.ShareNormalizer;

namespace Meduit.BulkLoader
{
    /// <summary>
    /// Which clients / feeds a run covers: ALL, or the rows of an Excel (.xlsx) or CSV file with a client column ('Client ID'
    /// or CLIENT_ID) and an optional feed column ('Enable', FEED_NAME, Feed or FILE_TYPE - the pipeline's FILE_TYPE). A row
    /// with an empty feed covers every feed of that client; a row with a feed covers that feed only.
    /// </summary>
    internal sealed class Scope
    {
        private readonly Dictionary<string, HashSet<string>> _byClient =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Accepted names of the client column, and of the optional feed column (empty cell = every feed).</summary>
        internal static readonly string[] ClientHeaders = { "Client ID", "CLIENT_ID", "ClientId" };
        internal static readonly string[] FeedHeaders = { "Enable", "FEED_NAME", "Feed", "FILE_TYPE", "Enable Name" };

        public bool All { get; private set; }

        /// <summary>The scope file's columns that were read (for the log).</summary>
        public string ClientColumn { get; private set; } = "";
        public string FeedColumn { get; private set; } = "";

        /// <summary>Client-feed pairs the scope file names (a client with every feed counts once).</summary>
        public int PairCount { get { return _byClient.Values.Sum(v => v.Contains("*") ? 1 : v.Count); } }

        public int ClientCount { get { return _byClient.Count; } }

        private string _label = "";

        public string Describe()
        {
            return All ? "ALL clients" : _label.Length > 0 ? _label : _byClient.Count + " client(s) from the scope file";
        }

        /// <summary>A scope of these clients, every feed (bulkScope=ALL resolved to the eligible clients).</summary>
        public static Scope FromClients(IEnumerable<string> clients, string label)
        {
            Scope s = new Scope { _label = label };
            foreach (string c in clients)
            {
                s._byClient[c] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "*" };
            }

            return s;
        }

        public static Scope Load(string scope)
        {
            Scope s = new Scope();
            if (string.Equals(scope, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                s.All = true;
                return s;
            }

            if (!File.Exists(scope))
            {
                throw new FileNotFoundException("bulkScope file not found: " + scope);
            }

            List<string[]> rows = scope.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
                ? XlsxReader.Read(scope).First().Rows
                : ReadCsv(scope);
            if (rows.Count == 0)
            {
                throw new InvalidOperationException("The scope file is empty: " + scope);
            }

            // The header is matched ignoring case, spaces, '_' and '-': 'Client ID', 'CLIENT_ID' and 'ClientId' are one
            // column. 2026-12-15: the DQ-free report named it CLIENT_ID and the load stopped before planning anything.
            string[] header = rows[0].Select(h => (h ?? "").Trim()).ToArray();
            int ci = Column(header, ClientHeaders);
            int ei = Column(header, FeedHeaders);
            if (ci < 0)
            {
                throw new InvalidOperationException("The scope file has no client column (" + string.Join(", ", ClientHeaders) +
                                                    "; case, spaces and '_' ignored). Its columns are: " + string.Join(", ", header) + ". File: " + scope);
            }

            s.ClientColumn = header[ci];
            s.FeedColumn = ei >= 0 ? header[ei] : "";

            foreach (string[] r in rows.Skip(1))
            {
                string client = ci < r.Length ? (r[ci] ?? "").Trim() : "";
                if (client.Length == 0)
                {
                    continue;
                }

                string enable = ei >= 0 && ei < r.Length ? (r[ei] ?? "").Trim() : "";
                HashSet<string> enables;
                if (!s._byClient.TryGetValue(client, out enables))
                {
                    enables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    s._byClient[client] = enables;
                }

                // an empty Enable means every feed of the client; it wins over any named enable on another row
                enables.Add(enable.Length == 0 ? "*" : enable);
            }

            return s;
        }

        /// <summary>One line per client the scope file names, with the feeds it covers.</summary>
        public IEnumerable<string> Lines()
        {
            return _byClient.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv =>
                kv.Key + " - " + (kv.Value.Contains("*") ? "every feed" : "feed(s) " + string.Join(", ", kv.Value.OrderBy(e => e, StringComparer.OrdinalIgnoreCase))));
        }

        /// <summary>True when the file's client (and feed) is in scope.</summary>
        public bool Covers(string clientId, string feed)
        {
            if (All)
            {
                return true;
            }

            HashSet<string> enables;
            return _byClient.TryGetValue(clientId ?? "", out enables) && (enables.Contains("*") || enables.Contains(feed ?? ""));
        }

        /// <summary>Scope rows that matched no file in File Intake (a typo, or a client or feed with no files): a client named
        /// with every feed when no file of the client was seen, a named feed when no file of that client-feed was seen.</summary>
        public IEnumerable<string> Unmatched(IEnumerable<KeyValuePair<string, string>> seen)
        {
            HashSet<string> clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> pairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> cf in seen)
            {
                clients.Add(cf.Key ?? "");
                pairs.Add((cf.Key ?? "") + "|" + (cf.Value ?? ""));
            }

            foreach (KeyValuePair<string, HashSet<string>> kv in _byClient.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kv.Value.Contains("*"))
                {
                    if (!clients.Contains(kv.Key))
                    {
                        yield return kv.Key;
                    }

                    continue;
                }

                foreach (string feed in kv.Value.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    if (!pairs.Contains(kv.Key + "|" + feed))
                    {
                        yield return kv.Key + " (feed " + feed + ")";
                    }
                }
            }
        }

        /// <summary>Index of the first header equal to one of the names, ignoring case, spaces, '_' and '-'; -1 if none.</summary>
        internal static int Column(string[] header, IEnumerable<string> names)
        {
            foreach (string n in names)
            {
                int i = Array.FindIndex(header, h => Key(h) == Key(n));
                if (i >= 0)
                {
                    return i;
                }
            }

            return -1;
        }

        private static string Key(string h)
        {
            return new string((h ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        }

        private static List<string[]> ReadCsv(string path)
        {
            List<string[]> rows = new List<string[]>();
            using (StreamReader r = new StreamReader(path))
            {
                string text = r.ReadToEnd();
                List<string> field = new List<string>();
                System.Text.StringBuilder cur = new System.Text.StringBuilder();
                bool quoted = false;
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (quoted)
                    {
                        if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                        {
                            cur.Append('"');
                            i++;
                        }
                        else if (c == '"')
                        {
                            quoted = false;
                        }
                        else
                        {
                            cur.Append(c);
                        }
                    }
                    else if (c == '"')
                    {
                        quoted = true;
                    }
                    else if (c == ',')
                    {
                        field.Add(cur.ToString());
                        cur.Clear();
                    }
                    else if (c == '\n' || c == '\r')
                    {
                        if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        {
                            i++;
                        }

                        field.Add(cur.ToString());
                        cur.Clear();
                        if (field.Any(f => f.Length > 0))
                        {
                            rows.Add(field.ToArray());
                        }

                        field = new List<string>();
                    }
                    else
                    {
                        cur.Append(c);
                    }
                }

                field.Add(cur.ToString());
                if (field.Any(f => f.Length > 0))
                {
                    rows.Add(field.ToArray());
                }
            }

            return rows;
        }
    }
}
