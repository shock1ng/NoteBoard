using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private bool catalogOpen;
        private readonly List<RadialInkCommand> inkPresetTypes =
            InkToolPreset.Freeform.Concat(InkToolPreset.Shapes).ToList();

        private void InitializeInkPresetTypes()
        {
            foreach (var command in inkPresetTypes)
                InkPresetType.Items.Add(new ComboBoxItem { Content = InkToolPreset.LabelFor(command) });
        }

        private void InkPresetType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int typeIndex = InkPresetType.SelectedIndex;
            if (syncingTools || settingsPreset == null || typeIndex < 0 ||
                inkPresetTypes[typeIndex] == settingsPreset.Command)
                return;

            int slot = toolPresets.IndexOf(settingsPreset);
            if (slot < 0)
                return;

            var command = inkPresetTypes[typeIndex];
            var previous = settingsPreset;
            settingsPreset = new InkToolPreset(previous.Id, command, NextPresetName(command, previous),
                previous.Color, previous.Width, previous.Opacity);
            toolPresets[slot] = settingsPreset;
            InkToolPreset.Save(toolPresets);
            SelectTool(command, settingsPreset);
            SyncInkSettings(false);
        }

        private async Task<InkToolPreset> ShowToolCatalogAsync()
        {
            if (catalogOpen || toolPresets.Count >= InkToolPreset.Limit)
            {
                if (!catalogOpen)
                {
                    StatusText.Text = "预设已达上限，请先移除一个预设。";
                }
                return null;
            }
            catalogOpen = true;
            InkSettingsFlyout.Hide();
            try
            {
                var freeform = new RadioButton { Content = "手绘", GroupName = "ToolCatalog", IsChecked = true, MinWidth = 0 };
                var shapes = new RadioButton { Content = "形状", GroupName = "ToolCatalog", MinWidth = 0 };
                var filter = new TextBox { PlaceholderText = "查找工具", CornerRadius = new CornerRadius(6) };
                AutomationProperties.SetName(filter, "查找工具");
                var categories = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                categories.Children.Add(freeform);
                categories.Children.Add(shapes);

                var entries = new GridView
                {
                    IsItemClickEnabled = true,
                    SelectionMode = ListViewSelectionMode.None,
                    ItemTemplate = (DataTemplate)Resources["ToolCatalogTile"],
                    MaxHeight = 315,
                    MinHeight = 105
                };
                AutomationProperties.SetName(entries, "可选工具");
                ScrollViewer.SetHorizontalScrollBarVisibility(entries, ScrollBarVisibility.Disabled);
                var content = new StackPanel { Width = Math.Max(240, Math.Min(500, ActualWidth - 76)), Spacing = 10 };
                content.Children.Add(categories);
                content.Children.Add(filter);
                content.Children.Add(entries);
                var dialog = new ContentDialog
                {
                    Title = "添加画笔",
                    Content = content,
                    CloseButtonText = "取消",
                    RequestedTheme = RequestedTheme,
                    XamlRoot = XamlRoot
                };

                void FilterEntries()
                {
                    string search = filter.Text.Trim();
                    var commands = search.Length > 0 ? InkToolPreset.Freeform.Concat(InkToolPreset.Shapes) :
                        (shapes.IsChecked == true ? InkToolPreset.Shapes : InkToolPreset.Freeform);
                    entries.ItemsSource = commands.Select(c => new ToolCatalogEntry(c))
                        .Where(t => t.Name.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0).ToArray();
                }

                freeform.Checked += (sender, args) => FilterEntries();
                shapes.Checked += (sender, args) => FilterEntries();
                filter.TextChanged += (sender, args) => FilterEntries();
                ToolCatalogEntry selected = null;
                entries.ItemClick += (sender, args) =>
                {
                    selected = args.ClickedItem as ToolCatalogEntry;
                    if (selected != null)
                    {
                        dialog.Hide();
                    }
                };
                FilterEntries();
                await dialog.ShowAsync();
                return selected == null ? null : AddPreset(selected.Command);
            }
            finally
            {
                catalogOpen = false;
            }
        }

        private InkToolPreset AddPreset(RadialInkCommand command)
        {
            var preset = new InkToolPreset(Guid.NewGuid().ToString("N"), command, NextPresetName(command),
                InkToolPreset.DefaultColor(command), InkToolPreset.DefaultWidth(command));
            toolPresets.Add(preset);
            InkToolPreset.Save(toolPresets);
            SelectTool(preset.Command, preset);
            return preset;
        }

        private string NextPresetName(RadialInkCommand command, InkToolPreset replacing = null)
        {
            string label = InkToolPreset.StoredLabelFor(command);
            string name = label;
            for (int i = 2; toolPresets.Exists(p => p != replacing && p.Name == name); i++)
            {
                name = label + " " + i.ToString(CultureInfo.InvariantCulture);
            }
            return name;
        }
    }

    public sealed class ToolCatalogEntry
    {
        internal ToolCatalogEntry(RadialInkCommand command) => Command = command;

        internal RadialInkCommand Command { get; }
        public string Name => InkToolPreset.LabelFor(Command);
        public DataTemplate IconTemplate => InkToolIcon.TemplateFor(Command);
    }
}
