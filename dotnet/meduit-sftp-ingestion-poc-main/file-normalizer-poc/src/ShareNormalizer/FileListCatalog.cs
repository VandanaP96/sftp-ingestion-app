using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    /// <summary>One catalog row: a file pattern for a client, with its system + enable + client code.</summary>
    internal sealed class FileEntry
    {
        public string System;
        public string Dir;
        public string ClientFolder;     // canonical, as written in the Excel "folder name"
        public string Enable;
        public string ClientCode;
        public string FileType;
        public string FilePattern;
        public Regex FileNameRegex;      // best-effort match against discovered file names (may be null)
    }



    internal sealed class EnableResolution
    {
        public FileEntry Entry;

        public bool UsedNewBusinessFallback;

        public bool MultipleMatches;
    }

    /// <summary>
    /// The FILE_LIST.xlsx catalog: the AUTHORITY for which system (MCD1/MCD2/MCD3/BOPC) a discovered
    /// file belongs to - the system is not in the folder path, it lives in this workbook. Also offers
    /// client-name and enable/client-code enrichment, SCOPED TO ONE SYSTEM AT A TIME.
    ///
    /// Each per-system tab is read by header name (columns differ per sheet), and its rows' system is
    /// taken from the "Planner Label" column (e.g. "MCD1- FCS-RMP-WACO" -&gt; MCD1). Client-folder
    /// lookups (<see cref="ResolveClient"/>, <see cref="ResolveEnable"/>, ...) all require the caller to
    /// pass the system the file's source root is pinned to (e.g. "MCD1" for a file under the FCS root) -
    /// they only ever consult that system's own rows. A folder name is a valid client ONLY when it is an
    /// EXACT match (case/whitespace-insensitive) to a "folder name" cell on that system's rows; there is
    /// no cross-system fallback and no partial/substring match. Two real-world folder names can coincide
    /// across systems (e.g. a client with accounts under both MCD1 and MCD2), and a folder several
    /// levels down a client's tree can happen to contain a shorter, unrelated client's name as a
    /// substring - either one, left unscoped or fuzzy, silently misfiles files under the wrong client.
    /// </summary>
    internal sealed class FileListCatalog
    {
        private sealed class SystemCatalog
        {
            public readonly Dictionary<string, string> ClientCanonical =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, List<FileEntry>> EntriesByClient =
                new Dictionary<string, List<FileEntry>>(StringComparer.OrdinalIgnoreCase);
        }

        private readonly Dictionary<string, SystemCatalog> _bySystem =
            new Dictionary<string, SystemCatalog>(StringComparer.OrdinalIgnoreCase);

        // Global (not system-scoped): maps a literal top-level share folder (e.g. "FCS") to its system.
        // Used only by ResolveSystem, to auto-detect the system for an UN-PINNED source root - at that
        // point the system isn't known yet, so there is nothing to scope the lookup to.
        private readonly Dictionary<string, string> _dirToSystem =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public int DirCount { get { return _dirToSystem.Count; } }
        public int ClientCount { get { return _bySystem.Values.Sum(sc => sc.ClientCanonical.Count); } }
        public int RowCount { get; private set; }

        public static FileListCatalog Load(string path)
        {
            var cat = new FileListCatalog();
            foreach (var sheet in XlsxReader.Read(path))
                cat.IngestSheet(sheet);
            return cat;
        }

        private void IngestSheet(XlsxSheet sheet)
        {
            int headerIdx = FindHeaderRow(sheet.Rows);
            if (headerIdx < 0) return;                       // not a per-system file-list tab; skip
            var h = sheet.Rows[headerIdx];

            int cPlanner = FindCol(h, "planner label");
            int cFolder = FindCol(h, "folder name");
            int cDir = FindCol(h, "new business");
            if (cDir < 0) cDir = FindCol(h, "directory");
            int cEnable = FindCol(h, "enable name");
            int cCode = FindCol(h, "client code");
            int cFileType = FindCol(h, "file type");
            int cFile = FindFileNameCol(h);
            if (cPlanner < 0 || cFolder < 0) return;

            for (int i = headerIdx + 1; i < sheet.Rows.Count; i++)
            {
                var r = sheet.Rows[i];
                string system = ParseSystem(Cell(r, cPlanner));
                if (system == null) continue;

                string folder = LastSegment(Cell(r, cFolder).Trim());
                if (folder.Length == 0) continue;
                string folderKey = NormKey(folder);
                string dir = Cell(r, cDir).Trim();

                if (dir.Length > 0 && !_dirToSystem.ContainsKey(dir)) _dirToSystem[dir] = system;

                SystemCatalog sc;
                if (!_bySystem.TryGetValue(system, out sc))
                {
                    sc = new SystemCatalog();
                    _bySystem[system] = sc;
                }
                if (!sc.ClientCanonical.ContainsKey(folderKey)) sc.ClientCanonical[folderKey] = folder;

                var entry = new FileEntry
                {
                    System = system,

                    Dir = dir,

                    ClientFolder = folder,

                    Enable = Cell(r, cEnable).Trim(),

                    ClientCode = Cell(r, cCode).Trim(),

                    FileType = Cell(r, cFileType).Trim(),

                    FilePattern = Cell(r, cFile),

                    FileNameRegex = BuildPatternRegex(Cell(r, cFile))
                };
                List<FileEntry> list;
                if (!sc.EntriesByClient.TryGetValue(folderKey, out list))
                {
                    list = new List<FileEntry>();
                    sc.EntriesByClient[folderKey] = list;
                }
                list.Add(entry);
                RowCount++;
            }
        }

        /// <summary>
        /// System for a file given its folder segments, or null if the catalog can't tell. Only used to
        /// auto-detect the system for an UN-PINNED source root - the system isn't known yet at that
        /// point, so (unlike client resolution) this legitimately searches across every system's rows.
        /// </summary>
        public string ResolveSystem(string[] dirSegs)
        {
            foreach (var seg in dirSegs)                       // top-folder map first (FCS/IMC/ABS/BOPC)
            {
                string s;
                if (_dirToSystem.TryGetValue(seg.Trim(), out s)) return s;
            }

            for (int i = dirSegs.Length - 1; i >= 0; i--)      // then an exact client-folder match, any system
            {
                string k = NormKey(dirSegs[i]);
                foreach (var kvp in _bySystem)
                    if (kvp.Value.ClientCanonical.ContainsKey(k)) return kvp.Key;
            }
            return null;
        }

        /// <summary>
        /// Canonical client-folder name from the <paramref name="system"/> sheet only, or null if no
        /// segment is an EXACT match to one of that system's "folder name" rows.
        /// </summary>
        public string ResolveClient(string[] dirSegs, string system)
        {
            int matchedIndex;
            return ResolveClient(dirSegs, system, out matchedIndex);
        }

        /// <summary>
        /// Same as <see cref="ResolveClient(string[], string)"/>, but also reports the dirSegs index the
        /// match came from, so a caller can judge how specific the match is (e.g. compare it against the
        /// folder immediately above a "processed" segment) rather than trusting any catalog hit blindly.
        /// -1 when there is no match.
        /// </summary>
        public string ResolveClient(string[] dirSegs, string system, out int matchedIndex)
        {
            string key = MatchClientKey(dirSegs, system, out matchedIndex);
            if (key == null) return null;
            return _bySystem[system].ClientCanonical[key];
        }

        public List<FileEntry> GetEntriesForClient(string[] dirSegs, string system)
        {
            int matchedIndex;
            string key = MatchClientKey(dirSegs, system, out matchedIndex);
            if (key == null) return new List<FileEntry>();

            List<FileEntry> list;
            if (!_bySystem[system].EntriesByClient.TryGetValue(key, out list))
                return new List<FileEntry>();
            return list;
        }

        public List<string> GetDistinctEnables(string[] dirSegs, string system)
        {
            return
                GetEntriesForClient(dirSegs, system)
                .Where(e =>
                    !string.IsNullOrWhiteSpace(
                        e.Enable))
                .Select(e =>
                    e.Enable.Trim())
                .Distinct(
                    StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public Dictionary<string, List<FileEntry>> GetAllClients(string system)
        {
            SystemCatalog sc;
            return _bySystem.TryGetValue(system, out sc)
                ? sc.EntriesByClient
                : new Dictionary<string, List<FileEntry>>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Fills enable + client code ONLY when exactly one catalog row (within <paramref name="system"/>)
        /// for the matched client has a file-name pattern that matches this file. Ambiguous or no match
        /// -&gt; false (left blank).
        /// </summary>
        public bool TryResolveEnable(string[] dirSegs, string system, string fileName, out string enable, out string clientCode)
        {
            enable = "";
            clientCode = "";
            int matchedIndex;
            string key = MatchClientKey(dirSegs, system, out matchedIndex);
            List<FileEntry> list;
            if (key == null || !_bySystem[system].EntriesByClient.TryGetValue(key, out list)) return false;

            var hits = list.Where(e => e.FileNameRegex != null && e.FileNameRegex.IsMatch(fileName))
                           .Select(e => new KeyValuePair<string, string>(e.Enable, e.ClientCode))
                           .Distinct().ToList();
            if (hits.Count != 1) return false;                // none, or ambiguous -> leave blank
            enable = hits[0].Key;
            clientCode = hits[0].Value;
            return true;
        }


        public FileEntry ResolveFileEntry(string[] dirSegs, string system, string fileName)
        {
            int matchedIndex;
            string key = MatchClientKey(dirSegs, system, out matchedIndex);
            if (key == null) return null;

            List<FileEntry> list;
            if (!_bySystem[system].EntriesByClient.TryGetValue(key, out list))
                return null;

            List<FileEntry> matches =
    new List<FileEntry>();

            foreach (FileEntry entry in list)
            {
                bool matched =
                    entry.FileNameRegex != null &&
                    entry.FileNameRegex.IsMatch(fileName);


                if (matched)
                {
                    matches.Add(entry);
                }
            }

            if (matches.Count == 0)
            {
                return list
                    .FirstOrDefault(e =>
                        e.FileType.Equals(
                            "NEW BUSINESS",
                            StringComparison.OrdinalIgnoreCase));
            }

            if (matches.Count == 1)
                return matches[0];

            FileEntry newBusiness =
                matches
                .FirstOrDefault(e =>
                    e.FileType.Equals(
                        "NEW BUSINESS",
                        StringComparison.OrdinalIgnoreCase));

            if (newBusiness != null)
                return newBusiness;

            return matches[0];
        }

        // Map the file's folder segments to a workbook client key WITHIN THE GIVEN SYSTEM ONLY: an
        // exact match (case/whitespace-insensitive), preferring the segment DEEPEST in the path
        // (closest to the file) when more than one segment matches. On the real share, a top-level
        // reseller/region folder (e.g. "MRS-RMP CHICAGO") can itself legitimately be a distinct row,
        // while the real client folder sits deeper in the same path and is ALSO a row; scanning
        // leaf-to-root lets the more specific, deeper match win. No cross-system fallback and no
        // partial/substring match - see the class remarks for why both are unsafe here.
        private string MatchClientKey(string[] dirSegs, string system, out int matchedIndex)
        {
            matchedIndex = -1;

            SystemCatalog sc;
            if (system == null || !_bySystem.TryGetValue(system, out sc)) return null;

            for (int i = dirSegs.Length - 1; i >= 0; i--)
            {
                string k = NormKey(dirSegs[i]);
                if (sc.ClientCanonical.ContainsKey(k)) { matchedIndex = i; return k; }
            }
            return null;
        }

        // --- helpers ----------------------------------------------------------------------------

        private static int FindHeaderRow(List<string[]> rows)
        {
            for (int i = 0; i < rows.Count && i < 10; i++)
                if (FindCol(rows[i], "planner label") >= 0 && FindCol(rows[i], "folder name") >= 0) return i;
            return -1;
        }

        private static int FindCol(string[] header, string contains)
        {
            for (int i = 0; i < header.Length; i++)
                if (header[i] != null && header[i].Trim().ToLowerInvariant().Contains(contains)) return i;
            return -1;
        }

        // The data file-name column. Most tabs head it "File Name" / "FILE NAME"; the MCD2 tab heads
        // it "_Ini". Either way, never the "Pre-Processed File Name" column.
        private static int FindFileNameCol(string[] header)
        {
            for (int i = 0; i < header.Length; i++)
            {
                string v = (header[i] ?? "").Trim().ToLowerInvariant();
                if (v.Contains("file name") && !v.Contains("pre-process") && !v.Contains("pre process") && !v.Contains("preprocess"))
                    return i;
            }
            for (int i = 0; i < header.Length; i++)
                if ((header[i] ?? "").Trim().Equals("_Ini", StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        private static string Cell(string[] row, int idx)
        {
            return (idx >= 0 && idx < row.Length && row[idx] != null) ? row[idx] : "";
        }

        private static string ParseSystem(string planner)
        {
            if (string.IsNullOrEmpty(planner)) return null;
            var m = Regex.Match(planner, "(MCD\\s*\\d|BOPC)", RegexOptions.IgnoreCase);
            return m.Success ? m.Value.ToUpperInvariant().Replace(" ", "") : null;
        }

        private static string LastSegment(string folder)
        {
            var parts = folder.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? folder : parts[parts.Length - 1].Trim();
        }

        public EnableResolution ResolveEnable(string[] dirSegs, string system, string fileName)
        {
            int matchedIndex;
            string key = MatchClientKey(dirSegs, system, out matchedIndex);

            if (key == null)
            {
                return null;
            }

            List<FileEntry> entries;

            if (!_bySystem[system].EntriesByClient.TryGetValue(
                    key,
                    out entries))
            {
                return null;
            }

            return PatternMatcher.Resolve(
                entries,
                fileName);
        }

        private static string NormKey(string s)
        {
            if (s == null) return "";
            return Regex.Replace(s.Trim().ToUpperInvariant(), "\\s+", " ");
        }

        // Turn an Excel file-name pattern (e.g. "NEW_ALL_PDE_MMDDYY.txt ( REGULAR FILE )") into a
        // regex by stripping notes and replacing date placeholders / '#' runs / spaces with wildcards.
        // Best-effort: returns null for free-text cells like "USE INVENTORY FILE (PLACEMENT)".
        private static Regex BuildPatternRegex(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return null;
            string p = pattern.Trim();
            p = Regex.Replace(p, "\\([^)]*\\)", " ");          // ( REGULAR FILE )
            p = Regex.Replace(p, "\\[[^\\]]*\\]", " ");        // [notes]
            int dash = p.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) p = p.Substring(0, dash);             // trailing " - NOTES" comment
            p = Regex.Replace(p, "\\s+", " ").Trim();
            if (p.Length == 0) return null;

            string lower = p.ToLowerInvariant();
            if (lower.Contains("use inventory") || lower.StartsWith("see ")) return null;

            // Control-char sentinels survive Regex.Escape untouched, so we swap them for real regex
            // fragments afterwards. D8 = 8-digit date, D6 = 6-8 digit date, HASH = '#' run, SP = space.
            //const string D8 = "", D6 = "", HASH = "", SP = "";
            const string D8 = "";
            const string D6 = "";
            const string HASH = "";
            const string SP = "";
            const string D8HYPHEN = "";
            p = Regex.Replace(p, "(?i)YYYYMMDD", D8);
            p = Regex.Replace(p, "(?i)MMDDYYYY", D8);
            p = Regex.Replace(p, "(?i)YYYMMDD", D8);            // a typo'd header variant seen in the sheet
            p = Regex.Replace(p, "(?i)MMDDYY", D6);
            p = Regex.Replace(p, "(?i)YYYYMM", D6);
            p = Regex.Replace(p, "(?i)YYMMDD", D6);
            //p = p.Replace("#", HASH);
            p = Regex.Replace(p, @"\*+", HASH);

            p = Regex.Replace(
        p,
        @"(?i)YYYY_MM_DD",
        D8);

            p = Regex.Replace(
    p,
    @"(?i)YYYY-MM-DD",
    "");

            p = Regex.Replace(
                    p,
                    @"(?i)YYYY\.MM\.DD",
                    D8);

            p = Regex.Replace(
        p,
        //@"#{2,}",
        @"(#+)",
        m =>
            new string(
                '',
                m.Length));

            p = p.Replace(" ", SP);

            string esc = Regex.Escape(p);
            esc =
    esc.Replace(
        D8HYPHEN,
        @"\d{4}\-\d{2}\-\d{2}");
            esc = esc.Replace(D8, "\\d{8}").Replace(D6, "\\d{6,8}");
            //esc = Regex.Replace(esc, "(" + HASH + ")+", "\\d+");
            esc =
    Regex.Replace(
        esc,
        HASH + "+",
        m =>
        {
            //return "\\d{" + m.Value.Length + "}";
            return "\\d{" + m.Value.Length + "}";
        });

            //esc = esc.Replace(SP, "\\s*");

            esc =
    esc.Replace(
        SP,
        @"\s+");


            try {
                System.Diagnostics.Debug.WriteLine(
    p);

                System.Diagnostics.Debug.WriteLine(
                    esc);

                return new Regex("^" + esc + "$", RegexOptions.IgnoreCase); }
            catch { return null; }
        }
    }
}
