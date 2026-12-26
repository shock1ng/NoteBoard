using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Input;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private static readonly string[] TextFormats = { ".txt", ".md", ".markdown", ".html", ".htm" };

        private void BookInfo_Changed(object sender, EventArgs e)
        {
            if (sender != creativeCanvas || activeCreative?.Kind != WorkspaceKind.Notebook) return;
            NotebookStats.Text = creativeCanvas.BookStats;
            NotebookZoom.Content = creativeCanvas.BookZoomPercent + "%";
        }

        private void NotebookZoom_Click(object sender, RoutedEventArgs e)
        {
            if (busy || settingsOpen || activeCreative?.Kind != WorkspaceKind.Notebook) return;
            creativeCanvas.SendBookCommand((string)((FrameworkElement)sender).Tag);
        }

        private void NotebookKey_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (busy || settingsOpen) return;
            if (sender.Key == VirtualKey.N)
            {
                e.Handled = true;
                BookCommand(this, "new");
                return;
            }
            string action = sender.Key == VirtualKey.P ? "quick" : sender.Key == VirtualKey.O ? "open" :
                sender.Key == VirtualKey.F && sender.Modifiers.HasFlag(VirtualKeyModifiers.Shift) ? "global" :
                sender.Key == VirtualKey.S ? "saveAs" : sender.Key == VirtualKey.H ? "replace" : "find";
            if (activeCreative?.Kind != WorkspaceKind.Notebook &&
                action != "quick" && action != "open" && action != "global") return;
            e.Handled = true;
            BookCommand(this, action);
        }

        private async void BookCommand(object sender, string action)
        {
            if (busy || settingsOpen || sender != this && sender != creativeCanvas) return;
            switch (action)
            {
                case "new": await CreateCreativeAsync(WorkspaceKind.Notebook, activeCreative?.ParentId ?? ""); break;
                case "open": await PickNotebookAsync(""); break;
                case "save": await SaveCommandAsync(); break;
                case "saveAs": await SaveNotebookAsAsync(); break;
                case "quick": case "global": FocusLibrary(action == "quick"); break;
                case "full": FullScreen_Click(this, null); break;
                case "find": case "replace": creativeCanvas?.SendBookCommand(action); break;
            }
        }

        private async void ImportNotebook_Click(object sender, RoutedEventArgs e) => await PickNotebookAsync("");
        private Task PickNotebookAsync(string parent) => RunActionAsync(async () =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            foreach (var extension in TextFormats) picker.FileTypeFilter.Add(extension);
            var file = await picker.PickSingleFileAsync();
            if (file != null) await ImportNotebookAsync(file, parent);
        }, "无法打开文本文件");

        private async Task ImportNotebookAsync(StorageFile file, string parent)
        {
            var extension = file.FileType.ToLowerInvariant();
            if (!TextFormats.Contains(extension)) throw new WorkspaceActionException("不支持此文件格式。");
            if ((await file.GetBasicPropertiesAsync()).Size > 32 * 1024 * 1024)
                throw new WorkspaceActionException("文件超过 32 MiB，未导入。请分段打开。");
            string source;
            using (var reader = new StreamReader(await file.OpenStreamForReadAsync(), new UTF8Encoding(false, true), true))
            {
                try { source = await reader.ReadToEndAsync(); }
                catch (DecoderFallbackException) { throw new WorkspaceActionException("请将文件另存为 UTF-8 或带 BOM 的 Unicode 后打开。"); }
            }
            if (!await PrepareToLeaveAsync()) return;
            string name = file.DisplayName.Trim();
            if (name.Length > 160) name = name.Substring(0, 160);
            var project = await creativeLibrary.CreateAsync(WorkspaceKind.Notebook, parent, name.Length > 0 ? name : null);
            RevealFolder(parent);
            try
            {
                await OpenCreativeAsync(project, prepared: true, imported: source, extension: extension);
                await creativeCanvas.SyncBookAsync();
            }
            catch
            {
                if (activeCreative?.Id == project.Id) ShowHome();
                await creativeLibrary.RemoveAsync(project);
                RefreshProjects();
                throw;
            }
            creativeRevision++;
            await FlushCreativeAsync();
            StatusText.Text = "已导入资料库。使用「另存为」写出文件。";
        }

        private Task SaveNotebookAsAsync(string only = null) => RunActionAsync(async () =>
        {
            if (activeCreative?.Kind != WorkspaceKind.Notebook) return;
            await creativeCanvas.SyncBookAsync();
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = string.Concat(activeCreative.Name.Select(c =>
                    Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)),
                CommitButtonText = "另存为"
            };
            if (only == null)
            {
                picker.FileTypeChoices.Add("Markdown 文档", new[] { ".md", ".markdown" });
                picker.FileTypeChoices.Add("纯文本", new[] { ".txt" });
                picker.FileTypeChoices.Add("HTML 网页", new[] { ".html", ".htm" });
            }
            if (only == null || only == ".pdf") picker.FileTypeChoices.Add("PDF 文档", new[] { ".pdf" });
            if (only == null || only == ".png") picker.FileTypeChoices.Add("PNG 图片", new[] { ".png" });
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            var ext = file.FileType.ToLowerInvariant();
            StatusText.Text = "正在导出笔记…";
            using (var transaction = await file.OpenTransactedWriteAsync())
            {
                transaction.Stream.Size = 0;
                using (var stream = transaction.Stream.AsStreamForWrite())
                {
                    if (ext == ".txt" || ext == ".md" || ext == ".markdown")
                    {
                        var bytes = new UTF8Encoding(false, true).GetBytes(creativeCanvas.ExportText(ext != ".txt"));
                        await stream.WriteAsync(bytes, 0, bytes.Length);
                    }
                    else await creativeCanvas.ExportBookAsync(stream, ext == ".htm" ? "html" : ext.TrimStart('.'));
                    await stream.FlushAsync();
                    await transaction.CommitAsync();
                }
            }
            StatusText.Text = "已另存为 " + file.Name;
        }, "无法导出笔记");
    }
}
