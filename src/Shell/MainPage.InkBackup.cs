using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Provider;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private void BackupMenu_Click(object sender, RoutedEventArgs e)
        {
            var menu = new MenuFlyout { XamlRoot = XamlRoot };
            AddBackupCommands(menu);
            menu.ShowAt(InkBackupButton);
        }

        private void AddBackupCommands(MenuFlyout menu)
        {
            var current = new MenuFlyoutItem
            {
                Text = showingPdf ? "备份当前 PDF 批注" : "备份当前项目", Icon = new SymbolIcon(Symbol.Save),
                IsEnabled = activeCreative != null || (showingPdf && currentInkKey != null)
            };
            var all = new MenuFlyoutItem { Text = "备份全部项目", Icon = new SymbolIcon(Symbol.SaveLocal) };
            var restore = new MenuFlyoutItem { Text = "从备份恢复", Icon = new SymbolIcon(Symbol.OpenFile) };
            current.Click += async (s, e) => await RunActionAsync(() => ExportBackupAsync(false), "无法备份当前项目");
            all.Click += async (s, e) => await RunActionAsync(() => ExportBackupAsync(true), "无法备份全部项目");
            restore.Click += async (s, e) => await RunActionAsync(ImportBackupAsync, "无法恢复备份");
            menu.Items.Add(current);
            menu.Items.Add(all);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(restore);
        }

        private async Task<bool> SaveBeforeBackupAsync()
        {
            if (!HasUnsavedChanges)
                return true;
            if (!autoSave && await new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "保存当前更改？",
                Content = "当前项目有未保存的更改，继续前需要先保存到当前资料库。",
                PrimaryButtonText = "保存并继续", CloseButtonText = "取消"
            }.ShowAsync() != ContentDialogResult.Primary)
                return false;
            await SaveCurrentAsync();
            return true;
        }

        private async Task ExportBackupAsync(bool all)
        {
            if (!await SaveBeforeBackupAsync())
                return;
            bool pdfOnly = !all && showingPdf;
            if (!all && (pdfOnly ? currentInkKey == null : activeCreative == null))
                return;
            string title = all ? "NoteBoard" : pdfOnly ? session.File.DisplayName : activeCreative.Name;
            foreach (char invalid in Path.GetInvalidFileNameChars())
                title = title.Replace(invalid, '_');
            StatusText.Text = "正在生成备份…";
            var temporary = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                "NoteBoard.zip", CreationCollisionOption.GenerateUniqueName);
            try
            {
                using (var stream = await temporary.OpenAsync(FileAccessMode.ReadWrite))
                using (var output = stream.AsStream())
                {
                    if (pdfOnly)
                        await InkStore.WriteBackupAsync(output, currentInkKey, session.File.Name, session.PageCount);
                    else
                        await WorkspaceBackup.WriteAsync(output, creativeLibrary, projects, all ? null : activeCreative);
                    await output.FlushAsync();
                    output.Position = 0;
                    using (var zip = new ZipArchive(output, ZipArchiveMode.Read, true))
                    {
                        if (zip.Entries.Count == 1)
                            throw new WorkspaceActionException(pdfOnly ? "此 PDF 还没有批注。" : "当前没有可备份的内容。");
                        WorkspaceBackup.ValidateSize(zip);
                    }
                }
                var picker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = title + (pdfOnly ? " - 批注备份 " : " - 备份 ") + DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                    CommitButtonText = "保存备份"
                };
                picker.FileTypeChoices.Add("NoteBoard 备份", new[] { ".zip" });
                var destination = await picker.PickSaveFileAsync();
                if (destination == null)
                {
                    StatusText.Text = "已取消备份。";
                    return;
                }
                if (session != null && (destination.IsEqual(session.File) ||
                    (!string.IsNullOrEmpty(destination.Path) && string.Equals(destination.Path, session.File.Path,
                        StringComparison.OrdinalIgnoreCase))))
                    throw new WorkspaceActionException("请使用其他文件名，以免覆盖原始 PDF。");
                CachedFileManager.DeferUpdates(destination);
                FileUpdateStatus result;
                try
                {
                    await temporary.CopyAndReplaceAsync(destination);
                }
                finally
                {
                    result = await CachedFileManager.CompleteUpdatesAsync(destination);
                }
                if (result != FileUpdateStatus.Complete && result != FileUpdateStatus.CompleteAndRenamed)
                    throw new WorkspaceActionException("Windows 未能完成备份文件的写入。");
                StatusText.Text = "已保存备份：" + destination.Name + (pdfOnly || all ? "（不含 PDF 原文件）" : "");
            }
            finally
            {
                await CleanTemporaryAsync(temporary);
            }
        }

        private async Task ImportBackupAsync()
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary, ViewMode = PickerViewMode.List,
                CommitButtonText = "选择备份"
            };
            picker.FileTypeFilter.Add(".zip");
            var source = await picker.PickSingleFileAsync();
            if (source == null)
                return;

            var staging = await ApplicationData.Current.TemporaryFolder.CreateFolderAsync(
                "Restore-" + Guid.NewGuid().ToString("N"), CreationCollisionOption.FailIfExists);
            try
            {
                StatusText.Text = "正在检查备份…";
                var backup = new WorkspaceBackup(staging, creativeLibrary);
                try
                {
                    using (var stream = (await source.OpenReadAsync()).AsStreamForRead())
                        await backup.StageAsync(stream);
                }
                catch (Exception error) when (!(error is UnauthorizedAccessException))
                {
                    throw new WorkspaceActionException("无法读取备份。请检查文件是否完整、版本是否兼容以及磁盘空间是否足够。");
                }
                if (backup.ProjectCount == 0 && backup.PdfCount == 0)
                    throw new WorkspaceActionException("此备份中没有可恢复的项目或批注。");

                string summary = $"包含 {backup.ProjectCount} 个笔记本或画板、{backup.PdfCount} 份 PDF 批注。";
                if (await new ContentDialog
                {
                    XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "恢复备份？",
                    Content = summary + "\n\n笔记本和画板将作为独立项目添加。已存在的 PDF 批注将保留，不会覆盖。",
                    PrimaryButtonText = "恢复", CloseButtonText = "取消"
                }.ShowAsync() != ContentDialogResult.Primary || !await SaveBeforeBackupAsync())
                {
                    StatusText.Text = HasUnsavedChanges ? UnsavedChanges : "已取消恢复。";
                    return;
                }

                await backup.CommitAsync();
                ProjectFilter.Text = "";
                RefreshProjects();
                if (HomePanel.Visibility == Visibility.Visible)
                    RefreshRecentProjects();
                int added = backup.PdfCount - backup.Skipped;
                string message = $"已恢复 {backup.ProjectCount} 个项目、{added} 份 PDF 批注。";
                if (backup.Skipped != 0)
                    message += $"\n已保留现有批注，跳过 {backup.Skipped} 份重复的 PDF。";
                if (added > 0)
                {
                    message += "\n备份不含 PDF 原文件。打开原文件即可查看批注；仅文件名相同时会先询问。";
                    if (showingPdf && session != null)
                    {
                        if (backup.Restored(await session.GetInkKeyAsync()) || await MatchImportedPdfAsync(session))
                        {
                            foreach (var view in pageViews.Values.ToArray())
                                await RestorePageInkAsync(session, view);
                        }
                    }
                    else
                        session = null;
                }
                StatusText.Text = message.Split('\n')[0];
                await new ContentDialog
                {
                    XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "恢复完成",
                    Content = message, CloseButtonText = "确定"
                }.ShowAsync();
            }
            finally
            {
                await CleanTemporaryAsync(staging);
            }
        }

        private async Task<bool> MatchImportedPdfAsync(PdfDocumentSession document)
        {
            var matches = PdfNoteSource.Sources().Where(s => s.MatchesName(document.File.Name, document.PageCount)).ToArray();
            if (matches.Length == 0)
                return false;
            string key = (await document.GetInkKeyAsync()).ToLowerInvariant();
            if (PdfNoteSource.Known(key))
                return false;
            foreach (var source in matches)
            {
                string fingerprint = source.Key.Substring(0, 12);
                var result = await new ContentDialog
                {
                    XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "发现同名 PDF 的批注",
                    Content = $"「{document.File.Name}」与备份页数相同，但文件校验码不同。请确认内容和页序一致后再套用批注。\n\n备份 SHA-256 前缀：{fingerprint}",
                    PrimaryButtonText = "套用批注", CloseButtonText = "跳过", DefaultButton = ContentDialogButton.Close
                }.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    return await WorkspaceBackup.AttachByNameAsync(source, key, document.File.Name, document.PageCount);
                }
            }
            return false;
        }

        private static async Task CleanTemporaryAsync(IStorageItem item)
        {
            try { await item.DeleteAsync(StorageDeleteOption.PermanentDelete); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
