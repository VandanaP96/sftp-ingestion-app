using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;

using Newtonsoft.Json.Linq;

namespace Meduit.ShareNormalizer.SharePoint
{
    /// <summary>
    /// Downloads FILE_LIST.xlsx from a SharePoint document library via Microsoft Graph (app-only,
    /// client-credentials auth - see normalizer.conf's sharePoint* settings, wired in Config.cs /
    /// ConfigLoader.cs) into a local cache file, so the rest of the pipeline
    /// (<see cref="FileListCatalog.Load"/>) never has to know the catalog came from SharePoint rather
    /// than a local/UNC path - it is just handed a local file path either way.
    ///
    /// Deliberately resilient rather than fail-fast, per notes/Sharepoint_Fuzzy_Requirement.md:
    /// SharePoint/Graph being briefly unreachable, or the workbook being open for editing by an SME
    /// at the exact moment of download, are expected, recoverable conditions on a file a human
    /// actively maintains - not reasons to abort a scheduled run. A failed attempt retries with
    /// backoff, then falls back to the last known-good LOCAL cache (see
    /// <see cref="Config.SharePointLocalCachePath"/>) rather than throwing; only when neither a fresh
    /// download nor a cached copy is available does this return null, mirroring the existing
    /// "FILE_LIST.xlsx missing is non-fatal" behavior in Program.LoadCatalog for the plain-local-path
    /// case.
    ///
    /// This is a genuine external dependency (System.Net.Http + Microsoft Graph over the internet) -
    /// unlike the rest of the normalizer half, it is NOT zero-downloadable-dependency; it mirrors the
    /// Snowflake half's own (already-documented) departure from that goal. Basic/legacy auth against
    /// SharePoint Online has been retired tenant-wide for years, so app-only OAuth2 via Azure AD is
    /// the only realistic unattended option - there is no lighter-weight alternative available.
    /// </summary>
    internal static class SharePointFileListDownloader
    {
        // Graph/SharePoint statuses worth a retry: 423 = locked (file open for edit), 429 = throttled,
        // 5xx = transient server-side trouble. Anything else (400/401/403/404) will not fix itself on
        // a retry - see IsRetryableStatus.
        private static readonly int[] RetryableStatusCodes = { 423, 429, 503, 504 };

        /// <summary>
        /// Ensures a local, readable copy of FILE_LIST.xlsx exists and returns its path - either a
        /// freshly downloaded copy (written atomically over the previous cache), or the previous
        /// cache itself if every download attempt failed. Never throws; returns null only when there
        /// is neither a successful download nor any existing cache to fall back to.
        /// </summary>
        public static string EnsureLocalCopy(Config cfg, Logger log)
        {
            string cachePath = string.IsNullOrWhiteSpace(cfg.SharePointLocalCachePath)
                ? Path.Combine(cfg.OutputRoot, "FILE_LIST_sharepoint_cache.xlsx")
                : cfg.SharePointLocalCachePath;

            byte[] bytes;
            if (TryDownloadWithRetry(cfg, log, out bytes))
            {
                try
                {
                    AtomicWrite(cachePath, bytes);
                    log.Log("SHAREPOINT : FILE_LIST.xlsx downloaded and cached at " + cachePath);
                    return cachePath;
                }
                catch (Exception ex)
                {
                    log.Log("WARNING : SharePoint download succeeded but caching it locally failed - " + ex.Message);
                    // fall through to the existing cache, if any
                }
            }

            if (File.Exists(cachePath))
            {
                log.Log("WARNING : Using last known-good cached FILE_LIST.xlsx (SharePoint unavailable this run) at " + cachePath);
                return cachePath;
            }

            log.Log("WARNING : FILE_LIST.xlsx could not be downloaded from SharePoint and no local cache exists.");
            return null;
        }

        private static bool TryDownloadWithRetry(Config cfg, Logger log, out byte[] bytes)
        {
            bytes = null;
            int maxAttempts = Math.Max(1, cfg.SharePointMaxRetries);
            int delaySeconds = Math.Max(1, cfg.SharePointRetryDelaySeconds);

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    bytes = DownloadOnce(cfg);
                    return true;
                }
                catch (SharePointDownloadException ex)
                {
                    if (!ex.Retryable)
                    {
                        log.Log("WARNING : SharePoint download failed (not retryable) - " + ex.Message);
                        return false;
                    }
                    log.Log(string.Format(
                        "WARNING : SharePoint download attempt {0} of {1} failed - {2}",
                        attempt, maxAttempts, ex.Message));
                }
                catch (Exception ex)
                {
                    // Network-level failures (DNS, timeout, connection reset, ...) - always worth a retry.
                    log.Log(string.Format(
                        "WARNING : SharePoint download attempt {0} of {1} failed - {2}",
                        attempt, maxAttempts, ex.Message));
                }

                if (attempt < maxAttempts)
                {
                    Thread.Sleep(TimeSpan.FromSeconds(delaySeconds));
                    delaySeconds *= 2;   // back off - a locked file or throttled endpoint needs room to clear
                }
            }
            return false;
        }

        private static byte[] DownloadOnce(Config cfg)
        {
            ValidateConfig(cfg);

            using (var http = new HttpClient())
            {
                http.Timeout = TimeSpan.FromSeconds(Math.Max(5, cfg.SharePointTimeoutSeconds));

                string accessToken = AcquireAppOnlyToken(http, cfg);

                string hostname, sitePath;
                ParseSiteUrl(cfg.SharePointSiteUrl, out hostname, out sitePath);

                string siteId = ResolveSiteId(http, accessToken, hostname, sitePath);

                return DownloadFileContent(http, accessToken, siteId, cfg.SharePointFilePath);
            }
        }

        private static void ValidateConfig(Config cfg)
        {
            if (string.IsNullOrWhiteSpace(cfg.SharePointTenantId) ||
                string.IsNullOrWhiteSpace(cfg.SharePointClientId) ||
                string.IsNullOrWhiteSpace(cfg.SharePointClientSecret) ||
                string.IsNullOrWhiteSpace(cfg.SharePointSiteUrl) ||
                string.IsNullOrWhiteSpace(cfg.SharePointFilePath))
            {
                throw new SharePointDownloadException(
                    "sharePointEnabled=true requires sharePointTenantId, sharePointClientId, " +
                    "sharePointClientSecret, sharePointSiteUrl and sharePointFilePath to all be set.",
                    false);
            }
        }

        private static string AcquireAppOnlyToken(HttpClient http, Config cfg)
        {
            string tokenUrl = string.Format(
                "https://login.microsoftonline.com/{0}/oauth2/v2.0/token",
                Uri.EscapeDataString(cfg.SharePointTenantId));

            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials"),
                new KeyValuePair<string, string>("client_id", cfg.SharePointClientId),
                new KeyValuePair<string, string>("client_secret", cfg.SharePointClientSecret),
                new KeyValuePair<string, string>("scope", "https://graph.microsoft.com/.default"),
            });

            HttpResponseMessage response = http.PostAsync(tokenUrl, form).GetAwaiter().GetResult();
            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

            if (!response.IsSuccessStatusCode)
            {
                throw new SharePointDownloadException(
                    string.Format("Token request failed ({0}): {1}", (int)response.StatusCode, Truncate(body)),
                    IsRetryableStatus((int)response.StatusCode));
            }

            JObject json = JObject.Parse(body);
            string token = (string)json["access_token"];
            if (string.IsNullOrEmpty(token))
                throw new SharePointDownloadException("Token response did not contain an access_token.", false);

            return token;
        }

        // Splits e.g. "https://meduit.sharepoint.com/sites/MDM" into hostname="meduit.sharepoint.com"
        // and sitePath="/sites/MDM", the shape Graph's "/sites/{hostname}:{sitePath}" lookup expects.
        private static void ParseSiteUrl(string siteUrl, out string hostname, out string sitePath)
        {
            if (string.IsNullOrWhiteSpace(siteUrl))
                throw new SharePointDownloadException("sharePointSiteUrl is not configured.", false);

            Uri uri;
            if (!Uri.TryCreate(siteUrl.Trim(), UriKind.Absolute, out uri))
                throw new SharePointDownloadException("sharePointSiteUrl is not a valid URL: " + siteUrl, false);

            hostname = uri.Host;
            sitePath = uri.AbsolutePath.TrimEnd('/');
            if (sitePath.Length == 0)
            {
                throw new SharePointDownloadException(
                    "sharePointSiteUrl must include the site path, e.g. https://tenant.sharepoint.com/sites/MDM",
                    false);
            }
        }

        private static string ResolveSiteId(HttpClient http, string accessToken, string hostname, string sitePath)
        {
            string url = string.Format("https://graph.microsoft.com/v1.0/sites/{0}:{1}", hostname, sitePath);

            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

                HttpResponseMessage response = http.SendAsync(request).GetAwaiter().GetResult();
                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                if (!response.IsSuccessStatusCode)
                {
                    throw new SharePointDownloadException(
                        string.Format("SharePoint site lookup failed ({0}): {1}", (int)response.StatusCode, Truncate(body)),
                        IsRetryableStatus((int)response.StatusCode));
                }

                JObject json = JObject.Parse(body);
                string id = (string)json["id"];
                if (string.IsNullOrEmpty(id))
                    throw new SharePointDownloadException("Site lookup response did not contain an id.", false);

                return id;
            }
        }

        private static byte[] DownloadFileContent(HttpClient http, string accessToken, string siteId, string filePath)
        {
            string encodedPath = string.Join(
                "/",
                filePath.Trim('/').Split('/').Select(Uri.EscapeDataString));

            string url = string.Format(
                "https://graph.microsoft.com/v1.0/sites/{0}/drive/root:/{1}:/content",
                siteId,
                encodedPath);

            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

                HttpResponseMessage response = http.SendAsync(request).GetAwaiter().GetResult();

                if (!response.IsSuccessStatusCode)
                {
                    string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    throw new SharePointDownloadException(
                        string.Format("FILE_LIST.xlsx download failed ({0}): {1}", (int)response.StatusCode, Truncate(body)),
                        IsRetryableStatus((int)response.StatusCode));
                }

                return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            }
        }

        private static bool IsRetryableStatus(int statusCode)
        {
            if (Array.IndexOf(RetryableStatusCodes, statusCode) >= 0) return true;
            return statusCode >= 500;   // any other server-side error is also worth another attempt
        }

        private static string Truncate(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= 300 ? s : s.Substring(0, 300) + "...";
        }

        // Same atomic-write convention already used for normalized output files elsewhere in this
        // codebase: write to a temp file in the same destination folder, then rename into place, so a
        // killed process / disk-full mid-write never leaves a partial FILE_LIST.xlsx cache behind.
        private static void AtomicWrite(string path, byte[] bytes)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tempPath, bytes);

            if (File.Exists(path)) File.Delete(path);
            File.Move(tempPath, path);
        }
    }
}
