using System;
using System.Collections.Generic;
using Stream = System.IO.Stream;
using IOException = System.IO.IOException;
using Path = System.IO.Path;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Json;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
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
        private bool tableActive;
        private bool bookUnavailable;
        private MenuFlyout bookContextMenu;
        private readonly TaskCompletionSource<bool> bookReady = new TaskCompletionSource<bool>();
        private TaskCompletionSource<bool> bookFlush;
        private int flushId;
        private string htmlImport;
        private double lastRight, lastBottom;
        private TaskCompletionSource<bool> exportDone;
        private Stream exportStream;
        private AnnotatedPdfExporter.NotebookPages exportPages;
        internal event EventHandler<string> BookCommand;
        internal event EventHandler BookInfoChanged;
        internal string BookStats { get; private set; } = "";
        internal int BookZoomPercent { get; private set; } = 100;
        private double bookCornerInset;

        internal void SetBookCornerInset(double inset)
        {
            if (book == null || bookCornerInset == inset) return;
            bookCornerInset = inset;
            Notice.Margin = new Thickness(14, 14, 14, 14 + inset);
            if (!bookReady.Task.IsCompleted || bookUnavailable) return;
            var msg = BookGeometry(false);
            msg["type"] = Str("layout");
            Post(msg);
        }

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
            FocusHost.Margin = new Thickness(0, 44, 0, 0);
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
                core.AddWebResourceRequestedFilter(ImageOrigin + "*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += BookImageRequested;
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
            tableActive = false;
            bookContextMenu?.Hide();
            bookContextMenu = null;
            if (previous == null) return;
            bookReady.TrySetResult(false);
            bookFlush?.TrySetResult(false);
            if (previous.CoreWebView2 != null)
            {
                previous.CoreWebView2.WebMessageReceived -= BookMessage;
                previous.CoreWebView2.WebResourceRequested -= BookImageRequested;
            }
            previous.Close();
        }

        // The page identifies editor and table clicks; the XAML popup sits above
        // the drawing layer. Clicks on the strokes themselves go to BeginObjectMenu.
        private void ShowBookContextMenu(Point anchor, string selection, int tableRow)
        {
            HideObjectMenu();
            bookContextMenu?.Hide();
            Select(-1);
            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
            MenuFlyoutItem Item(string text, string action, string value = "", string shortcut = "", bool enabled = true)
            {
                var item = new MenuFlyoutItem
                {
                    Text = text,
                    IsEnabled = enabled,
                    KeyboardAcceleratorTextOverride = shortcut
                };
                item.Click += (sender, args) =>
                {
                    if (action == "cut" || action == "copy")
                        CopyBookSelection(selection, action == "cut");
                    else if (action == "paste")
                        _ = PasteAsync(pendingNotebookClick, tableRow >= 0);
                    else
                        SendBookCommand(action, value);
                };
                return item;
            }
            MenuFlyoutSubItem Group(string text, params MenuFlyoutItem[] items)
            {
                var group = new MenuFlyoutSubItem { Text = text };
                foreach (var item in items)
                    group.Items.Add(item);
                return group;
            }

            if (tableRow >= 0)
            {
                menu.Items.Add(Item("插入图片…", "chooseImage"));
                menu.Items.Add(Item("粘贴", "paste", shortcut: "Ctrl+V"));
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(Item("在上方插入行", "rowAbove"));
                menu.Items.Add(Item("在下方插入行", "rowBelow"));
                menu.Items.Add(Item("删除行", "rowDelete", enabled: tableRow > 0));
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(Item("在左侧插入列", "colLeft"));
                menu.Items.Add(Item("在右侧插入列", "colRight"));
                menu.Items.Add(Item("删除列", "colDelete"));
            }
            else
            {
                menu.Items.Add(Item("剪切", "cut", shortcut: "Ctrl+X", enabled: selection.Length > 0));
                menu.Items.Add(Item("复制", "copy", shortcut: "Ctrl+C", enabled: selection.Length > 0));
                menu.Items.Add(Item("粘贴", "paste", shortcut: "Ctrl+V"));
                menu.Items.Add(new MenuFlyoutSeparator());
                var headings = new MenuFlyoutSubItem { Text = "标题" };
                const string levels = "一二三四五";
                for (int i = 0; i < levels.Length; i++)
                    headings.Items.Add(Item(levels[i] + "级标题", "heading", new string('#', i + 1)));
                menu.Items.Add(headings);
            }
            menu.Items.Add(new MenuFlyoutSeparator());

            var insert = Group("插入",
                Item("链接", "link", shortcut: "Ctrl+K"),
                Item("脚注", "footnote"),
                Item("分隔线", "rule"),
                Item("日期和时间", "date", shortcut: "F5"));
            if (tableRow < 0) insert.Items.Insert(0, Item("插入图片…", "chooseImage"));
            menu.Items.Add(insert);
            menu.Items.Add(Group("代码与公式",
                Item("Mermaid 图表", "diagram")));
            menu.Items.Add(Group("文字样式",
                Item("上标", "sup"),
                Item("下标", "sub")));
            menu.Items.Add(Group("文档",
                Item("文档目录", "toc"),
                Item("转到行…", "goto", shortcut: "Ctrl+G"),
                Item("查找和替换", "find", shortcut: "Ctrl+F")));

            bookContextMenu = menu;
            menu.Closed += (sender, args) =>
            {
                if (bookContextMenu == menu)
                    bookContextMenu = null;
            };
            if (Viewport.XamlRoot != null)
                menu.XamlRoot = Viewport.XamlRoot;
            menu.ShowAt(Viewport, new FlyoutShowOptions { Position = anchor });
        }

        private void CopyBookSelection(string selection, bool cut)
        {
            if (selection.Length == 0) return;
            try
            {
                var content = new DataPackage();
                content.SetText(selection);
                Clipboard.SetContent(content);
                if (cut) SendBookCommand("cut", selection);
                else book?.Focus(FocusState.Programmatic);
            }
            catch (Exception) { ShowNotice("无法写入剪贴板，请重试。"); }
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
            if (!typing) LeaveTable();
            Viewport.Background = typing ? null : new SolidColorBrush(Colors.Transparent);
            Scene.IsHitTestVisible = typing;
            Preview.IsHitTestVisible = typing;
            webHistory = typing;
        }

        // Native flyouts, the toolbar and the picker temporarily take focus
        // away from WebView2. Only an actual canvas action leaves the cell.
        private void LeaveTable()
        {
            if (!tableActive) return;
            tableActive = false;
            Post(new JsonObject { ["type"] = Str("command"), ["action"] = Str("leaveTable") });
        }

        private JsonObject BookGeometry(bool scroll, bool export = false)
        {
            double right = 0, bottom = 0;
            double padding = export ? 24 : Math.Max(24, bookCornerInset / notebookZoom);
            foreach (var obj in objects)
            {
                var bounds = CapacityBounds(obj);
                right = Math.Max(right, bounds.Right + 12);
                bottom = Math.Max(bottom, bounds.Bottom + padding);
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
            if (!export) msg["cornerInset"] = Num(bookCornerInset);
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
                        var storedImages = Value(documentSettings, "tableImages", JsonValueType.Object)?.GetObject();
                        if (storedImages != null)
                            foreach (var pair in storedImages)
                                if (WorkspaceImages.IsReference(pair.Value.GetString())) bookImages.Add(pair.Value.GetString());
                        var init = BookGeometry(true);
                        init["type"] = Str("init");
                        init["nativeContextMenu"] = JsonValue.CreateBooleanValue(true);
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
                        if (layer.GetNamedArray("objects").Any(v => v.GetObject().GetNamedString("type") == "Image" &&
                            WorkspaceImages.IsReference(v.GetObject().GetNamedString("content"))))
                            throw new IOException("导入文件中缺少内嵌图片。");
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
                        var settings = msg.GetNamedObject("settings");
                        // The web editor sends a complete image map only when
                        // its membership changes. An explicit {} clears it.
                        if (!settings.ContainsKey("tableImages") && documentSettings.ContainsKey("tableImages"))
                            settings["tableImages"] = documentSettings["tableImages"];
                        documentSettings = settings;
                        webUndo = msg.GetNamedBoolean("undo");
                        webRedo = msg.GetNamedBoolean("redo");
                        webHistory = true;
                        TitleBox.Text = msg.GetNamedString("title");
                        RefreshActions();
                        Changed?.Invoke(this, EventArgs.Empty);
                        break;
                    case "stats":
                        BookStats = msg.GetNamedString("text");
                        BookInfoChanged?.Invoke(this, EventArgs.Empty);
                        break;
                    case "layout":
                        syncingDocument = true;
                        try
                        {
                            notebookZoom = Clamp(Number(msg, "zoom", 1), .55, 3.2);
                            int percent = (int)Math.Round(notebookZoom * 100, MidpointRounding.AwayFromZero);
                            if (BookZoomPercent != percent)
                            {
                                BookZoomPercent = percent;
                                BookInfoChanged?.Invoke(this, EventArgs.Empty);
                            }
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
                        LeaveTable();
                        pendingNotebookClick = new Point(Number(msg,"x"), Math.Max(NotebookHeaderHeight,Number(msg,"y")));
                        int hit = FindObject(pendingNotebookClick, false);
                        StartEditor(pendingNotebookClick, hit >= 0 && objects[hit].Kind == ObjectKind.Text ? hit : -1);
                        break;
                    case "tableFocus":
                        tableActive = msg.GetNamedBoolean("active", false);
                        break;
                    case "contextMenu":
                        if (!ready || capturedPointer.HasValue) break;
                        try
                        {
                            var point = new Point(Number(msg, "x"), Number(msg, "y"));
                            var anchor = book.TransformToVisual(Viewport).TransformPoint(point);
                            pendingNotebookClick = World(anchor);
                            int row = (int)Number(msg, "tableRow", -1);
                            tableActive = row >= 0;
                            ShowBookContextMenu(anchor, msg.GetNamedString("selection", ""), row);
                        }
                        catch (Exception ex) { ShowNotice("无法显示右键菜单：" + ex.Message); }
                        break;
                    case "command": BookCommand?.Invoke(this, msg.GetNamedString("action")); break;
                    case "flushed":
                        if (Number(msg, "id") == flushId) bookFlush?.TrySetResult(true);
                        break;
                    case "image":
                        pendingNotebookClick = new Point(Number(msg,"x",76), Math.Max(NotebookHeaderHeight,Number(msg,"y")));
                        await PasteAsync(pendingNotebookClick, msg.GetNamedBoolean("table", false));
                        break;
                    case "chooseImage": await OpenImageAsync(msg.GetNamedBoolean("table", false)); break;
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

        internal async Task ImportBookAsync(string text, string extension)
        {
            if (extension == ".html" || extension == ".htm") htmlImport = text;
            else
            {
                if (text.Contains("\r\n")) documentSettings["crlf"] = JsonValue.CreateBooleanValue(true);
                documentText = text.Replace("\r\n","\n").Replace('\r','\n');
                // Extract self-contained Markdown before the large payload reaches
                // WebView2, the undo stack, or the limit for the drawing record.
                if (extension != ".txt" && documentText.Contains("![图片](data:image/"))
                {
                    var images = new JsonObject();
                    var ids = new Dictionary<string, string>();
                    var result = new System.Text.StringBuilder();
                    int start = 0;
                    foreach (Match match in Regex.Matches(documentText,
                        @"!\[图片\]\(data:image/(?:png|jpeg);base64,([a-zA-Z0-9+/]+={0,2})( ""width=[0-9]{1,4}"")?\)"))
                    {
                        if (match.Groups[1].Length > WorkspaceImages.MaxBytes / 3 * 4)
                            throw new IOException("文档中的单张图片超过 12 MiB。");
                        string reference = await StoreInlineAsync(match.Groups[1].Value);
                        if (!ids.TryGetValue(reference, out string id))
                        {
                            ids.Add(reference, id = Guid.NewGuid().ToString("N"));
                            images[id] = Str(reference);
                        }
                        result.Append(documentText, start, match.Index - start);
                        result.Append("![图片](nbimg:").Append(id).Append(match.Groups[2].Value).Append(')');
                        start = match.Index + match.Length;
                    }
                    if (images.Count != 0)
                    {
                        documentText = result.Append(documentText, start, documentText.Length - start).ToString();
                        documentSettings["tableImages"] = images;
                    }
                }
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
                if (action != "larger" && action != "smaller" && action != "resetZoom")
                {
                    CloseEditor(true);
                    SetTool(Tool.Pan);
                    book.Focus(FocusState.Programmatic);
                }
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

        internal async Task ExportTextAsync(Stream output, bool markdown)
        {
            CloseEditor(true);
            var images = Value(documentSettings, "tableImages", JsonValueType.Object)?.GetObject();
            string text = documentText;
            bool crlf = documentSettings.GetNamedBoolean("crlf", false);
            string newline = crlf ? "\r\n" : "\n";
            string Normalize(string part) => part.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", newline);
            using (var writer = new System.IO.StreamWriter(output, new System.Text.UTF8Encoding(false, true), 65536, true))
            {
                // Resolve images one at a time instead of building a second copy of
                // the entire notebook (including all of its Base64 data) in memory.
                async Task WriteImageAsync(string data)
                {
                    bool linked = WorkspaceImages.IsReference(data);
                    if (!linked && !WorkspaceImages.IsInlineImage(data)) throw new IOException("无法读取笔记中的图片。");
                    bool jpeg = linked ? data.EndsWith(".jpg", StringComparison.Ordinal) : data.StartsWith("/9j/", StringComparison.Ordinal);
                    await writer.WriteAsync("data:image/" + (jpeg ? "jpeg" : "png") + ";base64,");
                    if (!linked) { await writer.WriteAsync(data); return; }
                    var bytes = await WorkspaceImages.ReadAsync(data);
                    const int block = 48 * 1024;
                    for (int n = 0; n < bytes.Length; n += block)
                        await writer.WriteAsync(Convert.ToBase64String(bytes, n, Math.Min(block, bytes.Length - n)));
                }

                int start = 0;
                if (images != null)
                {
                    foreach (Match match in Regex.Matches(text, @"!\[[^\]\r\n]{0,256}\]\(nbimg:([0-9a-f]{32})(?: ""width=[0-9]{1,4}"")?\)"))
                    {
                        var id = match.Groups[1];
                        string data = Value(images, id.Value, JsonValueType.String)?.GetString();
                        if (string.IsNullOrEmpty(data)) continue;
                        await writer.WriteAsync(Normalize(text.Substring(start, match.Index - start)));
                        start = match.Index + match.Length;
                        if (!markdown) { await writer.WriteAsync("[图片]"); continue; }
                        await writer.WriteAsync(text.Substring(match.Index, id.Index - "nbimg:".Length - match.Index));
                        await WriteImageAsync(data);
                        await writer.WriteAsync(text.Substring(id.Index + id.Length, start - id.Index - id.Length));
                    }
                }
                await writer.WriteAsync(Normalize(text.Substring(start)));
                bool separate = text.Length > 0;
                foreach (var o in objects.OrderBy(i => i.Y).ThenBy(i => i.X))
                {
                    if (o.Kind != ObjectKind.Text && !(markdown && o.Kind == ObjectKind.Image)) continue;
                    if (separate) await writer.WriteAsync(newline + newline);
                    separate = true;
                    if (o.Kind == ObjectKind.Text) await writer.WriteAsync(Normalize(o.Content));
                    else
                    {
                        await writer.WriteAsync("![图片](");
                        await WriteImageAsync(o.Content);
                        await writer.WriteAsync(" \"width=" + (int)Clamp(Math.Round(o.W), 32, 1600) + "\")");
                    }
                }
                await writer.FlushAsync();
            }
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
                if (obj.Kind == ObjectKind.Image && WorkspaceImages.IsReference(obj.Content))
                    bookImages.Add(obj.Content);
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
