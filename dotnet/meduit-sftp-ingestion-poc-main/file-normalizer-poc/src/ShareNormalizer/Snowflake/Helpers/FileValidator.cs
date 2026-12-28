using System.IO;
using System.Linq;

namespace Meduit.ShareNormalizer.Snowflake.Helpers
{
    internal sealed class FileValidator
    {
        private readonly Config _config;

        private readonly FileListCatalog _catalog;

        public FileValidator(Config config)
            : this(config, null)
        {
        }

        public FileValidator(Config config, FileListCatalog catalog)
        {
            _config = config;
            _catalog = catalog;
        }

        public ValidationResult Validate(
            string filePath)
        {
            ValidationResult result =
                new ValidationResult();

            if (!File.Exists(filePath))
            {
                result.IsValid = false;
                result.Message = "File not found.";

                return result;
            }

            FileInfo file =
                new FileInfo(filePath);

            // A 0-byte file is a legitimate business artifact on this share, not a defect: a
            // "no data this period" placeholder. CLAUDE.md already records that (the 2026-08-24
            // round exempted empty files from Scanner's content dedup for exactly this reason,
            // after Morehouse Healthcare's real 0-KB placement/recall files were being collapsed
            // into each other).
            //
            // Quarantining one was actively harmful (2026-09-02, notes/Quarantine_Issues.md):
            // quarantine means "an SME must rename this", and renaming can never give an empty file
            // content - so it sat there permanently, in a workflow with no possible resolution. It
            // also mis-attributed the cause: SOUTHWEST MISSISSIPPI's SMRMC_RMP_Withdrawal_*.txt and
            // TRI HEALTH's wmeduit/nbmeduit files were reported as DATE-pattern failures, when their
            // names carry perfectly valid dates and the run log shows they were rejected with
            // "Empty file." - all of them hashing to the SHA-256 of zero bytes.
            //
            // Still configurable (quarantineEmptyFiles) so the old behavior is one config line away
            // without a rebuild.
            if (file.Length <= 0 && _config.QuarantineEmptyFiles)
            {
                result.IsValid = false;
                result.Message = "Empty file.";

                return result;
            }

            // Case-INSENSITIVE, matching Classifier.IsAllowedExtension - fixed 2026-08-24 (see
            // notes/Fuzzy_Improvised.md). This was a real, confirmed bug: List<string>.Contains uses
            // ordinal (case-sensitive) equality, so an extension typed in mixed/upper case in
            // dataExtensions (e.g. the real conf's ".MTRO") NEVER matched file.Extension.ToLower() -
            // every file with that extension was quarantined as "Unsupported extension" regardless of
            // its content or date, even though Classifier.IsAllowedExtension (used by Scanner to
            // decide whether to normalize it in the first place) already correctly used
            // StringComparison.OrdinalIgnoreCase and let the same file through.
            if (!_config.DataExtensions.Any(
                    x => x.Equals(file.Extension, System.StringComparison.OrdinalIgnoreCase))
                && !ExtensionExpectedByWorkbook(file))
            {
                result.IsValid = false;
                result.Message =
                    "Unsupported extension.";

                return result;
            }

            // Keep the accepted date window close to the real business year (see
            // Config.GetDateValidationYearWindow) rather than a wide multi-decade range - a file
            // dated 1998 or 2056 is not a legitimate business date for a run configured for
            // ~MinYear, even if it happens to be a syntactically valid calendar date.
            int minYear, maxYear;
            _config.GetDateValidationYearWindow(out minYear, out maxYear);

            string pattern;

            bool hasDate =
                DatePatternValidator.TryGetPattern(
                    file.Name,
                    minYear,
                    maxYear,
                    out pattern);

            // A file that matches its enable's CONFIRMED pattern (confirmedFilePatterns) carries the
            // date that pattern's own mask says - e.g. "SDI-MMYY.txt" reads "SDI-1225.TXT" as
            // December 2025, which the generic reader above cannot (2026-12-15). Same year window.
            if (!hasDate)
                hasDate = ConfirmedPatternDate(file, minYear, maxYear, out pattern);

            if (!hasDate)
            {
                result.IsValid = false;

                result.Message =
                    "Date pattern not found.";

                result.DatePattern = "";

                return result;
            }

            result.IsValid = true;

            result.DatePattern = pattern;

            result.Message = "VALID";

            return result;
        }

        /// <summary>
        /// The same "the workbook outranks dataExtensions" override Scanner applies before it ever
        /// copies a file (see Scanner's extensionNotConfiguredButExpected branch and
        /// FileListCatalog.HasConfidentPatternMatch) - added here 2026-09-02
        /// (notes/Quarantine_Issues.md) because the two components were answering the SAME question
        /// with DIFFERENT rules, and only one of them consulted FILE_LIST.xlsx.
        ///
        /// Reported case: TRINITY MFT's row is "PHQC_PAXX_OFC_JPR_ACCTS" - a pattern that names no
        /// extension at all - and the real file is "PHQC_PAXX_OFC_JPR_ACCTS-021526", extensionless.
        /// Scanner correctly kept and normalized it (the run log shows the KEEPING line), then
        /// Inventory immediately quarantined the very same file as "Unsupported extension." This was
        /// reported as a DATE-pattern failure because the date is what is visible in the filename,
        /// but 021526 was never the reason - the extension check rejected it before the date check
        /// was ever reached.
        ///
        /// Any file that reached the normalized tree has already passed Scanner's gate, so a
        /// stricter second opinion here can only ever manufacture a disagreement. The check is kept
        /// (rather than dropped) so a genuinely unexpected extension is still caught; it just now
        /// uses the same evidence Scanner used.
        ///
        /// Derives the client/system from the normalized layout
        /// (&lt;root&gt;\&lt;System&gt;\&lt;Client&gt;\[&lt;Enable&gt;\]&lt;yyyy_MM&gt;\&lt;file&gt;), the same way
        /// PlacementVerifier does - the catalog resolves a client from any path segment, so the
        /// client folder name alone is the correct thing to pass.
        /// </summary>
        private bool ConfirmedPatternDate(FileInfo file, int minYear, int maxYear, out string pattern)
        {
            pattern = "";

            if (_catalog == null)
                return false;

            try
            {
                string system;
                string client;

                return TrySplitNormalizedPath(file.FullName, out system, out client) &&
                       _catalog.TryGetConfirmedPatternDate(system, client, file.Name, minYear, maxYear, out pattern);
            }
            catch
            {
                return false;
            }
        }

        private bool ExtensionExpectedByWorkbook(FileInfo file)
        {
            if (_catalog == null)
                return false;

            try
            {
                string system;
                string client;

                if (!TrySplitNormalizedPath(file.FullName, out system, out client))
                    return false;

                return _catalog.HasConfidentPatternMatch(
                    new[] { client },
                    system,
                    file.Name);
            }
            catch
            {
                // Never let a path/lookup edge case turn into a validation failure - the plain
                // dataExtensions answer stands in that case.
                return false;
            }
        }

        /// <summary>
        /// Pulls the System and Client segments out of a normalized or quarantined file path.
        ///
        /// Anchored on the configured roots rather than by walking up a fixed number of levels from
        /// the file: both layouts this codebase produces are valid
        /// (&lt;System&gt;\&lt;Client&gt;\&lt;Enable&gt;\&lt;yyyy_MM&gt;\file and, when no enable resolves,
        /// &lt;System&gt;\&lt;Client&gt;\&lt;yyyy_MM&gt;\file), and Enable and Client cannot be told apart by
        /// name - so counting segments DOWN from a known root is the only reliable way. Both roots
        /// are tried because a quarantined file lives under QuarantineRoot with the same shape below
        /// it.
        /// </summary>
        private bool TrySplitNormalizedPath(
            string fullPath,
            out string system,
            out string client)
        {
            system = null;
            client = null;

            foreach (string root in new[] { _config.NormalizedRoot, _config.QuarantineRoot })
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;

                string prefix =
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                if (!fullPath.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase))
                    continue;

                string[] segments =
                    fullPath.Substring(prefix.Length)
                        .Split(
                            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                            System.StringSplitOptions.RemoveEmptyEntries);

                // [System, Client, Enable, yyyy_MM, file] or [System, Client, yyyy_MM, file].
                if (segments.Length < 4)
                    continue;

                system = segments[0];
                client = segments[1];

                return !string.IsNullOrWhiteSpace(system) && !string.IsNullOrWhiteSpace(client);
            }

            return false;
        }
    }

    internal sealed class ValidationResult
    {
        public bool IsValid;

        public string Message;

        public string DatePattern;
    }
}