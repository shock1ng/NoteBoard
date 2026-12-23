using System;
using System.Collections.Generic;
using System.Globalization;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    public enum InkDockEdge { Left, Right, Top, Bottom }

    public sealed class InkDockChangedEventArgs : EventArgs
    {
        public InkDockChangedEventArgs(InkDockEdge edge) => Edge = edge;

        public InkDockEdge Edge { get; }
    }

    public sealed partial class FloatingInkToolbar : UserControl
    {
        private InkDockEdge edge = InkDockEdge.Left;
        private RadialInkCommand? selectedTool = RadialInkCommand.Pen;
        private readonly Dictionary<string, PresetTile> presetTiles = new Dictionary<string, PresetTile>(StringComparer.Ordinal);
        private string activePresetId;
        private bool toolsEnabled;
        private readonly Brush toolForeground;
        private readonly Brush selectedForeground;
        private readonly InkToolIcon eraserIcon;
        private InkToolPreset eraserPreset;

        public FloatingInkToolbar()
        {
            InitializeComponent();
            toolForeground = (Brush)Resources["InkDockText"];
            selectedForeground = (Brush)Resources["InkDockSelectedText"];
            eraserIcon = new InkToolIcon(32, 19);
            EraserButton.Content = eraserIcon;
            UpdateDock();
            SetState(selectedTool, false, false, false);
        }

        public event EventHandler<InkDockChangedEventArgs> DockChanged;
        public event EventHandler<RadialInkCommandEventArgs> CommandInvoked;

        public InkDockEdge Edge
        {
            get => edge;
            set
            {
                if (edge != value)
                {
                    edge = value;
                    UpdateDock();
                }
            }
        }

        public void SetState(RadialInkCommand? selectedTool, bool enabled, bool canUndo = false, bool canRedo = false)
        {
            toolsEnabled = enabled;
            SetSelectedTool(selectedTool);
            PanButton.IsEnabled = EraserButton.IsEnabled = TextButton.IsEnabled = enabled;
            AddToolButton.IsEnabled = enabled;
            RefreshPresetState();
        }

        public void SetTools(IReadOnlyList<InkToolPreset> tools, string activeId)
        {
            activePresetId = activeId;
            var children = PresetRail.Children;
            eraserPreset = null;
            int index = 0;
            foreach (var preset in tools)
            {
                if (preset.Command == RadialInkCommand.Eraser)
                {
                    eraserPreset = preset;
                    continue;
                }
                if (!presetTiles.TryGetValue(preset.Id, out var tile))
                {
                    tile = CreatePresetTile();
                    presetTiles.Add(preset.Id, tile);
                }

                tile.Update(preset);
                if (index >= children.Count || !ReferenceEquals(children[index], tile.Button))
                {
                    int previous = children.IndexOf(tile.Button);
                    if (previous >= 0)
                    {
                        children.RemoveAt(previous);
                    }
                    children.Insert(index, tile.Button);
                }
                index++;
            }
            for (int last = children.Count - 1; last >= index; last--)
            {
                var removed = (ToggleButton)children[last];
                presetTiles.Remove(((PresetTile)removed.Tag).Preset.Id);
                children.RemoveAt(last);
            }

            PresetRail.Visibility = index == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateEraserIcon();
            RefreshPresetState();
        }

        private PresetTile CreatePresetTile()
        {
            var tile = new PresetTile((Style)Resources["InkDockToggle"]);
            tile.Button.Click += Preset_Click;
            return tile;
        }

        private void RefreshPresetState()
        {
            bool commonTool = selectedTool == RadialInkCommand.Pan || selectedTool == RadialInkCommand.Eraser ||
                selectedTool == RadialInkCommand.Text;
            foreach (var tile in presetTiles.Values)
            {
                tile.Button.IsEnabled = toolsEnabled;
                bool selected = !commonTool && tile.Preset.Id == activePresetId;
                tile.SetSelected(selected, selected ? selectedForeground : toolForeground);
            }
        }

        private void SetSelectedTool(RadialInkCommand? command)
        {
            selectedTool = command;
            PanButton.IsChecked = command == RadialInkCommand.Pan;
            TextButton.IsChecked = command == RadialInkCommand.Text;
            EraserButton.IsChecked = command == RadialInkCommand.Eraser;
            PanButton.Foreground = PanButton.IsChecked == true ? selectedForeground : toolForeground;
            EraserButton.Foreground = EraserButton.IsChecked == true ? selectedForeground : toolForeground;
            UpdateEraserIcon();
        }

        private void UpdateEraserIcon()
        {
            eraserIcon.Set(RadialInkCommand.Eraser, eraserPreset, EraserButton.Foreground);
            string label = eraserPreset == null ? "橡皮擦" : InkToolIcon.Label(eraserPreset);
            AutomationProperties.SetName(EraserButton, label);
            ToolTipService.SetToolTip(EraserButton, label);
        }

        private void Tool_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ButtonBase button && Enum.TryParse(button.Tag as string, out RadialInkCommand command))
            {
                if (button is ToggleButton)
                {
                    SetSelectedTool(command);
                    RefreshPresetState();
                }
                CommandInvoked?.Invoke(this, new RadialInkCommandEventArgs(command, button));
            }
        }

        private void Preset_Click(object sender, RoutedEventArgs e)
        {
            var button = (ToggleButton)sender;
            var preset = ((PresetTile)button.Tag).Preset;
            activePresetId = preset.Id;
            SetSelectedTool(preset.Command);
            RefreshPresetState();
            CommandInvoked?.Invoke(this, new RadialInkCommandEventArgs(preset.Command, button, presetId: preset.Id));
        }

        private void Dock_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleMenuFlyoutItem item && Enum.TryParse(item.Tag as string, out InkDockEdge next))
            {
                if (Edge == next)
                {
                    item.IsChecked = true;
                    return;
                }

                Edge = next;
                DockChanged?.Invoke(this, new InkDockChangedEventArgs(next));
            }
        }

        private void UpdateDock()
        {
            bool horizontal = edge == InkDockEdge.Top || edge == InkDockEdge.Bottom;
            Rail.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
            PresetRail.Orientation = Rail.Orientation;
            Grid.SetRow(RailScroller, horizontal ? 0 : 1);
            Grid.SetColumn(RailScroller, horizontal ? 1 : 0);
            Grid.SetRowSpan(RailScroller, horizontal ? 2 : 1);
            Grid.SetColumnSpan(RailScroller, horizontal ? 1 : 2);
            Rail.HorizontalAlignment = horizontal ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            AddToolButton.Width = horizontal ? 102 : 48;
            AddToolButton.Height = horizontal ? 42 : 48;
            AddToolButton.Margin = horizontal ? new Thickness(0, 0, 4, 0) : new Thickness(0, 0, 0, 4);
            AddToolContent.Orientation = Rail.Orientation;
            AddToolContent.Spacing = horizontal ? 6 : 2;
            AddToolLabel.FontSize = horizontal ? 13 : 11;
            RailScroller.HorizontalScrollMode = horizontal ? ScrollMode.Enabled : ScrollMode.Disabled;
            RailScroller.VerticalScrollMode = horizontal ? ScrollMode.Disabled : ScrollMode.Enabled;
            RailScroller.HorizontalScrollBarVisibility = horizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            RailScroller.VerticalScrollBarVisibility = horizontal ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            RailScroller.ChangeView(0, 0, null, true);
            SetDivider(SettingsRule, horizontal);

            LeftDockItem.IsChecked = edge == InkDockEdge.Left;
            RightDockItem.IsChecked = edge == InkDockEdge.Right;
            TopDockItem.IsChecked = edge == InkDockEdge.Top;
            BottomDockItem.IsChecked = edge == InkDockEdge.Bottom;
            DockRotation.Angle = edge == InkDockEdge.Top ? 180 : 0;
            switch (edge)
            {
                case InkDockEdge.Right:
                    DockMenu.Placement = FlyoutPlacementMode.Left;
                    DockGlyph.Symbol = Symbol.DockRight;
                    break;
                case InkDockEdge.Top:
                    DockMenu.Placement = FlyoutPlacementMode.Bottom;
                    DockGlyph.Symbol = Symbol.DockBottom;
                    break;
                case InkDockEdge.Bottom:
                    DockMenu.Placement = FlyoutPlacementMode.Top;
                    DockGlyph.Symbol = Symbol.DockBottom;
                    break;
                default:
                    DockMenu.Placement = FlyoutPlacementMode.Right;
                    DockGlyph.Symbol = Symbol.DockLeft;
                    break;
            }
        }

        private static void SetDivider(Border divider, bool horizontal)
        {
            divider.Width = horizontal ? 1 : 24;
            divider.Height = horizontal ? 24 : 1;
            divider.Margin = horizontal ? new Thickness(2, 0, 2, 0) : new Thickness(0, 2, 0, 2);
        }

        private sealed class PresetTile
        {
            private readonly InkToolIcon icon = new InkToolIcon(32, 19);
            private string label;

            public PresetTile(Style buttonStyle)
            {
                Button = new ToggleButton { Style = buttonStyle, Content = icon, Tag = this };
            }

            public ToggleButton Button { get; }
            public InkToolPreset Preset { get; private set; }

            public void SetSelected(bool selected, Brush foreground)
            {
                Button.IsChecked = selected;
                icon.Set(Preset.Command, Preset, foreground);
            }

            public void Update(InkToolPreset preset)
            {
                Preset = preset;
                string nextLabel = InkToolIcon.Label(preset);
                if (label != nextLabel)
                {
                    label = nextLabel;
                    AutomationProperties.SetName(Button, label);
                    ToolTipService.SetToolTip(Button, label);
                }
            }

        }
    }

    internal sealed class InkToolIcon : Grid
    {
        private static readonly FontFamily Mdl2 = new FontFamily("Segoe MDL2 Assets");
        private static readonly FontFamily Symbols = new FontFamily("Segoe UI Symbol");
        private readonly SolidColorBrush colorBrush = new SolidColorBrush();
        private readonly FontIcon glyph;
        private readonly TextBlock badge;
        private RadialInkCommand? displayedCommand;

        internal InkToolIcon(double side, double glyphSize)
        {
            Width = Height = side;
            IsHitTestVisible = false;
            AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(11) });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            glyph = new FontIcon { FontSize = glyphSize, Foreground = colorBrush };
            badge = new TextBlock
            {
                FontSize = 10,
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                LineHeight = 11,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top
            };
            Children.Add(glyph);
            Children.Add(badge);
        }

        internal void Set(RadialInkCommand command, InkToolPreset preset, Brush badgeBrush)
        {
            if (displayedCommand != command)
            {
                SetGlyph(glyph, command);
                displayedCommand = command;
            }
            colorBrush.Color = Tint(command, preset?.Color);
            badge.Text = preset == null ? "" : FormatWidth(preset.Width);
            badge.Foreground = badgeBrush;
            SetRow(glyph, preset == null ? 0 : 1);
            SetRowSpan(glyph, preset == null ? 2 : 1);
            glyph.Margin = preset == null ? new Thickness(0) : new Thickness(0, 0, 5, 0);
        }

        internal static FontIcon MenuIcon(RadialInkCommand command, InkToolPreset preset)
        {
            var icon = new FontIcon { Foreground = new SolidColorBrush(Tint(command, preset?.Color)) };
            SetGlyph(icon, command);
            return icon;
        }

        internal static string Label(InkToolPreset preset) => $"{preset.DisplayName}（粗细 {FormatWidth(preset.Width)}）";

        private static string FormatWidth(double width) => width.ToString("0.##", CultureInfo.CurrentCulture);

        private static void SetGlyph(FontIcon icon, RadialInkCommand command)
        {
            string value = command == RadialInkCommand.Eraser ? "\uE75C" : InkToolPreset.GlyphFor(command);
            icon.FontFamily = value == "\uE62C" ? Symbols : Mdl2;
            icon.Glyph = value == "\uE62C" ? "\u2571" : value;
        }

        private static Color Tint(RadialInkCommand command, Color? presetColor)
        {
            if (command == RadialInkCommand.Eraser)
                return Color.FromArgb(255, 219, 102, 130);

            Color color = presetColor ?? InkToolPreset.DefaultColor(command);
            int peak = Math.Max(color.R, Math.Max(color.G, color.B));
            if (peak < 110)
                return Color.FromArgb(255, (byte)(color.R + 90), (byte)(color.G + 95), (byte)(color.B + 108));
            if (color.R > 230 && color.G > 170 && color.B < 100)
                return Color.FromArgb(255, 189, 132, 19);
            return Color.FromArgb(255, color.R, color.G, color.B);
        }
    }
}
