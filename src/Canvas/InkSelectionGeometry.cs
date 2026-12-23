using System;
using System.Collections.Generic;
using Windows.Foundation;

namespace JohnnyboardPdf
{
    internal sealed class InkSelectionGeometry
    {
        private const double Epsilon = 0.0000001;
        private readonly Edge[] edges;

        internal readonly struct Vertex
        {
            internal readonly Point Position;
            internal readonly double Pressure;

            internal Vertex(double x, double y, double pressure)
            {
                Position = new Point(x, y);
                Pressure = pressure;
            }

            internal static Vertex Interpolate(Vertex start, Vertex end, double t) => new Vertex(
                start.Position.X + (end.Position.X - start.Position.X) * t,
                start.Position.Y + (end.Position.Y - start.Position.Y) * t,
                start.Pressure + (end.Pressure - start.Pressure) * t);
        }

        internal sealed class Fragment
        {
            internal readonly bool Selected;
            internal readonly List<Vertex> Vertices = new List<Vertex>();

            internal Fragment(bool selected, Vertex start)
            {
                Selected = selected;
                Vertices.Add(start);
            }
        }

        private readonly struct Edge
        {
            internal readonly Point Start;
            internal readonly Point End;
            internal readonly Rect Bounds;

            internal Edge(Point start, Point end)
            {
                Start = start;
                End = end;
                Bounds = Enclose(start, end);
            }
        }

        internal InkSelectionGeometry(IReadOnlyList<Point> points)
        {
            var boundary = new List<Edge>(points.Count);
            var bounds = new Rect(points[0].X, points[0].Y, 0, 0);
            for (int index = 0; index < points.Count; index++)
            {
                var edge = new Edge(points[index], points[(index + 1) % points.Count]);
                if (edge.Bounds.Width + edge.Bounds.Height > Epsilon)
                    boundary.Add(edge);
                bounds = Union(bounds, edge.Bounds);
            }
            Bounds = bounds;
            edges = boundary.ToArray();
        }

        internal Rect Bounds { get; }

        internal bool Contains(Point point)
        {
            if (!InBounds(Bounds, point))
                return false;
            bool inside = false;
            foreach (var edge in edges)
            {
                if (point.Y < edge.Bounds.Top - Epsilon || point.Y > edge.Bounds.Bottom + Epsilon)
                    continue;
                Point a = edge.Start, b = edge.End;
                if (InBounds(edge.Bounds, point) &&
                    Math.Abs(Cross(b.X - a.X, b.Y - a.Y, point.X - a.X, point.Y - a.Y)) <=
                    Epsilon * (edge.Bounds.Width + edge.Bounds.Height))
                    return true;
                if ((a.Y > point.Y) != (b.Y > point.Y) &&
                    point.X < a.X + (point.Y - a.Y) * (b.X - a.X) / (b.Y - a.Y))
                    inside = !inside;
            }
            return inside;
        }

        internal bool IntersectsSegment(Point start, Point end)
        {
            var box = Enclose(start, end);
            if (!Overlaps(Bounds, box))
                return false;
            if (Contains(start) || Contains(end))
                return true;
            foreach (var edge in edges)
            {
                if (Overlaps(edge.Bounds, box) &&
                    Intersection(start, end, edge, out _, out _))
                    return true;
            }
            return false;
        }

        internal bool IntersectsBox(Rect box)
        {
            if (!Overlaps(Bounds, box))
                return false;
            foreach (var edge in edges)
            {
                if (InBounds(box, edge.Start))
                    return true;
            }
            var a = new Point(box.Left, box.Top);
            var b = new Point(box.Right, box.Top);
            var c = new Point(box.Right, box.Bottom);
            var d = new Point(box.Left, box.Bottom);
            return IntersectsSegment(a, b) || IntersectsSegment(b, c) ||
                IntersectsSegment(c, d) || IntersectsSegment(d, a);
        }

        internal bool TrySplit(IReadOnlyList<Vertex> path, int maxFragments, out List<Fragment> fragments)
        {
            var parts = new List<Fragment>();
            fragments = parts;
            if (path.Count == 0)
                return true;
            if (maxFragments < 1)
                return false;
            if (path.Count == 1)
            {
                fragments.Add(new Fragment(Contains(path[0].Position), path[0]));
                return true;
            }

            var cuts = new List<double>();
            for (int index = 1; index < path.Count; index++)
            {
                Vertex start = path[index - 1], end = path[index];
                var box = Enclose(start.Position, end.Position);
                cuts.Clear();
                if (Overlaps(Bounds, box))
                {
                    foreach (var edge in edges)
                    {
                        if (Overlaps(edge.Bounds, box) && Intersection(start.Position, end.Position, edge,
                            out double first, out double last))
                        {
                            AddCut(cuts, first);
                            AddCut(cuts, last);
                        }
                    }
                }
                cuts.Sort();
                cuts.Add(1);

                // Classify intervals between crossings; a vertex touch alone does not split a stroke.
                double intervalStart = 0;
                double runStart = 0;
                bool? runSelected = null;
                foreach (double cut in cuts)
                {
                    if (cut - intervalStart <= Epsilon)
                        continue;
                    bool selected = Contains(Vertex.Interpolate(start, end, (intervalStart + cut) / 2).Position);
                    if (runSelected.HasValue && runSelected.Value != selected)
                    {
                        if (!AppendRun(runSelected.Value, intervalStart))
                            return false;
                        runStart = intervalStart;
                    }
                    runSelected = selected;
                    intervalStart = cut;
                }
                if (!AppendRun(runSelected.GetValueOrDefault(), 1))
                    return false;

                bool AppendRun(bool selected, double endFraction)
                {
                    if (parts.Count == 0 || parts[parts.Count - 1].Selected != selected)
                    {
                        if (parts.Count == maxFragments)
                            return false;
                        parts.Add(new Fragment(selected, Vertex.Interpolate(start, end, runStart)));
                    }
                    parts[parts.Count - 1].Vertices.Add(Vertex.Interpolate(start, end, endFraction));
                    return true;
                }
            }
            return true;
        }

        private static void AddCut(List<double> cuts, double fraction)
        {
            if (fraction > Epsilon && fraction < 1 - Epsilon)
                cuts.Add(fraction);
        }

        private static bool Intersection(Point start, Point end, Edge edge, out double first, out double last)
        {
            double dx = end.X - start.X, dy = end.Y - start.Y;
            double ex = edge.End.X - edge.Start.X, ey = edge.End.Y - edge.Start.Y;
            double ax = edge.Start.X - start.X, ay = edge.Start.Y - start.Y;
            double cross = Cross(dx, dy, ex, ey);
            first = last = 0;
            if (Math.Abs(cross) > Epsilon)
            {
                first = last = Cross(ax, ay, ex, ey) / cross;
                double u = Cross(ax, ay, dx, dy) / cross;
                return first >= -Epsilon && first <= 1 + Epsilon && u >= -Epsilon && u <= 1 + Epsilon;
            }

            double length = dx * dx + dy * dy;
            if (length <= Epsilon * Epsilon || Math.Abs(Cross(ax, ay, dx, dy)) >
                Epsilon * (Math.Abs(dx) + Math.Abs(dy)))
                return false;
            double a = (ax * dx + ay * dy) / length;
            double b = a + (ex * dx + ey * dy) / length;
            first = Math.Max(0, Math.Min(a, b));
            last = Math.Min(1, Math.Max(a, b));
            return first <= last + Epsilon;
        }

        private static double Cross(double ax, double ay, double bx, double by) => ax * by - ay * bx;

        private static Rect Enclose(Point a, Point b) => new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
            Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

        internal static Rect Union(Rect a, Rect b)
        {
            double left = Math.Min(a.Left, b.Left), top = Math.Min(a.Top, b.Top);
            return new Rect(left, top, Math.Max(a.Right, b.Right) - left, Math.Max(a.Bottom, b.Bottom) - top);
        }

        internal static bool Overlaps(Rect a, Rect b) =>
            a.Left <= b.Right && a.Right >= b.Left && a.Top <= b.Bottom && a.Bottom >= b.Top;

        private static bool InBounds(Rect box, Point point) =>
            point.X >= box.Left - Epsilon && point.X <= box.Right + Epsilon &&
            point.Y >= box.Top - Epsilon && point.Y <= box.Bottom + Epsilon;
    }
}
