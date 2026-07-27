using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Meduit.ShareNormalizer
{
    internal static class PatternMatcher
    {
        //
        // Default minimum fuzzy score.
        // Later we can move this to Config.
        //
        private const double MinimumScore = 0.60;

        /// <summary>
        /// Internal candidate used while comparing multiple patterns.
        /// </summary>
        private sealed class Candidate
        {
            public FileEntry Entry;

            public double Score;
        }

        /// <summary>
        /// Resolves the correct Enable for the supplied filename.
        ///
        /// Matching order
        ///
        /// 1. Exact Regex Match
        /// 2. Fuzzy Match
        /// 3. NEW BUSINESS fallback
        /// 4. First NEW BUSINESS
        /// 5. First Row
        /// </summary>
        public static EnableResolution Resolve(
            List<FileEntry> entries,
            string fileName)
        {
            if (entries == null || entries.Count == 0)
                return null;

            string input =
                Path.GetFileName(fileName);

            //
            // ---------------------------------------------------------
            // STEP 1
            // Exact regex matching
            // ---------------------------------------------------------
            //
            List<FileEntry> regexMatches =
                new List<FileEntry>();

            foreach (FileEntry entry in entries)
            {
                if (entry.FileNameRegex == null)
                    continue;

                if (entry.FileNameRegex.IsMatch(input))
                {
                    regexMatches.Add(entry);
                }
            }

            if (regexMatches.Count == 1)
            {
                return new EnableResolution
                {
                    Entry = regexMatches[0]
                };
            }

            if (regexMatches.Count > 1)
            {
                FileEntry newBusiness =
                    regexMatches.FirstOrDefault(IsNewBusiness);

                return new EnableResolution
                {
                    Entry = newBusiness ?? regexMatches[0],
                    MultipleMatches = true,
                    UsedNewBusinessFallback = newBusiness != null
                };
            }

            //
            // ---------------------------------------------------------
            // STEP 2
            // Fuzzy Matching
            // ---------------------------------------------------------
            //

            List<Candidate> candidates =
                new List<Candidate>();

            foreach (FileEntry entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.FilePattern))
                    continue;

                double score =
                    CalculateScore(
                        entry.FilePattern,
                        input);

                if (score >= MinimumScore)
                {
                    candidates.Add(
                        new Candidate
                        {
                            Entry = entry,
                            Score = score
                        });
                }
            }

            if (candidates.Count > 0)
            {
                double highest =
                    candidates.Max(c => c.Score);

                List<Candidate> winners =
                    candidates
                    .Where(c => Math.Abs(c.Score - highest) < 0.0001)
                    .ToList();

                if (winners.Count == 1)
                {
                    return new EnableResolution
                    {
                        Entry = winners[0].Entry
                    };
                }

                Candidate preferred =
                    winners.FirstOrDefault(c => IsNewBusiness(c.Entry));

                return new EnableResolution
                {
                    Entry = preferred != null
                        ? preferred.Entry
                        : winners[0].Entry,

                    MultipleMatches = true,

                    UsedNewBusinessFallback =
                        preferred != null
                };
            }

            //
            // ---------------------------------------------------------
            // STEP 3
            // NEW BUSINESS fallback
            // ---------------------------------------------------------
            //

            FileEntry fallback =
                entries.FirstOrDefault(IsNewBusiness);

            if (fallback != null)
            {
                return new EnableResolution
                {
                    Entry = fallback,
                    UsedNewBusinessFallback = true
                };
            }

            //
            // ---------------------------------------------------------
            // STEP 4
            // Last resort
            // ---------------------------------------------------------
            //

            return new EnableResolution
            {
                Entry = entries[0]
            };
        }

        /// <summary>
        /// Calculates fuzzy match score.
        ///
        /// Formula:
        ///
        /// (Matched Pattern Tokens)
        /// ------------------------
        /// Max(Pattern Tokens, File Tokens)
        ///
        /// This prevents very long filenames from incorrectly
        /// getting 100% matches.
        /// </summary>
        private static double CalculateScore(
            string pattern,
            string fileName)
        {
            HashSet<string> patternTokens =
                Tokenize(
                    NormalizePattern(pattern));

            HashSet<string> fileTokens =
                Tokenize(
                    NormalizeFileName(fileName));

            if (patternTokens.Count == 0 ||
                fileTokens.Count == 0)
            {
                return 0;
            }

            int matched = 0;

            foreach (string patternToken in patternTokens)
            {
                //
                // Exact token match
                //
                if (fileTokens.Contains(patternToken))
                {
                    matched++;
                    continue;
                }

                //
                // Partial token match
                //
                foreach (string fileToken in fileTokens)
                {
                    if (patternToken.Contains(fileToken) ||
                        fileToken.Contains(patternToken))
                    {
                        matched++;
                        break;
                    }
                }
            }

            return (double)matched /
       patternTokens.Count;

        }

        /// <summary>
        /// Normalizes the Excel file pattern into meaningful words.
        /// </summary>
        private static string NormalizePattern(
            string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return "";

            string text =
                pattern.ToUpperInvariant();

            //
            // Remove comments
            //
            text =
                Regex.Replace(
                    text,
                    @"\([^)]*\)",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"\[[^\]]*\]",
                    " ");

            //
            // Remove date placeholders
            //
            text =
                Regex.Replace(
                    text,
                    @"YYYY[-_]?MM[-_]?DD",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"YYYYMMDD",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"MMDDYYYY",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"MMDDYY",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"YYMMDD",
                    " ");

            text =
                Regex.Replace(
                    text,
                    @"YYYYMM",
                    " ");

            //
            // Remove #####
            //
            text =
                Regex.Replace(
                    text,
                    @"#+",
                    " ");

            //
            // Remove *****
            //
            text =
                Regex.Replace(
                    text,
                    @"\*+",
                    " ");

            //
            // Remove extensions
            //
            text =
                Regex.Replace(
                    text,
                    @"\.(TXT|CSV|DAT|XLS|XLSX|ZIP|XML)$",
                    "",
                    RegexOptions.IgnoreCase);

            //
            // Convert separators into spaces
            //
            text =
                Regex.Replace(
                    text,
                    @"[_\-.,()+&]",
                    " ");

            //
            // Remove numbers
            //
            text =
//
// Remove only date-like values
//
text =
    Regex.Replace(
        text,
        @"\b\d{6,8}\b",
        " ");

            //
            // Remove duplicate spaces
            //
            text =
                Regex.Replace(
                    text,
                    @"\s+",
                    " ");

            return text.Trim();
        }

        /// <summary>
        /// Normalizes discovered filename.
        /// </summary>
        private static string NormalizeFileName(
            string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return "";

            string text =
                Path.GetFileName(fileName)
                    .ToUpperInvariant();

            //
            // Remove extension
            //
            text =
                Regex.Replace(
                    text,
                    @"\.(TXT|CSV|DAT|XLS|XLSX|ZIP|XML)$",
                    "",
                    RegexOptions.IgnoreCase);

            //
            // Replace separators
            //
            text =
                Regex.Replace(
                    text,
                    @"[_\-.,()+&]",
                    " ");

//
// Remove only date-like values
//
text =
    Regex.Replace(
        text,
        @"\b\d{6,8}\b",
        " ");

            //
            // Collapse spaces
            //
            text =
                Regex.Replace(
                    text,
                    @"\s+",
                    " ");

            return text.Trim();
        }

        /// <summary>
        /// Splits into meaningful words.
        /// </summary>
        private static HashSet<string> Tokenize(
            string value)
        {
            HashSet<string> tokens =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(value))
                return tokens;

            string[] words =
                value.Split(
                    new[]
                    {
                        ' '
                    },
                    StringSplitOptions.RemoveEmptyEntries);

            foreach (string word in words)
            {
                string token =
                    word.Trim();

                if (token.Length < 3)
                    continue;

                switch (token)
                {
                    case "THE":
                    case "AND":
                    case "FOR":
                    case "OF":
                    case "TO":
                    case "IN":
                    case "ON":
                    case "AT":
                    case "BY":
                    case "FILE":
                    case "COPY":
                    case "FINAL":
                    case "TEST":
                    case "TEMP":
                    case "TMP":
                    case "REGULAR":
                        continue;
                }

                tokens.Add(token);
            }

            return tokens;
        }

        /// <summary>
        /// Returns true if FileType == NEW BUSINESS.
        /// </summary>
        private static bool IsNewBusiness(
            FileEntry entry)
        {
            if (entry == null)
                return false;

            return string.Equals(
                entry.FileType,
                "NEW BUSINESS",
                StringComparison.OrdinalIgnoreCase);
        }
    }
}