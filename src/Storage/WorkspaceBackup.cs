using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Storage;
using Windows.UI.Input.Inking;

namespace JohnnyboardPdf
{
    internal sealed class PdfNoteSource
    {
        internal string Key;
        internal string Name;
        internal uint PageCount;
        internal bool Imported;

        private static ApplicationDataContainer Index => ApplicationData.Current.LocalSettings.CreateContainer(
            "PdfNoteSources", ApplicationDataCreateDisposition.Always);

        internal static IEnumerable<PdfNoteSource> Sources()
        {
            if (WorkspaceStorage.Current is WorkspaceStorage external)
            {
                foreach (var source in external.Sources.Values)
                    yield return source;
                yield break;
            }
            foreach (var entry in Index.Values)
                if (entry.Value is ApplicationDataCompositeValue data &&
                    data.TryGetValue("name", out var name) && name is string fileName &&
                    data.TryGetValue("pages", out var pages) && pages is uint count)
                    yield return new PdfNoteSource
                    {
                        Key = entry.Key, Name = fileName, PageCount = count,
                        Imported = data.TryGetValue("imported", out var value) && value is bool restored && restored
                    };
        }

        internal Task RememberAsync()
        {
            if (WorkspaceStorage.Current is WorkspaceStorage external)
                return external.UpdateAsync(sources: new[] { this });
            RememberLocal();
            return Task.CompletedTask;
        }

        internal void RememberLocal()
        {
            Index.Values[Key] = new ApplicationDataCompositeValue
            {
                ["name"] = Name, ["pages"] = PageCount, ["imported"] = Imported
            };
        }

        internal static void Forget(string key) => Index.Values.Remove(key);

        internal static bool Known(string key) =>
            WorkspaceStorage.Current?.Sources.ContainsKey(key) ?? Index.Values.ContainsKey(key);

        internal bool MatchesName(string name, uint count) => Imported && PageCount == count &&
            !string.IsNullOrEmpty(Name) && string.Equals(Name, name, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class WorkspaceBackup
    {
        private const string Format = "NoteBoard.WorkspaceBackup";
        private const int MB = 1024 * 1024;
        private const int MaxEntries = 20000;
        // Images are stored without ZIP compression and streamed one at a time.
        // Keep the original expansion budget for text, ink and old embedded data.
        private const long MaxDocuments = 2048L * MB;
        private const long MaxTotal = 16L * 1024 * MB;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly Dictionary<WorkspaceProject, StorageFile> projects = new Dictionary<WorkspaceProject, StorageFile>();
        private readonly Dictionary<string, StorageFile> images = new Dictionary<string, StorageFile>(StringComparer.Ordinal);
        private readonly Dictionary<PdfNoteSource, List<StorageFile>> documents = new Dictionary<PdfNoteSource, List<StorageFile>>();
        private readonly HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> restoredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly StorageFolder staging;
        private readonly WorkspaceProjectLibrary library;

        internal WorkspaceBackup(StorageFolder staging, WorkspaceProjectLibrary library)
        {
            this.staging = staging;
            this.library = library;
        }

        internal int ProjectCount => projects.Count;
        internal int PdfCount => documents.Count;
        internal int Skipped { get; private set; }
        internal bool Restored(string key) => restoredKeys.Contains(key);

        internal static async Task WriteAsync(Stream output, WorkspaceProjectLibrary library, RecentPdfLibrary recent,
            WorkspaceProject only)
        {
            var projects = new JsonArray();
            var pdfs = new JsonArray();
            var references = new HashSet<string>(StringComparer.Ordinal);
            long written = 0;
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
            {
                foreach (var project in only == null ? library.GetEntries() : new[] { only })
                {
                    var content = await library.ReadAsync(project);
                    CreativeCanvas.ValidateBackup(content.Canvas);
                    references.UnionWith(WorkspaceImages.References(content.Canvas));
                    var record = WorkspaceProjectLibrary.SerializeRecord(content.Markdown, content.Canvas);
                    int length = Utf8.GetByteCount(record);
                    if (length > 160 * MB || (written += length) > MaxDocuments ||
                        references.Count + projects.Count + 2 > MaxEntries)
                        throw BackupLimit();
                    var path = "projects/" + projects.Count.ToString(Invariant) + ".json";
                    using (var writer = new StreamWriter(zip.CreateEntry(path, CompressionLevel.Fastest).Open(), Utf8))
                        await writer.WriteAsync(record);
                    projects.Add(new JsonObject
                    {
                        ["id"] = JsonValue.CreateStringValue(project.Id),
                        ["parent"] = JsonValue.CreateStringValue(only == null ? project.ParentId : ""),
                        ["name"] = JsonValue.CreateStringValue(project.Name),
                        ["kind"] = JsonValue.CreateStringValue(project.Kind.ToString())
                    });
                }
                foreach (string reference in references)
                {
                    string path = "images/" + WorkspaceImages.FileName(reference);
                    var bytes = await WorkspaceImages.ReadAsync(reference);
                    if ((written += bytes.Length) > MaxTotal) throw BackupLimit();
                    using (var file = zip.CreateEntry(path, CompressionLevel.NoCompression).Open())
                        await file.WriteAsync(bytes, 0, bytes.Length);
                }
                if (only == null)
                {
                    await InkStore.StorageGate.WaitAsync();
                    try
                    {
                        var files = await AnnotationFilesAsync();
                        var sources = await FindSourcesAsync(files, recent);
                        foreach (var group in files.GroupBy(f => f.Name.Substring(0, 64).ToLowerInvariant()))
                        {
                            uint last = group.Max(f => { InkStore.TryParseFile(f.Name, out uint index); return index + 1; });
                            sources.TryGetValue(group.Key, out var source);
                            pdfs.Add(await InkStore.WriteDocumentAsync(zip, "documents/" + pdfs.Count.ToString(Invariant)
                                + "/", group, group.Key, source?.Name ?? "", Math.Max(source?.PageCount ?? 0, last)));
                        }
                    }
                    finally
                    {
                        InkStore.StorageGate.Release();
                    }
                }
                var manifest = new JsonObject
                {
                    ["format"] = JsonValue.CreateStringValue(Format),
                    ["version"] = JsonValue.CreateNumberValue(references.Count == 0 ? 1 : 2),
                    ["projects"] = projects, ["documents"] = pdfs
                };
                using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open(), Utf8))
                    await writer.WriteAsync(manifest.Stringify());
            }
        }

        internal static async Task<StorageFile[]> AnnotationFilesAsync()
        {
            var folder = await WorkspaceStorage.Root.TryGetItemAsync(InkStore.FolderName) as StorageFolder;
            return folder == null ? Array.Empty<StorageFile>() :
                (await folder.GetFilesAsync()).Where(f => InkStore.TryParseFile(f.Name, out _)).ToArray();
        }

        internal static async Task<Dictionary<string, PdfNoteSource>> FindSourcesAsync(StorageFile[] files,
            RecentPdfLibrary recent)
        {
            var keys = new HashSet<string>(files.Select(f => f.Name.Substring(0, 64)), StringComparer.OrdinalIgnoreCase);
            var sources = PdfNoteSource.Sources().Where(s => keys.Contains(s.Key))
                .ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
            keys.ExceptWith(sources.Keys);
            if (keys.Count > 0)
                await IdentifyLegacySourcesAsync(recent, sources, keys);
            return sources;
        }

        // Before 0.1.18 only the PDF hash survived in the ISF filename.
        private static async Task IdentifyLegacySourcesAsync(RecentPdfLibrary recent,
            Dictionary<string, PdfNoteSource> sources, HashSet<string> unknown)
        {
            foreach (var entry in recent.GetEntries())
            {
                if (unknown.Count == 0)
                    break;
                try
                {
                    var file = await recent.OpenAsync(entry);
                    var key = (await PdfDocumentSession.GetFileKeyAsync(file, CancellationToken.None)).ToLowerInvariant();
                    if (!unknown.Contains(key))
                        continue;
                    var pdf = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
                    var source = new PdfNoteSource { Key = key, Name = file.Name, PageCount = pdf.PageCount };
                    sources[key] = source;
                    unknown.Remove(key);
                    await source.RememberAsync();
                }
                catch (Exception)
                {
                    // Missing or moved originals still have a restorable hash-only backup.
                }
            }
        }

        internal async Task StageAsync(Stream input)
        {
            if (!input.CanSeek || input.Length > MaxTotal + 32L * MB)
                throw new InvalidDataException();
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, true))
            {
                ValidateSize(zip);
                var manifest = JsonObject.Parse(await ReadJsonAsync(Take(zip, "manifest.json", 4 * MB)));
                string format = manifest.GetNamedString("format");
                double version = manifest.GetNamedNumber("version");
                if (version != 1 && !(version == 2 && format == Format))
                    throw new InvalidDataException();
                if (format == "JohnnyboardPdf.InkBackup")
                    await StageDocumentAsync(zip, "", manifest);
                else if (format == Format)
                {
                    var names = new HashSet<string>(library.GetEntries().Select(p => p.Name), StringComparer.CurrentCultureIgnoreCase);
                    var records = manifest.GetNamedArray("projects");
                    var ids = new Dictionary<string, string>();
                    foreach (var value in records)
                    {
                        var id = value.GetObject().GetNamedString("id", "");
                        if (id == "") continue;
                        if (!Guid.TryParseExact(id, "N", out _) || ids.ContainsKey(id)) throw new InvalidDataException();
                        ids.Add(id, Guid.NewGuid().ToString("N"));
                    }
                    int i = 0;
                    foreach (var value in records)
                    {
                        var item = value.GetObject();
                        var kind = item.GetNamedString("kind");
                        var name = item.GetNamedString("name");
                        if ((kind != "Board" && kind != "Notebook" && kind != "Folder") || string.IsNullOrWhiteSpace(name) || name.Length > 160)
                            throw new InvalidDataException();
                        var title = name;
                        for (int n = 1; !names.Add(title); n++)
                            title = name.Substring(0, Math.Min(name.Length, 144)) + "（恢复 " + n.ToString(Invariant) + "）";
                        string id = item.GetNamedString("id", ""), parent = item.GetNamedString("parent", "");
                        if (parent != "" && !ids.ContainsKey(parent)) throw new InvalidDataException();
                        var project = new WorkspaceProject(id == "" ? Guid.NewGuid().ToString("N") : ids[id], title,
                            (WorkspaceKind)Enum.Parse(typeof(WorkspaceKind), kind), DateTime.UtcNow.Ticks, parent == "" ? "" : ids[parent]);
                        var entry = Take(zip, "projects/" + (i++).ToString(Invariant) + ".json", 160 * MB);
                        var file = await ExtractAsync(entry, project.Id + ".json");
                        var content = WorkspaceProjectLibrary.ParseRecord(await FileIO.ReadTextAsync(file));
                        CreativeCanvas.ValidateBackup(content.Canvas);
                        foreach (string reference in WorkspaceImages.References(content.Canvas))
                        {
                            if (version != 2) throw new InvalidDataException();
                            if (images.ContainsKey(reference)) continue;
                            string imageName = WorkspaceImages.FileName(reference);
                            var image = await ExtractAsync(Take(zip, "images/" + imageName, WorkspaceImages.MaxBytes), imageName);
                            await WorkspaceImages.ReadCheckedAsync(image, reference);
                            images.Add(reference, image);
                        }
                        projects.Add(project, file);
                    }
                    ProjectTree.Validate(projects.Keys);
                    i = 0;
                    foreach (var value in manifest.GetNamedArray("documents"))
                        await StageDocumentAsync(zip, "documents/" + (i++).ToString(Invariant) + "/", value.GetObject());
                }
                else
                    throw new InvalidDataException();
                if (used.Count != zip.Entries.Count)
                    throw new InvalidDataException();
            }
        }

        private static Exception BackupLimit() => new MainPage.WorkspaceActionException(
            "备份内容过多。单个备份最多 16 GiB（其中正文和批注合计 2 GiB）、2 万个文件，请按项目分别备份。");

        internal static void ValidateSize(ZipArchive zip)
        {
            if (zip.Entries.Count > MaxEntries)
                throw BackupLimit();
            long remaining = MaxTotal;
            long documents = MaxDocuments;
            foreach (var entry in zip.Entries)
            {
                bool image = entry.FullName.StartsWith("images/", StringComparison.Ordinal);
                int max = entry.FullName == "manifest.json" ? 4 :
                    entry.FullName.StartsWith("projects/", StringComparison.Ordinal) ? 160 :
                    image ? WorkspaceImages.MaxBytes / MB :
                    entry.FullName.EndsWith(".isf", StringComparison.Ordinal) ? 64 : 8;
                if (entry.Length <= 0 || entry.FullName.Length > 128 ||
                    (image && entry.CompressedLength < entry.Length / 16))
                    throw new InvalidDataException();
                if (entry.Length > remaining || entry.Length > max * MB || (!image && entry.Length > documents))
                    throw BackupLimit();
                remaining -= entry.Length;
                if (!image) documents -= entry.Length;
            }
        }

        private ZipArchiveEntry Take(ZipArchive zip, string path, int limit)
        {
            // Only canonical names computed from the manifest are ever consumed.
            var entry = zip.GetEntry(path);
            if (entry == null || entry.Length > limit || !used.Add(path))
                throw new InvalidDataException();
            return entry;
        }

        private static async Task<string> ReadJsonAsync(ZipArchiveEntry entry)
        {
            using (var memory = new MemoryStream())
            {
                await CopyBoundedAsync(entry, memory);
                return Utf8.GetString(memory.ToArray()).TrimStart('\uFEFF');
            }
        }

        private async Task<StorageFile> ExtractAsync(ZipArchiveEntry entry, string safeName)
        {
            var file = await staging.CreateFileAsync(safeName, CreationCollisionOption.FailIfExists);
            using (var output = (await file.OpenAsync(FileAccessMode.ReadWrite)).AsStreamForWrite())
                await CopyBoundedAsync(entry, output);
            return file;
        }

        private static async Task CopyBoundedAsync(ZipArchiveEntry entry, Stream output)
        {
            var buffer = new byte[65536];
            long remaining = entry.Length;
            using (var stream = entry.Open())
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) != 0)
                {
                    if ((remaining -= read) < 0)
                        throw new InvalidDataException();
                    await output.WriteAsync(buffer, 0, read);
                }
                if (remaining != 0)
                    throw new InvalidDataException();
            }
        }

        private async Task StageDocumentAsync(ZipArchive zip, string prefix, JsonObject record)
        {
            string key = record.GetNamedString("sourcePdfSha256").ToLowerInvariant();
            string name = record.GetNamedString("sourcePdfName");
            double count = record.GetNamedNumber("pageCount");
            if (key.Length != 64 || !key.All(Uri.IsHexDigit) || documents.Keys.Any(d => d.Key == key) ||
                name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                count < 1 || count > uint.MaxValue || count != Math.Truncate(count))
                throw new InvalidDataException();
            var source = new PdfNoteSource { Key = key, Name = name, PageCount = (uint)count, Imported = true };
            var files = new List<StorageFile>();
            foreach (string extension in new[] { ".isf", ".json" })
            {
                bool ink = extension == ".isf";
                var numbers = ink ? record.GetNamedArray("annotatedPages") : record.GetNamedArray("textPages", new JsonArray());
                foreach (var number in numbers)
                {
                    double n = number.GetNumber();
                    if (n < 1 || n > count || n != Math.Truncate(n))
                        throw new InvalidDataException();
                    string path = prefix + "pages/" + ((uint)n).ToString(Invariant) + extension;
                    string destination = key + "-" + ((uint)n - 1).ToString(Invariant) + extension;
                    var file = await ExtractAsync(Take(zip, path, (ink ? 64 : 8) * MB), destination);
                    if (ink)
                    {
                        var strokes = new InkStrokeContainer();
                        using (var stream = await file.OpenSequentialReadAsync())
                            await strokes.LoadAsync(stream);
                        if (strokes.GetStrokes().Count == 0)
                            throw new InvalidDataException();
                    }
                    else
                        PdfTextNote.Parse(await FileIO.ReadTextAsync(file));
                    files.Add(file);
                }
            }
            if (files.Count > 0)
                documents.Add(source, files);
        }

        internal async Task CommitAsync()
        {
            var committed = new List<WorkspaceProject>();
            var created = new List<StorageFile>();
            var indexed = new List<PdfNoteSource>();
            var oldSources = PdfNoteSource.Sources().ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
            await InkStore.StorageGate.WaitAsync();
            try
            {
                var external = WorkspaceStorage.Current;
                var root = WorkspaceStorage.Root;
                var projectFolder = await root.CreateFolderAsync(WorkspaceProjectLibrary.FolderName, CreationCollisionOption.OpenIfExists);
                var inkFolder = await root.CreateFolderAsync(InkStore.FolderName, CreationCollisionOption.OpenIfExists);
                // Shared blobs may already be referenced by a different project,
                // undo history, or a conflict copy. Never roll those files back.
                foreach (var pair in images)
                    await WorkspaceImages.StoreAsync(root, await WorkspaceImages.ReadCheckedAsync(pair.Value, pair.Key),
                        pair.Key.EndsWith(".jpg", StringComparison.Ordinal));
                var existing = new HashSet<string>((await AnnotationFilesAsync()).Select(f => f.Name.Substring(0, 64)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var pair in documents)
                {
                    if (existing.Contains(pair.Key.Key))
                    {
                        Skipped++;
                        continue;
                    }
                    foreach (var file in pair.Value)
                        created.Add(await file.CopyAsync(inkFolder, file.Name, NameCollisionOption.FailIfExists));
                    if (external == null)
                        pair.Key.RememberLocal();
                    indexed.Add(pair.Key);
                    restoredKeys.Add(pair.Key.Key);
                }
                foreach (var pair in projects)
                {
                    created.Add(await pair.Value.CopyAsync(projectFolder, pair.Value.Name, NameCollisionOption.FailIfExists));
                    if (external == null)
                        committed.Add(WorkspaceProjectLibrary.StoreLocal(pair.Key));
                }
                if (external != null && (projects.Count > 0 || indexed.Count > 0))
                    await external.UpdateAsync(projects.Keys, indexed);
            }
            catch
            {
                foreach (var project in committed)
                    WorkspaceProjectLibrary.Unindex(project);
                if (WorkspaceStorage.Current == null)
                {
                    foreach (var source in indexed)
                    {
                        if (oldSources.TryGetValue(source.Key, out var old))
                            old.RememberLocal();
                        else
                            PdfNoteSource.Forget(source.Key);
                    }
                }
                await RollbackAsync(created);
                throw;
            }
            finally
            {
                InkStore.StorageGate.Release();
            }
        }

        internal static async Task<bool> AttachByNameAsync(PdfNoteSource source, string key, string name, uint count)
        {
            if (!source.MatchesName(name, count) || key.Length != 64 || !key.All(Uri.IsHexDigit) ||
                string.Equals(key, source.Key, StringComparison.OrdinalIgnoreCase))
                return false;
            await InkStore.StorageGate.WaitAsync();
            var created = new List<StorageFile>();
            try
            {
                var files = await AnnotationFilesAsync();
                if (files.Any(f => f.Name.StartsWith(key + "-", StringComparison.OrdinalIgnoreCase)))
                    return false;
                var folder = await WorkspaceStorage.Root.GetFolderAsync(InkStore.FolderName);
                foreach (var file in files.Where(f => f.Name.StartsWith(source.Key + "-", StringComparison.OrdinalIgnoreCase)))
                    created.Add(await file.CopyAsync(folder, key + file.Name.Substring(64), NameCollisionOption.FailIfExists));
                if (created.Count == 0)
                    return false;
                await new PdfNoteSource { Name = name, Key = key, PageCount = count }.RememberAsync();
                return true;
            }
            catch
            {
                await RollbackAsync(created);
                throw;
            }
            finally
            {
                InkStore.StorageGate.Release();
            }
        }

        private static async Task RollbackAsync(IEnumerable<StorageFile> created)
        {
            foreach (var file in created)
            {
                try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); }
                catch (FileNotFoundException) { }
            }
        }
    }
}
