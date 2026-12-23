using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.Storage;
using Windows.System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Shapes;

namespace JohnnyboardPdf
{
    public enum RadialInkCommand
    {
        Pan, Pen, Highlighter, Laser, Line, Polyline, Arrow, Rectangle, Ellipse, Cloud, Polygon,
        Eraser, Undo, Redo, Fit, InkSettings, AddTool, Text
    }

    public sealed class RadialInkCommandEventArgs : EventArgs
    {
        public RadialInkCommand Command { get; }
        public FrameworkElement Anchor { get; }
        public RadialInkCommand? InkTool { get; }
        public string PresetId { get; }

        public RadialInkCommandEventArgs(RadialInkCommand command, FrameworkElement anchor,
            RadialInkCommand? inkTool = null, string presetId = null)
        {
            Command = command;
            Anchor = anchor;
            InkTool = inkTool;
            PresetId = presetId;
        }
    }

    public sealed class InkToolStyleChangedEventArgs : EventArgs
    {
        public string PresetId { get; }
        public RadialInkCommand Command { get; }
        public Color Color { get; }
        public double Width { get; }
        public double Opacity { get; }

        internal InkToolStyleChangedEventArgs(InkToolPreset preset, Color color, double width, double opacity)
        {
            PresetId = preset.Id;
            Command = preset.Command;
            Color = color;
            Width = width;
            Opacity = opacity;
        }
    }

    public sealed partial class RadialInkMenu : Canvas
    {
        private const double Radius = 25;
        private const double Edge = 8;
        private const double WheelDiameter = 274;
        // The Viewbox scales the 304-unit face down to WheelDiameter; all layer
        // geometry (tools, chevrons, sectors, rings) lives in 304-space.
        private const double FaceSize = 304;
        private const double WheelCenter = FaceSize / 2;
        private const double MinimumWheelDiameter = 203;
        private const double ToolRadius = 76;
        private const double ChevronRadius = 131;
        // Leave equal clearance from the two 2-unit strokes (r116-118 and r144-146).
        private const double SectorTickInner = 120;
        private const double SectorTickOuter = 142;
        private const double SectorHoverInner = 30;
        private const double SectorHoverOuter = 118;
        // Palette hover is a short same-color tongue tucked under the chip's inner edge.
        private const double PaletteHoverInner = 53;
        private const double PaletteHoverOuter = 70.5;
        private const double GaugeHoverSpan = 18;
        private const byte SectorHoverAlpha = 56;
        private const byte PaletteHoverAlpha = 130;
        private const int MaxRingTools = 12;
        private const double DialStart = 108;
        private const double DialSweep = 324;
        private const double DialPadding = 8;
        private const string PositionKey = "RadialInkLauncherPosition";

        private readonly List<ToolTarget> wheelTools = new List<ToolTarget>();
        private readonly SolidColorBrush toolFace;
        private readonly SolidColorBrush outline;
        private readonly SolidColorBrush accent;
        private readonly SolidColorBrush foreground;
        private readonly CompositeTransform launcherTransform = new CompositeTransform();
        private readonly RectangleGeometry hostClip = new RectangleGeometry();
        private readonly List<InkToolPreset> presets = new List<InkToolPreset>();
        private readonly List<InkToolPreset> overflowPresets = new List<InkToolPreset>();
        private readonly HashSet<string> hiddenTools = new HashSet<string>(StringComparer.Ordinal);
        private string HiddenToolsKey => creativeMode ? "RadialHiddenCreative" : "RadialHiddenPdf";
        private readonly List<PaletteSwatch> paletteSwatches = new List<PaletteSwatch>();
        private readonly SolidColorBrush sectorHoverFill = new SolidColorBrush();
        private readonly Path styleSectorHover = new Path { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        private InkToolPreset stylePreset;
        private StylePage stylePage;
        private object sectorHoverOwner;
        private Color styleColor;
        private double styleWidth;
        private double styleOpacity;
        private double minimumWidth;
        private double maximumWidth;
        private double widthStep;
        private bool styleWidthOnly;
        private TextBlock styleValue;
        private TextBlock widthValue;
        private TextBlock opacityValue;
        private Path gaugeFill;
        private Line gaugeMarker;
        private Path gaugeInput;
        private uint? gaugePointer;
        private Thickness edgeInsets;
        private Point normalized = new Point(0.95, 0.78);
        private Point launcherCenter;
        private RadialInkCommand? selectedTool = RadialInkCommand.Pen;
        private string activePresetId;
        private bool creativeMode;
        private bool enabled;
        private bool canUndo;
        private bool canRedo;
        private bool wheelOpen;
        private Storyboard transition;
        private Storyboard tierTransition;
        private MenuFlyout compactMenu;
        private uint? pointerId;
        private Point pointerStart;
        private Point centerStart;
        private bool dragging;

        public RadialInkMenu()
        {
            InitializeComponent();
            toolFace = (SolidColorBrush)Resources["ToolFace"];
            outline = (SolidColorBrush)Resources["WheelRule"];
            accent = (SolidColorBrush)Resources["WheelAccent"];
            foreground = (SolidColorBrush)Resources["WheelText"];
            Clip = hostClip;
            Launcher.Menu = this;
            Launcher.RenderTransform = launcherTransform;
            LoadHiddenTools();
            RefreshWheelTools();
            RestorePosition();
            SizeChanged += (sender, args) =>
            {
                hostClip.Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height);
                StopTierTransition();
                if (IsClosing)
                    CollapseWheel();
                else
                    StopTransition();
                PositionControls();
            };
            Unloaded += (sender, args) => Close(false);
            KeyDown += Menu_KeyDown;
        }

        public event EventHandler<RadialInkCommandEventArgs> CommandInvoked;
        public event EventHandler<InkToolStyleChangedEventArgs> StyleChanged;

        public bool IsOpen => wheelOpen || compactMenu != null;
        public bool IsWheelExpanded => wheelOpen;

        private bool IsClosing => transition != null && !wheelOpen;

        public void SetState(RadialInkCommand? tool, bool isEnabled, bool canUndo, bool canRedo)
        {
            enabled = isEnabled;
            this.canUndo = canUndo;
            this.canRedo = canRedo;
            selectedTool = tool;
            UpdateToolStates();
            Launcher.IsEnabled = enabled;
            if (!enabled)
            {
                Close();
            }
            else
            {
                PositionControls();
            }
        }

        public void SetCreativeMode(bool creative)
        {
            if (creativeMode == creative)
                return;

            creativeMode = creative;
            LoadHiddenTools();
            RefreshWheelTools();
        }

        private void LoadHiddenTools()
        {
            hiddenTools.Clear();
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(HiddenToolsKey, out var value) &&
                value is ApplicationDataCompositeValue saved)
                hiddenTools.UnionWith(saved.Keys);
        }

        private void SetToolVisible(string id, bool visible)
        {
            bool changed = visible ? hiddenTools.Remove(id) : hiddenTools.Add(id);
            if (!changed)
                return;

            // The wheel owns its shortcuts; the toolbar still owns the underlying presets.
            var saved = new ApplicationDataCompositeValue();
            foreach (string key in hiddenTools)
                saved[key] = true;
            var settings = ApplicationData.Current.LocalSettings.Values;
            if (saved.Count == 0)
                settings.Remove(HiddenToolsKey);
            else
                settings[HiddenToolsKey] = saved;
            RefreshWheelTools(visible ? id : null);
            if (stylePage != StylePage.Tools)
                ShowStylePage(StylePage.Tools);
        }

        public void SetTools(IReadOnlyList<InkToolPreset> tools, string activeId)
        {
            presets.Clear();
            if (tools != null)
            {
                foreach (var preset in tools)
                {
                    if (preset != null)
                        presets.Add(preset);
                }
            }
            hiddenTools.RemoveWhere(id => id != nameof(RadialInkCommand.Eraser) && !presets.Exists(p => p.Id == id));
            activePresetId = activeId;
            var active = presets.Find(preset => preset.Id == activeId);
            if (active != null)
                selectedTool = active.Command;
            RefreshWheelTools();
        }

        private void RefreshWheelTools(string restoredId = null)
        {
            bool showEraser = !hiddenTools.Contains(nameof(RadialInkCommand.Eraser));
            var visible = presets.Where(preset => preset.Command != RadialInkCommand.Eraser &&
                !hiddenTools.Contains(preset.Id)).ToList();
            int available = MaxRingTools - (showEraser ? 2 : 1);
            overflowPresets.Clear();
            if (visible.Count > available)
            {
                int keepCount = available - 1;
                var selected = visible.Find(preset => preset.Id == (restoredId ?? activePresetId));
                if (selected != null && visible.IndexOf(selected) >= keepCount)
                {
                    visible.Remove(selected);
                    visible.Insert(keepCount - 1, selected);
                }
                overflowPresets.AddRange(visible.Skip(keepCount));
                visible.RemoveRange(keepCount, visible.Count - keepCount);
            }

            var tools = new List<ToolTarget>();
            foreach (var preset in visible)
                tools.Add(new ToolTarget(preset.Command, preset));
            if (showEraser)
                tools.Add(new ToolTarget(RadialInkCommand.Eraser, FindPreset(RadialInkCommand.Eraser)));
            tools.Add(new ToolTarget(RadialInkCommand.AddTool));
            if (overflowPresets.Count > 0)
                tools.Add(new ToolTarget(null));

            bool sameLayout = tools.Count == wheelTools.Count;
            for (int i = 0; sameLayout && i < tools.Count; i++)
                sameLayout = tools[i].Command == wheelTools[i].Command && tools[i].Preset?.Id == wheelTools[i].Preset?.Id;
            if (sameLayout)
            {
                for (int i = 0; i < tools.Count; i++)
                    wheelTools[i].Preset = tools[i].Preset;
            }
            else
            {
                ToolSlots.Children.Clear();
                HideSectorHover();
                wheelTools.Clear();
                wheelTools.AddRange(tools);
                for (int index = 0; index < wheelTools.Count; index++)
                    AddWheelTool(wheelTools[index], -90 + 360.0 * index / wheelTools.Count);
                RebuildSectorSpokes();
            }
            UpdateToolStates();
        }

        private void AddWheelTool(ToolTarget tool, double angle)
        {
            var button = MakeButton(42);
            tool.Button = button;
            var content = new Grid { Width = 38, Height = 38, IsHitTestVisible = false };
            tool.Icon = ToolIcon(tool);
            tool.Icon.FontSize = 19;
            content.Children.Add(tool.Icon);
            if (tool.Command == RadialInkCommand.Pan && tool.Preset == null)
            {
                // Pointer overlay at the hand's lower-right corner reads as "drag + pointer".
                var pointer = new Path
                {
                    Data = BuildPointerArrow(),
                    Width = 9,
                    Height = 11,
                    Stretch = Stretch.Uniform,
                    Fill = foreground,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 1, 1),
                    IsHitTestVisible = false
                };
                content.Children.Add(pointer);
                tool.IconArrow = pointer;
            }
            tool.Badge = new TextBlock
            {
                FontSize = 9,
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 2, 0)
            };
            content.Children.Add(tool.Badge);
            button.Content = content;
            button.Click += (sender, args) => InvokeTool(tool, button, button.FocusState);
            double radius = wheelTools.Count > 10 ? 82 : ToolRadius;
            AddAt(ToolSlots, button, Polar(radius, angle), 42, 42);
            double span = Math.Min(359.99, 360.0 / wheelTools.Count);
            AttachSectorHover(button, ToolSectorHover, angle, span);

            if (tool.Preset != null || tool.Command == RadialInkCommand.Eraser)
            {
                var arrow = MakeButton(28, true);
                tool.Settings = arrow;
                var mark = BuildChevron(angle, out Grid glyph);
                arrow.Content = glyph;
                // Hover deepens the accent on light paper and brightens it on dark faces.
                arrow.PointerEntered += (sender, args) => mark.Stroke = ChevronHoverBrush();
                arrow.PointerExited += (sender, args) => mark.Stroke = accent;
                arrow.Click += (sender, args) =>
                {
                    if (tool.Preset != null)
                        InvokeSettings(tool.Preset, arrow.FocusState);
                    else
                        ShowMenuAt(BuildToolContextFlyout(tool), arrow);
                };
                arrow.ContextFlyout = BuildToolContextFlyout(tool);
                AddAt(ToolSlots, arrow, Polar(ChevronRadius, angle), 28, 28);
                AttachSectorHover(arrow, ToolSectorHover, angle, span);
            }
        }

        private void UpdateToolStates()
        {
            ToolTarget selectedTarget = null;
            double selectedAngle = 0;
            double selectedSpan = 360.0 / Math.Max(1, wheelTools.Count);
            for (int i = 0; i < wheelTools.Count; i++)
            {
                var target = wheelTools[i];
                bool chosen = selectedTool.HasValue && target.Command == selectedTool &&
                    (target.Preset == null || target.Preset.Id == activePresetId);
                if (chosen)
                {
                    selectedTarget = target;
                    selectedAngle = -90 + 360.0 * i / wheelTools.Count;
                }
            }

            foreach (var item in wheelTools)
            {
                bool active = selectedTool.HasValue && item.Command == selectedTool &&
                    (item.Preset == null || item.Preset.Id == activePresetId);
                Brush text = active ? accent : foreground;
                item.Button.Foreground = text;
                item.Button.IsEnabled = IsToolEnabled(item.Command);
                if (item.Preset != null && item.IconColor != item.Preset.Color)
                {
                    if (item.Icon.Foreground is SolidColorBrush brush &&
                        InkToolIcon.MenuIcon(item.Command.Value, item.Preset).Foreground is SolidColorBrush color)
                        brush.Color = color.Color;
                    item.IconColor = item.Preset.Color;
                }
                else if (item.Preset == null && item.Command != RadialInkCommand.Eraser)
                {
                    item.Icon.Foreground = text;
                    if (item.IconArrow != null)
                        item.IconArrow.Fill = text;
                }
                item.Badge.Text = item.Preset == null ? "" : FormatWidth(item.Preset.Width);
                item.Badge.Foreground = text;
                SetToolLabel(item.Button, ToolLabel(item.Command, item.Preset));
                if (item.Settings != null)
                {
                    item.Settings.IsEnabled = enabled;
                    SetToolLabel(item.Settings, (item.Preset?.DisplayName ?? ToolLabel(item.Command, null)) + "设置");
                    if (item.Settings.Content is Grid glyphHost &&
                        glyphHost.Children.Count > 0 &&
                        glyphHost.Children[0] is Canvas glyphCanvas &&
                        glyphCanvas.Children.Count > 0 &&
                        glyphCanvas.Children[0] is Polyline chevron)
                        chevron.Stroke = accent;
                }
            }

            // The chosen tool owns a persistent wedge, the same visual language as the hover cue.
            if (selectedTarget != null)
            {
                Color source = accent.Color;
                SelectedSector.Fill = new SolidColorBrush(Color.FromArgb(SectorHoverAlpha, source.R, source.G, source.B));
                SelectedSector.Data = SectorGeometry(SectorHoverInner, SectorHoverOuter,
                    selectedAngle - selectedSpan / 2, selectedAngle + selectedSpan / 2);
                SelectedSector.Visibility = Visibility.Visible;
            }
            else
            {
                SelectedSector.Visibility = Visibility.Collapsed;
            }
        }

        private InkToolPreset FindPreset(RadialInkCommand command) =>
            presets.Find(preset => preset.Command == command && preset.Id == activePresetId) ??
            presets.Find(preset => preset.Command == command);

        private bool IsToolEnabled(RadialInkCommand? command) =>
            enabled && (command != RadialInkCommand.Undo || canUndo) && (command != RadialInkCommand.Redo || canRedo);

        private string ToolLabel(RadialInkCommand? command, InkToolPreset preset)
        {
            if (preset != null)
                return InkToolIcon.Label(preset);
            switch (command)
            {
                case RadialInkCommand.Eraser: return "橡皮擦";
                case RadialInkCommand.Fit: return creativeMode ? "返回画布起点" : "适应页面";
                case RadialInkCommand.Redo: return "重做";
                case RadialInkCommand.Undo: return "撤销";
                case RadialInkCommand.Pan: return creativeMode ? "平移画布" : "移动页面";
                case RadialInkCommand.AddTool: return "添加工具";
                default: return "更多工具";
            }
        }

        private FontIcon ToolIcon(ToolTarget tool)
        {
            if (tool.Preset != null || tool.Command == RadialInkCommand.Eraser)
                return InkToolIcon.MenuIcon(tool.Command.Value, tool.Preset);
            switch (tool.Command)
            {
                case RadialInkCommand.Pan:
                    return new FontIcon { FontFamily = new FontFamily("Segoe UI Symbol"), Glyph = "\u270B", Foreground = foreground };
                case RadialInkCommand.Fit: return Icon("\uE740", 19, foreground);
                case RadialInkCommand.Undo: return Icon("\uE7A7", 19, foreground);
                case RadialInkCommand.Redo: return Icon("\uE7A6", 19, foreground);
                case RadialInkCommand.AddTool: return Icon("\uE710", 19, foreground);
                default: return Icon("\uE712", 19, foreground);
            }
        }

        private Button MakeButton(double diameter, bool arrow = false) =>
            new Button { Style = (Style)Resources[arrow ? "ChevronButton" : "ToolButton"], Width = diameter, Height = diameter };

        private static FontIcon Icon(string glyph, double size, Brush color) =>
            new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph, FontSize = size, Foreground = color };

        private Brush ChevronHoverBrush()
        {
            Color source = accent.Color;
            Color face = ((SolidColorBrush)Resources["WheelFace"]).Color;
            bool lightFace = 299 * face.R + 587 * face.G + 114 * face.B >= 137000;
            int shift = lightFace ? -45 : 55;
            return new SolidColorBrush(Color.FromArgb(255,
                (byte)Math.Max(0, Math.Min(255, source.R + shift)),
                (byte)Math.Max(0, Math.Min(255, source.G + shift)),
                (byte)Math.Max(0, Math.Min(255, source.B + shift))));
        }

        // Bold stroked chevron pointing outward once rotated to its sector angle.
        private Polyline BuildChevron(double angle, out Grid host)
        {
            var mark = new Polyline
            {
                Points = new PointCollection { new Point(-2.4, -4.8), new Point(2.4, 0), new Point(-2.4, 4.8) },
                Stroke = accent,
                StrokeThickness = 2.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false
            };
            var canvas = new Canvas
            {
                Width = 0,
                Height = 0,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            canvas.Children.Add(mark);
            var grid = new Grid
            {
                Width = 28,
                Height = 28,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = angle }
            };
            grid.Children.Add(canvas);
            host = grid;
            return mark;
        }

        private static Geometry BuildPointerArrow()
        {
            var figure = new PathFigure { StartPoint = new Point(0, 0), IsClosed = true };
            figure.Segments.Add(new LineSegment { Point = new Point(0, 15) });
            figure.Segments.Add(new LineSegment { Point = new Point(4.2, 11.6) });
            figure.Segments.Add(new LineSegment { Point = new Point(7, 17.6) });
            figure.Segments.Add(new LineSegment { Point = new Point(9.8, 16.3) });
            figure.Segments.Add(new LineSegment { Point = new Point(7, 10.6) });
            figure.Segments.Add(new LineSegment { Point = new Point(12.4, 10.6) });
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            return geometry;
        }

        private void RebuildSectorSpokes()
        {
            GroupSpokes.Children.Clear();
            int count = wheelTools.Count;
            if (count < 2)
                return;
            // One tick at every sector boundary, kept inside the ring band so the tool area stays clean.
            for (int i = 0; i < count; i++)
            {
                double angle = -90 + 360.0 * (i + 0.5) / count;
                var tick = new Line
                {
                    Stroke = outline,
                    StrokeThickness = 1.5,
                    Opacity = 0.6,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
                SetLine(tick, Polar(SectorTickInner, angle), Polar(SectorTickOuter, angle));
                GroupSpokes.Children.Add(tick);
            }
        }

        private void AttachSectorHover(FrameworkElement item, Path hover, double angle, double span)
        {
            item.PointerEntered += (sender, args) =>
            {
                sectorHoverOwner = item;
                ShowSectorHover(hover, angle, span);
            };
            item.PointerExited += (sender, args) =>
            {
                // Overlapping siblings can report exit after the next enter, so only the owner clears it.
                if (ReferenceEquals(sectorHoverOwner, item))
                    HideSectorHover();
            };
        }

        private void AttachPaletteHover(FrameworkElement item, double angle, double span, Color color)
        {
            item.PointerEntered += (sender, args) =>
            {
                sectorHoverOwner = item;
                ShowSectorHover(styleSectorHover, angle, span, color, PaletteHoverInner, PaletteHoverOuter, PaletteHoverAlpha);
            };
            item.PointerExited += (sender, args) =>
            {
                if (ReferenceEquals(sectorHoverOwner, item))
                    HideSectorHover();
            };
        }

        private void AttachGatewayHover(FrameworkElement item, double angle, double span)
        {
            item.PointerEntered += (sender, args) =>
            {
                sectorHoverOwner = item;
                Color face = toolFace.Color;
                ShowSectorHover(styleSectorHover, angle, span, face, PaletteHoverInner, PaletteHoverOuter, 235);
            };
            item.PointerExited += (sender, args) =>
            {
                if (ReferenceEquals(sectorHoverOwner, item))
                    HideSectorHover();
            };
        }

        private void ShowSectorHover(Path hover, double angle, double span)
        {
            // The theme recolors WheelAccent in place, so derive the wash per hover instead of caching it.
            Color source = accent.Color;
            sectorHoverFill.Color = Color.FromArgb(SectorHoverAlpha, source.R, source.G, source.B);
            hover.Fill = sectorHoverFill;
            hover.Data = SectorGeometry(SectorHoverInner, SectorHoverOuter, angle - span / 2, angle + span / 2);
            hover.Visibility = Visibility.Visible;
        }

        private void ShowSectorHover(Path hover, double angle, double span, Color color, double inside, double outside, byte alpha)
        {
            sectorHoverFill.Color = Color.FromArgb(alpha, color.R, color.G, color.B);
            hover.Fill = sectorHoverFill;
            hover.Data = SectorGeometry(inside, outside, angle - span / 2 + 0.9, angle + span / 2 - 0.9);
            hover.Visibility = Visibility.Visible;
        }

        private void HideSectorHover()
        {
            sectorHoverOwner = null;
            ToolSectorHover.Visibility = Visibility.Collapsed;
            styleSectorHover.Visibility = Visibility.Collapsed;
        }

        private void UpdateGaugeHover(Point point)
        {
            double deltaX = point.X - WheelCenter;
            double deltaY = point.Y - WheelCenter;
            double angle = DialAngle(point);
            if (deltaX * deltaX + deltaY * deltaY < 50 * 50 || angle > DialSweep)
            {
                styleSectorHover.Visibility = Visibility.Collapsed;
                return;
            }

            double half = GaugeHoverSpan / 2;
            double center = Clamp(DialStart + angle, DialStart + half, DialStart + DialSweep - half);
            ShowSectorHover(styleSectorHover, center, GaugeHoverSpan);
        }

        private static double DialAngle(Point point) =>
            (Math.Atan2(point.Y - WheelCenter, point.X - WheelCenter) * 180 / Math.PI - DialStart + 720) % 360;

        private static Point Polar(double radius, double degrees)
        {
            double radians = degrees * Math.PI / 180;
            return new Point(WheelCenter + radius * Math.Cos(radians), WheelCenter + radius * Math.Sin(radians));
        }

        private static void AddAt(Canvas layer, FrameworkElement item, Point center, double width, double height)
        {
            item.Width = width;
            item.Height = height;
            SetLeft(item, center.X - width / 2);
            SetTop(item, center.Y - height / 2);
            layer.Children.Add(item);
        }

        private static void SetToolLabel(FrameworkElement button, string name)
        {
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
        }

        public void SetEdgeInsets(Thickness insets)
        {
            if (edgeInsets.Left != insets.Left || edgeInsets.Right != insets.Right ||
                edgeInsets.Top != insets.Top || edgeInsets.Bottom != insets.Bottom)
            {
                edgeInsets = insets;
                Close(false);
            }
        }

        public void Close() => Close(true);

        private void Close(bool animate)
        {
            if (compactMenu != null)
            {
                var menu = compactMenu;
                compactMenu = null;
                menu.Hide();
            }

            if (animate && enabled && Wheel.Visibility == Visibility.Visible)
            {
                if (IsClosing)
                    return;

                if (wheelOpen)
                {
                    wheelOpen = false;
                    Wheel.IsHitTestVisible = false;
                    StopTierTransition();
                    HideSectorHover();
                    ReleaseGaugeCapture();
                    UpdateLauncherIcon();
                    AnimateTransition(Wheel.Opacity, WheelTransform.ScaleX, WheelTransform.Rotation,
                        GetVisualLauncherCenter(), GetRestingCenter(GetAvailableArea()));
                    return;
                }
            }

            CollapseWheel();
            PositionControls();
        }

        private void Launcher_Click(object sender, RoutedEventArgs e) => Toggle();

        private void Toggle()
        {
            if (!enabled)
            {
                return;
            }

            if (IsOpen)
            {
                BackOrClose();
                return;
            }

            if (GetDiameter(GetAvailableArea()) < MinimumWheelDiameter)
            {
                Close(false);
                ShowCompactMenu();
                return;
            }

            Point previousCenter = GetVisualLauncherCenter();
            double opacity = IsClosing ? Wheel.Opacity : 0;
            double scale = IsClosing ? WheelTransform.ScaleX : 2 * Radius / GetDiameter(GetAvailableArea());
            double rotation = IsClosing ? WheelTransform.Rotation : -18;
            StopTransition();
            wheelOpen = true;
            Wheel.Visibility = Visibility.Visible;
            Wheel.IsHitTestVisible = true;
            UpdateLauncherIcon();
            PositionControls();
            if (wheelOpen)
            {
                AnimateTransition(opacity, scale, rotation, previousCenter, launcherCenter);
            }

            if (Launcher.FocusState == FocusState.Keyboard)
            {
                wheelTools.FirstOrDefault(item => item.Button.IsEnabled)?.Button.Focus(FocusState.Keyboard);
            }
        }

        private void InvokeTool(ToolTarget tool, FrameworkElement anchor, FocusState focus)
        {
            if (!tool.Command.HasValue)
            {
                ShowPresetOverflow(anchor);
                return;
            }

            if (tool.Command == RadialInkCommand.AddTool)
            {
                ShowAddTools(anchor);
                return;
            }

            var command = tool.Command.Value;
            if (command == RadialInkCommand.Pan || command == RadialInkCommand.Eraser || tool.Preset != null)
            {
                activePresetId = tool.Preset?.Id;
                selectedTool = command;
                UpdateToolStates();
            }
            else
            {
                Close();
                if (focus == FocusState.Keyboard)
                    Launcher.Focus(FocusState.Keyboard);
            }
            CommandInvoked?.Invoke(this, new RadialInkCommandEventArgs(command, Launcher, presetId: tool.Preset?.Id));
        }

        private void ShowAddTools(FrameworkElement anchor)
        {
            if (hiddenTools.Count == 0)
            {
                CommandInvoked?.Invoke(this, new RadialInkCommandEventArgs(RadialInkCommand.AddTool, anchor));
                return;
            }

            var menu = new MenuFlyout();
            foreach (string id in hiddenTools)
            {
                var preset = presets.Find(p => p.Id == id);
                var command = preset?.Command ?? RadialInkCommand.Eraser;
                var restore = new MenuFlyoutItem
                {
                    Text = "添加 " + ToolLabel(command, preset),
                    Icon = InkToolIcon.MenuIcon(command, preset)
                };
                restore.Click += (sender, args) => SetToolVisible(id, true);
                menu.Items.Add(restore);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            var create = new MenuFlyoutItem { Text = "新建画笔", Icon = new SymbolIcon(Symbol.Add) };
            create.Click += (sender, args) =>
                CommandInvoked?.Invoke(this, new RadialInkCommandEventArgs(RadialInkCommand.AddTool, anchor));
            menu.Items.Add(create);
            ShowMenuAt(menu, anchor);
        }

        private void InvokeSettings(InkToolPreset preset, FocusState focus)
        {
            if (preset == null)
                return;
            CommandInvoked?.Invoke(this,
                new RadialInkCommandEventArgs(RadialInkCommand.InkSettings, Launcher, preset.Command, preset.Id));
            if (wheelOpen && focus == FocusState.Keyboard)
                Launcher.Focus(FocusState.Keyboard);
        }

        public bool OpenStyle(InkToolPreset preset, double minWidth = 1, double maxWidth = 28,
            double widthStep = 1, bool widthOnly = false)
        {
            if (!wheelOpen || preset == null || maxWidth <= minWidth || !(widthStep > 0))
                return false;

            stylePreset = preset;
            styleColor = preset.Color;
            styleWidth = preset.Width;
            styleOpacity = preset.Opacity;
            minimumWidth = minWidth;
            maximumWidth = maxWidth;
            this.widthStep = widthStep;
            styleWidthOnly = widthOnly;
            ShowStylePage(StylePage.Palette);
            return true;
        }

        private void BackOrClose()
        {
            if (!wheelOpen || stylePage == StylePage.Tools)
            {
                Close();
                return;
            }

            ShowStylePage(stylePage == StylePage.Palette ? StylePage.Tools : StylePage.Palette);
        }

        public bool TryHandleEscape()
        {
            if (!IsOpen)
                return false;

            BackOrClose();
            if (Launcher.Visibility == Visibility.Visible)
                Launcher.Focus(FocusState.Keyboard);
            return true;
        }

        private void ShowStylePage(StylePage page, bool animate = true)
        {
            StylePage previous = stylePage;
            StopTierTransition();
            ReleaseGaugeCapture();
            gaugeInput = null;
            paletteSwatches.Clear();
            StyleLayer.Children.Clear();
            HideSectorHover();
            // Rebuilt pages clear the layer, so re-seat the wash beneath the slices and labels.
            StyleLayer.Children.Add(styleSectorHover);
            styleValue = widthValue = opacityValue = null;
            gaugeFill = null;
            gaugeMarker = null;
            stylePage = page;
            ToolLayer.Visibility = page == StylePage.Tools ? Visibility.Visible : Visibility.Collapsed;
            StyleLayer.Visibility = page == StylePage.Tools ? Visibility.Collapsed : Visibility.Visible;
            switch (page)
            {
                case StylePage.Palette:
                    double span = styleWidthOnly ? CreateEraserSizes() : CreatePalette();
                    widthValue = AddStyleGateway("粗细", 90 - (styleWidthOnly ? 1 : 2) * span, span, StylePage.Width);
                    if (!styleWidthOnly)
                        opacityValue = AddStyleGateway("不透明度", 90 - span, span, StylePage.Opacity);
                    AddDeleteSector(span);
                    AddHubText(stylePreset.DisplayName, WheelCenter - 48, 12);
                    break;
                case StylePage.Width:
                case StylePage.Opacity:
                    CreateGauge();
                    break;
                default:
                    stylePreset = null;
                    break;
            }

            UpdateStyleValues();
            UpdateLauncherIcon();
            if (animate && previous != page && wheelOpen)
                AnimateTierTransition((int)page > (int)previous);
        }

        private void ReleaseGaugeCapture()
        {
            gaugePointer = null;
            gaugeInput?.ReleasePointerCaptures();
        }

        private void StopTierTransition()
        {
            var animation = tierTransition;
            tierTransition = null;
            animation?.Stop();
            // Interrupted navigation can leave either layer partway through its entrance.
            ToolLayerTransform.ScaleX = 1;
            ToolLayerTransform.ScaleY = 1;
            ToolLayerTransform.Rotation = 0;
            StyleLayerTransform.ScaleX = 1;
            StyleLayerTransform.ScaleY = 1;
            StyleLayerTransform.Rotation = 0;
            ToolLayer.Opacity = 1;
            StyleLayer.Opacity = 1;
        }

        private void AnimateTierTransition(bool forward)
        {
            bool tools = stylePage == StylePage.Tools;
            var layer = tools ? ToolLayer : StyleLayer;
            var transform = tools ? ToolLayerTransform : StyleLayerTransform;
            var animation = new Storyboard();
            const double duration = 0.22;
            double scale = forward ? 0.82 : 0.88;
            Animate(animation, layer, "Opacity", 0, 1, duration);
            Animate(animation, transform, "ScaleX", scale, 1, duration);
            Animate(animation, transform, "ScaleY", scale, 1, duration);
            Animate(animation, transform, "Rotation", forward ? -12 : 12, 0, duration);
            animation.Completed += (sender, args) =>
            {
                if (tierTransition == animation)
                    StopTierTransition();
            };
            tierTransition = animation;
            animation.Begin();
        }

        private double CreatePalette()
        {
            var colors = new List<ColorChoice>
            {
                new ColorChoice("蓝色", 20, 106, 196), new ColorChoice("紫色", 139, 86, 210),
                new ColorChoice("红色", 197, 50, 74), new ColorChoice("橙色", 238, 140, 57),
                new ColorChoice("黄色", 255, 201, 40), new ColorChoice("绿色", 0, 132, 111),
                new ColorChoice("黑色", 32, 38, 45), new ColorChoice("白色", 255, 255, 255)
            };
            if (!colors.Exists(choice => choice.Color == styleColor))
                colors.Add(new ColorChoice("当前自定义颜色", styleColor.R, styleColor.G, styleColor.B));

            double span = 360.0 / (colors.Count + 3);
            for (int i = 0; i < colors.Count; i++)
            {
                var choice = colors[i];
                double angle = 90 + (i + 1) * span;
                var slice = MakeSector(69, 143, angle - span / 2 + 0.9, angle + span / 2 - 0.9,
                    new SolidColorBrush(choice.Color));
                AttachPaletteHover(slice, angle, span, choice.Color);
                slice.Tapped += (sender, args) =>
                {
                    SelectColor(choice.Color);
                    args.Handled = true;
                };
                StyleLayer.Children.Add(slice);
                var button = MakeButton(27);
                button.Background = new SolidColorBrush(Colors.Transparent);
                button.BorderBrush = button.Background;
                var check = Icon("\uE73E", 14, CheckContrast(choice.Color));
                check.Visibility = Visibility.Collapsed;
                button.Content = check;
                SetToolLabel(button, choice.Name);
                button.Click += (sender, args) => SelectColor(choice.Color);
                AddAt(StyleLayer, button, Polar(105, angle), 27, 27);
                AttachPaletteHover(button, angle, span, choice.Color);
                paletteSwatches.Add(new PaletteSwatch(choice.Color, button, check));
            }

            return span;
        }

        private double CreateEraserSizes()
        {
            double[] sizes = { 4, 8, 14, 20, 30, 40 };
            double span = 360.0 / (sizes.Length + 2);
            for (int i = 0; i < sizes.Length; i++)
            {
                double size = sizes[i];
                double angle = 90 + (i + 1) * span;
                var slice = MakeSector(69, 143, angle - span / 2 + 0.9, angle + span / 2 - 0.9, toolFace);
                slice.Tapped += (sender, args) =>
                {
                    args.Handled = true;
                    SetGaugeValue(size);
                };
                StyleLayer.Children.Add(slice);
                var button = MakeButton(44);
                var stack = new StackPanel { Spacing = 2 };
                var preview = new Grid { Width = 24, Height = 22 };
                double diameter = 3 + size * 0.45;
                preview.Children.Add(new Ellipse { Width = diameter, Height = diameter, Fill = accent });
                stack.Children.Add(preview);
                stack.Children.Add(new TextBlock { Text = FormatWidth(size), FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center, Foreground = foreground });
                button.Content = stack;
                SetToolLabel(button, "橡皮擦粗细 " + FormatWidth(size));
                button.Click += (sender, args) => SetGaugeValue(size);
                AddAt(StyleLayer, button, Polar(107, angle), 44, 44);
                AttachGatewayHover(slice, angle, span);
                AttachGatewayHover(button, angle, span);
            }
            return span;
        }

        private void AddDeleteSector(double span)
        {
            string id = stylePreset.Id;
            var ink = (SolidColorBrush)Resources["WheelDelete"];
            var slice = MakeSector(69, 143, 90 - span / 2 + 0.9, 90 + span / 2 - 0.9, ink);
            slice.Opacity = 0.13;
            slice.Tapped += (sender, args) =>
            {
                args.Handled = true;
                SetToolVisible(id, false);
            };
            StyleLayer.Children.Add(slice);
            var button = MakeButton(40);
            var stack = new StackPanel { Spacing = 3 };
            stack.Children.Add(Icon("\uE74D", 16, ink));
            stack.Children.Add(new TextBlock
            {
                Text = "删除", FontSize = 11, Foreground = ink, HorizontalAlignment = HorizontalAlignment.Center
            });
            button.Content = stack;
            SetToolLabel(button, "从圆盘删除" + stylePreset.DisplayName);
            button.Click += (sender, args) => SetToolVisible(id, false);
            AddAt(StyleLayer, button, Polar(109, 90), 40, 44);
            AttachPaletteHover(slice, 90, span, ink.Color);
            AttachPaletteHover(button, 90, span, ink.Color);
        }

        private static Color ContrastInk(Color color) =>
            299 * color.R + 587 * color.G + 114 * color.B < 137000 ? Colors.White : Color.FromArgb(255, 19, 27, 40);

        private static Brush CheckContrast(Color color) => new SolidColorBrush(ContrastInk(color));

        private TextBlock AddStyleGateway(string title, double angle, double span, StylePage page)
        {
            var slice = MakeSector(69, 143, angle - span / 2 + 0.9, angle + span / 2 - 0.9, toolFace);
            AttachGatewayHover(slice, angle, span);
            slice.Tapped += (sender, args) =>
            {
                ShowStylePage(page);
                args.Handled = true;
            };
            StyleLayer.Children.Add(slice);
            var button = MakeButton(44);
            button.Background = new SolidColorBrush(Colors.Transparent);
            button.BorderBrush = button.Background;
            var value = new TextBlock
            {
                FontSize = 11,
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = foreground
            };
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock
            {
                Text = title, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, Foreground = foreground
            });
            stack.Children.Add(value);
            button.Content = stack;
            SetToolLabel(button, title);
            button.Click += (sender, args) =>
            {
                bool keyboard = button.FocusState == FocusState.Keyboard;
                ShowStylePage(page);
                if (keyboard)
                    Launcher.Focus(FocusState.Keyboard);
            };
            AddAt(StyleLayer, button, Polar(107, angle), 44, 44);
            AttachGatewayHover(button, angle, span);
            return value;
        }

        private void CreateGauge()
        {
            var frame = MakeSector(72, 141, DialStart - DialPadding, DialStart + DialSweep + DialPadding, toolFace);
            frame.IsHitTestVisible = false;
            StyleLayer.Children.Add(frame);
            gaugeFill = MakeSector(75, 79, DialStart, DialStart + DialSweep, accent);
            gaugeFill.IsHitTestVisible = false;
            StyleLayer.Children.Add(gaugeFill);

            bool width = stylePage == StylePage.Width;
            int valueCount = width ? 1 + (int)Math.Round((maximumWidth - minimumWidth) / widthStep) : 96;
            int labelStride = Math.Max(1, (int)Math.Ceiling((valueCount - 1) / 20.0));
            int tickStride = Math.Max(1, (int)Math.Ceiling((valueCount - 1) / 37.0));
            for (int i = 0; i < valueCount; i++)
            {
                bool last = i == valueCount - 1;
                bool label = last || (i % labelStride == 0 && valueCount - 1 - i >= Math.Max(1, labelStride - 1));
                if (!label && i % tickStride != 0)
                    continue;
                double fraction = i / (double)(valueCount - 1);
                double angle = DialStart + DialSweep * fraction;
                var tick = new Line { Stroke = outline, StrokeThickness = label ? 1.5 : 1, IsHitTestVisible = false };
                SetLine(tick, Polar(label ? 127 : 130, angle), Polar(136, angle));
                StyleLayer.Children.Add(tick);
                if (label)
                {
                    double value = minimumWidth + (maximumWidth - minimumWidth) * fraction;
                    string text = width ? FormatWidth(value) : FormatWidth(5 + 95 * fraction);
                    var number = new TextBlock
                    {
                        Text = text, FontSize = 12, Foreground = foreground,
                        TextAlignment = TextAlignment.Center, IsHitTestVisible = false
                    };
                    AddAt(StyleLayer, number, Polar(108, angle), 32, 16);
                }
            }

            gaugeMarker = new Line
            {
                Stroke = accent, StrokeThickness = 3,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            };
            StyleLayer.Children.Add(gaugeMarker);
            AddHubText(width ? "粗细" : "不透明度", WheelCenter - 48, 12);
            styleValue = AddHubText("", WheelCenter + 45, 21);

            gaugeInput = MakeSector(69, 145, DialStart - DialPadding, DialStart + DialSweep + DialPadding,
                new SolidColorBrush(Colors.Transparent));
            gaugeInput.PointerPressed += Gauge_PointerPressed;
            gaugeInput.PointerMoved += Gauge_PointerMoved;
            gaugeInput.PointerReleased += Gauge_PointerReleased;
            gaugeInput.PointerCanceled += Gauge_PointerCanceled;
            gaugeInput.PointerCaptureLost += Gauge_PointerCanceled;
            gaugeInput.PointerMoved += (sender, args) => UpdateGaugeHover(args.GetCurrentPoint(StyleLayer).Position);
            gaugeInput.PointerExited += (sender, args) => HideSectorHover();
            StyleLayer.Children.Add(gaugeInput);
        }

        public void RefreshThemeColors()
        {
            // Shared theme brushes recolor most ink in place; baked brush copies need a re-tint.
            Color face = ((SolidColorBrush)Resources["WheelFace"]).Color;
            Brush paperText = new SolidColorBrush(ContrastInk(face));
            foreach (var child in StyleLayer.Children)
            {
                if (child is TextBlock label)
                    label.Foreground = paperText;
                else if (child is Button gateway)
                {
                    if (gateway.Content is TextBlock single)
                        single.Foreground = paperText;
                    else if (gateway.Content is StackPanel stack)
                    {
                        foreach (var part in stack.Children)
                        {
                            if (part is TextBlock line)
                                line.Foreground = paperText;
                        }
                    }
                }
            }

            UpdateToolStates();
        }

        private TextBlock AddHubText(string text, double y, double fontSize)
        {
            var label = new TextBlock
            {
                Text = text, FontSize = fontSize,
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = foreground, TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false
            };
            AddAt(StyleLayer, label, new Point(WheelCenter, y), 105, fontSize + 7);
            return label;
        }

        private static Path MakeSector(double inside, double outside, double start, double end, Brush fill) =>
            new Path { Data = SectorGeometry(inside, outside, start, end), Fill = fill };

        private static Geometry SectorGeometry(double inside, double outside, double start, double end)
        {
            var figure = new PathFigure { StartPoint = Polar(outside, start), IsClosed = true };
            figure.Segments.Add(new ArcSegment
            {
                Point = Polar(outside, end), Size = new Size(outside, outside),
                SweepDirection = SweepDirection.Clockwise, IsLargeArc = end - start > 180
            });
            figure.Segments.Add(new LineSegment { Point = Polar(inside, end) });
            figure.Segments.Add(new ArcSegment
            {
                Point = Polar(inside, start), Size = new Size(inside, inside),
                SweepDirection = SweepDirection.Counterclockwise, IsLargeArc = end - start > 180
            });
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            return geometry;
        }

        private static void SetLine(Line line, Point a, Point b)
        {
            line.X1 = a.X;
            line.Y1 = a.Y;
            line.X2 = b.X;
            line.Y2 = b.Y;
        }

        private void SelectColor(Color color)
        {
            if (stylePreset == null || styleColor == color)
                return;
            styleColor = color;
            PublishStyle();
        }

        private void UpdateStyleValues()
        {
            if (stylePreset == null)
                return;
            foreach (var swatch in paletteSwatches)
            {
                bool selected = swatch.Color == styleColor;
                swatch.Check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                swatch.Button.BorderBrush = selected ? foreground : swatch.Button.Background;
            }
            if (widthValue != null)
                widthValue.Text = FormatWidth(styleWidth);
            if (opacityValue != null)
                opacityValue.Text = FormatOpacity(styleOpacity);
            if (styleValue == null)
                return;
            bool width = stylePage == StylePage.Width;
            styleValue.Text = width ? FormatWidth(styleWidth) : FormatOpacity(styleOpacity);
            double fraction = width ? (styleWidth - minimumWidth) / (maximumWidth - minimumWidth) :
                (styleOpacity - 0.05) / 0.95;
            double angle = DialStart + DialSweep * Clamp(fraction, 0, 1);
            gaugeFill.Data = angle <= DialStart ? null : SectorGeometry(75, 79, DialStart, angle);
            SetLine(gaugeMarker, Polar(117, angle), Polar(139, angle));
        }

        private static string FormatWidth(double width) => width.ToString("0.##", CultureInfo.CurrentCulture);
        private static string FormatOpacity(double opacity) => FormatWidth(opacity * 100) + "%";

        private void PublishStyle()
        {
            UpdateStyleValues();
            StyleChanged?.Invoke(this, new InkToolStyleChangedEventArgs(stylePreset, styleColor, styleWidth, styleOpacity));
        }

        private void Gauge_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(StyleLayer);
            if (gaugePointer.HasValue || (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse &&
                !point.Properties.IsLeftButtonPressed) || !gaugeInput.CapturePointer(e.Pointer))
                return;
            gaugePointer = e.Pointer.PointerId;
            SetGaugePoint(point.Position);
            e.Handled = true;
        }

        private void Gauge_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (gaugePointer != e.Pointer.PointerId)
                return;
            SetGaugePoint(e.GetCurrentPoint(StyleLayer).Position);
            e.Handled = true;
        }

        private void Gauge_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (gaugePointer != e.Pointer.PointerId)
                return;
            SetGaugePoint(e.GetCurrentPoint(StyleLayer).Position);
            Gauge_PointerCanceled(sender, e);
        }

        private void Gauge_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (gaugePointer != e.Pointer.PointerId)
                return;
            gaugePointer = null;
            gaugeInput?.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }

        private void SetGaugePoint(Point point)
        {
            double deltaX = point.X - WheelCenter;
            double deltaY = point.Y - WheelCenter;
            if (deltaX * deltaX + deltaY * deltaY < 50 * 50)
                return;
            double angle = DialAngle(point);
            if (angle > DialSweep)
                angle = angle >= DialSweep + (360 - DialSweep) / 2 ? 0 : DialSweep;
            double fraction = angle / DialSweep;
            if (stylePage == StylePage.Width)
                SetGaugeValue(minimumWidth + fraction * (maximumWidth - minimumWidth));
            else if (stylePage == StylePage.Opacity)
                SetGaugeValue(5 + 95 * fraction);
        }

        private void SetGaugeValue(double value)
        {
            if (stylePreset == null)
                return;
            if (stylePage == StylePage.Width || (stylePage == StylePage.Palette && styleWidthOnly))
            {
                double width = Clamp(minimumWidth + Math.Round((value - minimumWidth) / widthStep) * widthStep,
                    minimumWidth, maximumWidth);
                if (styleWidth == width)
                    return;
                styleWidth = width;
            }
            else if (stylePage == StylePage.Opacity)
            {
                double opacity = Clamp(Math.Round(value) / 100, 0.05, 1);
                if (styleOpacity == opacity)
                    return;
                styleOpacity = opacity;
            }
            else
            {
                return;
            }
            PublishStyle();
        }

        private void Menu_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape && TryHandleEscape())
            {
                e.Handled = true;
                return;
            }
            if (!wheelOpen || (stylePage != StylePage.Width && stylePage != StylePage.Opacity))
                return;
            int direction;
            if (e.Key == VirtualKey.Right || e.Key == VirtualKey.Up)
                direction = 1;
            else if (e.Key == VirtualKey.Left || e.Key == VirtualKey.Down)
                direction = -1;
            else
                return;
            SetGaugeValue(stylePage == StylePage.Width ? styleWidth + direction * widthStep : styleOpacity * 100 + direction);
            e.Handled = true;
        }

        private void ShowCompactMenu()
        {
            var menu = new MenuFlyout();
            foreach (var tool in wheelTools)
            {
                if (tool.Command.HasValue)
                    menu.Items.Add(CreateMenuItem(tool));
            }
            foreach (var preset in overflowPresets)
                menu.Items.Add(CreateMenuItem(new ToolTarget(preset.Command, preset)));
            menu.Closed += (sender, args) =>
            {
                if (compactMenu == menu)
                {
                    compactMenu = null;
                    UpdateLauncherIcon();
                }
            };
            compactMenu = menu;
            UpdateLauncherIcon();
            ShowMenuAt(menu, Launcher);
        }

        private MenuFlyoutItemBase CreateMenuItem(ToolTarget tool)
        {
            string label = ToolLabel(tool.Command, tool.Preset);
            var item = new MenuFlyoutItem
            {
                Text = tool.Preset == null ? label : "选择工具",
                Icon = ToolIcon(tool),
                IsEnabled = IsToolEnabled(tool.Command)
            };
            item.Click += (sender, args) => InvokeTool(tool, Launcher, item.FocusState);
            if (tool.Preset == null && tool.Command != RadialInkCommand.Eraser)
                return item;
            var entry = new MenuFlyoutSubItem { Text = label, IsEnabled = enabled };
            entry.Items.Add(item);
            AddToolActions(entry.Items, tool);
            return entry;
        }

        private MenuFlyout BuildToolContextFlyout(ToolTarget tool)
        {
            var menu = new MenuFlyout();
            var select = new MenuFlyoutItem { Text = "选择工具", Icon = ToolIcon(tool) };
            select.Click += (sender, args) => InvokeTool(tool, Launcher, select.FocusState);
            menu.Items.Add(select);
            AddToolActions(menu.Items, tool);
            return menu;
        }

        private void AddToolActions(IList<MenuFlyoutItemBase> items, ToolTarget tool)
        {
            if (tool.Preset != null)
            {
                var settings = new MenuFlyoutItem { Text = "工具设置" };
                settings.Click += (sender, args) => InvokeSettings(tool.Preset, settings.FocusState);
                items.Add(settings);
            }
            var remove = new MenuFlyoutItem { Text = "从圆盘删除", Icon = new SymbolIcon(Symbol.Delete) };
            remove.Click += (sender, args) => SetToolVisible(tool.Preset?.Id ?? nameof(RadialInkCommand.Eraser), false);
            items.Add(remove);
        }

        private void ShowPresetOverflow(FrameworkElement anchor)
        {
            if (overflowPresets.Count == 0)
                return;
            var menu = new MenuFlyout();
            foreach (var preset in overflowPresets)
                menu.Items.Add(CreateMenuItem(new ToolTarget(preset.Command, preset)));
            ShowMenuAt(menu, anchor);
        }

        private static void ShowMenuAt(MenuFlyout menu, FrameworkElement anchor)
        {
            if (anchor.XamlRoot != null)
                menu.XamlRoot = anchor.XamlRoot;
            menu.ShowAt(anchor);
        }

        private void UpdateLauncherIcon()
        {
            bool back = wheelOpen && stylePage != StylePage.Tools;
            LauncherLogo.Visibility = IsOpen ? Visibility.Collapsed : Visibility.Visible;
            LauncherIcon.Visibility = IsOpen ? Visibility.Visible : Visibility.Collapsed;
            LauncherIcon.Glyph = back ? "\uE72B" : "\uE711";
            Launcher.Background = (Brush)Resources[IsOpen ? "WheelFace" : "LauncherFace"];
            string label = back ? "返回" : IsOpen ? "关闭快捷工具" : "快捷工具";
            AutomationProperties.SetName(Launcher, label);
            ToolTipService.SetToolTip(Launcher, label);
        }

        private void PositionControls()
        {
            var area = GetAvailableArea();
            bool fits = enabled && area.Width >= Radius * 2 && area.Height >= Radius * 2;
            Launcher.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
            if (!fits)
            {
                CollapseWheel();
                return;
            }

            // The close animation's translation is relative to the expanded layout.
            if (IsClosing)
            {
                return;
            }

            var center = GetRestingCenter(area);
            if (wheelOpen)
            {
                double diameter = GetDiameter(area);
                if (diameter < MinimumWheelDiameter)
                {
                    CollapseWheel();
                }
                else
                {
                    double margin = diameter / 2 + Edge;
                    center.X = Clamp(center.X, area.Left + margin, area.Right - margin);
                    center.Y = Clamp(center.Y, area.Top + margin, area.Bottom - margin);
                    Wheel.Width = Wheel.Height = diameter;
                    SetLeft(Wheel, center.X - diameter / 2);
                    SetTop(Wheel, center.Y - diameter / 2);
                }
            }

            launcherCenter = center;
            SetLeft(Launcher, center.X - Radius);
            SetTop(Launcher, center.Y - Radius);
        }

        private Point GetRestingCenter(Rect area)
        {
            var range = GetLauncherRange(area);
            return new Point(range.X + range.Width * normalized.X, range.Y + range.Height * normalized.Y);
        }

        private Point GetVisualLauncherCenter() => new Point(
            launcherCenter.X + launcherTransform.TranslateX, launcherCenter.Y + launcherTransform.TranslateY);

        private Rect GetAvailableArea()
        {
            double width = Math.Max(0, ActualWidth);
            double height = Math.Max(0, ActualHeight);
            double maxHorizontalInset = Math.Max(0, width - Radius * 2);
            double maxVerticalInset = Math.Max(0, height - Radius * 2);
            double left = Clamp(edgeInsets.Left, 0, maxHorizontalInset);
            double right = Clamp(edgeInsets.Right, 0, maxHorizontalInset - left);
            double top = Clamp(edgeInsets.Top, 0, maxVerticalInset);
            double bottom = Clamp(edgeInsets.Bottom, 0, maxVerticalInset - top);
            return new Rect(left, top, width - left - right, height - top - bottom);
        }

        private static Rect GetLauncherRange(Rect area)
        {
            double paddingX = Math.Min(Radius + Edge, area.Width / 2);
            double paddingY = Math.Min(Radius + Edge, area.Height / 2);
            return new Rect(area.X + paddingX, area.Y + paddingY,
                area.Width - paddingX * 2, area.Height - paddingY * 2);
        }

        private static double GetDiameter(Rect area) =>
            Math.Min(WheelDiameter, Math.Min(area.Width, area.Height) - Edge * 2);

        private void CollapseWheel()
        {
            HideSectorHover();
            Wheel.Visibility = Visibility.Collapsed;
            Wheel.IsHitTestVisible = false;
            wheelOpen = false;
            StopTransition();
            StopTierTransition();
            if (stylePage != StylePage.Tools)
                ShowStylePage(StylePage.Tools, false);
            else
                UpdateLauncherIcon();
        }

        private void StopTransition()
        {
            var animation = transition;
            transition = null;
            animation?.Stop();
            Wheel.Opacity = 1;
            WheelTranslate.X = 0;
            WheelTranslate.Y = 0;
            WheelTransform.ScaleX = 1;
            WheelTransform.ScaleY = 1;
            WheelTransform.Rotation = 0;
            launcherTransform.TranslateX = 0;
            launcherTransform.TranslateY = 0;
        }

        private void AnimateTransition(double opacity, double scale, double rotation, Point from, Point to)
        {
            StopTransition();
            var animation = new Storyboard();
            double seconds = wheelOpen ? 0.26 : 0.21;
            double scaleTo = wheelOpen ? 1 : 2 * Radius / Wheel.Width;
            double rotationTo = wheelOpen ? 0 : -18;
            double fromX = from.X - launcherCenter.X;
            double fromY = from.Y - launcherCenter.Y;
            double toX = to.X - launcherCenter.X;
            double toY = to.Y - launcherCenter.Y;
            Animate(animation, Wheel, "Opacity", opacity, wheelOpen ? 1 : 0, seconds,
                wheelOpen ? EasingMode.EaseOut : EasingMode.EaseIn);
            Animate(animation, WheelTransform, "ScaleX", scale, scaleTo, seconds);
            Animate(animation, WheelTransform, "ScaleY", scale, scaleTo, seconds);
            Animate(animation, WheelTransform, "Rotation", rotation, rotationTo, seconds);
            Animate(animation, WheelTranslate, "X", fromX, toX, seconds);
            Animate(animation, WheelTranslate, "Y", fromY, toY, seconds);
            Animate(animation, launcherTransform, "TranslateX", fromX, toX, seconds);
            Animate(animation, launcherTransform, "TranslateY", fromY, toY, seconds);
            animation.Completed += (sender, args) =>
            {
                if (transition != animation)
                    return;

                if (wheelOpen)
                {
                    StopTransition();
                }
                else
                {
                    CollapseWheel();
                    PositionControls();
                }
            };
            transition = animation;
            animation.Begin();
        }

        private static void Animate(Storyboard storyboard, DependencyObject target, string property,
            double from, double to, double seconds, EasingMode easing = EasingMode.EaseOut)
        {
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromSeconds(seconds)),
                EasingFunction = new CubicEase { EasingMode = easing }
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }

        internal bool StartLauncherGesture(PointerRoutedEventArgs e)
        {
            if (pointerId.HasValue)
            {
                e.Handled = true;
                return true;
            }

            var point = e.GetCurrentPoint(this);
            bool pressed = point.PointerDevice.PointerDeviceType == PointerDeviceType.Mouse
                ? point.Properties.IsLeftButtonPressed : point.IsInContact;
            if (!enabled || !pressed || !Launcher.CapturePointer(e.Pointer))
            {
                return false;
            }

            Launcher.Focus(FocusState.Pointer);
            pointerId = point.PointerId;
            pointerStart = point.Position;
            centerStart = GetVisualLauncherCenter();
            dragging = false;
            e.Handled = true;
            return true;
        }

        internal bool MoveLauncherGesture(PointerRoutedEventArgs e)
        {
            if (pointerId != e.Pointer.PointerId)
            {
                return false;
            }

            var point = e.GetCurrentPoint(this);
            double dx = point.Position.X - pointerStart.X;
            double dy = point.Position.Y - pointerStart.Y;
            double threshold = point.PointerDevice.PointerDeviceType == PointerDeviceType.Touch ? 9 : 6;
            if (!dragging && dx * dx + dy * dy >= threshold * threshold)
            {
                dragging = true;
                Close(false);
            }

            if (dragging)
            {
                var range = GetLauncherRange(GetAvailableArea());
                if (range.Width > 0)
                {
                    normalized.X = Clamp((centerStart.X + dx - range.X) / range.Width, 0, 1);
                }

                if (range.Height > 0)
                {
                    normalized.Y = Clamp((centerStart.Y + dy - range.Y) / range.Height, 0, 1);
                }

                PositionControls();
            }

            e.Handled = true;
            return true;
        }

        internal bool EndLauncherGesture(PointerRoutedEventArgs e, bool activate)
        {
            if (pointerId != e.Pointer.PointerId)
            {
                return false;
            }

            if (activate)
            {
                MoveLauncherGesture(e);
            }

            pointerId = null;
            Launcher.ReleasePointerCapture(e.Pointer);
            if (dragging)
            {
                SavePosition();
            }
            else if (activate)
            {
                Toggle();
            }

            dragging = false;
            e.Handled = true;
            return true;
        }

        private void RestorePosition()
        {
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(PositionKey, out object value) &&
                value is ApplicationDataCompositeValue position &&
                position.TryGetValue("X", out object x) && x is double left && !double.IsNaN(left) &&
                position.TryGetValue("Y", out object y) && y is double top && !double.IsNaN(top))
            {
                normalized = new Point(Clamp(left, 0, 1), Clamp(top, 0, 1));
            }
        }

        private void SavePosition()
        {
            ApplicationData.Current.LocalSettings.Values[PositionKey] = new ApplicationDataCompositeValue
            {
                { "X", normalized.X },
                { "Y", normalized.Y }
            };
        }

        private static double Clamp(double value, double low, double high) =>
            Math.Max(low, Math.Min(high, value));

        private enum StylePage { Tools, Palette, Width, Opacity }

        private sealed class ToolTarget
        {
            internal RadialInkCommand? Command { get; }
            internal InkToolPreset Preset { get; set; }
            internal Button Button { get; set; }
            internal FontIcon Icon { get; set; }
            internal Path IconArrow { get; set; }
            internal TextBlock Badge { get; set; }
            internal Button Settings { get; set; }
            internal Color? IconColor { get; set; }

            internal ToolTarget(RadialInkCommand? command, InkToolPreset preset = null)
            {
                Command = command;
                Preset = preset;
            }
        }

        private sealed class ColorChoice
        {
            internal string Name { get; }
            internal Color Color { get; }

            internal ColorChoice(string name, byte red, byte green, byte blue)
            {
                Name = name;
                Color = Color.FromArgb(255, red, green, blue);
            }
        }

        private sealed class PaletteSwatch
        {
            internal Color Color { get; }
            internal Button Button { get; }
            internal FontIcon Check { get; }

            internal PaletteSwatch(Color color, Button button, FontIcon check)
            {
                Color = color;
                Button = button;
                Check = check;
            }
        }
    }

    public sealed class RadialLauncherButton : Button
    {
        internal RadialInkMenu Menu { get; set; }

        protected override void OnPointerPressed(PointerRoutedEventArgs e)
        {
            if (Menu?.StartLauncherGesture(e) != true)
            {
                base.OnPointerPressed(e);
            }
        }

        protected override void OnPointerMoved(PointerRoutedEventArgs e)
        {
            if (Menu?.MoveLauncherGesture(e) != true)
            {
                base.OnPointerMoved(e);
            }
        }

        protected override void OnPointerReleased(PointerRoutedEventArgs e)
        {
            if (Menu?.EndLauncherGesture(e, true) != true)
            {
                base.OnPointerReleased(e);
            }
        }

        protected override void OnPointerCanceled(PointerRoutedEventArgs e)
        {
            if (Menu?.EndLauncherGesture(e, false) != true)
            {
                base.OnPointerCanceled(e);
            }
        }

        protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
        {
            if (Menu?.EndLauncherGesture(e, false) != true)
            {
                base.OnPointerCaptureLost(e);
            }
        }
    }
}
