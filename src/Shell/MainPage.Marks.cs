using System;
using System.Collections.Generic;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Input.Inking;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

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

        private bool IsMarkTool => tool == RadialInkCommand.Laser || InkToolPreset.IsShape(tool);

        private void Mark_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var input = (FrameworkElement)sender;
            var view = (PdfPageView)input.Tag;
            var point = e.GetCurrentPoint(input);
            if (markPointer.HasValue || !IsMarkTool || busy || view.InkKey == null ||
                e.Pointer.PointerDeviceType == PointerDeviceType.Touch ||
                (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse ? !point.Properties.IsLeftButtonPressed : !point.IsInContact) ||
                !input.CapturePointer(e.Pointer))
            {
                return;
            }

            QuickTools.Close();
            CancelMark();
            SelectPage(view.Index);
            markView = view;
            markPointer = e.Pointer.PointerId;
            markStart = ClampMarkPoint(point.Position);
            markPoints.Clear();
            markPoints.Add(markStart);
            markBrush.Color = CurrentInkColor;
            view.MarkPreview.Stroke = markBrush;
            view.MarkPreview.StrokeThickness = CurrentInkWidth;
            view.MarkPreview.Opacity = 1;
            view.MarkPreview.Points = new PointCollection { markStart, new Point(markStart.X + 0.01, markStart.Y) };
            e.Handled = true;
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
                CancelMark();
                if (result.Count > 1 && HasDrawnMark(result))
                {
                    var builder = new InkStrokeBuilder();
                    builder.SetDefaultDrawingAttributes(CreateInkAttributes(true));
                    view.Ink.AddStroke(builder.CreateStroke(result));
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
            return result;
        }

        private Point ClampMarkPoint(Point value) => new Point(
            Math.Max(0, Math.Min(ReferenceWidth, value.X)),
            Math.Max(0, Math.Min(markView.Height, value.Y)));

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
            bool captureActive = markPointer.HasValue;
            markPointer = null;
            if (captureActive)
            {
                view?.MarkInput.ReleasePointerCaptures();
            }
            markPoints.Clear();
            if (view != null)
                view.MarkPreview.Points = new PointCollection();
        }
    }
}
