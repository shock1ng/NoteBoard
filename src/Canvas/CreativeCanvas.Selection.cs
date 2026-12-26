using System;
using System.Collections.Generic;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Json;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace JohnnyboardPdf
{
    public sealed partial class CreativeCanvas
    {
        private const string DrawingClipboardFormat = "MySurfaceBoard.Drawing.Selection.v1";
        private const int MaxOutlinePoints = 384;
        private const double SelectionDragThreshold = 4;
        // One step scales the short/long axis ratio by 1.25 toward 1:1, or
        // divides it by 1.25 away from it, so the two commands are exact inverses.
        private const double ShapeAspectStep = 0.25;
        // Flattening stops here. A thinner shape would vanish under its own
        // stroke and the command would look like it did nothing.
        private const double ShapeShortSideFloor = 12;
        private MenuFlyout objectMenu;
        private readonly List<Point> regionOutline = new List<Point>();
        private readonly List<RegionPart> regionSelection = new List<RegionPart>();
        private readonly List<RegionPreview> regionPreviews = new List<RegionPreview>();
        private Point regionStart;
        private Point regionEnd;
        private Point regionMoveOffset;
        private double regionPointSpacing;
        private bool regionDragged;
        private Path regionOutlineVisual;
        private Rectangle regionFrame;
        private Rect regionBounds;

        private sealed class RegionPiece
        {
            public DrawingObject Item;
            public bool IsSelected;
        }

        private sealed class RegionPart
        {
            public DrawingObject Source;
            public List<RegionPiece> Pieces;
        }

        private sealed class RegionPreview
        {
            public FrameworkElement Original;
            public Canvas Layer;
            public readonly TranslateTransform Translation = new TranslateTransform();
        }

        private static bool IsSelectionTool(Tool mode) => mode == Tool.Select || mode == Tool.Lasso;

        private void BeginRegionInteraction(Point location)
        {
            if (regionSelection.Count > 0 && location.X >= regionBounds.Left - 5 &&
                location.X <= regionBounds.Right + 5 && location.Y >= regionBounds.Top - 5 &&
                location.Y <= regionBounds.Bottom + 5)
            {
                gesture = Gesture.MoveRegion;
                regionMoveOffset = new Point();
                return;
            }

            if (selected >= 0 && FindObject(location, false) == selected)
            {
                gesture = Gesture.Move;
                active = objects[selected].Copy();
                activeVisual = visuals[selected];
                return;
            }

            Select(-1);
            gesture = Gesture.SelectRegion;
            regionStart = regionEnd = location;
            regionDragged = false;
            regionPointSpacing = 1.5;
            regionOutline.Clear();
            regionOutline.Add(location);
        }

        private void ExtendRegionOutline(Point location)
        {
            regionEnd = location;
            regionDragged |= PageMarkGeometry.DistanceSquared(regionStart, location) >=
                SelectionDragThreshold * SelectionDragThreshold;
            if (tool != Tool.Lasso || PageMarkGeometry.DistanceSquared(regionOutline[regionOutline.Count - 1], location) <
                regionPointSpacing * regionPointSpacing)
                return;
            if (regionOutline.Count >= MaxOutlinePoints)
            {
                // Keep earlier turns while bounding both pointer rendering and clipping work.
                for (int index = regionOutline.Count - 2; index > 0; index -= 2)
                    regionOutline.RemoveAt(index);
                regionPointSpacing *= 1.3;
            }
            regionOutline.Add(location);
        }

        private List<Point> CurrentRegionOutline()
        {
            if (tool == Tool.Lasso)
            {
                var points = new List<Point>(regionOutline);
                if (PageMarkGeometry.DistanceSquared(points[points.Count - 1], regionEnd) > 0.01)
                    points.Add(regionEnd);
                return points;
            }
            return new List<Point> { regionStart, new Point(regionEnd.X, regionStart.Y), regionEnd,
                new Point(regionStart.X, regionEnd.Y) };
        }

        private void RenderRegionOutline()
        {
            if (!regionDragged)
                return;
            if (regionOutlineVisual == null)
            {
                regionOutlineVisual = new Path
                {
                    Stroke = selectionBrush, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 2 },
                    IsHitTestVisible = false
                };
                Preview.Children.Add(regionOutlineVisual);
            }
            var points = CurrentRegionOutline();
            double left = points[0].X, top = points[0].Y;
            foreach (var point in points)
            {
                left = Math.Min(left, point.X);
                top = Math.Min(top, point.Y);
            }
            Canvas.SetLeft(regionOutlineVisual, left);
            Canvas.SetTop(regionOutlineVisual, top);
            var line = new PolyLineSegment();
            for (int i = 1; i < points.Count; i++)
                line.Points.Add(new Point(points[i].X - left, points[i].Y - top));
            var figure = new PathFigure
            {
                StartPoint = new Point(points[0].X - left, points[0].Y - top), IsClosed = true, IsFilled = false
            };
            figure.Segments.Add(line);
            var outline = new PathGeometry();
            outline.Figures.Add(figure);
            regionOutlineVisual.Data = outline;
        }

        private void FinishRegionOutline(bool save)
        {
            if (regionOutlineVisual != null)
            {
                Preview.Children.Remove(regionOutlineVisual);
                regionOutlineVisual = null;
            }
            if (!save)
                return;
            if (!regionDragged)
            {
                Select(FindObject(regionEnd, false));
                return;
            }
            var outline = CurrentRegionOutline();
            if (outline.Count < 3 || !HasRegionArea(outline))
                return;
            var region = new InkSelectionGeometry(outline);
            if (region.Bounds.Width < 1 || region.Bounds.Height < 1)
                return;

            int fragmentBudget = MaxObjects * 2;
            foreach (var item in objects)
            {
                if (!InkSelectionGeometry.Overlaps(region.Bounds, Bounds(item)))
                    continue;
                if (item.Kind != ObjectKind.Ink)
                {
                    if (RegionIntersectsObject(region, item))
                    {
                        regionSelection.Add(WholeRegionPart(item));
                        fragmentBudget--;
                    }
                    continue;
                }

                var path = new List<InkSelectionGeometry.Vertex>(item.Samples.Count);
                foreach (var point in item.Samples)
                    path.Add(new InkSelectionGeometry.Vertex(item.X + point.X, item.Y + point.Y, point.Pressure));
                if (!region.TrySplit(path, Math.Max(1, fragmentBudget), out var fragments))
                {
                    SelectionTooLarge();
                    return;
                }
                if (fragments.Count == 1)
                {
                    if (fragments[0].Selected)
                    {
                        regionSelection.Add(WholeRegionPart(item));
                        fragmentBudget--;
                    }
                    continue;
                }

                var pieces = new List<RegionPiece>(fragments.Count);
                foreach (var fragment in fragments)
                {
                    for (int start = 0; start < fragment.Vertices.Count; start += MaxSamples - 1)
                    {
                        int count = Math.Min(MaxSamples, fragment.Vertices.Count - start);
                        pieces.Add(new RegionPiece
                        {
                            IsSelected = fragment.Selected, Item = CreateInkFragment(item, fragment, start, count)
                        });
                        if (start + count >= fragment.Vertices.Count)
                            break;
                    }
                }
                regionSelection.Add(new RegionPart { Source = item, Pieces = pieces });
                fragmentBudget -= pieces.Count;
                if (fragmentBudget < 0)
                {
                    SelectionTooLarge();
                    return;
                }
            }
            if (fragmentBudget < 0)
            {
                SelectionTooLarge();
                return;
            }
            if (regionSelection.Count == 1 && regionSelection[0].Pieces.Count == 1)
            {
                Select(objects.IndexOf(regionSelection[0].Source));
                return;
            }
            RefreshRegionFrame();
            RefreshActions();
        }

        private static bool HasRegionArea(IReadOnlyList<Point> outline)
        {
            Point start = outline[0];
            Point end = start;
            foreach (var point in outline)
            {
                if (PageMarkGeometry.DistanceSquared(start, point) > PageMarkGeometry.DistanceSquared(start, end))
                    end = point;
            }
            double dx = end.X - start.X, dy = end.Y - start.Y;
            foreach (var point in outline)
            {
                if (Math.Abs(dx * (point.Y - start.Y) - dy * (point.X - start.X)) >= 1)
                    return true;
            }
            return false;
        }

        private void SelectionTooLarge()
        {
            Select(-1);
            ShowNotice("选区内的笔迹交叉过多，请缩小选区后重试。");
        }

        private static DrawingObject CreateInkFragment(DrawingObject original, InkSelectionGeometry.Fragment fragment,
            int start, int count)
        {
            Point first = fragment.Vertices[start].Position;
            var item = original.Copy();
            item.X = first.X;
            item.Y = first.Y;
            item.W = item.H = 0;
            item.Samples = new List<Sample>(count);
            for (int index = start; index < start + count; index++)
            {
                var vertex = fragment.Vertices[index];
                item.Samples.Add(new Sample
                {
                    X = vertex.Position.X - first.X,
                    Y = vertex.Position.Y - first.Y,
                    Pressure = vertex.Pressure
                });
            }
            return item;
        }

        private static bool RegionIntersectsObject(InkSelectionGeometry region, DrawingObject item)
        {
            if (item.Kind == ObjectKind.Text || item.Kind == ObjectKind.Image)
                return region.IntersectsBox(Bounds(item));
            Point start = new Point(item.X, item.Y);
            Point end = new Point(item.X + item.W, item.Y + item.H);
            RadialInkCommand tool = item.Kind == ObjectKind.Ellipse ? RadialInkCommand.Ellipse :
                item.Kind == ObjectKind.Rectangle ? RadialInkCommand.Rectangle :
                item.Kind == ObjectKind.Arrow ? RadialInkCommand.Arrow : RadialInkCommand.Line;
            var path = PageMarkGeometry.Build(tool, start, end, null, item.Thickness);
            for (int index = 1; index < path.Count; index++)
            {
                if (region.IntersectsSegment(path[index - 1], path[index]))
                    return true;
            }
            return false;
        }

        private static RegionPart WholeRegionPart(DrawingObject item) => new RegionPart
        {
            Source = item,
            Pieces = new List<RegionPiece> { new RegionPiece { Item = item, IsSelected = true } }
        };

        private void ClearRegionSelection()
        {
            ClearRegionMovePreview();
            regionSelection.Clear();
            if (regionFrame != null)
                regionFrame.Visibility = Visibility.Collapsed;
        }

        private void RefreshRegionFrame()
        {
            if (regionSelection.Count == 0)
            {
                if (regionFrame != null)
                    regionFrame.Visibility = Visibility.Collapsed;
                return;
            }

            bool first = true;
            foreach (var part in regionSelection)
            {
                foreach (var piece in part.Pieces)
                {
                    if (!piece.IsSelected)
                        continue;
                    Rect bounds = Bounds(piece.Item);
                    regionBounds = first ? bounds : InkSelectionGeometry.Union(regionBounds, bounds);
                    first = false;
                }
            }
            if (regionFrame == null)
            {
                regionFrame = new Rectangle
                {
                    Stroke = selectionBrush, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 2 },
                    IsHitTestVisible = false
                };
                Preview.Children.Add(regionFrame);
            }
            regionFrame.Width = regionBounds.Width + 8;
            regionFrame.Height = regionBounds.Height + 8;
            regionFrame.Visibility = Visibility.Visible;
            PositionRegionFrame(new Point());
        }

        private Point RegionDisplacement(double x, double y)
        {
            if (whiteboard)
                return new Point(x, y);
            if (notebookMode)
            {
                EnsureNotebookCapacity(new Rect(regionBounds.Left + x, regionBounds.Top + y,
                    regionBounds.Width, regionBounds.Height), true);
                return new Point(
                    Clamp(x, -regionBounds.Left, Math.Max(-regionBounds.Left,
                        NotebookMaxExtent - regionBounds.Right)),
                    Clamp(y, -regionBounds.Top, Math.Max(-regionBounds.Top,
                        NotebookMaxExtent - regionBounds.Bottom)));
            }
            return new Point(
                Clamp(x, Math.Min(0, -regionBounds.Left), Math.Max(0, SheetWidth - regionBounds.Right)),
                Clamp(y, Math.Min(0, -regionBounds.Top), Math.Max(0, SheetHeight - regionBounds.Bottom)));
        }

        private void PositionRegionFrame(Point offset)
        {
            Canvas.SetLeft(regionFrame, regionBounds.Left + offset.X - 4);
            Canvas.SetTop(regionFrame, regionBounds.Top + offset.Y - 4);
        }

        private void MoveRegionPreview(double dx, double dy)
        {
            if (regionPreviews.Count == 0 && dx * dx + dy * dy < SelectionDragThreshold * SelectionDragThreshold)
                return;
            var offset = RegionDisplacement(dx, dy);
            if (regionPreviews.Count == 0 && (offset.X != 0 || offset.Y != 0))
            {
                // Swap each original in place visually, so ink fragments keep their stacking order.
                for (int index = regionSelection.Count - 1; index >= 0; index--)
                {
                    var part = regionSelection[index];
                    int position = objects.IndexOf(part.Source);
                    var original = visuals[position];
                    var preview = new RegionPreview { Original = original };
                    if (part.Pieces.Count == 1)
                    {
                        original.RenderTransform = preview.Translation;
                    }
                    else
                    {
                        var layer = new Canvas { IsHitTestVisible = false };
                        foreach (var piece in part.Pieces)
                        {
                            var visual = CreateVisual(piece.Item);
                            if (piece.IsSelected)
                                visual.RenderTransform = preview.Translation;
                            layer.Children.Add(visual);
                        }
                        preview.Layer = layer;
                        original.Visibility = Visibility.Collapsed;
                        Objects.Children.Insert(position, layer);
                    }
                    regionPreviews.Add(preview);
                }
            }
            regionMoveOffset = offset;
            foreach (var preview in regionPreviews)
            {
                preview.Translation.X = offset.X;
                preview.Translation.Y = offset.Y;
            }
            PositionRegionFrame(offset);
        }

        private void ClearRegionMovePreview()
        {
            foreach (var preview in regionPreviews)
            {
                if (preview.Layer == null)
                    preview.Original.RenderTransform = null;
                else
                {
                    Objects.Children.Remove(preview.Layer);
                    preview.Original.Visibility = Visibility.Visible;
                }
            }
            regionPreviews.Clear();
        }

        private void FinishRegionMove(bool save)
        {
            ClearRegionMovePreview();
            PositionRegionFrame(new Point());
            if (save && (regionMoveOffset.X != 0 || regionMoveOffset.Y != 0))
                ApplyRegionChange(regionMoveOffset);
        }

        private static DrawingObject OffsetItem(DrawingObject item, Point offset)
        {
            var moved = item.Copy();
            moved.X += offset.X;
            moved.Y += offset.Y;
            return moved;
        }

        private bool ApplyRegionChange(Point? offset)
        {
            if (regionSelection.Count == 0)
                return false;
            var replacements = new Dictionary<DrawingObject, List<DrawingObject>>();
            var selectedItems = new List<DrawingObject>();
            DrawingObject focus = null;
            int count = objects.Count;
            int samples = SampleCount();
            foreach (var part in regionSelection)
            {
                var pieces = new List<DrawingObject>();
                count--;
                samples -= part.Source.Samples?.Count ?? 0;
                foreach (var piece in part.Pieces)
                {
                    if (piece.IsSelected && !offset.HasValue)
                    {
                        focus = piece.Item;
                        continue;
                    }
                    var kept = piece.IsSelected ? OffsetItem(piece.Item, offset.Value) : piece.Item;
                    pieces.Add(kept);
                    samples += kept.Samples?.Count ?? 0;
                    if (piece.IsSelected)
                    {
                        selectedItems.Add(kept);
                        focus = kept;
                    }
                }
                count += pieces.Count;
                replacements.Add(part.Source, pieces);
            }
            if (count > MaxObjects || samples > MaxTotalSamples)
            {
                ShowNotice("拆分后会超出画布容量，原来的笔迹未更改。");
                return false;
            }

            Remember();
            for (int index = objects.Count - 1; index >= 0; index--)
            {
                if (!replacements.TryGetValue(objects[index], out var pieces))
                    continue;
                if (pieces.Count == 1 && objects[index].Kind == pieces[0].Kind &&
                    string.Equals(objects[index].Content, pieces[0].Content, StringComparison.Ordinal))
                {
                    objects[index] = pieces[0];
                    UpdateVisual(visuals[index], pieces[0]);
                    continue;
                }
                Objects.Children.RemoveAt(index);
                objects.RemoveAt(index);
                visuals.RemoveAt(index);
                for (int pieceIndex = 0; pieceIndex < pieces.Count; pieceIndex++)
                {
                    int position = index + pieceIndex;
                    var item = pieces[pieceIndex];
                    var visual = CreateVisual(item);
                    objects.Insert(position, item);
                    visuals.Insert(position, visual);
                    Objects.Children.Insert(position, visual);
                }
            }

            SelectRegionItems(selectedItems);
            if (focus != null)
                TrackNotebookEdit(focus);
            NotifyChanged();
            return true;
        }

        private void SelectRegionItems(List<DrawingObject> items)
        {
            Select(-1);
            foreach (var item in items)
                regionSelection.Add(WholeRegionPart(item));
            RefreshRegionFrame();
        }

        private void CopySelection_Click(object sender, RoutedEventArgs e) => CopySelection(false);
        private void CutSelection_Click(object sender, RoutedEventArgs e) => CopySelection(true);

        private bool CopySelection(bool cut)
        {
            CancelGesture();
            var items = new List<DrawingObject>();
            if (selected >= 0)
                items.Add(objects[selected]);
            foreach (var part in regionSelection)
            {
                foreach (var piece in part.Pieces)
                {
                    if (piece.IsSelected)
                        items.Add(piece.Item);
                }
            }
            if (items.Count == 0)
                return false;
            if (!CanAddDrawingSelection(items, false))
                return true;

            try
            {
                var entries = new JsonArray();
                foreach (var item in items)
                    entries.Add(WriteObject(item));
                string data = entries.Stringify();
                if (data.Length > MaxJsonLength)
                {
                    ShowNotice("选区太大，无法复制到剪贴板。");
                    return true;
                }
                var clipboard = new DataPackage { RequestedOperation = cut ? DataPackageOperation.Move : DataPackageOperation.Copy };
                clipboard.SetData(DrawingClipboardFormat, data);
                if (items.Count == 1 && items[0].Kind == ObjectKind.Text)
                    clipboard.SetText(items[0].Content);
                Clipboard.SetContent(clipboard);
            }
            catch (Exception)
            {
                ShowNotice("无法将选区复制到剪贴板。");
                return true;
            }
            if (cut)
                RemoveSelected();
            FocusHost.Focus(FocusState.Programmatic);
            return true;
        }

        private bool CanAddDrawingSelection(List<DrawingObject> items, bool includeCanvas)
        {
            int samples = 0;
            if (items.Count + (includeCanvas ? objects.Count : 0) > MaxObjects)
            {
                ShowNotice("对象数量超过画布上限。");
                return false;
            }
            if (includeCanvas)
                Count(objects);
            Count(items);
            if (samples <= MaxTotalSamples)
                return true;
            ShowNotice("笔迹数量超过画布上限。");
            return false;

            void Count(List<DrawingObject> drawing)
            {
                foreach (var item in drawing)
                    samples += item.Samples?.Count ?? 0;
            }
        }

        private async System.Threading.Tasks.Task PasteDrawingSelectionAsync(string data, int batch, bool intoTable)
        {
            if (string.IsNullOrEmpty(data) || data.Length > MaxJsonLength ||
                !JsonArray.TryParse(data, out var entries) || entries.Count == 0 || entries.Count > MaxObjects)
            {
                ShowNotice("剪贴板中的绘图内容无效。");
                return;
            }
            var items = new List<DrawingObject>();
            var checkedImages = new Dictionary<string, string>();
            foreach (var entry in entries)
            {
                var item = entry.ValueType == JsonValueType.Object ? ReadObject(entry.GetObject()) : null;
                if (item == null)
                {
                    ShowNotice("剪贴板中的绘图内容无效。");
                    return;
                }
                if (item.Kind == ObjectKind.Image && checkedImages.TryGetValue(item.Content, out var reference))
                    item.Content = reference;
                else if (item.Kind == ObjectKind.Image)
                {
                    string original = item.Content;
                    if (WorkspaceImages.IsReference(item.Content))
                    {
                        try { await WorkspaceImages.ReadAsync(item.Content); }
                        catch (Exception)
                        {
                            if (batch == generation) ShowNotice("当前资料库中找不到这张图片，请从原文件插入。");
                            return;
                        }
                    }
                    else
                        item.Content = await StoreInlineAsync(item.Content);
                    if (batch != generation) return;
                    checkedImages[original] = item.Content;
                }
                items.Add(item);
            }
            if (intoTable)
            {
                if (items.Count == 1 && (items[0].Kind == ObjectKind.Image || items[0].Kind == ObjectKind.Text))
                    InsertIntoTable(items[0].Kind == ObjectKind.Image ? "tableImage" : "paste", items[0].Content);
                else ShowNotice("请复制单张图片或文字后粘贴到单元格。");
                return;
            }

            CancelGesture();
            CloseEditor(true);
            if (!CanAddDrawingSelection(items, true))
                return;
            Rect bounds = Bounds(items[0]);
            for (int index = 1; index < items.Count; index++)
                bounds = InkSelectionGeometry.Union(bounds, Bounds(items[index]));
            Point target = InsertionPoint();
            if (!whiteboard && !notebookMode)
                target = new Point(Clamp(target.X, 0, Math.Max(0, SheetWidth - bounds.Width)),
                    Clamp(target.Y, 0, Math.Max(0, SheetHeight - bounds.Height)));
            Point offset = new Point(target.X - bounds.Left, target.Y - bounds.Top);
            if (notebookMode)
                EnsureNotebookCapacity(new Rect(bounds.Left + offset.X, bounds.Top + offset.Y,
                    bounds.Width, bounds.Height), true);

            Remember();
            for (int index = 0; index < items.Count; index++)
            {
                var item = OffsetItem(items[index], offset);
                items[index] = item;
                objects.Add(item);
                AddVisual(item);
            }
            TrackNotebookEdit(items[items.Count - 1]);
            SetTool(Tool.Select);
            if (items.Count == 1)
                Select(objects.Count - 1);
            else
                SelectRegionItems(items);
            NotifyChanged();
            FocusHost.Focus(FocusState.Programmatic);
        }

        // Right-clicking an object opens its commands. This runs before every
        // tool-specific branch in Viewport_PointerPressed so the notebook's
        // single-click-on-a-rule path cannot swallow the click.
        private bool BeginObjectMenu(PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(Viewport);
            if (point.PointerDevice.PointerDeviceType != PointerDeviceType.Mouse ||
                !point.Properties.IsRightButtonPressed)
                return false;
            e.Handled = true;
            if (!ready || capturedPointer.HasValue)
                return true;
            ShowObjectMenu(World(point.Position), point.Position);
            return true;
        }

        private void Viewport_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            // Touch and pen raise RightTapped for press-and-hold. That gesture
            // already belongs to hold-to-drag, so only the mouse may open a menu.
            if (e.PointerDeviceType != PointerDeviceType.Mouse)
                return;
            // A right-click inside the text editor belongs to the TextBox's own
            // cut/copy/paste menu.
            if (InsideEditor(e.OriginalSource as DependencyObject))
                return;
            // PointerPressed already opens the menu for a mouse right-click.
            // This handler only covers the cases where that path returned early,
            // so it must never open a second menu over the first one.
            if (!ready || capturedPointer.HasValue || objectMenu != null)
            {
                e.Handled = true;
                return;
            }
            e.Handled = true;
            Point position = e.GetPosition(Viewport);
            ShowObjectMenu(World(position), position);
        }

        private void ShowObjectMenu(Point location, Point anchor)
        {
            HideObjectMenu();
            CloseEditor(true);
            CancelGesture();
            int hit = FindObject(location, false);
            if (hit >= 0)
                Select(hit);
            else if (regionSelection.Count == 0)
                Select(-1);

            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
            if (hit >= 0)
            {
                var target = objects[hit];
                AddLayerActions(menu, target);
                AddShapeActions(menu, target);
                menu.Items.Add(new MenuFlyoutSeparator());
                ObjectMenuItem(menu, "复制", "\uE8C8", "Ctrl+C", () => CopySelection(false));
                ObjectMenuItem(menu, "剪切", "\uE8C6", "Ctrl+X", () => CopySelection(true));
                ObjectMenuItem(menu, "删除", "\uE74D", "Delete", RemoveSelected);
            }
            else if (regionSelection.Count > 0)
            {
                ObjectMenuItem(menu, "复制选区", "\uE8C8", "Ctrl+C", () => CopySelection(false));
                ObjectMenuItem(menu, "剪切选区", "\uE8C6", "Ctrl+X", () => CopySelection(true));
                ObjectMenuItem(menu, "删除选区", "\uE74D", "Delete", RemoveSelected);
            }
            else if (ClipboardHasContent())
                ObjectMenuItem(menu, "粘贴", "\uE77F", "Ctrl+V", () => _ = PasteAsync(location));
            else
                return;

            objectMenu = menu;
            menu.Closed += (sender, args) =>
            {
                if (objectMenu == menu)
                    objectMenu = null;
            };
            if (Viewport.XamlRoot != null)
                menu.XamlRoot = Viewport.XamlRoot;
            // Anchor at the click so the menu opens beside the object instead of
            // under the whole viewport. MenuFlyout flips itself near an edge.
            menu.ShowAt(Viewport, new FlyoutShowOptions { Position = anchor });
        }

        private void HideObjectMenu()
        {
            var menu = objectMenu;
            objectMenu = null;
            menu?.Hide();
        }

        private static bool ClipboardHasContent()
        {
            try
            {
                var clipboard = Clipboard.GetContent();
                return clipboard.Contains(DrawingClipboardFormat) ||
                    clipboard.Contains(StandardDataFormats.Bitmap) ||
                    clipboard.Contains(StandardDataFormats.StorageItems) ||
                    clipboard.Contains(StandardDataFormats.Text);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void ObjectMenuItem(MenuFlyout menu, string text, string glyph, string shortcut, Action invoke)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph },
                KeyboardAcceleratorTextOverride = shortcut
            };
            item.Click += (sender, args) => invoke();
            menu.Items.Add(item);
        }

        private void AddLayerActions(MenuFlyout menu, DrawingObject item)
        {
            int index = objects.IndexOf(item);
            int last = objects.Count - 1;
            void Layer(string text, string glyph, int destination, bool enabled)
            {
                var entry = new MenuFlyoutItem
                {
                    Text = text,
                    Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph },
                    IsEnabled = enabled
                };
                entry.Click += (sender, args) => MoveObjectLayer(item, destination);
                menu.Items.Add(entry);
            }
            Layer("置于顶层", "\uE74A", last, index < last);
            Layer("上移一层", "\uE70E", index + 1, index < last);
            Layer("下移一层", "\uE70D", index - 1, index > 0);
            Layer("置于底层", "\uE74B", 0, index > 0);
        }

        // The object list, its visuals and Objects.Children share one index order,
        // and that order is the z-order. RenderAll rebuilds all three together so
        // they can never drift apart.
        private void MoveObjectLayer(DrawingObject item, int destination)
        {
            CancelGesture();
            CloseEditor(true);
            // Resolve after the editor commit: saving an empty text box removes
            // an object and shifts every later index.
            int index = objects.IndexOf(item);
            if (index < 0)
                return;
            int target = (int)Clamp(destination, 0, objects.Count - 1);
            if (target == index)
                return;
            Remember();
            objects.RemoveAt(index);
            objects.Insert(target, item);
            selected = target;
            RenderAll();
            Select(target);
            NotifyChanged();
        }

        private void AddShapeActions(MenuFlyout menu, DrawingObject item)
        {
            if (item.Kind != ObjectKind.Rectangle && item.Kind != ObjectKind.Ellipse &&
                !IsSegmentShape(item.Kind))
                return;
            menu.Items.Add(new MenuFlyoutSeparator());
            void Shape(string text, string glyph, bool enabled, Func<DrawingObject, bool> reshape)
            {
                var entry = new MenuFlyoutItem
                {
                    Text = text,
                    Icon = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = glyph },
                    IsEnabled = enabled
                };
                entry.Click += (sender, args) => ReshapeObject(item, reshape);
                menu.Items.Add(entry);
            }

            if (IsSegmentShape(item.Kind))
            {
                Shape("水平", "\uE62C", Math.Abs(item.H) > 0.01, shape => AlignSegment(shape, 0));
                Shape("45°", "\uE7AD", Math.Abs(item.W) > 0.01 || Math.Abs(item.H) > 0.01,
                    shape => AlignSegment(shape, Math.PI / 4));
                Shape("垂直", "\uE784", Math.Abs(item.W) > 0.01, shape => AlignSegment(shape, Math.PI / 2));
                return;
            }

            bool square = Math.Abs(item.W - item.H) <= 0.5;
            Shape(item.Kind == ObjectKind.Ellipse ? "正圆" : "正方形", "\uEA3A", !square, SquareShape);
            Shape(item.Kind == ObjectKind.Ellipse ? "更圆一些" : "更接近正方形", "\uE91B",
                !square, shape => AdjustAspect(shape, ShapeAspectStep));
            Shape(item.Kind == ObjectKind.Ellipse ? "更扁一些" : "更扁长", "\uE91C",
                Math.Min(item.W, item.H) > ShapeShortSideFloor + 0.5,
                shape => AdjustAspect(shape, -ShapeAspectStep));
        }

        // Undo snapshots share element references, so every reshape replaces the
        // whole DrawingObject instead of editing the stored instance in place.
        private void ReshapeObject(DrawingObject source, Func<DrawingObject, bool> reshape)
        {
            if (source.Kind != ObjectKind.Rectangle && source.Kind != ObjectKind.Ellipse &&
                !IsSegmentShape(source.Kind))
                return;
            CancelGesture();
            CloseEditor(true);
            int index = objects.IndexOf(source);
            if (index < 0)
                return;
            var edited = source.Copy();
            if (!reshape(edited))
                return;
            KeepOnSheet(edited);
            Remember();
            objects[index] = edited;
            TrackNotebookEdit(edited);
            selected = index;
            RenderAll();
            Select(index);
            NotifyChanged();
        }

        // Grow the short side to the long one around the centre, so a squashed
        // ellipse becomes a circle without drifting or shrinking out of sight.
        private static bool SquareShape(DrawingObject item)
        {
            double side = Math.Max(item.W, item.H);
            if (side <= 0 || Math.Abs(item.W - item.H) <= 0.5)
                return false;
            item.X -= (side - item.W) / 2;
            item.Y -= (side - item.H) / 2;
            item.W = item.H = side;
            return true;
        }

        // Move the aspect ratio toward (or away from) 1:1 while holding the long
        // side fixed, which keeps the shape inside the space it already occupies.
        // The short side never drops below ShapeShortSideFloor, so repeated
        // flattening cannot collapse the shape into an invisible sliver.
        private static bool AdjustAspect(DrawingObject item, double step)
        {
            double longSide = Math.Max(item.W, item.H);
            double shortSide = Math.Min(item.W, item.H);
            if (longSide <= 0)
                return false;
            double ratio = shortSide / longSide;
            double floor = Math.Min(1, ShapeShortSideFloor / longSide);
            double magnitude = Math.Abs(step);
            double next = step > 0 ? ratio * (1 + magnitude) : ratio / (1 + magnitude);
            next = Clamp(next, floor, 1);
            // Never move the ratio the wrong way: a shape smaller than the floor
            // must refuse to flatten rather than grow rounder.
            if (Math.Abs(next - ratio) < 0.0001 || step > 0 && next < ratio || step < 0 && next > ratio)
                return false;
            double length = longSide * next;
            if (item.W >= item.H)
            {
                item.Y -= (length - item.H) / 2;
                item.H = length;
            }
            else
            {
                item.X -= (length - item.W) / 2;
                item.W = length;
            }
            return true;
        }

        // Keep the start point and the full length, snap only the direction. The
        // sign of the dominant axis picks the direction, so an up-left line stays
        // up-left instead of flipping to down-right.
        private static bool AlignSegment(DrawingObject item, double angle)
        {
            double length = Math.Sqrt(item.W * item.W + item.H * item.H);
            if (length < 1)
                return false;
            double ux = Math.Cos(angle), uy = Math.Sin(angle);
            double along = item.W * ux + item.H * uy;
            double sign = along < -0.01 ? -1 : 1;
            double reach = Math.Round(sign * length, 3);
            double x = Math.Round(reach * ux, 3);
            double y = Math.Round(reach * uy, 3);
            if (Math.Abs(x - item.W) < 0.01 && Math.Abs(y - item.H) < 0.01)
                return false;
            item.W = x;
            item.H = y;
            return true;
        }
    }
}
