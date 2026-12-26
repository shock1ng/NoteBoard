using System;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private Task storageStartup;

        internal Task PrepareStorageAsync() => storageStartup ?? (storageStartup =
            RunActionAsync(PrepareLibraryAsync, "无法打开数据文件夹"));

        private async Task PrepareLibraryAsync()
        {
            if (WorkspaceStorage.HasSelection)
            {
                await RestoreStorageAsync();
                if (WorkspaceStorage.IsCustom)
                    await EnsurePoetrySamplesAsync();
                RefreshProjects();
                return;
            }
            var notice = await WorkspaceStorage.EnsureDefaultAsync(creativeLibrary, projects);
            // Do not mark the samples as installed in a temporary fallback library.
            if (notice?.Alert != true)
                await EnsurePoetrySamplesAsync();
            RefreshProjects();
            if (notice == null)
                return;
            StatusText.Text = notice.Message;
            if (notice.Alert)
                await new ContentDialog
                {
                    XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "数据仍在本机应用数据中",
                    Content = new TextBlock { Text = notice.Message, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "知道了"
                }.ShowAsync();
        }

        private async Task RestoreStorageAsync()
        {
            while (true)
            {
                try
                {
                    await WorkspaceStorage.RestoreAsync();
                    break;
                }
                catch (Exception)
                {
                    var result = await new ContentDialog
                    {
                        XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "暂时无法打开数据文件夹",
                        Content = "请检查磁盘连接、云盘同步和文件夹权限。也可以本次使用默认资料库，在设置中重新选择文件夹。原目录不会被覆盖。",
                        PrimaryButtonText = "重试", CloseButtonText = "本次使用本机"
                    }.ShowAsync();
                    if (result != ContentDialogResult.Primary)
                        break;
                }
            }
        }

        private async void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (settingsOpen)
                return;
            settingsOpen = true;
            try
            {
                var preferences = ApplicationData.Current.LocalSettings.Values;
                preferences.TryGetValue(StartupModeSetting, out object startupMode);
                var rule = (SolidColorBrush)Resources["RuleBrush"];
                var accent = (SolidColorBrush)Resources["AccentBrush"];
                var panel = new WorkspaceSettingsPanel();
                panel.Configure(continuousMode, preloadPages, WorkspaceTheme.CurrentId, InkDock.Edge,
                    startupMode as string, rule.Color, accent.Color, autoSave);
                var dialog = new ContentDialog
                {
                    Title = "设置",
                    Content = panel,
                    Width = Math.Min(420, Math.Max(280, ActualWidth - 32)),
                    MaxHeight = Math.Min(710, Math.Max(280, ActualHeight - 64)),
                    // The popup host pins the dialog control to the top edge;
                    // CenterSettingsDialog adds a top margin to center it.
                    VerticalAlignment = VerticalAlignment.Top,
                    PrimaryButtonText = "应用",
                    CloseButtonText = "取消",
                    PrimaryButtonStyle = (Style)Resources["DialogPrimaryButton"],
                    CloseButtonStyle = (Style)Resources["DialogCloseButton"],
                    DefaultButton = ContentDialogButton.Primary,
                    RequestedTheme = RequestedTheme,
                    Background = (Brush)Resources["FrameBrush"],
                    BorderBrush = rule,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    XamlRoot = XamlRoot
                };
                dialog.Opened += (s, args) =>
                {
                    CenterSettingsDialog(dialog);
                    ApplyDialogButtonStyles(dialog);
                };
                dialog.SizeChanged += (s, args) => CenterSettingsDialog(dialog);
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                    return;

                await RunActionAsync(async () =>
                {
                    if (panel.LocationChanged && !await ChangeLocationAsync(panel.SelectedFolder))
                        return;
                    bool modeChanged = continuousMode != panel.Continuous;
                    bool preloadChanged = preloadPages != panel.PreloadPages;
                    await SetAutoSaveAsync(panel.AutoSave);

                    continuousMode = panel.Continuous;
                    preloadPages = panel.PreloadPages;
                    preferences[ContinuousModeSetting] = continuousMode;
                    preferences[PreloadPagesSetting] = preloadPages;
                    preferences[StartupModeSetting] = panel.StartupMode;
                    SaveTheme(panel.ThemeId);

                    if (panel.DockEdge != InkDock.Edge)
                    {
                        InkDock.Edge = panel.DockEdge;
                        InkDock_DockChanged(InkDock, new InkDockChangedEventArgs(panel.DockEdge));
                    }

                    if (showingPdf && session != null && modeChanged)
                    {
                        await ShowPageAsync(session, pageIndex, true);
                    }
                    else if (showingPdf && session != null && continuousMode && preloadChanged)
                    {
                        QueueRender();
                    }
                }, "无法应用设置");
            }
            finally
            {
                settingsOpen = false;
            }
        }

        private async Task<bool> ChangeLocationAsync(StorageFolder selected)
        {
            StorageFolder existing = null;
            string title, description, command;
            if (selected == null)
            {
                title = "恢复默认保存位置？";
                description = "将打开「文档」中的 NoteBoardData 资料库。自定义文件夹中的项目和批注会保留，不会合并。";
                command = "恢复默认";
            }
            else
            {
                existing = await WorkspaceStorage.FindLibraryAsync(selected);
                if (existing != null && WorkspaceStorage.Current != null && existing.IsEqual(WorkspaceStorage.Root))
                    return true;
                if (existing == null)
                {
                    title = "复制到新的保存位置？";
                    description = "将在下方目录新建 NoteBoardData 文件夹，复制笔记本、画板和 PDF 批注，之后在新目录中保存。原资料库会保留，PDF 原文件不会复制。\n\n" +
                        WorkspaceStorage.DisplayPath(selected);
                    command = "复制并切换";
                }
                else
                {
                    title = "打开已有资料库？";
                    description = "将从以下文件夹读取和保存项目。当前资料库会保留，两边的数据不会自动合并。\n\n" +
                        WorkspaceStorage.DisplayPath(existing);
                    command = "打开资料库";
                }
            }

            if (await new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = title,
                Content = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = command, CloseButtonText = "取消"
            }.ShowAsync() != ContentDialogResult.Primary || !await SaveBeforeBackupAsync())
                return false;

            StatusText.Text = "正在切换数据保存位置…";
            await SwitchStorageAsync(selected, existing);
            return true;
        }

        private async Task SwitchStorageAsync(StorageFolder selected, StorageFolder existing)
        {
            string defaultNotice = null;
            await creativeSaveGate.WaitAsync();
            try
            {
                await InkStore.StorageGate.WaitAsync();
                try
                {
                    if (HasUnsavedChanges)
                        throw new WorkspaceActionException("当前仍有未保存的更改，请先保存再切换。");
                    WorkspaceStorage next = null;
                    if (selected != null)
                    {
                        if (existing == null)
                            next = await WorkspaceStorage.CopyToAsync(selected, creativeLibrary, projects);
                        else
                        {
                            try { next = await WorkspaceStorage.OpenAsync(existing); }
                            catch (Exception)
                            {
                                throw new WorkspaceActionException("无法读取已有资料库。请确认文件完整、云盘已同步，并选择包含 NoteBoard.json 的文件夹。");
                            }
                            await next.CheckWritableAsync();
                        }
                    }
                    WorkspaceStorage.Select(next);
                }
                finally
                {
                    InkStore.StorageGate.Release();
                }
            }
            finally
            {
                creativeSaveGate.Release();
            }

            // Select(null) clears the token, so the managed default library has to be
            // resolved again. Without this the app would fall back to package storage and
            // appear to lose everything the user just had open.
            if (selected == null)
            {
                var notice = await WorkspaceStorage.EnsureDefaultAsync(creativeLibrary, projects, adoptOnly: true);
                if (notice != null)
                    defaultNotice = notice.Message;
            }

            // Drop all page and preview caches before opening the new library.
            previewGeneration++;
            renderRevision++;
            renderTimer.Stop();
            saveTimer.Stop();
            resumeTimer.Stop();
            pageViews.Clear();
            detachedPages.Clear();
            ContinuousLayout.Configure(1, ReferenceWidth, ReferenceWidth);
            foreach (var document in recentSessions)
                document.ReleasePreview();
            recentSessions.Clear();
            session = null;
            activeProject = null;
            showingPdf = false;
            ProjectFilter.Text = "";
            ProjectList.ItemsSource = null;
            ApplicationData.Current.LocalSettings.Values.Remove(LastWorkspaceSetting);
            ShowHome();
            StatusText.Text = defaultNotice ?? (selected == null
                ? "已恢复默认保存位置：" + WorkspaceStorage.DisplayPath(WorkspaceStorage.Root)
                : "保存位置：" + WorkspaceStorage.DisplayPath(WorkspaceStorage.Root));
        }

        private void Theme_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleMenuFlyoutItem item && item.Tag is string id)
            {
                SaveTheme(id);
            }
        }

        private void SaveTheme(string id)
        {
            WorkspaceTheme.Apply(this, id);
            ApplicationData.Current.LocalSettings.Values[ThemeSetting] = WorkspaceTheme.CurrentId;
            RefreshThemeSelection(WorkspaceTheme.CurrentId);
        }

        private void RefreshThemeSelection(string id)
        {
            NavyTheme.IsChecked = id == "navy";
            GraphiteTheme.IsChecked = id == "graphite";
            LightTheme.IsChecked = id == "light";
        }

        private void CenterSettingsDialog(ContentDialog dialog)
        {
            double rootHeight = XamlRoot != null ? XamlRoot.Size.Height : ActualHeight;
            double offset = Math.Max(0, (rootHeight - dialog.ActualHeight) / 2);
            dialog.Margin = new Thickness(0, offset, 0, 0);
        }

        // Some OS ContentDialog templates ignore PrimaryButtonStyle, so assign
        // the styles directly once the dialog's visual tree exists.
        private void ApplyDialogButtonStyles(ContentDialog dialog)
        {
            Button primary = null, close = null;
            var space = FindNamedElement<Grid>(dialog, "CommandSpace");
            if (space != null)
            {
                Button first = null, last = null;
                int count = VisualTreeHelper.GetChildrenCount(space);
                for (int i = 0; i < count; i++)
                {
                    if (!(VisualTreeHelper.GetChild(space, i) is Button button))
                        continue;
                    if (first == null)
                        first = button;
                    last = button;
                    if (button.Name == "PrimaryButton")
                        primary = button;
                    else if (button.Name == "CloseButton")
                        close = button;
                }
                if (primary == null)
                    primary = first;
                if (close == null)
                    close = last;
            }
            else
            {
                primary = FindNamedElement<Button>(dialog, "PrimaryButton");
                close = FindNamedElement<Button>(dialog, "CloseButton");
            }

            var template = (ControlTemplate)Resources["DialogButtonTemplate"];
            var corner = new CornerRadius(8);
            var primaryForeground = WorkspaceTheme.CurrentId == "light"
                ? (Brush)Resources["OnAccentBrush"]
                : new SolidColorBrush(Color.FromArgb(255, 11, 18, 32));
            if (primary != null)
            {
                primary.Style = (Style)Resources["DialogPrimaryButton"];
                primary.Template = template;
                primary.CornerRadius = corner;
                primary.Height = 40;
                primary.Background = (Brush)Resources["AccentBrush"];
                primary.Foreground = primaryForeground;
                primary.BorderThickness = new Thickness(0);
            }
            if (close != null && close != primary)
            {
                close.Style = (Style)Resources["DialogCloseButton"];
                close.Template = template;
                close.CornerRadius = corner;
                close.Height = 40;
                close.Background = (Brush)Resources["DialogCloseBrush"];
                close.Foreground = (Brush)Resources["MutedBrush"];
                close.BorderBrush = (Brush)Resources["RuleBrush"];
                close.BorderThickness = new Thickness(1);
            }
        }

        private static T FindNamedElement<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T element && element.Name == name)
                    return element;
                var found = FindNamedElement<T>(child, name);
                if (found != null)
                    return found;
            }
            return null;
        }
    }
}
