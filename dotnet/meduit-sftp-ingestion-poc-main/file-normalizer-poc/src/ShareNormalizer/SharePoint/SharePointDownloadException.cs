using System;

namespace Meduit.ShareNormalizer.SharePoint
{
    /// <summary>
    /// Raised by <see cref="SharePointFileListDownloader"/> for any failure acquiring a token or
    /// downloading the file. <see cref="Retryable"/> distinguishes conditions worth another attempt
    /// (locked file, throttling, transient network/server errors) from ones that will not resolve on
    /// their own (bad config, missing permissions, file not found) - the latter still falls back to
    /// the local cache like any other failure, but skips wasting the remaining retry attempts on it.
    /// </summary>
    [Serializable]
    internal sealed class SharePointDownloadException : Exception
    {
        public bool Retryable { get; private set; }

        public SharePointDownloadException(string message, bool retryable)
            : base(message)
        {
            Retryable = retryable;
        }
    }
}
