using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// The client password list (Password_Encrypt_Clients.csv, 2026-12-15): which clients send
    /// password-protected files and the password(s) that open them. Columns are found by name
    /// (Source System, Client Name, Enable, Password, Notes), so their order does not matter.
    ///
    /// The Notes column is read too (see <see cref="NoteRules"/>): an instruction such as "if it doesn't
    /// work use the password in lowercase" adds that form of the password, tried right after the
    /// password as written. Every password is also tried in lower and upper case regardless.
    ///
    /// Each row is matched to the FILE_LIST.xlsx client(s) it describes, in the same system:
    ///   1. the client name, ignoring case, spacing and punctuation; else
    ///   2. the row's enable is one of the client's enables ("MBSNB A" counts for enable MBSNB); else
    ///   3. every word of the shorter name appears in the longer one ("Tulane" -> "TULANE ...").
    /// A wrong password is harmless (the file's own verifier rejects it), so a row that matches more
    /// than one client only costs a few extra tries. Every row's match is logged; passwords never are.
    /// </summary>
    internal sealed class PasswordClients
    {
        private sealed class Row
        {
            public int Line;
            public string System;
            public string Client;
            public string Enable;
            public string Password;
            public string Notes = "";
            public List<string> Passwords = new List<string>();   // Password first, then the Notes forms
            public List<string> MatchedClients = new List<string>();
        }

        /// <summary>The list loaded for this run (set by Program; null = no password removal).</summary>
        public static PasswordClients Current;

        private readonly List<Row> _rows = new List<Row>();

        // key: SYSTEM|NORMALIZED CLIENT
        private readonly Dictionary<string, List<Row>> _byClient =
            new Dictionary<string, List<Row>>(StringComparer.OrdinalIgnoreCase);

        private readonly List<KeyValuePair<string, string>> _clients = new List<KeyValuePair<string, string>>();

        public string Path { get; private set; }

        /// <summary>TruthFiles.Stamp of the list as loaded ("length:ticks"); a save changes it.</summary>
        public string Stamp { get; private set; }

        /// <summary>True when the list file was found and read.</summary>
        public bool Loaded { get { return Stamp != null; } }
        public int RowCount { get { return _rows.Count; } }
        public int ClientCount { get { return _clients.Count; } }

        /// <summary>(system, workbook client name) of every client that has at least one password.</summary>
        public IList<KeyValuePair<string, string>> Clients { get { return _clients; } }

        public static PasswordClients Empty()
        {
            return new PasswordClients();
        }

        /// <summary>
        /// Reloads the list when it was saved since it was last read (2026-12-24) - called at the start of
        /// every pass, so a loop-mode process picks up a new row without a restart. A list that could not
        /// be read last time is tried again.
        /// </summary>
        public static void ReloadIfChanged(Config cfg, FileListCatalog catalog, Logger log)
        {
            if (cfg == null || !cfg.PasswordRemovalEnabled || catalog == null) return;

            string path = cfg.ResolvePasswordClientsPath();
            PasswordClients cur = Current;
            string stamp = TruthFiles.Stamp(path);

            if (cur != null && string.Equals(cur.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                if (cur.Loaded && cur.Stamp == stamp) return;
                if (!cur.Loaded && stamp == "missing") return;
            }

            if (cur != null)
                log.Log("PASSWORD LIST : " + path + " was saved since it was last read - reloading it.");

            Current = Load(path, catalog, log);
        }

        public static PasswordClients Load(string path, FileListCatalog catalog, Logger log)
        {
            PasswordClients pc = new PasswordClients { Path = path };

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(LongPath.ToLongPathSafe(path)))
            {
                log.Log("PASSWORD LIST : not found (" + path + ") - no password removal this run.");
                return pc;
            }

            List<string[]> table;
            try
            {
                // Shared read + UTF-8/ANSI detection (2026-12-24): the list is usually still open in Excel.
                table = ReadCsv(TruthFiles.DecodeText(TruthFiles.ReadAllBytesShared(path)));
                pc.Stamp = TruthFiles.Stamp(path);
            }
            catch (Exception ex)
            {
                log.Log("WARNING : PASSWORD LIST could not be read (" + path + ") : " + ex.Message);
                return pc;
            }

            int headerAt = -1, cSys = -1, cClient = -1, cEnable = -1, cPw = -1, cNotes = -1;
            for (int i = 0; i < table.Count && headerAt < 0; i++)
            {
                string[] h = table[i];
                for (int c = 0; c < h.Length; c++)
                {
                    string n = (h[c] ?? "").Trim().ToLowerInvariant();
                    if (cPw < 0 && n.Contains("password")) cPw = c;
                    else if (cSys < 0 && n.Contains("system")) cSys = c;
                    else if (cClient < 0 && n.Contains("client")) cClient = c;
                    else if (cEnable < 0 && n.Contains("enable")) cEnable = c;
                    else if (cNotes < 0 && (n.Contains("note") || n.Contains("instruction") || n.Contains("comment") || n.Contains("remark"))) cNotes = c;
                }
                if (cPw >= 0 && cClient >= 0) headerAt = i;
                else { cSys = cClient = cEnable = cPw = cNotes = -1; }
            }

            if (headerAt < 0)
            {
                log.Log("WARNING : PASSWORD LIST has no 'Client Name' + 'Password' header row (" + path + ") - ignored.");
                return pc;
            }

            for (int i = headerAt + 1; i < table.Count; i++)
            {
                string[] r = table[i];
                Func<int, string> at = c => c >= 0 && c < r.Length ? (r[c] ?? "").Trim() : "";
                Row row = new Row { Line = i + 1, System = at(cSys), Client = at(cClient), Enable = at(cEnable), Password = c0(r, cPw), Notes = at(cNotes) };
                if (row.Password.Length == 0 || (row.Client.Length == 0 && row.Enable.Length == 0)) continue;

                List<string> applied;
                row.Passwords = NoteRules.Passwords(row.Password, row.Notes, out applied);
                if (row.Notes.Length > 0)
                {
                    // The note's text is never logged - it may itself hold a password.
                    log.Log(applied.Count > 0
                        ? "PASSWORD LIST : line " + row.Line + " Notes applied - " + string.Join(", ", applied)
                          + " (" + (row.Passwords.Count - 1) + " extra password form(s), tried after the Password column)."
                        : "WARNING : PASSWORD LIST line " + row.Line + " has a Notes instruction this build does not understand - only the "
                          + "Password column is used (also tried in lower / upper case). " + NoteRules.Supported);
                }
                pc._rows.Add(row);
            }

            List<FileListCatalog.CatalogClient> clients = catalog != null ? catalog.EnumerateClients() : new List<FileListCatalog.CatalogClient>();

            foreach (Row row in pc._rows)
            {
                List<FileListCatalog.CatalogClient> scope = clients
                    .Where(c => row.System.Length == 0 || string.Equals(c.System, row.System, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                List<FileListCatalog.CatalogClient> hits = scope.Where(c => SameName(row.Client, c.Client)).ToList();

                if (hits.Count == 0 && row.Enable.Length > 0)
                    hits = scope.Where(c => c.Enables.Any(e => EnableMatches(row.Enable, e))).ToList();

                if (hits.Count == 0 && row.Client.Length > 0)
                    hits = scope.Where(c => WordsContained(row.Client, c.Client)).ToList();

                foreach (FileListCatalog.CatalogClient c in hits)
                {
                    string key = Key(c.System, c.Client);
                    List<Row> list;
                    if (!pc._byClient.TryGetValue(key, out list))
                    {
                        list = new List<Row>();
                        pc._byClient[key] = list;
                        pc._clients.Add(new KeyValuePair<string, string>(c.System, c.Client));
                    }
                    if (!list.Contains(row)) list.Add(row);
                    row.MatchedClients.Add(c.System + " | " + c.Client);
                }

                string label = (row.System.Length > 0 ? row.System : "(any system)") + " | " + row.Client + (row.Enable.Length > 0 ? " | " + row.Enable : "");
                log.Log(row.MatchedClients.Count > 0
                    ? "PASSWORD LIST : line " + row.Line + " " + label + " -> " + string.Join("; ", row.MatchedClients)
                    : "WARNING : PASSWORD LIST line " + row.Line + " " + label + " matches no FILE_LIST.xlsx client - its password is not used. Check the client name / enable.");
            }

            log.Log("PASSWORD LIST : " + pc._rows.Count + " row(s) from " + path + " -> " + pc._clients.Count + " FILE_LIST client(s) have a password.");
            return pc;
        }

        private static string c0(string[] r, int c)
        {
            // A password is used exactly as written, except for spaces around it (from CSV editing).
            return c >= 0 && c < r.Length ? (r[c] ?? "").Trim() : "";
        }

        public bool HasClient(string system, string client)
        {
            return _byClient.ContainsKey(Key(system, client));
        }

        /// <summary>
        /// The passwords to try for a file of this client and enable: rows for this enable first, then
        /// rows without an enable, then the client's other rows.
        /// </summary>
        public List<string> PasswordsFor(string system, string client, string enable)
        {
            List<string> result = new List<string>();
            List<Row> rows;
            if (!_byClient.TryGetValue(Key(system, client), out rows)) return result;

            IEnumerable<Row> ordered = rows
                .OrderBy(r => !string.IsNullOrEmpty(enable) && r.Enable.Length > 0 && EnableMatches(r.Enable, enable) ? 0 : r.Enable.Length == 0 ? 1 : 2);

            foreach (Row r in ordered)
                foreach (string pw in r.Passwords)
                    if (!result.Contains(pw)) result.Add(pw);

            return result;
        }

        // ------------------------------------------------------------------------------------

        private static string Key(string system, string client)
        {
            return (system ?? "").Trim().ToUpperInvariant() + "|" + Compact(client);
        }

        private static string Norm(string s)
        {
            return string.Join(" ", (s ?? "").ToUpperInvariant().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries));
        }

        private static string Compact(string s)
        {
            return new string((s ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        }

        private static bool SameName(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return Norm(a) == Norm(b) || Compact(a) == Compact(b);
        }

        public static bool EnableMatches(string listed, string enable)
        {
            string a = Norm(listed), b = Norm(enable);
            if (a.Length == 0 || b.Length == 0) return false;
            return a == b || a.StartsWith(b + " ") || b.StartsWith(a + " ") || Compact(a) == Compact(b);
        }

        private static List<string> Words(string s)
        {
            return new string((s ?? "").ToUpperInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ').ToArray())
                .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length >= 2 && w.All(char.IsLetter))
                .Distinct()
                .ToList();
        }

        private static bool WordsContained(string a, string b)
        {
            List<string> wa = Words(a), wb = Words(b);
            if (wa.Count == 0 || wb.Count == 0) return false;
            List<string> small = wa.Count <= wb.Count ? wa : wb, large = wa.Count <= wb.Count ? wb : wa;
            if (small.Count == 1 && small[0].Length < 4) return false;
            return small.All(large.Contains);
        }

        /// <summary>RFC 4180 CSV: quoted fields, doubled quotes, line breaks inside quotes.</summary>
        private static List<string[]> ReadCsv(string text)
        {
            List<string[]> rows = new List<string[]>();
            List<string> cur = new List<string>();
            StringBuilder field = new StringBuilder();
            bool quoted = false;

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                        else quoted = false;
                    }
                    else field.Append(ch);
                    continue;
                }

                if (ch == '"' && field.Length == 0) quoted = true;
                else if (ch == ',') { cur.Add(field.ToString()); field.Clear(); }
                else if (ch == '\r') { }
                else if (ch == '\n')
                {
                    cur.Add(field.ToString()); field.Clear();
                    if (cur.Any(x => x.Trim().Length > 0)) rows.Add(cur.ToArray());
                    cur = new List<string>();
                }
                else if (ch != '﻿') field.Append(ch);
            }

            cur.Add(field.ToString());
            if (cur.Any(x => x.Trim().Length > 0)) rows.Add(cur.ToArray());
            return rows;
        }
    }

    /// <summary>
    /// Turns the Notes column of Password_Encrypt_Clients.csv into extra password forms (2026-12-15).
    /// Recognized, as whole words, in any wording:
    ///   lowercase / lower case / small letters        -> the password in lower case
    ///   uppercase / upper case / capital letters / caps -> the password in upper case
    ///   first letter capital / title case / capitalize -> first letter upper, rest lower
    ///   first letter small / first letter lowercase    -> first letter lower, rest as written
    ///   no space / without spaces / remove spaces      -> the password without spaces
    ///   swap / invert case                             -> every letter's case swapped
    ///   another password written in the note, either in quotes ('abc' / "abc") or after
    ///   "password is / password: / password =" or "or / alternate / alternative / also / old / new
    ///   password"                                       -> that password, plus the case forms above
    /// The forms are tried after the password as written; a wrong one is harmless (the file's own
    /// verifier rejects it). Nothing here is logged except the rule names.
    /// </summary>
    internal static class NoteRules
    {
        public const string Supported =
            "Supported Notes: lowercase, uppercase, first letter capital, first letter small, no spaces, swap case, "
            + "or another password in quotes / after 'password is'.";

        private static readonly Regex Lower = W(@"lower\s*-?\s*case[ds]?|lower|small\s+(letters?|case)");
        private static readonly Regex Upper = W(@"upper\s*-?\s*case[ds]?|upper|capital\s+letters|all\s+capitals?|all\s+caps|caps(\s*lock)?");
        private static readonly Regex Title = W(@"title\s*-?\s*case|first\s+(letter|char(acter)?)\s+(is\s+)?(capital|caps|upper(\s*case)?|uppercase)|capitali[sz]e[ds]?");
        private static readonly Regex FirstLower = W(@"first\s+(letter|char(acter)?)\s+(is\s+)?(small|lower(\s*case)?|lowercase)");
        private static readonly Regex NoSpace = W(@"no\s+spaces?|without\s+(any\s+)?spaces?|remove\s+(the\s+)?spaces?|trim(med)?");
        private static readonly Regex Swap = W(@"swap(ped)?\s*case|invert(ed)?\s*case|toggle(d)?\s*case");

        private static readonly Regex Quoted = new Regex(
            "(?<![A-Za-z0-9])[\"\u201C\u201D'\u2018\u2019]([^\"\u201C\u201D'\u2018\u2019\\s]{3,64})[\"\u201C\u201D'\u2018\u2019](?![A-Za-z0-9])",
            RegexOptions.CultureInvariant);
        private static readonly Regex After = new Regex(
            @"(?:\b(?:or|alternate|alternative|also|else|otherwise|old|new|second|backup)\s+password\b\s*(?:is|:|=|-)?\s*|\bpassword\s*(?:is|:|=)\s*)(?<pw>[^\s,;""'\u201C\u201D\u2018\u2019]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static Regex W(string body)
        {
            return new Regex(@"(?<![A-Za-z])(?:" + body + @")(?![A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        /// <summary>The password as written, then the forms the note asks for (no duplicates).</summary>
        public static List<string> Passwords(string password, string notes, out List<string> applied)
        {
            applied = new List<string>();
            List<string> result = new List<string>();
            Action<string> add = s => { if (!string.IsNullOrEmpty(s) && !result.Contains(s)) result.Add(s); };
            add(password);
            notes = notes ?? "";
            if (notes.Trim().Length == 0) return result;

            // A note that only repeats the password in quotes is not an alternate.
            List<string> bases = new List<string> { password };
            foreach (Match m in After.Matches(notes))
            {
                string pw = m.Groups["pw"].Value.TrimEnd('.', ')');
                if (IsNamedPassword(pw) && !bases.Contains(pw)) bases.Add(pw);
            }
            foreach (Match m in Quoted.Matches(notes))
            {
                string pw = m.Groups[1].Value.Trim();
                if (pw.Length >= 3 && !bases.Contains(pw)) bases.Add(pw);   // quoted = meant literally
            }
            if (bases.Count > 1) applied.Add((bases.Count - 1) + " alternate password(s)");

            List<KeyValuePair<string, Func<string, string>>> forms = new List<KeyValuePair<string, Func<string, string>>>();
            if (FirstLower.IsMatch(notes)) forms.Add(Pair("first letter small", s => s.Substring(0, 1).ToLowerInvariant() + s.Substring(1)));
            if (Title.IsMatch(notes)) forms.Add(Pair("first letter capital", s => s.Substring(0, 1).ToUpperInvariant() + s.Substring(1).ToLowerInvariant()));
            // "first letter lowercase" must not also read as "the whole password in lowercase".
            string rest = FirstLower.Replace(Title.Replace(notes, " "), " ");
            if (Lower.IsMatch(rest)) forms.Add(Pair("lowercase", s => s.ToLowerInvariant()));
            if (Upper.IsMatch(rest)) forms.Add(Pair("uppercase", s => s.ToUpperInvariant()));
            if (NoSpace.IsMatch(notes)) forms.Add(Pair("no spaces", s => new string(s.Where(ch => !char.IsWhiteSpace(ch)).ToArray())));
            if (Swap.IsMatch(notes)) forms.Add(Pair("swap case", s => new string(s.Select(ch => char.IsUpper(ch) ? char.ToLowerInvariant(ch) : char.ToUpperInvariant(ch)).ToArray())));

            foreach (string b in bases)
            {
                add(b);
                foreach (KeyValuePair<string, Func<string, string>> f in forms) add(f.Value(b));
                // Rules combined (e.g. "no spaces" and "lowercase") - each pair once more.
                foreach (KeyValuePair<string, Func<string, string>> f in forms)
                    foreach (KeyValuePair<string, Func<string, string>> g in forms)
                        if (f.Key != g.Key) add(g.Value(f.Value(b)));
            }

            applied.AddRange(forms.Select(f => f.Key));
            return result;
        }

        private static KeyValuePair<string, Func<string, string>> Pair(string name, Func<string, string> f)
        {
            return new KeyValuePair<string, Func<string, string>>(name, s => string.IsNullOrEmpty(s) ? s : f(s));
        }

        // Words that follow "password is" in an instruction rather than being a password
        // ("the password is in lowercase", "password is same", "password: changed in 2026").
        private static readonly HashSet<string> NotAPassword = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "in", "the", "a", "an", "same", "different", "changed", "change", "not", "unknown", "lowercase",
            "uppercase", "lower", "upper", "case", "capital", "small", "caps", "sometimes", "also", "now",
            "new", "old", "missing", "blank", "empty", "none", "na", "tbd", "pending", "expired", "reset",
            "required", "needed", "given", "provided", "above", "below", "column", "as", "per", "to", "be",
            "with", "without", "and", "or", "if", "it", "is", "was", "will", "has", "have", "for", "from",
            "client", "file", "files", "excel", "same as", "ask", "check", "updated", "update", "applied"
        };

        // A value named after "password is / password: / alternate password" (unquoted).
        private static bool IsNamedPassword(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 3 || s.Length > 64) return false;
            if (NotAPassword.Contains(s)) return false;
            // A date ("01/2026") or a bare year is a "when", not a password.
            if (Regex.IsMatch(s, @"^\d{1,2}[/.-]\d{2,4}([/.-]\d{2,4})?$") || Regex.IsMatch(s, @"^(19|20)\d{2}$")) return false;
            return true;
        }
    }
}
