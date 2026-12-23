using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private async void TextLayer_Tapped(PdfPageView page, TappedRoutedEventArgs args)
        {
            if (busy || !showingPdf || tool != RadialInkCommand.Text || page.InkKey == null)
                return;
            args.Handled = true;
            var original = (args.OriginalSource as FrameworkElement)?.Tag as PdfTextNote;
            var point = args.GetPosition(page.TextLayer);
            SelectPage(page.Index);
            QuickTools.Close();
            await RunActionAsync(async () =>
            {
                if (original == null && page.Ink.Notes.Length >= PdfTextNote.MaxNotes)
                    throw new WorkspaceActionException("此页的文本框已达上限。");
                var editor = new TextBox
                {
                    Text = original?.Text ?? "", MaxLength = PdfTextNote.MaxLength, MinHeight = 96,
                    MaxHeight = 260, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap
                };
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = original == null ? "添加文本框" : "编辑文本框",
                    Content = editor, PrimaryButtonText = "确定", CloseButtonText = "取消",
                    SecondaryButtonText = original == null ? "" : "删除"
                };
                dialog.Opened += (s, e) => editor.Focus(FocusState.Programmatic);
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Secondary)
                    page.Ink.EditNote(original, null);
                else if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(editor.Text) &&
                    editor.Text != original?.Text)
                {
                    var note = new PdfTextNote(original?.X ?? Math.Max(0, Math.Min(ReferenceWidth - 110, point.X)),
                        original?.Y ?? Math.Max(0, Math.Min(page.Height - 32, point.Y)), editor.Text);
                    page.Ink.EditNote(original, note);
                }
            }, "无法编辑文本框");
        }

        private static void AddTextNotes(Canvas canvas, PdfTextNote[] notes, double height)
        {
            foreach (var note in notes)
            {
                var text = new TextBlock
                {
                    Text = note.Text, Tag = note, FontSize = 20, TextWrapping = TextWrapping.Wrap,
                    MaxWidth = Math.Min(420, ReferenceWidth - note.X),
                    MaxHeight = height, Foreground = new SolidColorBrush(Color.FromArgb(255, 26, 52, 87))
                };
                text.Measure(new Windows.Foundation.Size(text.MaxWidth, height));
                Canvas.SetLeft(text, note.X);
                Canvas.SetTop(text, Math.Max(0, Math.Min(note.Y, height - text.DesiredSize.Height)));
                canvas.Children.Add(text);
            }
        }

        // Render only pages with text, using the same Windows font fallback and wrapping as the editor.
        private async Task RenderPdfTextAsync(InMemoryRandomAccessStream image, PdfTextNote[] notes)
        {
            if (notes.Length == 0)
                return;
            image.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(image);
            int width = (int)decoder.PixelWidth, pixelsHigh = (int)decoder.PixelHeight;
            image.Seek(0);
            var source = new WriteableBitmap(width, pixelsHigh);
            await source.SetSourceAsync(image);
            double height = ReferenceWidth * pixelsHigh / width;
            var layer = new Canvas
            {
                Width = ReferenceWidth, Height = height, IsHitTestVisible = false,
                Background = new ImageBrush { ImageSource = source, Stretch = Stretch.Fill },
                Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, ReferenceWidth, height) }
            };
            AddTextNotes(layer, notes, height);
            RenderStage.Children.Add(layer);
            try
            {
                RenderStage.UpdateLayout();
                var rendered = new RenderTargetBitmap();
                await rendered.RenderAsync(layer, Math.Max(1, (int)Math.Round(width / RasterizationScale)),
                    Math.Max(1, (int)Math.Round(pixelsHigh / RasterizationScale)));
                var pixels = (await rendered.GetPixelsAsync()).ToArray();
                image.Seek(0);
                image.Size = 0;
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, image);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                    (uint)rendered.PixelWidth, (uint)rendered.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync();
            }
            finally
            {
                RenderStage.Children.Remove(layer);
            }
        }
    }
}
