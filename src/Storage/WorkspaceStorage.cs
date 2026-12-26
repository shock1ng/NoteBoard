using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Storage;
using Windows.Storage.AccessCache;

namespace JohnnyboardPdf
{
    // The default library keeps its original LocalSettings index. A portable one
    // carries its own index and never exports device paths or access tokens.
    internal sealed class WorkspaceStorage
    {
        internal const string DirectoryName = "NoteBoardData";
        private const string IndexName = "NoteBoard.json";
        private const string Selection = "WorkspaceDataFolder";
        private const int IndexLimit = 8 * 1024 * 1024;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private readonly SemaphoreSlim indexGate = new SemaphoreSlim(1);
        private readonly Dictionary<string, string> openedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private string revision;
        private string id;

        internal static WorkspaceStorage Current { get; private set; }
        internal static StorageFolder Root => Current?.Folder ?? ApplicationData.Current.LocalFolder;
        // The managed default library lives in Documents so an uninstall keeps it. It is a
        // real external library, yet the user never picked it, so no access token is stored.
        internal static bool IsDefault => Current != null && !HasSelection;
        internal static bool IsCustom => Current != null && HasSelection;
        internal StorageFolder Folder { get; }
        internal Dictionary<string, WorkspaceProject> Projects { get; private set; } =
            new Dictionary<string, WorkspaceProject>(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, PdfNoteSource> Sources { get; private set; } =
            new Dictionary<string, PdfNoteSource>(StringComparer.OrdinalIgnoreCase);

        private WorkspaceStorage(StorageFolder folder) => Folder = folder;

        internal async Task CheckWritableAsync()
        {
            foreach (var folder in new[] { Folder, await Folder.GetFolderAsync(WorkspaceProjectLibrary.FolderName),
                await Folder.GetFolderAsync(InkStore.FolderName) })
            {
                var probe = await folder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".tmp",
                    CreationCollisionOption.FailIfExists);
                await probe.DeleteAsync(StorageDeleteOption.PermanentDelete);
            }
        }

        private static ApplicationDataCompositeValue Saved =>
            ApplicationData.Current.LocalSettings.Values.TryGetValue(Selection, out var selection)
                ? selection as ApplicationDataCompositeValue : null;

        internal static bool HasSelection => Saved != null;

        internal static string DisplayPath(StorageFolder folder) =>
            string.IsNullOrEmpty(folder.Path) ? folder.DisplayName : folder.Path;

        internal static async Task RestoreAsync()
        {
            var saved = Saved;
            if (saved == null)
                return;
            var folder = await StorageApplicationPermissions.FutureAccessList.GetFolderAsync((string)saved["token"]);
            var library = await OpenAsync(folder);
            if (library.id != (string)saved["id"])
                throw new InvalidDataException();
            Current = library;
        }

        // Documents survives an uninstall, so the managed default library lives there and a
        // reinstall finds it again. Nothing here ever deletes or overwrites existing data:
        // an unusable directory is reported and the app stays on the package-local library.
        internal static async Task<DefaultLibraryNotice> EnsureDefaultAsync(
            WorkspaceProjectLibrary library, RecentPdfLibrary recent, bool adoptOnly = false)
        {
            if (HasSelection)
                return null;

            StorageFolder documents;
            StorageFolder existing;
            try
            {
                documents = KnownFolders.DocumentsLibrary;
                existing = await documents.TryGetItemAsync(DirectoryName) as StorageFolder;
            }
            catch (Exception)
            {
                return new DefaultLibraryNotice
                {
                    Message = "无法访问「文档」库，本次使用本机应用数据。请确认系统允许 NoteBoard 访问文档库。"
                };
            }

            if (existing != null)
            {
                try
                {
                    if (await existing.TryGetItemAsync(IndexName) == null)
                        return new DefaultLibraryNotice
                        {
                            Alert = true,
                            Message = "「文档\\" + DirectoryName + "」已存在，但缺少 " + IndexName +
                                "。为避免覆盖，本次继续使用本机应用数据，该目录内容未改动。"
                        };
                    var reopened = await OpenAsync(existing);
                    await reopened.CheckWritableAsync();
                    Current = reopened;
                    return null;
                }
                catch (Exception)
                {
                    return new DefaultLibraryNotice
                    {
                        Alert = true,
                        Message = "「文档\\" + DirectoryName + "」暂时无法打开，本次继续使用本机应用数据，该目录内容未改动。" +
                            "请检查磁盘连接、云盘同步和文件夹权限。"
                    };
                }
            }

            // Resetting from a custom folder must not copy that folder into the default one.
            if (adoptOnly)
                return new DefaultLibraryNotice
                {
                    Message = "「文档」中还没有 " + DirectoryName + "，本次使用本机应用数据。可在设置中选择原来的文件夹。"
                };

            // CopyToAsync writes an empty record for any project whose body file is missing,
            // which would turn a lost file into a silently emptied note. Refuse to migrate
            // unless every notebook and board still has its body. Folders never have one.
            var entries = library.GetEntries().ToArray();
            var bodies = entries.Where(entry => entry.Kind != WorkspaceKind.Folder).ToArray();
            var source = await ApplicationData.Current.LocalFolder
                .TryGetItemAsync(WorkspaceProjectLibrary.FolderName) as StorageFolder;
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (source != null)
                foreach (var file in await source.GetFilesAsync())
                    present.Add(file.Name);
            if (bodies.Any(entry => !present.Contains(entry.Id + ".json")))
                return new DefaultLibraryNotice
                {
                    Alert = true,
                    Message = "本机有项目缺少正文文件，未迁移到「文档」库。本次继续使用本机应用数据，原数据未改动。"
                };

            try
            {
                var migrated = await CopyToAsync(documents, library, recent);
                var folder = await migrated.Folder.GetFolderAsync(WorkspaceProjectLibrary.FolderName);
                foreach (var entry in bodies)
                {
                    var file = await folder.TryGetItemAsync(entry.Id + ".json") as StorageFile;
                    if (file == null)
                        throw new InvalidDataException();
                    WorkspaceProjectLibrary.ParseRecord(await FileIO.ReadTextAsync(file));
                }
                await migrated.CheckWritableAsync();
                Current = migrated;
                return null;
            }
            catch (Exception)
            {
                // A rename may already have published NoteBoardData. Keep it for the next
                // launch to open rather than deleting a directory that may hold valid data.
                return new DefaultLibraryNotice
                {
                    Alert = true,
                    Message = "未能启用「文档\\" + DirectoryName + "」，本次继续使用本机应用数据，原数据未改动。" +
                        "若该目录已生成，可在设置中重新指定它。"
                };
            }
        }

        internal static void Select(WorkspaceStorage library)
        {
            var settings = ApplicationData.Current.LocalSettings.Values;
            var oldToken = Saved?["token"] as string;
            if (library == null)
                settings.Remove(Selection);
            else
            {
                string token = StorageApplicationPermissions.FutureAccessList.Add(library.Folder);
                try
                {
                    settings[Selection] = new ApplicationDataCompositeValue
                    {
                        ["token"] = token, ["id"] = library.id
                    };
                }
                catch
                {
                    ReleaseToken(token);
                    throw;
                }
            }
            Current = library;
            if (oldToken != null && oldToken != Saved?["token"] as string)
                ReleaseToken(oldToken);
        }

        private static void ReleaseToken(string token)
        {
            try
            {
                var list = StorageApplicationPermissions.FutureAccessList;
                if (list.ContainsItem(token))
                    list.Remove(token);
            }
            catch (Exception)
            {
                // A stale permission must not invalidate a completed switch.
            }
        }

        internal static async Task<StorageFolder> FindLibraryAsync(StorageFolder selected)
        {
            var local = ApplicationData.Current.LocalFolder;
            if (selected.IsEqual(local) || (!string.IsNullOrEmpty(local.Path) &&
                selected.Path.StartsWith(local.Path + "\\", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException();
            if (await selected.TryGetItemAsync(IndexName) != null ||
                string.Equals(selected.Name, DirectoryName, StringComparison.OrdinalIgnoreCase))
                return selected;
            var item = await selected.TryGetItemAsync(DirectoryName);
            if (item != null && !(item is StorageFolder))
                throw new InvalidDataException();
            return item as StorageFolder;
        }

        internal static async Task<WorkspaceStorage> OpenAsync(StorageFolder folder)
        {
            var index = await ReadIndexAsync(folder);
            var library = new WorkspaceStorage(folder)
            {
                id = index.GetNamedString("id"),
                revision = index.GetNamedString("revision")
            };
            foreach (var entry in index.GetNamedArray("projects"))
            {
                var item = entry.GetObject();
                string key = item.GetNamedString("id"), name = item.GetNamedString("name");
                string kind = item.GetNamedString("kind");
                if (!Guid.TryParseExact(key, "N", out _) || library.Projects.ContainsKey(key) ||
                    string.IsNullOrWhiteSpace(name) || name.Length > 160 || (kind != "Board" && kind != "Notebook" && kind != "Folder") ||
                    !long.TryParse(item.GetNamedString("opened"), NumberStyles.None, Invariant, out var opened))
                    throw new InvalidDataException();
                library.Projects.Add(key, new WorkspaceProject(key, name,
                    (WorkspaceKind)Enum.Parse(typeof(WorkspaceKind), kind), opened, item.GetNamedString("parent", "")));
            }
            ProjectTree.Validate(library.Projects.Values);
            foreach (var entry in index.GetNamedArray("documents"))
            {
                var item = entry.GetObject();
                string key = item.GetNamedString("sha256"), name = item.GetNamedString("name");
                double pages = item.GetNamedNumber("pages");
                if (key.Length != 64 || !key.All(Uri.IsHexDigit) || library.Sources.ContainsKey(key) ||
                    name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    !(pages >= 1 && pages <= uint.MaxValue) || pages != Math.Truncate(pages))
                    throw new InvalidDataException();
                library.Sources.Add(key, new PdfNoteSource
                {
                    Key = key, Name = name, PageCount = (uint)pages, Imported = true
                });
            }
            // A missing subfolder can mean the sync client hasn't finished yet.
            await folder.GetFolderAsync(WorkspaceProjectLibrary.FolderName);
            await folder.GetFolderAsync(InkStore.FolderName);
            return library;
        }

        private static async Task<JsonObject> ReadIndexAsync(StorageFolder folder)
        {
            var file = await folder.GetFileAsync(IndexName);
            if ((await file.GetBasicPropertiesAsync()).Size > IndexLimit ||
                !JsonObject.TryParse(await FileIO.ReadTextAsync(file), out var index) ||
                index.GetNamedString("format") != "NoteBoard.Workspace" || index.GetNamedNumber("version") != 1 ||
                !Guid.TryParseExact(index.GetNamedString("id"), "N", out _) ||
                !Guid.TryParseExact(index.GetNamedString("revision"), "N", out _))
                throw new InvalidDataException();
            return index;
        }

        internal async Task UpdateAsync(IEnumerable<WorkspaceProject> projects = null,
            IEnumerable<PdfNoteSource> sources = null, string remove = null)
        {
            await indexGate.WaitAsync();
            try
            {
                var nextProjects = new Dictionary<string, WorkspaceProject>(Projects, Projects.Comparer);
                var nextSources = new Dictionary<string, PdfNoteSource>(Sources, Sources.Comparer);
                if (projects != null)
                    foreach (var project in projects)
                        nextProjects[project.Id] = project;
                if (sources != null)
                    foreach (var source in sources)
                        nextSources[source.Key] = source;
                if (remove != null)
                    nextProjects.Remove(remove);

                ProjectTree.Validate(nextProjects.Values);
                var notebooks = new JsonArray();
                foreach (var item in nextProjects.Values)
                    notebooks.Add(new JsonObject
                    {
                        ["id"] = JsonValue.CreateStringValue(item.Id),
                        ["name"] = JsonValue.CreateStringValue(item.Name),
                        ["parent"] = JsonValue.CreateStringValue(item.ParentId),
                        ["kind"] = JsonValue.CreateStringValue(item.Kind.ToString()),
                        ["opened"] = JsonValue.CreateStringValue(item.Opened.ToString(Invariant))
                    });
                var pdfs = new JsonArray();
                foreach (var source in nextSources.Values)
                    pdfs.Add(new JsonObject
                    {
                        ["sha256"] = JsonValue.CreateStringValue(source.Key),
                        ["name"] = JsonValue.CreateStringValue(source.Name),
                        ["pages"] = JsonValue.CreateNumberValue(source.PageCount)
                    });
                string next = Guid.NewGuid().ToString("N");
                var index = new JsonObject
                {
                    ["format"] = JsonValue.CreateStringValue("NoteBoard.Workspace"),
                    ["version"] = JsonValue.CreateNumberValue(1),
                    ["id"] = JsonValue.CreateStringValue(id),
                    ["revision"] = JsonValue.CreateStringValue(next),
                    ["projects"] = notebooks,
                    ["documents"] = pdfs
                };
                string json = index.Stringify();
                if (System.Text.Encoding.UTF8.GetByteCount(json) > IndexLimit)
                    throw new InvalidDataException();
                if (revision != null)
                {
                    var previous = await ReadIndexAsync(Folder);
                    if (previous.GetNamedString("id") != id || previous.GetNamedString("revision") != revision)
                        throw new WorkspaceConflictException();
                }
                await WriteJsonAsync(Folder, IndexName, json, revision == null);
                Projects = nextProjects;
                Sources = nextSources;
                revision = next;
            }
            finally
            {
                indexGate.Release();
            }
        }

        private static async Task<string> StampAsync(StorageFile file)
        {
            if (file == null)
                return "";
            var properties = await file.GetBasicPropertiesAsync();
            return properties.DateModified.UtcDateTime.Ticks.ToString(Invariant) + ":" + properties.Size.ToString(Invariant);
        }

        // Only editor reads establish the baseline; a preview or backup must
        // never silently acknowledge a newer file on behalf of an open editor.
        internal async Task TrackAsync(string name, StorageFile file) =>
            openedFiles[name] = await StampAsync(file);

        internal static async Task ReplaceContentAsync(StorageFolder folder, string name, StorageFile staging)
        {
            var library = Current;
            var previous = await folder.TryGetItemAsync(name) as StorageFile;
            if (library != null && library.openedFiles.TryGetValue(name, out var expected) &&
                expected != await StampAsync(previous))
                throw new WorkspaceFileChangedException(library, folder, name);
            if (staging != null)
                await staging.RenameAsync(name, previous == null ? NameCollisionOption.FailIfExists : NameCollisionOption.ReplaceExisting);
            else if (previous != null)
                await previous.DeleteAsync();
            if (library != null)
                await library.TrackAsync(name, staging);
        }

        internal static async Task CleanStagingAsync(StorageFile file)
        {
            if (file.FileType != ".tmp")
                return;
            try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); }
            catch (Exception) { }
        }

        internal static async Task<StorageFile> WriteJsonAsync(StorageFolder folder, string name, string json, bool createOnly = false)
        {
            var staging = await folder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".tmp",
                CreationCollisionOption.FailIfExists);
            try
            {
                await FileIO.WriteTextAsync(staging, json);
                if (!createOnly && name != IndexName)
                    await ReplaceContentAsync(folder, name, staging);
                else
                    await staging.RenameAsync(name, createOnly ? NameCollisionOption.FailIfExists : NameCollisionOption.ReplaceExisting);
                return staging;
            }
            catch
            {
                await CleanStagingAsync(staging);
                throw;
            }
        }

        internal static async Task<WorkspaceStorage> CopyToAsync(StorageFolder parent,
            WorkspaceProjectLibrary library, RecentPdfLibrary recent)
        {
            // Publish the folder only after both payloads and the index have been written.
            var staging = await parent.CreateFolderAsync("NoteBoard-" + Guid.NewGuid().ToString("N") + ".tmp",
                CreationCollisionOption.FailIfExists);
            try
            {
                var destination = new WorkspaceStorage(staging) { id = Guid.NewGuid().ToString("N") };
                var projects = library.GetEntries().ToArray();
                var projectFolder = await staging.CreateFolderAsync(WorkspaceProjectLibrary.FolderName);
                var previews = await staging.CreateFolderAsync(WorkspaceProjectLibrary.PreviewFolderName);
                var source = await Root.TryGetItemAsync(WorkspaceProjectLibrary.FolderName) as StorageFolder;
                var images = new HashSet<string>(StringComparer.Ordinal);
                foreach (var project in projects)
                {
                    string name = project.Id + ".json";
                    var file = source == null ? null : await source.TryGetItemAsync(name) as StorageFile;
                    if (file != null)
                    {
                        var copy = await file.CopyAsync(projectFolder, name, NameCollisionOption.FailIfExists);
                        var record = WorkspaceProjectLibrary.ParseRecord(await FileIO.ReadTextAsync(copy));
                        images.UnionWith(WorkspaceImages.References(record.Canvas));
                    }
                    else if (Current == null)
                        await WriteJsonAsync(projectFolder, name, WorkspaceProjectLibrary.SerializeRecord("", ""), true);
                    else
                        throw new InvalidDataException();

                    try
                    {
                        var preview = await library.GetPreviewAsync(project);
                        if (preview != null)
                            await preview.CopyAsync(previews, preview.Name, NameCollisionOption.FailIfExists);
                    }
                    catch (Exception)
                    {
                        // Preview files are optional and can be rendered again.
                    }
                }
                // Resolve the exact snapshot that was copied, not a newer live
                // record. An incomplete sync must not publish a broken library.
                foreach (string reference in images)
                    await WorkspaceImages.StoreAsync(staging, await WorkspaceImages.ReadAsync(reference),
                        reference.EndsWith(".jpg", StringComparison.Ordinal));
                var inkFolder = await staging.CreateFolderAsync(InkStore.FolderName);
                var files = await WorkspaceBackup.AnnotationFilesAsync();
                var sources = await WorkspaceBackup.FindSourcesAsync(files, recent);
                foreach (var file in files)
                    await file.CopyAsync(inkFolder, file.Name, NameCollisionOption.FailIfExists);
                await destination.UpdateAsync(projects, sources.Values);
                await staging.RenameAsync(DirectoryName, NameCollisionOption.FailIfExists);
                return destination;
            }
            catch
            {
                try { await staging.DeleteAsync(); }
                catch (Exception) { }
                throw;
            }
        }
    }

    internal sealed class WorkspaceConflictException : IOException
    {
        internal WorkspaceConflictException() : base("资料库索引已在其他设备上更改，请重新打开资料库后重试。") { }
    }

    // Startup keeps working on the package-local library, so the reason is surfaced instead.
    internal sealed class DefaultLibraryNotice
    {
        internal string Message;
        internal bool Alert;
    }

    internal sealed class WorkspaceFileChangedException : IOException
    {
        private readonly WorkspaceStorage library;
        private readonly StorageFolder folder;
        private readonly string name;

        internal WorkspaceFileChangedException(WorkspaceStorage library, StorageFolder folder, string name)
            : base("文件已在其他位置修改，自动保存已暂停。请手动保存以确认。")
        {
            this.library = library;
            this.folder = folder;
            this.name = name;
        }

        internal async Task PreserveAsync()
        {
            var file = await folder.TryGetItemAsync(name) as StorageFile;
            if (file != null)
            {
                var conflicts = await library.Folder.CreateFolderAsync("Conflicts", CreationCollisionOption.OpenIfExists);
                var copy = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-", CultureInfo.InvariantCulture) + name;
                await file.CopyAsync(conflicts, copy, NameCollisionOption.GenerateUniqueName);
            }
            await library.TrackAsync(name, file);
        }
    }
}
