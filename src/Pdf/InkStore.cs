using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Storage;
using Windows.UI.Input.Inking;

namespace JohnnyboardPdf
{
    internal sealed class InkStore
    {
        internal const string FolderName = "Annotations";
        private const int HistoryLimit = 32;

        internal static readonly SemaphoreSlim StorageGate = new SemaphoreSlim(1);

        private readonly InkStrokeContainer container;
        private sealed class Snapshot
        {
            internal InkStroke[] Strokes;
            internal PdfTextNote[] Notes;
        }
        private readonly List<Snapshot> undo = new List<Snapshot>();
        private readonly List<Snapshot> redo = new List<Snapshot>();
        private Dictionary<uint, InkStroke> storedStrokes = new Dictionary<uint, InkStroke>();
        private Snapshot current = new Snapshot { Strokes = Array.Empty<InkStroke>(), Notes = Array.Empty<PdfTextNote>() };
        private Snapshot saved;
        private string activeDocument;
        private uint activePage;
        private bool restoring;

        public InkStore(InkPresenter presenter)
        {
            container = presenter.StrokeContainer;
            saved = current;
            presenter.StrokesCollected += (sender, args) => Record();
            presenter.StrokesErased += (sender, args) => Record();
        }

        public event EventHandler Changed;

        public bool CanUndo => undo.Count > 0;
        public bool CanRedo => redo.Count > 0;
        public bool IsDirty => current.Strokes != saved.Strokes || current.Notes != saved.Notes;
        internal PdfTextNote[] Notes => current.Notes;
        internal IReadOnlyList<InkStroke> Strokes => current.Strokes;

        internal void EditNote(PdfTextNote original, PdfTextNote replacement)
        {
            var notes = current.Notes.ToList();
            if (original != null)
            {
                int index = notes.IndexOf(original);
                if (index < 0)
                    return;
                if (replacement == null)
                    notes.RemoveAt(index);
                else
                    notes[index] = replacement;
            }
            else if (replacement != null && notes.Count < PdfTextNote.MaxNotes)
                notes.Add(replacement);
            else
                return;
            Push(undo, current);
            redo.Clear();
            current = new Snapshot { Strokes = current.Strokes, Notes = notes.ToArray() };
            NotifyChanged();
        }

        internal InkStroke AddStroke(InkStroke stroke)
        {
            if (activeDocument == null || restoring)
                return null;
            container.AddStroke(stroke);
            Record();
            return storedStrokes[stroke.Id];
        }

        internal InkStroke ReplaceStroke(InkStroke original, InkStroke replacement)
        {
            int index = Array.IndexOf(current.Strokes, original);
            if (activeDocument == null || restoring || index < 0)
                return null;

            // Keep the original stroke order and share all unchanged strokes with the previous snapshot.
            var strokes = (InkStroke[])current.Strokes.Clone();
            strokes[index] = replacement;
            Push(undo, current);
            redo.Clear();
            Restore(new Snapshot { Strokes = strokes, Notes = current.Notes });
            NotifyChanged();
            return replacement;
        }

        public void Undo()
        {
            if (!CanUndo)
            {
                return;
            }

            Push(redo, current);
            Restore(Pop(undo));
            NotifyChanged();
        }

        public void Redo()
        {
            if (!CanRedo)
            {
                return;
            }

            Push(undo, current);
            Restore(Pop(redo));
            NotifyChanged();
        }

        public void Clear()
        {
            if (current.Strokes.Length == 0 && Notes.Length == 0)
            {
                return;
            }

            Push(undo, current);
            redo.Clear();
            Restore(new Snapshot { Strokes = Array.Empty<InkStroke>(), Notes = Array.Empty<PdfTextNote>() });
            NotifyChanged();
        }

        public void Reset()
        {
            SetPage(null, 0, Array.Empty<InkStroke>(), Array.Empty<PdfTextNote>());
            NotifyChanged();
        }

        public void ActivatePage(string documentKey, uint pageIndex, IReadOnlyList<InkStroke> strokes, PdfTextNote[] notes)
        {
            SetPage(documentKey, pageIndex, strokes as InkStroke[] ?? strokes.ToArray(), notes);
            NotifyChanged();
        }

        public async Task<IReadOnlyList<InkStroke>> ReadStrokesAsync(string documentKey, uint pageIndex, bool forEditing = false)
        {
            await StorageGate.WaitAsync();
            try
            {
                return await ReadPageAsync(documentKey, pageIndex, forEditing);
            }
            finally
            {
                StorageGate.Release();
            }
        }

        public async Task SaveAsync()
        {
            await StorageGate.WaitAsync();
            try
            {
                if (activeDocument == null || !IsDirty)
                {
                    return;
                }

                string documentKey = activeDocument;
                uint page = activePage;
                var snapshot = current;
                if (snapshot.Strokes != saved.Strokes)
                {
                    await WritePageAsync(documentKey, page, snapshot.Strokes);
                    if (activeDocument != documentKey || activePage != page)
                        return;
                    // If text persistence fails, the next save must still reflect the ink already written.
                    saved = new Snapshot { Strokes = snapshot.Strokes, Notes = saved.Notes };
                }
                if (snapshot.Notes != saved.Notes)
                    await WriteTextAsync(documentKey, page, snapshot.Notes);
                if (activeDocument == documentKey && activePage == page)
                {
                    saved = snapshot;
                }
            }
            finally
            {
                StorageGate.Release();
            }

            NotifyChanged();
        }

        public static async Task<int> WriteBackupAsync(Stream output, string documentKey, string documentName, uint pageCount)
        {
            await StorageGate.WaitAsync();
            try
            {
                var folder = await WorkspaceStorage.Root.TryGetItemAsync(FolderName) as StorageFolder;
                return await WriteArchiveAsync(output, folder, documentKey, documentName, pageCount);
            }
            finally
            {
                StorageGate.Release();
            }
        }

        internal static async Task<int> WriteArchiveAsync(Stream output, StorageFolder folder, string documentKey,
            string documentName, uint pageCount)
        {
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                var files = folder == null ? Array.Empty<StorageFile>() : await folder.GetFilesAsync();
                var manifest = await WriteDocumentAsync(archive, "", files, documentKey, documentName, pageCount);
                manifest["format"] = JsonValue.CreateStringValue("JohnnyboardPdf.InkBackup");
                manifest["version"] = JsonValue.CreateNumberValue(1);
                using (var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open()))
                    await writer.WriteAsync(manifest.Stringify());
                return manifest.GetNamedArray("annotatedPages").Concat(manifest.GetNamedArray("textPages"))
                    .Select(n => n.GetNumber()).Distinct().Count();
            }
        }

        internal static bool TryParseFile(string name, out uint index)
        {
            index = 0;
            string ext = Path.GetExtension(name);
            if (name.Length <= 65 + ext.Length || name[64] != '-' || (ext != ".isf" && ext != ".json"))
                return false;
            string number = name.Substring(65, name.Length - 65 - ext.Length);
            return name.Take(64).All(Uri.IsHexDigit) &&
                uint.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out index) &&
                number == index.ToString(CultureInfo.InvariantCulture);
        }

        internal static async Task<JsonObject> WriteDocumentAsync(ZipArchive archive, string prefix,
            IEnumerable<StorageFile> files, string key, string name, uint pageCount)
        {
            var ink = new JsonArray();
            var text = new JsonArray();
            foreach (var file in files.OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                if (!file.Name.StartsWith(key + "-", StringComparison.OrdinalIgnoreCase) ||
                    !TryParseFile(file.Name, out var index) || index >= pageCount)
                    continue;
                string suffix = file.FileType;
                var entry = archive.CreateEntry(prefix + "pages/" + (index + 1).ToString(CultureInfo.InvariantCulture)
                    + suffix, CompressionLevel.Fastest);
                using (var input = (await file.OpenReadAsync()).AsStreamForRead())
                using (var output = entry.Open())
                    await input.CopyToAsync(output);
                (suffix == ".isf" ? ink : text).Add(JsonValue.CreateNumberValue(index + 1));
            }
            return new JsonObject
            {
                ["sourcePdfName"] = JsonValue.CreateStringValue(name),
                ["sourcePdfSha256"] = JsonValue.CreateStringValue(key),
                ["pageCount"] = JsonValue.CreateNumberValue(pageCount),
                ["annotatedPages"] = ink, ["textPages"] = text
            };
        }

        private void Record()
        {
            if (activeDocument == null || restoring)
            {
                return;
            }

            var live = container.GetStrokes();
            var snapshot = live.Count == 0 ? Array.Empty<InkStroke>() : new InkStroke[live.Count];
            var updated = new Dictionary<uint, InkStroke>(live.Count);
            // Snapshots share unchanged stroke data and preserve the original drawing order.
            for (int i = 0; i < live.Count; i++)
            {
                var stroke = live[i];
                if (!storedStrokes.TryGetValue(stroke.Id, out InkStroke copy))
                {
                    copy = stroke.Clone();
                }

                snapshot[i] = copy;
                updated.Add(stroke.Id, copy);
            }

            if (current.Strokes.SequenceEqual(snapshot))
            {
                return;
            }

            Push(undo, current);
            redo.Clear();
            storedStrokes = updated;
            current = new Snapshot { Strokes = snapshot, Notes = current.Notes };
            NotifyChanged();
        }

        private void Restore(Snapshot snapshot)
        {
            if (current.Strokes == snapshot.Strokes)
            {
                current = snapshot;
                return;
            }
            var clones = snapshot.Strokes.Select(stroke => stroke.Clone()).ToArray();
            var map = new Dictionary<uint, InkStroke>(clones.Length);
            restoring = true;
            try
            {
                container.Clear();
                if (clones.Length > 0)
                {
                    container.AddStrokes(clones);
                }

                for (int i = 0; i < clones.Length; i++)
                {
                    map.Add(clones[i].Id, snapshot.Strokes[i]);
                }

                storedStrokes = map;
                current = snapshot;
            }
            finally
            {
                restoring = false;
            }
        }

        private void SetPage(string documentKey, uint pageIndex, InkStroke[] strokes, PdfTextNote[] notes)
        {
            Restore(new Snapshot { Strokes = strokes, Notes = notes });
            activeDocument = documentKey;
            activePage = pageIndex;
            saved = current;
            undo.Clear();
            redo.Clear();
        }

        private static string GetFileName(string documentKey, uint pageIndex)
        {
            // The key is a stable, filename-safe fingerprint assigned by the document viewer.
            return documentKey + "-" + pageIndex.ToString(CultureInfo.InvariantCulture) + ".isf";
        }

        internal static async Task<PdfTextNote[]> ReadTextAsync(string key, uint page, bool forEditing = false)
        {
            await StorageGate.WaitAsync();
            try
            {
                var folder = await WorkspaceStorage.Root.TryGetItemAsync(FolderName) as StorageFolder;
                var name = Path.ChangeExtension(GetFileName(key, page), ".json");
                var file = folder == null ? null : await folder.TryGetItemAsync(name) as StorageFile;
                if (forEditing && WorkspaceStorage.Current != null)
                    await WorkspaceStorage.Current.TrackAsync(name, file);
                return file == null ? Array.Empty<PdfTextNote>() : PdfTextNote.Parse(await FileIO.ReadTextAsync(file));
            }
            finally
            {
                StorageGate.Release();
            }
        }

        private static async Task WriteTextAsync(string key, uint page, PdfTextNote[] notes)
        {
            var folder = await WorkspaceStorage.Root.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
            var name = Path.ChangeExtension(GetFileName(key, page), ".json");
            if (notes.Length == 0)
            {
                await WorkspaceStorage.ReplaceContentAsync(folder, name, null);
                return;
            }
            await WorkspaceStorage.WriteJsonAsync(folder, name, PdfTextNote.Serialize(notes));
        }

        private static async Task<InkStroke[]> ReadPageAsync(string documentKey, uint pageIndex, bool forEditing)
        {
            var root = WorkspaceStorage.Root;
            var folder = await root.TryGetItemAsync(FolderName) as StorageFolder;
            string name = GetFileName(documentKey, pageIndex);
            var file = folder == null ? null : await folder.TryGetItemAsync(name) as StorageFile;
            if (forEditing && WorkspaceStorage.Current != null)
                await WorkspaceStorage.Current.TrackAsync(name, file);
            if (file == null)
            {
                return Array.Empty<InkStroke>();
            }

            var copy = new InkStrokeContainer();
            using (var stream = await file.OpenSequentialReadAsync())
            {
                await copy.LoadAsync(stream);
            }

            return copy.GetStrokes().Select(stroke => stroke.Clone()).ToArray();
        }

        internal static async Task AddSampleAsync(string key, InkStroke[] strokes, PdfTextNote[] notes)
        {
            await StorageGate.WaitAsync();
            try
            {
                var folder = await WorkspaceStorage.Root.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
                string ink = GetFileName(key, 0), text = Path.ChangeExtension(ink, ".json");
                if (await folder.TryGetItemAsync(ink) == null)
                    await WritePageAsync(key, 0, strokes, createOnly: true);
                if (await folder.TryGetItemAsync(text) == null)
                    await WorkspaceStorage.WriteJsonAsync(folder, text, PdfTextNote.Serialize(notes), true);
            }
            finally { StorageGate.Release(); }
        }

        private static async Task WritePageAsync(string documentKey, uint pageIndex, InkStroke[] strokes, bool createOnly = false)
        {
            var root = WorkspaceStorage.Root;
            var name = GetFileName(documentKey, pageIndex);
            if (strokes.Length == 0)
            {
                var existingFolder = await root.TryGetItemAsync(FolderName) as StorageFolder;
                if (existingFolder != null)
                    await WorkspaceStorage.ReplaceContentAsync(existingFolder, name, null);

                return;
            }

            var folder = await root.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
            var file = await folder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".tmp", CreationCollisionOption.FailIfExists);
            var copy = new InkStrokeContainer();
            copy.AddStrokes(strokes.Select(stroke => stroke.Clone()).ToArray());
            try
            {
                using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite))
                {
                    var bytes = await copy.SaveAsync(stream, InkPersistenceFormat.Isf);
                    if (bytes == 0 || !await stream.FlushAsync())
                        throw new IOException("无法写入批注笔迹。");
                }
                if (createOnly)
                    await file.RenameAsync(name, NameCollisionOption.FailIfExists);
                else
                    await WorkspaceStorage.ReplaceContentAsync(folder, name, file);
            }
            catch
            {
                await WorkspaceStorage.CleanStagingAsync(file);
                throw;
            }
        }

        private static void Push(List<Snapshot> stack, Snapshot value)
        {
            if (stack.Count == HistoryLimit)
            {
                stack.RemoveAt(0);
            }

            stack.Add(value);
        }

        private static Snapshot Pop(List<Snapshot> stack)
        {
            int index = stack.Count - 1;
            var value = stack[index];
            stack.RemoveAt(index);
            return value;
        }

        private void NotifyChanged()
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
