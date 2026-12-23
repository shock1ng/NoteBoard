using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Text;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private const string StartupModeSetting = "WorkspaceStartupMode";
        private const string LastWorkspaceSetting = "WorkspaceLastProject";
        private readonly WorkspaceProjectLibrary creativeLibrary = new WorkspaceProjectLibrary();
        private readonly SemaphoreSlim creativeSaveGate = new SemaphoreSlim(1);
        private readonly SemaphoreSlim notebookPreviewGate = new SemaphoreSlim(1);
        private readonly DispatcherTimer creativeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        private readonly DispatcherTimer resumeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        private WorkspaceProject activeCreative;
        private NotebookEditor notebookEditor;
        private CreativeCanvas creativeCanvas;
        private int creativeRevision;
        private int savedCreativeRevision;
        private int previewGeneration;
        private bool startupHandled;
        private bool showingPdf;
        private bool notebookDrawing;
        private bool creativePreviewDirty;
        private WorkspaceProject projectBeingRenamed;
        private TextBox activeProjectNameEditor;
        private FrameworkElement activeProjectNameLabel;
        private Task pendingProjectRename = Task.CompletedTask;

        private string CurrentProjectKey => showingPdf && activeProject != null ? "p:" + activeProject : activeCreative?.Key;

        private void InitializeWorkspace()
        {
            InitializeSaving();
            creativeSaveTimer.Tick += CreativeSaveTimer_Tick;
            resumeTimer.Tick += (sender, args) => RememberWorkspaceState();
        }

        internal async Task RestoreStartupAsync()
        {
            if (startupHandled)
                return;
            startupHandled = true;
            var preferences = ApplicationData.Current.LocalSettings.Values;
            if (preferences.TryGetValue(StartupModeSetting, out var mode) && (mode as string) == "resume" &&
                preferences.TryGetValue(LastWorkspaceSetting, out var value) && value is ApplicationDataCompositeValue last &&
                last.TryGetValue("key", out var key) && ProjectEntries().FirstOrDefault(item => item.Key == key as string) is WorkspaceProject entry)
            {
                await RunActionAsync(async () =>
                {
                    try
                    {
                        if (entry.Kind == WorkspaceKind.Pdf)
                        {
                            var file = await projects.OpenAsync(entry.Pdf);
                            await LoadDocumentAsync(file, entry.Id);
                            await RestorePdfPositionAsync(last);
                        }
                        else
                        {
                            bool drawing = last.TryGetValue("drawing", out var state) && state is bool valueDrawing && valueDrawing;
                            await OpenCreativeAsync(entry, drawing);
                        }
                    }
                    catch (Exception)
                    {
                        ShowHome();
                        StatusText.Text = "无法恢复上次的项目。";
                    }
                }, "无法恢复上次的项目");
                return;
            }
            ShowHome();
        }

        private async Task RestorePdfPositionAsync(ApplicationDataCompositeValue state)
        {
            if (state.TryGetValue("page", out var index) && index is uint savedPage && savedPage < session.PageCount &&
                savedPage != pageIndex)
                await ShowPageAsync(session, savedPage, true);
            if (state.TryGetValue("zoom", out var zoomValue) && zoomValue is double zoom && IsFinite(zoom) &&
                state.TryGetValue("x", out var xValue) && xValue is double x && IsFinite(x) &&
                state.TryGetValue("y", out var yValue) && yValue is double y && IsFinite(y))
            {
                fitting = state.TryGetValue("fit", out var fitValue) && fitValue is bool fit && fit;
                Viewer.ChangeView(Math.Max(0, x), Math.Max(0, y), ClampZoom(zoom), true);
            }
            RememberWorkspaceState();
        }

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private void QueueWorkspaceState()
        {
            if (!showingPdf || busy)
                return;
            resumeTimer.Stop();
            resumeTimer.Start();
        }

        private void RememberWorkspaceState()
        {
            resumeTimer.Stop();
            string key = CurrentProjectKey;
            if (key == null)
                return;
            var value = new ApplicationDataCompositeValue { ["key"] = key };
            if (showingPdf)
            {
                value["page"] = pageIndex;
                value["zoom"] = (double)Viewer.ZoomFactor;
                value["x"] = Viewer.HorizontalOffset;
                value["y"] = Viewer.VerticalOffset;
                value["fit"] = fitting;
            }
            else
            {
                value["drawing"] = notebookDrawing;
            }
            ApplicationData.Current.LocalSettings.Values[LastWorkspaceSetting] = value;
        }

        private WorkspaceProject[] ProjectEntries() => projects.GetEntries().Select(pdf => new WorkspaceProject(pdf))
            .Concat(creativeLibrary.GetEntries()).ToArray();

        private void RefreshProjects()
        {
            if (!layoutReady)
                return;
            string query = ProjectFilter.Text.Trim();
            var compare = CultureInfo.CurrentCulture.CompareInfo;
            var entries = ProjectEntries().Where(entry => query.Length == 0 ||
                compare.IndexOf(entry.Name, query, CompareOptions.IgnoreCase) >= 0 ||
                (entry.Pdf != null && compare.IndexOf(entry.Pdf.FileName, query, CompareOptions.IgnoreCase) >= 0) ||
                compare.IndexOf(entry.Subtitle, query, CompareOptions.IgnoreCase) >= 0)
                .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(entry => entry.Subtitle, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (ProjectList.ItemsSource is WorkspaceProject[] current && current.Length == entries.Length &&
                current.Zip(entries, (a, b) => a.Key == b.Key && a.Name == b.Name && a.Subtitle == b.Subtitle).All(equal => equal))
                entries = current;
            else
                ProjectList.ItemsSource = entries;
            ProjectList.SelectedItem = entries.FirstOrDefault(entry => entry.Key == CurrentProjectKey);
            ProjectEmpty.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ProjectEmpty.Text = query.Length == 0 ? "暂无项目" : "未找到匹配的项目";
        }

        private void ProjectFilter_TextChanged(object sender, TextChangedEventArgs e) => RefreshProjects();

        private async void ProjectList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (!(e.ClickedItem is WorkspaceProject entry) || busy)
                return;
            await RunActionAsync(async () =>
            {
                if (entry.Kind == WorkspaceKind.Pdf)
                    await LoadDocumentAsync(await projects.OpenAsync(entry.Pdf), entry.Id);
                else
                    await OpenCreativeAsync(entry);
            }, entry.Kind == WorkspaceKind.Pdf ? OpenPdfError : "无法打开项目");
            RefreshProjects();
        }

        private async void Home_Click(object sender, RoutedEventArgs e) =>
            await RunActionAsync(async () =>
            {
                RememberWorkspaceState();
                if (await PrepareToLeaveAsync())
                    ShowHome();
            }, "无法返回欢迎页");

        private void ShowHome()
        {
            if (editorFullScreen)
                ExitEditorFullScreen();
            ClearCreative();
            LeavePdfWorkspace();
            Viewer.Visibility = Visibility.Collapsed;
            HomePanel.Visibility = Visibility.Visible;
            SetDocumentTitle(string.Empty);
            StatusText.Text = "";
            RefreshProjects();
            UpdateControls();
            RefreshRecentProjects();
        }

        private void RefreshRecentProjects()
        {
            var recent = ProjectEntries().OrderByDescending(entry => entry.Opened).Take(12).ToArray();
            RecentProjects.ItemsSource = recent;
            RecentEmpty.Visibility = recent.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _ = LoadPreviewsAsync(recent, ++previewGeneration);
        }

        private void ShowPdfWorkspace()
        {
            ClearCreative();
            showingPdf = true;
            previewGeneration++;
            HomePanel.Visibility = Visibility.Collapsed;
            Viewer.Visibility = Visibility.Visible;
            SetDocumentTitle(projects.GetDisplayName(activeProject, session.File.Name), activeProject != null);
            StatusText.Text = SelectedPage?.NotesFailed == true ? "无法加载批注。" :
                currentInkKey == null ? LoadingNotes : HasUnsavedChanges ? UnsavedChanges : NotesSaved;
            RefreshProjects();
            RememberWorkspaceState();
        }

        private void ClearCreative()
        {
            CommitProjectNameEdit(true);
            creativeSaveTimer.Stop();
            if (notebookEditor != null)
                notebookEditor.Changed -= Creative_Changed;
            if (creativeCanvas != null)
            {
                creativeCanvas.Changed -= Creative_Changed;
                creativeCanvas.ToolStateChanged -= CreativeToolState_Changed;
                creativeCanvas.TitleCommitted -= Creative_TitleCommitted;
                SetCreativeQuickTools(false);
            }
            notebookEditor = null;
            creativeCanvas = null;
            activeCreative = null;
            pendingNotebookName = null;
            CreativePanel.Visibility = Visibility.Collapsed;
            NotebookHost.Content = null;
            CreativeHost.Content = null;
        }

        private async void NewNotebook_Click(object sender, RoutedEventArgs e) => await CreateCreativeAsync(WorkspaceKind.Notebook);
        private async void NewBoard_Click(object sender, RoutedEventArgs e) => await CreateCreativeAsync(WorkspaceKind.Board);

        private Task CreateCreativeAsync(WorkspaceKind kind) => RunActionAsync(async () =>
        {
            if (!await PrepareToLeaveAsync())
                return;
            var entry = await creativeLibrary.CreateAsync(kind);
            RefreshProjects();
            await OpenCreativeAsync(entry, prepared: true);
        }, "无法新建项目");

        private async Task OpenCreativeAsync(WorkspaceProject project, bool drawing = false, bool prepared = false)
        {
            if (project.Key == activeCreative?.Key)
                return;
            if (!prepared && !await PrepareToLeaveAsync())
                return;
            var content = await creativeLibrary.ReadAsync(project, forEditing: true);
            var canvas = new CreativeCanvas();
            if (project.Kind == WorkspaceKind.Notebook)
                canvas.ConfigureNotebook(content.Canvas, content.Markdown);
            else
                canvas.Configure(true, content.Canvas);
            NotebookEditor editor = null;

            RememberWorkspaceState();
            ClearCreative();
            previewGeneration++;
            LeavePdfWorkspace();
            Viewer.Visibility = HomePanel.Visibility = Visibility.Collapsed;
            activeCreative = creativeLibrary.Open(project);
            creativeCanvas = canvas;
            notebookEditor = editor;
            creativeRevision = savedCreativeRevision = 0;
            creativePreviewDirty = true;
            CreativeHost.Content = canvas;
            NotebookHost.Content = null;
            canvas.Changed += Creative_Changed;
            canvas.ToolStateChanged += CreativeToolState_Changed;
            canvas.TitleCommitted += Creative_TitleCommitted;
            canvas.SetNotebookTitleIfEmpty(project.Name);
            if (editor != null)
                editor.Changed += Creative_Changed;
            CreativeKindLabel.Text = project.Label;
            NotebookModes.Visibility = Visibility.Collapsed;
            CreativePanel.Visibility = Visibility.Visible;
            SetDocumentTitle(activeCreative.Name);
            StatusText.Text = "";
            SetNotebookMode(true);
            RefreshProjects();
        }

        private void NotebookWriting_Click(object sender, RoutedEventArgs e) => SetNotebookMode(false);
        private void NotebookDrawing_Click(object sender, RoutedEventArgs e) => SetNotebookMode(true);

        private void SetNotebookMode(bool drawing)
        {
            notebookDrawing = drawing;
            SetNotebookModeVisual(NotebookWritingSwitch, !drawing);
            SetNotebookModeVisual(NotebookDrawingSwitch, drawing);
            NotebookHost.Visibility = drawing ? Visibility.Collapsed : Visibility.Visible;
            CreativeHost.Visibility = drawing ? Visibility.Visible : Visibility.Collapsed;
            creativePreviewDirty = true;
            ScheduleCreativeSave();
            RememberWorkspaceState();
        }

        private void SetNotebookModeVisual(Button button, bool selected)
        {
            button.Background = selected ? (Brush)Resources["RuleBrush"] : new SolidColorBrush(Windows.UI.Colors.Transparent);
            button.Foreground = selected ? (Brush)Resources["OnAccentBrush"] : (Brush)Resources["MutedBrush"];
            button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }

        private void SetDocumentTitle(string title, bool canRename = true)
        {
            DocumentTitle.Text = title;
            DocumentTitleButton.Visibility = string.IsNullOrEmpty(title) ? Visibility.Collapsed : Visibility.Visible;
            DocumentTitleButton.IsEnabled = canRename;
            AutomationProperties.SetName(DocumentTitleButton, canRename ? "重命名项目：" + title : title);
        }

        private void DocumentTitle_Click(object sender, RoutedEventArgs e)
        {
            if (!busy && CurrentProjectKey is string key)
                BeginProjectNameEdit(DocumentTitleEditor, FindProject(key));
        }

        private WorkspaceProject FindProject(string key) =>
            ProjectEntries().FirstOrDefault(project => project.Key == key);

        private void BeginProjectNameEdit(TextBox editor, WorkspaceProject project)
        {
            if (busy || editor == null || project == null || editor == activeProjectNameEditor ||
                !(editor.Tag is FrameworkElement label))
                return;

            CommitProjectNameEdit(true);
            projectBeingRenamed = project;
            activeProjectNameEditor = editor;
            activeProjectNameLabel = label;
            editor.Text = project.Name;
            editor.Visibility = Visibility.Visible;
            label.Visibility = Visibility.Collapsed;
            if (editor.Focus(FocusState.Programmatic))
                editor.SelectAll();
            else
                CommitProjectNameEdit(false);
        }

        private void ProjectNameEditor_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (sender != activeProjectNameEditor ||
                (e.Key != Windows.System.VirtualKey.Enter && e.Key != Windows.System.VirtualKey.Escape))
                return;

            e.Handled = true;
            CommitProjectNameEdit(e.Key == Windows.System.VirtualKey.Enter);
        }

        private void ProjectNameEditor_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender == activeProjectNameEditor)
                CommitProjectNameEdit(true);
        }

        private void CommitProjectNameEdit(bool save)
        {
            var editor = activeProjectNameEditor;
            var entry = projectBeingRenamed;
            var label = activeProjectNameLabel;
            if (editor == null)
                return;

            activeProjectNameEditor = null;
            activeProjectNameLabel = null;
            projectBeingRenamed = null;
            string name = editor.Text.Trim();
            editor.Visibility = Visibility.Collapsed;
            label.Visibility = Visibility.Visible;
            if (!save || name.Length == 0 || string.Equals(name, entry.Name, StringComparison.Ordinal))
                return;

            pendingProjectRename = RenameProjectAsync(entry, name, pendingProjectRename);
        }

        private async Task RenameProjectAsync(WorkspaceProject entry, string name, Task previous)
        {
            try
            {
                await previous;
                var renamed = entry.Pdf == null ? await creativeLibrary.RenameAsync(entry, name)
                    : new WorkspaceProject(projects.Rename(entry.Pdf, name));
                if (renamed.Key == CurrentProjectKey)
                {
                    if (renamed.Pdf == null)
                        activeCreative = renamed;
                    SetDocumentTitle(renamed.Name);
                }
                // Update the label without moving list items during the click that ended editing.
                UpdateVisibleProjectName(ProjectList, renamed);
                UpdateVisibleProjectName(RecentProjects, renamed);
            }
            catch (Exception)
            {
                StatusText.Text = "无法重命名项目。";
            }
        }

        private static void UpdateVisibleProjectName(ItemsControl view, WorkspaceProject renamed)
        {
            if (view.ItemsSource is WorkspaceProject[] entries &&
                entries.FirstOrDefault(item => item.Key == renamed.Key) is WorkspaceProject displayed)
                displayed.Name = renamed.Name;
        }

        private string pendingNotebookName;

        private void Creative_TitleCommitted(object sender, string name)
        {
            if (sender != creativeCanvas || activeCreative == null)
                return;
            pendingNotebookName = name;
        }

        private async Task CommitNotebookNameAsync()
        {
            var name = pendingNotebookName;
            if (string.IsNullOrWhiteSpace(name) || activeCreative == null)
                return;
            var entry = FindProject(activeCreative.Key);
            if (entry != null && !string.Equals(entry.Name, name, StringComparison.Ordinal))
            {
                var renamed = await creativeLibrary.RenameAsync(entry, name);
                activeCreative = renamed;
                SetDocumentTitle(renamed.Name);
                UpdateVisibleProjectName(ProjectList, renamed);
                UpdateVisibleProjectName(RecentProjects, renamed);
            }
            if (pendingNotebookName == name)
                pendingNotebookName = null;
        }

        private void Creative_Changed(object sender, EventArgs e)
        {
            if (activeCreative == null)
                return;
            creativeRevision++;
            creativePreviewDirty = true;
            if (!autoSave)
                StatusText.Text = UnsavedChanges;
            ScheduleCreativeSave();
            RefreshCreativeToolActions();
        }

        private void ScheduleCreativeSave()
        {
            creativeSaveTimer.Stop();
            if (autoSave)
                creativeSaveTimer.Start();
        }

        private async void CreativeSaveTimer_Tick(object sender, object args)
        {
            creativeSaveTimer.Stop();
            if (!autoSave)
                return;
            try
            {
                await FlushCreativeAsync();
                await CaptureCreativePreviewAsync();
            }
            catch (Exception error)
            {
                StatusText.Text = error is WorkspaceConflictException || error is WorkspaceFileChangedException
                    ? error.Message : "无法保存项目，请检查保存位置。";
            }
        }

        internal async Task SaveWorkspaceAsync()
        {
            CommitProjectNameEdit(true);
            try
            {
                await pendingProjectRename;
                RememberWorkspaceState();
                if (!autoSave)
                    return;
                await SaveNotesAsync();
                creativeCanvas?.CommitPageTitle();
                await FlushCreativeAsync();
            }
            catch (Exception)
            {
                StatusText.Text = "无法保存项目。";
            }
        }

        private async Task FlushCreativeAsync()
        {
            creativeSaveTimer.Stop();
            await creativeSaveGate.WaitAsync();
            try
            {
                await pendingProjectRename;
                var entry = activeCreative;
                int revision = creativeRevision;
                if (entry == null || revision == savedCreativeRevision)
                    return;
                string markdown = entry.Kind == WorkspaceKind.Notebook
                    ? creativeCanvas?.ExtractMarkdown()
                    : notebookEditor?.Markdown;
                await creativeLibrary.WriteAsync(entry, markdown, creativeCanvas.Serialize());
                if (activeCreative?.Key == entry.Key)
                {
                    if (revision == creativeRevision)
                        await CommitNotebookNameAsync();
                    savedCreativeRevision = revision;
                    if (revision == creativeRevision)
                        StatusText.Text = ProjectSaved;
                }
            }
            finally
            {
                creativeSaveGate.Release();
            }
        }

        private async Task SaveAndPreviewCreativeAsync()
        {
            do
            {
                await FlushCreativeAsync();
                await CaptureCreativePreviewAsync();
            }
            while (activeCreative != null && creativeRevision != savedCreativeRevision);
        }

        private async Task CaptureCreativePreviewAsync()
        {
            var entry = activeCreative;
            if (entry == null || !creativePreviewDirty || CreativePanel.Visibility != Visibility.Visible)
                return;
            if (entry.Kind == WorkspaceKind.Notebook)
            {
                try
                {
                    var canvas = creativeCanvas;
                    await notebookPreviewGate.WaitAsync();
                    try
                    {
                        int revision = creativeRevision;
                        bool IsCurrent() => ReferenceEquals(canvas, creativeCanvas) && revision == creativeRevision;
                        if (IsCurrent() && creativePreviewDirty && canvas != null &&
                            await RenderNotebookThumbnailAsync(entry, canvas, IsCurrent) != null && IsCurrent())
                            creativePreviewDirty = false;
                    }
                    finally
                    {
                        notebookPreviewGate.Release();
                    }
                }
                catch (Exception)
                {
                    // Saving the project takes priority over a preview.
                }
                return;
            }

            var target = creativeCanvas.PreviewTarget;
            if (target.ActualWidth < 20 || target.ActualHeight < 20)
                return;

            creativePreviewDirty = false;
            try
            {
                int width = 320;
                int height = Math.Max(40, Math.Min(240, (int)(width * target.ActualHeight / target.ActualWidth)));
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(target, width, height);
                if (activeCreative?.Key != entry.Key || bitmap.PixelWidth == 0)
                    return;
                await WritePreviewAsync(entry, bitmap);
            }
            catch (Exception)
            {
                // A thumbnail is optional; it must not prevent saving or switching projects.
            }
        }

        private async Task<StorageFile> RenderNotebookThumbnailAsync(WorkspaceProject entry, CreativeCanvas canvas,
            Func<bool> isCurrent)
        {
            var bitmap = await canvas.RenderNotebookPreviewAsync(RenderStage);
            if (!isCurrent() || bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0)
                return null;
            return await WritePreviewAsync(entry, bitmap, isCurrent);
        }

        private async Task<StorageFile> WritePreviewAsync(WorkspaceProject entry, RenderTargetBitmap bitmap,
            Func<bool> isCurrent = null)
        {
            byte[] pixels = (await bitmap.GetPixelsAsync()).ToArray();
            if (isCurrent != null && !isCurrent())
                return null;
            var file = await creativeLibrary.CreatePreviewAsync(entry);
            using (var output = await file.OpenAsync(FileAccessMode.ReadWrite))
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth,
                    (uint)bitmap.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync();
            }
            if (isCurrent != null && !isCurrent())
            {
                await file.DeleteAsync();
                return null;
            }
            await creativeLibrary.CommitPreviewAsync(entry, file);
            return file;
        }

        private async Task LoadPreviewsAsync(WorkspaceProject[] entries, int generation)
        {
            foreach (var item in entries)
            {
                if (generation != previewGeneration)
                    return;
                try
                {
                    var file = await creativeLibrary.GetPreviewAsync(item);
                    if (file == null && item.Kind == WorkspaceKind.Notebook && generation == previewGeneration)
                    {
                        await notebookPreviewGate.WaitAsync();
                        try
                        {
                            if (generation != previewGeneration)
                                return;
                            var content = await creativeLibrary.ReadAsync(item);
                            if (generation != previewGeneration)
                                return;
                            var canvas = new CreativeCanvas();
                            canvas.ConfigureNotebook(content.Canvas, content.Markdown, previewOnly: true);
                            file = await RenderNotebookThumbnailAsync(item, canvas, () => generation == previewGeneration);
                        }
                        finally
                        {
                            notebookPreviewGate.Release();
                        }
                    }
                    if (file == null && item.Pdf != null && generation == previewGeneration)
                    {
                        var pdf = session != null && activeProject == item.Id
                            ? session.Document : await PdfDocument.LoadFromFileAsync(await projects.OpenAsync(item.Pdf));
                        if (generation != previewGeneration)
                            return;
                        if (pdf.PageCount == 0)
                            continue;
                        file = await creativeLibrary.CreatePreviewAsync(item);
                        using (var page = pdf.GetPage(0))
                        using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite))
                        {
                            await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
                            {
                                DestinationWidth = (uint)Math.Max(1, Math.Min(224, 320 * page.Size.Width / page.Size.Height)),
                                IsIgnoringHighContrast = true
                            });
                        }
                        await creativeLibrary.CommitPreviewAsync(item, file);
                    }
                    if (file != null && generation == previewGeneration)
                    {
                        var image = new BitmapImage();
                        using (var stream = await file.OpenReadAsync())
                            await image.SetSourceAsync(stream);
                        item.Thumbnail = image;
                    }
                }
                catch (Exception)
                {
                    // Unavailable previews retain a type icon.
                }
            }
        }

        private void ProjectMenu_Click(object sender, RoutedEventArgs e)
        {
            if (busy || !(sender is Button anchor) || !(anchor.Tag is string key) ||
                !(FindProject(key) is WorkspaceProject entry))
                return;
            var menu = new MenuFlyout { XamlRoot = XamlRoot };
            if (anchor.CommandParameter is TextBox editor)
            {
                bool renameSelected = false;
                var rename = new MenuFlyoutItem { Text = "重命名", Icon = new SymbolIcon(Symbol.Edit) };
                rename.Click += (button, args) => renameSelected = true;
                menu.Closed += async (flyout, args) =>
                {
                    if (renameSelected)
                        await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        {
                            if ((anchor.Tag as string) == key)
                                BeginProjectNameEdit(editor, FindProject(key));
                        });
                };
                menu.Items.Add(rename);
            }
            var remove = new MenuFlyoutItem { Text = entry.Pdf == null ? "删除项目" : "从项目中移除", Icon = new SymbolIcon(Symbol.Delete) };
            remove.Click += async (button, args) => await RemoveProjectAsync(entry);
            menu.Items.Add(remove);
            menu.ShowAt(anchor);
        }

        private async Task RemoveProjectAsync(WorkspaceProject entry)
        {
            if (entry.Pdf == null && await new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = RequestedTheme, Title = "删除项目",
                Content = WorkspaceStorage.Current == null ? $"删除「{entry.Name}」及其本地内容？" :
                    $"从当前资料库删除「{entry.Name}」？如果使用云盘，删除操作也会同步到其他设备。",
                PrimaryButtonText = "删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            }.ShowAsync() != ContentDialogResult.Primary)
                return;

            await RunActionAsync(async () =>
            {
                if (entry.Pdf != null)
                {
                    projects.Remove(entry.Pdf);
                    if (activeProject == entry.Id)
                    {
                        activeProject = null;
                        if (showingPdf)
                            SetDocumentTitle(session.File.Name, false);
                    }
                }
                else
                {
                    if (autoSave)
                        await FlushCreativeAsync();
                    await creativeLibrary.RemoveAsync(entry);
                    if (activeCreative?.Key == entry.Key)
                        ShowHome();
                }
                if (HomePanel.Visibility == Visibility.Visible)
                    ShowHome();
                else
                    RefreshProjects();
            }, "无法移除项目");
        }
    }
}
