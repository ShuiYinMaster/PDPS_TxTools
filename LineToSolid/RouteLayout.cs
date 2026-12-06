using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace TxTools.LineToSolid
{
    internal readonly struct RoutePoint
    {
        public double X { get; }
        public double Y { get; }
        public double Z { get; }

        [JsonConstructor]
        public RoutePoint(double x, double y, double z) { X = x; Y = y; Z = z; }

        internal double Length => Math.Sqrt(Dot(this, this));
        internal bool IsFinite => Finite(X) && Finite(Y) && Finite(Z);
        internal static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
        internal static RoutePoint Up => new RoutePoint(0, 0, 1);
        internal RoutePoint Unit() => this * (1 / Length);
        internal static double Dot(RoutePoint a, RoutePoint b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        internal static RoutePoint Cross(RoutePoint a, RoutePoint b) =>
            new RoutePoint(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        public static RoutePoint operator +(RoutePoint a, RoutePoint b) => new RoutePoint(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static RoutePoint operator -(RoutePoint a, RoutePoint b) => new RoutePoint(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static RoutePoint operator *(RoutePoint a, double scale) => new RoutePoint(a.X * scale, a.Y * scale, a.Z * scale);
    }

    internal static class RouteConstraints
    {
        internal static RoutePoint AtElevation(RoutePoint point, double? z) =>
            z.HasValue ? new RoutePoint(point.X, point.Y, z.Value) : point;

        internal static RoutePoint Guide(RoutePoint delta, RouteDirection direction, RoutePoint reference = default)
        {
            if (direction == RouteDirection.WorldAxes)
            {
                double x = Math.Abs(delta.X), y = Math.Abs(delta.Y), z = Math.Abs(delta.Z);
                if (x >= y && x >= z) return new RoutePoint(delta.X, 0, 0);
                return y >= z ? new RoutePoint(0, delta.Y, 0) : new RoutePoint(0, 0, delta.Z);
            }
            if (direction != RouteDirection.Diagonal || (delta.X == 0 && delta.Y == 0)) return delta;
            const double step = Math.PI / 4;
            double heading = Math.Atan2(reference.Y, reference.X);
            double angle = Math.Atan2(delta.Y, delta.X) - heading;
            double snapped = heading + Math.Round(angle / step, MidpointRounding.AwayFromZero) * step;
            double xAxis = Math.Cos(snapped), yAxis = Math.Sin(snapped);
            double distance = delta.X * xAxis + delta.Y * yAxis;
            return new RoutePoint(xAxis * distance, yAxis * distance, delta.Z);
        }

        internal static (RoutePoint Before, RoutePoint After) ChamferRightAngle(
            RoutePoint before, RoutePoint corner, RoutePoint after, double setback)
        {
            var incoming = corner - before;
            var outgoing = after - corner;
            if (!RoutePoint.Finite(setback) || setback < RoutePath.MinLength ||
                setback > Math.Min(incoming.Length, outgoing.Length) - RoutePath.MinLength)
                throw new InvalidOperationException("倒角退距须小于两侧直段的长度。");
            if (Math.Abs(incoming.Z) > RoutePath.MinLength || Math.Abs(outgoing.Z) > RoutePath.MinLength ||
                Math.Abs(RoutePoint.Dot(incoming.Unit(), outgoing.Unit())) > Math.Sin(Math.PI / 360))
                throw new InvalidOperationException("45° 倒角适用于同一标高的直角节点。");
            return (corner - incoming.Unit() * setback, corner + outgoing.Unit() * setback);
        }
    }

    internal sealed class RoutePath
    {
        internal const double MinLength = 0.001;
        public List<RoutePoint> Nodes = new List<RoutePoint>();
        public bool Closed;

        internal int SegmentCount => Closed ? Nodes.Count : Nodes.Count - 1;
        internal int Next(int i) => (i + 1) % Nodes.Count;
        internal bool HasCorner(int i) => Closed || (i > 0 && i < Nodes.Count - 1);
        internal int Previous(int i) => (i + Nodes.Count - 1) % Nodes.Count;

        internal void Validate()
        {
            if (Nodes == null || Nodes.Count < (Closed ? 3 : 2) || Nodes.Any(point => !point.IsFinite))
                throw new InvalidOperationException("路径包含无效坐标或节点不足。");
            for (int i = 0; i < SegmentCount; i++)
                if ((Nodes[Next(i)] - Nodes[i]).Length < MinLength)
                    throw new InvalidOperationException($"第 {i + 1} 段过短，最小长度为 {MinLength} mm。");
        }

        internal RoutePoint PointAtLength(int anchor, int end, double length)
        {
            RoutePoint direction = Nodes[end] - Nodes[anchor];
            if (direction.Length < MinLength || !RoutePoint.Finite(length) || length < MinLength)
                throw new InvalidOperationException("请先设置两个不同的端点和有效的段长度。");
            return Nodes[anchor] + direction.Unit() * length;
        }
    }

    internal sealed class TraySection
    {
        internal RoutePoint[] Base { get; set; }
        internal double Height { get; set; }
        // A vertical run has no horizontal footprint. Store its spatial axis for the box.
        internal RoutePoint VerticalEnd { get; set; }
        internal double Width { get; set; }
        internal RoutePoint Anchor => Base[0];

        internal IEnumerable<RoutePoint> ClosedLocalOutline() =>
            Base.Select(point => point - Anchor).Append(default(RoutePoint));
    }

    internal sealed class PipeBend
    {
        internal RoutePoint Start, End, Center, Normal, Tangent;
        internal double Angle;

        internal RoutePoint Sample(double fraction)
        {
            RoutePoint radial = Start - Center;
            double angle = Angle * fraction;
            return Center + radial * Math.Cos(angle) + RoutePoint.Cross(Normal, radial) * Math.Sin(angle);
        }
    }

    internal sealed class PipeSection
    {
        internal RoutePoint Start, End;
        internal PipeBend Bend;
        internal int PipeIndex;
    }

    internal sealed class RouteLayout
    {
        internal readonly List<TraySection> Trays = new List<TraySection>();
        internal readonly List<PipeSection> Pipes = new List<PipeSection>();

        internal static RouteLayout Plan(IEnumerable<RoutePath> routes, RouteOptions options)
        {
            options.Validate();
            var layout = new RouteLayout();
            int index = 0;
            foreach (var route in routes)
            {
                index++;
                route.Validate();
                try
                {
                    var sides = SideOffsets(route);
                    if (options.Mode == RouteMode.Both)
                        CheckCombinedClearance(route, options);
                    if (options.Mode != RouteMode.Pipes) layout.PlanTrays(route, sides, options.Tray);
                    if (options.Mode != RouteMode.Tray) layout.PlanPipes(route, sides, options.Pipes);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"路径 {index}：{ex.Message}", ex);
                }
            }
            return layout;
        }

        // Both modes use the same signed lateral offset at each node, including S bends.
        private static RoutePoint[] SideOffsets(RoutePath route)
        {
            var segmentSides = new RoutePoint[route.SegmentCount];
            for (int i = 0; i < route.SegmentCount; i++)
            {
                var side = RoutePoint.Cross(RoutePoint.Up, route.Nodes[route.Next(i)] - route.Nodes[i]);
                if (side.Length >= RoutePath.MinLength) segmentSides[i] = side.Unit();
            }

            var nodeSides = new RoutePoint[route.Nodes.Count];
            for (int i = 0; i < nodeSides.Length; i++)
            {
                RoutePoint before = i == 0 && !route.Closed ? default : segmentSides[route.Previous(i)];
                RoutePoint after = i == route.SegmentCount ? default : segmentSides[i];
                if (before.Length == 0) nodeSides[i] = after;
                else if (after.Length == 0) nodeSides[i] = before;
                else
                {
                    RoutePoint bisector = before + after;
                    if (bisector.Length < 1e-4)
                        throw new InvalidOperationException("路径包含原地折返，请调整该节点。");
                    RoutePoint normal = bisector.Unit();
                    nodeSides[i] = normal * Math.Min(4, 1 / RoutePoint.Dot(normal, after));
                }
                if (nodeSides[i].Length == 0) nodeSides[i] = new RoutePoint(1, 0, 0);
            }
            return nodeSides;
        }

        private static void CheckCombinedClearance(RoutePath path, RouteOptions options)
        {
            double gap = options.Tray.OffsetY - (options.Pipes.OffsetY + options.Pipes.Diameter / 2);
            double span = (options.Pipes.PipeCount - 1) * options.Pipes.PipeSpacing;
            double first = options.Pipes.OffsetX - (options.Pipes.PipeLayout == MultiPipeLayout.SymmetricCentered ? span / 2 : 0);
            double trayCenter = options.Tray.OffsetX;
            double maxLateral = Math.Max(Math.Abs(first - trayCenter), Math.Abs(first + span - trayCenter));
            if (maxLateral + options.Pipes.Diameter / 2 > options.Tray.Width / 2 + 1e-6)
                throw new InvalidOperationException("水管超出线槽两侧，请调整线槽宽度、管道间距或侧向偏移。");
            if (gap < -1e-6)
                throw new InvalidOperationException("水管顶部高于线槽底面，请提高线槽或降低水管。");
            for (int i = 0; i < path.SegmentCount; i++)
            {
                RoutePoint run = path.Nodes[path.Next(i)] - path.Nodes[i];
                // A vertical run has no distinct lower route along the same horizontal centerline.
                if (RoutePoint.Cross(RoutePoint.Up, run).Length < RoutePath.MinLength)
                    throw new InvalidOperationException("同路生成的竖直段无法上下分层，可拆为两条路线分别布置。");
            }
        }

        private void PlanTrays(RoutePath path, RoutePoint[] sides, GeometryParams settings)
        {
            var up = RoutePoint.Up * settings.OffsetY;
            double width = settings.Width / 2;
            for (int i = 0; i < path.SegmentCount; i++)
            {
                int j = path.Next(i);
                RoutePoint start = path.Nodes[i] + up, end = path.Nodes[j] + up;
                RoutePoint direction = end - start;
                if (RoutePoint.Cross(RoutePoint.Up, direction).Length < RoutePath.MinLength)
                {
                    RoutePoint basePoint = start + sides[i] * settings.OffsetX;
                    Trays.Add(new TraySection
                    {
                        Base = new[] { basePoint }, VerticalEnd = basePoint + direction,
                        Width = settings.Width, Height = settings.Height
                    });
                    continue;
                }

                RoutePoint a = start + sides[i] * (settings.OffsetX - width);
                RoutePoint b = end + sides[j] * (settings.OffsetX - width);
                RoutePoint c = end + sides[j] * (settings.OffsetX + width);
                RoutePoint d = start + sides[i] * (settings.OffsetX + width);
                var along = new RoutePoint(direction.X, direction.Y, 0).Unit();
                if (RoutePoint.Dot(b - a, along) < RoutePath.MinLength ||
                    RoutePoint.Dot(c - d, along) < RoutePath.MinLength)
                    throw new InvalidOperationException($"第 {i + 1} 段容不下斜接线槽，请增加段长或减小线槽宽度。");
                RoutePoint normal = RoutePoint.Cross(b - a, c - a).Unit();
                if (Math.Abs(RoutePoint.Dot(d - a, normal)) <= 1e-5)
                    Trays.Add(new TraySection { Base = new[] { a, b, c, d }, Height = settings.Height });
                else
                {
                    Trays.Add(new TraySection { Base = new[] { a, b, c }, Height = settings.Height });
                    Trays.Add(new TraySection { Base = new[] { a, c, d }, Height = settings.Height });
                }
            }
        }

        private void PlanPipes(RoutePath route, RoutePoint[] sides, GeometryParams settings)
        {
            double radius = settings.Diameter / 2;
            for (int pipe = 0; pipe < settings.PipeCount; pipe++)
            {
                double lateral = settings.OffsetX + (settings.PipeLayout == MultiPipeLayout.OffsetFromStart
                    ? pipe : pipe - (settings.PipeCount - 1) / 2.0) * settings.PipeSpacing;
                var points = route.Nodes.Select((point, i) => point + sides[i] * lateral + RoutePoint.Up * settings.OffsetY).ToArray();
                var bends = new PipeBend[points.Length];
                for (int i = 0; i < route.SegmentCount; i++)
                {
                    int next = route.Next(i);
                    RoutePoint run = points[next] - points[i];
                    if (run.Length < RoutePath.MinLength || RoutePoint.Dot(run, route.Nodes[next] - route.Nodes[i]) <= 0)
                        throw new InvalidOperationException($"第 {pipe + 1} 根管在第 {i + 1} 段无法按当前间距布置。");
                }
                if (settings.RoundCornerForCylinder)
                    for (int i = 0; i < points.Length; i++)
                        if (route.HasCorner(i))
                            bends[i] = Fillet(points[route.Previous(i)], points[i], points[route.Next(i)], radius, settings.BendRadius);
                for (int i = 0; i < route.SegmentCount; i++)
                {
                    int next = route.Next(i);
                    Pipes.Add(new PipeSection
                    {
                        Start = bends[i]?.End ?? points[i], End = bends[next]?.Start ?? points[next],
                        Bend = bends[next], PipeIndex = pipe
                    });
                }
            }
        }

        private static PipeBend Fillet(RoutePoint start, RoutePoint node, RoutePoint end, double tubeRadius, double specified)
        {
            RoutePoint incoming = node - start, outgoing = end - node;
            RoutePoint a = incoming.Unit(), b = outgoing.Unit();
            double dot = Math.Max(-1, Math.Min(1, RoutePoint.Dot(a, b)));
            if (dot > 0.999999) return null;
            if (dot < -0.999999)
                throw new InvalidOperationException("水管含折返节点，无法生成平滑弯头。");
            double angle = Math.Acos(dot), tan = Math.Tan(angle / 2);
            double available = Math.Min(incoming.Length, outgoing.Length) * 0.49 / tan;
            double radius = specified > 0 ? specified : Math.Min(available, tubeRadius * 6);
            if (radius <= tubeRadius || radius > available + 1e-6)
                throw new InvalidOperationException("直段长度与拐弯半径不匹配，请拉长相邻段或调整管径及拐弯半径。");
            RoutePoint normal = RoutePoint.Cross(a, b).Unit();
            RoutePoint tangentStart = node - a * (radius * tan);
            return new PipeBend
            {
                Start = tangentStart, End = node + b * (radius * tan),
                Center = tangentStart + RoutePoint.Cross(normal, a) * radius, Normal = normal, Tangent = a, Angle = angle
            };
        }
    }
}
