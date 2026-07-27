using Meduit.ShareNormalizer.Snowflake.Models;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Meduit.ShareNormalizer.Snowflake.Helpers
{
    internal sealed class InventoryGroupingHelper
    {
        public List<ClientInventoryContext> Group(
            List<DiscoveredFolder> folders)
        {
            return folders

                .GroupBy(f => new
                {
                    f.SourceSystem,
                    f.ClientName
                })

                .Select(clientGroup =>
                {
                    ClientInventoryContext client =
                        new ClientInventoryContext();

                    client.SourceSystem =
                        clientGroup.Key.SourceSystem;

                    client.ClientName =
                        clientGroup.Key.ClientName;

                    client.ClientCode =
                        clientGroup.Key.ClientName
                            .Trim()
                            .ToUpperInvariant()
                            .Replace(" ", "_");

                    client.ClientRootFolder =
                        clientGroup
                            .First()
                            .FolderPath;

                    client.ClientRootFolder =
                        System.IO.Directory
                            .GetParent(
                                System.IO.Directory
                                    .GetParent(
                                        client.ClientRootFolder)
                                    .FullName)
                            .FullName;

                    client.Enables =
                        clientGroup

                        .GroupBy(x => x.EnableName)

                        .Select(enableGroup =>
                        {
                            EnableInventoryContext enable =
    new EnableInventoryContext();

                            enable.EnableName =
                                enableGroup.Key;

                            DirectoryInfo yearFolder =
                                new DirectoryInfo(
                                    enableGroup.First().FolderPath);

                            DirectoryInfo enableFolder =
                                yearFolder.Parent;

                            enable.FolderPath =
                                enableFolder.FullName;

                            enable.FolderHash =
                                FolderHashHelper.Generate(
                                    enable.FolderPath);

                            foreach (DiscoveredFolder folder in enableGroup)
                            {
                                YearMonthInventoryContext ym =
                                    new YearMonthInventoryContext();

                                ym.SourceSystem =
                                    folder.SourceSystem;

                                ym.ClientName =
                                    folder.ClientName;

                                ym.ClientCode =
                                    folder.ClientName
                                        .Trim()
                                        .ToUpperInvariant()
                                        .Replace(" ", "_");

                                ym.EnableName =
                                    folder.EnableName;

                                ym.YearMonth =
                                    folder.FolderName;

                                ym.FolderPath =
                                    folder.FolderPath;

                                DirectoryInfo yearDirectory =
                                    new DirectoryInfo(folder.FolderPath);

                                DirectoryInfo enableDirectory =
                                    yearDirectory.Parent;

                                DirectoryInfo clientFolder =
                                    enableDirectory.Parent;

                                ym.ClientRootFolder =
                                    clientFolder.FullName;

                                ym.FolderHash =
                                    FolderHashHelper.Generate(
                                        folder.FolderPath);

                                ym.Files =
                                    folder.Files;

                                ym.TotalFiles =
                                    folder.Files.Count;

                                enable.YearMonths.Add(ym);
                            }

                            return enable;

                        }).ToList();

                    return client;

                }).ToList();
        }
    }
}