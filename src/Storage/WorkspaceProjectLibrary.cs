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
    internal enum WorkspaceKind { Pdf, Notebook, Board, Folder }

    public sealed class WorkspaceProject : INotifyPropertyChanged
    {
        private string name;
        private ImageSource thumbnail;

        internal WorkspaceProject(RecentPdfEntry pdf)
            : this(pdf.Token, pdf.Name, WorkspaceKind.Pdf, pdf.LastOpened) => Pdf = pdf;

        internal WorkspaceProject(string id, string name, WorkspaceKind kind, long opened, string parent = "")
        {
            Id = id;
            this.name = name;
            Kind = kind;
            Opened = opened;
            ParentId = parent ?? "";
        }

        internal string Id { get; }
        internal string ParentId { get; }
        internal bool IsFolder => Kind == WorkspaceKind.Folder;
        internal bool Collapsed { get; set; }
        internal string Match { get; set; }
        internal uint? MatchPage { get; set; }
        public Windows.UI.Xaml.Thickness Indent { get; internal set; }
        internal WorkspaceProject Row() => Pdf != null ? new WorkspaceProject(Pdf) :
            new WorkspaceProject(Id, Name, Kind, Opened, ParentId);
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
        public string Label => IsFolder ? "文件夹" : Kind == WorkspaceKind.Notebook ? "笔记本" : Kind == WorkspaceKind.Board ? "画板" : "PDF";
        public string Subtitle => Match ?? (Pdf == null || string.IsNullOrEmpty(Pdf.Location) ? Label : Pdf.Location);
        public string Glyph => IsFolder ? (Collapsed ? "\uE76C" : "\uE70D") :
            Kind == WorkspaceKind.Notebook ? "\uE82D" : Kind == WorkspaceKind.Board ? "\uE7C3" : "\uEA90";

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
        internal const string FolderName = "WorkspaceProjects";
        internal const string PreviewFolderName = "WorkspacePreviews";
        private const int EmbeddedVersion = 1;
        private const int LinkedVersion = 2;
        private static ApplicationDataContainer Index => ApplicationData.Current.LocalSettings.CreateContainer(
            FolderName, ApplicationDataCreateDisposition.Always);

        internal IEnumerable<WorkspaceProject> GetEntries()
        {
            if (WorkspaceStorage.Current is WorkspaceStorage external)
            {
                foreach (var project in external.Projects.Values)
                    yield return project;
                yield break;
            }
            foreach (var pair in Index.Values)
            {
                if (!Guid.TryParseExact(pair.Key, "N", out _) || !(pair.Value is ApplicationDataCompositeValue entry) ||
                    !entry.TryGetValue("name", out var name) || !(name is string title) ||
                    !entry.TryGetValue("type", out var type) || !(type is int kind) ||
                    (kind != (int)WorkspaceKind.Notebook && kind != (int)WorkspaceKind.Board && kind != (int)WorkspaceKind.Folder) ||
                    !entry.TryGetValue("opened", out var opened) || !(opened is long time))
                    continue;
                entry.TryGetValue("parent", out var parent);
                yield return new WorkspaceProject(pair.Key, title, (WorkspaceKind)kind, time, parent as string);
            }
        }

        internal async Task<WorkspaceProject> CreateAsync(WorkspaceKind kind, string parent = "", string title = null)
        {
            if (kind == WorkspaceKind.Pdf)
                throw new ArgumentOutOfRangeException(nameof(kind));
            var names = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            var entries = new List<WorkspaceProject>(GetEntries());
            if (parent != "" && !entries.Exists(p => p.IsFolder && p.Id == parent))
                throw new InvalidDataException("目标文件夹不存在。");
            foreach (var entry in entries)
                names.Add(entry.Name);
            var project = new WorkspaceProject(Guid.NewGuid().ToString("N"),
                title ?? NextName(kind, names), kind, DateTime.UtcNow.Ticks, parent);
            return await AddAsync(project, null);
        }

        // Publish an entry only after its initial content is safely on disk.
        internal async Task<WorkspaceProject> AddAsync(WorkspaceProject project, string initialRecord)
        {
            var external = WorkspaceStorage.Current;
            if (external == null && initialRecord == null)
                return StoreLocal(project);
            if (initialRecord != null)
            {
                var data = ParseRecord(initialRecord);
                initialRecord = SerializeRecord(data.Markdown, await WorkspaceImages.ExternalizeAsync(data.Canvas));
            }
            var folder = await WorkspaceStorage.Root.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
            var created = await WorkspaceStorage.WriteJsonAsync(folder, project.Id + ".json",
                initialRecord ?? SerializeRecord("", ""), true);
            try
            {
                if (external == null) return StoreLocal(project);
                await external.UpdateAsync(new[] { project });
            }
            catch
            {
                try { await created.DeleteAsync(); }
                catch (Exception) { }
                throw;
            }
            return project;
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

        internal WorkspaceProject Open(WorkspaceProject project)
        {
            var opened = new WorkspaceProject(project.Id, project.Name, project.Kind, DateTime.UtcNow.Ticks, project.ParentId);
            if (WorkspaceStorage.Current == null)
                return StoreLocal(opened);
            // Merely viewing a synced project should not generate a cloud write.
            WorkspaceStorage.Current.Projects[project.Id] = opened;
            return opened;
        }

        internal async Task<WorkspaceProject> RenameAsync(WorkspaceProject project, string name, string parent = null)
        {
            if (parent != null)
            {
                foreach (var ancestor in new ProjectTree(GetEntries()).Ancestors(parent))
                    if (ancestor.Id == project.Id) throw new InvalidDataException("不能移动到自己的子目录。");
            }
            var renamed = new WorkspaceProject(project.Id, name, project.Kind, project.Opened, parent ?? project.ParentId);
            if (WorkspaceStorage.Current == null)
                return StoreLocal(renamed);
            await WorkspaceStorage.Current.UpdateAsync(new[] { renamed });
            return renamed;
        }

        internal static WorkspaceProject StoreLocal(WorkspaceProject project)
        {
            Index.Values[project.Id] = new ApplicationDataCompositeValue
            {
                { "name", project.Name }, { "type", (int)project.Kind }, { "opened", project.Opened },
                { "parent", project.ParentId }
            };
            return project;
        }

        internal static void Unindex(WorkspaceProject project) => Index.Values.Remove(project.Id);

        internal async Task<(string Markdown, string Canvas)> ReadAsync(WorkspaceProject project, bool forEditing = false)
        {
            var external = WorkspaceStorage.Current;
            var folder = await WorkspaceStorage.Root.TryGetItemAsync(FolderName) as StorageFolder;
            var file = folder == null ? null : await folder.TryGetItemAsync(project.Id + ".json") as StorageFile;
            if (file == null && external != null)
                throw new FileNotFoundException();
            if (file == null)
                return (string.Empty, string.Empty);
            if (external != null && (await file.GetBasicPropertiesAsync()).Size > 160L * 1024 * 1024)
                throw new InvalidDataException();
            if (external != null && forEditing)
                await external.TrackAsync(file.Name, file);
            return ParseRecord(await FileIO.ReadTextAsync(file));
        }

        internal static (string Markdown, string Canvas) ParseRecord(string json)
        {
            var record = JsonObject.Parse(json);
            double version = record.GetNamedNumber("version", 0);
            if (version != EmbeddedVersion && version != LinkedVersion)
                throw new InvalidDataException();
            if (!record.ContainsKey("markdown") && !record.ContainsKey("canvas"))
                throw new InvalidDataException();
            return (record.ContainsKey("markdown") ? record.GetNamedString("markdown") : "",
                record.ContainsKey("canvas") ? record.GetNamedString("canvas") : "");
        }

        internal static string SerializeRecord(string markdown, string canvas)
        {
            // Older builds skip objects they cannot decode. They must reject a
            // linked project instead of silently dropping images on the next save.
            bool linked = canvas != null && canvas.Contains("\"nbasset:");
            return new JsonObject
            {
                ["version"] = JsonValue.CreateNumberValue(linked ? LinkedVersion : EmbeddedVersion),
                ["markdown"] = JsonValue.CreateStringValue(markdown ?? ""),
                ["canvas"] = JsonValue.CreateStringValue(canvas ?? "")
            }.Stringify();
        }

        internal async Task WriteAsync(WorkspaceProject project, string markdown, string canvas)
        {
            var root = WorkspaceStorage.Root;
            canvas = await WorkspaceImages.ExternalizeAsync(canvas);
            if (canvas?.Length > CreativeCanvas.MaxJsonLength) throw new InvalidDataException();
            string record = SerializeRecord(markdown, canvas);
            if (Encoding.UTF8.GetByteCount(record) > 160 * 1024 * 1024)
                throw new MainPage.WorkspaceActionException("项目正文过大，请拆分后再保存。");
            var folder = await root.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
            if (!root.IsEqual(WorkspaceStorage.Root)) throw new WorkspaceConflictException();
            await WorkspaceStorage.WriteJsonAsync(folder, project.Id + ".json", record);
        }

        internal async Task RemoveAsync(WorkspaceProject project)
        {
            if (project.IsFolder)
                foreach (var child in GetEntries())
                    if (child.ParentId == project.Id) throw new InvalidDataException("文件夹不为空。");
            var external = WorkspaceStorage.Current;
            var folder = await WorkspaceStorage.Root.TryGetItemAsync(FolderName) as StorageFolder;
            var file = folder == null ? null : await folder.TryGetItemAsync(project.Id + ".json") as StorageFile;
            if (external != null)
                await external.UpdateAsync(remove: project.Id);
            try
            {
                if (file != null)
                    await file.DeleteAsync();
            }
            catch
            {
                if (external != null)
                    await external.UpdateAsync(new[] { project });
                throw;
            }
            if (external == null)
                Unindex(project);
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

        // A PDF preview contains the original document's first page and stays local.
        private static StorageFolder PreviewRoot(WorkspaceProject project) =>
            project.Pdf == null ? WorkspaceStorage.Root : ApplicationData.Current.LocalFolder;

        internal async Task<StorageFile> GetPreviewAsync(WorkspaceProject project)
        {
            var root = PreviewRoot(project);
            var folder = await root.TryGetItemAsync(PreviewFolderName) as StorageFolder;
            var preview = folder == null ? null : await folder.TryGetItemAsync(PreviewName(project) + ".png") as StorageFile;
            if (preview == null || project.Kind != WorkspaceKind.Notebook)
                return preview;

            var projects = await root.TryGetItemAsync(FolderName) as StorageFolder;
            var canvas = projects == null ? null : await projects.TryGetItemAsync(project.Id + ".json") as StorageFile;
            if (canvas != null && (await canvas.GetBasicPropertiesAsync()).DateModified >
                (await preview.GetBasicPropertiesAsync()).DateModified)
                return null;
            return preview;
        }

        internal async Task<StorageFile> CreatePreviewAsync(WorkspaceProject project)
        {
            var folder = await PreviewRoot(project).CreateFolderAsync(PreviewFolderName, CreationCollisionOption.OpenIfExists);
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
