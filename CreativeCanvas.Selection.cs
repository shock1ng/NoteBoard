using System;
using System.Collections.Generic;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Json;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace JohnnyboardPdf
{
    public sealed partial class CreativeCanvas
    {
        private const string DrawingClipboardFormat = "MySurfaceBoard.Drawing.Selection.v1";
        private const int MaxOutlinePoints = 384;
        private const double SelectionDragThreshold = 4;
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

            if (selected >= 0)
            {
                DrawingObject item = objects[selected];
                bool resize = NearResizeHandle(item, location);
                if (resize || FindObject(location, false) == selected)
                {
                    gesture = resize ? Gesture.Resize : Gesture.Move;
                    active = item.Copy();
                    activeVisual = visuals[selected];
                    return;
                }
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
            int imageCount = 0;
            int imageLength = 0;
            if (items.Count + (includeCanvas ? objects.Count : 0) > MaxObjects)
            {
                ShowNotice("对象数量超过画布上限。");
                return false;
            }
            if (includeCanvas)
                Count(objects);
            Count(items);
            if (samples <= MaxTotalSamples && imageCount <= MaxImageCount && imageLength <= MaxImagesBase64)
                return true;
            ShowNotice("笔迹或图片数量超过画布上限。");
            return false;

            void Count(List<DrawingObject> drawing)
            {
                foreach (var item in drawing)
                {
                    samples += item.Samples?.Count ?? 0;
                    if (item.Kind == ObjectKind.Image)
                    {
                        imageCount++;
                        imageLength += item.Content.Length;
                    }
                }
            }
        }

        private void PasteDrawingSelection(string data)
        {
            if (string.IsNullOrEmpty(data) || data.Length > MaxJsonLength ||
                !JsonArray.TryParse(data, out var entries) || entries.Count == 0 || entries.Count > MaxObjects)
            {
                ShowNotice("剪贴板中的绘图内容无效。");
                return;
            }
            var items = new List<DrawingObject>();
            foreach (var entry in entries)
            {
                var item = entry.ValueType == JsonValueType.Object ? ReadObject(entry.GetObject()) : null;
                if (item == null)
                {
                    ShowNotice("剪贴板中的绘图内容无效。");
                    return;
                }
                items.Add(item);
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
    }
}
