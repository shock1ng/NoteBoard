using System;
using System.IO;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Provider;
using Windows.UI.Xaml;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private async void ExportInkBackup_Click(object sender, RoutedEventArgs e)
        {
            var document = session;
            if (showingPdf && document != null && currentInkKey != null)
            {
                await RunActionAsync(() => ExportInkBackupAsync(document), "无法导出批注备份");
            }
        }

        private async Task ExportInkBackupAsync(PdfDocumentSession document)
        {
            string inkKey = currentInkKey;
            if (session != document || inkKey == null)
                return;

            await SaveAllPageInkAsync();
            StatusText.Text = "正在生成批注备份…";
            var temporaryFile = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                "ink-backup.zip", CreationCollisionOption.GenerateUniqueName);
            try
            {
                int annotatedPages;
                using (var stream = await temporaryFile.OpenAsync(FileAccessMode.ReadWrite))
                using (var output = stream.AsStream())
                {
                    annotatedPages = await InkStore.WriteBackupAsync(output, inkKey, document.File.Name, document.PageCount);
                    await output.FlushAsync();
                }

                var picker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = document.File.DisplayName + " - 批注备份",
                    CommitButtonText = "导出"
                };
                picker.FileTypeChoices.Add("批注备份 (ZIP)", new[] { ".zip" });
                var destination = await picker.PickSaveFileAsync();
                if (destination == null)
                {
                    StatusText.Text = "已取消导出批注备份。";
                    return;
                }
                if (destination.IsEqual(document.File) ||
                    (!string.IsNullOrEmpty(destination.Path) &&
                     string.Equals(destination.Path, document.File.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new WorkspaceActionException("请使用其他文件名，以免覆盖原始 PDF。");
                }

                CachedFileManager.DeferUpdates(destination);
                FileUpdateStatus result;
                try
                {
                    await temporaryFile.CopyAndReplaceAsync(destination);
                }
                finally
                {
                    result = await CachedFileManager.CompleteUpdatesAsync(destination);
                }
                if (result != FileUpdateStatus.Complete && result != FileUpdateStatus.CompleteAndRenamed)
                {
                    throw new WorkspaceActionException("Windows 未能完成备份文件的写入。");
                }

                StatusText.Text = annotatedPages > 0
                    ? $"已导出批注备份（{annotatedPages} 页有批注）。"
                    : "已导出备份；当前文档没有批注。";
            }
            finally
            {
                try
                {
                    await temporaryFile.DeleteAsync(StorageDeleteOption.PermanentDelete);
                }
                catch (IOException)
                {
                    // Temporary files can also be cleaned up by Windows.
                }
                catch (UnauthorizedAccessException)
                {
                    // Keep the export outcome if temporary cleanup is denied.
                }
            }
        }
    }
}
