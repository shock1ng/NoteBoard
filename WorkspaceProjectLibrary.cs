using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Storage;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    internal enum WorkspaceKind { Pdf, Notebook, Board }

    public sealed class WorkspaceProject : INotifyPropertyChanged
    {
        private string name;
        private ImageSource thumbnail;

        internal WorkspaceProject(RecentPdfEntry pdf)
            : this(pdf.Token, pdf.Name, WorkspaceKind.Pdf, pdf.LastOpened) => Pdf = pdf;

        internal WorkspaceProject(string id, string name, WorkspaceKind kind, long opened)
        {
            Id = id;
            this.name = name;
            Kind = kind;
            Opened = opened;
        }

        internal string Id { get; }
        internal WorkspaceKind Kind { get; }
        internal RecentPdfEntry Pdf { get; }
        internal long Opened { get; }
        public string Key => (Kind == WorkspaceKind.Pdf ? "p:" : "c:") + Id;
        public string Name
        {
            get => name;
            internal set
            {
                if (string.Equals(name, value, StringComparison.Ordinal))
                    return;
                name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }
        public string Label => Kind == WorkspaceKind.Notebook ? "笔记本" : Kind == WorkspaceKind.Board ? "画板" : "PDF";
        public string Subtitle => Pdf == null || string.IsNullOrEmpty(Pdf.Location) ? Label : Pdf.Location;
        public string Glyph => Kind == WorkspaceKind.Notebook ? "\uE82D" : Kind == WorkspaceKind.Board ? "\uE7C3" : "\uEA90";

        public ImageSource Thumbnail
        {
            get => thumbnail;
            internal set
            {
                thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    internal sealed class WorkspaceProjectLibrary
    {
        private const string FolderName = "WorkspaceProjects";
        private const string PreviewFolderName = "WorkspacePreviews";
        private const int CreativeVersion = 1;
        private static ApplicationDataContainer Index => ApplicationData.Current.LocalSettings.CreateContainer(
            FolderName, ApplicationDataCreateDisposition.Always);

        internal IEnumerable<WorkspaceProject> GetEntries()
        {
            foreach (var pair in Index.Values)
            {
                if (!Guid.TryParseExact(pair.Key, "N", out _) || !(pair.Value is ApplicationDataCompositeValue entry) ||
                    !entry.TryGetValue("name", out var name) || !(name is string title) ||
                    !entry.TryGetValue("type", out var type) || !(type is int kind) ||
                    (kind != (int)WorkspaceKind.Notebook && kind != (int)WorkspaceKind.Board) ||
                    !entry.TryGetValue("opened", out var opened) || !(opened is long time))
                    continue;
                yield return new WorkspaceProject(pair.Key, title, (WorkspaceKind)kind, time);
            }
        }

        internal WorkspaceProject Create(WorkspaceKind kind)
        {
            if (kind == WorkspaceKind.Pdf)
                throw new ArgumentOutOfRangeException(nameof(kind));
            var names = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var entry in GetEntries())
                names.Add(entry.Name);
            var project = new WorkspaceProject(Guid.NewGuid().ToString("N"),
                NextName(kind, names), kind, DateTime.UtcNow.Ticks);
            return Store(project);
        }

        internal static string NextName(WorkspaceKind kind, ISet<string> names)
        {
            string prefix = kind == WorkspaceKind.Notebook ? "有所想记 - " : "有所想画 - ";
            for (long n = 0; ; n++)
            {
                var name = prefix + n.ToString("D2", CultureInfo.InvariantCulture);
                if (!names.Contains(name))
                    return name;
            }
        }

        internal WorkspaceProject Open(WorkspaceProject project) =>
            Store(new WorkspaceProject(project.Id, project.Name, project.Kind, DateTime.UtcNow.Ticks));

        internal WorkspaceProject Rename(WorkspaceProject project, string name) =>
            Store(new WorkspaceProject(project.Id, name, project.Kind, project.Opened));

        private static WorkspaceProject Store(WorkspaceProject project)
        {
            Index.Values[project.Id] = new ApplicationDataCompositeValue
            {
                { "name", project.Name }, { "type", (int)project.Kind }, { "opened", project.Opened }
            };
            return project;
        }

        internal async Task<(string Markdown, string Canvas)> ReadAsync(WorkspaceProject project)
        {
            var folder = await ApplicationData.Current.LocalFolder.TryGetItemAsync(FolderName) as StorageFolder;
            var file = folder == null ? null : await folder.TryGetItemAsync(project.Id + ".json") as StorageFile;
            if (file == null)
                return (string.Empty, string.Empty);
            var record = JsonObject.Parse(await FileIO.ReadTextAsync(file));
            if (record.GetNamedNumber("version", 0) != CreativeVersion)
                throw new InvalidDataException();
            return (record.GetNamedString("markdown", ""), record.GetNamedString("canvas", ""));
        }

        internal async Task WriteAsync(WorkspaceProject project, string markdown, string canvas)
        {
            var record = new JsonObject
            {
                ["version"] = JsonValue.CreateNumberValue(CreativeVersion),
                ["markdown"] = JsonValue.CreateStringValue(markdown ?? ""),
                ["canvas"] = JsonValue.CreateStringValue(canvas ?? "")
            };
            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
            var staging = await folder.CreateFileAsync(project.Id + ".tmp", CreationCollisionOption.ReplaceExisting);
            await FileIO.WriteTextAsync(staging, record.Stringify());
            await staging.RenameAsync(project.Id + ".json", NameCollisionOption.ReplaceExisting);
        }

        internal async Task RemoveAsync(WorkspaceProject project)
        {
            var folder = await ApplicationData.Current.LocalFolder.TryGetItemAsync(FolderName) as StorageFolder;
            var file = folder == null ? null : await folder.TryGetItemAsync(project.Id + ".json") as StorageFile;
            if (file != null)
                await file.DeleteAsync();
            Index.Values.Remove(project.Id);
            try
            {
                var thumbnail = await GetPreviewAsync(project);
                if (thumbnail != null)
                    await thumbnail.DeleteAsync();
            }
            catch (Exception)
            {
                // The preview can be regenerated and must not block project removal.
            }
        }

        internal async Task<StorageFile> GetPreviewAsync(WorkspaceProject project)
        {
            var folder = await ApplicationData.Current.LocalFolder.TryGetItemAsync(PreviewFolderName) as StorageFolder;
            var preview = folder == null ? null : await folder.TryGetItemAsync(PreviewName(project) + ".png") as StorageFile;
            if (preview == null || project.Kind != WorkspaceKind.Notebook)
                return preview;

            var projects = await ApplicationData.Current.LocalFolder.TryGetItemAsync(FolderName) as StorageFolder;
            var canvas = projects == null ? null : await projects.TryGetItemAsync(project.Id + ".json") as StorageFile;
            if (canvas != null && (await canvas.GetBasicPropertiesAsync()).DateModified >
                (await preview.GetBasicPropertiesAsync()).DateModified)
                return null;
            return preview;
        }

        internal async Task<StorageFile> CreatePreviewAsync(WorkspaceProject project)
        {
            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(PreviewFolderName, CreationCollisionOption.OpenIfExists);
            return await folder.CreateFileAsync(PreviewName(project) + ".tmp", CreationCollisionOption.GenerateUniqueName);
        }

        internal Task CommitPreviewAsync(WorkspaceProject project, StorageFile file) =>
            file.RenameAsync(PreviewName(project) + ".png", NameCollisionOption.ReplaceExisting).AsTask();

        private static string PreviewName(WorkspaceProject project)
        {
            string key = project.Kind == WorkspaceKind.Notebook ? "notebook-fit-2:" + project.Key : project.Key;
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(key)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }
}
