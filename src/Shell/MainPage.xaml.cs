using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Provider;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage : Page
    {
        private const double ReferenceWidth = AnnotatedPdfExporter.ReferenceWidth;
        private const float MinimumZoom = 0.1f;
        private const float MaximumZoom = 5f;
        private const double FirstPreviewWidth = 400;
        private const int SessionLimit = 4;
        private const string ProjectsWidthSetting = "ProjectsWidth";
        private const string ProjectsVisibleSetting = "ProjectsVisible";

        private const string InkDockSetting = "InkDockEdge";
        private const string ContinuousModeSetting = "ContinuousMode";
        private const string PreloadPagesSetting = "PreloadPages";
        private const string ThemeSetting = "WorkspaceTheme";
        private const string OpenPdfError = "无法打开 PDF";
        private const string ChangePageError = "无法切换页面";
        private const string LoadingNotes = "正在加载批注…";
        private static string NotesSaved => WorkspaceStorage.IsCustom ? "批注已保存到自定义文件夹。" : "批注已保存到此设备。";
        private const string SaveNotesError = "无法保存批注。";
        private const double DockMargin = 10;
        // The floating dock is wider/taller than its compact button rail.
        // Reserve enough room in the PDF viewport so a fitted page never sits
        // underneath the dock on first open.
        private const double DockReservation = 64;

        private readonly SemaphoreSlim actions = new SemaphoreSlim(1);
        private readonly DispatcherTimer saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        private readonly DispatcherTimer renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        private readonly DispatcherTimer noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        private readonly RecentPdfLibrary projects = new RecentPdfLibrary();
        private readonly List<PdfDocumentSession> recentSessions = new List<PdfDocumentSession>();
        private PdfDocumentSession session;
        private string activeProject;
        private bool projectsVisible = true;
        private bool layoutReady;
        private double projectsWidth = 248;
        private uint pageIndex;
        private bool busy;
        private bool fitting = true;
        private bool syncingTools = true;
        private bool settingsOpen;
        private bool continuousMode = true;
        private int preloadPages = 3;
        private CancellationTokenSource exportCancellation;
        private RadialInkCommand tool = RadialInkCommand.Pen;
        private readonly List<InkToolPreset> toolPresets;
        private InkToolPreset activePreset;
        private InkToolPreset settingsPreset;
        private readonly SolidColorBrush sampleBrush = new SolidColorBrush();
        private uint? panPointer;
        private Point panPosition;
        private double panHorizontal;
        private double panVertical;
        private double RasterizationScale => XamlRoot?.RasterizationScale ?? 1.0;

        public MainPage()
        {
            toolPresets = InkToolPreset.Load();
            activePreset = toolPresets[0];
            tool = activePreset.Command;
            InitializeComponent();
            CornerTools.SizeChanged += (sender, args) => UpdateCornerClearance();
            StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, StatusText_Changed);
            noticeTimer.Tick += (sender, args) =>
            {
                noticeTimer.Stop();
                StatusNotice.Visibility = Visibility.Collapsed;
            };
            InkDock.SizeChanged += (sender, args) =>
            {
                if (layoutReady)
                    SetDockLayout();
            };
            InitializeInkPresetTypes();
            InitializeWorkspace();
            ChromeLeft.SizeChanged += (s, e) => LayoutCreativeTools();
            ChromeRight.SizeChanged += (s, e) => LayoutCreativeTools();
            saveTimer.Tick += SaveTimer_Tick;
            renderTimer.Tick += RenderTimer_Tick;
            var settings = ApplicationData.Current.LocalSettings.Values;
            WorkspaceTheme.Apply(this,
                settings.TryGetValue(ThemeSetting, out object themeSetting) ? themeSetting as string : null);
            RefreshThemeSelection(WorkspaceTheme.CurrentId);
            if (settings.TryGetValue(ProjectsVisibleSetting, out object visible) && visible is bool show)
            {
                projectsVisible = show;
            }
            if (settings.TryGetValue(ProjectsWidthSetting, out object width) && width is double savedWidth &&
                savedWidth >= 154 && savedWidth <= 460)
            {
                projectsWidth = savedWidth;
            }
            if (settings.TryGetValue(InkDockSetting, out object edgeSetting) && edgeSetting is string edgeName &&
                Enum.TryParse(edgeName, out InkDockEdge edge) && Enum.IsDefined(typeof(InkDockEdge), edge))
            {
                InkDock.Edge = edge;
            }
            if (settings.TryGetValue(ContinuousModeSetting, out object scrollSetting) && scrollSetting is bool continuous)
            {
                continuousMode = continuous;
            }
            if (settings.TryGetValue(PreloadPagesSetting, out object preloadSetting) && preloadSetting is int preload)
            {
                preloadPages = Math.Max(1, Math.Min(5, preload));
            }
            layoutReady = true;
            SetProjectsLayout();
            SetDockLayout();
            // PrepareStorageAsync refreshes again once the library is known; this first pass
            // only fills the list while startup is still resolving the default location.
            if (WorkspaceStorage.Current == null)
                RefreshProjects();
            InkSample.Fill = sampleBrush;
            syncingTools = false;
            ApplyInkSettings();
            SyncToolPresets();
            UpdateControls();
        }

        internal Task OpenFilesAsync(IReadOnlyList<StorageFile> files)
        {
            startupHandled = true;
            return RunActionAsync(async () =>
            {
                foreach (var file in files.Where(f => TextFormats.Contains(f.FileType.ToLowerInvariant())))
                    await ImportNotebookAsync(file, "");
                await LoadFilesAsync(files.Where(f => f.FileType.Equals(".pdf", StringComparison.OrdinalIgnoreCase)).ToArray());
            }, "无法打开文件");
        }

        internal async Task SaveNotesAsync()
        {
            saveTimer.Stop();
            try
            {
                await SaveAllPageInkAsync();
                if (session != null && !HasUnsavedChanges && StatusText.Text == SaveNotesError)
                {
                    StatusText.Text = NotesSaved;
                }
            }
            catch (WorkspaceFileChangedException conflict)
            {
                StatusText.Text = conflict.Message;
            }
            catch (Exception)
            {
                StatusText.Text = SaveNotesError;
            }
        }

        private async void Open_Click(object sender, RoutedEventArgs e)
        {
            await RunActionAsync(async () =>
            {
                var file = await CreatePdfPicker().PickSingleFileAsync();
                if (file != null)
                {
                    await LoadDocumentAsync(file);
                }
            }, OpenPdfError);
        }

        private async void AddProjects_Click(object sender, RoutedEventArgs e)
        {
            await RunActionAsync(async () =>
            {
                var files = await CreatePdfPicker("添加").PickMultipleFilesAsync();
                await LoadFilesAsync(files);
            }, OpenPdfError);
        }

        private static FileOpenPicker CreatePdfPicker(string commitButtonText = "打开")
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List,
                CommitButtonText = commitButtonText
            };
            picker.FileTypeFilter.Add(".pdf");
            return picker;
        }

        private void ProjectsToggle_Click(object sender, RoutedEventArgs e)
        {
            projectsVisible = ProjectsToggle.IsChecked == true;
            ApplicationData.Current.LocalSettings.Values[ProjectsVisibleSetting] = projectsVisible;
            SetProjectsLayout();
        }

        private void StatusText_Changed(DependencyObject sender, DependencyProperty property)
        {
            noticeTimer.Stop();
            string text = StatusText.Text;
            // Routine autosaves should never interrupt typing or drawing.
            bool show = !string.IsNullOrEmpty(text) && text != ProjectSaved && text != NotesSaved &&
                text != UnsavedChanges && text != LoadingNotes;
            StatusNotice.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) noticeTimer.Start();
        }

        private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (layoutReady)
            {
                SetProjectsLayout();
            }
        }

        private double MaxProjectsWidth => Math.Max(64, Math.Min(460,
            Math.Min(Workspace.ActualWidth * 0.5, Workspace.ActualWidth - 200)));

        private void SetProjectsLayout()
        {
            double width = Workspace.ActualWidth > 0 ? Math.Min(projectsWidth, MaxProjectsWidth) : projectsWidth;
            ProjectsToggle.IsChecked = projectsVisible;
            ProjectsColumn.Width = new GridLength(projectsVisible ? width : 0);
            DividerColumn.Width = new GridLength(projectsVisible ? 8 : 0);
            ProjectsPanel.Visibility = ProjectsGrip.Visibility = projectsVisible ? Visibility.Visible : Visibility.Collapsed;
            LayoutChrome();
            SetCornerLayout();
        }

        private bool CornerInLibrary => ProjectsColumn.Width.Value >= 148;

        private void SetCornerLayout()
        {
            // The library gives the controls their own space. With the library closed,
            // float just the controls instead of reserving a row across the document.
            bool docked = CornerInLibrary;
            double width = docked ? ProjectsColumn.Width.Value : Workspace.ActualWidth;
            Grid.SetRow(CornerTools, docked ? 1 : 0);
            Grid.SetColumnSpan(CornerTools, docked ? 1 : 3);
            CornerTools.Margin = new Thickness(10, 0, docked ? 2 : 10, 10);
            NotebookTools.Orientation = width < 460 ? Orientation.Vertical : Orientation.Horizontal;
            NotebookStats.MaxWidth = Math.Min(310, Math.Max(100, width - 36));
            PdfActions.Orientation = width < 360 ? Orientation.Vertical : Orientation.Horizontal;
            UpdateCornerClearance();
        }

        private void UpdateCornerClearance()
        {
            // Allow the final line or page edge to scroll above floating controls.
            // This extends the scroll range only; it never reduces the viewport.
            double clearance = CornerInLibrary || CornerTools.Visibility != Visibility.Visible
                ? 0 : CornerTools.ActualHeight + 16;
            if (showingPdf)
            {
                double zoom = Viewer.ZoomFactor;
                double left = Viewer.Margin.Left + Math.Max(0, (Viewer.ActualWidth - ReferenceWidth * zoom) / 2);
                double extra = left < CornerTools.ActualWidth + 10 ? Math.Max(0, clearance / zoom - 24) : 0;
                if (Math.Abs(ContinuousLayout.Margin.Bottom - extra) > .1)
                    ContinuousLayout.Margin = new Thickness(0, 0, 0, extra);
            }
            else if (activeCreative?.Kind == WorkspaceKind.Notebook)
                creativeCanvas?.SetBookCornerInset(clearance);
        }

        private void ViewerHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (layoutReady)
            {
                SetDockLayout();
            }
        }

        private void InkDock_DockChanged(object sender, InkDockChangedEventArgs e)
        {
            ApplicationData.Current.LocalSettings.Values[InkDockSetting] = e.Edge.ToString();
            QuickTools.Close();
            InkSettingsFlyout.Hide();
            SetDockLayout();
        }

        private void SetDockLayout()
        {
            var edge = InkDock.Edge;
            InkDock.HorizontalAlignment = edge == InkDockEdge.Left ? HorizontalAlignment.Left :
                edge == InkDockEdge.Right ? HorizontalAlignment.Right : HorizontalAlignment.Center;
            InkDock.VerticalAlignment = edge == InkDockEdge.Top ? VerticalAlignment.Top :
                edge == InkDockEdge.Bottom ? VerticalAlignment.Bottom : VerticalAlignment.Center;
            // Keep the lower-left corner available even when the pen rail is docked at the bottom.
            bool bottomRail = !CornerInLibrary && edge == InkDockEdge.Bottom;
            double leftGap = bottomRail && ViewerHost.ActualWidth >= 560 ? 320 : 0;
            double lowerGap = (!CornerInLibrary && edge == InkDockEdge.Left) || (bottomRail && leftGap == 0)
                ? (Workspace.ActualWidth < 360 ? 88 : 56) : 0;
            InkDock.Margin = new Thickness(DockMargin + leftGap, DockMargin, DockMargin, DockMargin + lowerGap);
            InkDock.MaxWidth = Math.Max(0, ViewerHost.ActualWidth - leftGap - (editorFullScreen ? 116 : DockMargin * 2));
            InkDock.MaxHeight = Math.Max(0, ViewerHost.ActualHeight - DockMargin * 2 - lowerGap);
            double horizontalReservation = Math.Max(DockReservation, InkDock.ActualWidth + DockMargin * 2);
            double verticalReservation = Math.Max(DockReservation, InkDock.ActualHeight + DockMargin * 2)
                + (bottomRail ? lowerGap : 0);
            var insets = new Thickness(
                edge == InkDockEdge.Left ? horizontalReservation : 0,
                edge == InkDockEdge.Top ? verticalReservation : 0,
                edge == InkDockEdge.Right ? horizontalReservation : 0,
                edge == InkDockEdge.Bottom ? verticalReservation : 0);
            Viewer.Margin = insets;
            UpdatePdfLayoutWidth();
            QuickTools.SetEdgeInsets(creativeQuickTools
                ? new Thickness(0, editorFullScreen ? DockReservation : 0, 0, 0) : insets);
            SetCornerLayout();
        }

        private void ProjectsGrip_DragStarted(object sender, DragStartedEventArgs e)
        {
            projectsWidth = ProjectsColumn.Width.Value;
        }

        private void ProjectsGrip_DragDelta(object sender, DragDeltaEventArgs e)
        {
            ResizeProjects(projectsWidth + e.HorizontalChange);
        }

        private void ProjectsGrip_DragCompleted(object sender, DragCompletedEventArgs e) => SaveProjectsWidth();

        private void ProjectsGrip_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Left || e.Key == VirtualKey.Right)
            {
                ResizeProjects(ProjectsColumn.Width.Value + (e.Key == VirtualKey.Left ? -16 : 16));
                SaveProjectsWidth();
                e.Handled = true;
            }
        }

        private void ResizeProjects(double width)
        {
            double maximum = MaxProjectsWidth;
            projectsWidth = Math.Min(maximum, Math.Max(154, width));
            SetProjectsLayout();
        }

        private void SaveProjectsWidth()
        {
            if (projectsWidth >= 154)
            {
                ApplicationData.Current.LocalSettings.Values[ProjectsWidthSetting] = projectsWidth;
            }
        }

        private string RememberProject(StorageFile file, string token = null)
        {
            try
            {
                return projects.Remember(file, token).Token;
            }
            catch (Exception)
            {
                StatusText.Text = "无法将 PDF 添加到项目。";
                return token;
            }
        }

        private async Task LoadFilesAsync(IReadOnlyList<StorageFile> files)
        {
            if (files == null || files.Count == 0)
            {
                return;
            }

            for (int index = files.Count - 1; index > 0; index--)
            {
                RememberProject(files[index]);
            }
            RefreshProjects();
            await LoadDocumentAsync(files[0]);
        }

        private async Task LoadDocumentAsync(StorageFile file, string token = null)
        {
            var previous = recentSessions.FirstOrDefault(item => item.File.IsEqual(file) ||
                (!string.IsNullOrEmpty(item.File.Path) &&
                    string.Equals(item.File.Path, file.Path, StringComparison.OrdinalIgnoreCase)));
            bool reuse = previous != null && await previous.CanReuseAsync(file);
            if (!(reuse && previous == session && showingPdf) && !await PrepareToLeaveAsync())
                return;
            if (reuse && previous == session)
            {
                bool alreadyVisible = showingPdf;
                activeProject = RememberProject(file, token);
                ShowPdfWorkspace();
                if (!alreadyVisible && SelectedPage is PdfPageView page)
                    PositionPage(page, fitting ? GetFitZoom(page.Height) : (float?)null);
                return;
            }

            var document = reuse ? previous : await PdfDocumentSession.OpenAsync(file);
            try
            {
                await MatchImportedPdfAsync(document);
                await ShowPageAsync(document, document.LastPage, true, true);
            }
            catch
            {
                if (!reuse)
                {
                    document.ReleasePreview();
                }
                throw;
            }

            if (previous != null)
            {
                recentSessions.Remove(previous);
                if (!reuse)
                {
                    previous.ReleasePreview();
                }
            }
            recentSessions.Insert(0, document);
            if (recentSessions.Count > SessionLimit)
            {
                recentSessions[SessionLimit].ReleasePreview();
                recentSessions.RemoveAt(SessionLimit);
            }

            activeProject = RememberProject(file, token);
            ShowPdfWorkspace();
        }

        private async Task NavigateAsync(uint index)
        {
            if (!showingPdf || session == null || index >= session.PageCount || index == pageIndex)
            {
                return;
            }

            var document = session;
            await RunActionAsync(async () =>
            {
                if (!showingPdf || session != document || index == pageIndex)
                {
                    return;
                }
                if (autoSave)
                    await SaveAllPageInkAsync();
                await ShowPageAsync(document, index, fitting);
            }, ChangePageError);
        }

        private async void Previous_Click(object sender, RoutedEventArgs e)
        {
            if (pageIndex > 0)
            {
                await NavigateAsync(pageIndex - 1);
            }
        }

        private async void Next_Click(object sender, RoutedEventArgs e) => await NavigateAsync(pageIndex + 1);

        private async void PageNumber_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Enter || !showingPdf || session == null)
            {
                return;
            }

            e.Handled = true;
            if (uint.TryParse(PageNumber.Text, out uint number) && number >= 1 && number <= session.PageCount)
            {
                await NavigateAsync(number - 1);
            }

            PageNumber.Text = (pageIndex + 1).ToString(CultureInfo.CurrentCulture);
        }

        private void PageNumber_LostFocus(object sender, RoutedEventArgs e)
        {
            PageNumber.Text = session == null ? "" : (pageIndex + 1).ToString(CultureInfo.CurrentCulture);
        }

        private async void Export_Click(object sender, RoutedEventArgs e)
        {
            if (activeCreative?.Kind == WorkspaceKind.Notebook)
            {
                await SaveNotebookAsAsync();
                return;
            }
            if (!showingPdf || session == null || currentInkKey == null) return;
            await RunActionAsync(async () =>
            {
                using (var cancellation = new CancellationTokenSource())
                {
                    try
                    {
                        await ExportAsync(cancellation);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        StatusText.Text = "已取消导出。";
                    }
                    finally
                    {
                        exportCancellation = null;
                        CancelExportButton.Visibility = Visibility.Collapsed;
                    }
                }
            }, "无法导出 PDF");
        }

        private void CancelExport_Click(object sender, RoutedEventArgs e)
        {
            CancelExportButton.IsEnabled = false;
            exportCancellation?.Cancel();
        }

        private async Task ExportAsync(CancellationTokenSource cancellation)
        {
            string inkKey = currentInkKey;
            if (inkKey == null)
            {
                return;
            }
            if (autoSave)
                await SaveAllPageInkAsync();
            var drafts = AllInkPages.Where(p => p.Ink.IsDirty).ToDictionary(p => p.Index, p => p.Ink);
            var sourceInk = inkStore;
            var document = session;
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                CommitButtonText = "导出",
                SuggestedFileName = document.File.DisplayName + " - 批注"
            };
            picker.FileTypeChoices.Add("带批注的 PDF", new[] { ".pdf" });
            var destination = await picker.PickSaveFileAsync();
            if (destination == null)
            {
                return;
            }

            if (destination.IsEqual(document.File) ||
                (!string.IsNullOrEmpty(destination.Path) &&
                 string.Equals(destination.Path, document.File.Path, StringComparison.OrdinalIgnoreCase)))
            {
                throw new WorkspaceActionException("请使用其他文件名，以免覆盖原始 PDF。");
            }

            StatusText.Text = "正在导出带批注的副本…";
            exportCancellation = cancellation;
            CancelExportButton.IsEnabled = true;
            CancelExportButton.Visibility = Visibility.Visible;
            WorkProgress.IsIndeterminate = false;
            WorkProgress.Value = 0;
            var progress = new Progress<int>(percent => WorkProgress.Value = percent);
            var temporaryFile = await ApplicationData.Current.TemporaryFolder.CreateFileAsync(
                "annotated.pdf", CreationCollisionOption.GenerateUniqueName);
            try
            {
                using (var stream = await temporaryFile.OpenAsync(FileAccessMode.ReadWrite))
                using (var output = stream.AsStream())
                {
                    await AnnotatedPdfExporter.ExportAsync(document.Document, output,
                        index => drafts.TryGetValue(index, out var draft) ? Task.FromResult(draft.Strokes)
                            : sourceInk.ReadStrokesAsync(inkKey, index), progress,
                        cancellation.Token, RasterizationScale,
                        async (index, image) => await RenderPdfTextAsync(image,
                            drafts.TryGetValue(index, out var page) ? page.Notes : await InkStore.ReadTextAsync(inkKey, index)));
                }

                cancellation.Token.ThrowIfCancellationRequested();
                CancelExportButton.IsEnabled = false;
                CachedFileManager.DeferUpdates(destination);
                try
                {
                    await temporaryFile.CopyAndReplaceAsync(destination);
                }
                finally
                {
                    var result = await CachedFileManager.CompleteUpdatesAsync(destination);
                    if (result != FileUpdateStatus.Complete && result != FileUpdateStatus.CompleteAndRenamed)
                    {
                        throw new WorkspaceActionException("Windows 未能完成目标文件的写入。");
                    }
                }

                StatusText.Text = "已导出带批注的副本。";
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
                    // The export is already complete.
                }
            }
        }

        private async Task RunActionAsync(Func<Task> action, string errorTitle)
        {
            await actions.WaitAsync();
            busy = true;
            WorkProgress.IsIndeterminate = true;
            WorkProgress.Visibility = Visibility.Visible;
            UpdateControls();
            try
            {
                await pendingProjectRename;
                await action();
            }
            catch (Exception ex)
            {
                StatusText.Text = errorTitle + "。";
                var dialog = new ContentDialog
                {
                    Title = errorTitle,
                    Content = DescribeActionError(ex),
                    RequestedTheme = RequestedTheme,
                    CloseButtonText = "确定",
                    XamlRoot = XamlRoot
                };
                await dialog.ShowAsync();
            }
            finally
            {
                busy = false;
                WorkProgress.Visibility = Visibility.Collapsed;
                UpdateControls();
                QueueRender();
                QueueWorkspaceState();
                actions.Release();
            }
        }

        private static string DescribeActionError(Exception error)
        {
            if (error is WorkspaceActionException || error is WorkspaceConflictException || error is WorkspaceFileChangedException)
                return error.Message;
            if (error is FileNotFoundException)
                return "找不到该文件，请确认文件未被移动，再重新选择。";
            if (error is UnauthorizedAccessException)
                return "无法访问该文件，请检查权限或选择其他位置。";
            if (error is InvalidDataException)
                return "无法读取项目数据，请确认文件没有损坏。";

            return $"请重试，或关闭并重新打开文档。错误代码：0x{error.HResult:X8}";
        }

        internal sealed class WorkspaceActionException : Exception
        {
            internal WorkspaceActionException(string message) : base(message)
            {
            }
        }

        private void UpdateControls()
        {
            bool enabled = showingPdf && session != null && !busy;
            bool inkEnabled = enabled && currentInkKey != null;
            bool creativeEditing = creativeCanvas != null && !busy;
            HomeButton.IsEnabled = SettingsButton.IsEnabled = ProjectList.IsEnabled =
                AddProjectsButton.IsEnabled = RecentProjects.IsEnabled = CreativeHost.IsEnabled = !busy;
            FullScreenButton.IsEnabled = !busy && HasEditingWorkspace;
            CreativePanel.IsHitTestVisible = !busy;
            FileButton.IsEnabled = CompactMenu.IsEnabled = AutoSaveBadge.IsEnabled = !busy;
            SaveButton.IsEnabled = creativeEditing || inkEnabled;
            SetCreativeQuickTools(!showingPdf && creativeCanvas != null);
            bool showQuickTools = showingPdf || creativeQuickTools;
            InkDock.Visibility = showingPdf ? Visibility.Visible : Visibility.Collapsed;
            QuickTools.Visibility = showQuickTools ? Visibility.Visible : Visibility.Collapsed;
            bool canUndo = inkEnabled && inkStore.CanUndo;
            bool canRedo = inkEnabled && inkStore.CanRedo;
            if (creativeEditing)
            {
                canUndo = creativeCanvas.CanUndo;
                canRedo = creativeCanvas.CanRedo;
            }
            TopUndo.IsEnabled = canUndo;
            TopRedo.IsEnabled = canRedo;
            InkDock.SetState(tool, inkEnabled, canUndo, canRedo);
            QuickTools.SetState(creativeQuickTools ? creativeCanvas.ActiveRadialTool : tool,
                showQuickTools && (inkEnabled || creativeEditing), canUndo, canRedo);
            if (!inkEnabled && !creativeEditing)
            {
                InkSettingsFlyout.Hide();
                QuickTools.Close();
                CancelMark();
            }

            if (creativeCanvas != null)
                LayoutCreativeTools();
            bool notebook = activeCreative?.Kind == WorkspaceKind.Notebook;
            CornerTools.Visibility = showingPdf || notebook ? Visibility.Visible : Visibility.Collapsed;
            PdfTools.Visibility = showingPdf ? Visibility.Visible : Visibility.Collapsed;
            NotebookTools.Visibility = notebook ? Visibility.Visible : Visibility.Collapsed;
            NotebookTools.IsHitTestVisible = !busy;
            SetCornerLayout();
            PreviousButton.IsEnabled = enabled && pageIndex > 0;
            NextButton.IsEnabled = enabled && pageIndex + 1 < session.PageCount;
            PageNumber.IsEnabled = ZoomInButton.IsEnabled = ZoomOutButton.IsEnabled = FitButton.IsEnabled = enabled;
            foreach (var page in pageViews.Values)
                UpdatePageInput(page);
        }

        private async void InkCommand_Invoked(object sender, RadialInkCommandEventArgs e)
        {
            if (busy)
            {
                return;
            }

            if (!showingPdf)
            {
                if (!creativeQuickTools || creativeCanvas == null)
                    return;

                if (e.Command == RadialInkCommand.InkSettings && sender == QuickTools && QuickTools.IsWheelExpanded)
                {
                    var command = e.InkTool ?? creativeCanvas.ActiveRadialTool ?? RadialInkCommand.Pen;
                    var creativePreset = creativeCanvas.GetRadialPreset(command, e.PresetId);
                    if (creativePreset != null)
                    {
                        bool eraser = creativePreset.Command == RadialInkCommand.Eraser;
                        creativeCanvas.ApplyRadialCommand(creativePreset.Command, presetId: creativePreset.Id);
                        QuickTools.OpenStyle(creativePreset, eraser ? 4 : 1, eraser ? 40 : 30, widthOnly: eraser);
                        return;
                    }
                }

                creativeCanvas.ApplyRadialCommand(e.Command, e.Anchor, e.InkTool, e.PresetId);
                UpdateControls();
                if (creativeQuickTools)
                    SyncCreativeRadialPresets();
                return;
            }

            if (currentInkKey == null)
                return;

            var preset = toolPresets.Find(p => p.Id == e.PresetId);
            switch (e.Command)
            {
                case RadialInkCommand.Pan:
                case RadialInkCommand.Text:
                case RadialInkCommand.Eraser:
                    SelectTool(e.Command, null);
                    break;
                case RadialInkCommand.Undo:
                    inkStore.Undo();
                    break;
                case RadialInkCommand.Redo:
                    inkStore.Redo();
                    break;
                case RadialInkCommand.Fit:
                    FitPageMode();
                    break;
                case RadialInkCommand.AddTool:
                    var added = await ShowToolCatalogAsync();
                    if (added != null && (sender == InkDock || (sender == QuickTools && QuickTools.IsWheelExpanded)))
                    {
                        settingsPreset = added;
                        SyncInkSettings(true);
                        ShowInkSettings(sender, e.Anchor);
                    }
                    break;
                case RadialInkCommand.InkSettings:
                    settingsPreset = preset ?? toolPresets.Find(p => p.Command == e.InkTool) ?? activePreset;
                    SelectTool(settingsPreset.Command, settingsPreset);
                    if (sender == QuickTools && QuickTools.IsWheelExpanded)
                    {
                        InkSettingsFlyout.Hide();
                        QuickTools.OpenStyle(settingsPreset);
                    }
                    else
                    {
                        SyncInkSettings(true);
                        ShowInkSettings(sender, e.Anchor);
                    }
                    break;
                default:
                    preset = preset ?? toolPresets.Find(p => p.Command == e.Command);
                    if (preset != null)
                    {
                        // First click only selects the pen; clicking the already
                        // active pen again opens its settings flyout.
                        bool reopen = sender == InkDock && tool == preset.Command &&
                            activePreset != null && activePreset.Id == preset.Id;
                        SelectTool(preset.Command, preset);
                        if (reopen)
                        {
                            settingsPreset = preset;
                            SyncInkSettings(true);
                            ShowInkSettings(sender, e.Anchor);
                        }
                    }
                    break;
            }
        }

        private void QuickToolStyle_Changed(object sender, InkToolStyleChangedEventArgs e)
        {
            if (busy)
                return;

            if (creativeQuickTools && creativeCanvas != null)
            {
                creativeCanvas.ApplyRadialStyle(e.PresetId, e.Command, e.Color, e.Width, e.Opacity);
                return;
            }

            if (!showingPdf || currentInkKey == null)
                return;

            var preset = toolPresets.Find(p => p.Id == e.PresetId && p.Command == e.Command);
            if (preset == null)
                return;

            preset.Color = Color.FromArgb(255, e.Color.R, e.Color.G, e.Color.B);
            preset.Width = Math.Min(28, Math.Max(1, e.Width));
            preset.Opacity = Math.Min(1, Math.Max(0.05, e.Opacity));
            InkToolPreset.Save(toolPresets);
            ApplyInkSettings();
            SyncToolPresets();
        }

        private void ShowInkSettings(object source, FrameworkElement anchor)
        {
            if (anchor?.XamlRoot == null)
                return;
            var placement = FlyoutPlacementMode.Top;
            if (source == InkDock)
            {
                switch (InkDock.Edge)
                {
                    case InkDockEdge.Left: placement = FlyoutPlacementMode.Right; break;
                    case InkDockEdge.Right: placement = FlyoutPlacementMode.Left; break;
                    case InkDockEdge.Top: placement = FlyoutPlacementMode.Bottom; break;
                }
            }

            InkSettingsFlyout.Placement = placement;
            InkSettingsFlyout.XamlRoot = anchor.XamlRoot;
            InkSettingsFlyout.ShowAt(anchor);
        }

        private void SelectTool(RadialInkCommand selection, InkToolPreset preset)
        {
            CancelMark();
            tool = selection;
            if (preset != null)
            {
                activePreset = preset;
            }
            ApplyInkSettings();
            SyncToolPresets();
            UpdateControls();
        }

        private void Color_Click(object sender, RoutedEventArgs e)
        {
            if (((ToggleButton)sender).Content is Windows.UI.Xaml.Shapes.Ellipse swatch && swatch.Fill is SolidColorBrush fill)
            {
                SetInkColor(fill.Color);
                SyncInkSettings(true);
            }
        }

        private void CustomColor_Click(object sender, RoutedEventArgs e)
        {
            CustomInkColor.Visibility = CustomColorButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CustomInkColor_ColorChanged(ColorPicker sender, ColorChangedEventArgs e)
        {
            if (!syncingTools)
            {
                SetInkColor(e.NewColor);
                SyncInkSettings(false);
            }
        }

        private Color CurrentInkColor => activePreset.StrokeColor;
        private double CurrentInkWidth => activePreset.TipWidth;

        private void SetInkColor(Color color)
        {
            if (settingsPreset == null || settingsPreset.Color == color)
            {
                return;
            }
            settingsPreset.Color = color;
            InkToolPreset.Save(toolPresets);
            ApplyInkSettings();
            SyncToolPresets();
        }

        private void Thickness_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (syncingTools || settingsPreset == null || settingsPreset.Width == e.NewValue)
            {
                return;
            }

            settingsPreset.Width = e.NewValue;
            InkToolPreset.Save(toolPresets);
            UpdateInkPreview();
            ApplyInkSettings();
            SyncToolPresets();
        }

        private void InkOpacity_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (syncingTools || settingsPreset == null)
                return;

            settingsPreset.Opacity = e.NewValue / 100;
            InkToolPreset.Save(toolPresets);
            UpdateInkPreview();
            ApplyInkSettings();
        }

        private void SyncInkSettings(bool resetPicker)
        {
            syncingTools = true;
            InkSettingsTitle.Text = settingsPreset.DisplayName;
            InkPresetType.SelectedIndex = inkPresetTypes.IndexOf(settingsPreset.Command);
            RemovePresetButton.Visibility = toolPresets.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            Color selected = settingsPreset.Color;
            foreach (ToggleButton swatch in Swatches.Children)
            {
                if (swatch.Content is Windows.UI.Xaml.Shapes.Ellipse dot && dot.Fill is SolidColorBrush fill)
                {
                    swatch.IsChecked = fill.Color == selected;
                }
            }
            if (resetPicker)
            {
                CustomInkColor.Visibility = Visibility.Collapsed;
                CustomColorButton.IsChecked = false;
                CustomInkColor.Color = selected;
            }

            Thickness.Value = settingsPreset.Width;
            InkOpacity.Value = settingsPreset.Opacity * 100;
            UpdateInkPreview();
            syncingTools = false;
        }

        private void UpdateInkPreview()
        {
            ThicknessLabel.Text = Thickness.Value.ToString("0", CultureInfo.CurrentCulture);
            InkOpacityLabel.Text = settingsPreset.Opacity.ToString("P0", CultureInfo.CurrentCulture);
            sampleBrush.Color = settingsPreset.Color;
            InkSample.Opacity = settingsPreset.Opacity;
            InkSample.Height = Math.Min(20, settingsPreset.TipWidth);
        }

        private void SyncToolPresets()
        {
            string activeId = tool == activePreset.Command ? activePreset.Id : null;
            InkDock.SetTools(toolPresets, activeId);
            if (!creativeQuickTools)
                QuickTools.SetTools(toolPresets, activeId);
        }

        private void RemovePreset_Click(object sender, RoutedEventArgs e)
        {
            if (settingsPreset == null || toolPresets.Count <= 1)
                return;

            InkSettingsFlyout.Hide();
            RemovePresetById(settingsPreset.Id, settingsPreset.Command);
        }

        private void RemovePresetById(string presetId, RadialInkCommand command)
        {
            var preset = toolPresets.Find(p => p.Id == presetId) ??
                toolPresets.Find(p => p.Command == command);
            if (preset == null || toolPresets.Count <= 1)
            {
                StatusText.Text = "至少保留一个画笔工具。";
                return;
            }

            InkSettingsFlyout.Hide();
            toolPresets.Remove(preset);
            if (settingsPreset == preset)
                settingsPreset = null;
            InkToolPreset.Save(toolPresets);
            SelectTool(toolPresets[0].Command, toolPresets[0]);
        }

        private void ApplyInkSettings()
        {
            foreach (var page in pageViews.Values)
                ApplyInkSettings(page);
        }

        private void ApplyInkSettings(PdfPageView page)
        {
            var presenter = page.InkSurface.InkPresenter;
            presenter.InputDeviceTypes = CoreInputDeviceTypes.Pen | CoreInputDeviceTypes.Mouse;
            presenter.InputProcessingConfiguration.Mode = tool == RadialInkCommand.Eraser
                ? InkInputProcessingMode.Erasing : InkInputProcessingMode.Inking;
            presenter.UpdateDefaultDrawingAttributes(CreateInkAttributes(false));
        }

        private InkDrawingAttributes CreateInkAttributes(bool shape)
        {
            bool highlighter = tool == RadialInkCommand.Highlighter;
            bool nativeHighlighter = highlighter && activePreset.Opacity == InkToolPreset.DefaultOpacity(tool);
            // InkCanvas ignores the alpha channel when drawing. Pencil opacity is rendered and round-trips with ISF.
            var attributes = activePreset.Opacity < 1 && !nativeHighlighter
                ? InkDrawingAttributes.CreateForPencil()
                : new InkDrawingAttributes();
            if (attributes.PencilProperties != null)
                attributes.PencilProperties.Opacity = activePreset.Opacity;
            else
                attributes.DrawAsHighlighter = nativeHighlighter;

            double width = CurrentInkWidth;
            attributes.Color = CurrentInkColor;
            attributes.Size = new Size(width, width);
            attributes.IgnorePressure = shape || highlighter;
            attributes.FitToCurve = !shape;
            return attributes;
        }

        private void Undo_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (!busy && creativeCanvas != null && !showingPdf &&
                creativeCanvas.CanUndo && !(FocusManager.GetFocusedElement() is TextBox))
            {
                creativeCanvas.ApplyRadialCommand(RadialInkCommand.Undo);
                e.Handled = true;
            }
            else if (!busy && showingPdf && currentInkKey != null && inkStore.CanUndo &&
                     !(FocusManager.GetFocusedElement() is TextBox))
            {
                inkStore.Undo();
                e.Handled = true;
            }
        }

        private void TopUndo_Click(object sender, RoutedEventArgs e)
        {
            if (!busy && !showingPdf && creativeCanvas != null)
                creativeCanvas.ApplyRadialCommand(RadialInkCommand.Undo);
            else if (!busy && showingPdf)
                inkStore?.Undo();
        }

        private void TopRedo_Click(object sender, RoutedEventArgs e)
        {
            if (!busy && !showingPdf && creativeCanvas != null)
                creativeCanvas.ApplyRadialCommand(RadialInkCommand.Redo);
            else if (!busy && showingPdf)
                inkStore?.Redo();
        }

        private void Redo_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
        {
            if (!busy && creativeCanvas != null && !showingPdf &&
                creativeCanvas.CanRedo && !(FocusManager.GetFocusedElement() is TextBox))
            {
                creativeCanvas.ApplyRadialCommand(RadialInkCommand.Redo);
                e.Handled = true;
            }
            else if (!busy && showingPdf && currentInkKey != null && inkStore.CanRedo &&
                     !(FocusManager.GetFocusedElement() is TextBox))
            {
                inkStore.Redo();
                e.Handled = true;
            }
        }

        private async void SaveTimer_Tick(object sender, object e)
        {
            saveTimer.Stop();
            if (autoSave)
                await SaveNotesAsync();
        }

        private void Fit_Click(object sender, RoutedEventArgs e) => FitPageMode();

        private void FitPageMode()
        {
            fitting = true;
            FitPage();
        }

        private float GetFitZoom(double pageHeight)
        {
            double width = ViewerHost.ActualWidth > 0 ? ViewerHost.ActualWidth : Math.Max(240, ActualWidth);
            double height = ViewerHost.ActualHeight > 0 ? ViewerHost.ActualHeight : Math.Max(240, ActualHeight - 160);
            var margin = Viewer.Margin;
            return ClampZoom(Math.Min((width - margin.Left - margin.Right - 16) / (ReferenceWidth + 48),
                (height - margin.Top - margin.Bottom - 16) / (pageHeight + 48)));
        }

        private void FitPage()
        {
            if (showingPdf && SelectedPage is PdfPageView page)
                PositionPage(page, GetFitZoom(page.Height));
        }

        private static float ClampZoom(double zoom) => (float)Math.Max(MinimumZoom, Math.Min(MaximumZoom, zoom));

        private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomBy(1.25);
        private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomBy(0.8);

        private void ZoomBy(double multiplier)
        {
            if (!showingPdf)
                return;
            fitting = false;
            float zoom = ClampZoom(Viewer.ZoomFactor * multiplier);
            Viewer.ChangeView(null, null, zoom, true);
        }

        private void Viewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdatePdfLayoutWidth();
            UpdateCornerClearance();
            if (fitting && !positioningViewport && !busy)
            {
                FitPage();
            }
        }

        private void UpdateZoomLabel()
        {
            if (ZoomText != null)
            {
                ZoomText.Text = Viewer.ZoomFactor.ToString("P0", CultureInfo.CurrentCulture);
                UpdateCornerClearance();
            }
        }

        private void Viewer_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (busy || !showingPdf || tool != RadialInkCommand.Pan || e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
            {
                return;
            }

            var pointer = e.GetCurrentPoint(Viewer);
            if ((e.Pointer.PointerDeviceType == PointerDeviceType.Mouse ? !pointer.Properties.IsLeftButtonPressed : !pointer.IsInContact)
                || !Viewer.CapturePointer(e.Pointer))
            {
                return;
            }

            panPointer = pointer.PointerId;
            panPosition = pointer.Position;
            panHorizontal = Viewer.HorizontalOffset;
            panVertical = Viewer.VerticalOffset;
            e.Handled = true;
        }

        private void Viewer_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (panPointer != e.Pointer.PointerId)
            {
                return;
            }

            Point current = e.GetCurrentPoint(Viewer).Position;
            Viewer.ChangeView(Math.Max(0, panHorizontal + panPosition.X - current.X),
                Math.Max(0, panVertical + panPosition.Y - current.Y), null, true);
            e.Handled = true;
        }

        private void Viewer_PointerEnded(object sender, PointerRoutedEventArgs e)
        {
            if (panPointer == e.Pointer.PointerId)
            {
                panPointer = null;
                Viewer.ReleasePointerCapture(e.Pointer);
                QueueRender();
            }
        }
    }
}
