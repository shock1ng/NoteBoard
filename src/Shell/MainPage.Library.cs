using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private readonly HashSet<string> collapsedFolders = new HashSet<string>();
        private bool quickOpen, articleList;
        private int searchGeneration;
        private void RefreshProjects()
        {
            if (!layoutReady) return;
            int generation = ++searchGeneration;
            var query = ProjectFilter.Text.Trim();
            var all = ProjectEntries();
            var tree = new ProjectTree(all);
            if (query.Length > 0 && !quickOpen)
            {
                ProjectList.ItemsSource = null;
                ProjectEmpty.Text = "正在搜索…";
                ProjectEmpty.Visibility = Visibility.Visible;
                _ = SearchLibraryAsync(all, tree, query, generation);
                return;
            }
            var rows = articleList || quickOpen
                ? all.Where(p => !p.IsFolder && ContainsTerm(p.Name, query))
                    .OrderByDescending(p => p.Opened).Select(p =>
                    {
                        var row = p.Row();
                        if (row.ParentId != "") row.Match = tree.PathOf(row.ParentId);
                        return row;
                    })
                : tree.Rows(collapsedFolders);
            PresentRows(rows.ToArray());
        }

        private void PresentRows(WorkspaceProject[] rows, string empty = null)
        {
            string selected = ProjectFilter.Text.Trim() == "" && !quickOpen
                ? CurrentProjectKey : (ProjectList.SelectedItem as WorkspaceProject)?.Key;
            ProjectList.ItemsSource = rows;
            ProjectList.SelectedItem = rows.FirstOrDefault(row => row.Key == selected);
            ProjectEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ProjectEmpty.Text = empty ?? (ProjectFilter.Text.Trim() == "" ? "暂无项目" : "未找到匹配的项目");
        }

        private static bool ContainsTerm(string text, string query) =>
            text?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

        private async Task<string> PdfAnnotationTextAsync(WorkspaceProject entry, string query,
            ILookup<string, Windows.Storage.StorageFile> annotations)
        {
            bool opened = showingPdf && activeProject == entry.Id;
            var known = PdfNoteSource.Sources().Where(item => string.Equals(item.Name,
                entry.Pdf.FileName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            string key = opened ? currentInkKey : known.Length == 1 ? known[0].Key : null;
            if (!opened && known.Length > 1)
                key = await PdfDocumentSession.GetFileKeyAsync(await projects.OpenAsync(entry.Pdf), System.Threading.CancellationToken.None);
            if (key == null) return "";
            var notes = new Dictionary<uint, string>();
            foreach (var file in annotations[key])
            {
                if (!InkStore.TryParseFile(file.Name, out uint page)) continue;
                notes[page] = string.Join("\n", (await InkStore.ReadTextAsync(key, page)).Select(n => n.Text));
            }
            if (opened && currentInkKey == key)
                foreach (var page in AllInkPages)
                    if (page.InkKey == key) notes[page.Index] = string.Join("\n", page.Ink.Notes.Select(n => n.Text));
            foreach (var page in notes.OrderBy(item => item.Key))
            {
                if (!ContainsTerm(page.Value, query)) continue;
                entry.MatchPage = page.Key;
                return page.Value;
            }
            return "";
        }

        private async Task SearchLibraryAsync(WorkspaceProject[] all, ProjectTree tree, string query, int generation)
        {
            await Task.Delay(180);
            if (generation != searchGeneration) return;
            ILookup<string, Windows.Storage.StorageFile> annotations = null;
            var hits = new List<WorkspaceProject>();
            int skipped = 0;
            foreach (var entry in all.OrderByDescending(p => p.Opened))
            {
                if (generation != searchGeneration) return;
                var row = entry.Row();
                var path = tree.PathOf(row.ParentId);
                bool matched = ContainsTerm(row.Name, query) || ContainsTerm(path, query) ||
                    ContainsTerm(row.Pdf?.FileName, query) || ContainsTerm(row.Subtitle, query);
                string text = "";
                try
                {
                    if (entry.Key == activeCreative?.Key)
                        text = creativeCanvas.SearchText();
                    else if (!entry.IsFolder && entry.Pdf == null)
                    {
                        var data = await creativeLibrary.ReadAsync(entry);
                        text = await Task.Run(() => CreativeCanvas.SearchText(data.Canvas, data.Markdown));
                    }
                    else if (entry.Pdf != null)
                    {
                        if (annotations == null)
                            annotations = (await WorkspaceBackup.AnnotationFilesAsync()).Where(f => f.FileType == ".json")
                                .ToLookup(f => f.Name.Substring(0,64), StringComparer.OrdinalIgnoreCase);
                        text = await PdfAnnotationTextAsync(row, query, annotations);
                    }
                }
                catch (Exception) { skipped++; }
                if (generation != searchGeneration) return;
                int pos = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (!matched && pos < 0) continue;
                if (pos >= 0)
                {
                    int start = Math.Max(0, pos - 10);
                    row.Match = (start > 0 ? "…" : "") + text.Substring(start, Math.Min(85, text.Length - start))
                        .Replace('\n', ' ').Replace('\r', ' ');
                    if (row.MatchPage.HasValue) row.Match = $"第 {row.MatchPage.Value+1} 页 · " + row.Match;
                }
                else if (path.Length > 0) row.Match = path;
                hits.Add(row);
                if (hits.Count == 1 || hits.Count % 16 == 0) PresentRows(hits.ToArray());
            }
            if (generation != searchGeneration) return;
            PresentRows(hits.ToArray(), skipped > 0 ? $"无匹配 · {skipped} 项暂不可读" : null);
            if (skipped > 0) StatusText.Text = $"搜索时有 {skipped} 项暂不可读。";
        }

        private void ProjectFilter_TextChanged(object sender, TextChangedEventArgs e) => RefreshProjects();
        private void BrowseMode_Click(object sender, RoutedEventArgs e)
        {
            articleList = !articleList;
            BrowseIcon.Glyph = articleList ? "\uE8B7" : "\uE8FD";
            RevealFolder(activeCreative?.ParentId ?? "");
        }

        private void RevealFolder(string folder)
        {
            quickOpen = false;
            ProjectFilter.PlaceholderText = "搜索标题和全文";
            var tree = new ProjectTree(creativeLibrary.GetEntries());
            foreach (var parent in tree.Ancestors(folder)) collapsedFolders.Remove(parent.Id);
            ProjectFilter.Text = "";
            RefreshProjects();
        }

        private void FocusLibrary(bool titlesOnly)
        {
            if (editorFullScreen) ExitEditorFullScreen();
            projectsVisible = true;
            SetProjectsLayout();
            quickOpen = titlesOnly;
            ProjectFilter.PlaceholderText = titlesOnly ? "快速打开 · 输入名称" : "搜索标题和全文";
            ProjectFilter.Text = "";
            RefreshProjects();
            ProjectFilter.Focus(FocusState.Programmatic);
        }

        private async void ProjectFilter_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                RevealFolder(activeCreative?.ParentId ?? "");
                e.Handled = true;
            }
            else if ((e.Key == VirtualKey.Down || e.Key == VirtualKey.Up) && ProjectList.Items.Count > 0)
            {
                e.Handled = true;
                int next = ProjectList.SelectedIndex + (e.Key == VirtualKey.Down ? 1 : -1);
                ProjectList.SelectedIndex = Math.Max(0, Math.Min(next, ProjectList.Items.Count-1));
                ProjectList.ScrollIntoView(ProjectList.SelectedItem);
            }
            else if (e.Key == VirtualKey.Enter && !busy &&
                (ProjectList.SelectedItem ?? ProjectList.Items.FirstOrDefault()) is WorkspaceProject entry)
            {
                e.Handled = true;
                await OpenProjectRowAsync(entry);
            }
        }

        private async void NewFolder_Click(object sender, RoutedEventArgs e) => await NewFolderAsync("");

        private Task NewFolderAsync(string parent) => RunActionAsync(async () =>
        {
            var input = new TextBox { PlaceholderText = "文件夹名称", MaxLength = 160 };
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "新建文件夹", Content = input,
                PrimaryButtonText = "创建", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false };
            input.TextChanged += (s, a) => dialog.IsPrimaryButtonEnabled = input.Text.Trim().Length > 0;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var folder = await creativeLibrary.CreateAsync(WorkspaceKind.Folder, parent, input.Text.Trim());
            articleList = false;
            BrowseIcon.Glyph = "\uE8FD";
            RevealFolder(folder.Id);
        }, "无法新建文件夹");

        private void AddTreeCommands(MenuFlyout menu, WorkspaceProject entry)
        {
            if (entry.Pdf != null) return;
            void Add(string label, Func<Task> run)
            {
                var action = new MenuFlyoutItem { Text = label };
                action.Click += async (s, e) => await run();
                menu.Items.Add(action);
            }
            if (entry.IsFolder)
            {
                Add("新建笔记本", () => CreateCreativeAsync(WorkspaceKind.Notebook, entry.Id));
                Add("新建子文件夹…", () => NewFolderAsync(entry.Id));
                Add("新建画板", () => CreateCreativeAsync(WorkspaceKind.Board, entry.Id));
                Add("导入文档…", () => PickNotebookAsync(entry.Id));
            }
            Add("移动到…", () => MoveEntryAsync(entry));
        }

        private Task MoveEntryAsync(WorkspaceProject entry) => RunActionAsync(async () =>
        {
            var tree = new ProjectTree(creativeLibrary.GetEntries());
            var choices = tree.Rows(new HashSet<string>()).Where(p => p.IsFolder &&
                !tree.Ancestors(p.Id).Any(parent => parent.Id == entry.Id)).Select(p => p.Id).Prepend("").ToArray();
            var list = new ListView { MaxHeight = 310, ItemsSource = choices.Select(id =>
                id == "" ? "资料库（根目录）" : tree.PathOf(id)).ToArray(), SelectedIndex = Array.IndexOf(choices, entry.ParentId) };
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Content = list, Title = "移动「" + entry.Name + "」",
                PrimaryButtonText = "移动", CloseButtonText = "取消" };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || list.SelectedIndex < 0) return;
            var target = choices[list.SelectedIndex];
            await creativeSaveGate.WaitAsync();
            try
            {
                var current = FindProject(entry.Key);
                var moved = await creativeLibrary.RenameAsync(current, current.Name, target);
                if (activeCreative?.Key == moved.Key) activeCreative = moved;
            }
            finally { creativeSaveGate.Release(); }
            RevealFolder(target);
        }, "无法移动项目");
    }
}
