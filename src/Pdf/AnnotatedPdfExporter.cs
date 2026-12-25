using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Input.Inking;

namespace JohnnyboardPdf
{
    internal static class AnnotatedPdfExporter
    {
        public const double ReferenceWidth = 1000.0;
        private const double PointsPerDip = 72.0 / 96.0;
        private const double ExportPixelsPerDip = 200.0 / 96.0;
        private const double MaxImageSide = 3200.0;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        public static async Task ExportAsync(
            PdfDocument document,
            Stream output,
            Func<uint, Task<IReadOnlyList<InkStroke>>> loadStrokesAsync,
            IProgress<int> progress = null,
            CancellationToken cancellationToken = default(CancellationToken),
            double rasterizationScale = 1.0,
            Func<uint, InMemoryRandomAccessStream, Task> renderTextAsync = null)
        {
            if (document == null) throw new ArgumentNullException(nameof(document));
            if (output == null) throw new ArgumentNullException(nameof(output));
            if (loadStrokesAsync == null) throw new ArgumentNullException(nameof(loadStrokesAsync));
            if (!output.CanSeek || !output.CanWrite)
                throw new ArgumentException("PDF 输出流必须支持写入和定位。", nameof(output));

            if (!IsPositiveFinite(rasterizationScale)) rasterizationScale = 1.0;
            var pageCount = checked((int)document.PageCount);
            if (pageCount == 0) throw new InvalidDataException("源 PDF 没有页面。");
            cancellationToken.ThrowIfCancellationRequested();
            output.SetLength(0);
            output.Position = 0;

            // Each page owns three objects: the page dictionary, JPEG image, and drawing instructions.
            var writer = new PdfWriter(output, checked(2 + pageCount * 3));
            writer.WriteHeader();
            writer.StartObject(1);
            writer.Write("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
            writer.StartObject(2);
            writer.Write($"<< /Type /Pages /Count {Integer(pageCount)} /Kids [");
            for (var index = 0; index < pageCount; index++)
                writer.Write($"{Integer(PageObject(index))} 0 R ");
            writer.Write("] >>\nendobj\n");

            progress?.Report(0);
            for (var index = 0; index < pageCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var strokes = await loadStrokesAsync((uint)index);
                using (var page = document.GetPage((uint)index))
                using (var bitmap = new InMemoryRandomAccessStream())
                {
                    var sizeInDips = page.Size;
                    if (!IsPositiveFinite(sizeInDips.Width) || !IsPositiveFinite(sizeInDips.Height))
                        throw new InvalidDataException($"第 {index + 1} 页的尺寸无效。");

                    // Windows applies the view's display scale to the requested dimensions.
                    var scale = Math.Min(ExportPixelsPerDip, MaxImageSide / Math.Max(sizeInDips.Width, sizeInDips.Height))
                        / rasterizationScale;
                    await page.RenderToStreamAsync(bitmap, new PdfPageRenderOptions
                    {
                        BackgroundColor = Colors.White,
                        BitmapEncoderId = BitmapEncoder.JpegEncoderId,
                        DestinationWidth = (uint)Math.Max(1.0, Math.Round(sizeInDips.Width * scale)),
                        DestinationHeight = (uint)Math.Max(1.0, Math.Round(sizeInDips.Height * scale)),
                        IsIgnoringHighContrast = true
                    }).AsTask(cancellationToken);

                    if (renderTextAsync != null)
                        await renderTextAsync((uint)index, bitmap);
                    bitmap.Seek(0);
                    var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, bitmap).AsTask(cancellationToken);
                    bitmap.Seek(0);
                    var width = sizeInDips.Width * PointsPerDip;
                    var height = sizeInDips.Height * PointsPerDip;
                    var resources = new StringBuilder();
                    var content = BuildPageContent(width, height, strokes, resources);
                    var id = PageObject(index);

                    writer.StartObject(id);
                    writer.Write(
                        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Number(width)} {Number(height)}] " +
                        $"/Resources << /XObject << /PageImage {Integer(id + 1)} 0 R >> {resources} >> " +
                        $"/Contents {Integer(id + 2)} 0 R >>\nendobj\n");

                    writer.StartObject(id + 1);
                    writer.Write(
                        $"<< /Type /XObject /Subtype /Image /Width {Integer(decoder.PixelWidth)} " +
                        $"/Height {Integer(decoder.PixelHeight)} /ColorSpace /DeviceRGB /BitsPerComponent 8 " +
                        $"/Filter /DCTDecode /Length {Integer(checked((long)bitmap.Size))} >>\nstream\n");
                    using (var imageStream = bitmap.GetInputStreamAt(0).AsStreamForRead())
                        await imageStream.CopyToAsync(output, 81920, cancellationToken);
                    writer.Write("\nendstream\nendobj\n");

                    writer.StartObject(id + 2);
                    writer.Write($"<< /Length {Integer(content.Length)} >>\nstream\n");
                    writer.Write(content);
                    writer.Write("\nendstream\nendobj\n");
                }

                if (index + 1 < pageCount)
                    progress?.Report((int)((index + 1L) * 100 / pageCount));
            }

            cancellationToken.ThrowIfCancellationRequested();
            writer.Finish();
            await output.FlushAsync(cancellationToken);
            progress?.Report(100);
        }

        private static byte[] BuildPageContent(
            double width,
            double height,
            IReadOnlyList<InkStroke> strokes,
            StringBuilder resources)
        {
            var content = new StringBuilder($"q\n{Number(width)} 0 0 {Number(height)} 0 0 cm\n/PageImage Do\nQ\n");
            if (strokes == null || strokes.Count == 0)
                return Encoding.ASCII.GetBytes(content.ToString());

            // XAML ink starts at the top left; PDF coordinates start at the bottom left.
            var scale = Number(width / ReferenceWidth);
            content.Append($"q\n{scale} 0 0 -{scale} 0 {Number(height)} cm\n");
            var alphaStates = new HashSet<int>();
            foreach (var stroke in strokes)
                AppendInk(content, stroke, alphaStates);
            content.Append("Q\n");

            if (alphaStates.Count != 0)
            {
                resources.Append("/ExtGState << ");
                foreach (var state in alphaStates)
                {
                    var opacity = Number((state & 255) / 255.0);
                    var blend = (state & 256) != 0 ? "Multiply" : "Normal";
                    resources.Append($"/GS{Integer(state)} << /Type /ExtGState /BM /{blend} /CA {opacity} /ca {opacity} >> ");
                }
                resources.Append(">>");
            }
            return Encoding.ASCII.GetBytes(content.ToString());
        }

        private static void AppendInk(StringBuilder content, InkStroke stroke, HashSet<int> alphaStates)
        {
            var segments = stroke.GetRenderingSegments();
            if (segments.Count == 0) return;

            var attributes = stroke.DrawingAttributes;
            var color = attributes.Color;
            if (color.A == 0) return;
            var highlighter = attributes.DrawAsHighlighter;
            var rectangular = attributes.PenTip == PenTipShape.Rectangle;
            var alpha = highlighter ? Math.Min((int)color.A, 128) : color.A;
            var width = Math.Max(0.1, rectangular ? attributes.Size.Height : attributes.Size.Width);
            var rgb = $"{Number(color.R / 255.0)} {Number(color.G / 255.0)} {Number(color.B / 255.0)}";

            content.Append($"q\n{rgb} RG\n{rgb} rg\n{(rectangular ? "2" : "1")} J\n1 j\n");
            if (highlighter || alpha < 255)
            {
                var state = alpha | (highlighter ? 256 : 0);
                alphaStates.Add(state);
                content.Append($"/GS{Integer(state)} gs\n");
            }

            var usePressure = !attributes.IgnorePressure && !highlighter && alpha == 255;
            var first = segments[0];
            if (segments.Count == 1)
            {
                var dotSize = usePressure ? PressureWidth(width, first.Pressure) : width;
                if (rectangular)
                {
                    var dotWidth = Math.Max(0.1, attributes.Size.Width) * dotSize / width;
                    content.Append(
                        $"{Number(first.Position.X - dotWidth / 2)} {Number(first.Position.Y - dotSize / 2)} " +
                        $"{Number(dotWidth)} {Number(dotSize)} re f\n");
                }
                else
                {
                    // A degenerate PDF path with round caps paints a circular dot.
                    content.Append($"{Number(dotSize)} w\n");
                    AppendPoint(content, first.Position, "m\n");
                    AppendPoint(content, first.Position, "l S\n");
                }
            }
            else if (usePressure)
            {
                for (var i = 1; i < segments.Count; i++)
                {
                    var from = segments[i - 1];
                    var to = segments[i];
                    content.Append($"{Number(PressureWidth(width, (from.Pressure + to.Pressure) / 2.0))} w\n");
                    AppendPoint(content, from.Position, "m\n");
                    AppendSegment(content, to, attributes.FitToCurve);
                    content.Append("S\n");
                }
            }
            else
            {
                // Paint highlighters in one operation so overlapping segments don't darken the stroke.
                content.Append($"{Number(width)} w\n");
                AppendPoint(content, first.Position, "m\n");
                for (var i = 1; i < segments.Count; i++)
                    AppendSegment(content, segments[i], attributes.FitToCurve);
                content.Append("S\n");
            }

            content.Append("Q\n");
        }

        private static void AppendSegment(StringBuilder content, InkStrokeRenderingSegment segment, bool useCurve)
        {
            if (useCurve)
            {
                AppendPoint(content, segment.BezierControlPoint1, "");
                AppendPoint(content, segment.BezierControlPoint2, "");
            }
            AppendPoint(content, segment.Position, useCurve ? "c\n" : "l\n");
        }

        private static void AppendPoint(StringBuilder content, Point point, string command)
        {
            content.Append(Number(point.X)).Append(' ').Append(Number(point.Y)).Append(' ').Append(command);
        }

        private static double PressureWidth(double width, double pressure)
        {
            return width * (0.35 + 1.3 * Math.Max(0.0, Math.Min(1.0, pressure)));
        }

        private static bool IsPositiveFinite(double value) => value > 0.0 && !double.IsInfinity(value);

        private static int PageObject(int index) => 3 + index * 3;

        private static string Integer(long value) => value.ToString(Invariant);

        private static string Number(double value) => value.ToString("0.#####", Invariant);

        internal sealed class NotebookPages
        {
            private readonly PdfWriter writer;
            private readonly int count;
            private int next;

            internal NotebookPages(Stream output, int pageCount)
            {
                if (pageCount < 1 || pageCount > 100000) throw new InvalidDataException();
                count = pageCount;
                writer = new PdfWriter(output, 2 + count * 3);
                writer.WriteHeader();
                writer.StartObject(1);
                writer.Write("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
                writer.StartObject(2);
                writer.Write("<< /Type /Pages /Count " + Integer(count) + " /Kids [");
                for (int n = 0; n < count; ++n) writer.Write(Integer(PageObject(n)) + " 0 R ");
                writer.Write("] >>\nendobj\n");
            }

            internal void Add(int index, byte[] jpeg, int width, int height)
            {
                if (index != next++ || index >= count || width <= 0 || height <= 0 ||
                    jpeg.Length < 2 || jpeg[0] != 0xff || jpeg[1] != 0xd8) throw new InvalidDataException();
                int id = PageObject(index);
                string h = Number(595d * height / width);
                writer.StartObject(id);
                writer.Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 {h}] " +
                    $"/Resources << /XObject << /Im {Integer(id + 1)} 0 R >> >> /Contents {Integer(id + 2)} 0 R >>\nendobj\n");
                writer.StartObject(id + 1);
                writer.Write($"<< /Type /XObject /Subtype /Image /Width {Integer(width)} /Height {Integer(height)} " +
                    $"/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {Integer(jpeg.Length)} >>\nstream\n");
                writer.Write(jpeg);
                writer.Write("\nendstream\nendobj\n");
                writer.StartObject(id + 2);
                string content = $"q 595 0 0 {h} 0 0 cm /Im Do Q\n";
                writer.Write($"<< /Length {Integer(content.Length)} >>\nstream\n{content}endstream\nendobj\n");
                if (next == count) writer.Finish();
            }
        }

        private sealed class PdfWriter
        {
            private readonly Stream _output;
            private readonly long[] _offsets;

            public PdfWriter(Stream output, int objectCount)
            {
                _output = output;
                _offsets = new long[objectCount + 1];
            }

            public void WriteHeader()
            {
                Write("%PDF-1.4\n");
                Write(new byte[] { 0x25, 0xe2, 0xe3, 0xcf, 0xd3, 0x0a });
            }

            public void StartObject(int id)
            {
                _offsets[id] = _output.Position;
                Write($"{Integer(id)} 0 obj\n");
            }

            public void Finish()
            {
                var startXref = _output.Position;
                Write($"xref\n0 {Integer(_offsets.Length)}\n0000000000 65535 f \n");
                for (var id = 1; id < _offsets.Length; id++)
                {
                    var offset = _offsets[id];
                    if (offset > 9999999999L)
                        throw new IOException("导出的 PDF 超出支持的文件大小。");
                    Write($"{offset.ToString("D10", Invariant)} 00000 n \n");
                }
                Write($"trailer\n<< /Size {Integer(_offsets.Length)} /Root 1 0 R >>\nstartxref\n{Integer(startXref)}\n%%EOF\n");
            }

            public void Write(string text) => Write(Encoding.ASCII.GetBytes(text));

            public void Write(byte[] bytes) => _output.Write(bytes, 0, bytes.Length);
        }
    }
}
