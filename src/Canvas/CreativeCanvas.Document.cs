using System;
using System.Collections.Generic;
using Stream = System.IO.Stream;
using IOException = System.IO.IOException;
using Path = System.IO.Path;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel;
using Windows.Data.Json;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using WebView2 = Microsoft.UI.Xaml.Controls.WebView2;

namespace JohnnyboardPdf
{
    public sealed partial class CreativeCanvas
    {
        private const string BookUrl = "https://notebook.local/index.html";
        private WebView2 book;
        private string documentText = "";
        private JsonObject documentSettings = new JsonObject();
        private bool hasBody, syncingDocument, webUndo, webRedo, webHistory;
        private bool bookUnavailable;
        private readonly TaskCompletionSource<bool> bookReady = new TaskCompletionSource<bool>();
        private TaskCompletionSource<bool> bookFlush;
        private int flushId;
        private string htmlImport;
        private double lastRight, lastBottom;
        private TaskCompletionSource<bool> exportDone;
        private Stream exportStream;
        private AnnotatedPdfExporter.NotebookPages exportPages;
        internal event EventHandler<string> BookCommand;

        private void ConfigureBook(string markdown, bool previewOnly)
        {
            documentText = hasBody || objects.Count == 0 ? markdown ?? "" : "";
            // Legacy "markdown" was a lossy duplicate of the drawing text.
            // Migrate a simple column only. Scattered notes retain their coordinates.
            if (!hasBody && objects.Count != 0 && objects.All(i => i.Kind == ObjectKind.Text && i.OnRule))
            {
                var lines = objects.OrderBy(i => i.Y).ToArray();
                var rows = lines.Select(i => (int)Math.Floor((i.Y - NotebookHeaderHeight) / NotebookRuleSpacing)).ToArray();
                if (rows[0] >= 0 && rows.Distinct().Count() == rows.Length && rows.Last() < 100000 &&
                    lines.All(i => Math.Abs(i.X - lines[0].X) < 8 && Math.Abs(i.X - NotebookTitleX) < 44 &&
                        i.Color == lines[0].Color && i.FontSize == lines[0].FontSize))
                {
                    var body = new string[rows.Last() + 1];
                    for (int n = 0; n < lines.Length; ++n) body[rows[n]] = lines[n].Content;
                    documentText = string.Join("\n", body);
                    documentSettings.SetNamedValue("size", JsonValue.CreateNumberValue(lines[0].FontSize));
                    objects.Clear();
                }
            }
            if (previewOnly) return;
            RenderAll();
            Paper.Visibility = Visibility.Collapsed;
            DocumentHost.Visibility = Visibility.Visible;
            FocusHost.Margin = new Thickness(0, 44, 0, 26);
            book = new WebView2();
            DocumentHost.Children.Add(book);
            SetTool(Tool.Pan);
            book.Loaded += StartBook;
        }

        private async void StartBook(object sender, RoutedEventArgs args)
        {
            var control = book;
            if (control == null) return;
            control.Loaded -= StartBook;
            try
            {
                await control.EnsureCoreWebView2Async();
                if (book != control) return;
                var core = control.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.SetVirtualHostNameToFolderMapping("notebook.local",
                    Path.Combine(Package.Current.InstalledLocation.Path, "Assets", "Notebook"),
                    CoreWebView2HostResourceAccessKind.DenyCors);
                core.NavigationStarting += (s, e) => e.Cancel = e.Uri != BookUrl;
                core.NewWindowRequested += (s, e) => e.Handled = true;
                core.WebMessageReceived += BookMessage;
                core.ContextMenuRequested += BookContextMenuRequested;
                core.ProcessFailed += (s, e) => BookFailure("正文进程已关闭，请保存后重新打开笔记。");
                core.NavigationCompleted += (s, e) =>
                {
                    if (!e.IsSuccess) BookFailure("正文加载失败：" + e.WebErrorStatus);
                };
                core.Navigate(BookUrl);
            }
            catch (Exception error) { BookFailure("无法启动编辑器，请检查 WebView2 运行时。" + error.Message); }
        }

        private void BookFailure(string message)
        {
            if (book == null) return;
            bookUnavailable = true;
            bookReady.TrySetResult(false);
            bookFlush?.TrySetResult(false);
            exportDone?.TrySetException(new IOException(message));
            ShowNotice(message);
        }

        internal void DisposeBook()
        {
            var previous = book;
            book = null;
            if (previous == null) return;
            bookReady.TrySetResult(false);
            bookFlush?.TrySetResult(false);
            if (previous.CoreWebView2 != null) previous.CoreWebView2.WebMessageReceived -= BookMessage;
            if (previous.CoreWebView2 != null) previous.CoreWebView2.ContextMenuRequested -= BookContextMenuRequested;
            previous.Close();
        }

        // While a typing tool lets the pointer fall through to the document, a
        // right-click never reaches the viewport. Claim it here only when it
        // lands on a canvas object, so left-click typing and the document's own
        // menu keep working exactly as before.
        private void BookContextMenuRequested(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs args)
        {
            if (!ready || book == null || capturedPointer.HasValue)
                return;
            Point anchor;
            try
            {
                anchor = book.TransformToVisual(Viewport).TransformPoint(args.Location);
            }
            catch (ArgumentException)
            {
                return;
            }
            Point location = World(anchor);
            if (FindObject(location, false) < 0)
                return;
            args.Handled = true;
            ShowObjectMenu(location, anchor);
        }

        private static JsonValue Str(string value) => JsonValue.CreateStringValue(value ?? "");
        private static JsonValue Num(double value) => JsonValue.CreateNumberValue(value);
        private void Post(JsonObject value) => book?.CoreWebView2?.PostWebMessageAsJson(value.Stringify());

        private JsonObject ColorsForBook()
        {
            JsonValue Hex(Color c) => Str($"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}");
            JsonValue Resource(string key) => Hex(((SolidColorBrush)Resources[key + "Brush"]).Color);
            return new JsonObject
            {
                ["paper"] = Resource("NotebookPaper"), ["ink"] = Resource("CanvasText"),
                ["chrome"] = Resource("CanvasChrome"), ["muted"] = Resource("CanvasMuted"),
                ["edge"] = Resource("CanvasButtonBorder"), ["hover"] = Resource("CanvasButtonHover"),
                ["accent"] = Resource("CanvasAccent"), ["rule"] = Hex(notebookRuleBrush.Color),
                ["margin"] = Hex(notebookMarginBrush.Color)
            };
        }

        private void SendColors()
        {
            if (book != null && bookReady.Task.IsCompleted)
                Post(new JsonObject { ["type"] = Str("colors"), ["colors"] = ColorsForBook() });
        }

        private void UpdateBookInput()
        {
            if (book == null) return;
            bool typing = tool == Tool.Pan || tool == Tool.Text;
            Viewport.Background = typing ? null : new SolidColorBrush(Colors.Transparent);
            Scene.IsHitTestVisible = typing;
            Preview.IsHitTestVisible = false;
            webHistory = typing;
        }

        private JsonObject BookGeometry(bool scroll, bool export = false)
        {
            double right = 0, bottom = 0;
            foreach (var obj in objects)
            {
                var bounds = CapacityBounds(obj);
                right = Math.Max(right, bounds.Right + 12);
                bottom = Math.Max(bottom, bounds.Bottom + 24);
            }
            if (!export)
            {
                bottom = Math.Max(bottom, SheetHeight);
                if (scroll)
                {
                    if (camera.X < 0) right = Math.Max(right, (Viewport.ActualWidth - camera.X) / notebookZoom);
                    bottom = Math.Max(bottom, (Viewport.ActualHeight - camera.Y) / notebookZoom);
                }
            }
            var msg = new JsonObject { ["right"] = Num(right), ["bottom"] = Num(bottom), ["zoom"] = Num(notebookZoom) };
            if (scroll) { msg["x"] = Num(-camera.X); msg["y"] = Num(-camera.Y); }
            return msg;
        }

        private void SendBookLayout(bool scroll)
        {
            if (book == null || !bookReady.Task.IsCompleted) return;
            var msg = BookGeometry(scroll);
            double x = msg.GetNamedNumber("right"), y = msg.GetNamedNumber("bottom");
            if (!scroll && x == lastRight && y == lastBottom) return;
            lastRight = x;
            lastBottom = y;
            msg["type"] = Str("layout");
            Post(msg);
        }

        private async void BookMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (book == null || args.Source != BookUrl) return;
            try
            {
                var msg = JsonObject.Parse(args.WebMessageAsJson);
                switch (msg.GetNamedString("type"))
                {
                    case "init":
                        var init = BookGeometry(true);
                        init["type"] = Str("init");
                        init["title"] = Str(TitleBox.Text);
                        init["date"] = Str(HeaderDate.Text);
                        init["text"] = Str(documentText);
                        init["settings"] = documentSettings;
                        init["colors"] = ColorsForBook();
                        if (htmlImport != null) init["html"] = Str(htmlImport);
                        Post(init);
                        break;
                    case "ready":
                        if (bookReady.Task.IsCompleted) break;
                        var size = BookGeometry(false);
                        size["type"] = Str("layout");
                        Post(size);
                        bookUnavailable = false;
                        bookReady.TrySetResult(true);
                        htmlImport = null;
                        break;
                    case "layer":
                        if (htmlImport == null) break;
                        var layer = msg.GetNamedObject("layer");
                        ValidateBackup(layer.Stringify());
                        var importedObjects = layer.GetNamedArray("objects").Select(o => ReadObject(o.GetObject())).ToArray();
                        foreach (var item in importedObjects)
                        {
                            KeepOnSheet(item);
                            objects.Add(item);
                        }
                        RenderAll();
                        break;
                    case "changed":
                        documentText = msg.GetNamedString("text");
                        documentSettings = msg.GetNamedObject("settings");
                        webUndo = msg.GetNamedBoolean("undo");
                        webRedo = msg.GetNamedBoolean("redo");
                        webHistory = true;
                        TitleBox.Text = msg.GetNamedString("title");
                        RefreshActions();
                        Changed?.Invoke(this, EventArgs.Empty);
                        break;
                    case "layout":
                        syncingDocument = true;
                        try
                        {
                            notebookZoom = Clamp(Number(msg, "zoom", 1), .55, 3.2);
                            camera = new Point(-Number(msg,"x"), -Number(msg,"y"));
                            notebookWidth = Math.Max(notebookWidth, Number(msg, "width", SheetWidth));
                            notebookHeight = Math.Max(notebookHeight, Number(msg, "height", SheetHeight));
                            Scene.Clip = new RectangleGeometry { Rect = new Rect(0, 0, notebookWidth, notebookHeight) };
                            UpdateView();
                        }
                        finally { syncingDocument = false; }
                        break;
                    case "title":
                        TitleBox.Text = msg.GetNamedString("title");
                        CommitTitle();
                        break;
                    case "box":
                        if (tool != Tool.Pan && tool != Tool.Text) break;
                        pendingNotebookClick = new Point(Number(msg,"x"), Math.Max(NotebookHeaderHeight,Number(msg,"y")));
                        int hit = FindObject(pendingNotebookClick, false);
                        StartEditor(pendingNotebookClick, hit >= 0 && objects[hit].Kind == ObjectKind.Text ? hit : -1);
                        break;
                    case "command": BookCommand?.Invoke(this, msg.GetNamedString("action")); break;
                    case "flushed":
                        if (Number(msg, "id") == flushId) bookFlush?.TrySetResult(true);
                        break;
                    case "image":
                        pendingNotebookClick = new Point(Number(msg,"x",76), Math.Max(NotebookHeaderHeight,Number(msg,"y")));
                        await PasteAsync(pendingNotebookClick);
                        break;
                    case "chooseImage": OpenImage_Click(this, null); break;
                    case "link":
                        if (Uri.TryCreate(msg.GetNamedString("url"), UriKind.Absolute, out var url) &&
                            (url.Scheme == "http" || url.Scheme == "https")) await Launcher.LaunchUriAsync(url);
                        break;
                    case "result": AcceptBookExport(msg); break;
                    case "error":
                        string error = msg.GetNamedString("error");
                        if (msg.GetNamedString("task","") == "init") BookFailure(error);
                        else
                        {
                            exportDone?.TrySetException(new MainPage.WorkspaceActionException(error));
                            ShowNotice(error);
                        }
                        break;
                }
            }
            catch (Exception ex) { BookFailure(ex.Message); }
        }

        internal void ImportBook(string text, string extension)
        {
            if (extension == ".html" || extension == ".htm") htmlImport = text;
            else
            {
                if (text.Contains("\r\n")) documentSettings["crlf"] = JsonValue.CreateBooleanValue(true);
                documentText = text.Replace("\r\n","\n").Replace('\r','\n');
            }
            if (extension == ".txt") documentSettings["plain"] = JsonValue.CreateBooleanValue(true);
        }

        internal async Task SyncBookAsync()
        {
            if (book == null || bookUnavailable && htmlImport == null) return;
            if (await Task.WhenAny(bookReady.Task, Task.Delay(15000)) != bookReady.Task || !await bookReady.Task)
                throw new IOException("笔记正文未完成加载。");
            var previous = bookFlush;
            if (previous != null && !previous.Task.IsCompleted) await previous.Task;
            var flush = bookFlush = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(new JsonObject { ["type"] = Str("flush"), ["id"] = Num(++flushId) });
            if (await Task.WhenAny(flush.Task, Task.Delay(6000)) != flush.Task || !await flush.Task)
            {
                flush.TrySetResult(false);
                throw new IOException("未能读取最新正文。");
            }
        }

        internal async void SendBookCommand(string action, string value = "")
        {
            if (book == null || !await bookReady.Task || book == null) return;
            try
            {
                CloseEditor(true);
                SetTool(Tool.Pan);
                book.Focus(FocusState.Programmatic);
                Post(new JsonObject { ["type"] = Str("command"), ["action"] = Str(action), ["value"] = Str(value) });
            }
            catch (Exception ex) { ShowNotice(ex.Message); }
        }

        internal string SearchText() => SearchText(Serialize(), documentText);
        internal static string SearchText(string json, string body)
        {
            if (string.IsNullOrEmpty(json)) return body ?? "";
            var data = JsonObject.Parse(json);
            var parts = new List<string> { data.GetNamedString("title", "") };
            var objects = data.GetNamedArray("objects");
            if (data.ContainsKey("bodyStyle") || objects.Count == 0) parts.Add(body);
            parts.AddRange(objects.Select(v => v.GetObject()).Where(v => v.GetNamedString("type") == "Text")
                .OrderBy(v => Number(v,"y")).ThenBy(v => Number(v,"x")).Select(v => v.GetNamedString("content", "")));
            return string.Join("\n", parts);
        }

        internal void ShowSearchHit(string query)
        {
            if (documentText.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                SendBookCommand("find", query);
                return;
            }
            int i = objects.FindIndex(o => o.Kind == ObjectKind.Text &&
                o.Content.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
            if (i < 0) return;
            var obj = objects[i];
            camera = new Point(80 - obj.X * notebookZoom, 120 - obj.Y * notebookZoom);
            UpdateView();
            SetTool(Tool.Select);
            Select(i);
            StartEditor(new Point(obj.X, obj.Y), i);
            editor?.Select(obj.Content.IndexOf(query, StringComparison.OrdinalIgnoreCase), query.Length);
        }

        internal string ExportText(bool markdown)
        {
            CloseEditor(true);
            var parts = new List<string>();
            if (documentText.Length > 0) parts.Add(documentText);
            foreach (var o in objects.OrderBy(i => i.Y).ThenBy(i => i.X))
            {
                if (o.Kind == ObjectKind.Text) parts.Add(o.Content);
                else if (markdown && o.Kind == ObjectKind.Image)
                    parts.Add("![图片](data:" + "image/png;base64," + o.Content + ")");
            }
            var text = string.Join("\n\n", parts).Replace("\r\n","\n").Replace('\r','\n');
            return documentSettings.GetNamedBoolean("crlf", false) ? text.Replace("\n","\r\n") : text;
        }

        internal async Task ExportBookAsync(Stream output, string format)
        {
            if (bookUnavailable) throw new MainPage.WorkspaceActionException("正文编辑器不可用，请重新打开笔记后导出。");
            CloseEditor(true);
            var message = BookGeometry(false, true);
            message["type"] = Str("export");
            message["format"] = Str(format);
            var entries = new JsonArray();
            foreach (var obj in objects)
            {
                var item = WriteObject(obj);
                Color display = ContentColor(obj.Color);
                item["displayColor"] = Num(display.R << 16 | display.G << 8 | display.B);
                entries.Add(item);
            }
            message["objects"] = entries;
            exportStream = output;
            exportDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Post(message);
                if (await Task.WhenAny(exportDone.Task, Task.Delay(TimeSpan.FromMinutes(5))) != exportDone.Task)
                    throw new IOException("笔记导出超时。");
                await exportDone.Task;
            }
            finally { exportStream = null; exportPages = null; exportDone = null; }
        }

        private void AcceptBookExport(JsonObject data)
        {
            if (exportStream == null || exportDone.Task.IsCompleted) return;
            if (data.ContainsKey("html"))
            {
                var html = System.Text.Encoding.UTF8.GetBytes(data.GetNamedString("html"));
                exportStream.Write(html, 0, html.Length);
            }
            else
            {
                byte[] bytes = Convert.FromBase64String(data.GetNamedString("image"));
                if (bytes.Length < 4) throw new IOException();
                if (bytes[0] == 0x89) exportStream.Write(bytes, 0, bytes.Length);
                else
                {
                    int page = (int)Number(data, "page"), count = (int)Number(data, "pages");
                    if (page == 0) exportPages = new AnnotatedPdfExporter.NotebookPages(exportStream, count);
                    exportPages.Add(page, bytes, (int)Number(data,"width"), (int)Number(data,"height"));
                    if (page + 1 < count) return;
                }
            }
            exportDone.TrySetResult(true);
        }
    }
}
