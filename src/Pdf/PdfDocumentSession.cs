using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using Windows.UI.Xaml.Media.Imaging;

namespace JohnnyboardPdf
{
    internal sealed class PdfDocumentSession
    {
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly Task<BasicProperties> openingProperties;
        private Task<string> inkKey;
        private BitmapImage preview;
        private uint previewPage;
        private uint previewWidth;

        internal StorageFile File { get; }
        internal PdfDocument Document { get; }
        internal uint LastPage { get; set; }
        internal uint PreviewWidth => previewWidth;
        internal uint PageCount => Document.PageCount;

        private PdfDocumentSession(StorageFile file, PdfDocument document, Task<BasicProperties> openingProperties)
        {
            File = file;
            Document = document;
            this.openingProperties = openingProperties;
        }

        internal static async Task<PdfDocumentSession> OpenAsync(StorageFile file)
        {
            var properties = ReadPropertiesAsync(file);
            var document = await PdfDocument.LoadFromFileAsync(file);
            if (document.PageCount == 0)
            {
                throw new InvalidOperationException("此 PDF 没有页面。");
            }

            return new PdfDocumentSession(file, document, properties);
        }

        internal async Task<bool> CanReuseAsync(StorageFile file)
        {
            var original = await openingProperties;
            var current = await ReadPropertiesAsync(file);
            return original != null && current != null &&
                original.DateModified == current.DateModified && original.Size == current.Size;
        }

        internal Task<string> GetInkKeyAsync()
        {
            if (inkKey == null || inkKey.IsFaulted || inkKey.IsCanceled)
            {
                var token = lifetime.Token;
                inkKey = Task.Run(() => GetFileKeyAsync(File, token), token);
            }

            return inkKey;
        }

        internal void ReleasePreview()
        {
            preview = null;
            lifetime.Cancel();
        }

        internal async Task<BitmapImage> GetPreviewAsync(uint index, uint width)
        {
            if (preview != null && index == previewPage && width <= previewWidth)
            {
                return preview;
            }

            var bitmap = await RenderAsync(index, width);
            preview = bitmap;
            previewPage = index;
            previewWidth = width;
            return bitmap;
        }

        internal Size GetPageSize(uint index)
        {
            using (var page = Document.GetPage(index))
            {
                return page.Size;
            }
        }

        internal static uint GetRenderWidth(Size pageSize, double requestedWidth, double rasterizationScale)
        {
            var ratio = pageSize.Height / pageSize.Width;
            var maxWidth = Math.Min(3840, Math.Min(3840 / ratio, Math.Sqrt(6500000 / ratio)));
            return (uint)Math.Max(1, Math.Floor(Math.Min(maxWidth, requestedWidth * rasterizationScale)));
        }

        internal async Task<BitmapImage> RenderAsync(uint index, uint pixelWidth)
        {
            using (var page = Document.GetPage(index))
            using (var stream = new InMemoryRandomAccessStream())
            {
                var size = page.Size;
                var height = Math.Max(1, Math.Round(pixelWidth * size.Height / size.Width));
                var options = new PdfPageRenderOptions
                {
                    DestinationWidth = pixelWidth,
                    DestinationHeight = (uint)height,
                    BackgroundColor = Windows.UI.Colors.White,
                    IsIgnoringHighContrast = true
                };
                await page.RenderToStreamAsync(stream, options);
                stream.Seek(0);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);
                return bitmap;
            }
        }

        private static async Task<BasicProperties> ReadPropertiesAsync(StorageFile file)
        {
            try
            {
                return await file.GetBasicPropertiesAsync();
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static async Task<string> GetFileKeyAsync(StorageFile file, CancellationToken token)
        {
            var hash = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256).CreateHash();
            using (var stream = await file.OpenSequentialReadAsync())
            {
                IBuffer buffer = new Windows.Storage.Streams.Buffer(1024 * 1024);
                while (true)
                {
                    buffer = await stream.ReadAsync(buffer, buffer.Capacity, InputStreamOptions.Partial).AsTask(token);
                    if (buffer.Length == 0)
                    {
                        break;
                    }

                    hash.Append(buffer);
                }
            }

            return CryptographicBuffer.EncodeToHexString(hash.GetValueAndReset());
        }
    }
}
