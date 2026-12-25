using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.UI.Core.Preview;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private const string AutoSaveSetting = "AutoSave";
        private const string UnsavedChanges = "有未保存的更改。";
        private static string ProjectSaved => WorkspaceStorage.IsCustom ? "已保存到自定义文件夹。" : "已保存到此设备。";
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
            SystemNavigationManagerPreview.GetForCurrentView().CloseRequested += Window_CloseRequested;
        }

        private void UpdateAutoSaveBadge()
        {
            AutoSaveBadge.IsChecked = autoSave;
            string state = autoSave ? "已开启，点击关闭" : "已关闭，点击开启";
            ToolTipService.SetToolTip(AutoSaveBadge, "自动保存" + state);
            AutomationProperties.SetName(AutoSaveBadge, "自动保存" + state);
            AutoSaveTrack.Background = (Brush)Resources[autoSave ? "AccentBrush" : "RuleBrush"];
            AutoSaveKnob.Fill = (Brush)Resources[autoSave ? "OnAccentBrush" : "MutedBrush"];
            // Track 18 wide less two 1px borders leaves 16; the 6px knob sits 2px in from
            // each edge, so the on position is 16 - 2 - 6 - 2 = 6.
            AutoSaveKnobShift.X = autoSave ? 6 : 0;
        }

        // ToggleButton flips IsChecked itself, so only the persistence has to run here.
        private async void AutoSaveBadge_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = AutoSaveBadge.IsChecked == true;
            if (enabled == autoSave)
                return;

            await RunActionAsync(() => SetAutoSaveAsync(enabled), "无法更改自动保存设置");
            if (AutoSaveBadge.IsChecked != autoSave)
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
            if (activeCreative?.Kind != WorkspaceKind.Notebook && !HasUnsavedChanges && pendingProjectRename.IsCompleted)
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
                await creativeCanvas.SyncBookAsync();
                creativeCanvas.CommitPageTitle();
                await SaveAndPreviewCreativeAsync();
                StatusText.Text = ProjectSaved;
            }
        }

        private async Task<bool> PrepareToLeaveAsync()
        {
            if (!autoSave && activeCreative != null)
                await creativeCanvas.SyncBookAsync();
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
