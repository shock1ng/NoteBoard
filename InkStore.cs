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
        private const string FolderName = "Annotations";
        private const int HistoryLimit = 32;

        private static readonly SemaphoreSlim storageGate = new SemaphoreSlim(1);

        private readonly InkStrokeContainer container;
        private readonly List<InkStroke[]> undo = new List<InkStroke[]>();
        private readonly List<InkStroke[]> redo = new List<InkStroke[]>();
        private Dictionary<uint, InkStroke> storedStrokes = new Dictionary<uint, InkStroke>();
        private InkStroke[] current = Array.Empty<InkStroke>();
        private InkStroke[] saved = Array.Empty<InkStroke>();
        private string activeDocument;
        private uint activePage;
        private bool restoring;

        public InkStore(InkPresenter presenter)
        {
            container = presenter.StrokeContainer;
            presenter.StrokesCollected += (sender, args) => Record();
            presenter.StrokesErased += (sender, args) => Record();
        }

        public event EventHandler Changed;

        public bool CanUndo => undo.Count > 0;
        public bool CanRedo => redo.Count > 0;
        public bool IsDirty => !ReferenceEquals(current, saved);

        public void AddStroke(InkStroke stroke)
        {
            if (activeDocument != null && !restoring)
            {
                container.AddStroke(stroke);
                Record();
            }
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
            if (current.Length == 0)
            {
                return;
            }

            Push(undo, current);
            redo.Clear();
            Restore(Array.Empty<InkStroke>());
            NotifyChanged();
        }

        public void Reset()
        {
            SetPage(null, 0, Array.Empty<InkStroke>());
            NotifyChanged();
        }

        public void ActivatePage(string documentKey, uint pageIndex, IReadOnlyList<InkStroke> strokes)
        {
            SetPage(documentKey, pageIndex, strokes as InkStroke[] ?? strokes.ToArray());
            NotifyChanged();
        }

        public async Task<IReadOnlyList<InkStroke>> ReadStrokesAsync(string documentKey, uint pageIndex)
        {
            await storageGate.WaitAsync();
            try
            {
                return await ReadPageAsync(documentKey, pageIndex);
            }
            finally
            {
                storageGate.Release();
            }
        }

        public async Task SaveAsync()
        {
            await storageGate.WaitAsync();
            try
            {
                if (activeDocument == null || !IsDirty)
                {
                    return;
                }

                string documentKey = activeDocument;
                uint page = activePage;
                var snapshot = current;
                await WritePageAsync(documentKey, page, snapshot);
                if (activeDocument == documentKey && activePage == page)
                {
                    saved = snapshot;
                }
            }
            finally
            {
                storageGate.Release();
            }

            NotifyChanged();
        }

        public static async Task<int> WriteBackupAsync(Stream output, string documentKey, string documentName, uint pageCount)
        {
            await storageGate.WaitAsync();
            try
            {
                var folder = await ApplicationData.Current.LocalFolder.TryGetItemAsync(FolderName) as StorageFolder;
                return await WriteArchiveAsync(output, folder, documentKey, documentName, pageCount);
            }
            finally
            {
                storageGate.Release();
            }
        }

        internal static async Task<int> WriteArchiveAsync(Stream output, StorageFolder folder, string documentKey,
            string documentName, uint pageCount)
        {
            var pages = new SortedDictionary<uint, StorageFile>();
            if (folder != null)
            {
                var prefix = documentKey + "-";
                foreach (var file in await folder.GetFilesAsync())
                {
                    var name = file.Name;
                    if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(".isf", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var indexText = name.Substring(prefix.Length, name.Length - prefix.Length - ".isf".Length);
                    if (uint.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out uint index) &&
                        index < pageCount && string.Equals(name, GetFileName(documentKey, index), StringComparison.OrdinalIgnoreCase))
                    {
                        pages.Add(index, file);
                    }
                }
            }

            var pageNumbers = new JsonArray();
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var page in pages)
                {
                    uint number = page.Key + 1;
                    var entry = archive.CreateEntry("pages/" + number.ToString(CultureInfo.InvariantCulture) + ".isf",
                        CompressionLevel.Fastest);
                    // Keep each ISF byte-for-byte intact, including pressure, highlighter, and shape ink.
                    using (var input = (await page.Value.OpenReadAsync()).AsStreamForRead())
                    using (var entryStream = entry.Open())
                    {
                        await input.CopyToAsync(entryStream);
                    }
                    pageNumbers.Add(JsonValue.CreateNumberValue(number));
                }

                var manifest = new JsonObject
                {
                    { "format", JsonValue.CreateStringValue("JohnnyboardPdf.InkBackup") },
                    { "version", JsonValue.CreateNumberValue(1) },
                    { "sourcePdfName", JsonValue.CreateStringValue(documentName) },
                    { "sourcePdfSha256", JsonValue.CreateStringValue(documentKey) },
                    { "pageCount", JsonValue.CreateNumberValue(pageCount) },
                    { "annotatedPages", pageNumbers }
                };
                var metadata = archive.CreateEntry("manifest.json");
                using (var writer = new StreamWriter(metadata.Open()))
                {
                    await writer.WriteAsync(manifest.Stringify());
                }
            }

            return pages.Count;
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

            if (current.SequenceEqual(snapshot))
            {
                return;
            }

            Push(undo, current);
            redo.Clear();
            storedStrokes = updated;
            current = snapshot;
            NotifyChanged();
        }

        private void Restore(InkStroke[] snapshot)
        {
            var clones = snapshot.Select(stroke => stroke.Clone()).ToArray();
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
                    map.Add(clones[i].Id, snapshot[i]);
                }

                storedStrokes = map;
                current = snapshot;
            }
            finally
            {
                restoring = false;
            }
        }

        private void SetPage(string documentKey, uint pageIndex, InkStroke[] strokes)
        {
            Restore(strokes);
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

        private static async Task<InkStroke[]> ReadPageAsync(string documentKey, uint pageIndex)
        {
            var root = ApplicationData.Current.LocalFolder;
            var folder = await root.TryGetItemAsync(FolderName) as StorageFolder;
            if (folder == null)
            {
                return Array.Empty<InkStroke>();
            }

            var file = await folder.TryGetItemAsync(GetFileName(documentKey, pageIndex)) as StorageFile;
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

        private static async Task WritePageAsync(string documentKey, uint pageIndex, InkStroke[] strokes)
        {
            var root = ApplicationData.Current.LocalFolder;
            var name = GetFileName(documentKey, pageIndex);
            if (strokes.Length == 0)
            {
                var existingFolder = await root.TryGetItemAsync(FolderName) as StorageFolder;
                if (existingFolder != null)
                {
                    var existingFile = await existingFolder.TryGetItemAsync(name) as StorageFile;
                    if (existingFile != null)
                    {
                        await existingFile.DeleteAsync();
                    }
                }

                return;
            }

            var folder = await root.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
            var file = await folder.CreateFileAsync(name + ".tmp", CreationCollisionOption.ReplaceExisting);
            var copy = new InkStrokeContainer();
            copy.AddStrokes(strokes.Select(stroke => stroke.Clone()).ToArray());
            using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite))
            {
                var bytes = await copy.SaveAsync(stream, InkPersistenceFormat.Isf);
                if (bytes == 0 || !await stream.FlushAsync())
                {
                    throw new IOException("无法写入批注笔迹。");
                }
            }

            await file.RenameAsync(name, NameCollisionOption.ReplaceExisting);
        }

        private static void Push(List<InkStroke[]> stack, InkStroke[] value)
        {
            if (stack.Count == HistoryLimit)
            {
                stack.RemoveAt(0);
            }

            stack.Add(value);
        }

        private static InkStroke[] Pop(List<InkStroke[]> stack)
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
