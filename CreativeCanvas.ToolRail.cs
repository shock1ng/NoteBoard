using System;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace JohnnyboardPdf
{
    // Drag-to-reorder for the creative toolbar. Every tile in ToolRail can be
    // dragged to a new slot; the resulting order is persisted and restored on
    // launch and whenever the brush tiles are rebuilt.
    public sealed partial class CreativeCanvas
    {
        private const string ToolOrderSetting = "CreativeToolOrder";
        private const double TileDragThreshold = 6;

        private List<string> toolOrder;
        private FrameworkElement dragTile;
        private uint? tilePointerId;
        private Point tilePressOrigin;
        private bool tileDragging;
        private double tileRailTop;
        private double tileLastX;
        private DispatcherTimer tileTimer;
        private Border tileGhost;
        private Rectangle tileDropBar;
        private ScrollMode tileScrollMode;

        private void InitializeToolRail()
        {
            // The host ScrollViewer captures the pointer for panning, so move
            // and release events target it and never bubble through the rail.
            // Listening one level up keeps the whole drag chain observable no
            // matter which element currently owns the capture.
            ToolScroll.AddHandler(PointerPressedEvent, new PointerEventHandler(ToolRail_PointerPressed), true);
            ToolScroll.AddHandler(PointerMovedEvent, new PointerEventHandler(ToolRail_PointerMoved), true);
            ToolScroll.AddHandler(PointerReleasedEvent, new PointerEventHandler(ToolRail_PointerReleased), true);
            ToolScroll.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(ToolRail_PointerCaptureLost), true);
            ToolScroll.AddHandler(PointerCanceledEvent, new PointerEventHandler(ToolRail_PointerCanceled), true);
            tileTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            tileTimer.Tick += TileTimer_Tick;
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue(ToolOrderSetting, out var saved) &&
                saved is string text && !string.IsNullOrWhiteSpace(text))
                toolOrder = new List<string>(text.Split(','));
        }

        private static string KeyForTile(FrameworkElement tile)
        {
            if (tile is ToggleButton toggle)
            {
                if (toggle.Tag is InkToolPreset brush)
                    return "brush:" + brush.Id;
                if (toggle.Tag is string tag)
                    return tag;
            }
            return string.IsNullOrEmpty(tile.Name) ? null : tile.Name;
        }

        private List<string> DefaultToolOrder()
        {
            var order = new List<string> { "Select", "Lasso", "Pan" };
            foreach (var brush in brushes)
                order.Add("brush:" + brush.Id);
            order.AddRange(new[]
            {
                "Erase", "Line", "Rectangle", "Ellipse", "Arrow", "Text",
                "ImageButton", "CopySelectionButton", "CutSelectionButton", "PasteButton",
                "UndoButton", "RedoButton", "DeleteButton"
            });
            return order;
        }

        // Align the saved order with the tiles that actually exist: drop stale
        // keys and slot new brushes in beside the other brushes.
        private void ReconcileToolOrder()
        {
            var present = new List<string>();
            foreach (FrameworkElement child in ToolRail.Children)
            {
                var key = KeyForTile(child);
                if (key != null)
                    present.Add(key);
            }
            if (toolOrder == null)
                toolOrder = DefaultToolOrder();
            var presentSet = new HashSet<string>(present);
            toolOrder.RemoveAll(key => !presentSet.Contains(key));
            var known = new HashSet<string>(toolOrder);
            foreach (var key in present)
            {
                if (known.Contains(key))
                    continue;
                int insert;
                if (key.StartsWith("brush:", StringComparison.Ordinal))
                {
                    insert = -1;
                    for (int i = 0; i < toolOrder.Count; i++)
                        if (toolOrder[i].StartsWith("brush:", StringComparison.Ordinal))
                            insert = i + 1;
                    if (insert < 0)
                    {
                        int pan = toolOrder.IndexOf("Pan");
                        insert = pan >= 0 ? pan + 1 : Math.Min(3, toolOrder.Count);
                    }
                }
                else
                {
                    insert = toolOrder.Count;
                }
                toolOrder.Insert(insert, key);
                known.Add(key);
            }
        }

        private void ApplyToolOrder()
        {
            var byKey = new Dictionary<string, FrameworkElement>();
            foreach (FrameworkElement child in ToolRail.Children)
            {
                var key = KeyForTile(child);
                if (key != null && !byKey.ContainsKey(key))
                    byKey[key] = child;
            }
            ToolRail.Children.Clear();
            foreach (var key in toolOrder)
            {
                if (byKey.TryGetValue(key, out var child))
                {
                    ToolRail.Children.Add(child);
                    byKey.Remove(key);
                }
            }
            foreach (var child in byKey.Values)
                ToolRail.Children.Add(child);
        }

        private void SaveToolOrder() =>
            ApplicationData.Current.LocalSettings.Values[ToolOrderSetting] = string.Join(",", toolOrder);

        private FrameworkElement TileFromSource(DependencyObject source)
        {
            var node = source;
            while (node != null && node != ToolRail)
            {
                var parent = VisualTreeHelper.GetParent(node);
                if (parent == ToolRail)
                    return node as FrameworkElement;
                node = parent;
            }
            return null;
        }

        private void ToolRail_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (tileDragging && e.Pointer.PointerId != tilePointerId)
                EndTileDrag();
            if (tileDragging || dragTile != null)
                return;
            var tile = TileFromSource(e.OriginalSource as DependencyObject);
            if (tile == null)
                return;
            dragTile = tile;
            tilePointerId = e.Pointer.PointerId;
            tilePressOrigin = LiveRailPoint();
            tileTimer.Start();
        }

        private void ToolRail_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            // Position tracking lives in TileTimer_Tick: pointer move events can
            // arrive coalesced or with stale coordinates, the live cursor does not.
            if (tileDragging)
                e.Handled = true;
        }

        private void TileTimer_Tick(object sender, object e)
        {
            if (dragTile == null)
            {
                tileTimer.Stop();
                return;
            }
            // A release outside the toolbar never reaches our handlers; the
            // live cursor leaving the dock ends the gesture instead of leaving
            // a half-started drag behind.
            var cursor = CoreWindow.GetForCurrentThread().PointerPosition;
            var bounds = ToolScroll.TransformToVisual(null).TransformBounds(
                new Rect(0, 0, ToolScroll.ActualWidth, ToolScroll.ActualHeight));
            if (cursor.X < bounds.X - 8 || cursor.X > bounds.Right + 8 ||
                cursor.Y < bounds.Y - 60 || cursor.Y > bounds.Bottom + 60)
            {
                if (tileDragging)
                {
                    CommitTileDrag(tileLastX);
                    EndTileDrag();
                }
                else
                {
                    dragTile = null;
                    tilePointerId = null;
                    tileTimer.Stop();
                }
                return;
            }
            var position = LiveRailPoint();
            if (!tileDragging)
            {
                if (Math.Abs(position.X - tilePressOrigin.X) < TileDragThreshold)
                    return;
                BeginTileDrag();
            }
            UpdateTileDrag(position);
        }

        // Live cursor in rail space, independent of pointer event routing.
        private Point LiveRailPoint()
        {
            var cursor = CoreWindow.GetForCurrentThread().PointerPosition;
            var origin = ToolScroll.TransformToVisual(null).TransformPoint(new Point(0, 0));
            return new Point(cursor.X - origin.X + ToolScroll.HorizontalOffset, cursor.Y - origin.Y);
        }

        private void ToolRail_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (dragTile == null || e.Pointer.PointerId != tilePointerId)
                return;
            if (tileDragging)
            {
                CommitTileDrag(tileLastX);
                EndTileDrag();
                e.Handled = true;
            }
            else
            {
                dragTile = null;
                tilePointerId = null;
                tileTimer.Stop();
            }
        }

        private void ToolRail_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            // Capture churn between the tile and the host ScrollViewer is
            // normal here; the drag never owns capture, so only clean up
            // when no drag is in flight.
            if (!tileDragging && e.Pointer.PointerId == tilePointerId)
            {
                dragTile = null;
                tilePointerId = null;
                tileTimer.Stop();
            }
        }

        private void ToolRail_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (dragTile == null || e.Pointer.PointerId != tilePointerId)
                return;
            if (tileDragging)
            {
                CommitTileDrag(tileLastX);
                EndTileDrag();
            }
            else
            {
                dragTile = null;
                tilePointerId = null;
            }
        }

        private void CommitTileDrag(double xInRail)
        {
            int target = TileInsertionIndex(xInRail);
            var tile = dragTile;
            string key = KeyForTile(tile);
            ToolRail.Children.Remove(tile);
            ToolRail.Children.Insert(target, tile);
            if (key != null)
            {
                toolOrder.Remove(key);
                toolOrder.Insert(Math.Min(target, toolOrder.Count), key);
                SaveToolOrder();
            }
        }

        private void BeginTileDrag()
        {
            tileDragging = true;
            tileLastX = tilePressOrigin.X;
            tileRailTop = dragTile.TransformToVisual(ToolRail).TransformPoint(new Point(0, 0)).Y;
            tileScrollMode = ToolScroll.HorizontalScrollMode;
            ToolScroll.HorizontalScrollMode = ScrollMode.Disabled;
            // The ScrollViewer keeps the capture; disabling horizontal scroll
            // stops its pan so the rail stays put while the ghost moves.
            dragTile.Opacity = 0.35;
            tileGhost = new Border
            {
                Width = dragTile.ActualWidth,
                Height = dragTile.ActualHeight,
                Background = (Brush)Resources["CanvasButtonCheckedBrush"],
                BorderBrush = (Brush)Resources["CanvasAccentBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Opacity = 0.92,
                IsHitTestVisible = false
            };
            tileDropBar = new Rectangle
            {
                Width = 2.5,
                Height = dragTile.ActualHeight,
                RadiusX = 1,
                RadiusY = 1,
                Fill = (Brush)Resources["CanvasAccentBrush"],
                IsHitTestVisible = false
            };
            ToolOverlay.Children.Add(tileDropBar);
            ToolOverlay.Children.Add(tileGhost);
        }

        private void UpdateTileDrag(Point positionInRail)
        {
            tileLastX = positionInRail.X;
            var toOverlay = ToolRail.TransformToVisual(ToolOverlay);
            double ghostX = positionInRail.X - dragTile.ActualWidth / 2;
            var ghostPos = toOverlay.TransformPoint(new Point(ghostX, tileRailTop));
            Canvas.SetLeft(tileGhost, ghostPos.X);
            Canvas.SetTop(tileGhost, ghostPos.Y);
            double boundary = TileBoundaryX(TileInsertionIndex(positionInRail.X));
            var barPos = toOverlay.TransformPoint(new Point(boundary, tileRailTop));
            Canvas.SetLeft(tileDropBar, barPos.X - tileDropBar.Width / 2);
            Canvas.SetTop(tileDropBar, barPos.Y);
        }

        private int TileInsertionIndex(double x)
        {
            int index = 0;
            foreach (FrameworkElement child in ToolRail.Children)
            {
                if (child == dragTile)
                    continue;
                double left = child.TransformToVisual(ToolRail).TransformPoint(new Point(0, 0)).X;
                if (x > left + child.ActualWidth / 2)
                    index++;
                else
                    break;
            }
            return index;
        }

        private double TileBoundaryX(int target)
        {
            int seen = 0;
            double lastRight = 0;
            foreach (FrameworkElement child in ToolRail.Children)
            {
                if (child == dragTile)
                    continue;
                double left = child.TransformToVisual(ToolRail).TransformPoint(new Point(0, 0)).X;
                if (seen == target)
                    return left - 3;
                lastRight = left + child.ActualWidth;
                seen++;
            }
            return lastRight + 3;
        }

        private void EndTileDrag()
        {
            tileTimer.Stop();
            if (dragTile != null)
                dragTile.Opacity = 1;
            if (tileGhost != null)
            {
                ToolOverlay.Children.Remove(tileGhost);
                tileGhost = null;
            }
            if (tileDropBar != null)
            {
                ToolOverlay.Children.Remove(tileDropBar);
                tileDropBar = null;
            }
            ToolScroll.HorizontalScrollMode = tileScrollMode;
            tileDragging = false;
            dragTile = null;
            tilePointerId = null;
        }
    }
}
