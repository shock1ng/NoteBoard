using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Json;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using InvalidDataException = System.IO.InvalidDataException;

namespace JohnnyboardPdf
{
    public sealed partial class CreativeCanvas : UserControl
    {
        private const double SheetWidth = 820;
        private const double SheetHeight = 1060;
        private const double NotebookExpandThreshold = 140;
        private const double NotebookExpandStep = 820;
        private const double NotebookMaxExtent = 4000000;
        private const double PreviewCropWidth = 420;
        private const double PreviewCropHeight = 231;
        private const double NotebookRuleSpacing = 40;
        private const double NotebookHeaderHeight = 128;
        private const double NotebookMarginX = 64;
        private const double NotebookTitleX = 76;
        private const double NotebookTitleRuleY = 70;
        private const double NotebookDateY = 78;
        private const double NotebookTitleFontSize = 32;
        private const double LegacyHeaderHeight = 102;
        private const double LegacyRuleSpacing = 34;
        private const int MaxObjects = 900;
        private const int MaxSamples = 2500;
        private const int MaxTotalSamples = 70000;
        private const int MaxText = 8 * 1024 * 1024;
        private const int MaxImageCount = 32;
        private const int MaxImageBytes = 3 * 1024 * 1024;
        private const int MaxImagesBase64 = 16 * 1024 * 1024;
        private const int MaxJsonLength = 48 * 1024 * 1024;
        private const string BrushesSetting = "CreativeInkPresets";
        private const string ActiveBrushSetting = "CreativeActiveInkPreset";
        private const string TextFontFamilySetting = "CreativeTextFontFamily";
        private const string TextFontSizeSetting = "CreativeTextFontSize";
        private const int BrushLimit = 12;
        private const double BrushWidthMaximum = 30;
        private static readonly RadialInkCommand[] ShapeCommands =
        {
            RadialInkCommand.Line, RadialInkCommand.Rectangle, RadialInkCommand.Ellipse, RadialInkCommand.Arrow
        };

        private enum Tool { Select, Pan, Ink, Erase, Line, Rectangle, Text, Ellipse, Arrow, Lasso }
        private enum ObjectKind { Ink, Line, Rectangle, Text, Image, Ellipse, Arrow }
        private enum Gesture { None, Pan, Draw, Move, Resize, Erase, SelectRegion, MoveRegion }

        private sealed class BrushOptions
        {
            public Color Color;
            public double Width;

            public BrushOptions(Color color, double width)
            {
                Color = color;
                Width = width;
            }
        }

        private struct Sample
        {
            public double X, Y, Pressure;
        }

        private sealed class DrawingObject
        {
            public ObjectKind Kind;
            public double X, Y, W, H, Thickness;
            public Color Color;
            public string Content;
            public string FontFamilyName = "Segoe UI";
            public double FontSize = 20;
            public bool OnRule;
            public List<Sample> Samples;
            public DrawingObject Copy() => (DrawingObject)MemberwiseClone();
        }

        private readonly List<DrawingObject> objects = new List<DrawingObject>();
        private readonly List<DrawingObject[]> undo = new List<DrawingObject[]>();
        private readonly List<DrawingObject[]> redo = new List<DrawingObject[]>();
        private readonly List<FrameworkElement> visuals = new List<FrameworkElement>();
        private readonly RectangleGeometry viewportClip = new RectangleGeometry();
        private readonly DispatcherTimer noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        private readonly DispatcherTimer longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        private readonly SolidColorBrush selectionBrush = new SolidColorBrush(Color.FromArgb(255, 38, 111, 214));
        private readonly double[] pickSizes = { 1600, 1100, 720 };
        private readonly Dictionary<Tool, BrushOptions> brushOptions = new Dictionary<Tool, BrushOptions>();
        private readonly List<InkToolPreset> brushes;
        private readonly List<ToggleButton> brushTiles = new List<ToggleButton>();
        private readonly MenuFlyout addBrushMenu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
        private InkToolPreset addedBrush;
        private readonly SolidColorBrush toolPreview = new SolidColorBrush();
        private ToggleButton[] toolButtons;
        private Tool tool = Tool.Ink;
        private Tool? editingTool;
        private InkToolPreset activeBrush;
        private InkToolPreset editingBrush;
        private bool syncingToolOptions;
        private bool pressureSensitiveInk;
        private Gesture gesture;
        private uint? capturedPointer;
        private Point camera;
        private Point origin;
        private Point pointerStart;
        private Point cameraStart;
        private DrawingObject[] eraseStart;
        private DrawingObject active;
        private FrameworkElement activeVisual;
        private Rectangle selectionFrame;
        private Rectangle editorFrame;
        private bool editorSnappedToRule;
        private bool pointerUndecided;
        private const double PointerDragThreshold = 6;
        private readonly DispatcherTimer dragPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        private static readonly ShapeHandle[] CornerHandle = { ShapeHandle.BottomRight };
        private readonly List<Ellipse> resizeHandles = new List<Ellipse>();
        private ShapeHandle resizeHandle;
        private int selected = -1;
        private TextBox editor;
        private DrawingObject editItem;
        private int editIndex;
        private int generation;
        private bool whiteboard;
        private bool ready;
        private bool importing;
        private bool notebookMode;
        private double notebookWidth = SheetWidth;
        private double notebookHeight = SheetHeight;
        private double notebookZoom = 1;
        private bool notebookManipulating;
        private bool recoverWhiteboardViewport;
        private Point? notebookPreviewFocus;
        private Point? erasePreviewFocus;
        private readonly SolidColorBrush notebookRuleBrush = new SolidColorBrush();
        private readonly SolidColorBrush notebookTitleBrush = new SolidColorBrush();
        private readonly SolidColorBrush notebookDateBrush = new SolidColorBrush();
        private readonly SolidColorBrush notebookTitleRuleBrush = new SolidColorBrush();
        private readonly SolidColorBrush notebookMarginBrush = new SolidColorBrush();
        private bool darkContent;
        private DateTime notebookCreated = DateTime.Now;
        private string notebookTitle = string.Empty;
        private string committedTitle = string.Empty;
        private string textFontFamily = "Segoe UI";
        private double textFontSize = 20;
        private Point pendingNotebookClick;
        private int pendingNotebookHit = -1;
        private bool longPressPending;
        private int longPressTarget = -1;

        public CreativeCanvas()
        {
            InitializeComponent();
            Viewport.Clip = viewportClip;
            Viewport.ManipulationMode = ManipulationModes.Scale;
            Viewport.ManipulationStarting += Viewport_ManipulationStarting;
            Viewport.ManipulationDelta += Viewport_ManipulationDelta;
            Viewport.ManipulationCompleted += Viewport_ManipulationCompleted;
            ToolScroll.PointerWheelChanged += ToolScroll_PointerWheelChanged;
            toolButtons = new[] { SelectButton, PanButton, null, EraserButton, LineButton,
                RectangleButton, TextButton, EllipseButton, ArrowButton, LassoButton };
            brushOptions[Tool.Erase] = ReadBrushOptions(Tool.Erase, 0xDE67A9, 14);
            brushOptions[Tool.Line] = ReadBrushOptions(Tool.Line, 0x19817B, 3);
            brushOptions[Tool.Rectangle] = ReadBrushOptions(Tool.Rectangle, 0x7D51C8, 3);
            brushOptions[Tool.Text] = ReadBrushOptions(Tool.Text, 0x17283A, 20);
            brushOptions[Tool.Ellipse] = ReadBrushOptions(Tool.Ellipse, 0x266AD0, 3);
            brushOptions[Tool.Arrow] = ReadBrushOptions(Tool.Arrow, 0xC35E29, 3);
            var textSettings = ApplicationData.Current.LocalSettings.Values;
            if (textSettings.TryGetValue(TextFontFamilySetting, out var savedFamily) && savedFamily is string family &&
                !string.IsNullOrWhiteSpace(family))
                textFontFamily = family;
            if (textSettings.TryGetValue(TextFontSizeSetting, out var savedSize) && savedSize is double size &&
                !double.IsNaN(size) && !double.IsInfinity(size))
                textFontSize = Clamp(size, 12, 48);
            brushes = LoadBrushes();
            var settings = ApplicationData.Current.LocalSettings.Values;
            activeBrush = settings.TryGetValue(ActiveBrushSetting, out var selectedId) && selectedId is string id
                ? brushes.Find(preset => preset.Id == id) ?? brushes[0] : brushes[0];
            InitializeToolRail();
            RebuildBrushRail();
            InitializeAddBrushMenu();
            InitializeBrushTypePicker();
            ColorSample.Fill = toolPreview;
            InitializeSwatches();
            RefreshToolStyleColors();
            noticeTimer.Tick += (sender, args) =>
            {
                noticeTimer.Stop();
                Notice.Visibility = Visibility.Collapsed;
            };
            dragPollTimer.Tick += (sender, args) =>
            {
                if (!capturedPointer.HasValue)
                {
                    dragPollTimer.Stop();
                    return;
                }
                if (pointerUndecided || gesture == Gesture.Move || gesture == Gesture.Pan || gesture == Gesture.Resize)
                    DragToPoint(LiveViewportPoint());
            };
            longPressTimer.Tick += (sender, args) =>
            {
                longPressTimer.Stop();
                if (!longPressPending || !capturedPointer.HasValue || longPressTarget < 0 ||
                    longPressTarget >= objects.Count || !IsSelectionTool(tool))
                    return;

                longPressPending = false;
                Select(longPressTarget);
                gesture = Gesture.Move;
                active = objects[selected].Copy();
                activeVisual = visuals[selected];
                UpdateSelection(active);
            };
            Unloaded += (sender, args) =>
            {
                addBrushMenu.Hide();
                HideObjectMenu();
                ToolOptionsFlyout.Hide();
                generation++;
                CancelGesture();
                longPressTimer.Stop();
                CloseEditor(true);
                noticeTimer.Stop();
            };
            ready = true;
            SetTool(Tool.Ink);
            RefreshActions();
        }

        internal event EventHandler Changed;
        internal event EventHandler ToolStateChanged;
        internal event EventHandler<string> TitleCommitted;

        internal bool CanUndo => undo.Count > 0 || webUndo;
        internal bool CanRedo => redo.Count > 0 || webRedo;

        internal RadialInkCommand? ActiveRadialTool
        {
            get
            {
                switch (tool)
                {
                    case Tool.Pan: return RadialInkCommand.Pan;
                    case Tool.Ink: return activeBrush.Command;
                    case Tool.Erase: return RadialInkCommand.Eraser;
                    case Tool.Line: return RadialInkCommand.Line;
                    case Tool.Rectangle: return RadialInkCommand.Rectangle;
                    case Tool.Ellipse: return RadialInkCommand.Ellipse;
                    case Tool.Arrow: return RadialInkCommand.Arrow;
                    default: return null;
                }
            }
        }

        internal string ActiveRadialPresetId => tool == Tool.Ink ? activeBrush.Id :
            ActiveRadialTool?.ToString();

        internal IReadOnlyList<InkToolPreset> RadialPresets
        {
            get
            {
                var presets = new List<InkToolPreset>(brushes);
                foreach (var command in ShapeCommands)
                    presets.Add(GetFixedRadialPreset(command));
                return presets;
            }
        }

        internal InkToolPreset GetRadialPreset(RadialInkCommand command, string presetId = null)
        {
            var brush = FindBrush(command, presetId);
            if (brush != null)
                return brush;

            if (command == RadialInkCommand.Pen || command == RadialInkCommand.Highlighter)
                return string.IsNullOrEmpty(presetId) ? brushes.Find(preset => preset.Command == command) : null;
            if (!string.IsNullOrEmpty(presetId) && presetId != command.ToString())
                return null;
            return GetFixedRadialPreset(command);
        }

        private InkToolPreset FindBrush(RadialInkCommand command, string presetId)
        {
            if (!string.IsNullOrEmpty(presetId))
                return brushes.Find(preset => preset.Command == command && preset.Id == presetId);
            return tool == Tool.Ink && activeBrush.Command == command ? activeBrush : null;
        }

        private InkToolPreset GetFixedRadialPreset(RadialInkCommand command)
        {
            if (CreativeToolFor(command) is Tool mode && brushOptions.TryGetValue(mode, out var options))
            {
                string name = command == RadialInkCommand.Eraser ? "橡皮擦" : InkToolPreset.StoredLabelFor(command);
                return new InkToolPreset(command.ToString(), command, name, Opaque(options.Color), options.Width,
                    options.Color.A / 255.0);
            }
            return null;
        }

        internal void ApplyRadialCommand(RadialInkCommand command, FrameworkElement anchor = null,
            RadialInkCommand? settingsTool = null, string presetId = null)
        {
            switch (command)
            {
                case RadialInkCommand.InkSettings:
                    var target = settingsTool ?? ActiveRadialTool;
                    var preset = target.HasValue ? GetRadialPreset(target.Value, presetId) : null;
                    var brush = preset != null && brushes.Contains(preset) ? preset : null;
                    Tool configured = brush != null ? Tool.Ink :
                        target.HasValue ? CreativeToolFor(target.Value) ?? tool : tool;
                    if (anchor != null && CanSetOptions(configured))
                        ShowToolOptions(configured, anchor, brush);
                    break;
                case RadialInkCommand.AddTool:
                    if (anchor != null)
                        ShowAddBrushMenu(anchor);
                    break;
                case RadialInkCommand.Undo:
                    History(true);
                    break;
                case RadialInkCommand.Redo:
                    History(false);
                    break;
                case RadialInkCommand.Fit:
                    Home_Click(this, null);
                    break;
                default:
                    if (CreativeToolFor(command) is Tool mode)
                    {
                        CancelGesture();
                        CloseEditor(true);
                        var selectedBrush = FindBrush(command, presetId);
                        if (selectedBrush != null)
                            SelectBrush(selectedBrush);
                        else if (mode == Tool.Ink)
                            SelectBrush(GetRadialPreset(command, presetId));
                        else
                            SetTool(mode);
                    }
                    break;
            }

            RefreshActions();
        }

        internal void ApplyRadialStyle(string presetId, RadialInkCommand command, Color color, double width, double opacity)
        {
            if (!(CreativeToolFor(command) is Tool mode) || !CanSetOptions(mode))
                return;

            var brush = FindBrush(command, presetId);
            if (brush != null)
            {
                brush.Color = Opaque(color);
                brush.Width = Clamp(width, 1, BrushWidthMaximum);
                brush.Opacity = Clamp(opacity, 0.05, 1);
                InkToolPreset.Save(brushes, BrushesSetting);
            }
            else if (mode != Tool.Ink && (string.IsNullOrEmpty(presetId) || presetId == command.ToString()))
            {
                var options = brushOptions[mode];
                bool eraser = mode == Tool.Erase;
                options.Width = Clamp(width, eraser ? 4 : 1, eraser ? 40 : BrushWidthMaximum);
                if (!eraser)
                    options.Color = Color.FromArgb((byte)Math.Round(Clamp(opacity, 0.05, 1) * 255),
                        color.R, color.G, color.B);
                SaveBrushOptions(mode, options);
            }
            else
                return;
            RefreshToolStyleColors();
            ToolStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private static Tool? CreativeToolFor(RadialInkCommand command)
        {
            switch (command)
            {
                case RadialInkCommand.Pan:
                    return Tool.Pan;
                case RadialInkCommand.Pen:
                case RadialInkCommand.Highlighter:
                    return Tool.Ink;
                case RadialInkCommand.Eraser:
                    return Tool.Erase;
                case RadialInkCommand.Line:
                    return Tool.Line;
                case RadialInkCommand.Rectangle:
                    return Tool.Rectangle;
                case RadialInkCommand.Ellipse:
                    return Tool.Ellipse;
                case RadialInkCommand.Arrow:
                    return Tool.Arrow;
                default:
                    return null;
            }
        }

        internal void ConfigureNotebook(string inputJson, string markdown, bool previewOnly = false)
        {
            Configure(false, inputJson, previewOnly);
            ConfigureBook(markdown, previewOnly);
        }

        internal void ApplyWorkspaceTheme(string themeId)
        {
            bool light = themeId == "light";
            bool graphite = themeId == "graphite";
            darkContent = !light;
            SetThemeBrush("CanvasChromeBrush", light ? 0xF3F6FA : graphite ? 0x1C232B : 0x101A2A);
            SetThemeBrush("CanvasButtonBrush", light ? 0xFAFBFD : graphite ? 0x242E39 : 0x172438);
            SetThemeBrush("CanvasButtonHoverBrush", light ? 0xE7EEF8 : graphite ? 0x303D4C : 0x223653);
            SetThemeBrush("CanvasButtonPressedBrush", light ? 0xD9E6FA : graphite ? 0x384960 : 0x2B466D);
            SetThemeBrush("CanvasButtonCheckedBrush", light ? 0xDEEAFE : graphite ? 0x384C68 : 0x224668);
            SetThemeBrush("CanvasButtonBorderBrush", light ? 0xD3DDEB : graphite ? 0x394655 : 0x2A3C57);
            SetThemeBrush("CanvasTextBrush", light ? 0x183450 : 0xEAF1FA);
            SetThemeBrush("CanvasMutedBrush", light ? 0x53667D : 0x9EADC2);
            SetThemeBrush("CanvasAccentBrush", light ? 0x1C64D0 : 0x58A8FF);
            // Keep a light drawing surface so existing dark ink remains readable in either theme.
            SetThemeBrush("CanvasViewportBrush", whiteboard
                ? light ? 0xFBFCFE : graphite ? 0x1A222B : 0x101B2A
                : light ? 0xEDF1F6 : graphite ? 0x151C24 : 0x0B1422);

            if (notebookMode)
                ApplyNotebookTheme(light, graphite);

            RefreshToolStyleColors();
            RefreshContentColors();
            SendColors();
        }

        private void SetThemeBrush(string key, int rgb) =>
            ((SolidColorBrush)Resources[key]).Color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        // Dark themes get a dark sheet; stored dark ink/text is lifted to a light
        // neutral at render time so content stays readable without touching data.
        private Color ContentColor(Color color)
        {
            if (!darkContent)
                return color;
            int max = Math.Max(color.R, Math.Max(color.G, color.B));
            int min = Math.Min(color.R, Math.Min(color.G, color.B));
            double saturation = max == 0 ? 0 : (double)(max - min) / max;
            double brightness = Brightness(color);
            if (brightness < 100 && saturation < 0.35)
                return Color.FromArgb(color.A, 230, 237, 245);
            if (brightness < 140)
                return Color.FromArgb(color.A,
                    (byte)(color.R + (255 - color.R) * .55),
                    (byte)(color.G + (255 - color.G) * .55),
                    (byte)(color.B + (255 - color.B) * .55));
            return color;
        }

        private void RefreshContentColors()
        {
            for (int i = 0; i < objects.Count && i < visuals.Count; i++)
            {
                var paint = new SolidColorBrush(ContentColor(objects[i].Color));
                switch (visuals[i])
                {
                    case TextBlock text:
                        text.Foreground = paint;
                        break;
                    case Rectangle rect:
                        rect.Stroke = paint;
                        break;
                    case Ellipse ellipse:
                        ellipse.Stroke = paint;
                        break;
                    case Line line:
                        line.Stroke = paint;
                        break;
                    case Path path:
                        if (objects[i].Kind == ObjectKind.Ink)
                            path.Fill = paint;
                        else
                            path.Stroke = paint;
                        break;
                }
            }
            if (editor != null && editItem != null)
                editor.Foreground = new SolidColorBrush(ContentColor(editItem.Color));
        }

        private void ApplyNotebookTheme(bool light, bool graphite)
        {
            notebookRuleBrush.Color = light
                ? Color.FromArgb(73, 221, 148, 90)
                : Color.FromArgb(73, 100, 157, 222);
            SetThemeBrush("NotebookPaperBrush", light ? 0xFFFDF8 : graphite ? 0x1A222B : 0x101B2A);
            SetThemeBrush("NotebookBorderBrush", light ? 0xE7DACC : graphite ? 0x394655 : 0x2B3A50);
            notebookTitleBrush.Color = light
                ? Color.FromArgb(255, 24, 52, 80)
                : Color.FromArgb(255, 234, 241, 250);
            notebookDateBrush.Color = light
                ? Color.FromArgb(255, 83, 102, 125)
                : Color.FromArgb(255, 158, 173, 194);
            notebookTitleRuleBrush.Color = light
                ? Color.FromArgb(160, 90, 105, 125)
                : Color.FromArgb(160, 158, 173, 194);
            notebookMarginBrush.Color = light
                ? Color.FromArgb(120, 214, 116, 106)
                : Color.FromArgb(90, 224, 140, 130);
            TitleBox.Foreground = notebookTitleBrush;
            HeaderDate.Foreground = notebookDateBrush;
            TitleRule.Fill = notebookTitleRuleBrush;
            MarginLine.Fill = notebookMarginBrush;
            UpdateNotebookSurface();
        }

        private void UpdateNotebookSurface()
        {
            if (whiteboard)
                return;

            Paper.Width = notebookWidth;
            Paper.Height = notebookHeight;
            NotebookRuleLayer.Width = notebookWidth;
            NotebookRuleLayer.Height = notebookHeight;
            NotebookHeaderLayer.Width = notebookWidth;
            NotebookHeaderLayer.Height = notebookHeight;
            MarginLine.Height = notebookHeight;
            TitleBox.Width = Math.Max(120, notebookWidth - NotebookTitleX - 24);
            TitleRule.Width = Math.Min(notebookWidth - NotebookMarginX - 24, 620);
            Scene.Clip = new RectangleGeometry { Rect = new Rect(0, 0, notebookWidth, notebookHeight) };
            // Rule text owns the remainder of its row; keep that synthetic
            // width in sync with the sheet instead of storing it forever.
            for (int index = 0; index < objects.Count; index++)
            {
                var item = objects[index];
                if (item.Kind == ObjectKind.Text && item.OnRule)
                {
                    item.W = Math.Max(230, notebookWidth - item.X - 12);
                    if (index < visuals.Count)
                        UpdateVisual(visuals[index], item);
                }
            }

            // Rules are added incrementally as the viewport reaches them.
            EnsureNotebookRulesForViewport(Viewport.ActualWidth, Viewport.ActualHeight);
        }

        private void EnsureNotebookRulesForViewport(double viewportWidth, double viewportHeight)
        {
            if (whiteboard || book != null || NotebookRuleLayer == null)
                return;
            double visibleBottom = Math.Max(NotebookRuleSpacing,
                -camera.Y + Math.Max(0, viewportHeight) + NotebookRuleSpacing * 2);
            int required = Math.Max(0, (int)Math.Ceiling((Math.Min(notebookHeight, visibleBottom) -
                NotebookHeaderHeight) / NotebookRuleSpacing));
            while (NotebookRuleLayer.Children.Count < required)
            {
                double y = NotebookHeaderHeight + (NotebookRuleLayer.Children.Count + 1) * NotebookRuleSpacing;
                var rule = new Rectangle
                {
                    Width = notebookWidth,
                    Height = 1,
                    Fill = notebookRuleBrush,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rule, 0);
                Canvas.SetTop(rule, y);
                NotebookRuleLayer.Children.Add(rule);
            }
            foreach (var child in NotebookRuleLayer.Children)
            {
                if (child is Rectangle rule)
                {
                    rule.Width = notebookWidth;
                    rule.Fill = notebookRuleBrush;
                }
            }
        }

        private void EnsureNotebookCapacity(Rect bounds, bool allowExpand)
        {
            if (!notebookMode || whiteboard || !allowExpand)
                return;

            bool expanded = false;
            double right = Math.Max(0, bounds.Right);
            double bottom = Math.Max(0, bounds.Bottom);
            if (right >= notebookWidth - NotebookExpandThreshold &&
                notebookWidth < NotebookMaxExtent)
            {
                double requiredWidth = right + NotebookExpandThreshold;
                double steps = Math.Ceiling((requiredWidth - notebookWidth) / NotebookExpandStep);
                notebookWidth = Math.Min(NotebookMaxExtent,
                    notebookWidth + Math.Max(1, steps) * NotebookExpandStep);
                expanded = true;
            }
            if (bottom >= notebookHeight - NotebookExpandThreshold &&
                notebookHeight < NotebookMaxExtent)
            {
                double requiredHeight = bottom + NotebookExpandThreshold;
                double steps = Math.Ceiling((requiredHeight - notebookHeight) / NotebookExpandStep);
                notebookHeight = Math.Min(NotebookMaxExtent,
                    notebookHeight + Math.Max(1, steps) * NotebookExpandStep);
                expanded = true;
            }
            if (expanded)
            {
                UpdateNotebookSurface();
                UpdateView();
            }
        }

        internal string ExtractMarkdown() => documentText;

        internal void Configure(bool isWhiteboard, string inputJson, bool previewOnly = false)
        {
            notebookMode = !isWhiteboard;
            documentSettings = new JsonObject();
            hasBody = false;
            CancelGesture();
            CloseEditor(false);
            ClearRegionSelection();
            generation++;
            whiteboard = isWhiteboard;
            notebookWidth = SheetWidth;
            notebookHeight = SheetHeight;
            notebookCreated = DateTime.Now;
            notebookTitle = string.Empty;
            committedTitle = string.Empty;
            notebookZoom = 1;
            notebookManipulating = false;
            camera = new Point(0, 0);
            notebookPreviewFocus = erasePreviewFocus = null;
            objects.Clear();
            undo.Clear();
            redo.Clear();
            selected = -1;
            Paper.Visibility = whiteboard ? Visibility.Collapsed : Visibility.Visible;
            Scene.Clip = whiteboard ? null : new RectangleGeometry { Rect = new Rect(0, 0, notebookWidth, notebookHeight) };
            ApplyWorkspaceTheme(WorkspaceTheme.CurrentId);
            int notebookGrid = 1;
            if (!string.IsNullOrEmpty(inputJson))
            {
                if (inputJson.Length > MaxJsonLength || !JsonObject.TryParse(inputJson, out JsonObject document) ||
                    Number(document, "version") != 1 || Value(document, "objects", JsonValueType.Array) == null)
                    throw new InvalidDataException();
                camera = new Point(Clamp(Number(document, "viewX"), -1000000000, 1000000000),
                    Clamp(Number(document, "viewY"), -1000000000, 1000000000));
                if (notebookMode)
                {
                    notebookWidth = Clamp(Number(document, "sheetWidth", SheetWidth),
                        SheetWidth, NotebookMaxExtent);
                    notebookHeight = Clamp(Number(document, "sheetHeight", SheetHeight),
                        SheetHeight, NotebookMaxExtent);
                    hasBody = document.ContainsKey("bodyStyle");
                    documentSettings = Value(document, "bodyStyle", JsonValueType.Object)?.GetObject() ?? new JsonObject();
                    notebookGrid = (int)Number(document, "notebookGrid", 1);
                    notebookTitle = Value(document, "title", JsonValueType.String)?.GetString() ?? string.Empty;
                    committedTitle = notebookTitle;
                    if (Value(document, "createdAt", JsonValueType.String) is IJsonValue created &&
                        DateTime.TryParse(created.GetString(), null,
                            System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsed))
                        notebookCreated = parsed;
                }
                if (notebookMode &&
                    Value(document, "previewX", JsonValueType.Number) is IJsonValue x &&
                    Value(document, "previewY", JsonValueType.Number) is IJsonValue y)
                    notebookPreviewFocus = ClampToSheet(new Point(x.GetNumber(), y.GetNumber()));
                var entries = Value(document, "objects", JsonValueType.Array)?.GetArray();
                if (entries != null)
                {
                    int loadedSamples = 0;
                    int loadedImages = 0;
                    int loadedImageCount = 0;
                    foreach (var entry in entries)
                    {
                        if (objects.Count == MaxObjects)
                            break;
                        if (entry.ValueType != JsonValueType.Object)
                            continue;
                        var item = ReadObject(entry.GetObject());
                        if (item == null)
                            continue;
                        int sampleCount = item.Samples?.Count ?? 0;
                        int imageCount = item.Kind == ObjectKind.Image ? item.Content.Length : 0;
                        if (loadedSamples + sampleCount > MaxTotalSamples || loadedImages + imageCount > MaxImagesBase64 ||
                            imageCount > 0 && loadedImageCount == MaxImageCount)
                            continue;
                        loadedSamples += sampleCount;
                        loadedImages += imageCount;
                        if (imageCount > 0)
                            loadedImageCount++;
                        objects.Add(item);
                    }
                }
            }

            if (notebookMode)
            {
                if (notebookGrid < 2)
                {
                    // Legacy sheets wrote from the very top; the page header now
                    // owns the first rows, so move old content below it.
                    foreach (var item in objects)
                        if (item.Y < LegacyHeaderHeight)
                            item.Y += LegacyHeaderHeight;
                    // Keep every old line of text on its own row of the new grid.
                    foreach (var item in objects)
                    {
                        if (item.OnRule)
                        {
                            double row = Math.Round((item.Y - LegacyHeaderHeight) / LegacyRuleSpacing) - 1;
                            double oldTop = LegacyHeaderHeight + (row + 1) * LegacyRuleSpacing;
                            item.Y = NotebookHeaderHeight + (row + 1) * NotebookRuleSpacing + (item.Y - oldTop);
                        }
                        else
                        {
                            item.Y += NotebookHeaderHeight - LegacyHeaderHeight;
                        }
                    }
                }
                TitleBox.Text = notebookTitle;
                HeaderDate.Text = notebookCreated.ToString("yyyy年M月d日 HH:mm");
            }

            if (!previewOnly)
            {
                if (notebookMode)
                {
                    // Repair sheets inflated by the legacy full-row width loop:
                    // rule text spans its row, so only the inked text width may
                    // demand capacity.
                    double needed = SheetWidth;
                    foreach (var item in objects)
                        needed = Math.Max(needed, CapacityBounds(item).Right + NotebookExpandThreshold);
                    notebookWidth = Math.Min(notebookWidth, Math.Max(SheetWidth, needed));
                    // Old projects have no sheet dimensions. Expand just enough to
                    // keep their existing content inside the newly dynamic sheet.
                    foreach (var item in objects)
                        EnsureNotebookCapacity(CapacityBounds(item), true);
                    UpdateNotebookSurface();
                }
                recoverWhiteboardViewport = whiteboard && objects.Count > 0;
                RenderAll();
                // A notebook is primarily a lined writing surface.  Start in
                // text mode so a normal click opens the nearest ruled line;
                // selecting a pen from the toolbar explicitly switches back
                // to ink input.
                SetTool(notebookMode ? Tool.Text : Tool.Ink);
                UpdateView();
                RefreshActions();
            }
            else if (notebookMode)
            {
                UpdateNotebookSurface();
            }
        }

        internal string Serialize()
        {
            var entries = new JsonArray();
            for (int index = 0; index < objects.Count; index++)
            {
                if (editor != null && editIndex == index)
                {
                    if (TryGetEditedText(out DrawingObject edited))
                        entries.Add(WriteObject(edited));
                }
                else
                {
                    entries.Add(WriteObject(objects[index]));
                }
            }
            if (editor != null && editIndex < 0 && TryGetEditedText(out DrawingObject pending))
                entries.Add(WriteObject(pending));

            var document = new JsonObject
            {
                { "version", JsonValue.CreateNumberValue(1) },
                { "viewX", JsonValue.CreateNumberValue(camera.X) },
                { "viewY", JsonValue.CreateNumberValue(camera.Y) },
                { "objects", entries }
            };
            if (notebookMode)
            {
                document.Add("bodyStyle", documentSettings);
                document.Add("sheetWidth", JsonValue.CreateNumberValue(notebookWidth));
                document.Add("sheetHeight", JsonValue.CreateNumberValue(notebookHeight));
                document.Add("title", JsonValue.CreateStringValue(TitleBox.Text.Trim()));
                document.Add("createdAt", JsonValue.CreateStringValue(notebookCreated.ToString("o")));
                document.Add("notebookGrid", JsonValue.CreateNumberValue(2));
            }
            if (notebookMode && GetNotebookPreviewFocus() is Point focus)
            {
                document.Add("previewX", JsonValue.CreateNumberValue(focus.X));
                document.Add("previewY", JsonValue.CreateNumberValue(focus.Y));
            }
            string result = document.Stringify();
            if (result.Length > MaxJsonLength)
                throw new InvalidDataException();
            return result;
        }

        private Point ClampToSheet(Point point) =>
            new Point(Clamp(point.X, 0, notebookWidth), Clamp(point.Y, 0, notebookHeight));

        private void TrackNotebookEdit(DrawingObject item, Point? focus = null)
        {
            if (notebookMode)
                notebookPreviewFocus = ClampToSheet(focus ?? ObjectPreviewFocus(item));
        }

        private static Point ObjectPreviewFocus(DrawingObject item)
        {
            if (item.Kind == ObjectKind.Ink && item.Samples.Count > 0)
            {
                var last = item.Samples[item.Samples.Count - 1];
                return new Point(item.X + last.X, item.Y + last.Y);
            }

            Rect bounds = Bounds(item);
            double x = bounds.Left + bounds.Width / 2;
            double y = bounds.Top + bounds.Height / 2;
            if (item.Kind == ObjectKind.Text)
                return new Point(bounds.Left + Math.Min(bounds.Width / 2, 140), bounds.Top + Math.Min(bounds.Height / 2, 55));
            // For an oversized outline, center the preview on the outline rather than its blank interior.
            if (item.Kind == ObjectKind.Rectangle || item.Kind == ObjectKind.Ellipse)
            {
                if (bounds.Height > PreviewCropHeight)
                    y = bounds.Top;
                else if (bounds.Width > PreviewCropWidth)
                    x = bounds.Left;
            }
            return new Point(x, y);
        }

        private static Point TextPreviewFocus(DrawingObject item, int selectionStart)
        {
            var prefix = new TextBlock
            {
                Text = item.Content.Substring(0, Math.Min(selectionStart, item.Content.Length)),
                FontSize = item.FontSize > 0 ? item.FontSize : 20,
                FontFamily = EffectiveFontFamily(item),
                TextWrapping = TextWrapping.Wrap
            };
            prefix.Measure(new Size(Math.Max(1, item.W), double.PositiveInfinity));
            return new Point(item.X + Math.Min(item.W / 2, 140),
                item.Y + Clamp(prefix.DesiredSize.Height - 12, 12, item.H));
        }

        private Point? GetNotebookPreviewFocus()
        {
            if (editor != null)
            {
                if (TryGetEditedText(out var edited) && (editIndex < 0 || edited.Content != editItem.Content))
                    return ClampToSheet(TextPreviewFocus(edited, editor.SelectionStart));
                if (editIndex >= 0 && string.IsNullOrWhiteSpace(editor.Text))
                    return ClampToSheet(ObjectPreviewFocus(editItem));
            }
            if (notebookPreviewFocus.HasValue)
                return notebookPreviewFocus;
            return objects.Count == 0 ? (Point?)null : ClampToSheet(ObjectPreviewFocus(objects[objects.Count - 1]));
        }

        private DrawingObject HistoryChange(DrawingObject[] snapshot)
        {
            var current = new HashSet<DrawingObject>(objects);
            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                if (!current.Contains(snapshot[i]))
                    return snapshot[i];
            }
            var restored = new HashSet<DrawingObject>(snapshot);
            for (int i = objects.Count - 1; i >= 0; i--)
            {
                if (!restored.Contains(objects[i]))
                    return objects[i];
            }
            return null;
        }

        internal async Task<RenderTargetBitmap> RenderNotebookPreviewAsync(Panel host)
        {
            // Fit the used sheet area (header included) into the tile so the whole page reads at a glance.
            Rect used = new Rect(0, 0, notebookWidth, Math.Max(NotebookHeaderHeight + 140, NotebookRuleSpacing * 4));
            TryGetEditedText(out var edited);
            for (int index = 0; index < objects.Count; index++)
            {
                var item = objects[index];
                if (item == null)
                    continue;
                if (editor != null && editIndex == index)
                    item = edited;
                used.Union(Bounds(item));
            }
            if (editor != null && editIndex < 0 && edited != null)
                used.Union(Bounds(edited));
            double usedRight = Math.Min(notebookWidth, used.Right);
            double usedBottom = Math.Min(notebookHeight, used.Bottom);
            used = new Rect(used.X, used.Y, Math.Max(1, usedRight - used.X), Math.Max(1, usedBottom - used.Y));
            if (used.Width < 40 || used.Height < 40)
                used = new Rect(0, 0, notebookWidth, Math.Max(NotebookHeaderHeight + 140, NotebookRuleSpacing * 4));

            const double targetWidth = 336;
            const double targetHeight = 186;
            double scale = Math.Min(targetWidth / used.Width, targetHeight / used.Height);
            var sheet = new Canvas
            {
                Width = used.Width, Height = used.Height, IsHitTestVisible = false,
                Background = (Brush)Resources["NotebookPaperBrush"]
            };
            for (double y = NotebookHeaderHeight + NotebookRuleSpacing; y < used.Bottom; y += NotebookRuleSpacing)
            {
                if (y < used.Top)
                    continue;
                var rule = new Rectangle { Width = used.Width, Height = 1, Fill = notebookRuleBrush };
                Canvas.SetLeft(rule, 0);
                Canvas.SetTop(rule, y - used.Top);
                sheet.Children.Add(rule);
            }
            var margin = new Rectangle { Width = 1, Height = used.Height, Fill = notebookMarginBrush };
            Canvas.SetLeft(margin, NotebookMarginX - used.Left);
            Canvas.SetTop(margin, 0);
            sheet.Children.Add(margin);
            var titleRule = new Rectangle
            {
                Width = Math.Min(notebookWidth - NotebookMarginX - 24, 620),
                Height = 1,
                Fill = notebookTitleRuleBrush
            };
            Canvas.SetLeft(titleRule, NotebookMarginX - used.Left);
            Canvas.SetTop(titleRule, NotebookTitleRuleY - used.Top);
            sheet.Children.Add(titleRule);
            var title = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(notebookTitle) ? "无标题" : notebookTitle,
                FontSize = NotebookTitleFontSize,
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = notebookTitleBrush
            };
            Canvas.SetLeft(title, NotebookTitleX - used.Left);
            Canvas.SetTop(title, 10 - used.Top);
            sheet.Children.Add(title);
            var date = new TextBlock
            {
                Text = notebookCreated.ToString("yyyy年M月d日 HH:mm"),
                FontSize = 16,
                Foreground = notebookDateBrush
            };
            Canvas.SetLeft(date, NotebookTitleX - used.Left);
            Canvas.SetTop(date, NotebookDateY - used.Top);
            sheet.Children.Add(date);

            if (documentText.Length > 0)
            {
                var body = new TextBlock { Text = documentText.Length > 1200 ? documentText.Substring(0,1200) : documentText,
                    Width = Math.Max(60, used.Width - 102), TextWrapping = TextWrapping.Wrap, FontSize = 20, LineHeight = 40,
                    Foreground = notebookTitleBrush, MaxLines = 8 };
                Canvas.SetLeft(body, 76);
                Canvas.SetTop(body, NotebookHeaderHeight);
                sheet.Children.Add(body);
            }
            var images = new List<Task>();
            for (int index = 0; index < objects.Count; index++)
            {
                bool editingItem = editor != null && editIndex == index;
                AddPreviewObject(editingItem ? edited : objects[index], index);
            }
            if (editor != null && editIndex < 0)
                AddPreviewObject(edited, -1);

            void AddPreviewObject(DrawingObject item, int index)
            {
                if (item == null)
                    return;
                FrameworkElement visual = CreateVisual(item, false);
                if (visual is Image image)
                {
                    if (index >= 0 && index < visuals.Count && visuals[index] is Image existing && existing.Source != null)
                        image.Source = existing.Source;
                    else
                        images.Add(LoadDrawingImageAsync(image, item));
                }
                Canvas.SetLeft(visual, Canvas.GetLeft(visual) - used.Left);
                Canvas.SetTop(visual, Canvas.GetTop(visual) - used.Top);
                sheet.Children.Add(visual);
            }

            await Task.WhenAll(images);
            sheet.RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
            var region = new Canvas
            {
                Width = targetWidth, Height = targetHeight, IsHitTestVisible = false,
                Background = (Brush)Resources["NotebookPaperBrush"],
                Clip = new RectangleGeometry { Rect = new Rect(0, 0, targetWidth, targetHeight) }
            };
            region.Children.Add(sheet);
            // Keep the region in the live tree, under the opaque workspace, for RenderTargetBitmap.
            var staging = new Canvas { IsHitTestVisible = false };
            AutomationProperties.SetAccessibilityView(staging, AccessibilityView.Raw);
            staging.Children.Add(region);
            host.Children.Insert(0, staging);
            try
            {
                host.UpdateLayout();
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(region, 320, 176);
                return bitmap;
            }
            finally
            {
                host.Children.Remove(staging);
            }
        }

        private static JsonObject WriteObject(DrawingObject item)
        {
            var json = new JsonObject
            {
                { "type", JsonValue.CreateStringValue(item.Kind.ToString()) },
                { "x", JsonValue.CreateNumberValue(item.X) },
                { "y", JsonValue.CreateNumberValue(item.Y) },
                { "w", JsonValue.CreateNumberValue(item.W) },
                { "h", JsonValue.CreateNumberValue(item.H) },
                { "width", JsonValue.CreateNumberValue(item.Thickness) },
                { "color", JsonValue.CreateNumberValue((item.Color.R << 16) | (item.Color.G << 8) | item.Color.B) }
            };
            if (item.Color.A < 255)
                json.Add("alpha", JsonValue.CreateNumberValue(item.Color.A));
            if (item.Content != null)
                json.Add("content", JsonValue.CreateStringValue(item.Content));
            if (item.Kind == ObjectKind.Text)
            {
                json.Add("fontFamily", JsonValue.CreateStringValue(string.IsNullOrWhiteSpace(item.FontFamilyName)
                    ? "Segoe UI" : item.FontFamilyName));
                json.Add("fontSize", JsonValue.CreateNumberValue(Clamp(item.FontSize, 12, 96)));
                if (item.OnRule)
                    json.Add("onRule", JsonValue.CreateBooleanValue(true));
            }
            if (item.Samples != null)
            {
                var samples = new JsonArray();
                foreach (var point in item.Samples)
                {
                    samples.Add(JsonValue.CreateNumberValue(Math.Round(point.X, 2)));
                    samples.Add(JsonValue.CreateNumberValue(Math.Round(point.Y, 2)));
                    samples.Add(JsonValue.CreateNumberValue(Math.Round(point.Pressure, 2)));
                }
                json.Add("samples", samples);
            }
            return json;
        }

        internal static void ValidateBackup(string json)
        {
            if (string.IsNullOrEmpty(json))
                return;
            if (json.Length > MaxJsonLength || !JsonObject.TryParse(json, out var record) ||
                Number(record, "version") != 1)
                throw new InvalidDataException();
            var entries = record.GetNamedArray("objects");
            if (entries.Count > MaxObjects || record.GetNamedString("title", "").Length > 160)
                throw new InvalidDataException();
            int samples = 0, imageBytes = 0, images = 0;
            foreach (var entry in entries)
            {
                var item = ReadObject(entry.GetObject());
                if (item == null || (samples += item.Samples?.Count ?? 0) > MaxTotalSamples ||
                    (item.Kind == ObjectKind.Image && (++images > MaxImageCount ||
                        (imageBytes += item.Content.Length) > MaxImagesBase64)))
                    throw new InvalidDataException();
            }
        }

        private static DrawingObject ReadObject(JsonObject json)
        {
            if (!Enum.TryParse(Value(json, "type", JsonValueType.String)?.GetString(), out ObjectKind kind) ||
                !Enum.IsDefined(typeof(ObjectKind), kind))
                return null;
            double coordinateLimit = 1000000000;
            int rgb = (int)Clamp(Number(json, "color", 0x17283A), 0, 0xFFFFFF);
            var item = new DrawingObject
            {
                Kind = kind,
                X = Clamp(Number(json, "x"), -coordinateLimit, coordinateLimit),
                Y = Clamp(Number(json, "y"), -coordinateLimit, coordinateLimit),
                W = Clamp(Number(json, "w", 1), -1000000, 1000000),
                H = Clamp(Number(json, "h", 1), -1000000, 1000000),
                Thickness = Clamp(Number(json, "width", 3), 1, 30),
                Color = Color.FromArgb((byte)Clamp(Number(json, "alpha", 255), 0, 255),
                    (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
            };
            if (!IsSegmentShape(kind) && kind != ObjectKind.Ink)
            {
                item.W = Math.Max(1, item.W);
                item.H = Math.Max(1, item.H);
            }
            if (kind == ObjectKind.Text || kind == ObjectKind.Image)
            {
                item.Content = Value(json, "content", JsonValueType.String)?.GetString();
                if (string.IsNullOrEmpty(item.Content) ||
                    kind == ObjectKind.Text && item.Content.Length > MaxText ||
                    kind == ObjectKind.Image && !IsResizedPng(item.Content))
                    return null;
            }
            if (kind == ObjectKind.Text)
            {
                string family = Value(json, "fontFamily", JsonValueType.String)?.GetString();
                item.FontFamilyName = string.IsNullOrWhiteSpace(family) || family.Length > 64 ? "Segoe UI" : family;
                item.FontSize = Clamp(Number(json, "fontSize", 20), 8, 96);
                item.OnRule = Value(json, "onRule", JsonValueType.Boolean)?.GetBoolean() ?? false;
                if (item.OnRule)
                    item.Content = item.Content.Replace("\r", string.Empty).Replace("\n", string.Empty);
            }
            if (kind == ObjectKind.Ink)
            {
                var points = Value(json, "samples", JsonValueType.Array)?.GetArray();
                if (points == null || points.Count < 3 || points.Count > MaxSamples * 3 || points.Count % 3 != 0)
                    return null;
                item.Samples = new List<Sample>((int)points.Count / 3);
                for (int i = 0; i < points.Count; i += 3)
                {
                    for (int part = 0; part < 3; part++)
                    {
                        if (points[i + part].ValueType != JsonValueType.Number)
                            return null;
                    }
                    item.Samples.Add(new Sample
                    {
                        X = Clamp(points[i].GetNumber(), -1000000, 1000000),
                        Y = Clamp(points[i + 1].GetNumber(), -1000000, 1000000),
                        Pressure = Clamp(points[i + 2].GetNumber(), 0.05, 1)
                    });
                }
            }
            return item;
        }

        private static double Number(JsonObject json, string key, double fallback = 0)
        {
            double value = Value(json, key, JsonValueType.Number)?.GetNumber() ?? fallback;
            return double.IsNaN(value) || double.IsInfinity(value) ? fallback : value;
        }

        private static IJsonValue Value(JsonObject json, string key, JsonValueType type)
        {
            var entry = json.GetNamedValue(key, null);
            return entry?.ValueType == type ? entry : null;
        }

        private void Mode_Click(object sender, RoutedEventArgs e)
        {
            CancelGesture();
            CloseEditor(true);
            if (sender is ToggleButton button && Enum.TryParse(button.Tag as string, out Tool mode))
            {
                // The first click selects a tool. Clicking the already active
                // tool a second time opens its style editor.
                bool alreadyActive = tool == mode;
                SetTool(mode);
                if (alreadyActive && CanSetOptions(mode))
                    ShowToolOptions(mode, button);
            }
        }

        private void SetTool(Tool mode, bool brushChanged = false)
        {
            bool changed = tool != mode;
            if (changed)
                HideObjectMenu();
            tool = mode;
            UpdateBookInput();
            for (int index = 0; index < toolButtons.Length; index++)
            {
                if (toolButtons[index] != null)
                    toolButtons[index].IsChecked = index == (int)mode;
            }
            UpdateBrushSelection();
            if (!IsSelectionTool(mode))
                Select(-1);
            if (changed || brushChanged)
                ToolStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void SelectBrush(InkToolPreset brush)
        {
            if (brush == null)
                return;
            bool changed = activeBrush != brush;
            activeBrush = brush;
            if (changed)
                ApplicationData.Current.LocalSettings.Values[ActiveBrushSetting] = brush.Id;
            SetTool(Tool.Ink, changed);
        }

        private static List<InkToolPreset> LoadBrushes()
        {
            const RadialInkCommand penCommand = RadialInkCommand.Pen;
            const RadialInkCommand markerCommand = RadialInkCommand.Highlighter;
            if (ApplicationData.Current.LocalSettings.Values.ContainsKey(BrushesSetting))
            {
                var loaded = InkToolPreset.Load(BrushesSetting, BrushWidthMaximum);
                loaded.RemoveAll(preset => !IsBrushCommand(preset.Command));
                if (loaded.Count > 0)
                {
                    if (loaded.Count > BrushLimit)
                        loaded.RemoveRange(BrushLimit, loaded.Count - BrushLimit);
                    return loaded;
                }
            }

            var legacy = ReadBrushOptions(Tool.Ink, 0x17283A, 3);
            return new List<InkToolPreset>
            {
                new InkToolPreset(penCommand.ToString(), penCommand, InkToolPreset.StoredLabelFor(penCommand),
                    Opaque(legacy.Color), legacy.Width, legacy.Color.A / 255.0),
                NewBrush(markerCommand, markerCommand.ToString(), InkToolPreset.StoredLabelFor(markerCommand))
            };
        }

        private static bool IsBrushCommand(RadialInkCommand command) =>
            command == RadialInkCommand.Pen || command == RadialInkCommand.Highlighter ||
            Array.IndexOf(ShapeCommands, command) >= 0;

        private static bool IsBuiltInBrush(InkToolPreset brush) =>
            brush.Id == nameof(RadialInkCommand.Pen) || brush.Id == nameof(RadialInkCommand.Highlighter);

        private static InkToolPreset NewBrush(RadialInkCommand command, string id, string name) =>
            new InkToolPreset(id, command, name, InkToolPreset.DefaultColor(command), InkToolPreset.DefaultWidth(command),
                InkToolPreset.DefaultOpacity(command));

        private void InitializeAddBrushMenu()
        {
            addBrushMenu.Closed += async (sender, args) =>
            {
                var brush = addedBrush;
                addedBrush = null;
                if (brush != null)
                {
                    await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        if (IsLoaded && activeBrush == brush)
                            ShowToolOptions(Tool.Ink, AddBrushButton, brush);
                    });
                }
            };
            void AddItem(RadialInkCommand command)
            {
                var item = new MenuFlyoutItem
                {
                    Text = InkToolPreset.LabelFor(command),
                    Icon = InkToolIcon.MenuIcon(command)
                };
                item.Click += (sender, args) => AddBrush(command);
                addBrushMenu.Items.Add(item);
            }
            AddItem(RadialInkCommand.Pen);
            AddItem(RadialInkCommand.Highlighter);
            foreach (var command in ShapeCommands)
                AddItem(command);
        }

        private void AddBrush_Click(object sender, RoutedEventArgs e) => ShowAddBrushMenu(AddBrushButton);

        private void ShowAddBrushMenu(FrameworkElement anchor)
        {
            if (brushes.Count >= BrushLimit)
            {
                ShowNotice("已达到画笔数量上限，请先移除一支自定义画笔。");
                return;
            }
            addBrushMenu.ShowAt(anchor);
        }

        private void AddBrush(RadialInkCommand command)
        {
            if (brushes.Count >= BrushLimit)
                return;

            CancelGesture();
            CloseEditor(true);
            var brush = NewBrush(command, Guid.NewGuid().ToString("N"), NextBrushName(command));
            brushes.Add(brush);
            InkToolPreset.Save(brushes, BrushesSetting);
            RebuildBrushRail();
            SelectBrush(brush);
            RefreshToolStyleColors();
            addedBrush = brush;
        }

        private string NextBrushName(RadialInkCommand command)
        {
            int ordinal = 2;
            string label = InkToolPreset.StoredLabelFor(command);
            string candidate;
            do
                candidate = label + " " + (ordinal++).ToString(CultureInfo.InvariantCulture);
            while (brushes.Exists(preset => preset.Name == candidate));
            return candidate;
        }

        private void InitializeBrushTypePicker()
        {
            AddBrushTypeChoice(RadialInkCommand.Pen);
            AddBrushTypeChoice(RadialInkCommand.Highlighter);
            foreach (var command in ShapeCommands)
                AddBrushTypeChoice(command);
        }

        private void AddBrushTypeChoice(RadialInkCommand command) =>
            BrushTypePicker.Items.Add(new ComboBoxItem { Content = InkToolPreset.LabelFor(command), Tag = command });

        private void BrushType_Changed(object sender, SelectionChangedEventArgs e)
        {
            var previous = editingBrush;
            if (syncingToolOptions || previous == null ||
                !(BrushTypePicker.SelectedItem is ComboBoxItem choice) || !(choice.Tag is RadialInkCommand command) ||
                command == previous.Command || !IsBrushCommand(command))
                return;

            int index = brushes.IndexOf(previous);
            if (index < 0)
                return;

            string generatedName = previous.Id == command.ToString()
                ? InkToolPreset.StoredLabelFor(command) : NextBrushName(command);
            var changed = new InkToolPreset(previous.Id, command, generatedName,
                previous.Color, previous.Width, previous.Opacity);
            brushes[index] = editingBrush = changed;
            if (activeBrush == previous)
                activeBrush = changed;

            // Keep the existing tile alive while its settings are open.
            brushTiles[index].Tag = changed;
            ToolOptionsTitle.Text = changed.DisplayName;
            InkToolPreset.Save(brushes, BrushesSetting);
            UpdateBrushSelection();
            RefreshToolStyleColors();
            ToolStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RebuildBrushRail()
        {
            foreach (var tile in brushTiles)
                ToolRail.Children.Remove(tile);
            brushTiles.Clear();
            var modeStyle = (Style)Resources["ModeButton"];
            foreach (var brush in brushes)
            {
                var button = new ToggleButton { Style = modeStyle, Tag = brush };
                button.Click += BrushTile_Click;
                brushTiles.Add(button);
                ToolRail.Children.Add(button);
            }
            ReconcileToolOrder();
            ApplyToolOrder();
        }

        private void BrushTile_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton button && button.Tag is InkToolPreset brush)
            {
                CancelGesture();
                CloseEditor(true);
                bool alreadyActive = tool == Tool.Ink && activeBrush == brush;
                SelectBrush(brush);
                if (alreadyActive)
                    ShowToolOptions(Tool.Ink, button, brush);
            }
        }

        private void UpdateBrushSelection()
        {
            for (int i = 0; i < brushTiles.Count; i++)
                brushTiles[i].IsChecked = tool == Tool.Ink && activeBrush == brushes[i];
        }

        private void RemoveBrush_Click(object sender, RoutedEventArgs e)
        {
            var brush = editingBrush;
            if (brush == null || IsBuiltInBrush(brush) || !brushes.Remove(brush))
                return;

            ToolOptionsFlyout.Hide();
            if (activeBrush == brush)
            {
                activeBrush = brushes[0];
                ApplicationData.Current.LocalSettings.Values[ActiveBrushSetting] = activeBrush.Id;
            }
            InkToolPreset.Save(brushes, BrushesSetting);
            RebuildBrushRail();
            UpdateBrushSelection();
            RefreshToolStyleColors();
            ToolStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private bool CanSetOptions(Tool mode) => mode == Tool.Ink || brushOptions.ContainsKey(mode);

        private BrushOptions OptionsFor(Tool mode, InkToolPreset brush = null)
        {
            if (mode != Tool.Ink)
                return brushOptions[mode];
            var ink = brush ?? activeBrush;
            return new BrushOptions(ink.StrokeColor, ink.Width);
        }

        private static Color Opaque(Color color) => Color.FromArgb(255, color.R, color.G, color.B);

        private static string BrushSetting(Tool mode) => "CreativeBrush." + mode;

        private static BrushOptions ReadBrushOptions(Tool mode, int defaultRgb, double defaultWidth)
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            if (values.TryGetValue(BrushSetting(mode), out var setting) && setting is ApplicationDataCompositeValue record &&
                record.TryGetValue("color", out var saved) && saved is uint argb &&
                record.TryGetValue("width", out var width) && width is double size)
            {
                return new BrushOptions(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16),
                    (byte)(argb >> 8), (byte)argb), double.IsNaN(size) ? defaultWidth :
                    Clamp(size, mode == Tool.Erase ? 4 : 1, mode == Tool.Erase ? 40 : 30));
            }
            return new BrushOptions(Color.FromArgb(255, (byte)(defaultRgb >> 16),
                (byte)(defaultRgb >> 8), (byte)defaultRgb), defaultWidth);
        }

        private static void SaveBrushOptions(Tool mode, BrushOptions preset)
        {
            var color = preset.Color;
            ApplicationData.Current.LocalSettings.Values[BrushSetting(mode)] = new ApplicationDataCompositeValue
            {
                { "color", ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B },
                { "width", preset.Width }
            };
        }

        private void InitializeSwatches()
        {
            var colors = new[] { 0x17283A, 0x286AD0, 0x19817B, 0x7D51C8, 0xD74867, 0xD88920, 0xFFFFFF };
            var names = new[] { "墨黑", "海蓝", "青绿", "鸢尾紫", "莓红", "琥珀", "白色" };
            for (int i = 0; i < colors.Length; i++)
            {
                int rgb = colors[i];
                var paint = new SolidColorBrush(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
                var button = new Button
                {
                    Style = (Style)Resources["ActionButton"],
                    Width = 28,
                    Height = 30,
                    Content = new Ellipse { Width = 14, Height = 14, Fill = paint },
                    Tag = paint
                };
                AutomationProperties.SetName(button, names[i]);
                ToolTipService.SetToolTip(button, names[i]);
                button.Click += (sender, args) => SetBrushColor(paint.Color);
                ColorSwatches.Children.Add(button);
            }
        }

        private static string ToolLabel(Tool mode)
        {
            switch (mode)
            {
                case Tool.Ink: return "画笔";
                case Tool.Erase: return "橡皮擦";
                case Tool.Line: return "直线";
                case Tool.Rectangle: return "矩形";
                case Tool.Ellipse: return "椭圆";
                case Tool.Arrow: return "箭头";
                default: return "文字";
            }
        }

        private void ShowToolOptions(Tool mode, FrameworkElement anchor, InkToolPreset brush = null)
        {
            editingBrush = mode == Tool.Ink ? brush ?? activeBrush : null;
            var preset = OptionsFor(mode, editingBrush);
            editingTool = mode;
            syncingToolOptions = true;
            bool eraser = mode == Tool.Erase;
            ToolOptionsTitle.Text = editingBrush?.DisplayName ?? ToolLabel(mode);
            BrushTypeOptions.Visibility = editingBrush != null ? Visibility.Visible : Visibility.Collapsed;
            BrushTypePicker.SelectedItem = null;
            if (editingBrush != null)
            {
                foreach (ComboBoxItem choice in BrushTypePicker.Items)
                {
                    if (choice.Tag is RadialInkCommand command && command == editingBrush.Command)
                    {
                        BrushTypePicker.SelectedItem = choice;
                        break;
                    }
                }
            }
            ColorOptions.Visibility = ColorSample.Visibility = OpacityOptions.Visibility =
                eraser ? Visibility.Collapsed : Visibility.Visible;
            RemoveBrushButton.Visibility = editingBrush != null && !IsBuiltInBrush(editingBrush)
                ? Visibility.Visible : Visibility.Collapsed;
            WidthOptions.Visibility = mode == Tool.Text ? Visibility.Collapsed : Visibility.Visible;
            FontOptions.Visibility = mode == Tool.Text ? Visibility.Visible : Visibility.Collapsed;
            if (mode == Tool.Text)
            {
                FontFamilyPicker.SelectedItem = null;
                foreach (ComboBoxItem choice in FontFamilyPicker.Items)
                {
                    if (string.Equals(choice.Tag as string, textFontFamily, StringComparison.OrdinalIgnoreCase))
                    {
                        FontFamilyPicker.SelectedItem = choice;
                        break;
                    }
                }
                FontSizePicker.SelectedItem = null;
                foreach (ComboBoxItem choice in FontSizePicker.Items)
                {
                    if (double.TryParse(choice.Tag as string, NumberStyles.Number, CultureInfo.InvariantCulture,
                        out var value) && Math.Abs(value - textFontSize) < 0.1)
                    {
                        FontSizePicker.SelectedItem = choice;
                        break;
                    }
                }
            }
            WidthLabel.Text = eraser ? "擦除直径" : "粗细";
            AutomationProperties.SetName(WidthSlider, WidthLabel.Text);
            WidthSlider.Minimum = eraser ? 4 : 1;
            WidthSlider.Maximum = eraser ? 40 : BrushWidthMaximum;
            WidthSlider.Value = preset.Width;
            OpacitySlider.Value = Math.Round(preset.Color.A * 100.0 / 255);
            CustomColorButton.IsChecked = false;
            SetCustomColorVisibility(false);
            ColorChooser.Color = Color.FromArgb(255, preset.Color.R, preset.Color.G, preset.Color.B);
            ToolOptionsContent.RequestedTheme = ActualTheme;
            syncingToolOptions = false;
            UpdateToolOptionsPreview(preset);
            ToolOptionsFlyout.ShowAt(anchor);
        }

        private void ToolOptions_Closed(object sender, object args)
        {
            editingTool = null;
            editingBrush = null;
        }

        private void CustomColor_Click(object sender, RoutedEventArgs e) =>
            SetCustomColorVisibility(CustomColorButton.IsChecked == true);

        private void SetCustomColorVisibility(bool open)
        {
            ColorChooser.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            ToolOptionsContent.Width = open ? 254 : 226;
        }

        private void FontFamily_Changed(object sender, SelectionChangedEventArgs e)
        {
            var choice = FontFamilyPicker.SelectedItem as ComboBoxItem;
            var family = choice?.Tag as string;
            if (syncingToolOptions || choice == null || string.IsNullOrWhiteSpace(family))
                return;
            textFontFamily = family;
            ApplicationData.Current.LocalSettings.Values[TextFontFamilySetting] = family;
            if (editor != null)
            {
                editor.FontFamily = new FontFamily(family);
                PositionEditor();
            }
        }

        private void FontSize_Changed(object sender, SelectionChangedEventArgs e)
        {
            var choice = FontSizePicker.SelectedItem as ComboBoxItem;
            double value;
            if (syncingToolOptions || choice == null ||
                !double.TryParse(choice.Tag as string, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
                return;
            textFontSize = Clamp(value, 12, 48);
            ApplicationData.Current.LocalSettings.Values[TextFontSizeSetting] = textFontSize;
            if (editor != null)
            {
                editor.FontSize = textFontSize;
                editItem.FontSize = textFontSize;
                editItem.H = MeasureText(editItem);
                PositionEditor();
            }
        }

        private void ToolColor_Changed(ColorPicker sender, ColorChangedEventArgs args) => SetBrushColor(args.NewColor);

        private void SetBrushColor(Color color)
        {
            if (syncingToolOptions || !editingTool.HasValue || editingTool.Value == Tool.Erase)
                return;
            var preset = OptionsFor(editingTool.Value, editingBrush);
            preset.Color = Color.FromArgb(preset.Color.A, color.R, color.G, color.B);
            syncingToolOptions = true;
            ColorChooser.Color = Color.FromArgb(255, color.R, color.G, color.B);
            syncingToolOptions = false;
            CommitBrushOptions(editingTool.Value, preset);
        }

        private void ToolWidth_Changed(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (syncingToolOptions || !editingTool.HasValue)
                return;
            var preset = OptionsFor(editingTool.Value, editingBrush);
            preset.Width = e.NewValue;
            CommitBrushOptions(editingTool.Value, preset);
        }

        private void ToolOpacity_Changed(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (syncingToolOptions || !editingTool.HasValue || editingTool.Value == Tool.Erase)
                return;
            var preset = OptionsFor(editingTool.Value, editingBrush);
            var color = preset.Color;
            preset.Color = Color.FromArgb((byte)Math.Round(e.NewValue * 255 / 100), color.R, color.G, color.B);
            CommitBrushOptions(editingTool.Value, preset);
        }

        private void CommitBrushOptions(Tool mode, BrushOptions preset)
        {
            if (mode == Tool.Ink)
            {
                var brush = editingBrush ?? activeBrush;
                brush.Color = Opaque(preset.Color);
                brush.Width = preset.Width;
                brush.Opacity = preset.Color.A / 255.0;
                InkToolPreset.Save(brushes, BrushesSetting);
            }
            else
                SaveBrushOptions(mode, preset);
            UpdateToolOptionsPreview(preset);
            RefreshToolStyleColors();
            ToolStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateToolOptionsPreview(BrushOptions preset)
        {
            toolPreview.Color = preset.Color;
            WidthValue.Text = WidthText(preset.Width);
            OpacityValue.Text = Math.Round(preset.Color.A * 100.0 / 255).ToString(CultureInfo.CurrentCulture) + "%";
            foreach (Button swatch in ColorSwatches.Children)
            {
                var color = ((SolidColorBrush)swatch.Tag).Color;
                swatch.BorderBrush = (Brush)Resources[color.R == preset.Color.R && color.G == preset.Color.G &&
                    color.B == preset.Color.B ? "CanvasAccentBrush" : "CanvasButtonBorderBrush"];
            }
        }

        private static string WidthText(double value) => value.ToString("0.#", CultureInfo.CurrentCulture);

        internal void RefreshToolStyleColors()
        {
            for (int i = 0; i < brushTiles.Count; i++)
            {
                var brush = brushes[i];
                SetToolTile(brushTiles[i], brush.Command, brush.DisplayName, brush.Color, brush.Width);
            }
            SetToolTile(Tool.Erase, RadialInkCommand.Eraser);
            SetToolTile(Tool.Line, RadialInkCommand.Line);
            SetToolTile(Tool.Rectangle, RadialInkCommand.Rectangle);
            SetToolTile(Tool.Text, RadialInkCommand.Text);
            SetToolTile(Tool.Ellipse, RadialInkCommand.Ellipse);
            SetToolTile(Tool.Arrow, RadialInkCommand.Arrow);
        }

        private void SetToolTile(Tool mode, RadialInkCommand command)
        {
            var options = brushOptions[mode];
            SetToolTile(toolButtons[(int)mode], command, ToolLabel(mode), options.Color, options.Width);
        }

        private void SetToolTile(ToggleButton button, RadialInkCommand command, string label, Color color, double width)
        {
            var icon = button.Content as InkToolIcon;
            if (icon == null)
                button.Content = icon = new InkToolIcon(36, 30);

            // Keep the icon legible without changing the actual color used on the canvas.
            if (darkContent && Math.Max(color.R, Math.Max(color.G, color.B)) < 72)
                color = ((SolidColorBrush)Resources["CanvasTextBrush"]).Color;
            else if (darkContent)
                color = ContentColor(color);
            else if (Brightness(color) > 180)
            {
                int shift = (int)Brightness(color) - 130;
                color = Color.FromArgb(255, (byte)Math.Max(0, color.R - shift),
                    (byte)Math.Max(0, color.G - shift), (byte)Math.Max(0, color.B - shift));
            }
            string size = command == RadialInkCommand.Text ? "" : WidthText(width);
            icon.Set(command, Opaque(color), size, (Brush)Resources["CanvasMutedBrush"]);
            if (size.Length != 0)
                label += (command == RadialInkCommand.Eraser ? " · 直径 " : " · 粗细 ") + size;
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
        }

        private static double Brightness(Color color) => color.R * .2126 + color.G * .7152 + color.B * .0722;

        private void Viewport_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            viewportClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
            if (!toolDockStrip)
                ToolDock.MaxWidth = Math.Max(0, e.NewSize.Width - 116);
            if (ready)
            {
                UpdateView();
                if (RecoverWhiteboardViewportIfNeeded())
                    NotifyChanged();
            }
        }

        private bool toolDockStrip;

        internal FrameworkElement PreviewTarget => CanvasBody;

        // Keep all named tools in one visual tree, even in full screen.
        internal void SetToolDockStrip(bool strip, double sidebar, double left, double right, double width)
        {
            CanvasBody.Margin = new Thickness(sidebar, !strip && book != null ? 64 : 0, 0, 0);
            ToolDock.Margin = strip ? new Thickness(left, 0, right, 0) : new Thickness(12, 10, 12, 0);
            double available = width - (strip ? left + right : 134);
            bool compact = available < 660;
            AddBrushButton.Width = compact ? (available < 85 ? 30 : 40) : 108;
            AddBrushLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            double remaining = available - AddBrushButton.Width - 5;
            double used = 0;
            foreach (FrameworkElement tile in ToolRail.Children)
            {
                double next = used + (used > 0 ? ToolRail.Spacing : 0) + (double.IsNaN(tile.Width) ? 40 : tile.Width);
                if (next > remaining)
                    break;
                used = next;
            }
            ToolScroll.MaxWidth = Math.Max(40, used);
            if (toolDockStrip == strip)
                return;
            toolDockStrip = strip;
            ToolStripRow.Height = new GridLength(strip ? 54 : 0);
            Grid.SetRow(ToolDock, strip ? 0 : 1);
            ToolDock.Padding = strip ? new Thickness(0, 2, 0, 2) : new Thickness(8, 7, 8, 8);
            ToolDock.HorizontalAlignment = strip ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
            ToolDock.VerticalAlignment = strip ? VerticalAlignment.Center : VerticalAlignment.Top;
            ToolDock.MaxWidth = strip ? double.PositiveInfinity : Math.Max(0, width - 116);
            ToolDock.CornerRadius = new CornerRadius(strip ? 0 : 8);
            ToolDock.BorderThickness = new Thickness(strip ? 0 : 1);
            ToolDock.Background = strip ? null : (Brush)Resources["CanvasChromeBrush"];
        }

        private bool RecoverWhiteboardViewportIfNeeded()
        {
            if (!recoverWhiteboardViewport || !whiteboard || objects.Count == 0 ||
                Viewport.ActualWidth < 1 || Viewport.ActualHeight < 1)
                return false;

            recoverWhiteboardViewport = false;
            Rect visible = new Rect(-camera.X, -camera.Y, Viewport.ActualWidth, Viewport.ActualHeight);
            bool anyVisible = false;
            bool hasBounds = false;
            double left = 0;
            double top = 0;
            double right = 0;
            double bottom = 0;
            foreach (var item in objects)
            {
                Rect bounds = Bounds(item);
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    continue;

                if (!hasBounds)
                {
                    left = bounds.Left;
                    top = bounds.Top;
                    right = bounds.Right;
                    bottom = bounds.Bottom;
                    hasBounds = true;
                }
                else
                {
                    left = Math.Min(left, bounds.Left);
                    top = Math.Min(top, bounds.Top);
                    right = Math.Max(right, bounds.Right);
                    bottom = Math.Max(bottom, bounds.Bottom);
                }

                if (bounds.Left < visible.Right && bounds.Right > visible.Left &&
                    bounds.Top < visible.Bottom && bounds.Bottom > visible.Top)
                    anyVisible = true;
            }

            if (!hasBounds || anyVisible)
                return false;

            camera = new Point(
                Viewport.ActualWidth / 2 - (left + right) / 2,
                Viewport.ActualHeight / 2 - (top + bottom) / 2);
            UpdateView();
            return true;
        }

        private void Viewport_ManipulationStarting(object sender, ManipulationStartingRoutedEventArgs e)
        {
            if (!notebookMode)
            {
                e.Mode = ManipulationModes.None;
                return;
            }

            notebookManipulating = true;
            e.Mode = ManipulationModes.Scale;
            e.Handled = true;
        }

        private void Viewport_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (!notebookMode || !notebookManipulating || e.Delta.Scale <= 0)
                return;

            Point anchor = e.Position;
            Point worldAnchor = World(anchor);
            double nextZoom = Clamp(notebookZoom * e.Delta.Scale, 0.55, 3.2);
            if (Math.Abs(nextZoom - notebookZoom) < 0.0001)
                return;

            notebookZoom = nextZoom;
            camera = new Point(anchor.X - worldAnchor.X * notebookZoom,
                anchor.Y - worldAnchor.Y * notebookZoom);

            // A deliberate pinch is allowed to reveal more paper. Ordinary
            // wheel scrolling never calls this expansion path.
            double visibleRight = (Viewport.ActualWidth - camera.X) / notebookZoom;
            double visibleBottom = (Viewport.ActualHeight - camera.Y) / notebookZoom;
            EnsureNotebookCapacity(new Rect(Math.Max(0, visibleRight - NotebookExpandThreshold),
                Math.Max(0, visibleBottom - NotebookExpandThreshold),
                NotebookExpandThreshold, NotebookExpandThreshold), true);
            UpdateView();
            e.Handled = true;
        }

        private void Viewport_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            if (!notebookManipulating)
                return;
            notebookManipulating = false;
            UpdateView();
            NotifyChanged();
            e.Handled = true;
        }

        private void UpdateView()
        {
            double width = Viewport.ActualWidth;
            double height = Viewport.ActualHeight;
            double previousScale = SceneScale.ScaleX;
            if (whiteboard)
            {
                origin = camera;
                SceneScale.ScaleX = 1;
                SceneScale.ScaleY = 1;
            }
            else
            {
                double fillWidth = Math.Ceiling(width / Math.Max(0.01, notebookZoom));
                if (fillWidth > notebookWidth)
                {
                    notebookWidth = Math.Min(NotebookMaxExtent, fillWidth);
                    UpdateNotebookSurface();
                }
                double horizontalRange = Math.Max(0, notebookWidth * notebookZoom - width);
                double verticalRange = Math.Max(0, notebookHeight * notebookZoom - height);
                camera = new Point(Clamp(camera.X, -horizontalRange, 0), Clamp(camera.Y, -verticalRange, 0));
                // Notebook pages begin at the viewport's top-left corner. The
                // camera remains negative while scrolling, so ordinary scrolling
                // never creates new paper.
                origin = camera;
                SceneScale.ScaleX = notebookZoom;
                SceneScale.ScaleY = notebookZoom;
                EnsureNotebookRulesForViewport(width, height);
            }
            if (!syncingDocument) SendBookLayout(true);
            SceneTranslation.X = origin.X;
            SceneTranslation.Y = origin.Y;
            if (selected >= 0 && previousScale != SceneScale.ScaleX)
                UpdateSelection(gesture == Gesture.Resize || gesture == Gesture.Move ? active : objects[selected]);
            if (editor != null)
                PositionEditor();
        }

        private Point World(Point viewportPoint, bool clampToPaper = false)
        {
            double scale = whiteboard ? 1 : Math.Max(0.01, notebookZoom);
            double x = (viewportPoint.X - origin.X) / scale;
            double y = (viewportPoint.Y - origin.Y) / scale;
            if (!whiteboard && clampToPaper)
                return new Point(Clamp(x, 0, notebookWidth), Clamp(y, 0, notebookHeight));
            return new Point(x, y);
        }

        private bool OnSheet(Point position) => whiteboard ||
            position.X >= 0 && position.Y >= 0 && position.X <= notebookWidth && position.Y <= notebookHeight;

        private void Home_Click(object sender, RoutedEventArgs e)
        {
            CancelGesture();
            CloseEditor(true);
            camera = new Point(0, 0);
            UpdateView();
            NotifyChanged();
        }

        // The rail keeps no visible scrollbar, and a ScrollViewer never turns a
        // vertical wheel notch into horizontal travel. Route the wheel ourselves
        // so tiles that no longer fit stay reachable with a plain mouse.
        private void ToolScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (tileDragging || ToolScroll.ScrollableWidth <= 0)
                return;
            var properties = e.GetCurrentPoint(ToolScroll).Properties;
            // Tilt wheels and trackpad swipes already arrive as horizontal input
            // that the ScrollViewer pans on its own; leave those alone.
            if (properties.IsHorizontalMouseWheel)
                return;
            double delta = properties.MouseWheelDelta;
            if (delta == 0)
                return;
            double offset = Clamp(ToolScroll.HorizontalOffset - delta, 0, ToolScroll.ScrollableWidth);
            if (offset == ToolScroll.HorizontalOffset)
                return;
            ToolScroll.ChangeView(offset, null, null, true);
            e.Handled = true;
        }

        private void Viewport_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            if (capturedPointer.HasValue || editor != null)
                return;
            var point = e.GetCurrentPoint(Viewport);
            double amount = point.Properties.MouseWheelDelta * 0.67;
            bool horizontal = point.Properties.IsHorizontalMouseWheel || Down(VirtualKey.Shift);
            camera = horizontal ? new Point(camera.X + amount, camera.Y) : new Point(camera.X, camera.Y + amount);
            UpdateView();
            NotifyChanged();
            e.Handled = true;
        }

        private void Viewport_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!ready || capturedPointer.HasValue || InsideEditor(e.OriginalSource as DependencyObject))
                return;
            LeaveTable();
            // Handle the right button before any tool-specific branch, including
            // the notebook's pending single-click path below.
            if (BeginObjectMenu(e))
                return;
            HideObjectMenu();
            // A click outside an active text editor commits that edit and
            // ends the interaction. It must not also create a second editor
            // at the clicked location.
            if (editor != null)
            {
                CloseEditor(true);
                e.Handled = true;
                return;
            }
            var point = e.GetCurrentPoint(Viewport);
            var type = point.PointerDevice.PointerDeviceType;
            if (type == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed)
                return;

            CloseEditor(true);
            Point location = World(point.Position);
            bool eraserTip = type == PointerDeviceType.Pen && point.Properties.IsEraser;
            // A visible handle owns the press before a tool can start drawing,
            // panning, editing text, or waiting for a pen/touch long press.
            if (!eraserTip && !point.Properties.IsMiddleButtonPressed && BeginResize(location))
            {
                if (!Viewport.CapturePointer(e.Pointer))
                {
                    EndGesture(false);
                    return;
                }
                capturedPointer = point.PointerId;
                pointerStart = point.Position;
                if (type == PointerDeviceType.Mouse) dragPollTimer.Start();
                FocusHost.Focus(FocusState.Pointer);
                e.Handled = true;
                return;
            }
            int pointerHit = tool == Tool.Pan ? FindObject(location, false) : -1;
            bool pan = point.Properties.IsMiddleButtonPressed ||
                whiteboard && type == PointerDeviceType.Touch && !IsSelectionTool(tool) && tool != Tool.Text;
            if (tool == Tool.Pan)
                pan = point.Properties.IsMiddleButtonPressed || whiteboard && pointerHit < 0;
            if (!pan && !eraserTip && notebookMode && (tool == Tool.Text || tool == Tool.Pan) &&
                TitleHit(location))
            {
                FocusTitle();
                e.Handled = true;
                return;
            }
            FocusHost.Focus(FocusState.Pointer);
            if (!pan && !OnSheet(location))
                return;

            if (!pan && !eraserTip && notebookMode && (tool == Tool.Text || tool == Tool.Pan))
            {
                if (!Viewport.CapturePointer(e.Pointer)) return;
                capturedPointer = point.PointerId;
                pointerStart = point.Position;
                pointerUndecided = true;
                if (type == PointerDeviceType.Mouse) dragPollTimer.Start();
                gesture = Gesture.None;
                pendingNotebookClick = location;
                pendingNotebookHit = FindObject(location, false);
                e.Handled = true;
                return;
            }
            if (!pan && !eraserTip && tool == Tool.Text)
            {
                int hit = FindObject(location, false);
                if (hit >= 0 && objects[hit].Kind == ObjectKind.Text)
                    StartEditor(location, hit);
                else
                    StartEditor(location, -1);
                e.Handled = true;
                return;
            }
            if (!Viewport.CapturePointer(e.Pointer))
                return;

            capturedPointer = point.PointerId;
            pointerStart = point.Position;
            if (type == PointerDeviceType.Mouse) dragPollTimer.Start();
            int hitObject = !pan && IsSelectionTool(tool) ? FindObject(location, false) : -1;
            bool holdToDrag = !pan && !eraserTip && IsSelectionTool(tool) &&
                (type == PointerDeviceType.Touch || type == PointerDeviceType.Pen) &&
                hitObject >= 0;
            if (holdToDrag)
            {
                // Touching an object starts a delayed drag. A quick tap remains
                // a selection click, while a held touch or pen begins moving it.
                gesture = Gesture.None;
                longPressTarget = hitObject;
                longPressPending = true;
                longPressTimer.Stop();
                longPressTimer.Start();
                e.Handled = true;
                return;
            }
            if (pan)
            {
                gesture = Gesture.Pan;
                cameraStart = camera;
            }
            else if (eraserTip || tool == Tool.Erase)
            {
                Select(-1);
                gesture = Gesture.Erase;
                EraseAt(location);
            }
            else if (IsSelectionTool(tool))
            {
                BeginRegionInteraction(location);
            }
            else if (tool == Tool.Pan && pointerHit >= 0)
            {
                Select(pointerHit);
                gesture = Gesture.Move;
                active = objects[selected].Copy();
                activeVisual = visuals[selected];
                UpdateSelection(active);
            }
            else if (objects.Count < MaxObjects)
            {
                if (selected >= 0) Select(-1);
                gesture = Gesture.Draw;
                var preset = OptionsFor(tool);
                Tool drawingMode = tool == Tool.Ink ? CreativeToolFor(activeBrush.Command) ?? Tool.Ink : tool;
                active = new DrawingObject
                {
                    Kind = DrawingKind(drawingMode),
                    X = location.X,
                    Y = location.Y,
                    Thickness = preset.Width,
                    Color = preset.Color
                };
                if (active.Kind == ObjectKind.Ink)
                {
                    pressureSensitiveInk = activeBrush.Command == RadialInkCommand.Pen;
                    active.Samples = new List<Sample>();
                    AddSample(point);
                }
                activeVisual = CreateVisual(active);
                Preview.Children.Add(activeVisual);
            }
            else
            {
                ShowNotice("画布中的对象已达到上限。");
            }
            e.Handled = true;
        }

        // Live cursor in viewport space, independent of pointer event routing.
        private Point LiveViewportPoint()
        {
            var cursor = CoreWindow.GetForCurrentThread().PointerPosition;
            var origin = Viewport.TransformToVisual(null).TransformPoint(new Point(0, 0));
            return new Point(cursor.X - origin.X, cursor.Y - origin.Y);
        }

        private void DragToPoint(Point position)
        {
            if (pointerUndecided)
            {
                double pdx = position.X - pointerStart.X;
                double pdy = position.Y - pointerStart.Y;
                if (pdx * pdx + pdy * pdy < PointerDragThreshold * PointerDragThreshold)
                    return;
                pointerUndecided = false;
                int hit = FindObject(World(pointerStart), false);
                if (hit >= 0)
                {
                    Select(hit);
                    gesture = Gesture.Move;
                    active = objects[selected].Copy();
                    activeVisual = visuals[selected];
                    UpdateSelection(active);
                }
                else
                {
                    gesture = Gesture.Pan;
                    cameraStart = camera;
                }
            }
            switch (gesture)
            {
                case Gesture.Move:
                    var original = objects[selected];
                    double moveScale = whiteboard ? 1 : Math.Max(0.01, notebookZoom);
                    active.X = original.X + (position.X - pointerStart.X) / moveScale;
                    active.Y = original.Y + (position.Y - pointerStart.Y) / moveScale;
                    KeepOnSheet(active);
                    PositionVisual(activeVisual, active);
                    UpdateSelection(active);
                    break;
                case Gesture.Resize:
                    double resizeScale = whiteboard ? 1 : Math.Max(0.01, notebookZoom);
                    Resize(active, objects[selected], (position.X - pointerStart.X) / resizeScale,
                        (position.Y - pointerStart.Y) / resizeScale);
                    UpdateVisual(activeVisual, active);
                    UpdateSelection(active);
                    break;
                case Gesture.Pan:
                    camera = new Point(cameraStart.X + position.X - pointerStart.X,
                        cameraStart.Y + position.Y - pointerStart.Y);
                    UpdateView();
                    break;
            }
        }

        private void Viewport_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (capturedPointer != e.Pointer.PointerId)
                return;
            var point = e.GetCurrentPoint(Viewport);
            // Pointer move events can arrive coalesced or with stale coordinates;
            // the live cursor is authoritative for drag decisions.
            Point position = point.PointerDevice.PointerDeviceType == PointerDeviceType.Mouse
                ? LiveViewportPoint()
                : point.Position;
            DragToPoint(position);
            if (longPressPending)
            {
                // Ignore small touch jitter while waiting for the hold. Moving
                // before the hold cancels the pending drag without drawing.
                double dx = position.X - pointerStart.X;
                double dy = position.Y - pointerStart.Y;
                if (dx * dx + dy * dy > 64)
                {
                    longPressTimer.Stop();
                    longPressPending = false;
                    longPressTarget = -1;
                }
                return;
            }
            switch (gesture)
            {
                case Gesture.SelectRegion:
                    var regionPoints = e.GetIntermediatePoints(Viewport);
                    for (int index = regionPoints.Count - 1; index >= 0; index--)
                        ExtendRegionOutline(World(regionPoints[index].Position, true));
                    RenderRegionOutline();
                    break;
                case Gesture.MoveRegion:
                    double regionScale = whiteboard ? 1 : Math.Max(0.01, notebookZoom);
                    MoveRegionPreview((position.X - pointerStart.X) / regionScale,
                        (position.Y - pointerStart.Y) / regionScale);
                    break;
                case Gesture.Draw:
                    if (active.Kind == ObjectKind.Ink)
                    {
                        var points = e.GetIntermediatePoints(Viewport);
                        for (int index = points.Count - 1; index >= 0; index--)
                            AddSample(points[index]);
                    }
                    else
                    {
                        if (notebookMode)
                        {
                            Point raw = World(position);
                            EnsureNotebookCapacity(new Rect(raw.X, raw.Y, 0, 0), true);
                        }
                        Point from = World(pointerStart, true);
                        Point to = World(position, true);
                        bool segment = IsSegmentShape(active.Kind);
                        active.X = segment ? from.X : Math.Min(from.X, to.X);
                        active.Y = segment ? from.Y : Math.Min(from.Y, to.Y);
                        active.W = segment ? to.X - from.X : Math.Abs(to.X - from.X);
                        active.H = segment ? to.Y - from.Y : Math.Abs(to.Y - from.Y);
                    }
                    UpdateVisual(activeVisual, active);
                    break;
                case Gesture.Erase:
                    var erasePoints = e.GetIntermediatePoints(Viewport);
                    for (int index = erasePoints.Count - 1; index >= 0; index--)
                        EraseAt(World(erasePoints[index].Position));
                    break;
            }
            e.Handled = true;
        }

        private void Viewport_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (capturedPointer != e.Pointer.PointerId)
                return;
            Viewport_PointerMoved(sender, e);
            EndGesture(true);
            Viewport.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }

        private void Viewport_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (capturedPointer == e.Pointer.PointerId)
                EndGesture(false);
        }

        private void CancelGesture()
        {
            if (!capturedPointer.HasValue)
                return;
            EndGesture(false);
            Viewport.ReleasePointerCaptures();
        }

        private void EndGesture(bool save)
        {
            Gesture completed = gesture;
            bool wasLongPressPending = longPressPending;
            int pendingTarget = longPressTarget;
            longPressTimer.Stop();
            longPressPending = false;
            dragPollTimer.Stop();
            longPressTarget = -1;
            bool tapped = pointerUndecided && save;
            pointerUndecided = false;
            gesture = Gesture.None;
            capturedPointer = null;
            if (tapped && pendingNotebookHit >= 0 && pendingNotebookHit < objects.Count)
            {
                if (objects[pendingNotebookHit].Kind == ObjectKind.Text)
                    StartEditor(pendingNotebookClick, pendingNotebookHit, false);
                else Select(pendingNotebookHit);
            }
            else if (completed == Gesture.None && wasLongPressPending && save &&
                pendingTarget >= 0 && pendingTarget < objects.Count)
            {
                // A short tap on an object selects it; only the timer callback
                // changes the gesture to Move.
                Select(pendingTarget);
            }
            else if (completed == Gesture.SelectRegion)
                FinishRegionOutline(save);
            else if (completed == Gesture.MoveRegion)
                FinishRegionMove(save);
            else if (completed == Gesture.Draw)
            {
                Preview.Children.Remove(activeVisual);
                if (save && (active.Kind == ObjectKind.Ink || Math.Abs(active.W) + Math.Abs(active.H) >= 2))
                {
                    if (active.Kind == ObjectKind.Ink && SampleCount() + active.Samples.Count > MaxTotalSamples)
                        ShowNotice("画布中的笔迹已达到上限。");
                    else
                    {
                        Append(active, false);
                        if (active.Kind != ObjectKind.Ink)
                            Select(objects.Count - 1);
                    }
                }
                else if (save && active.Kind != ObjectKind.Ink)
                {
                    // A tap with a shape tool can pick up an earlier shape
                    // without creating a second, near-zero-size shape.
                    Select(FindObject(World(pointerStart), false));
                }
            }
            else if (completed == Gesture.Move || completed == Gesture.Resize)
            {
                var original = objects[selected];
                if (save && (active.X != original.X || active.Y != original.Y || active.W != original.W ||
                    active.H != original.H))
                {
                    Remember();
                    objects[selected] = active;
                    TrackNotebookEdit(active);
                    NotifyChanged();
                }
                else
                {
                    UpdateVisual(activeVisual, original);
                    UpdateSelection(original);
                }
            }
            else if (completed == Gesture.Pan)
            {
                if (!save)
                {
                    camera = cameraStart;
                    UpdateView();
                }
                else if (camera.X != cameraStart.X || camera.Y != cameraStart.Y)
                {
                    NotifyChanged();
                }
            }
            else if (completed == Gesture.Erase && eraseStart != null)
            {
                if (save)
                {
                    Remember(eraseStart);
                    if (notebookMode && erasePreviewFocus.HasValue)
                        notebookPreviewFocus = ClampToSheet(erasePreviewFocus.Value);
                    NotifyChanged();
                }
                else
                {
                    LoadSnapshot(eraseStart);
                }
            }
            eraseStart = null;
            erasePreviewFocus = null;
            active = null;
            activeVisual = null;
        }

        private void AddSample(PointerPoint point)
        {
            var samples = active.Samples;
            if (notebookMode)
            {
                Point raw = World(point.Position);
                EnsureNotebookCapacity(new Rect(raw.X, raw.Y, 0, 0), true);
            }
            Point now = World(point.Position, true);
            double x = now.X - active.X;
            double y = now.Y - active.Y;
            double pressure = pressureSensitiveInk && point.PointerDevice.PointerDeviceType == PointerDeviceType.Pen
                ? Clamp(point.Properties.Pressure, 0.05, 1) : 0.66;
            if (samples.Count > 0)
            {
                var last = samples[samples.Count - 1];
                if (Math.Abs(last.X - x) + Math.Abs(last.Y - y) < 0.65)
                    return;
            }
            var sample = new Sample { X = x, Y = y, Pressure = pressure };
            if (samples.Count == MaxSamples)
                samples[samples.Count - 1] = sample;
            else
                samples.Add(sample);
        }

        private int SampleCount()
        {
            int count = 0;
            foreach (var item in objects)
                count += item.Samples?.Count ?? 0;
            return count;
        }

        private void EraseAt(Point location)
        {
            int hit = FindObject(location, true);
            if (hit < 0)
                return;
            if (eraseStart == null)
                eraseStart = objects.ToArray();
            if (notebookMode)
                erasePreviewFocus = location;
            Objects.Children.Remove(visuals[hit]);
            visuals.RemoveAt(hit);
            objects.RemoveAt(hit);
        }

        private void KeepOnSheet(DrawingObject item)
        {
            if (whiteboard)
                return;
            Rect bounds = CapacityBounds(item);
            EnsureNotebookCapacity(bounds, notebookMode);
            bounds = Bounds(item);
            if (bounds.Left < 0)
                item.X -= bounds.Left;
            if (bounds.Top < 0)
                item.Y -= bounds.Top;
            if (notebookMode && item.Y < NotebookHeaderHeight)
                item.Y = NotebookHeaderHeight;
            // Notebook objects are allowed to reach the newly grown right and
            // bottom edges. Only negative coordinates are clamped back in.
        }

        private void Resize(DrawingObject item, DrawingObject original, double dx, double dy)
        {
            if (IsSegmentShape(item.Kind) || item.Kind == ObjectKind.Rectangle || item.Kind == ObjectKind.Ellipse)
            {
                var start = new Point(original.X, original.Y);
                var end = new Point(original.X + original.W, original.Y + original.H);
                if (notebookMode)
                {
                    var handle = PageMarkGeometry.HandlePosition(resizeHandle, start, end);
                    dx = Clamp(dx, Math.Min(0, -handle.X), NotebookMaxExtent - handle.X);
                    dy = Clamp(dy, Math.Min(0, NotebookHeaderHeight - handle.Y), NotebookMaxExtent - handle.Y);
                }
                if (IsSegmentShape(item.Kind))
                {
                    if (resizeHandle == ShapeHandle.Start)
                        start = new Point(start.X + dx, start.Y + dy);
                    else
                        end = new Point(end.X + dx, end.Y + dy);
                    item.X = start.X;
                    item.Y = start.Y;
                    item.W = end.X - start.X;
                    item.H = end.Y - start.Y;
                }
                else
                {
                    var box = PageMarkGeometry.ResizeBox(resizeHandle, new Rect(start, end), dx, dy);
                    item.X = box.Left;
                    item.Y = box.Top;
                    item.W = box.Width;
                    item.H = box.Height;
                }
                if (notebookMode) EnsureNotebookCapacity(CapacityBounds(item), true);
                return;
            }
            const double maxSize = 1000000;
            if (item.Kind == ObjectKind.Image)
            {
                double initialLength = original.W * original.W + original.H * original.H;
                double ratio = 1 + (dx * original.W + dy * original.H) / Math.Max(1, initialLength);
                ratio = Clamp(ratio, 12 / Math.Max(original.W, original.H),
                    Math.Min(maxSize / original.W, maxSize / original.H));
                item.W = original.W * ratio;
                item.H = original.H * ratio;
            }
            else
            {
                item.W = Clamp(original.W + dx, 60, maxSize);
                item.H = MeasureText(item);
                KeepOnSheet(item);
            }
        }

        private static ObjectKind DrawingKind(Tool mode)
        {
            switch (mode)
            {
                case Tool.Line: return ObjectKind.Line;
                case Tool.Rectangle: return ObjectKind.Rectangle;
                case Tool.Ellipse: return ObjectKind.Ellipse;
                case Tool.Arrow: return ObjectKind.Arrow;
                default: return ObjectKind.Ink;
            }
        }

        private static bool IsSegmentShape(ObjectKind kind) => kind == ObjectKind.Line || kind == ObjectKind.Arrow;

        private static IReadOnlyList<Point> ArrowPoints(DrawingObject item) => PageMarkGeometry.Build(
            RadialInkCommand.Arrow, new Point(0, 0), new Point(item.W, item.H), null, item.Thickness);

        private static Rect Bounds(DrawingObject item)
        {
            double left = Math.Min(0, item.W);
            double top = Math.Min(0, item.H);
            double right = Math.Max(0, item.W);
            double bottom = Math.Max(0, item.H);
            if (item.Kind == ObjectKind.Ink)
            {
                foreach (var sample in item.Samples)
                {
                    left = Math.Min(left, sample.X);
                    right = Math.Max(right, sample.X);
                    top = Math.Min(top, sample.Y);
                    bottom = Math.Max(bottom, sample.Y);
                }
            }
            else if (item.Kind == ObjectKind.Arrow)
            {
                foreach (var point in ArrowPoints(item))
                {
                    left = Math.Min(left, point.X);
                    top = Math.Min(top, point.Y);
                    right = Math.Max(right, point.X);
                    bottom = Math.Max(bottom, point.Y);
                }
            }
            double pad = item.Kind == ObjectKind.Text || item.Kind == ObjectKind.Image ? 0 : item.Thickness;
            return new Rect(item.X + left - pad, item.Y + top - pad,
                Math.Max(1, right - left + pad * 2), Math.Max(1, bottom - top + pad * 2));
        }

        private int FindObject(Point where, bool erase)
        {
            double padding = erase ? brushOptions[Tool.Erase].Width / 2 : 7;
            for (int index = objects.Count - 1; index >= 0; index--)
            {
                var item = objects[index];
                if (erase && (item.Kind == ObjectKind.Text || item.Kind == ObjectKind.Image))
                    continue;
                Rect bounds = Bounds(item);
                // Rule text owns exactly its own line: a taller hit box would
                // steal clicks aimed at the next rule.
                double vpad = padding;
                if (item.Kind == ObjectKind.Text && item.OnRule)
                {
                    bounds.Height = Math.Min(bounds.Height, NotebookRuleSpacing);
                    vpad = 0;
                }
                if (where.X < bounds.Left - padding || where.X > bounds.Right + padding ||
                    where.Y < bounds.Top - vpad || where.Y > bounds.Bottom + vpad)
                    continue;
                double x = where.X - item.X, y = where.Y - item.Y;
                double tolerance = item.Thickness / 2 + padding;
                if (item.Kind == ObjectKind.Line)
                {
                    if (SegmentDistance(x, y, 0, 0, item.W, item.H) > tolerance * tolerance)
                        continue;
                }
                else if (item.Kind == ObjectKind.Arrow)
                {
                    if (!NearSegments(ArrowPoints(item), x, y, tolerance))
                        continue;
                }
                else if (item.Kind == ObjectKind.Ink)
                {
                    bool found = false;
                    var previous = item.Samples[0];
                    foreach (var point in item.Samples)
                    {
                        if (SegmentDistance(x, y, previous.X, previous.Y, point.X, point.Y) <= tolerance * tolerance)
                        {
                            found = true;
                            break;
                        }
                        previous = point;
                    }
                    if (!found)
                        continue;
                }
                else if (erase && item.Kind == ObjectKind.Rectangle &&
                    x > tolerance && x < item.W - tolerance && y > tolerance && y < item.H - tolerance)
                {
                    continue;
                }
                else if (erase && item.Kind == ObjectKind.Ellipse)
                {
                    Point start = new Point(0, 0);
                    Point end = new Point(item.W, item.H);
                    if (!NearSegments(PageMarkGeometry.Build(RadialInkCommand.Ellipse, start, end, null, item.Thickness),
                        x, y, tolerance))
                        continue;
                }
                return index;
            }
            return -1;
        }

        private static bool NearSegments(IReadOnlyList<Point> points, double x, double y, double tolerance)
        {
            for (int i = 1; i < points.Count; i++)
            {
                var before = points[i - 1];
                var after = points[i];
                if (SegmentDistance(x, y, before.X, before.Y, after.X, after.Y) <= tolerance * tolerance)
                    return true;
            }
            return false;
        }

        private static double SegmentDistance(double x, double y, double ax, double ay, double bx, double by)
        {
            double dx = bx - ax, dy = by - ay;
            double length = dx * dx + dy * dy;
            double fraction = length == 0 ? 0 : Clamp(((x - ax) * dx + (y - ay) * dy) / length, 0, 1);
            double px = x - ax - fraction * dx, py = y - ay - fraction * dy;
            return px * px + py * py;
        }

        private FrameworkElement CreateVisual(DrawingObject item, bool loadStoredImage = true)
        {
            FrameworkElement visual;
            var paint = new SolidColorBrush(ContentColor(item.Color));
            switch (item.Kind)
            {
                case ObjectKind.Text:
                    visual = new TextBlock
                    {
                        Text = item.Content,
                        Foreground = paint,
                        TextWrapping = item.OnRule ? TextWrapping.NoWrap : TextWrapping.Wrap,
                        FontFamily = EffectiveFontFamily(item),
                        FontSize = item.FontSize > 0 ? item.FontSize : 20
                    };
                    break;
                case ObjectKind.Image:
                    var image = new Image { Stretch = Stretch.Uniform };
                    if (loadStoredImage)
                        _ = LoadDrawingImageAsync(image, item);
                    visual = image;
                    break;
                case ObjectKind.Rectangle:
                    visual = new Rectangle { Stroke = paint, StrokeThickness = item.Thickness };
                    break;
                case ObjectKind.Ellipse:
                    visual = new Ellipse { Stroke = paint, StrokeThickness = item.Thickness };
                    break;
                case ObjectKind.Line:
                    visual = new Line { Stroke = paint, StrokeThickness = item.Thickness,
                        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                    break;
                case ObjectKind.Arrow:
                    visual = new Path
                    {
                        Stroke = paint, StrokeThickness = item.Thickness, StrokeLineJoin = PenLineJoin.Round,
                        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
                    };
                    break;
                default:
                    visual = new Path { Fill = paint };
                    break;
            }
            UpdateVisual(visual, item);
            return visual;
        }

        private static void PositionVisual(FrameworkElement visual, DrawingObject item)
        {
            if (IsSegmentShape(item.Kind) || item.Kind == ObjectKind.Ink)
            {
                Rect bounds = Bounds(item);
                Canvas.SetLeft(visual, bounds.Left);
                Canvas.SetTop(visual, bounds.Top);
            }
            else
            {
                Canvas.SetLeft(visual, item.X);
                Canvas.SetTop(visual, item.Y);
            }
        }

        private static void UpdateVisual(FrameworkElement visual, DrawingObject item)
        {
            PositionVisual(visual, item);
            Rect bounds = Bounds(item);
            if (visual is Line line)
            {
                line.X1 = item.X - bounds.Left;
                line.Y1 = item.Y - bounds.Top;
                line.X2 = line.X1 + item.W;
                line.Y2 = line.Y1 + item.H;
            }
            else if (visual is Path path)
            {
                Point offset = new Point(item.X - bounds.Left, item.Y - bounds.Top);
                path.Data = item.Kind == ObjectKind.Arrow ? ArrowOutline(item, offset) : InkOutline(item, offset);
            }
            bool useBounds = IsSegmentShape(item.Kind) || item.Kind == ObjectKind.Ink;
            visual.Width = useBounds ? bounds.Width : Math.Max(1, item.W);
            visual.Height = useBounds ? bounds.Height : Math.Max(1, item.H);
        }

        private static Geometry ArrowOutline(DrawingObject item, Point offset)
        {
            var points = ArrowPoints(item);
            var tail = new PolyLineSegment();
            for (int i = 1; i < points.Count; i++)
                tail.Points.Add(new Point(points[i].X + offset.X, points[i].Y + offset.Y));
            var figure = new PathFigure { StartPoint = offset, IsFilled = false };
            figure.Segments.Add(tail);
            var geometry = new PathGeometry();
            geometry.Figures.Add(figure);
            return geometry;
        }

        private static Geometry InkOutline(DrawingObject item, Point offset)
        {
            var samples = item.Samples;
            if (samples.Count == 1)
            {
                var point = samples[0];
                double radius = InkRadius(item, point);
                return new EllipseGeometry { Center = new Point(offset.X + point.X, offset.Y + point.Y),
                    RadiusX = radius, RadiusY = radius };
            }
            var left = new Point[samples.Count];
            var right = new Point[samples.Count];
            for (int index = 0; index < samples.Count; index++)
            {
                var from = samples[Math.Max(0, index - 1)];
                var to = samples[Math.Min(samples.Count - 1, index + 1)];
                double dx = to.X - from.X, dy = to.Y - from.Y;
                double length = Math.Max(0.01, Math.Sqrt(dx * dx + dy * dy));
                var point = samples[index];
                double radius = InkRadius(item, point);
                double sideX = dy / length * radius, sideY = dx / length * radius;
                left[index] = new Point(offset.X + point.X - sideX, offset.Y + point.Y + sideY);
                right[index] = new Point(offset.X + point.X + sideX, offset.Y + point.Y - sideY);
            }
            int final = samples.Count - 1;
            var figure = new PathFigure { StartPoint = left[0], IsClosed = true, IsFilled = true };
            var along = new PolyLineSegment();
            for (int index = 1; index <= final; index++)
                along.Points.Add(left[index]);
            figure.Segments.Add(along);
            figure.Segments.Add(Cap(right[final], InkRadius(item, samples[final])));
            var back = new PolyLineSegment();
            for (int index = final - 1; index >= 0; index--)
                back.Points.Add(right[index]);
            figure.Segments.Add(back);
            figure.Segments.Add(Cap(left[0], InkRadius(item, samples[0])));
            var outline = new PathGeometry { FillRule = FillRule.Nonzero };
            outline.Figures.Add(figure);
            return outline;
        }

        private static double InkRadius(DrawingObject item, Sample point) =>
            item.Thickness * (0.22 + 0.43 * point.Pressure);

        private static ArcSegment Cap(Point target, double radius) => new ArcSegment
        {
            Point = target, Size = new Size(radius, radius), SweepDirection = SweepDirection.Counterclockwise
        };

        private void AddVisual(DrawingObject item, FrameworkElement previous = null)
        {
            FrameworkElement visual = CreateVisual(item);
            // Reordering rebuilds every visual. Reuse an already decoded bitmap
            // so images do not blink while their z-order changes.
            if (visual is Image fresh && previous is Image old && old.Source != null)
                fresh.Source = old.Source;
            visuals.Add(visual);
            Objects.Children.Add(visual);
        }

        private void RenderAll()
        {
            // Pair by object identity, not index: a z-order change moves an
            // object to a different slot, and index pairing would hand it the
            // wrong bitmap.
            Dictionary<DrawingObject, FrameworkElement> previous = null;
            if (visuals.Count == objects.Count)
            {
                previous = new Dictionary<DrawingObject, FrameworkElement>(objects.Count);
                for (int index = 0; index < objects.Count; index++)
                    previous[objects[index]] = visuals[index];
            }
            visuals.Clear();
            Objects.Children.Clear();
            foreach (var item in objects)
                AddVisual(item, previous != null && previous.TryGetValue(item, out var old) ? old : null);
            UpdateSelection(selected >= 0 ? objects[selected] : null);
        }

        private void Select(int index)
        {
            ClearRegionSelection();
            selected = index;
            UpdateSelection(index >= 0 ? objects[index] : null);
            RefreshActions();
        }

        private void UpdateSelection(DrawingObject item)
        {
            if (item == null)
            {
                if (selectionFrame != null)
                {
                    selectionFrame.Visibility = Visibility.Collapsed;
                    foreach (var handle in resizeHandles)
                        handle.Visibility = Visibility.Collapsed;
                }
                return;
            }
            if (selectionFrame == null)
            {
                selectionFrame = new Rectangle
                {
                    Stroke = selectionBrush,
                    StrokeThickness = 1.5,
                    IsHitTestVisible = false,
                    StrokeDashArray = new DoubleCollection { 4, 2 }
                };
                Preview.Children.Add(selectionFrame);
            }
            Rect box = Bounds(item);
            Canvas.SetLeft(selectionFrame, box.Left - 4);
            Canvas.SetTop(selectionFrame, box.Top - 4);
            selectionFrame.Width = box.Width + 8;
            selectionFrame.Height = box.Height + 8;
            selectionFrame.Visibility = Visibility.Visible;
            var handles = HandlesFor(item.Kind);
            double scale = whiteboard ? 1 : notebookZoom;
            while (resizeHandles.Count < handles.Length)
            {
                var dot = new Ellipse { Stroke = selectionBrush, Fill = new SolidColorBrush(Colors.White) };
                resizeHandles.Add(dot);
                Preview.Children.Add(dot);
            }
            for (int i = 0; i < resizeHandles.Count; i++)
            {
                var dot = resizeHandles[i];
                dot.Visibility = i < handles.Length ? Visibility.Visible : Visibility.Collapsed;
                if (i >= handles.Length) continue;
                var position = ResizePosition(item, handles[i]);
                dot.Width = dot.Height = 12 / scale;
                dot.StrokeThickness = 2 / scale;
                Canvas.SetLeft(dot, position.X - dot.Width / 2);
                Canvas.SetTop(dot, position.Y - dot.Height / 2);
            }
        }

        private static ShapeHandle[] HandlesFor(ObjectKind kind)
        {
            if (kind == ObjectKind.Ink) return Array.Empty<ShapeHandle>();
            if (IsSegmentShape(kind)) return PageMarkGeometry.SegmentHandles;
            if (kind == ObjectKind.Rectangle || kind == ObjectKind.Ellipse) return PageMarkGeometry.BoxHandles;
            return CornerHandle;
        }

        private static Point ResizePosition(DrawingObject item, ShapeHandle handle) =>
            PageMarkGeometry.HandlePosition(handle, new Point(item.X, item.Y), new Point(item.X + item.W, item.Y + item.H));

        private bool BeginResize(Point location)
        {
            if (selected < 0) return false;
            var item = objects[selected];
            double radius = 10 / (whiteboard ? 1 : notebookZoom);
            double nearest = radius * radius;
            resizeHandle = ShapeHandle.None;
            foreach (var handle in HandlesFor(item.Kind))
            {
                double distance = PageMarkGeometry.DistanceSquared(location, ResizePosition(item, handle));
                if (distance > nearest) continue;
                nearest = distance;
                resizeHandle = handle;
            }
            if (resizeHandle == ShapeHandle.None) return false;
            gesture = Gesture.Resize;
            active = item.Copy();
            activeVisual = visuals[selected];
            return true;
        }

        private void Append(DrawingObject item, bool selectItem, Point? previewFocus = null)
        {
            if (objects.Count >= MaxObjects)
            {
                ShowNotice("画布中的对象已达到上限。");
                return;
            }
            if (notebookMode)
                EnsureNotebookCapacity(CapacityBounds(item), true);
            Remember();
            objects.Add(item);
            AddVisual(item);
            TrackNotebookEdit(item, previewFocus);
            if (selectItem)
            {
                SetTool(Tool.Select);
                Select(objects.Count - 1);
            }
            NotifyChanged();
        }

        private void Remember(DrawingObject[] before = null)
        {
            webHistory = false;
            Push(undo, before ?? objects.ToArray());
            redo.Clear();
        }

        private static void Push(List<DrawingObject[]> stack, DrawingObject[] snapshot)
        {
            if (stack.Count >= 24)
                stack.RemoveAt(0);
            stack.Add(snapshot);
        }

        private void LoadSnapshot(DrawingObject[] snapshot)
        {
            ClearRegionSelection();
            selected = -1;
            objects.Clear();
            objects.AddRange(snapshot);
            RenderAll();
        }

        private void History(bool reverse)
        {
            CloseEditor(true);
            CancelGesture();
            var past = reverse ? undo : redo;
            if ((webHistory || past.Count == 0) && (reverse ? webUndo : webRedo))
            {
                SendBookCommand(reverse ? "undo" : "redo");
                return;
            }
            var future = reverse ? redo : undo;
            if (past.Count == 0)
                return;
            Push(future, objects.ToArray());
            var snapshot = past[past.Count - 1];
            past.RemoveAt(past.Count - 1);
            if (notebookMode && HistoryChange(snapshot) is DrawingObject changed)
                TrackNotebookEdit(changed);
            LoadSnapshot(snapshot);
            NotifyChanged();
        }

        private void RemoveSelected()
        {
            CloseEditor(true);
            CancelGesture();
            if (regionSelection.Count > 0)
            {
                ApplyRegionChange(null);
                return;
            }
            if (selected < 0)
                return;
            Remember();
            TrackNotebookEdit(objects[selected]);
            Objects.Children.Remove(visuals[selected]);
            visuals.RemoveAt(selected);
            objects.RemoveAt(selected);
            Select(-1);
            NotifyChanged();
        }

        private void Undo_Click(object sender, RoutedEventArgs e) => History(true);
        private void Redo_Click(object sender, RoutedEventArgs e) => History(false);
        private void Delete_Click(object sender, RoutedEventArgs e) => RemoveSelected();

        private void NotifyChanged()
        {
            RefreshActions();
            SendBookLayout(false);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void RefreshActions()
        {
            UndoButton.IsEnabled = CanUndo;
            RedoButton.IsEnabled = CanRedo;
            CopySelectionButton.IsEnabled = CutSelectionButton.IsEnabled = DeleteButton.IsEnabled =
                selected >= 0 || regionSelection.Count > 0;
        }

        private void ShowNotice(string text)
        {
            NoticeText.Text = text;
            Notice.Visibility = Visibility.Visible;
            noticeTimer.Stop();
            noticeTimer.Start();
        }

        private bool InsideEditor(DependencyObject node)
        {
            if (editor == null)
                return false;
            while (node != null && node != Viewport)
            {
                if (node == editor)
                    return true;
                node = VisualTreeHelper.GetParent(node);
            }
            return false;
        }

        private void StartEditor(Point where, int index, bool snapToRule = false)
        {
            CancelGesture();
            CloseEditor(true);
            ClearRegionSelection();
            RefreshActions();
            if (index < 0 && objects.Count >= MaxObjects)
            {
                ShowNotice("画布中的对象已达到上限。");
                return;
            }
            // Ruled text belongs to the document. Native boxes always allow paragraphs.
            editorSnappedToRule = notebookMode && book == null && snapToRule;
            if (index < 0 && editorSnappedToRule)
                where = SnapNotebookTextPoint(where);
            editIndex = index;
            editItem = index >= 0 ? objects[index].Copy() : new DrawingObject
            {
                Kind = ObjectKind.Text, X = where.X, Y = where.Y, W = 230, H = 40,
                Color = brushOptions[Tool.Text].Color, FontFamilyName = textFontFamily, FontSize = textFontSize,
                OnRule = editorSnappedToRule
            };
            editItem.OnRule = editorSnappedToRule;
            if (!editorSnappedToRule)
                editItem.H = MeasureText(editItem);
            if (index < 0)
                KeepOnSheet(editItem);
            else
                visuals[index].Visibility = Visibility.Collapsed;
            if (editorSnappedToRule)
                editItem.W = Math.Max(editItem.W, notebookWidth - editItem.X - 12);
            editorFrame = null;
            if (!editorSnappedToRule)
            {
                editorFrame = new Rectangle
                {
                    Fill = new SolidColorBrush(Colors.Transparent),
                    Stroke = selectionBrush,
                    StrokeThickness = 1.25,
                    StrokeDashArray = new DoubleCollection { 4, 2 },
                    RadiusX = 8,
                    RadiusY = 8,
                    IsHitTestVisible = false
                };
            }
            editor = new TextBox
            {
                Style = (Style)Resources["CanvasTextEdit"],
                Text = editorSnappedToRule
                    ? (editItem.Content ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty)
                    : editItem.Content ?? string.Empty,
                Foreground = new SolidColorBrush(ContentColor(editItem.Color)),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                AcceptsReturn = !editorSnappedToRule,
                MaxLength = 0,
                Width = Math.Max(80, editItem.W),
                MinHeight = 40,
                MaxHeight = Math.Max(40, Viewport.ActualHeight - 24),
                FontFamily = EffectiveFontFamily(editItem),
                FontSize = editItem.FontSize > 0 ? editItem.FontSize : 20,
                Padding = new Thickness(2, 0, 2, 0),
                TextWrapping = editorSnappedToRule ? TextWrapping.NoWrap : TextWrapping.Wrap,
                VerticalContentAlignment = VerticalAlignment.Top,
                RequestedTheme = ActualTheme
            };
            editor.KeyDown += Editor_KeyDown;
            editor.BeforeTextChanging += CheckBoxLength;
            editor.LostFocus += Editor_LostFocus;
            editor.TextChanged += Editor_TextChanged;
            ToolTipService.SetToolTip(editor, "文字");
            if (editorFrame != null)
                EditorLayer.Children.Add(editorFrame);
            EditorLayer.Children.Add(editor);
            PositionEditor();
            editor.Focus(FocusState.Programmatic);
            editor.Select(editor.Text.Length, 0);
        }

        private void PositionEditor()
        {
            double scale = whiteboard ? 1 : Math.Max(0.01, notebookZoom);
            double left = Clamp(editItem.X * scale + origin.X - 5, 0,
                Math.Max(0, Viewport.ActualWidth - 80 * scale));
            editor.Width = Math.Min(Math.Max(80 * scale, editItem.W * scale),
                Math.Max(80 * scale, Viewport.ActualWidth - left - 4));
            editor.FontSize = Math.Max(8, (editItem.FontSize > 0 ? editItem.FontSize : 20) * scale);
            if (editorSnappedToRule)
                editor.Height = double.NaN;
            else
            {
                // Multi-line TextBox ignores vertical content alignment, so
                // center the text inside the dashed box with computed padding.
                double natural = Math.Max(24, editItem.H - 4) * scale;
                double innerH = Math.Min(Math.Max(40 * scale, natural), editor.MaxHeight);
                editor.Height = innerH;
                editor.Padding = new Thickness(2, Math.Max(0, (innerH - natural) / 2), 2, 0);
            }
            Canvas.SetLeft(editor, left);
            Canvas.SetTop(editor, Clamp(editItem.Y * scale + origin.Y - 2, 0,
                Math.Max(0, Viewport.ActualHeight - Math.Max(40, editor.MinHeight))));
            if (editorFrame != null)
            {
                Canvas.SetLeft(editorFrame, Canvas.GetLeft(editor) - 2);
                Canvas.SetTop(editorFrame, Canvas.GetTop(editor) - 2);
                editorFrame.Width = Math.Max(80 * scale, editor.Width + 4);
                double boxH = editorSnappedToRule ? Math.Max(editor.ActualHeight, editItem.H * scale) : editor.Height;
                editorFrame.Height = Math.Max(40 * scale, boxH + 4);
            }
        }

        private bool TryGetEditedText(out DrawingObject result)
        {
            if (editor == null || string.IsNullOrWhiteSpace(editor.Text))
            {
                result = null;
                return false;
            }
            result = editItem.Copy();
            // Rule text is a single notebook line; strip any newline that a
            // paste or an old saved object may have carried in.
            result.Content = editorSnappedToRule
                ? editor.Text.Replace("\r", string.Empty).Replace("\n", string.Empty)
                : editor.Text;
            result.FontFamilyName = editor.FontFamily?.Source ?? editItem.FontFamilyName ?? "Segoe UI";
            result.FontSize = editItem.FontSize > 0 ? editItem.FontSize : 20;
            result.H = MeasureText(result);
            KeepOnSheet(result);
            return true;
        }

        private static Size MeasureTextSize(DrawingObject item)
        {
            var measuring = new TextBlock
            {
                Text = item.Content ?? string.Empty,
                FontFamily = EffectiveFontFamily(item),
                FontSize = item.FontSize > 0 ? item.FontSize : 20,
                TextWrapping = item.OnRule ? TextWrapping.NoWrap : TextWrapping.Wrap
            };
            measuring.Measure(new Size(Math.Max(1, item.W), double.PositiveInfinity));
            return measuring.DesiredSize;
        }

        private static double MeasureText(DrawingObject item) =>
            Math.Min(1000000, Math.Max(28, MeasureTextSize(item).Height + 4));

        private void CheckBoxLength(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
        {
            if (args.NewText.Length <= MaxText) return;
            args.Cancel = true;
            ShowNotice("文本框最多容纳 8 Mi 个字符，本次输入未写入。请分段粘贴或使用笔记正文。");
        }

        private static Rect CapacityBounds(DrawingObject item)
        {
            Rect bounds = Bounds(item);
            if (item.Kind == ObjectKind.Text && item.OnRule)
                bounds.Width = Math.Min(bounds.Width, MeasureTextSize(item).Width + 24);
            return bounds;
        }

        private static FontFamily EffectiveFontFamily(DrawingObject item)
        {
            try
            {
                return new FontFamily(string.IsNullOrWhiteSpace(item?.FontFamilyName) ? "Segoe UI" : item.FontFamilyName);
            }
            catch
            {
                return new FontFamily("Segoe UI");
            }
        }

        private void CloseEditor(bool save)
        {
            if (editor == null)
                return;
            bool hasText = TryGetEditedText(out DrawingObject edited);
            var oldEditor = editor;
            Point? previewFocus = notebookMode && save && hasText
                ? (Point?)TextPreviewFocus(edited, oldEditor.SelectionStart) : null;
            editor = null;
            oldEditor.KeyDown -= Editor_KeyDown;
            oldEditor.BeforeTextChanging -= CheckBoxLength;
            oldEditor.LostFocus -= Editor_LostFocus;
            oldEditor.TextChanged -= Editor_TextChanged;
            EditorLayer.Children.Remove(oldEditor);
            if (editorFrame != null)
            {
                EditorLayer.Children.Remove(editorFrame);
                editorFrame = null;
            }
            editorSnappedToRule = false;
            if (editIndex >= 0)
                visuals[editIndex].Visibility = Visibility.Visible;
            if (save && editIndex >= 0 && (!hasText || edited.Content != editItem.Content))
            {
                Remember();
                TrackNotebookEdit(hasText ? edited : editItem, previewFocus);
                if (!hasText)
                {
                    objects.RemoveAt(editIndex);
                    selected = -1;
                }
                else
                {
                    objects[editIndex] = edited;
                }
                RenderAll();
            }
            else if (save && editIndex < 0 && hasText)
            {
                Append(edited, false, previewFocus);
                return;
            }
            if (save)
                NotifyChanged();
        }

        private void Editor_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender == editor)
                CloseEditor(true);
        }

        private void Editor_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender == editor)
            {
                var preview = editItem.Copy();
                preview.Content = editor.Text;
                preview.FontFamilyName = editor.FontFamily?.Source ?? preview.FontFamilyName;
                preview.FontSize = editItem.FontSize > 0 ? editItem.FontSize : 20;
                editItem.H = MeasureText(preview);
                PositionEditor();
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        private void Editor_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.V && Down(VirtualKey.Control))
            {
                var clipboard = Clipboard.GetContent();
                if (clipboard.Contains(StandardDataFormats.Bitmap) ||
                    clipboard.Contains(StandardDataFormats.StorageItems) ||
                    clipboard.Contains(DrawingClipboardFormat))
                {
                    Point at = new Point(editItem.X, editItem.Y);
                    CloseEditor(true);
                    _ = PasteAsync(at);
                    e.Handled = true;
                    return;
                }
            }
            if (e.Key == VirtualKey.Enter && editorSnappedToRule && !Down(VirtualKey.Control))
            {
                double x = editItem.X;
                double y = editItem.Y + NotebookRuleSpacing;
                CloseEditor(true);
                StartEditor(new Point(x, y), -1, true);
                e.Handled = true;
                return;
            }
            if (e.Key != VirtualKey.Escape && !(e.Key == VirtualKey.Enter && Down(VirtualKey.Control)))
                return;
            CloseEditor(e.Key != VirtualKey.Escape);
            // The previous text may already have been written by a background autosave.
            if (e.Key == VirtualKey.Escape)
                NotifyChanged();
            FocusHost.Focus(FocusState.Keyboard);
            e.Handled = true;
        }

        private bool TitleHit(Point world) =>
            world.X >= NotebookTitleX - 6 && world.X <= notebookWidth - 20 &&
            world.Y >= 4 && world.Y <= NotebookTitleRuleY;

        private void FocusTitle()
        {
            TitleBox.Focus(FocusState.Programmatic);
            TitleBox.Select(TitleBox.Text.Length, 0);
        }

        private void TitleBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.V && Down(VirtualKey.Control))
            {
                var clipboard = Clipboard.GetContent();
                if (clipboard.Contains(StandardDataFormats.Bitmap) ||
                    clipboard.Contains(StandardDataFormats.StorageItems) ||
                    clipboard.Contains(DrawingClipboardFormat))
                {
                    CommitTitle();
                    _ = PasteAsync(pendingNotebookClick);
                    e.Handled = true;
                    return;
                }
            }
            if (e.Key == VirtualKey.Enter)
            {
                CommitTitle();
                FocusHost.Focus(FocusState.Keyboard);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Escape)
            {
                TitleBox.Text = committedTitle;
                FocusHost.Focus(FocusState.Keyboard);
                e.Handled = true;
            }
        }

        private void TitleBox_LostFocus(object sender, RoutedEventArgs e) => CommitTitle();

        private void TitleBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (notebookMode && TitleBox != null && TitleBox.Text.Trim() != notebookTitle)
            {
                notebookTitle = TitleBox.Text.Trim();
                NotifyChanged();
            }
        }

        internal void CommitPageTitle()
        {
            if (notebookMode)
                CommitTitle();
        }

        private void CommitTitle()
        {
            string name = TitleBox.Text.Trim();
            if (name == committedTitle)
                return;
            committedTitle = name;
            notebookTitle = name;
            if (name.Length > 0)
                TitleCommitted?.Invoke(this, name);
            NotifyChanged();
        }

        internal void SetNotebookTitleIfEmpty(string name)
        {
            if (notebookMode && string.IsNullOrEmpty(notebookTitle) && !string.IsNullOrWhiteSpace(name))
            {
                notebookTitle = name;
                committedTitle = name;
                TitleBox.Text = name;
            }
        }

        private Point InsertionPoint()
        {
            var center = World(new Point(Math.Max(20, Viewport.ActualWidth / 3),
                Math.Max(20, Viewport.ActualHeight / 3)), true);
            return center;
        }

        private Point SnapNotebookTextPoint(Point where)
        {
            double fontSize = textFontSize > 0 ? textFontSize : 20;
            // Place the line inside the ruled cell that contains the click, like
            // writing in a notebook row, with a small margin above and below.
            double cellTop = Math.Max(NotebookHeaderHeight,
                Math.Floor(where.Y / NotebookRuleSpacing) * NotebookRuleSpacing);
            double lineHeight = fontSize * 1.3;
            double y = cellTop + Math.Max(0, (NotebookRuleSpacing - lineHeight) / 2);
            return new Point(Math.Max(0, where.X), Math.Max(0, y));
        }

        private void Viewport_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (editor != null)
                return;
            Point position = World(e.GetPosition(Viewport));
            if (notebookMode && position.Y < NotebookHeaderHeight)
            {
                if (TitleHit(position))
                    FocusTitle();
                e.Handled = true;
                return;
            }
            int hit = FindObject(position, false);
            if (notebookMode && (tool == Tool.Text || tool == Tool.Pan || tool == Tool.Select && hit < 0))
            {
                bool textHit = hit >= 0 && objects[hit].Kind == ObjectKind.Text;
                StartEditor(position, textHit ? hit : -1, textHit && objects[hit].OnRule);
                e.Handled = true;
            }
            else if (IsSelectionTool(tool) && hit >= 0 && objects[hit].Kind == ObjectKind.Text)
            {
                StartEditor(position, hit, objects[hit].OnRule);
                e.Handled = true;
            }
        }

        private async void Viewport_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (editor != null || e.Handled || capturedPointer.HasValue && e.Key != VirtualKey.Escape)
                return;
            bool control = Down(VirtualKey.Control);
            if (book != null && selected < 0 && !control && (e.Key == VirtualKey.T || e.Key == VirtualKey.Enter || e.Key == VirtualKey.F2))
            {
                SendBookCommand("focus");
                e.Handled = true;
                return;
            }
            if (control && e.Key == VirtualKey.V)
            {
                e.Handled = true;
                await PasteAsync(notebookMode ? (Point?)pendingNotebookClick : null);
                return;
            }
            if (control && (e.Key == VirtualKey.C || e.Key == VirtualKey.X))
            {
                if (!CopySelection(e.Key == VirtualKey.X))
                    return;
            }
            else if (control && (e.Key == VirtualKey.Z || e.Key == VirtualKey.Y))
            {
                History(e.Key == VirtualKey.Z && !Down(VirtualKey.Shift));
            }
            else if (e.Key == VirtualKey.Delete || e.Key == VirtualKey.Back)
            {
                RemoveSelected();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                CancelGesture();
                Select(-1);
            }
            else if (!control && (e.Key == VirtualKey.T || e.Key == VirtualKey.Enter || e.Key == VirtualKey.F2))
            {
                int index = selected >= 0 && objects[selected].Kind == ObjectKind.Text ? selected : -1;
                StartEditor(InsertionPoint(), index, index < 0 || objects[index].OnRule);
            }
            else
            {
                int dx = e.Key == VirtualKey.Left ? -1 : e.Key == VirtualKey.Right ? 1 : 0;
                int dy = e.Key == VirtualKey.Up ? -1 : e.Key == VirtualKey.Down ? 1 : 0;
                if (dx == 0 && dy == 0)
                    return;
                if (regionSelection.Count > 0)
                {
                    int step = Down(VirtualKey.Shift) ? 12 : 2;
                    Point displacement = RegionDisplacement(dx * step, dy * step);
                    if (displacement.X != 0 || displacement.Y != 0)
                        ApplyRegionChange(displacement);
                    e.Handled = true;
                    return;
                }
                if (selected >= 0)
                {
                    int step = Down(VirtualKey.Shift) ? 12 : 2;
                    var item = objects[selected].Copy();
                    item.X += dx * step;
                    item.Y += dy * step;
                    KeepOnSheet(item);
                    Remember();
                    objects[selected] = item;
                    PositionVisual(visuals[selected], item);
                    UpdateSelection(item);
                    TrackNotebookEdit(item);
                }
                else
                {
                    camera = new Point(camera.X - dx * 44, camera.Y - dy * 44);
                    UpdateView();
                }
                NotifyChanged();
            }
            e.Handled = true;
        }

        private static bool Down(VirtualKey key) =>
            Window.Current != null &&
            (Window.Current.CoreWindow.GetKeyState(key) & CoreVirtualKeyStates.Down) != 0;

        private async void OpenImage_Click(object sender, RoutedEventArgs e) => await OpenImageAsync(tableActive);

        private async Task OpenImageAsync(bool intoTable)
        {
            if (importing)
                return;
            int batch = generation;
            importing = true;
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
                foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tiff", ".webp" })
                    picker.FileTypeFilter.Add(extension);
                StorageFile file = await picker.PickSingleFileAsync();
                if (file != null && batch == generation)
                {
                    using (var stream = await file.OpenReadAsync())
                        await InsertImageAsync(stream, batch, null, intoTable);
                }
            }
            catch (Exception)
            {
                if (batch == generation)
                    ShowNotice("无法打开此图片。");
            }
            finally
            {
                importing = false;
            }
        }

        private async void Paste_Click(object sender, RoutedEventArgs e) => await PasteAsync(intoTable: tableActive);

        private async Task PasteAsync(Point? at = null, bool intoTable = false)
        {
            if (importing)
                return;
            int batch = generation;
            importing = true;
            try
            {
                var clipboard = Clipboard.GetContent();
                if (clipboard.Contains(DrawingClipboardFormat))
                {
                    var value = await clipboard.GetDataAsync(DrawingClipboardFormat);
                    if (batch != generation) return;
                    if (intoTable)
                        PasteTableSelection(value as string);
                    else PasteDrawingSelection(value as string);
                }
                else if (clipboard.Contains(StandardDataFormats.Bitmap))
                {
                    var reference = await clipboard.GetBitmapAsync();
                    using (var stream = await reference.OpenReadAsync())
                        await InsertImageAsync(stream, batch, at, intoTable);
                }
                else if (clipboard.Contains(StandardDataFormats.StorageItems))
                {
                    var files = await clipboard.GetStorageItemsAsync();
                    foreach (var item in files)
                    {
                        if (item is StorageFile file && batch == generation)
                        {
                            using (var stream = await file.OpenReadAsync())
                                await InsertImageAsync(stream, batch, at, intoTable);
                            return;
                        }
                    }
                }
                else if (clipboard.Contains(StandardDataFormats.Text))
                {
                    string text = await clipboard.GetTextAsync();
                    if (batch == generation && !string.IsNullOrEmpty(text))
                    {
                        if (notebookMode && book != null)
                        {
                            if (intoTable) InsertIntoTable("paste", text);
                            else SendBookCommand("paste", text);
                            return;
                        }
                        if (string.IsNullOrWhiteSpace(text)) return;
                        if (text.Length > MaxText)
                        {
                            ShowNotice("文字过长，未粘贴。请分段粘贴或导入为笔记。");
                            return;
                        }
                        StartEditor(InsertionPoint(), -1);
                        if (editor != null)
                        {
                            editor.Text = text;
                            CloseEditor(true);
                        }
                    }
                }
            }
            catch (Exception)
            {
                if (batch == generation)
                    ShowNotice("无法粘贴剪贴板中的内容。");
            }
            finally
            {
                importing = false;
            }
        }

        private void InsertIntoTable(string action, string value)
        {
            if (book != null && tableActive)
                SendBookCommand(action, value);
            else ShowNotice("请先选择要插入的单元格。");
        }

        private void PasteTableSelection(string data)
        {
            // Images copied from the drawing layer use the private selection
            // format, not the system bitmap format.
            if (!string.IsNullOrEmpty(data) && data.Length <= MaxJsonLength &&
                JsonArray.TryParse(data, out var entries) && entries.Count == 1 &&
                entries[0].ValueType == JsonValueType.Object)
            {
                var item = ReadObject(entries[0].GetObject());
                if (item != null && (item.Kind == ObjectKind.Image || item.Kind == ObjectKind.Text))
                {
                    InsertIntoTable(item.Kind == ObjectKind.Image ? "tableImage" : "paste", item.Content);
                    return;
                }
            }
            ShowNotice("请复制单张图片或文字后粘贴到单元格。");
        }

        private async Task InsertImageAsync(IRandomAccessStream stream, int batch, Point? at, bool intoTable)
        {
            if (batch != generation)
                return;
            if (stream.Size == 0 || stream.Size > 28 * 1024 * 1024)
            {
                ShowNotice("图片文件太大或为空。");
                return;
            }
            var decoder = await BitmapDecoder.CreateAsync(stream);
            double longest = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
            if (longest == 0 || longest > 12000 || (double)decoder.PixelWidth * decoder.PixelHeight > 36000000)
            {
                if (batch == generation)
                    ShowNotice("图片的像素尺寸太大。");
                return;
            }

            foreach (var size in pickSizes)
            {
                double ratio = Math.Min(1, size / longest);
                uint width = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * ratio));
                uint height = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * ratio));
                var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height };
                var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb)).DetachPixelData();
                using (var output = new InMemoryRandomAccessStream())
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, width, height, 96, 96, pixels);
                    await encoder.FlushAsync();
                    if (batch != generation)
                        return;
                    if (output.Size > MaxImageBytes)
                        continue;

                    output.Seek(0);
                    byte[] buffer = new byte[(int)output.Size];
                    using (var reader = new DataReader(output))
                    {
                        await reader.LoadAsync((uint)buffer.Length);
                        reader.ReadBytes(buffer);
                    }
                    if (batch != generation)
                        return;
                    string data = Convert.ToBase64String(buffer);
                    if (intoTable)
                    {
                        InsertIntoTable("tableImage", data);
                        return;
                    }
                    int total = data.Length;
                    int imageCount = 1;
                    foreach (var item in objects)
                    {
                        if (item.Kind == ObjectKind.Image)
                        {
                            total += item.Content.Length;
                            imageCount++;
                        }
                    }
                    if (total > MaxImagesBase64 || imageCount > MaxImageCount)
                    {
                        ShowNotice("画布中的图片已达到存储上限。");
                        return;
                    }

                    CancelGesture();
                    CloseEditor(true);
                    Point where = at ?? InsertionPoint();
                    double displayScale = Math.Min(1, 310.0 / Math.Max(width, height));
                    var image = new DrawingObject
                    {
                        Kind = ObjectKind.Image, Content = data, X = where.X, Y = where.Y,
                        W = width * displayScale, H = height * displayScale
                    };
                    KeepOnSheet(image);
                    Append(image, true);
                    if (book != null) SetTool(Tool.Pan);
                    return;
                }
            }
            if (batch == generation)
                ShowNotice("无法将图片缩小到存储上限。");
        }

        private static bool IsResizedPng(string data)
        {
            if (data.Length < 32 || data.Length > MaxImageBytes * 4 / 3 + 4)
                return false;
            try
            {
                byte[] header = Convert.FromBase64String(data.Substring(0, 32));
                if (header.Length < 24 || header[0] != 137 || header[1] != 80 || header[2] != 78 || header[3] != 71 ||
                    header[4] != 13 || header[5] != 10 || header[6] != 26 || header[7] != 10 ||
                    header[12] != 73 || header[13] != 72 || header[14] != 68 || header[15] != 82)
                    return false;
                uint width = (uint)header[16] << 24 | (uint)header[17] << 16 | (uint)header[18] << 8 | header[19];
                uint height = (uint)header[20] << 24 | (uint)header[21] << 16 | (uint)header[22] << 8 | header[23];
                return width > 0 && width <= 1600 && height > 0 && height <= 1600;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static Task LoadDrawingImageAsync(Image image, DrawingObject item)
        {
            // Capping each axis independently distorts landscape and portrait images.
            double scale = Math.Min(2, 640 / Math.Max(item.W, item.H));
            return LoadImageAsync(image, item.Content, Math.Max(1, (int)Math.Round(item.W * scale)),
                Math.Max(1, (int)Math.Round(item.H * scale)));
        }

        private static async Task LoadImageAsync(Image image, string data, int decodeWidth, int decodeHeight)
        {
            try
            {
                using (var stream = new InMemoryRandomAccessStream())
                {
                    using (var writer = new DataWriter(stream))
                    {
                        writer.WriteBytes(Convert.FromBase64String(data));
                        await writer.StoreAsync();
                        writer.DetachStream();
                    }
                    stream.Seek(0);
                    var source = new BitmapImage { DecodePixelWidth = decodeWidth, DecodePixelHeight = decodeHeight };
                    await source.SetSourceAsync(stream);
                    image.Source = source;
                }
            }
            catch (Exception)
            {
                // An unreadable stored image must not prevent editing the rest of the canvas.
            }
        }

        private static double Clamp(double n, double min, double max) => Math.Max(min, Math.Min(max, n));
    }
}
