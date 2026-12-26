using System;
using System.Collections.Generic;
using Windows.Foundation;

namespace JohnnyboardPdf
{
    [Flags]
    internal enum ShapeHandle
    {
        None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8,
        TopLeft = Top | Left, TopRight = Top | Right,
        BottomLeft = Bottom | Left, BottomRight = Bottom | Right,
        Start = 16, End = 32
    }

    internal static class PageMarkGeometry
    {
        internal static readonly ShapeHandle[] BoxHandles =
        {
            ShapeHandle.TopLeft, ShapeHandle.Top, ShapeHandle.TopRight, ShapeHandle.Right,
            ShapeHandle.BottomRight, ShapeHandle.Bottom, ShapeHandle.BottomLeft, ShapeHandle.Left
        };
        internal static readonly ShapeHandle[] SegmentHandles = { ShapeHandle.Start, ShapeHandle.End };

        internal static Point HandlePosition(ShapeHandle handle, Point start, Point end)
        {
            if (handle == ShapeHandle.Start) return start;
            if (handle == ShapeHandle.End) return end;
            double x = (handle & ShapeHandle.Left) != 0 ? start.X :
                (handle & ShapeHandle.Right) != 0 ? end.X : (start.X + end.X) / 2;
            double y = (handle & ShapeHandle.Top) != 0 ? start.Y :
                (handle & ShapeHandle.Bottom) != 0 ? end.Y : (start.Y + end.Y) / 2;
            return new Point(x, y);
        }

        internal static Rect ResizeBox(ShapeHandle handle, Rect original, double dx, double dy, double minSize = 5)
        {
            double left = original.Left, top = original.Top, right = original.Right, bottom = original.Bottom;
            if ((handle & ShapeHandle.Left) != 0) left = Math.Min(left + dx, right - minSize);
            if ((handle & ShapeHandle.Right) != 0) right = Math.Max(right + dx, left + minSize);
            if ((handle & ShapeHandle.Top) != 0) top = Math.Min(top + dy, bottom - minSize);
            if ((handle & ShapeHandle.Bottom) != 0) bottom = Math.Max(bottom + dy, top + minSize);
            return new Rect(left, top, right - left, bottom - top);
        }

        internal static IReadOnlyList<Point> Build(RadialInkCommand tool, Point start, Point end,
            IReadOnlyList<Point> gesture, double width)
        {
            double x = Math.Min(start.X, end.X);
            double y = Math.Min(start.Y, end.Y);
            double w = Math.Abs(start.X - end.X);
            double h = Math.Abs(start.Y - end.Y);
            switch (tool)
            {
                case RadialInkCommand.Rectangle:
                    return new[] { new Point(x, y), new Point(x + w, y), new Point(x + w, y + h), new Point(x, y + h), new Point(x, y) };
                case RadialInkCommand.Ellipse:
                    return Outline(x, y, w, h, false);
                case RadialInkCommand.Cloud:
                    return Outline(x, y, w, h, true);
                case RadialInkCommand.Arrow:
                    return Arrow(start, end, width);
                case RadialInkCommand.Polyline:
                case RadialInkCommand.Polygon:
                    var points = Simplify(gesture, Math.Max(5, width * 2));
                    if (tool == RadialInkCommand.Polygon && points.Count >= 3)
                    {
                        points.Add(points[0]);
                    }
                    return points;
                default:
                    return new[] { start, end };
            }
        }

        private static Point[] Arrow(Point start, Point end, double width)
        {
            double angle = Math.Atan2(end.Y - start.Y, end.X - start.X);
            double length = Math.Min(Math.Max(15, width * 4), Math.Sqrt(DistanceSquared(start, end)) * 0.4);
            const double wing = Math.PI / 6;
            return new[] { start, end,
                new Point(end.X - length * Math.Cos(angle - wing), end.Y - length * Math.Sin(angle - wing)),
                end, new Point(end.X - length * Math.Cos(angle + wing), end.Y - length * Math.Sin(angle + wing)) };
        }

        private static Point[] Outline(double x, double y, double w, double h, bool cloud)
        {
            int segments = cloud ? 96 : 64;
            var points = new Point[segments + 1];
            for (int index = 0; index < segments; index++)
            {
                double angle = index * 2 * Math.PI / segments;
                double radius = cloud ? 0.86 + 0.14 * Math.Abs(Math.Cos(5 * angle)) : 1;
                points[index] = new Point(x + w * (1 + radius * Math.Cos(angle)) / 2,
                    y + h * (1 + radius * Math.Sin(angle)) / 2);
            }
            points[segments] = points[0];
            return points;
        }

        private static List<Point> Simplify(IReadOnlyList<Point> points, double tolerance)
        {
            if (points.Count < 3)
            {
                return new List<Point>(points);
            }

            var keep = new bool[points.Count];
            var ranges = new Stack<Tuple<int, int>>();
            keep[0] = keep[points.Count - 1] = true;
            ranges.Push(Tuple.Create(0, points.Count - 1));
            while (ranges.Count > 0)
            {
                var range = ranges.Pop();
                int furthest = -1;
                double max = tolerance * tolerance;
                for (int i = range.Item1 + 1; i < range.Item2; i++)
                {
                    double distance = DistanceToSegmentSquared(points[i], points[range.Item1], points[range.Item2]);
                    if (distance > max)
                    {
                        max = distance;
                        furthest = i;
                    }
                }
                if (furthest >= 0)
                {
                    keep[furthest] = true;
                    ranges.Push(Tuple.Create(range.Item1, furthest));
                    ranges.Push(Tuple.Create(furthest, range.Item2));
                }
            }

            var result = new List<Point>();
            for (int i = 0; i < points.Count; i++)
            {
                if (keep[i])
                {
                    result.Add(points[i]);
                }
            }
            return result;
        }

        internal static double DistanceToSegmentSquared(Point point, Point start, Point end)
        {
            double dx = end.X - start.X;
            double dy = end.Y - start.Y;
            double extent = dx * dx + dy * dy;
            double t = extent == 0 ? 0 : ((point.X - start.X) * dx + (point.Y - start.Y) * dy) / extent;
            t = Math.Max(0, Math.Min(1, t));
            return DistanceSquared(point, new Point(start.X + t * dx, start.Y + t * dy));
        }

        internal static double DistanceSquared(Point a, Point b)
        {
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            return dx * dx + dy * dy;
        }
    }
}
