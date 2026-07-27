using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Meduit.ShareNormalizer.Snowflake.Helpers
{
    /// <summary>
    /// Discovers folders from the normalized directory.
    ///
    /// Structure:
    ///
    /// NormalizedRoot
    ///     ├── MCD1
    ///     │      ├── ClientA
    ///     │      │      ├──2026-01
    ///     │      │      └──2026-02
    ///     │
    ///     ├── MCD2
    ///     └── MCD3
    /// </summary>
    internal sealed class FileDiscoveryHelper
    {
        private readonly Config _config;
        private readonly Logger _logger;

        public FileDiscoveryHelper(
    Config config,
    Logger logger)
        {
            _config = config;
            _logger = logger;
        }

        /// <summary>
        /// Discovers every Year-Month folder.
        /// </summary>
        public List<DiscoveredFolder> Discover()
        {
            List<DiscoveredFolder> folders =
                new List<DiscoveredFolder>();

            _logger.Log("");
            _logger.Log("============== DISCOVERY START ==============");
            _logger.Log("NormalizedRoot : " + _config.NormalizedRoot);
            _logger.Log("Exists         : " + Directory.Exists(_config.NormalizedRoot));

            if (!Directory.Exists(_config.NormalizedRoot))
            {
                _logger.Log("Normalized folder does not exist.");
                _logger.Log("=============================================");

                return folders;
            }

            foreach (string systemFolder in
                Directory.GetDirectories(_config.NormalizedRoot))
            {
                string system =
                    Path.GetFileName(systemFolder);

                _logger.Log("SYSTEM : " + system);

                foreach (string clientFolder in
                    Directory.GetDirectories(systemFolder))
                {
                    string client =
                        Path.GetFileName(clientFolder);

                    foreach (string enableFolder in
                        Directory.GetDirectories(clientFolder))
                    {
                        string enable =
                            Path.GetFileName(enableFolder);

                        foreach (string yearMonthFolder in
                            Directory.GetDirectories(enableFolder))
                        {
                            DirectoryInfo info =
                                new DirectoryInfo(yearMonthFolder);

                            FileInfo[] files =
                                info.GetFiles(
                                    "*",
                                    SearchOption.TopDirectoryOnly);

                            folders.Add(
                                new DiscoveredFolder
                                {
                                    SourceSystem = system,
                                    ClientName = client,
                                    EnableName = enable,
                                    FolderName = info.Name,
                                    FolderPath = info.FullName,
                                    Files = files.ToList()
                                });

                            _logger.Log(
                                "CLIENT=" + client +
                                " ENABLE=" + enable +
                                " YM=" + info.Name +
                                " FILES=" + files.Length);
                        }
                    }
                }
            }

            _logger.Log("");
            _logger.Log("TOTAL DISCOVERED FOLDERS : " + folders.Count);
            _logger.Log("=============================================");

            return folders;
        }


    }

    internal sealed class DiscoveredFolder
    {
        public string SourceSystem;

        public string ClientName;

        public string EnableName;

        public string FolderName;

        public string FolderPath;

        public List<FileInfo> Files;
    }
}