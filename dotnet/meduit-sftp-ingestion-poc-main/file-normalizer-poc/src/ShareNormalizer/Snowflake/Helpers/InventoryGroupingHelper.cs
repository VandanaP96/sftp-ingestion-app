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
                        ComputeClientRootFolder(
                            clientGroup.First());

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

                                ym.ClientRootFolder =
                                    ComputeClientRootFolder(folder);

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

        /// <summary>
        /// A DiscoveredFolder's own folder is normally <c>Client\Enable\YearMonth</c> (two levels
        /// below the client), but when no FILE_LIST enable resolved for it, it's one level shallower:
        /// <c>Client\YearMonth</c> directly (see FileDiscoveryHelper's class remarks and
        /// notes/Table_Insert_Missing.md, 2026-08-17). Walking a fixed two levels up regardless of
        /// shape - the previous code here - lands one level too far (on the SYSTEM folder) for the
        /// shallower case, silently corrupting ClientRootFolder for any client that has even one
        /// enable-less year-month folder. <see cref="DiscoveredFolder.EnableName"/> is empty exactly
        /// when FileDiscoveryHelper used the shallower shape, so it's the reliable signal for how far
        /// to walk up here too.
        /// </summary>
        private static string ComputeClientRootFolder(DiscoveredFolder folder)
        {
            DirectoryInfo yearMonthDirectory =
                new DirectoryInfo(folder.FolderPath);

            return string.IsNullOrEmpty(folder.EnableName)
                ? yearMonthDirectory.Parent.FullName
                : yearMonthDirectory.Parent.Parent.FullName;
        }
    }
}