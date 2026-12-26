using System;
using System.Globalization;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    public sealed partial class WorkspaceSettingsPanel : UserControl
    {
        private const int MinimumPreload = 1;
        private const int MaximumPreload = 5;
        private string selectedTheme = WorkspaceTheme.DefaultId;

        public WorkspaceSettingsPanel()
        {
            InitializeComponent();
            VersionValue.Text = "版本 " + AppInfo.Version;
        }

        internal bool Continuous => ReadingMode.IsOn;
        internal bool AutoSave => AutoSaveSwitch.IsOn;
        internal StorageFolder SelectedFolder { get; private set; }
        internal bool LocationChanged { get; private set; }
        internal int PreloadPages { get; private set; }
        internal string StartupMode => StartupChoice.SelectedIndex == 1 ? "resume" : "home";
        internal string ThemeId => selectedTheme;
        internal InkDockEdge DockEdge => Enum.TryParse((DockPosition.SelectedItem as ComboBoxItem)?.Tag as string,
            out InkDockEdge edge) ? edge : InkDockEdge.Left;

        internal void Configure(bool continuous, int preload, string theme, InkDockEdge dock, string startupMode,
            Color rule, Color accent, bool autoSave)
        {
            // Treat an absent or unknown value as the install default.  Explicit
            // navy/graphite choices remain available when they are saved.
            theme = WorkspaceTheme.Normalize(theme);
            RequestedTheme = theme == "light" ? ElementTheme.Light : ElementTheme.Dark;

            Color card, combo, hover, selected, segment, text, muted;
            if (theme == "light")
            {
                card = Color.FromArgb(255, 255, 255, 255);
                combo = Color.FromArgb(255, 247, 249, 252);
                hover = Color.FromArgb(255, 239, 243, 249);
                selected = Color.FromArgb(255, 232, 237, 244);
                segment = Color.FromArgb(255, 255, 255, 255);
                text = Color.FromArgb(255, 23, 54, 95);
                muted = Color.FromArgb(255, 87, 102, 122);
            }
            else if (theme == "graphite")
            {
                card = Color.FromArgb(255, 35, 43, 53);
                combo = Color.FromArgb(255, 32, 40, 50);
                hover = Color.FromArgb(255, 42, 53, 66);
                selected = Color.FromArgb(255, 51, 65, 90);
                segment = Color.FromArgb(255, 58, 72, 94);
                text = Color.FromArgb(255, 242, 246, 252);
                muted = Color.FromArgb(255, 172, 184, 201);
            }
            else
            {
                card = Color.FromArgb(255, 30, 40, 54);
                combo = Color.FromArgb(255, 24, 34, 48);
                hover = Color.FromArgb(255, 36, 50, 68);
                selected = Color.FromArgb(255, 42, 58, 80);
                segment = Color.FromArgb(255, 46, 62, 85);
                text = Color.FromArgb(255, 242, 246, 252);
                muted = Color.FromArgb(255, 159, 172, 193);
            }

            SetBrush("CardBrush", card);
            SetBrush("ComboFillBrush", combo);
            SetBrush("HoverFillBrush", hover);
            SetBrush("ItemSelectedBrush", selected);
            SetBrush("SegmentSelectedBrush", segment);
            SetBrush("TextBrush", text);
            SetBrush("MutedTextBrush", muted);
            SetBrush("DividerBrush", rule);
            SetBrush("SectionIconBrush", accent);
            SetBrush("ToggleKnobOnBrush", theme == "light"
                ? Color.FromArgb(255, 255, 255, 255)
                : Color.FromArgb(255, 11, 18, 32));
            Foreground = (Brush)Resources["TextBrush"];

            PreloadPages = Math.Max(MinimumPreload, Math.Min(MaximumPreload, preload));
            ReadingMode.IsOn = continuous;
            AutoSaveSwitch.IsOn = autoSave;
            SelectedFolder = WorkspaceStorage.IsCustom ? WorkspaceStorage.Current.Folder : null;
            LocationChanged = false;
            UpdateLocation();
            selectedTheme = theme;
            (selectedTheme == "light" ? LightChoice : selectedTheme == "graphite" ? GraphiteChoice : NavyChoice).IsChecked = true;
            DockPosition.SelectedIndex = (int)dock;
            StartupChoice.SelectedIndex = startupMode == "resume" ? 1 : 0;
            UpdatePreload();
        }

        private void SetBrush(string key, Color color) =>
            ((SolidColorBrush)Resources[key]).Color = color;

        private void ThemeChoice_Checked(object sender, RoutedEventArgs e)
        {
            if (sender == LightChoice)
                selectedTheme = "light";
            else if (sender == GraphiteChoice)
                selectedTheme = "graphite";
            else if (sender == NavyChoice)
                selectedTheme = "navy";
        }

        private void UpdateLocation()
        {
            var folder = SelectedFolder ?? WorkspaceStorage.Root;
            string path = WorkspaceStorage.DisplayPath(folder);
            bool offline = SelectedFolder == null && !LocationChanged && WorkspaceStorage.HasSelection;
            string label = path;
            if (path.Length > 40 && path.IndexOf('\\') >= 0)
            {
                int first = path.IndexOf('\\'), last = path.IndexOf('\\', path.Length - 36);
                label = path.Substring(0, first + 1) + "…" +
                    (last > first ? path.Substring(last) : path.Substring(path.Length - 32));
            }
            LocationLabel.Text = offline ? "本机（外部目录未连接）"
                : SelectedFolder != null ? label
                : WorkspaceStorage.IsDefault ? "文档中的 NoteBoardData（默认）"
                : "本机应用数据（默认）";
            ToolTipService.SetToolTip(LocationLabel, path);
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(LocationLabel, path);
            // Resetting while already on the managed default library would move data back
            // into package storage, so the action only appears for a custom folder.
            ResetLocation.Visibility = SelectedFolder != null || offline ? Visibility.Visible : Visibility.Collapsed;
            LocationNote.Text = "PDF 原文件不随资料库保存，重装后需重新打开原 PDF，批注会自动接上。";
        }

        private async void ChooseLocation_Click(object sender, RoutedEventArgs e)
        {
            ChooseLocation.IsEnabled = false;
            try
            {
                var picker = new FolderPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SettingsIdentifier = "NoteBoardData", CommitButtonText = "选择文件夹"
                };
                picker.FileTypeFilter.Add("*");
                var folder = await picker.PickSingleFolderAsync();
                if (folder == null)
                    return;
                SelectedFolder = folder;
                LocationChanged = true;
                UpdateLocation();
            }
            catch (Exception)
            {
                LocationLabel.Text = "无法选择文件夹，请重试";
            }
            finally
            {
                ChooseLocation.IsEnabled = true;
            }
        }

        private void ResetLocation_Click(object sender, RoutedEventArgs e)
        {
            SelectedFolder = null;
            LocationChanged = WorkspaceStorage.IsCustom;
            UpdateLocation();
        }

        private void ReadingMode_Toggled(object sender, RoutedEventArgs e) => UpdatePreload();

        private void DecreasePreload_Click(object sender, RoutedEventArgs e)
        {
            if (PreloadPages > MinimumPreload)
            {
                PreloadPages--;
                UpdatePreload();
            }
        }

        private void IncreasePreload_Click(object sender, RoutedEventArgs e)
        {
            if (PreloadPages < MaximumPreload)
            {
                PreloadPages++;
                UpdatePreload();
            }
        }

        private void UpdatePreload()
        {
            if (PreloadValue == null)
                return;

            PreloadValue.Text = PreloadPages.ToString(CultureInfo.CurrentCulture);
            DecreasePreload.IsEnabled = Continuous && PreloadPages > MinimumPreload;
            IncreasePreload.IsEnabled = Continuous && PreloadPages < MaximumPreload;
            PreloadRow.Opacity = Continuous ? 1 : 0.55;
        }
    }
}
