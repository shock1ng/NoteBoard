using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;

namespace JohnnyboardPdf
{
    public sealed partial class CreativeCanvas
    {
        private const ulong MaxInputBytes = 256UL * 1024 * 1024;
        private const int PreviewEdge = 640;
        private const string ImageOrigin = "https://images.noteboard.local/";
        private readonly HashSet<string> bookImages = new HashSet<string>(StringComparer.Ordinal);
        private static readonly SemaphoreSlim ImageReaders = new SemaphoreSlim(2);

        private static bool ValidImage(string data) =>
            WorkspaceImages.IsReference(data) || WorkspaceImages.IsInlineImage(data);

        private static Task<string> StoreInlineAsync(string data) =>
            WorkspaceImages.StoreAsync(Convert.FromBase64String(data), data.StartsWith("/9j/", StringComparison.Ordinal));

        private async Task InsertImageAsync(IRandomAccessStream stream, int batch, Point? at, bool intoTable)
        {
            if (batch != generation) return;
            if (stream.Size == 0 || stream.Size > MaxInputBytes)
            {
                ShowNotice(stream.Size == 0 ? "图片文件为空。" : "图片超过 256 MiB，请先裁剪或压缩。");
                return;
            }
            if (!intoTable && objects.Count >= MaxObjects)
            {
                ShowNotice("画布中的对象已达到上限。");
                return;
            }
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (batch != generation) return;
            double longest = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
            double shortest = Math.Min(decoder.PixelWidth, decoder.PixelHeight);
            if (shortest == 0 || longest > 32768 || shortest * longest > 100000000)
            {
                ShowNotice("图片边长超过 32768 像素或总像素超过 1 亿，请先裁剪。");
                return;
            }

            // A long screenshot needs more rows to keep its text readable. Let it
            // use the same pixel budget as a square image, never the full input.
            double edge = longest >= 4 * shortest ? 16384 : 4096;
            double ratio = Math.Min(1, Math.Min(edge / longest, 4096 / Math.Sqrt(longest * shortest)));
            bool photo = decoder.DecoderInformation.CodecId == BitmapDecoder.JpegDecoderId;
            for (int attempt = 0; attempt < 4; attempt++, ratio *= .72)
            {
                var transform = new BitmapTransform
                {
                    ScaledWidth = (uint)Math.Max(1, Math.Floor(decoder.PixelWidth * ratio)),
                    ScaledHeight = (uint)Math.Max(1, Math.Floor(decoder.PixelHeight * ratio)),
                    InterpolationMode = BitmapInterpolationMode.Fant
                };
                using (var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Straight, transform, ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.ColorManageToSRgb))
                {
                    if (batch != generation) return;
                    bool jpeg = photo;
                    var bytes = await EncodeImageAsync(bitmap, jpeg);
                    if (bytes == null && !jpeg && !await Task.Run(() => HasTransparency(bitmap)))
                    {
                        jpeg = true;
                        bytes = await EncodeImageAsync(bitmap, true);
                    }
                    if (batch != generation) return;
                    if (bytes == null) continue;
                    string reference = await WorkspaceImages.StoreAsync(bytes, jpeg);
                    if (batch != generation) return;
                    if (intoTable)
                    {
                        InsertIntoTable("tableImage", reference);
                        return;
                    }
                    CancelGesture();
                    CloseEditor(true);
                    Point where = at ?? InsertionPoint();
                    double scale = Math.Min(1, 310.0 / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight));
                    var image = new DrawingObject
                    {
                        Kind = ObjectKind.Image, Content = reference, X = where.X, Y = where.Y,
                        W = bitmap.PixelWidth * scale, H = bitmap.PixelHeight * scale
                    };
                    KeepOnSheet(image);
                    Append(image, true);
                    if (book != null) SetTool(Tool.Pan);
                    return;
                }
            }
            if (batch == generation) ShowNotice("图片压缩后仍超过 12 MiB，请先裁剪。");
        }

        private static bool HasTransparency(SoftwareBitmap bitmap)
        {
            if (bitmap.BitmapAlphaMode == BitmapAlphaMode.Ignore) return false;
            var bytes = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyToBuffer(bytes.AsBuffer());
            for (int i = 3; i < bytes.Length; i += 4)
                if (bytes[i] < 255) return true;
            return false;
        }

        private static async Task<byte[]> EncodeImageAsync(SoftwareBitmap bitmap, bool jpeg)
        {
            using (var output = new InMemoryRandomAccessStream())
            {
                var encoder = jpeg
                    ? await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, new BitmapPropertySet
                    {
                        ["ImageQuality"] = new BitmapTypedValue(.92f, PropertyType.Single)
                    })
                    : await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync();
                if (output.Size > WorkspaceImages.MaxBytes) return null;
                using (var reader = new DataReader(output.GetInputStreamAt(0)))
                {
                    var bytes = new byte[(int)output.Size];
                    if (await reader.LoadAsync((uint)bytes.Length) != bytes.Length) throw new EndOfStreamException();
                    reader.ReadBytes(bytes);
                    return bytes;
                }
            }
        }

        // Batch viewport changes so panning and resizing don't queue a new
        // decode for every pointer event. Detached/offscreen images release
        // their decoded surfaces; previews never request the full resolution.
        private readonly DispatcherTimer imageRefresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };

        private void ScheduleImages()
        {
            if (!imageRefresh.IsEnabled && objects.Exists(o => o.Kind == ObjectKind.Image))
                imageRefresh.Start();
        }

        private void RefreshImages(object sender, object args)
        {
            imageRefresh.Stop();
            if (objects.Count != visuals.Count || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0) return;
            double zoom = SceneScale.ScaleX;
            double total = 0;
            var visible = new List<int>();
            for (int i = 0; i < objects.Count; ++i)
            {
                if (!(visuals[i] is Image image)) continue;
                var item = objects[i];
                double x = item.X * zoom + origin.X, y = item.Y * zoom + origin.Y;
                if (x > Viewport.ActualWidth + 120 || y > Viewport.ActualHeight + 120 ||
                    x + item.W * zoom < -120 || y + item.H * zoom < -120)
                {
                    image.Tag = null;
                    image.Source = null;
                    continue;
                }
                visible.Add(i);
                double size = Math.Min(4096, Math.Max(item.W, item.H) * zoom * 2);
                total += size * size * Math.Min(item.W, item.H) / Math.Max(item.W, item.H);
            }
            double budget = Math.Min(1, Math.Sqrt(32000000 / Math.Max(1, total)));
            foreach (int index in visible)
            {
                var item = objects[index];
                var image = (Image)visuals[index];
                double pixels = Math.Min(4096, Math.Max(item.W, item.H) * zoom * 2) * (index == selected ? 1 : budget);
                int edge = pixels <= PreviewEdge ? Math.Max(64, (int)Math.Ceiling(pixels / 64) * 64) :
                    Math.Min(4096, (int)Math.Ceiling(pixels / 256) * 256);
                if (image.Tag is int previous && previous == edge) continue;
                _ = LoadDrawingImageAsync(image, item, edge);
            }
        }

        private async Task LoadDrawingImageAsync(Image image, DrawingObject item, int edge)
        {
            int batch = generation;
            image.Tag = edge;
            await ImageReaders.WaitAsync();
            try
            {
                if (generation != batch || !Equals(image.Tag, edge)) return;
                var bytes = WorkspaceImages.IsReference(item.Content)
                    ? await WorkspaceImages.ReadAsync(item.Content) : Convert.FromBase64String(item.Content);
                using (var stream = new MemoryStream(bytes, false).AsRandomAccessStream())
                {
                    var source = new BitmapImage();
                    if (item.W >= item.H) source.DecodePixelWidth = edge;
                    else source.DecodePixelHeight = edge;
                    await source.SetSourceAsync(stream);
                    if (generation == batch && Equals(image.Tag, edge)) image.Source = source;
                }
            }
            catch (Exception)
            {
                // Keep the object and reference intact if a synced file hasn't arrived yet.
                if (generation == batch && Equals(image.Tag, edge))
                {
                    image.Tag = null;
                    if (image.IsLoaded && image.Source == null) ShowNotice("图片读取失败，请检查资料库中的图片是否已同步。");
                }
            }
            finally { ImageReaders.Release(); }
        }

        private static async Task<byte[]> ThumbnailAsync(byte[] bytes, bool jpeg)
        {
            using (var stream = new MemoryStream(bytes, false).AsRandomAccessStream())
            {
                var decoder = await BitmapDecoder.CreateAsync(stream);
                double ratio = (double)PreviewEdge / Math.Max(decoder.PixelWidth, decoder.PixelHeight);
                if (ratio >= 1) return bytes;
                using (var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    new BitmapTransform
                    {
                        ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * ratio)),
                        ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * ratio)),
                        InterpolationMode = BitmapInterpolationMode.Fant
                    }, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage))
                    return await EncodeImageAsync(bitmap, jpeg);
            }
        }

        // The editor can only request immutable images from this notebook.
        // Serve the bytes ourselves, including for libraries outside LocalState.
        private async void BookImageRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                args.Response = sender.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Cache-Control: no-store");
                string request = args.Request.Uri;
                if (args.Request.Method != "GET" || !request.StartsWith(ImageOrigin, StringComparison.Ordinal)) return;
                const string suffix = "?preview=1";
                bool preview = request.EndsWith(suffix, StringComparison.Ordinal);
                string id = "nbasset:" + request.Substring(ImageOrigin.Length,
                    request.Length - ImageOrigin.Length - (preview ? suffix.Length : 0));
                if (!bookImages.Contains(id)) return;
                bool jpeg = id.EndsWith(".jpg", StringComparison.Ordinal);
                await ImageReaders.WaitAsync();
                try
                {
                    if (book == null) return;
                    var bytes = await WorkspaceImages.ReadAsync(id);
                    if (preview) bytes = await ThumbnailAsync(bytes, jpeg);
                    if (book == null) return;
                    // WebView2 reads the response on a different apartment.
                    // Keep the response stream native, independent of the UI dispatcher.
                    var stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(bytes.AsBuffer());
                    stream.Seek(0);
                    args.Response = sender.Environment.CreateWebResourceResponse(stream, 200, "OK",
                        "Content-Type: image/" + (jpeg ? "jpeg" : "png") +
                        "\r\nAccess-Control-Allow-Origin: https://notebook.local\r\nCache-Control: no-store");
                }
                finally { ImageReaders.Release(); }
            }
            catch (Exception)
            {
                if (book != null) ShowNotice("图片读取失败，请检查资料库中的图片是否已同步。");
            }
            finally { deferral.Complete(); }
        }
    }
}
