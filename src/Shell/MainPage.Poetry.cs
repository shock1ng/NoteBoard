using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private const string PoetryPdf = "登鹳雀楼 · 批注精读.pdf";

        private static Task<StorageFile> PoetryAssetAsync(string name) =>
            StorageFile.GetFileFromApplicationUriAsync(new Uri("ms-appx:///Assets/Poetry/" + name)).AsTask();

        // Run after resolving storage, never from New, Restore, or a library switch.
        // A per-item receipt survives a deletion; stable IDs also recognise renamed
        // projects when a library is opened on another device.
        private async Task EnsurePoetrySamplesAsync()
        {
            var receipts = ApplicationData.Current.LocalSettings.Values;
            WorkspaceProject[] existing = null;
            string winter = null;
            async Task AddOnceAsync(string key, string title, Func<Task> install)
            {
                string receipt = "PoetrySample." + key;
                if (receipts.ContainsKey(receipt)) return;
                try
                {
                    if (existing == null) existing = ProjectEntries();
                    if (!existing.Any(p => p.Id == key || p.Name == title))
                        await install();
                    receipts[receipt] = true;
                }
                catch (Exception ex)
                {
                    // A missing optional sample must not stop startup or file activation.
                    System.Diagnostics.Debug.WriteLine("Poetry sample " + key + ": " + ex.Message);
                }
            }

            async Task AddSheetAsync(string id, string name, WorkspaceKind kind, string asset)
            {
                await AddOnceAsync(id, name, async () =>
                {
                    if (winter == null) winter = await PoetryImageAsync("Winter.png");
                    var canvas = await FileIO.ReadTextAsync(await PoetryAssetAsync(asset + ".json"));
                    canvas = canvas.Replace("{{Winter}}", winter);
                    string markdown = "";
                    if (kind == WorkspaceKind.Notebook)
                    {
                        markdown = (await FileIO.ReadTextAsync(await PoetryAssetAsync(asset + ".md"))).Replace("\r\n", "\n");
                        canvas = canvas.Replace("{{Autumn}}", await PoetryImageAsync("Autumn.png"))
                            .Replace("{{Created}}", DateTime.Now.ToString("o"));
                    }
                    CreativeCanvas.ValidateBackup(canvas);
                    var project = await creativeLibrary.AddAsync(new WorkspaceProject(id, name, kind, DateTime.UtcNow.Ticks),
                        WorkspaceProjectLibrary.SerializeRecord(markdown, canvas));
                    // Seed the normal, replaceable thumbnail cache for the first home view.
                    try
                    {
                        var pixels = await FileIO.ReadBufferAsync(await PoetryAssetAsync(asset + ".png"));
                        var preview = await creativeLibrary.CreatePreviewAsync(project);
                        await FileIO.WriteBufferAsync(preview, pixels);
                        await creativeLibrary.CommitPreviewAsync(project, preview);
                    }
                    catch (Exception ex)
                    {
                        // The entry is complete even if a preview cannot be cached.
                        System.Diagnostics.Debug.WriteLine("Poetry thumbnail: " + ex.Message);
                    }
                });
            }

            await AddOnceAsync("DengGuanQueLou", PoetryPdf, AddPoetryPdfAsync);
            await AddSheetAsync("3dc030df23d1417bbe60aa26751b1fb2", "江雪 · 意象画板", WorkspaceKind.Board, "JiangXue");
            await AddSheetAsync("d25ebe88f9394929b09e037fb8ebfe22", "山居秋暝 · 诗词手记", WorkspaceKind.Notebook, "ShanJuQiuMing");
        }

        private static async Task<string> PoetryImageAsync(string name) =>
            CryptographicBuffer.EncodeToBase64String(await FileIO.ReadBufferAsync(await PoetryAssetAsync(name)));

        private async Task AddPoetryPdfAsync()
        {
            // FutureAccessList needs a stable file across package upgrades.
            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("山水诗笺", CreationCollisionOption.OpenIfExists);
            var source = await PoetryAssetAsync("DengGuanQueLou.pdf");
            var file = await folder.TryGetItemAsync(PoetryPdf) as StorageFile;
            if (file == null) file = await source.CopyAsync(folder, PoetryPdf, NameCollisionOption.FailIfExists);
            else if (await PdfDocumentSession.GetFileKeyAsync(file, CancellationToken.None) !=
                     await PdfDocumentSession.GetFileKeyAsync(source, CancellationToken.None))
                return;
            projects.Remember(file);
        }

        // Leave the annotation store empty until the sample is opened. A backup
        // restored on a new device can then supply the reader's own annotations.
        private static async Task EnsurePoetryAnnotationsAsync(PdfDocumentSession document)
        {
            var file = document.File;
            if (file.Name != PoetryPdf || !string.Equals(file.Path,
                Path.Combine(ApplicationData.Current.LocalFolder.Path, "山水诗笺", PoetryPdf), StringComparison.OrdinalIgnoreCase))
                return;
            string key = await document.GetInkKeyAsync();
            if (!PdfNoteSource.Known(key) &&
                key == await PdfDocumentSession.GetFileKeyAsync(await PoetryAssetAsync("DengGuanQueLou.pdf"), CancellationToken.None))
            {
                var strokes = new[]
                {
                    PoetryStroke(242, 417, 306, 483, 3, ellipse: true),
                    PoetryStroke(242, 517, 306, 583, 3, ellipse: true),
                    PoetryStroke(248, 653, 422, 653, 39, highlight: true),
                    PoetryStroke(125, 785, 425, 785, 3)
                };
                var notes = new[]
                {
                    new PdfTextNote(554, 412, "依　｜　落日贴着山脊，慢慢隐去。\n把“依”换成“落”，节奏有何不同？"),
                    new PdfTextNote(554, 520, "入　｜　目光跟着河水往远处走。\n楼上看不见海，诗却写到了海。"),
                    new PdfTextNote(554, 676, "千里与一层，一远一近。\n想看得更远，先把眼前这一级走完。")
                };
                await InkStore.AddSampleAsync(key, strokes, notes);
                await new PdfNoteSource { Key = key, Name = file.Name, PageCount = 1 }.RememberAsync();
            }
        }

        private static InkStroke PoetryStroke(double x, double y, double x2, double y2, double width,
            bool ellipse = false, bool highlight = false)
        {
            var builder = new InkStrokeBuilder();
            builder.SetDefaultDrawingAttributes(new InkDrawingAttributes
            {
                Color = highlight ? Color.FromArgb(255, 250, 205, 82) : Color.FromArgb(255, 191, 68, 43),
                Size = new Size(width, width), IgnorePressure = true, FitToCurve = false, DrawAsHighlighter = highlight
            });
            var a = new Point(x, y);
            var b = new Point(x2, y2);
            return builder.CreateStroke(ellipse ? PageMarkGeometry.Build(RadialInkCommand.Ellipse, a, b, null, width)
                : new[] { a, b });
        }
    }
}
