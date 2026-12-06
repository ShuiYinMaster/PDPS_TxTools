using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Tecnomatix.Engineering;
using static TxTools.LineToSolid.RouteVectors;

namespace TxTools.LineToSolid
{
    internal static class GeometryPreview
    {
        private static readonly TxColor PathColor = new TxColor(42, 172, 232);
        private static readonly TxColor CursorColor = new TxColor(246, 171, 46);

        internal static string Draw(TxManipulator preview, IReadOnlyList<GeometryPath> paths, RouteOptions options,
            IEnumerable<TxVector> startPoints, TxVector cursor, LineSegment cursorSegment)
        {
            preview.RemoveAllElements();
            var identity = new TxTransformation();
            int count = 0;
            foreach (var path in paths)
            foreach (var segment in path.Segments)
            {
                count++;
                preview.AddElement(new TxManipulatorLineElementData(identity, segment.Start, segment.End)
                {
                    Color = ReferenceEquals(segment, cursorSegment) ? CursorColor : PathColor, Pickable = false
                });
            }
            foreach (var point in startPoints) AddMarker(preview, point, PathColor);
            if (cursor != null) AddMarker(preview, cursor, CursorColor);

            string message = null;
            int detail = options.Mode == RouteMode.Tray ? 1 : options.Pipes.PipeCount + (options.Mode == RouteMode.Both ? 1 : 0);
            if ((long)count * detail > 160) message = "路径较多，当前显示中心线。";
            else if (count > 0)
            {
                RouteLayout layout = null;
                try { layout = RouteLayout.Plan(paths.Where(path => path.Segments.Count > 0).Select(path => path.ToRoute()), options); }
                catch (InvalidOperationException ex) { message = ex.Message; }
                if (layout != null) DrawSections(preview, layout, options);
            }
            preview.Display();
            return message;
        }

        private static void DrawSections(TxManipulator preview, RouteLayout layout, RouteOptions options)
        {
            TxColor trayColor = RouteAppearance.Tray(options.Tray);
            foreach (var tray in layout.Trays)
            {
                if (tray.Base.Length == 1)
                {
                    RoutePoint axis = tray.VerticalEnd - tray.Base[0];
                    var location = new TxTransformation(Vector(tray.Base[0] + axis * 0.5), Vector(axis.Unit()));
                    preview.AddElement(new TxManipulatorBoxElementData(location, new TxVector(tray.Width, tray.Height, axis.Length))
                    {
                        Color = trayColor, Pickable = false
                    });
                    continue;
                }
                RoutePoint rise = RoutePoint.Up * tray.Height;
                AddOutline(preview, tray.Base.Append(tray.Base[0]), trayColor);
                AddOutline(preview, tray.Base.Append(tray.Base[0]).Select(point => point + rise), trayColor);
                foreach (var point in tray.Base) AddOutline(preview, new[] { point, point + rise }, trayColor);
            }

            double radius = options.Pipes.Diameter / 2;
            foreach (var pipe in layout.Pipes)
            {
                TxColor color = RouteAppearance.Pipe(pipe.PipeIndex);
                DrawPipe(preview, pipe, radius, color);
                if (pipe.Bend != null)
                {
                    var arc = Enumerable.Range(0, 17).Select(i => pipe.Bend.Sample(i / 16.0)).ToArray();
                    AddOutline(preview, arc.Select(point => point + pipe.Bend.Normal * radius), color);
                    AddOutline(preview, arc.Select(point => point - pipe.Bend.Normal * radius), color);
                    AddOutline(preview, arc.Select(point => point + (point - pipe.Bend.Center).Unit() * radius), color);
                    AddOutline(preview, arc.Select(point => point - (point - pipe.Bend.Center).Unit() * radius), color);
                }
            }
        }

        private static void DrawPipe(TxManipulator preview, PipeSection pipe, double radius, TxColor color)
        {
            RoutePoint dir = (pipe.End - pipe.Start).Unit();
            RoutePoint axis = Math.Abs(dir.Z) > 0.99 ? new RoutePoint(1, 0, 0) : RoutePoint.Up;
            RoutePoint x = RoutePoint.Cross(axis, dir).Unit();
            RoutePoint y = RoutePoint.Cross(dir, x).Unit();
            var ring = Enumerable.Range(0, 17).Select(i =>
            {
                double angle = 2 * Math.PI * i / 16;
                return x * (radius * Math.Cos(angle)) + y * (radius * Math.Sin(angle));
            }).ToArray();
            AddOutline(preview, ring.Select(point => pipe.Start + point), color);
            AddOutline(preview, ring.Select(point => pipe.End + point), color);
            for (int i = 0; i < 16; i += 4)
                AddOutline(preview, new[] { pipe.Start + ring[i], pipe.End + ring[i] }, color);
        }

        private static void AddOutline(TxManipulator preview, IEnumerable<RoutePoint> points, TxColor color)
        {
            var vertices = new ArrayList(points.Select(Vector).ToArray());
            preview.AddElement(new TxManipulatorPolylineElementData(new TxTransformation(), vertices)
            {
                Color = color, Pickable = false
            });
        }

        private static void AddMarker(TxManipulator preview, TxVector point, TxColor color)
        {
            preview.AddElement(new TxManipulatorSphereElementData(new TxTransformation(point, new TxVector(0, 0, 1)), 8)
            {
                Color = color, Pickable = false
            });
        }
    }
}
