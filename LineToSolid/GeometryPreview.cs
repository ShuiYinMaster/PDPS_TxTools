using System;
using System.Collections;
using System.Collections.Generic;
using Tecnomatix.Engineering;

namespace TxTools.LineToSolid
{
    internal static class GeometryPreview
    {
        private static readonly TxColor PathColor = new TxColor(42, 172, 232);
        private static readonly TxColor CursorColor = new TxColor(246, 171, 46);
        private static readonly TxColor InvalidColor = new TxColor(230, 94, 62);

        internal static bool Draw(TxManipulator preview, IReadOnlyList<GeometryPath> paths, GeometryParams parameters,
            IEnumerable<TxVector> startPoints, TxVector cursor, LineSegment cursorSegment, bool showSections)
        {
            preview.RemoveAllElements();
            var identity = new TxTransformation();
            bool hasShortPipe = false;
            foreach (var path in paths)
            for (int i = 0; i < path.Segments.Count; i++)
            {
                var segment = path.Segments[i];
                var color = ReferenceEquals(segment, cursorSegment) ? CursorColor : PathColor;
                preview.AddElement(new TxManipulatorLineElementData(identity, segment.Start, segment.End)
                {
                    Color = color, Pickable = false
                });
                if (!showSections) continue;

                path.GetNeighbors(i, out LineSegment previous, out LineSegment next);
                if (parameters.Section == CrossSectionType.Rectangle)
                {
                    TxTransformation location = GeometryBuilder.PlaceBox(segment, next, parameters, out TxVector size);
                    location.Translation = location.Transform(new TxVector(0, 0, size.Z / 2));
                    preview.AddElement(new TxManipulatorBoxElementData(location, size)
                    {
                        Color = color, Pickable = false
                    });
                    continue;
                }

                int count = 0;
                foreach (var run in GeometryBuilder.PlaceCylinders(segment, previous, next, parameters))
                {
                    AddTubeOutline(preview, run.Start, run.End, segment.Direction, parameters.Diameter / 2, color);
                    count++;
                }
                if (count < parameters.PipeCount)
                {
                    hasShortPipe = true;
                    preview.AddElement(new TxManipulatorLineElementData(identity, segment.Start, segment.End)
                    {
                        Color = InvalidColor, Pickable = false
                    });
                }
            }

            double markerRadius = Math.Max(1, Math.Min(8, (parameters.Section == CrossSectionType.Rectangle
                ? Math.Min(parameters.Width, parameters.Height) : parameters.Diameter) / 5));
            foreach (var point in startPoints)
                AddMarker(preview, point, markerRadius, PathColor);
            if (cursor != null) AddMarker(preview, cursor, markerRadius, CursorColor);
            preview.Display();
            return hasShortPipe;
        }

        private static void AddMarker(TxManipulator preview, TxVector point, double radius, TxColor color)
        {
            preview.AddElement(new TxManipulatorSphereElementData(new TxTransformation(point, new TxVector(0, 0, 1)), radius)
            {
                Color = color, Pickable = false
            });
        }

        private static void AddTubeOutline(TxManipulator preview, TxVector start, TxVector end, TxVector direction,
            double radius, TxColor color)
        {
            const int sides = 16;
            var from = new TxTransformation(start, direction);
            var to = new TxTransformation(end, direction);
            var startRing = new ArrayList(sides + 1);
            var endRing = new ArrayList(sides + 1);
            var identity = new TxTransformation();
            for (int i = 0; i < sides; i++)
            {
                double angle = 2 * Math.PI * i / sides;
                var radial = new TxVector(radius * Math.Cos(angle), radius * Math.Sin(angle), 0);
                TxVector a = from.Transform(radial), b = to.Transform(radial);
                startRing.Add(a);
                endRing.Add(b);
                if (i % (sides / 4) == 0)
                    preview.AddElement(new TxManipulatorLineElementData(identity, a, b) { Color = color, Pickable = false });
            }
            startRing.Add(startRing[0]);
            endRing.Add(endRing[0]);
            preview.AddElement(new TxManipulatorPolylineElementData(identity, startRing) { Color = color, Pickable = false });
            preview.AddElement(new TxManipulatorPolylineElementData(identity, endRing) { Color = color, Pickable = false });
        }
    }
}
