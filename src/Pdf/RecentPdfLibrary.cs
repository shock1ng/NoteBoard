using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.AccessCache;

namespace JohnnyboardPdf
{
    public sealed class RecentPdfEntry
    {
        public string Token { get; }
        public string Name => Alias ?? FileName;
        public string Location { get; }
        public string FilePath { get; }
        internal string FileName { get; }
        internal string Alias { get; }
        internal long LastOpened { get; }

        internal RecentPdfEntry(string token, string fileName, string filePath, long lastOpened, string alias = null)
        {
            Token = token;
            FileName = fileName;
            Alias = alias;
            FilePath = filePath;
            Location = string.IsNullOrEmpty(filePath) ? string.Empty : Path.GetDirectoryName(filePath) ?? string.Empty;
            if (Location.StartsWith(ApplicationData.Current.LocalFolder.Path + "\\", StringComparison.OrdinalIgnoreCase))
                Location = Path.GetFileName(Location);
            LastOpened = lastOpened;
        }
    }

    internal sealed class RecentPdfLibrary
    {
        private const string ContainerName = "RecentPdfLibrary";

        private static ApplicationDataContainer Settings =>
            ApplicationData.Current.LocalSettings.CreateContainer(ContainerName, ApplicationDataCreateDisposition.Always);

        private static StorageItemAccessList AccessList => StorageApplicationPermissions.FutureAccessList;

        internal IReadOnlyList<RecentPdfEntry> GetEntries()
        {
            var tokens = new HashSet<string>(AccessList.Entries.Select(entry => entry.Token), StringComparer.Ordinal);
            var entries = new List<RecentPdfEntry>();
            foreach (var pair in Settings.Values)
            {
                if (!tokens.Contains(pair.Key) || !(pair.Value is ApplicationDataCompositeValue record) ||
                    !record.TryGetValue("Name", out object name) || !(name is string fileName) ||
                    !record.TryGetValue("Path", out object path) || !(path is string filePath) ||
                    !record.TryGetValue("LastOpened", out object timestamp) || !(timestamp is long lastOpened))
                {
                    continue;
                }

                entries.Add(new RecentPdfEntry(pair.Key, fileName, filePath, lastOpened, ReadAlias(record)));
            }

            return entries.OrderByDescending(entry => entry.LastOpened)
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }

        internal async Task<StorageFile> OpenAsync(RecentPdfEntry entry)
        {
            var accessList = AccessList;
            if (!accessList.ContainsItem(entry.Token))
            {
                throw new FileNotFoundException("Windows 已无法访问此 PDF。请重新打开文件以恢复访问。",
                    entry.FileName);
            }

            return await accessList.GetFileAsync(entry.Token);
        }

        internal RecentPdfEntry Remember(StorageFile file, string existingToken = null)
        {
            string filePath = file.Path ?? string.Empty;
            var entries = GetEntries();
            var existing = entries.FirstOrDefault(entry => entry.Token == existingToken);
            if (existing == null && filePath.Length > 0)
            {
                existing = entries.FirstOrDefault(entry =>
                    string.Equals(entry.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            }

            var accessList = AccessList;
            string token;
            if (existing == null)
            {
                if (accessList.Entries.Count >= accessList.MaximumItemsAllowed)
                {
                    throw new InvalidOperationException("PDF 项目列表已满。");
                }
                token = accessList.Add(file);
            }
            else
            {
                token = existing.Token;
                accessList.AddOrReplace(token, file);
            }

            return Store(new RecentPdfEntry(token, file.Name, filePath, DateTime.UtcNow.Ticks, existing?.Alias));
        }

        internal string GetDisplayName(string token, string fileName) =>
            token != null && Settings.Values.TryGetValue(token, out var value) && value is ApplicationDataCompositeValue record
                ? ReadAlias(record) ?? fileName : fileName;

        internal RecentPdfEntry Rename(RecentPdfEntry entry, string name) =>
            Store(new RecentPdfEntry(entry.Token, entry.FileName, entry.FilePath, entry.LastOpened,
                string.Equals(name, entry.FileName, StringComparison.Ordinal) ? null : name));

        private static string ReadAlias(ApplicationDataCompositeValue record) =>
            record.TryGetValue("DisplayName", out var alias) && alias is string name && !string.IsNullOrWhiteSpace(name)
                ? name : null;

        private static RecentPdfEntry Store(RecentPdfEntry entry)
        {
            var record = new ApplicationDataCompositeValue
            {
                { "Name", entry.FileName },
                { "Path", entry.FilePath },
                { "LastOpened", entry.LastOpened }
            };
            if (entry.Alias != null)
                record["DisplayName"] = entry.Alias;
            Settings.Values[entry.Token] = record;
            return entry;
        }

        internal void Remove(RecentPdfEntry entry)
        {
            var accessList = AccessList;
            if (accessList.ContainsItem(entry.Token))
            {
                accessList.Remove(entry.Token);
            }

            Settings.Values.Remove(entry.Token);
        }
    }
}
