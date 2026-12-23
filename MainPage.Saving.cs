using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.UI.Core.Preview;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private const string AutoSaveSetting = "AutoSave";
        private const string UnsavedChanges = "有未保存的更改。";
        private static string ProjectSaved => WorkspaceStorage.Current == null ? "已保存到此设备。" : "已保存到自定义文件夹。";
        private bool autoSave = true;
        private bool closing;

        private bool HasUnsavedChanges => showingPdf
            ? AllInkPages.Any(page => page.Ink.IsDirty)
            : activeCreative != null && creativeRevision != savedCreativeRevision;

        private void InitializeSaving()
        {
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(AutoSaveSetting, out var setting)
                && setting is bool enabled)
                autoSave = enabled;
            UpdateAutoSaveBadge();
            AutoSaveBadge.Toggled += AutoSaveBadge_Toggled;
            SystemNavigationManagerPreview.GetForCurrentView().CloseRequested += Window_CloseRequested;
        }

        private void UpdateAutoSaveBadge()
        {
            AutoSaveBadge.IsOn = autoSave;
            ToolTipService.SetToolTip(AutoSaveBadge, autoSave ? "自动保存已开启，点击关闭" : "自动保存已关闭，点击开启");
        }

        private async void AutoSaveBadge_Toggled(object sender, RoutedEventArgs e)
        {
            bool enabled = AutoSaveBadge.IsOn;
            if (enabled == autoSave)
                return;

            await RunActionAsync(() => SetAutoSaveAsync(enabled), "无法更改自动保存设置");
            if (AutoSaveBadge.IsOn != autoSave)
                UpdateAutoSaveBadge();
        }

        private async Task SetAutoSaveAsync(bool enabled)
        {
            if (enabled == autoSave)
                return;

            ApplicationData.Current.LocalSettings.Values[AutoSaveSetting] = enabled;
            autoSave = enabled;
            UpdateAutoSaveBadge();
            creativeSaveTimer.Stop();
            saveTimer.Stop();
            if (autoSave)
                await SaveCurrentAsync();
            else if (HasUnsavedChanges)
                StatusText.Text = UnsavedChanges;
        }

        private async void Window_CloseRequested(object sender, SystemNavigationCloseRequestedPreviewEventArgs args)
        {
            if (busy || closing || settingsOpen)
            {
                args.Handled = true;
                return;
            }
            if (!HasUnsavedChanges && pendingProjectRename.IsCompleted)
                return;

            var deferral = args.GetDeferral();
            closing = true;
            try
            {
                bool leave = false;
                await RunActionAsync(async () => { leave = await PrepareToLeaveAsync(); }, "无法保存项目");
                args.Handled = !leave;
            }
            finally
            {
                closing = false;
                deferral.Complete();
            }
        }

        private async void Save_Click(object sender, RoutedEventArgs e) => await SaveCommandAsync();

        private async void Save_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (HasEditingWorkspace && !busy && !settingsOpen)
            {
                e.Handled = true;
                await SaveCommandAsync();
            }
        }

        private Task SaveCommandAsync() => RunActionAsync(async () =>
        {
            while (true)
            {
                try
                {
                    await SaveCurrentAsync();
                    return;
                }
                catch (WorkspaceFileChangedException conflict)
                {
                    if (await new ContentDialog
                    {
                        XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "文件已在其他位置更改",
                        Content = "继续将把文件夹中的现有版本另存到 Conflicts 子目录，再写入本次编辑。如果文件已被删除，将重新创建。取消会保留当前编辑。",
                        PrimaryButtonText = "继续保存", CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Close
                    }.ShowAsync() != ContentDialogResult.Primary)
                        return;
                    await conflict.PreserveAsync();
                }
            }
        }, "无法保存项目");

        private async Task SaveCurrentAsync()
        {
            CommitProjectNameEdit(true);
            await pendingProjectRename;
            if (showingPdf)
            {
                saveTimer.Stop();
                await SaveAllPageInkAsync();
                if (currentInkKey != null)
                    StatusText.Text = HasUnsavedChanges ? UnsavedChanges : NotesSaved;
            }
            else if (activeCreative != null)
            {
                creativeCanvas.CommitPageTitle();
                await SaveAndPreviewCreativeAsync();
                StatusText.Text = ProjectSaved;
            }
        }

        private async Task<bool> PrepareToLeaveAsync()
        {
            if (!autoSave && HasUnsavedChanges)
            {
                var result = await new ContentDialog
                {
                    XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "保存更改？",
                    Content = $"「{DocumentTitle.Text}」有未保存的更改。",
                    PrimaryButtonText = "保存", SecondaryButtonText = "不保存", CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary
                }.ShowAsync();
                if (result == ContentDialogResult.None)
                    return false;
                if (result == ContentDialogResult.Secondary)
                    return true;
            }
            if (autoSave || HasUnsavedChanges)
                await SaveCurrentAsync();
            return true;
        }

        // A discarded page must never be reused from the hidden PDF viewer.
        private void LeavePdfWorkspace()
        {
            if (showingPdf && HasUnsavedChanges)
            {
                saveTimer.Stop();
                renderRevision++;
                pageViews.Clear();
                detachedPages.Clear();
                ContinuousLayout.Configure(1, ReferenceWidth, ReferenceWidth);
                session = null;
                activeProject = null;
            }
            showingPdf = false;
        }
    }
}
