using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Reads the files people edit by hand - FILE_LIST.xlsx and Password_Encrypt_Clients.csv
    /// (2026-12-24).
    ///
    /// They are usually edited in Excel, and Excel keeps a file open while it is on screen. The
    /// default .NET read (File.OpenRead / File.ReadAllText) asks Windows for "nobody else may be
    /// writing" and therefore FAILS while Excel has the file open - the password list was then
    /// skipped for the whole run with only a WARNING in the log, which looked exactly like "I added
    /// the password and nothing happened". These reads allow other writers, retry a few times when
    /// the file is being saved at that moment, and decode a CSV saved either as UTF-8 or as the
    /// Windows code page (Excel's "CSV (Comma delimited)").
    /// </summary>
    internal static class TruthFiles
    {
        private const int Attempts = 4;

        public static byte[] ReadAllBytesShared(string path)
        {
            Exception last = null;

            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                try
                {
                    using (FileStream fs = new FileStream(
                        LongPath.ToLongPathSafe(path), FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    using (MemoryStream ms = new MemoryStream())
                    {
                        fs.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
                catch (FileNotFoundException) { throw; }
                catch (DirectoryNotFoundException) { throw; }
                catch (IOException ex)
                {
                    // Excel replaces the file on save; a read at that instant can fail once.
                    last = ex;
                    if (attempt < Attempts) Thread.Sleep(1500 * attempt);
                }
            }

            throw last ?? new IOException("could not read " + path);
        }

        /// <summary>UTF-8 when the bytes are valid UTF-8 (with or without a BOM), else the Windows code page.</summary>
        public static string DecodeText(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);

            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);

            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(1252).GetString(bytes);
            }
        }

        /// <summary>"length:lastWriteUtcTicks" - changes whenever the file is saved.</summary>
        public static string Stamp(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(LongPath.ToLongPathSafe(path));
                return fi.Exists ? fi.Length + ":" + fi.LastWriteTimeUtc.Ticks : "missing";
            }
            catch { return "unreadable"; }
        }
    }
}

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// The sources of truth the exe follows - FILE_LIST.xlsx, Password_Encrypt_Clients.csv and
    /// normalizer.conf - compared with the last run (truth-sources.txt, 2026-12-24). Each change is
    /// logged together with what this run does about the files that are ALREADY normalized, so
    /// "I changed X, did it apply to the old files?" can be answered from the log:
    ///   * FILE_LIST.xlsx  - every source folder is scanned again (new clients / enables are picked up
    ///     in every month); a changed pattern is applied as chosen in the pattern-change window
    ///     (all files, or from this month on - see PatternChangeDialog);
    ///   * password list   - files still password-protected in organized / quarantine are retried;
    ///   * normalizer.conf - changed filters cause a full rescan, and the placement check (reconcile)
    ///     judges the files already normalized by the current settings.
    /// Only fingerprints are stored (size, date, a hash of the settings) - never file contents.
    /// </summary>
    internal static class TruthSources
    {
        public static void Report(Config cfg, Logger log, string fileListPath, string confPath)
        {
            string statePath = System.IO.Path.Combine(cfg.OutputRoot, "truth-sources.txt");
            var now = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "FILE_LIST", fileListPath == null ? "none" : TruthFiles.Stamp(fileListPath) },
                { "PASSWORD_LIST", cfg.PasswordRemovalEnabled ? TruthFiles.Stamp(cfg.ResolvePasswordClientsPath()) : "off" },
                { "CONF", SettingsHash(confPath) }
            };

            var before = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(statePath))
                    foreach (string line in File.ReadAllLines(statePath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0 && !line.StartsWith("#")) before[line.Substring(0, eq)] = line.Substring(eq + 1);
                    }
            }
            catch { }

            if (before.Count == 0)
            {
                log.Log("TRUTH SOURCES : first run with tracking - FILE_LIST.xlsx, the password list and normalizer.conf are recorded; "
                        + "from the next run every change is reported here with what it does to files already normalized.");
            }
            else
            {
                bool any = false;
                string old;

                if (before.TryGetValue("FILE_LIST", out old) && old != now["FILE_LIST"])
                {
                    any = true;
                    log.Log("TRUTH SOURCES : FILE_LIST.xlsx changed since the last run -> every source folder is scanned again, so new "
                            + "clients / enables are normalized in every month; changed patterns follow the choice made for them "
                            + "(see the PATTERN CHANGE lines).");
                }

                if (before.TryGetValue("PASSWORD_LIST", out old) && old != now["PASSWORD_LIST"])
                {
                    any = true;
                    log.Log("TRUTH SOURCES : the password list changed since the last run -> files still password-protected in "
                            + "organized / quarantine are tried again this run, as well as every new file (see the PASSWORD lines).");
                }

                if (before.TryGetValue("CONF", out old) && old != now["CONF"])
                {
                    any = true;
                    log.Log("TRUTH SOURCES : normalizer.conf changed since the last run -> settings that decide what is normalized "
                            + "trigger a full rescan when they changed, and files already normalized are judged again by the "
                            + "current settings (placement check).");
                }

                if (!any)
                    log.Log("TRUTH SOURCES : FILE_LIST.xlsx, the password list and normalizer.conf are unchanged since the last run.");
            }

            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# ShareNormalizer - fingerprints of the sources of truth at the last run (no contents).");
                foreach (var kv in now) sb.Append(kv.Key).Append('=').AppendLine(kv.Value);
                File.WriteAllText(statePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                log.Log("WARNING : could not write " + statePath + " : " + ex.Message);
            }
        }

        // A hash of the conf's settings (comments and blank lines ignored, so editing a comment is no change).
        private static string SettingsHash(string confPath)
        {
            try
            {
                if (string.IsNullOrEmpty(confPath) || !File.Exists(confPath)) return "none";
                var sb = new StringBuilder();
                foreach (string raw in File.ReadAllLines(confPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    sb.Append(line).Append('\n');
                }
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                    return BitConverter.ToString(h, 0, 12).Replace("-", "");
                }
            }
            catch { return "unreadable"; }
        }
    }
}
