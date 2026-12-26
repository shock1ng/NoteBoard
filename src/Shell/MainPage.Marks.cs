using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private readonly List<Point> markPoints = new List<Point>();
        private readonly SolidColorBrush markBrush = new SolidColorBrush();
        private DispatcherTimer laserTimer;
        private DateTime laserReleasedAt;
        private uint? markPointer;
        private Point markStart;
        private PdfPageView markView;
        private PdfMark selectedMark;
        private ShapeHandle markHandle;

        private bool IsMarkTool => tool == RadialInkCommand.Laser || InkToolPreset.IsShape(tool);

        private void Mark_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var input = (FrameworkElement)sender;
            var view = (PdfPageView)input.Tag;
            var point = e.GetCurrentPoint(input);
            if (markPointer.HasValue || (!IsMarkTool && tool != RadialInkCommand.Pan) || busy || view.InkKey == null ||
                e.Pointer.PointerDeviceType == PointerDeviceType.Touch ||
                (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse ? !point.Properties.IsLeftButtonPressed : !point.IsInContact))
            {
                return;
            }

            var handle = view == markView && selectedMark != null
                ? selectedMark.HitHandle(point.Position, 9 / Viewer.ZoomFactor) : ShapeHandle.None;
            var hit = handle != ShapeHandle.None ? selectedMark : tool == RadialInkCommand.Laser ? null :
                PdfMark.HitTest(view.Ink.Strokes, point.Position, 6 / Viewer.ZoomFactor);
            CancelMark();
            // Let the viewer pan when the pointer misses all shapes.
            if ((hit == null && tool == RadialInkCommand.Pan) || !input.CapturePointer(e.Pointer))
                return;

            QuickTools.Close();
            SelectPage(view.Index);
            markView = view;
            markPointer = e.Pointer.PointerId;
            markStart = ClampMarkPoint(point.Position);
            e.Handled = true;
            if (hit != null)
            {
                markHandle = handle;
                SelectMark(view, hit);
                return;
            }
            markPoints.Clear();
            markPoints.Add(markStart);
            markBrush.Color = CurrentInkColor;
            view.MarkPreview.Stroke = markBrush;
            view.MarkPreview.StrokeThickness = CurrentInkWidth;
            view.MarkPreview.Opacity = 1;
            view.MarkPreview.Points = new PointCollection { markStart, new Point(markStart.X + 0.01, markStart.Y) };
        }

        private void Mark_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (markPointer != e.Pointer.PointerId)
            {
                return;
            }

            var end = ClampMarkPoint(e.GetCurrentPoint(markView.MarkInput).Position);
            UpdateMarkPreview(end, (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0, false);
            e.Handled = true;
        }

        private void Mark_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (markPointer != e.Pointer.PointerId)
            {
                return;
            }

            var view = markView;
            var end = ClampMarkPoint(e.GetCurrentPoint(view.MarkInput).Position);
            bool laser = tool == RadialInkCommand.Laser;
            var result = UpdateMarkPreview(end, (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0, true);
            markPointer = null;
            view.MarkInput.ReleasePointerCapture(e.Pointer);
            if (laser)
            {
                laserReleasedAt = DateTime.UtcNow;
                if (laserTimer == null)
                {
                    laserTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
                    laserTimer.Tick += (timer, args) =>
                    {
                        double opacity = 1 - (DateTime.UtcNow - laserReleasedAt).TotalMilliseconds / 680;
                        if (opacity <= 0)
                        {
                            CancelMark();
                        }
                        else
                        {
                            if (markView != null)
                                markView.MarkPreview.Opacity = opacity;
                        }
                    };
                }
                laserTimer.Start();
            }
            else
            {
                var original = selectedMark;
                CancelMark();
                if (original != null && (result == original.Points || !HasDrawnMark(result)))
                    SelectMark(view, original);
                else if (result.Count > 1 && HasDrawnMark(result))
                {
                    var builder = new InkStrokeBuilder();
                    builder.SetDefaultDrawingAttributes(original?.Stroke.DrawingAttributes ?? CreateInkAttributes(true));
                    var stroke = builder.CreateStroke(result);
                    var saved = original == null ? view.Ink.AddStroke(stroke) : view.Ink.ReplaceStroke(original.Stroke, stroke);
                    if (saved != null)
                        SelectMark(view, new PdfMark(saved));
                }
            }
            e.Handled = true;
        }

        private static bool HasDrawnMark(IReadOnlyList<Point> points)
        {
            for (int index = 1; index < points.Count; index++)
            {
                if (PageMarkGeometry.DistanceSquared(points[0], points[index]) > 4)
                {
                    return true;
                }
            }
            return false;
        }

        private IReadOnlyList<Point> UpdateMarkPreview(Point end, bool constrain, bool final)
        {
            if (selectedMark != null)
            {
                var points = PageMarkGeometry.DistanceSquared(markStart, end) * Viewer.ZoomFactor * Viewer.ZoomFactor < 2.25
                    ? selectedMark.Points : selectedMark.Drag(markHandle, end.X - markStart.X, end.Y - markStart.Y, markView.Height);
                ShowMarkHandles(points);
                SetMarkPreview(points == selectedMark.Points ? Array.Empty<Point>() : points);
                return points;
            }

            bool freePath = tool == RadialInkCommand.Laser || tool == RadialInkCommand.Polyline ||
                tool == RadialInkCommand.Polygon;
            if (freePath)
            {
                double min = final ? 0 : 4;
                if (PageMarkGeometry.DistanceSquared(markPoints[markPoints.Count - 1], end) > min)
                {
                    if (markPoints.Count >= (tool == RadialInkCommand.Laser ? 72 : 500))
                    {
                        if (tool == RadialInkCommand.Laser)
                            markPoints.RemoveAt(0);
                        else
                            markPoints.RemoveAt(markPoints.Count - 1);
                    }
                    markPoints.Add(end);
                }
            }
            else if (constrain && (tool == RadialInkCommand.Rectangle || tool == RadialInkCommand.Ellipse))
            {
                double dx = end.X - markStart.X, dy = end.Y - markStart.Y;
                double delta = Math.Min(Math.Abs(dx), Math.Abs(dy));
                end = new Point(markStart.X + Math.Sign(dx) * delta, markStart.Y + Math.Sign(dy) * delta);
            }

            var result = tool == RadialInkCommand.Laser ? markPoints.ToArray() :
                PageMarkGeometry.Build(tool, markStart, end, markPoints, CurrentInkWidth);
            SetMarkPreview(result);
            return result;
        }

        private void SetMarkPreview(IReadOnlyList<Point> result)
        {
            var preview = new PointCollection();
            foreach (var point in result)
            {
                preview.Add(point);
            }
            if (tool == RadialInkCommand.Laser && preview.Count == 1)
            {
                preview.Add(new Point(preview[0].X + 0.01, preview[0].Y));
            }
            markView.MarkPreview.Points = preview;
        }

        private Point ClampMarkPoint(Point value) => new Point(
            Math.Max(0, Math.Min(ReferenceWidth, value.X)),
            Math.Max(0, Math.Min(markView.Height, value.Y)));

        private void SelectMark(PdfPageView view, PdfMark mark)
        {
            markView = view;
            selectedMark = mark;
            markBrush.Color = mark.Stroke.DrawingAttributes.Color;
            view.MarkPreview.Stroke = markBrush;
            view.MarkPreview.StrokeThickness = mark.Width;
            view.MarkPreview.Opacity = 1;
            ShowMarkHandles(mark.Points);
        }

        private void ShowMarkHandles(IReadOnlyList<Point> points)
        {
            var layer = markView.MarkHandles;
            var handles = selectedMark.Handles;
            var box = PdfMark.Bounds(points);
            double unit = 1 / Viewer.ZoomFactor;
            if (layer.Children.Count == 0)
            {
                var blue = new SolidColorBrush(Color.FromArgb(255, 35, 108, 218));
                var white = new SolidColorBrush(Colors.White);
                if (!selectedMark.IsSegment)
                    layer.Children.Add(new Rectangle { Stroke = blue, StrokeDashArray = new DoubleCollection { 4, 3 } });
                foreach (var handle in handles)
                    layer.Children.Add(new Ellipse { Stroke = blue, Fill = white });
            }
            int index = 0;
            if (!selectedMark.IsSegment)
            {
                var outline = (Rectangle)layer.Children[index++];
                outline.Width = box.Width;
                outline.Height = box.Height;
                outline.StrokeThickness = unit;
                Canvas.SetLeft(outline, box.Left);
                Canvas.SetTop(outline, box.Top);
            }
            foreach (var handle in handles)
            {
                var p = PdfMark.Position(handle, points, box);
                var grip = (Ellipse)layer.Children[index++];
                grip.Width = grip.Height = 10 * unit;
                grip.StrokeThickness = 2 * unit;
                Canvas.SetLeft(grip, p.X - 5 * unit);
                Canvas.SetTop(grip, p.Y - 5 * unit);
            }
        }

        private sealed class PdfMark
        {
            internal readonly InkStroke Stroke;
            internal readonly Point[] Points;
            internal readonly double Width;
            internal readonly bool IsSegment;
            internal ShapeHandle[] Handles => IsSegment ? PageMarkGeometry.SegmentHandles : PageMarkGeometry.BoxHandles;
            private readonly Rect bounds;

            internal PdfMark(InkStroke stroke)
            {
                Stroke = stroke;
                Width = stroke.DrawingAttributes.Size.Width;
                Points = stroke.GetInkPoints().Select(p => p.Position).ToArray();
                bounds = Bounds(Points);
                // An ISF arrow goes from the tail to the tip, then back to the tip between wings.
                IsSegment = Points.Length == 2 || (Points.Length == 5 && Points[1] == Points[3] && Points[0] != Points[4]);
            }

            internal static PdfMark HitTest(IReadOnlyList<InkStroke> strokes, Point p, double tolerance)
            {
                for (int i = strokes.Count - 1; i >= 0; i--)
                {
                    var stroke = strokes[i];
                    var rect = stroke.BoundingRect;
                    if (p.X < rect.Left - tolerance || p.X > rect.Right + tolerance ||
                        p.Y < rect.Top - tolerance || p.Y > rect.Bottom + tolerance)
                        continue;

                    // These drawing attributes also distinguish shapes in existing ISF files.
                    var attr = stroke.DrawingAttributes;
                    if (!attr.IgnorePressure || attr.FitToCurve || attr.DrawAsHighlighter)
                        continue;
                    var mark = new PdfMark(stroke);
                    double distance = tolerance + mark.Width / 2;
                    for (int j = 1; j < mark.Points.Length; j++)
                        if (PageMarkGeometry.DistanceToSegmentSquared(p, mark.Points[j - 1], mark.Points[j]) <= distance * distance)
                            return mark;
                }
                return null;
            }

            internal static Rect Bounds(IReadOnlyList<Point> points) => new Rect(
                new Point(points.Min(p => p.X), points.Min(p => p.Y)),
                new Point(points.Max(p => p.X), points.Max(p => p.Y)));

            internal static Point Position(ShapeHandle handle, IReadOnlyList<Point> points, Rect box) =>
                handle == ShapeHandle.Start || handle == ShapeHandle.End
                    ? PageMarkGeometry.HandlePosition(handle, points[0], points[1])
                    : PageMarkGeometry.HandlePosition(handle, new Point(box.Left, box.Top), new Point(box.Right, box.Bottom));

            internal ShapeHandle HitHandle(Point p, double radius)
            {
                var result = ShapeHandle.None;
                double nearest = radius * radius;
                foreach (var handle in Handles)
                {
                    double distance = PageMarkGeometry.DistanceSquared(p, Position(handle, Points, bounds));
                    if (distance < nearest)
                    {
                        nearest = distance;
                        result = handle;
                    }
                }
                return result;
            }

            internal IReadOnlyList<Point> Drag(ShapeHandle handle, double dx, double dy, double height)
            {
                if (handle == ShapeHandle.None)
                {
                    dx = Math.Max(-bounds.Left, Math.Min(ReferenceWidth - bounds.Right, dx));
                    dy = Math.Max(-bounds.Top, Math.Min(height - bounds.Bottom, dy));
                    if (dx == 0 && dy == 0)
                        return Points;
                    return Points.Select(p => new Point(p.X + dx, p.Y + dy)).ToArray();
                }
                var grip = Position(handle, Points, bounds);
                dx = Math.Max(-grip.X, Math.Min(ReferenceWidth - grip.X, dx));
                dy = Math.Max(-grip.Y, Math.Min(height - grip.Y, dy));
                if (IsSegment)
                {
                    var target = new Point(grip.X + dx, grip.Y + dy);
                    var command = Points.Length == 2 ? RadialInkCommand.Line : RadialInkCommand.Arrow;
                    return PageMarkGeometry.Build(command, handle == ShapeHandle.Start ? target : Points[0],
                        handle == ShapeHandle.End ? target : Points[1], null, Width);
                }

                double min = Math.Min(2, Math.Min(bounds.Width, bounds.Height));
                var resized = PageMarkGeometry.ResizeBox(handle, bounds, dx, dy, min);
                if (resized == bounds)
                    return Points;
                if (bounds.Width == 0 || bounds.Height == 0)
                {
                    // Recover a rectangle or oval originally drawn with one dimension collapsed.
                    var command = Points.Length == 65 ? RadialInkCommand.Ellipse :
                        Points.Length == 97 ? RadialInkCommand.Cloud : RadialInkCommand.Rectangle;
                    return PageMarkGeometry.Build(command, new Point(resized.Left, resized.Top),
                        new Point(resized.Right, resized.Bottom), null, Width);
                }
                return Points.Select(p => new Point(
                    resized.Left + (p.X - bounds.Left) * resized.Width / bounds.Width,
                    resized.Top + (p.Y - bounds.Top) * resized.Height / bounds.Height)).ToArray();
            }
        }

        private void Mark_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (markPointer == e.Pointer.PointerId)
            {
                CancelMark();
                e.Handled = true;
            }
        }

        private void CancelMark()
        {
            laserTimer?.Stop();
            var view = markView;
            markView = null;
            selectedMark = null;
            bool captureActive = markPointer.HasValue;
            markPointer = null;
            if (captureActive)
            {
                view?.MarkInput.ReleasePointerCaptures();
            }
            markPoints.Clear();
            if (view != null)
            {
                view.MarkHandles.Children.Clear();
                view.MarkPreview.Points = new PointCollection();
            }
        }
    }
}
