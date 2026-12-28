using System;
using System.Collections.Concurrent;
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

        /// <summary>
        /// This row's own literal extension (e.g. ".cmd"), extracted from FilePattern before any
        /// wildcard/comment processing - added 2026-08-24 (see notes/Fuzzy_Improvised.md). Used to
        /// build BaseNameRegex below (how much of the pattern text to strip before regex-building);
        /// no longer used for per-file extension elimination directly - see PatternRowLockRegistry,
        /// which now owns all cross-file extension-tie-break decisions (2026-08-25, notes/
        /// Fuzzy_Confirm.md).
        /// </summary>
        public string LiteralExtension;

        /// <summary>
        /// Extension-AGNOSTIC exact-match regex - i.e. FileNameRegex with the pattern's own trailing
        /// extension stripped before building, matched against the candidate filename with ITS OWN
        /// extension also stripped. Added 2026-08-25 (see notes/Fuzzy_Confirm.md and
        /// PatternRowLockRegistry) so "exact structural match" and "which extension wins" become two
        /// independent questions - a pattern literally ending ".cmd" can structurally exact-match an
        /// otherwise-identical ".txt" file; PatternRowLockRegistry then decides, across every
        /// candidate file for this row, which extension actually wins. May be null (same rules as
        /// FileNameRegex - a free-text pattern BuildPatternRegex can't parse).
        /// </summary>
        public Regex BaseNameRegex;

        /// <summary>
        /// The extension this row's winning file SHOULD have, for extension-priority purposes -
        /// this row's own <see cref="LiteralExtension"/> when it declares one, otherwise the single
        /// distinct extension declared by its SIBLING rows of the same (system, client, enable).
        /// Added 2026-09-02 (notes/Quarantine_Issues.md).
        ///
        /// The reported case: CAPITAL INTERNAL MEDICINE has one enable (CAPITAL) with two pattern
        /// rows - "ARS SENT REPORT MMDDYY.xlsx" (declares .xlsx) and "RMP SENT REPORT MMDDYYYY"
        /// (declares nothing). With only LiteralExtension available, the second row fell back to the
        /// GLOBAL duplicateExtensionPriorityOrder, whose first entry is .txt - so a .txt file could
        /// out-rank the .xlsx the client actually sends. The user's rule: "at least one has mentioned
        /// the extension in the file pattern so you could have prioritize to pick xlsx here ... txt
        /// wont be the first priority here because here you have extension mentioned for other file
        /// pattern having same enable".
        ///
        /// Only inherited when the siblings agree on exactly ONE extension. Two siblings declaring
        /// DIFFERENT extensions carry no single answer to inherit, so the row keeps falling back to
        /// the global order - the user drew that line explicitly ("if both did not mentioned the
        /// extension that is totally a different case").
        ///
        /// Deliberately used ONLY for PRIORITY/tie-break (PatternRowLockRegistry.ExtensionRank and
        /// Scanner's per-folder winner selection), never as the hard accept/reject filter
        /// (PatternMatcher.RowAcceptsExtension still keys on LiteralExtension) - the instruction was
        /// to "prioritize", and a row that declares no extension of its own must not start REJECTING
        /// files outright on the strength of a sibling row's declaration.
        /// </summary>
        public string EffectiveExtension;

        /// <summary>
        /// True when this row's pattern comes from confirmedFilePatterns (normalizer.conf), not from
        /// the workbook (2026-12-15). Such an enable is STRICT: only an exact match or a score at/above
        /// fileEnableMatchThresholdPercent places a file there - see FileListCatalog.EnforceConfirmed.
        /// </summary>
        public bool IsConfirmed;
    }



    internal sealed class EnableResolution
    {
        public FileEntry Entry;

        public bool UsedNewBusinessFallback;

        public bool MultipleMatches;

        /// <summary>
        /// True when Entry was chosen as the best-scoring fuzzy candidate but its score fell below
        /// PatternMatcher's confidence threshold - still the correct enable to use (see
        /// PatternMatcher.Resolve's class remarks), just worth flagging for SME review since the
        /// filename didn't clearly resemble the pattern on file.
        /// </summary>
        public bool LowConfidenceMatch;

        /// <summary>
        /// True when PatternMatcher.ResolveGated determined this file matches NO enable's pattern
        /// closely enough under Config.FileEnableMatchEnabled's gating (see its remarks) - Entry is
        /// null in this case. The caller (Scanner.cs) must SKIP this file entirely (not copy it, not
        /// fall back to a client-level folder) and record it as SKIPPED_NO_ENABLE_PATTERN. Always
        /// false from the plain (ungated) Resolve() method.
        /// </summary>
        public bool NoPatternMatch;

        // REMOVED 2026-09-03 (notes/Missing_Client.md): ExtensionNotAccepted used to be set when no
        // pattern row of this client accepted the file's extension, and callers treated it as a
        // hard "not theirs to place". That erased whole clients whose workbook row simply names a
        // stale extension (RIVERSIDE MILLER REHABILITATION declares .XLSX and sends .csv), so the
        // decision moved to where the sibling files are visible - Scanner.SelectLosersByPatternRow
        // and PlacementReconciler, which drop a mismatched file only when another file in the same
        // folder genuinely satisfies the row. Ask PatternMatcher.RowAcceptsExtensionFor instead of
        // reintroducing a per-file flag here.

        /// <summary>
        /// The winning fuzzy score as a percentage (100 for an exact structural match). Exposed
        /// 2026-08-29 so Scanner can compare every file in a folder against the SAME pattern row and
        /// keep only the best - see Scanner.SelectLosersByPatternRow.
        /// </summary>
        public double Score;

        /// <summary>True when Entry was reached by an exact structural match rather than by scoring.</summary>
        public bool IsExactMatch;

        /// <summary>
        /// The workbook client the winning Entry belongs to. Matters when one disk folder serves
        /// several clients (see FileListCatalog.MatchClientKeysAll, 2026-08-25): the file must be
        /// filed under the client whose PATTERN matched, not under whichever client name happened to
        /// score highest against the folder name.
        /// </summary>
        public string ResolvedClientFolder;

        /// <summary>
        /// Other enables that declare a BYTE-IDENTICAL file pattern to Entry's, and must therefore
        /// receive a COPY of the same file (2026-08-24, see PatternMatcher.TwinEnables). Null in the
        /// normal single-enable case.
        /// </summary>
        public List<string> AdditionalEnables;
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
    /// they only ever consult that system's own rows. A folder name is a valid client when it is an
    /// EXACT match (case/whitespace-insensitive) to a "folder name" cell on that system's rows; there is
    /// no cross-system fallback and no partial/substring match. Two real-world folder names can coincide
    /// across systems (e.g. a client with accounts under both MCD1 and MCD2), and a folder several
    /// levels down a client's tree can happen to contain a shorter, unrelated client's name as a
    /// substring - either one, left unscoped or fuzzy, silently misfiles files under the wrong client.
    ///
    /// Optional FUZZY fallback (<see cref="FuzzyMatchEnabled"/>, off by default - see
    /// notes/Sharepoint_Fuzzy_Requirement.md): only tried after the exact-match pass above fails for
    /// every segment, and inherits both of its safety rules - same-system-only, deepest segment wins -
    /// so it narrows an already-scoped lookup rather than widening it. A segment is accepted only when
    /// its edit-distance similarity to some catalog client name is &gt;=
    /// <see cref="FuzzyMatchThresholdPercent"/> (configurable, default 95%); the CANONICAL Excel name is
    /// what gets returned (and therefore what the normalized output folder is named), never the raw
    /// disk folder name, exactly like the exact-match path.
    /// </summary>
    internal sealed partial class FileListCatalog
    {
        /// <summary>
        /// Enables the fuzzy client-folder fallback described in the class remarks. Off by default;
        /// set from <see cref="Config.ClientFuzzyMatchEnabled"/> by the caller after <see cref="Load"/>.
        /// </summary>
        public bool FuzzyMatchEnabled;

        /// <summary>Minimum similarity percent (0-100) for the fuzzy fallback. Set from <see cref="Config.ClientFuzzyMatchThresholdPercent"/>.</summary>
        public double FuzzyMatchThresholdPercent = 95.0;

        /// <summary>
        /// Gates PatternMatcher's skip-vs-place decision for files that don't confidently match any
        /// enable's FilePattern - see Config.FileEnableMatchEnabled remarks for the full behavior.
        /// Set from Config.FileEnableMatchEnabled by the caller after Load.
        /// </summary>
        public bool FileEnableMatchEnabled;

        /// <summary>Minimum fuzzy score (0-100) for FileEnableMatchEnabled's gating. Set from Config.FileEnableMatchThresholdPercent.</summary>
        public double FileEnableMatchThresholdPercent = 80.0;

        /// <summary>
        /// Extension priority order (highest priority first) for PatternMatcher.ResolveGated's
        /// per-row extension rule - see FileEntry.LiteralExtension remarks. Set from
        /// Config.DuplicateExtensionPriorityOrder by the caller after Load.
        /// </summary>
        public System.Collections.Generic.List<string> ExtensionPriorityOrder =
            new System.Collections.Generic.List<string>();

        /// <summary>
        /// Cross-file, cross-run pattern-row lock (see PatternRowLockRegistry class remarks) - set by
        /// the caller after Load, added 2026-08-25 (see notes/Fuzzy_Confirm.md). May be null (e.g. a
        /// caller that never constructs one) - PatternMatcher.ResolveGated treats a null registry as
        /// "no lock enforcement", identical to a disabled one.
        /// </summary>
        public PatternRowLockRegistry LockRegistry;

        /// <summary>Optional - when set, a fuzzy hit is logged (folder, matched client, score) for auditability.</summary>
        public Logger Logger;

        // Memoizes fuzzy lookups per (system, normalized segment): the same real folder name recurs
        // across every file underneath it, and a fuzzy miss (a genuinely non-client folder) is the
        // common case for files that reach this fallback at all - without this, a huge share would
        // re-run a full Levenshtein scan of the system's client list for every single file in every
        // non-client folder. Thread-safe since Scanner resolves files in parallel.
        private readonly ConcurrentDictionary<string, string> _fuzzyMatchCache =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private sealed class SystemCatalog
        {
            public readonly Dictionary<string, string> ClientCanonical =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, List<FileEntry>> EntriesByClient =
                new Dictionary<string, List<FileEntry>>(StringComparer.OrdinalIgnoreCase);

            // Built once, single-threaded, right after all sheets are ingested (see
            // FileListCatalog.Load) - each ClientCanonical key paired with its FUZZY-normalized form
            // (see FuzzyNormKey). Safe to read from many scanner threads concurrently afterward since
            // it's never mutated again. Populated eagerly rather than lazily specifically to avoid any
            // need for locking around a lazy-init race under Scanner's parallel folder walk.
            public List<KeyValuePair<string, string>> FuzzyKeys =
                new List<KeyValuePair<string, string>>();

            /// <summary>
            /// A copy whose EntriesByClient can be changed without touching this one - for the
            /// month views of FilePatternControl.cs. Clients and fuzzy keys are the same.
            /// </summary>
            public SystemCatalog CloneShallow()
            {
                SystemCatalog copy = new SystemCatalog();

                foreach (KeyValuePair<string, string> kv in ClientCanonical)
                    copy.ClientCanonical[kv.Key] = kv.Value;

                foreach (KeyValuePair<string, List<FileEntry>> kv in EntriesByClient)
                    copy.EntriesByClient[kv.Key] = kv.Value;

                copy.FuzzyKeys = FuzzyKeys;

                return copy;
            }
        }

        // Not readonly: ForMonth builds views that swap in their own copy (FilePatternControl.cs).
        private Dictionary<string, SystemCatalog> _bySystem =
            new Dictionary<string, SystemCatalog>(StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------------------------------
        // PROCESSING-PATH client resolution (2026-10-14, notes/enableless.md).
        //
        // The workbook's "Where file moves to for processing:" column records the REAL share
        // folder each client's files live under - e.g. "\\...\FCS\HRA_CUBS\Banner_MS4\To_Process"
        // for all three of "Banner MS4 AZ", "Banner MS4 PA" and "Banner MS4 WR". That is a far
        // stronger signal than comparing folder NAMES: "Banner_MS4" is only 76.9% similar to
        // "Banner MS4 AZ", below any sane fuzzy threshold, so no Banner MS4 file was ever matched
        // to a client and the three clients were never normalized. The same gap silently dropped
        // every client whose disk folder is a shortened or lengthened form of its workbook name
        // (WHITEFISH MO0416, ABEO VENTRA HEALTH, CMS IMAGINE COMPUTER MANAGEMENT SERVICES,
        // UC RIVERSIDE - RIVERSIDE UNIVERSITY HEALTH SYSTEM, HELEN NEWBERRY (MY HEALTH)
        // MO0680-MO0683, Health_Alliance) and mis-filed ESI200-EYE SURGEONS OF INDIANA under the
        // 93%-similar ESI101 client.
        //
        // Each path is cut at its "TO PROCESS"-style segment (the files we read live under the
        // client's PROCESSED tree, beside it) and made relative to its system directory (the row's
        // own FCS / IMC / ABS value), so it lines up with Scanner's dirSegs, which are relative to
        // the configured source root. The resulting "client root" is matched as a whole-segment
        // PREFIX of a file's folder path - never a substring, never fuzzy - and when several
        // workbook clients share one root they are POOLED, so the file PATTERN decides which of
        // them a file belongs to (the same mechanism MatchClientKeysAll already uses for fuzzy
        // ties). An exact folder-name match still wins over it - see MatchClientKey.
        // ------------------------------------------------------------------------------------
        private sealed class ProcessingRow
        {
            public string System;
            public string ClientKey;
            public string Dir;
            public string Path;
        }

        private sealed class ProcessingRoot
        {
            public string System;
            public string[] Relative;                          // NormKey segments below the system directory
            public readonly List<string> ClientKeys = new List<string>();
        }

        // A root shared by more clients than this is an office/region folder, not a client folder -
        // pooling every client under it would let a file be claimed by any of them. The real
        // workbook's largest genuine share is 3 (Banner MS4, Mercy NextGen).
        private const int MaxClientsPerProcessingRoot = 6;

        private readonly List<ProcessingRow> _processingRows = new List<ProcessingRow>();

        // system -> NormKey(first relative segment) -> roots starting with it
        private readonly Dictionary<string, Dictionary<string, List<ProcessingRoot>>> _processingRoots =
            new Dictionary<string, Dictionary<string, List<ProcessingRoot>>>(StringComparer.OrdinalIgnoreCase);

        // system -> NormKey of its share directory names (FCS / IMC / ABS ...)
        private readonly Dictionary<string, HashSet<string>> _anchorsBySystem =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // Every folder name the workbook declares to be a CLIENT folder - its "folder name" cells
        // and the last segment of each processing root - in both NormKey and FuzzyNormKey form.
        // See IsKnownClientFolderName.
        private readonly HashSet<string> _knownClientFolderKeys =
            new HashSet<string>(StringComparer.Ordinal);

        // A superset: every folder segment the workbook names anywhere (offices, clients, and the
        // sub-account folders below "TO PROCESS"). See IsKnownWorkbookFolderName.
        private readonly HashSet<string> _knownWorkbookFolderKeys =
            new HashSet<string>(StringComparer.Ordinal);

        // Roots already announced in the log, so a match is reported once per run rather than once
        // per file.
        private readonly ConcurrentDictionary<string, bool> _loggedProcessingRoots =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// One expected client from FILE_LIST.xlsx and its distinct real enables - the "what was
        /// expected" side of the client/enable coverage report (2026-09-02, see
        /// Scanner.WriteClientEnableMatchReport). Blank/"N/A" enable rows are excluded, matching
        /// PatternMatcher.IsBlankOrNotApplicable: a placeholder is not something that can be matched.
        /// </summary>
        internal sealed class CatalogClient
        {
            public string System;

            public string Client;

            public List<string> Enables;
        }

        /// <summary>
        /// Every distinct client in the workbook, with its enables - INCLUDING clients no file ever
        /// reached, which is precisely the set the coverage report exists to explain.
        /// </summary>
        public List<CatalogClient> EnumerateClients()
        {
            List<CatalogClient> result =
                new List<CatalogClient>();

            foreach (KeyValuePair<string, SystemCatalog> system in _bySystem)
            {
                foreach (KeyValuePair<string, string> client in system.Value.ClientCanonical)
                {
                    List<FileEntry> entries;

                    List<string> enables =
                        new List<string>();

                    if (system.Value.EntriesByClient.TryGetValue(client.Key, out entries))
                    {
                        HashSet<string> seen =
                            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        foreach (FileEntry entry in entries)
                        {
                            if (PatternMatcher.IsBlankOrNotApplicable(entry.Enable))
                                continue;

                            string enable = entry.Enable.Trim();

                            if (seen.Add(enable))
                                enables.Add(enable);
                        }
                    }

                    enables.Sort(StringComparer.OrdinalIgnoreCase);

                    result.Add(
                        new CatalogClient
                        {
                            System = system.Key,
                            Client = client.Value,
                            Enables = enables
                        });
                }
            }

            return result;
        }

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
            cat.BuildFuzzyKeys();
            cat.BuildEffectiveExtensions();
            cat.BuildProcessingRoots();
            return cat;
        }

        /// <summary>Number of distinct client processing roots built from "Where file moves to for processing:".</summary>
        public int ProcessingRootCount
        {
            get { return _processingRoots.Values.Sum(d => d.Values.Sum(l => l.Count)); }
        }

        /// <summary>
        /// Turns every "Where file moves to for processing:" path into a client root relative to
        /// its system directory - see the PROCESSING-PATH remarks on the fields above. Run once,
        /// single-threaded, after every sheet is ingested (the same reason as BuildFuzzyKeys): it
        /// needs the complete directory-to-system map, and nothing mutates it afterwards.
        /// </summary>
        private void BuildProcessingRoots()
        {
            foreach (KeyValuePair<string, string> dir in _dirToSystem)
                AnchorsFor(dir.Value).Add(NormKey(dir.Key));

            Dictionary<string, ProcessingRoot> grouped =
                new Dictionary<string, ProcessingRoot>(StringComparer.Ordinal);

            foreach (ProcessingRow row in _processingRows)
            {
                // Only real share paths. The column also holds notes such as "SFTP" or "NONE".
                string raw = (row.Path ?? "").Trim();

                if (!raw.StartsWith("\\\\", StringComparison.Ordinal))
                    continue;

                string[] segs =
                    raw.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries)
                       .Select(s => s.Trim())
                       .Where(s => s.Length > 0)
                       .ToArray();

                // The row's own system directory first, then any directory of the same system. Index
                // 0 is the host and is never an anchor; the share name may be missing (real rows:
                // "\\NewBusiness.rmp.local\IMC\READING\..."), so the search starts at 1.
                int anchor = -1;
                string rowDir = NormKey(row.Dir ?? "");

                for (int pass = 0; pass < 2 && anchor < 0; pass++)
                {
                    for (int i = 1; i < segs.Length; i++)
                    {
                        string k = NormKey(segs[i]);

                        bool hit =
                            pass == 0
                                ? (rowDir.Length > 0 && k == rowDir)
                                : AnchorsFor(row.System).Contains(k);

                        if (hit)
                        {
                            anchor = i;
                            break;
                        }
                    }
                }

                if (anchor < 0)
                    continue;

                if (rowDir.Length > 0 && NormKey(segs[anchor]) == rowDir)
                    AnchorsFor(row.System).Add(rowDir);

                int end = segs.Length;

                for (int i = anchor + 1; i < segs.Length; i++)
                {
                    if (IsToProcessSegment(segs[i]))
                    {
                        end = i;
                        break;
                    }
                }

                // Every named folder - including sub-account folders BELOW "TO PROCESS", e.g.
                // "RESTON ANESTHESIA\TO PROCESS\110103 - RESTON ANESTHESIA" - is a real business
                // folder and never a date stamp (see IsKnownWorkbookFolderName).
                for (int i = anchor + 1; i < segs.Length; i++)
                {
                    if (!IsToProcessSegment(segs[i]))
                        AddKnownKeys(_knownWorkbookFolderKeys, segs[i]);
                }

                if (end - anchor - 1 < 1)
                    continue;

                string[] relative =
                    segs.Skip(anchor + 1).Take(end - anchor - 1).Select(NormKey).ToArray();

                AddKnownKeys(_knownClientFolderKeys, relative[relative.Length - 1]);

                string groupKey = row.System + "|" + string.Join("\\", relative);

                ProcessingRoot root;

                if (!grouped.TryGetValue(groupKey, out root))
                {
                    root = new ProcessingRoot { System = row.System, Relative = relative };
                    grouped[groupKey] = root;

                    Dictionary<string, List<ProcessingRoot>> byFirst;

                    if (!_processingRoots.TryGetValue(row.System, out byFirst))
                    {
                        byFirst = new Dictionary<string, List<ProcessingRoot>>(StringComparer.Ordinal);
                        _processingRoots[row.System] = byFirst;
                    }

                    List<ProcessingRoot> list;

                    if (!byFirst.TryGetValue(relative[0], out list))
                    {
                        list = new List<ProcessingRoot>();
                        byFirst[relative[0]] = list;
                    }

                    list.Add(root);
                }

                if (!root.ClientKeys.Contains(row.ClientKey))
                    root.ClientKeys.Add(row.ClientKey);
            }
        }

        private HashSet<string> AnchorsFor(string system)
        {
            HashSet<string> set;

            if (!_anchorsBySystem.TryGetValue(system ?? "", out set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _anchorsBySystem[system ?? ""] = set;
            }

            return set;
        }

        private static void AddKnownKeys(HashSet<string> set, string segment)
        {
            string nk = NormKey(segment ?? "");

            if (nk.Length == 0)
                return;

            set.Add(nk);
            set.Add(FuzzyNormKey(nk));
        }

        /// <summary>
        /// "TO PROCESS", "To_Process", "TO PROCESS MO0461", "TO PROCESS- MIDWEST ...", "2 PROCESS",
        /// "IN PROCESS" - the in-flight working folder a processing path ends in. Files we read are
        /// in the client's PROCESSED tree beside it, so the client root is everything ABOVE it.
        /// </summary>
        private static bool IsToProcessSegment(string segment)
        {
            string n = Regex.Replace((segment ?? "").ToUpperInvariant(), "[^A-Z0-9]", "");

            return n.StartsWith("TOPROCESS", StringComparison.Ordinal)
                || n.StartsWith("2PROCESS", StringComparison.Ordinal)
                || n.StartsWith("INPROCESS", StringComparison.Ordinal);
        }

        /// <summary>
        /// True when the workbook declares this folder name to be a CLIENT folder - a "folder name"
        /// cell, or the client folder of a "Where file moves to for processing:" path. Such a folder
        /// is matched by name or path, so its name must never be read as anything else:
        ///
        ///   - a skipFolderNames marker - "GASTROINTESTINAL ENDOSCOPY CTR-100809" contains "TEST"
        ///     (skipFolderNames matches by substring), so every one of its files was dropped;
        ///   - see also IsKnownWorkbookFolderName for the date-stamp case.
        /// </summary>
        public bool IsKnownClientFolderName(string segment)
        {
            string nk = NormKey(segment ?? "");

            if (nk.Length == 0)
                return false;

            return _knownClientFolderKeys.Contains(nk) || _knownClientFolderKeys.Contains(FuzzyNormKey(nk));
        }

        /// <summary>
        /// True when the workbook names this folder anywhere - a client folder, an office folder,
        /// or a sub-account folder. Used to stop a 6-digit CLIENT CODE in a folder name being read
        /// as an MMDDYY date stamp (2026-10-14, notes/enableless.md): the real MCD2 client folder
        /// "ANESTHESIA MEDICAL CONSULTANTS- AMC (011019)" reads as 10 January 2019, so the scanner
        /// pruned the whole client as older than minYear before looking at a single file - and
        /// BUCKS MONT EYE ASSOC-BME-110418, GASTROINTESTINAL ENDOSCOPY CTR-100809, RIDDLE SURGICAL
        /// CENTER-RDC-120907, RIVERVIEW SURGERY CENTER NAVY YARD-RVR-121204 and HAVEN SPINE AND
        /// PAIN - 011017 were lost the same way.
        /// </summary>
        public bool IsKnownWorkbookFolderName(string segment)
        {
            string nk = NormKey(segment ?? "");

            if (nk.Length == 0)
                return false;

            return _knownWorkbookFolderKeys.Contains(nk)
                || _knownWorkbookFolderKeys.Contains(FuzzyNormKey(nk))
                || IsKnownClientFolderName(segment);
        }

        /// <summary>
        /// The workbook clients whose processing root is the longest whole-segment prefix of this
        /// folder path, or null. <paramref name="matchedIndex"/> is the dirSegs index of the root's
        /// last segment (the client folder). See the PROCESSING-PATH remarks above.
        /// </summary>
        private List<string> MatchProcessingRootKeys(string[] dirSegs, string system, out int matchedIndex)
        {
            matchedIndex = -1;

            if (dirSegs == null || dirSegs.Length == 0 || system == null)
                return null;

            Dictionary<string, List<ProcessingRoot>> byFirst;

            if (!_processingRoots.TryGetValue(system, out byFirst))
                return null;

            HashSet<string> anchors;
            _anchorsBySystem.TryGetValue(system, out anchors);

            string[] norm = new string[dirSegs.Length];

            for (int i = 0; i < dirSegs.Length; i++)
                norm[i] = NormKey(dirSegs[i] ?? "");

            ProcessingRoot best = null;
            int bestEnd = -1;

            for (int start = 0; start < norm.Length; start++)
            {
                // dirSegs are relative to the source root, which is normally the system directory
                // itself (start 0). A root configured one level higher - the share - puts the system
                // directory at dirSegs[0], so a match may also start right after an anchor.
                if (start > 0 && (anchors == null || !anchors.Contains(norm[start - 1])))
                    continue;

                List<ProcessingRoot> roots;

                if (!byFirst.TryGetValue(norm[start], out roots))
                    continue;

                foreach (ProcessingRoot root in roots)
                {
                    int end = start + root.Relative.Length - 1;

                    if (end >= norm.Length || end <= bestEnd)
                        continue;

                    bool all = true;

                    for (int j = 1; j < root.Relative.Length; j++)
                    {
                        if (!string.Equals(norm[start + j], root.Relative[j], StringComparison.Ordinal))
                        {
                            all = false;
                            break;
                        }
                    }

                    if (all)
                    {
                        best = root;
                        bestEnd = end;
                    }
                }
            }

            if (best == null || best.ClientKeys.Count == 0 ||
                best.ClientKeys.Count > MaxClientsPerProcessingRoot)
            {
                return null;
            }

            matchedIndex = bestEnd;

            if (Logger != null && _loggedProcessingRoots.TryAdd(system + "|" + string.Join("\\", best.Relative), true))
            {
                SystemCatalog sc = _bySystem[system];

                Logger.Log(string.Format(
                    "PATH MATCH : folder \"{0}\" -> client(s) {1} (FILE_LIST 'Where file moves to for processing', system {2})",
                    string.Join("\\", best.Relative),
                    string.Join(", ", best.ClientKeys.Select(k => "\"" + sc.ClientCanonical[k] + "\"")),
                    system));
            }

            return best.ClientKeys;
        }

        /// <summary>
        /// Fills in <see cref="FileEntry.EffectiveExtension"/> for every row - see its remarks for
        /// why a row that declares no extension of its own inherits one from its siblings. Run once,
        /// single-threaded, right after every sheet is ingested, for the same reason
        /// <see cref="BuildFuzzyKeys"/> is: Scanner reads these entries from many threads afterwards
        /// and they are never mutated again, so no locking is needed anywhere.
        /// </summary>
        private void BuildEffectiveExtensions()
        {
            foreach (SystemCatalog sc in _bySystem.Values)
            {
                foreach (List<FileEntry> entries in sc.EntriesByClient.Values)
                    ComputeEffectiveExtensions(entries);
            }
        }

        /// <summary>BuildEffectiveExtensions for one client's rows (also used for rows built later).</summary>
        private static void ComputeEffectiveExtensions(List<FileEntry> entries)
        {
                {
                    // Distinct declared extensions per enable, across all of that enable's rows.
                    Dictionary<string, HashSet<string>> declaredByEnable =
                        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

                    foreach (FileEntry entry in entries)
                    {
                        if (string.IsNullOrEmpty(entry.LiteralExtension))
                            continue;

                        string enableKey = (entry.Enable ?? "").Trim();

                        HashSet<string> declared;

                        if (!declaredByEnable.TryGetValue(enableKey, out declared))
                        {
                            declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            declaredByEnable[enableKey] = declared;
                        }

                        declared.Add(entry.LiteralExtension);
                    }

                    foreach (FileEntry entry in entries)
                    {
                        if (!string.IsNullOrEmpty(entry.LiteralExtension))
                        {
                            entry.EffectiveExtension = entry.LiteralExtension;
                            continue;
                        }

                        HashSet<string> declared;

                        // Exactly one distinct sibling extension = an unambiguous answer to inherit.
                        // Zero (no sibling declares anything) or several (siblings disagree) leaves
                        // this row on the global priority order, which is the pre-existing behavior.
                        if (declaredByEnable.TryGetValue((entry.Enable ?? "").Trim(), out declared) &&
                            declared.Count == 1)
                        {
                            foreach (string only in declared)
                                entry.EffectiveExtension = only;
                        }
                        else
                        {
                            entry.EffectiveExtension = "";
                        }
                    }
                }
        }

        // See SystemCatalog.FuzzyKeys remarks - single-threaded, run once right after loading.
        private void BuildFuzzyKeys()
        {
            foreach (var sc in _bySystem.Values)
            {
                foreach (var kvp in sc.ClientCanonical)
                    sc.FuzzyKeys.Add(new KeyValuePair<string, string>(kvp.Key, FuzzyNormKey(kvp.Key)));
            }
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
            int cWhere = FindCol(h, "where file moves");
            if (cPlanner < 0 || cFolder < 0) return;

            for (int i = headerIdx + 1; i < sheet.Rows.Count; i++)
            {
                var r = sheet.Rows[i];
                string system = ParseSystemOrSheet(Cell(r, cPlanner), sheet.Name);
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

                AddKnownKeys(_knownClientFolderKeys, folder);

                // Collected here, turned into client roots once every sheet is in (the anchors -
                // FCS / IMC / ABS - come from all sheets' directory column). See BuildProcessingRoots.
                string where = Cell(r, cWhere).Trim();

                if (where.Length > 0)
                {
                    _processingRows.Add(new ProcessingRow
                    {
                        System = system,
                        ClientKey = folderKey,
                        Dir = dir,
                        Path = where
                    });
                }

                string enable = Cell(r, cEnable).Trim();
                string clientCode = Cell(r, cCode).Trim();
                string fileType = Cell(r, cFileType).Trim();
                string rawFilePattern = Cell(r, cFile);

                // A "File Name" cell can list MULTIPLE distinct patterns for the same row, separated
                // by ';' - added 2026-08-24 (see notes/Fuzzy_Improvised.md). Split into one FileEntry
                // per sub-pattern, all sharing this row's Enable/FileType/ClientCode/System/
                // ClientFolder - every downstream consumer (PatternMatcher.ResolveGated, tie-break
                // disambiguation, distinct-enable counting) already operates over a List<FileEntry>
                // without caring how many rows/sub-patterns produced it, so this needs no change
                // anywhere else. A cell with no ';' produces exactly one FileEntry, identical to
                // before - fully backward compatible.
                string[] subPatterns =
                    (rawFilePattern ?? "")
                    .Split(';')
                    .Select(s => s.Trim())
                    .Where(s => s.Length > 0)
                    .ToArray();

                if (subPatterns.Length == 0)
                {
                    subPatterns = new[] { rawFilePattern ?? "" };
                }

                List<FileEntry> list;
                if (!sc.EntriesByClient.TryGetValue(folderKey, out list))
                {
                    list = new List<FileEntry>();
                    sc.EntriesByClient[folderKey] = list;
                }

                foreach (string rawSubPattern in subPatterns)
                {
                    // Repair a missing dot before the trailing extension before anything else reads
                    // the pattern, so the regex, the literal extension and the fuzzy tokens all see
                    // the same corrected text (see InsertMissingExtensionDot).
                    string subPattern = InsertMissingExtensionDot(rawSubPattern);

                    var entry = new FileEntry
                    {
                        System = system,

                        Dir = dir,

                        ClientFolder = folder,

                        Enable = enable,

                        ClientCode = clientCode,

                        FileType = fileType,

                        FilePattern = subPattern,

                        FileNameRegex = BuildPatternRegex(subPattern),

                        LiteralExtension = ExtractLiteralExtension(subPattern),

                        BaseNameRegex = BuildPatternRegex(subPattern, true)
                    };

                    list.Add(entry);
                    RowCount++;
                }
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

        /// <summary>
        /// Every workbook client (canonical names) this folder path can belong to - one for an
        /// exact name match, several for a folder shared by clients (see MatchClientKeysAll).
        /// Null when nothing resolves.
        /// </summary>
        public List<string> ResolveClientsAll(string[] dirSegs, string system)
        {
            List<string> keys = MatchClientKeysAll(dirSegs, system);

            if (keys == null || keys.Count == 0)
                return null;

            SystemCatalog sc = _bySystem[system];

            return keys.Select(k => sc.ClientCanonical[k]).ToList();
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

            // The workbook's own record of where this client's files live (2026-10-14) - checked
            // after an exact NAME match, which is unambiguous, and before fuzzy, which is a guess.
            // A shared root returns its first client here; ResolveEnableCore pools all of them and
            // lets the file pattern pick (see MatchClientKeysAll).
            int pathIndex;
            List<string> pathKeys = MatchProcessingRootKeys(dirSegs, system, out pathIndex);

            if (pathKeys != null && pathKeys.Count > 0)
            {
                matchedIndex = pathIndex;
                return pathKeys[0];
            }

            if (!FuzzyMatchEnabled) return null;

            for (int i = dirSegs.Length - 1; i >= 0; i--)
            {
                string fuzzyKey = FuzzyMatchSegment(dirSegs[i], system, sc);
                if (fuzzyKey != null) { matchedIndex = i; return fuzzyKey; }
            }
            return null;
        }

        // Best-effort fuzzy fallback, only reached when no segment is an exact match (see
        // MatchClientKey above) - still scoped to the SAME system's rows, never cross-system, per the
        // class remarks. "" is cached as the negative-result sentinel (a genuine miss is the common
        // case here and just as worth memoizing as a hit).
        /// <summary>
        /// EVERY catalog client key for this system whose fuzzy similarity to <paramref name="seg"/>
        /// reaches the threshold, best first. Added 2026-08-25 (notes/Client_Fuzzy_Match.md).
        ///
        /// One physical folder on the share legitimately serves SEVERAL workbook clients: the real
        /// case is "Mercy_NextGen", which is the source folder for "Mercy NextGen - SC",
        /// "Mercy NextGen - MC" AND "Mercy NextGen - CL". All three score identically (81.25%), so
        /// returning only the single best match meant SC won arbitrarily and MC/CL never resolved at
        /// all - their files were reported SKIPPED_NO_CLIENT even though the folder and the matching
        /// pattern files were both plainly there.
        ///
        /// Returning all qualifying clients lets ResolveEnableCore pick the one whose FILE PATTERN
        /// actually matches the file, which is the only evidence that can distinguish them.
        /// </summary>
        private List<string> FuzzyMatchSegmentAll(string seg, string system, SystemCatalog sc)
        {
            string normSeg = NormKey(seg);

            if (normSeg.Length == 0)
                return null;

            // FuzzyNormKey expects an already-NormKey'd (uppercased) string, and FuzzyKeys is built
            // that way - passing the raw segment here compares mixed case against upper case, and
            // Levenshtein is case-sensitive, so every score collapses to near zero.
            string fuzzySeg = FuzzyNormKey(normSeg);
            string compactSeg = CompactKey(normSeg);

            List<KeyValuePair<string, double>> hits = null;

            foreach (KeyValuePair<string, string> pair in sc.FuzzyKeys)
            {
                double score =
                    ClientSimilarity(fuzzySeg, compactSeg, pair);

                if (score < FuzzyMatchThresholdPercent)
                    continue;

                if (hits == null)
                    hits = new List<KeyValuePair<string, double>>();

                hits.Add(new KeyValuePair<string, double>(pair.Key, score));
            }

            if (hits == null)
                return null;

            hits.Sort((a, b) => b.Value.CompareTo(a.Value));

            List<string> keys = new List<string>(hits.Count);

            foreach (KeyValuePair<string, double> hit in hits)
                keys.Add(hit.Key);

            return keys;
        }

        /// <summary>
        /// Every client key any path segment fuzzy-matches, deepest segment first (same ordering
        /// rule as MatchClientKey). Returns null when nothing qualifies.
        /// </summary>
        private List<string> MatchClientKeysAll(string[] dirSegs, string system)
        {
            string exactKey;
            return MatchClientKeysAll(dirSegs, system, out exactKey);
        }

        /// <param name="exactKey">
        /// The client a path segment names EXACTLY, when there is one - set even when the returned
        /// list is wider than it (see below), so the caller can still prefer that client.
        /// </param>
        private List<string> MatchClientKeysAll(string[] dirSegs, string system, out string exactKey)
        {
            exactKey = null;

            if (dirSegs == null || dirSegs.Length == 0)
                return null;

            SystemCatalog sc;

            if (!_bySystem.TryGetValue(system ?? "", out sc))
                return null;

            for (int i = dirSegs.Length - 1; i >= 0; i--)
            {
                string key = NormKey(dirSegs[i]);

                if (sc.ClientCanonical.ContainsKey(key))
                {
                    exactKey = key;
                    break;
                }
            }

            int pathIndex;
            List<string> pathKeys = MatchProcessingRootKeys(dirSegs, system, out pathIndex);

            if (exactKey != null)
            {
                // An exact match is authoritative - it is only ever WIDENED, never replaced, and only
                // when the workbook itself says other clients' files land in this very folder. Real
                // cases: "WAYNE MEMORIAL COMM HLTH-CNTR-NEW LAYOUT", "CONIFER LUFKIN",
                // "SYNERGISTICS EPIC", "MERCY CEDAR RAPIDS SURGICAL CENTER" all live inside the
                // folder of the client whose name they extend, so with the exact match alone they
                // could never be resolved at all. ResolveEnableCore still prefers the exact client
                // whenever its own patterns match the file.
                if (pathKeys != null && pathKeys.Count > 1 &&
                    pathKeys.Contains(exactKey, StringComparer.OrdinalIgnoreCase))
                {
                    List<string> widened = new List<string> { exactKey };

                    foreach (string k in pathKeys)
                    {
                        if (!string.Equals(k, exactKey, StringComparison.OrdinalIgnoreCase))
                            widened.Add(k);
                    }

                    return widened;
                }

                return new List<string> { exactKey };
            }

            if (pathKeys != null && pathKeys.Count > 0)
                return new List<string>(pathKeys);

            if (!FuzzyMatchEnabled)
                return null;

            for (int i = dirSegs.Length - 1; i >= 0; i--)
            {
                List<string> keys = FuzzyMatchSegmentAll(dirSegs[i], system, sc);

                if (keys != null && keys.Count > 0)
                    return keys;
            }

            return null;
        }

        private string FuzzyMatchSegment(string seg, string system, SystemCatalog sc)
        {
            string normSeg = NormKey(seg);
            if (normSeg.Length == 0) return null;

            string cacheKey = system + "|" + normSeg;
            string cached;
            if (_fuzzyMatchCache.TryGetValue(cacheKey, out cached))
                return cached.Length == 0 ? null : cached;

            // Score against the FUZZY-normalized form (underscore/dash treated as space) on BOTH
            // sides, not the strict NormKey form - see FuzzyNormKey remarks. bestKey/bestCanonical
            // still come from the original NormKey-keyed ClientCanonical, so the RESULT is unaffected,
            // only which candidate wins/how close it scores.
            string fuzzySeg = FuzzyNormKey(normSeg);
            string compactSeg = CompactKey(normSeg);

            string bestKey = null;
            string bestCanonical = null;
            double bestScore = 0;

            foreach (var kvp in sc.FuzzyKeys)
            {
                double score = ClientSimilarity(fuzzySeg, compactSeg, kvp);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestKey = kvp.Key;
                    bestCanonical = sc.ClientCanonical[kvp.Key];
                }
            }

            string result = null;
            if (bestKey != null && bestScore >= FuzzyMatchThresholdPercent)
            {
                result = bestKey;
                if (Logger != null)
                {
                    Logger.Log(string.Format(
                        "FUZZY MATCH : folder \"{0}\" -> client \"{1}\" ({2:F1}% similarity, system {3})",
                        seg, bestCanonical, bestScore, system));
                }
            }

            _fuzzyMatchCache[cacheKey] = result ?? "";
            return result;
        }

        // Looser normalization used ONLY for FUZZY-match SCORING - never for the exact-match
        // ClientCanonical keys themselves, which must stay NormKey's strict whitespace-only form (see
        // class remarks on why loosening exact match is unsafe). Treats '_'/'-' as equivalent to a
        // space before scoring, so a real spelling/structure match isn't penalized by Levenshtein
        // edit distance for a punctuation-only difference (e.g. "AnMed_PB_UPE" vs "AnMed PB - UPE").
        //
        // Fixed 2026-08-14 (see notes/Fuzzy_Mismatch.md): this class's own doc remarks already
        // claimed fuzzy match "catches '_' vs ' ', spelling drift, etc." but the scoring formula
        // never actually implemented that - every underscore/dash was scored as a full edit-distance
        // cost against a plain-space equivalent, same as any other character substitution. Verified
        // against real pairs from the user's ClientMatchReport.xlsx FUZZYMATCH sheet (a validation
        // script that DOES normalize '_'/'-' before scoring, via difflib): e.g. "AnMed PB -  UPE" vs
        // "AnMed_PB_UPE" - semantically identical, reported 100% by that script - scored only 71.4%
        // under the old NormKey-only comparison (well below any reasonable threshold, let alone the
        // configured 95%), while dozens of similarly punctuation-only-different pairs across all 3
        // systems scored anywhere from 85-94%, silently failing to reach the threshold. Confirmed via
        // a self-test that every one of those same pairs now correctly reaches/exceeds their
        // script-reported percentage once both sides are run through this normalization first.
        /// <summary>
        /// Fuzzy similarity of a folder segment to one workbook client, 0-100. A name that is
        /// IDENTICAL once spaces and punctuation are ignored is 100 (2026-11-24): the share's
        /// "APS MED" is the workbook's "APSMED", but "MED" is also expanded to "MEDICAL" on the
        /// share side only (it is a separate word there, not inside "APSMED"), so the plain score
        /// fell far below any threshold and every file under that folder went unresolved - while
        /// copies sitting under an "APSMED" folder were placed instead.
        /// </summary>
        private static double ClientSimilarity(
            string fuzzySeg,
            string compactSeg,
            KeyValuePair<string, string> client)
        {
            if (compactSeg.Length > 0 &&
                string.Equals(compactSeg, CompactKey(client.Key), StringComparison.Ordinal))
            {
                return 100.0;
            }

            return SimilarityPercent(fuzzySeg, client.Value);
        }

        /// <summary>Upper-case letters and digits only - "APS MED" and "APSMED" give the same key.</summary>
        private static string CompactKey(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";

            System.Text.StringBuilder sb = new System.Text.StringBuilder(s.Length);

            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch))
                    sb.Append(char.ToUpperInvariant(ch));
            }

            return sb.ToString();
        }

        private static string FuzzyNormKey(string normKey)
        {
            string collapsed = Regex.Replace(normKey, "[_\\-]+", " ");
            collapsed = ExpandClientAbbreviations(collapsed);
            return Regex.Replace(collapsed, "\\s+", " ").Trim();
        }

        // Whole-word abbreviations that are routinely written either way in the workbook and on the
        // share. Added 2026-09-01 (notes/Issues_Encountered.md) for the reported
        // "C5884-AON CORP" (workbook) vs "C5884-AON CORPORATION" (share): those differ by the seven
        // characters of "ORATION", which is 66.7% similarity on a 21-character name - comfortably
        // below the 80% threshold, even though a human reads them as the same client instantly.
        //
        // Expanding BOTH sides to the long form before scoring makes the pair identical, and does
        // the same for every other client that abbreviates one of these. Deliberately whole-token
        // (so "CORPUS" is untouched) and applied ONLY to fuzzy SCORING - the exact-match key stays
        // strict, exactly like the '_'/'-' collapsing this sits beside.
        private static readonly string[][] ClientAbbreviations =
        {
            new[] { "CORP", "CORPORATION" },
            new[] { "CO", "COMPANY" },
            new[] { "CTR", "CENTER" },
            new[] { "CTRS", "CENTERS" },
            new[] { "CNTR", "CENTER" },
            new[] { "MED", "MEDICAL" },
            new[] { "MEDCTR", "MEDICALCENTER" },
            new[] { "HOSP", "HOSPITAL" },
            new[] { "HLTH", "HEALTH" },
            new[] { "HC", "HEALTHCARE" },
            new[] { "REG", "REGIONAL" },
            new[] { "RGNL", "REGIONAL" },
            new[] { "MEM", "MEMORIAL" },
            new[] { "MEML", "MEMORIAL" },
            new[] { "COMM", "COMMUNITY" },
            new[] { "CMTY", "COMMUNITY" },
            new[] { "SVCS", "SERVICES" },
            new[] { "SVC", "SERVICE" },
            new[] { "SERV", "SERVICES" },
            new[] { "ASSOC", "ASSOCIATES" },
            new[] { "ASSN", "ASSOCIATION" },
            new[] { "GRP", "GROUP" },
            new[] { "PHYS", "PHYSICIANS" },
            new[] { "PSYCH", "PSYCHIATRIC" },
            new[] { "ORTHO", "ORTHOPEDIC" },
            new[] { "SURG", "SURGICAL" },
            new[] { "CLIN", "CLINIC" },
            new[] { "DEPT", "DEPARTMENT" },
            new[] { "UNIV", "UNIVERSITY" },
            new[] { "ST", "SAINT" },
            new[] { "MT", "MOUNT" },
            new[] { "NATL", "NATIONAL" },
            new[] { "INTL", "INTERNATIONAL" },
            new[] { "CNTY", "COUNTY" },
            new[] { "CTY", "COUNTY" },
            new[] { "EMERG", "EMERGENCY" },
            new[] { "AMB", "AMBULANCE" },
            new[] { "RADIOL", "RADIOLOGY" },
            new[] { "PATH", "PATHOLOGY" },
            new[] { "ANESTH", "ANESTHESIA" },
        };

        private static string ExpandClientAbbreviations(string upper)
        {
            foreach (string[] pair in ClientAbbreviations)
            {
                upper = Regex.Replace(
                    upper,
                    "(?<![A-Z0-9])" + pair[0] + "(?![A-Z0-9])",
                    pair[1]);
            }

            return upper;
        }

        // Levenshtein edit-distance based similarity, 0-100 (100 = identical). Pure BCL, no external
        // string-distance package - O(len(a)*len(b)) with a rolling two-row buffer, comfortably fast
        // for folder-name-length strings.
        private static double SimilarityPercent(string a, string b)
        {
            if (a.Length == 0 && b.Length == 0) return 100;
            int distance = LevenshteinDistance(a, b);
            int maxLen = Math.Max(a.Length, b.Length);
            return (1.0 - (double)distance / maxLen) * 100.0;
        }

        private static int LevenshteinDistance(string a, string b)
        {
            int[] prev = new int[b.Length + 1];
            int[] curr = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                var tmp = prev; prev = curr; curr = tmp;
            }
            return prev[b.Length];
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

        /// <summary>
        /// The system for a row, from its "Planner Label" cell, falling back to the SHEET NAME when
        /// that cell is blank or unparseable.
        ///
        /// The fallback was added 2026-08-24 (notes/Client_Enable_Skip.md) after a real, total data
        /// loss: MCD1 client "ELECTRA MEDICAL CLINIC - MO0139" has an EMPTY Planner Label cell, so
        /// ParseSystem returned null and IngestSheet silently DROPPED the row - the client did not
        /// exist in the catalog at all, no file could ever resolve to it, and no folder was ever
        /// created. Since each sheet is already per-system ("MCD1", "MCD2", ...), its name is a
        /// reliable answer for exactly the rows the label cannot supply one for.
        /// </summary>
        private static string ParseSystemOrSheet(string planner, string sheetName)
        {
            string fromLabel = ParseSystem(planner);

            if (fromLabel != null)
                return fromLabel;

            return ParseSystem(sheetName);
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

        /// <summary>
        /// Scores this file exactly as <see cref="ResolveEnable"/> would, but WITHOUT touching
        /// PatternRowLockRegistry - added 2026-08-29 so Scanner can evaluate every file in a folder
        /// up front (see Scanner.SelectLosersByPatternRow) before deciding which ones to copy.
        /// Running the real, lock-registering call during that survey would register losers as
        /// candidates and corrupt the very decision it is trying to make.
        /// </summary>
        public EnableResolution PreviewEnable(string[] dirSegs, string system, string fileName)
        {
            return ResolveEnableCore(dirSegs, system, fileName, null);
        }

        public EnableResolution ResolveEnable(string[] dirSegs, string system, string fileName)
        {
            return ResolveEnableCore(dirSegs, system, fileName, LockRegistry);
        }

        private EnableResolution ResolveEnableCore(
            string[] dirSegs,
            string system,
            string fileName,
            PatternRowLockRegistry registry)
        {
            // The source folder can declare which FileType these files are - see
            // Classifier.ResolveFolderFileTypeGroup. Derived here rather than passed in so EVERY
            // caller (Scanner, PlacementVerifier's PreviewEnable, the coverage report) gets the same
            // answer for the same path and they cannot drift apart.
            string folderFileTypeGroup =
                Classifier.ResolveFolderFileTypeGroup(dirSegs);

            // A folder can serve several workbook clients (see MatchClientKeysAll) - pool their
            // entries so the FILE PATTERN decides which client/enable this file belongs to, rather
            // than an arbitrary tie-break between equally-scoring client names deciding it first and
            // stranding the rest.
            string exactKey;

            List<string> keys =
                MatchClientKeysAll(dirSegs, system, out exactKey);

            if (keys == null || keys.Count == 0)
            {
                return null;
            }

            List<FileEntry> entries = PooledEntries(system, keys);

            if (entries.Count == 0)
            {
                return null;
            }

            // The folder is named EXACTLY after one client, but the workbook says other clients'
            // files land here too (see MatchClientKeysAll). The exact client keeps every file its
            // own patterns match confidently - the behavior before 2026-10-14, unchanged - and
            // only a file it does NOT match is offered to the clients it shares the folder with.
            // Both probes are PURE (null registry); only the final call below touches the row lock,
            // so a candidate is never registered twice.
            if (exactKey != null && keys.Count > 1)
            {
                List<FileEntry> own = PooledEntries(system, new List<string> { exactKey });

                EnableResolution ownPreview =
                    PatternMatcher.ResolveGated(
                        own, fileName, FileEnableMatchEnabled, FileEnableMatchThresholdPercent,
                        ExtensionPriorityOrder, null, folderFileTypeGroup);

                bool useOwn = IsConfident(ownPreview);

                if (!useOwn)
                {
                    EnableResolution pooledPreview =
                        PatternMatcher.ResolveGated(
                            entries, fileName, FileEnableMatchEnabled, FileEnableMatchThresholdPercent,
                            ExtensionPriorityOrder, null, folderFileTypeGroup);

                    useOwn = !IsConfident(pooledPreview);
                }

                if (useOwn)
                    entries = own;
            }

            return EnforceConfirmed(
                PatternMatcher.ResolveGated(
                    entries,
                    fileName,
                    FileEnableMatchEnabled,
                    FileEnableMatchThresholdPercent,
                    ExtensionPriorityOrder,
                    registry,
                    folderFileTypeGroup));
        }

        private List<FileEntry> PooledEntries(string system, List<string> keys)
        {
            List<FileEntry> entries = new List<FileEntry>();

            foreach (string candidate in keys)
            {
                List<FileEntry> some;

                if (_bySystem[system].EntriesByClient.TryGetValue(candidate, out some))
                    entries.AddRange(some);
            }

            return entries;
        }

        private bool IsConfident(EnableResolution r)
        {
            return r != null &&
                   r.Entry != null &&
                   !r.NoPatternMatch &&
                   (r.IsExactMatch || r.Score >= FileEnableMatchThresholdPercent);
        }

        /// <summary>
        /// True when this file CONFIDENTLY matches one of its client's FILE_LIST.xlsx pattern rows
        /// (structural match, or best fuzzy score &gt;= FileEnableMatchThresholdPercent). Added
        /// 2026-08-26 (see notes/Stage_Upload_Error.md) so Scanner can let the workbook - the
        /// AUTHORITY for what this client actually sends - overrule the generic
        /// <c>outputFileMarkers</c> "this looks like an output/ack file" heuristic.
        ///
        /// Side-effect free (see PatternMatcher.HasConfidentMatch): it must NOT register anything
        /// with PatternRowLockRegistry, because Scanner calls this in ADDITION to the real
        /// ResolveEnable call for the same file.
        /// </summary>
        /// <summary>
        /// True when <paramref name="marker"/> literally appears in ANY file pattern belonging to
        /// this client. Added 2026-08-24 (notes/Client_Enable_Skip.md) at explicit request: several
        /// outputFileMarkers values ("NB", "REPORT") are a genuine part of real client patterns, so
        /// for THAT client the marker must not cause a skip - while every other marker, and every
        /// other client, is unaffected.
        ///
        /// Real case: C7134-PEPSICO FINANICAL's pattern is
        /// "Collections_File_USA_Report_YYYYMMDD_##_##_##.xlsx" - it contains both "NB" (in the
        /// row's own "USA NB FILE:" prefix) and "Report", so its correctly-named files were being
        /// discarded by a heuristic meant to catch by-products.
        /// </summary>
        public bool PatternsContainMarker(string[] dirSegs, string system, string marker)
        {
            if (string.IsNullOrWhiteSpace(marker))
                return false;

            string needle = marker.Trim().TrimStart('^');

            if (needle.Length == 0)
                return false;

            // Every client this folder can resolve to - a shared folder (see MatchClientKeysAll)
            // must not lose a marker override just because the first-listed client's patterns do
            // not happen to contain the marker.
            List<string> keys = MatchClientKeysAll(dirSegs, system);

            if (keys == null || keys.Count == 0)
                return false;

            foreach (FileEntry entry in PooledEntries(system, keys))
            {
                if (string.IsNullOrEmpty(entry.FilePattern))
                    continue;

                if (entry.FilePattern.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        // REMOVED 2026-09-10 (notes/Cleansing_Issue.md): FindRowAcceptingExtension returned the
        // first pattern row of a client whose declared extension a file happened to carry, and was
        // used by Scanner's end-of-scan minYear rescue when nothing matched by NAME. Matching on
        // the extension alone is not a match at all: any .txt under a client's tree could represent
        // any .txt row of that client, which is how a misfiled Banner NextGen file
        // ("BANNER_NG_BD_RECON_20260203.txt", sitting under ...\AnMed_PB_AEN\Processed\...) was
        // placed into AnMed's AMPBNB enable, whose row is
        // "Avadyne_initialout_PB_AEN_YYYYMMDD.TXT". The client it was added for (ELECTRA HOSPITAL
        // DISTRICT-MO0141) resolves on its name alone under the current scoring, so nothing needs
        // it. The rescue site now simply skips a file that matches no pattern.

        public bool HasConfidentPatternMatch(string[] dirSegs, string system, string fileName)
        {
            // Pooled across every client the folder resolves to, for the same reason as
            // PatternsContainMarker: in a shared folder (Banner_MS4 serves three clients) the file's
            // own client is decided by its pattern, so it cannot be judged against one client only.
            List<string> keys = MatchClientKeysAll(dirSegs, system);

            if (keys == null || keys.Count == 0)
            {
                return false;
            }

            List<FileEntry> entries = PooledEntries(system, keys);

            if (entries.Count == 0)
            {
                return false;
            }

            return PatternMatcher.HasConfidentMatch(
                entries,
                fileName,
                FileEnableMatchThresholdPercent);
        }

        // Extracts a pattern's own literal trailing extension (e.g. ".cmd") from its RAW text, before
        // any wildcard/sentinel processing - added 2026-08-24 (see notes/Fuzzy_Improvised.md) for the
        // per-row extension-priority rule. Mirrors BuildPatternRegex's own comment-stripping steps
        // (parens/brackets/" - NOTES" suffix) so a trailing comment doesn't get mistaken for the
        // extension. "" when nothing recognizable remains.
        /// <summary>
        /// Repairs a pattern whose trailing extension is missing its dot, e.g. the real MCD3-422
        /// row "yyyymmdd##########csv" (PHYSICIANS CHOICE). Its real file is
        /// "202603041507105426.csv", but the pattern demanded the literal characters c-s-v with no
        /// separator, so the regex could never match and every token was stripped as a long digit
        /// run - the file scored 0.00 and the client was never created (2026-09-03,
        /// notes/Missing_Client.md).
        ///
        /// Deliberately narrow: the extension word must directly follow a PLACEHOLDER character
        /// ('#', '*' or a digit), which is the shape that produces this typo. That avoids touching a
        /// pattern whose text merely happens to end in those letters after a real word.
        /// </summary>
        private static string InsertMissingExtensionDot(string rawPattern)
        {
            if (string.IsNullOrWhiteSpace(rawPattern))
                return rawPattern;

            string p = rawPattern.TrimEnd();

            // Longest first, so "xlsx" is not clipped to "xls".
            string[] known =
            {
                "xlsx", "xlsm", "mtro", "fixed", "xls", "csv", "txt", "dat", "zip", "xml",
                "pdf", "prn", "asc", "clm", "cnb", "tsv", "dlm", "hl7"
            };

            foreach (string ext in known)
            {
                if (p.Length <= ext.Length + 1)
                    continue;

                if (!p.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    continue;

                char before = p[p.Length - ext.Length - 1];

                if (before == '.')
                    return rawPattern;              // already correct

                if (before == '#' || before == '*' || char.IsDigit(before))
                {
                    return p.Substring(0, p.Length - ext.Length) + "." + ext;
                }

                return rawPattern;
            }

            return rawPattern;
        }

        private static string ExtractLiteralExtension(string rawPattern)
        {
            if (string.IsNullOrWhiteSpace(rawPattern)) return "";

            string p = rawPattern.Trim();
            p = Regex.Replace(p, "\\([^)]*\\)", " ").Trim();
            p = Regex.Replace(p, "\\[[^\\]]*\\]", " ").Trim();

            // The " - " truncation below strips a trailing note ("...FILE - TAB DELIMITED"), but it
            // cut at the FIRST " - ", which destroys any pattern that simply CONTAINS a hyphenated
            // phrase. The real MCD2-486 row
            // "31.08 - Patient Balance Aging Report - Detail YYYY.xlsx" was truncated to "31.08",
            // whose extension reads as ".08" - a report number - so no real file could ever satisfy
            // the row and IO MEDICAL CENTER-150209 was never created (2026-09-03,
            // notes/Missing_Client.md).
            //
            // An extension is by definition at the END of the pattern, so look there FIRST, on the
            // untruncated text. Only if the pattern does not end in something extension-shaped is
            // the trailing-note truncation worth trying at all.
            string fromFullText = MatchTrailingExtension(p);

            if (fromFullText != null)
                return fromFullText;

            int dash = p.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) p = p.Substring(0, dash).Trim();

            string fromTruncated = MatchTrailingExtension(p);

            return fromTruncated ?? "";
        }

        /// <summary>
        /// The literal extension at the very end of <paramref name="p"/>, or null when what is there
        /// is not a literal extension at all. Null (rather than "") so the caller can tell "no
        /// extension found here" from "found, and it is deliberately none".
        /// </summary>
        private static string MatchTrailingExtension(string p)
        {
            // A WILDCARD extension is not a literal one. "CMR1.XXX" (the real CHLANB row) means the
            // extension varies per file, exactly like '#' means the value varies - so this row
            // declares NO extension and must accept whatever arrives (2026-09-01,
            // notes/Issues_Encountered.md). Treating "XXX" as the literal extension ".xxx" meant no
            // real file could ever satisfy the row and the client was never created.
            if (Regex.IsMatch(p, @"\.(?:[Xx]{2,}|[#*]+)$"))
                return "";

            // ...and neither is a trailing DATE MASK. The real MCD1-23 row
            // "DSG. Overpayments COLLECTIONS TEMPLATE_M.DD.YYY" ends in ".YYY", which is the year
            // half of an "M.DD.YYYY" date - not an extension. Reading it as the literal extension
            // ".yyy" meant no real file could satisfy the row, and once a non-accepted extension
            // became a hard skip (2026-09-01) that silently dropped the whole client.
            //
            // Widened from {1,4} to {1,8} on 2026-09-03 (notes/Missing_Client.md): the mask is very
            // often SIX or EIGHT characters, which the old bound missed entirely -
            // "PCBNY_C.PGH04.DAT.mmddyy" (CHANGE HEALTHCARE NONASSETCARE),
            // "JCCAI_A.DET02.DAT.MMDDYY" (HURON VALLEY RADIOLOGY) and every
            // "P.CMRE_C.CHS06.CSV.MMDDYY" row (CHANGE HEALTHCARE NONEASETCARE) were all read as
            // declaring a literal ".mmddyy" extension. Their real files end in the actual date
            // (".111025"), so no file could satisfy the row and all three clients disappeared.
            //
            // Safe against real extensions: none of this codebase's configured dataExtensions is
            // spelled only from the letters Y/M/D (".dat" has an 'a' and a 't', ".dlm" an 'l',
            // ".mtro" an 'r' and an 'o'), so nothing legitimate is swallowed by this guard.
            if (Regex.IsMatch(p, @"\.(?:[YyMmDd]{1,8})$"))
                return "";

            Match m = Regex.Match(p, @"\.[A-Za-z0-9]{1,6}$");

            return m.Success ? m.Value.ToLowerInvariant() : null;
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
            return BuildPatternRegex(pattern, false);
        }

        // stripExtension=true builds an extension-AGNOSTIC version (the pattern's own trailing
        // extension removed before the regex is built) - see FileEntry.BaseNameRegex remarks, added
        // 2026-08-25 (notes/Fuzzy_Confirm.md) so PatternRowLockRegistry can decide "does this file
        // structurally fit this row" and "which extension wins across every candidate" as two
        // independent questions instead of baking the pattern's own (sometimes typo'd) literal
        // extension into the exact-match requirement.
        private static Regex BuildPatternRegex(string pattern, bool stripExtension)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return null;
            string p = pattern.Trim();

            // Bracket/paren content is a genuine comment to strip ONLY when it doesn't look like a
            // date placeholder - per explicit user clarification, "(FILE DATE)"/"(DATE RANGE)"/
            // "[MONTH] [YEAR]" mean an actual date VALUE appears there, while "( REGULAR FILE )" and
            // "(TAB DELMITED FILE)" are notes to discard. A NON-date bracket that is not a trailing
            // note is a free VALUE the client fills in ("AZPetVet_(location name)_mmddyy.CSV",
            // "Collection Report (CLIENT CODE) mmddyyyy.xlsx") - those become a wildcard rather than
            // being deleted, added 2026-08-29 (notes/Dup_File_Handling.md).
            const string BracketDateToken = "\x0e";
            const string BracketFreeToken = "\x0f";

            p = Regex.Replace(p, "\\(([^)]*)\\)", m => ClassifyBracket(m.Groups[1].Value, BracketDateToken, BracketFreeToken));
            p = Regex.Replace(p, "\\[([^\\]]*)\\]", m => ClassifyBracket(m.Groups[1].Value, BracketDateToken, BracketFreeToken));

            int dash = p.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) p = p.Substring(0, dash);             // trailing " - NOTES" comment
            p = Regex.Replace(p, "\\s+", " ").Trim();
            if (p.Length == 0) return null;

            string lower = p.ToLowerInvariant();
            if (lower.Contains("use inventory") || lower.StartsWith("see ")) return null;

            // stripExtension builds the extension-AGNOSTIC form (see FileEntry.BaseNameRegex). This
            // parameter was declared and documented on 2026-08-25 but never actually used in the
            // body, which made BaseNameRegex byte-identical to FileNameRegex and MatchesStructurally's
            // second check dead - it tested a WITH-extension pattern against a base name, which can
            // essentially never match. Implemented 2026-08-29 (notes/Dup_File_Handling.md).
            if (stripExtension)
            {
                p = Regex.Replace(p, "\\.[A-Za-z0-9]{1,6}$", "").Trim();
                if (p.Length == 0) return null;
            }

            // Control-char sentinels survive Regex.Escape untouched, so we swap them for real regex
            // fragments afterwards.
            const string D8 = "\x01";
            const string D6 = "\x02";
            const string HASH = "\x03";
            const string SP = "\x04";
            const string D8HYPHEN = "\x05";
            const string D4 = "\x06";
            const string DMON = "\x07";
            const string D2 = "\x08";
            const string STAR = "\x0b";
            const string TIME = "\x10";      // HH_MM_SS
            const string DSEPYMD = "\x11";   // YYYY-MM-DD
            const string DSEPMDY = "\x12";   // MM-DD-YYYY / M-D-YY / DD.MM.YYYY
            const string ALTOPEN = "\x13";
            const string ALTSEP = "\x14";
            const string ALTCLOSE = "\x15";

            // Braces are a placeholder wrapper, not literal text: "{MMDDYYYY}" is a date value and
            // "{HB/PB}" a genuine alternation. While the braces stayed literal the real Guthrie row
            // "GUTHR_WITHDRAW_{HB/PB}_YYYYMMDD.TXT" could not structurally match any file at all.
            p = Regex.Replace(p, "\\{([^}]*)\\}", m => ExpandBraceGroup(m.Groups[1].Value, ALTOPEN, ALTSEP, ALTCLOSE));

            // Separator-bearing date/time masks FIRST. The bare YYYY/MM/DD rules further down would
            // otherwise eat their letters one at a time and leave the separators as literal text -
            // exactly what made the real ST JOE row "SJ Bad Debt as of YYYY-MM-DD ##-##-##.XLSX"
            // compile to "...\d{4}-MM-DD..." and match nothing (2026-08-29).
            p = Regex.Replace(p, "(?i)H{2}[-_.:]?M{2}[-_.:]?S{2}", TIME);
            p = Regex.Replace(p, "(?i)Y{4}[-_./]M{1,2}[-_./]D{1,2}", DSEPYMD);
            p = Regex.Replace(p, "(?i)M{1,2}[-_./]D{1,2}[-_./]Y{2,4}", DSEPMDY);
            p = Regex.Replace(p, "(?i)D{1,2}[-_./]M{1,2}[-_./]Y{2,4}", DSEPMDY);

            p = Regex.Replace(p, "(?i)YYYYMMDD", D8);
            p = Regex.Replace(p, "(?i)MMDDYYYY", D8);
            p = Regex.Replace(p, "(?i)YYYMMDD", D8);            // a typo'd header variant in the sheet
            p = Regex.Replace(p, "(?i)MMDDYY", D6);
            p = Regex.Replace(p, "(?i)YYYYMM", D6);
            p = Regex.Replace(p, "(?i)YYMMDD", D6);

            // Month NAME placeholders, longest first, each bounded so MONDAY/MONITOR are untouched.
            p = Regex.Replace(p, "(?i)(?<![A-Z0-9])MONTH(?![A-Z0-9])", DMON);
            p = Regex.Replace(p, "(?i)(?<![A-Z0-9])MMM(?![A-Z0-9])", DMON);
            p = Regex.Replace(p, "(?i)(?<![A-Z0-9])MON(?![A-Z0-9])", DMON);

            p = Regex.Replace(p, "(?i)MMYYYY", D6);
            p = Regex.Replace(p, "(?i)MMDD", D4);
            p = Regex.Replace(p, "(?i)DDMM", D4);
            p = Regex.Replace(p, "(?i)MMYY", D4);
            p = Regex.Replace(p, "(?i)YYMM", D4);
            p = Regex.Replace(p, "(?i)YYYY", D4);

            // Standalone two-letter masks, added 2026-08-29. Space-separated forms are extremely
            // common in the real sheet ("PIC mm dd yy.xlsx", "WellNow NY mm dd yy.xlsx") and had NO
            // handling at all - only the trailing "yy" was recognised, so the regex demanded the
            // literal characters m-m and d-d and the whole WellNow client could never match.
            p = Regex.Replace(p, "(?i)(?<![A-Z0-9])YY(?![A-Z0-9])", D2);
            p = Regex.Replace(p, "(?i)(?<![A-Z0-9])MM(?![A-Z0-9])", D2);
            p = Regex.Replace(p, "(?i)(?<![A-Z0-9])DD(?![A-Z0-9])", D2);

            // A wildcard EXTENSION ("CMR1.XXX") - the same idea as '#', just applied after the dot.
            // Replaced before the '*' rule so the sentinel is what survives into the regex.
            p = Regex.Replace(p, @"\.[Xx]{2,}$", "." + STAR);

            // '*' is a VARIABLE-length wildcard; '#' is one character per '#'.
            p = Regex.Replace(p, @"\*+", STAR);

            p = Regex.Replace(p, @"(#+)", m => new string(HASH[0], m.Length));

            p = p.Replace(" ", SP);

            string esc = Regex.Escape(p);

            esc = esc.Replace(D8HYPHEN, @"\d{4}\-\d{2}\-\d{2}");
            esc = esc.Replace(DSEPYMD, @"\d{4}[-_./]\d{1,2}[-_./]\d{1,2}");
            esc = esc.Replace(DSEPMDY, @"\d{1,2}[-_./]\d{1,2}[-_./]\d{2,4}");
            esc = esc.Replace(TIME, @"\d{2}[-_.:]?\d{2}[-_.:]?\d{2}");
            esc = esc.Replace(D8, @"\d{8}").Replace(D6, @"\d{6,8}");
            esc = esc.Replace(D4, @"\d{4}");
            esc = esc.Replace(STAR, @"[^\\/]*");
            esc = esc.Replace(D2, @"\d{1,2}");
            esc = esc.Replace(DMON,
                "(?:JANUARY|FEBRUARY|SEPTEMBER|NOVEMBER|DECEMBER|OCTOBER|AUGUST|MARCH|APRIL|"
                + "JUNE|JULY|SEPT|JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)");

            esc = esc.Replace(ALTOPEN, "(?:").Replace(ALTSEP, "|").Replace(ALTCLOSE, ")");

            // A date-like bracket placeholder becomes a flexible date-shaped wildcard; a non-date
            // bracket VALUE becomes a general one-segment wildcard.
            esc = esc.Replace(BracketDateToken, @"[0-9]{1,4}(?:[.\-_][0-9]{1,4}){0,3}");
            esc = esc.Replace(BracketFreeToken, @"[^\\/]*");

            esc = Regex.Replace(esc, HASH + "+", m => "[A-Za-z0-9]{" + m.Value.Length + "}");

            esc = esc.Replace(SP, @"\s+");

            try { return new Regex("^" + esc + "$", RegexOptions.IgnoreCase); }
            catch { return null; }
        }

        /// <summary>
        /// A bracket/paren group is one of three things: a date placeholder, a free VALUE the client
        /// fills in, or a trailing note to discard. Split out 2026-08-29 so both the paren and the
        /// bracket rule agree.
        /// </summary>
        private static string ClassifyBracket(string content, string dateToken, string freeToken)
        {
            if (IsDateLikePlaceholder(content))
                return dateToken;

            if (IsFreeValuePlaceholder(content))
                return freeToken;

            return " ";
        }

        /// <summary>
        /// True when bracket content names a VALUE that varies per file rather than a note about the
        /// file. "(location name)", "(CLIENT CODE)", "(taxID)", "(VARIES)" are values; "(TAB DELMITED
        /// FILE)", "( REGULAR FILE )", "(COMMA DELIMITED FILE)" are notes. The distinguishing signal
        /// is the note vocabulary, so anything NOT recognisably a note is treated as a value - the
        /// conservative direction, since a value becomes a wildcard (matches more) while a note is
        /// deleted (matches less), and deleting a real value is what silently broke these rows.
        /// </summary>
        private static bool IsFreeValuePlaceholder(string content)
        {
            if (string.IsNullOrWhiteSpace(content)) return false;

            return !Regex.IsMatch(
                content,
                @"(?i)\b(FILE|FILES|DELIMITED|DELMITED|DELIMTED|TAB|COMMA|PIPE|FIXED|WIDTH|"
                + @"REGULAR|FORMAT|NOTE|NOTES|SAME|USE|SEE|IGNORE|OPTIONAL|EXAMPLE|SAMPLE)\b");
        }

        /// <summary>
        /// Expands a brace group: "{HB/PB}" is an alternation of real, matchable values; "{MMDDYYYY}"
        /// is just a wrapped mask and keeps its inner text so the date rules below can consume it.
        /// </summary>
        private static string ExpandBraceGroup(string inner, string open, string sep, string close)
        {
            inner = (inner ?? "").Trim();

            if (inner.Length == 0)
                return " ";

            if (inner.IndexOf('/') >= 0 || inner.IndexOf('|') >= 0)
            {
                string[] parts =
                    inner.Split(new[] { '/', '|' }, StringSplitOptions.RemoveEmptyEntries);

                List<string> cleaned = new List<string>();

                foreach (string part in parts)
                {
                    string t = part.Trim();
                    if (t.Length > 0) cleaned.Add(t);
                }

                if (cleaned.Count > 1)
                    return open + string.Join(sep, cleaned) + close;
            }

            return inner;
        }

        // True when bracket/paren CONTENT (not the brackets themselves) reads as a date placeholder
        // rather than a free-text note - added 2026-08-23, see BuildPatternRegex remarks. Word-bounded
        // so "(SEE MONTHLY REPORT)"/"(DATED FILE)" correctly do NOT match (MONTHLY/DATED aren't the
        // whole word MONTH/DATE), while "(FILE DATE)"/"(DATE RANGE)"/"MONTH"/"YEAR" correctly do.
        private static bool IsDateLikePlaceholder(string bracketContent)
        {
            if (string.IsNullOrWhiteSpace(bracketContent)) return false;
            return Regex.IsMatch(bracketContent, @"(?i)\b(DATE|DAY|MONTH|MON|MMM|YEAR|YYYY|YY|MM|DD)\b");
        }
    }
}
