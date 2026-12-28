using System;
using System.Collections.Generic;
using System.Threading;

namespace TxTools.ExportByColor
{
    // Adapter between the line-face preprocessing state and the P1 native STEP encoder.
    internal static class StepLineFaceExport
    {
        // maxParallelism caps the shape workers inside cylinder reconstruction: 0 keeps
        // the existing automatic runtime policy, positive values let a caller that already
        // runs parts concurrently split the processor budget without nested oversubscription.
        internal static StepLineFacePart Prepare(string id, string name, List<ColorGroup> groups,
            bool reconstructCylinders, Action<string> log, CancellationToken cancellation, int maxParallelism = 0)
        {
            PsCgrPipeline.PreparedLineFace prepared = PsCgrPipeline.PrepareLineFace(groups, reconstructCylinders, log, cancellation, maxParallelism);
            var part = new StepLineFacePart { Id = id, Name = name, Vertices = prepared.Vertices };
            // Different materials can share one source surface. Keep their common
            // vertices and topology but give each finish its own face identifier.
            var variants = new Dictionary<long, int>();
            var mixed = new HashSet<int>();
            int next = 0;
            foreach (var face in prepared.Faces) next = Math.Max(next, face.Surface);
            foreach (int key in prepared.Cylinders.Keys) next = Math.Max(next, key);
            foreach (CgrWriter.Face face in prepared.Faces)
            {
                uint rgba = ((uint)(face.Opacity ?? 255) << 24) | (uint)(face.R | face.G << 8 | face.B << 16);
                int surface = face.Surface;
                uint first;
                if (part.SurfaceRgba.TryGetValue(surface, out first) && first != rgba)
                {
                    mixed.Add(surface);
                    long key = ((long)surface << 32) | rgba;
                    if (!variants.TryGetValue(key, out surface)) variants.Add(key, surface = checked(++next));
                }
                part.SurfaceRgba[surface] = rgba;
                part.Triangles.Add(face.Idx);
                part.TriangleSurface.Add(surface);
            }
            foreach (KeyValuePair<int, RoundHoleCgrMesh.Cylinder> pair in prepared.Cylinders)
            {
                RoundHoleCgrMesh.Cylinder cylinder = pair.Value;
                if (cylinder == null || mixed.Contains(pair.Key)) continue;
                part.Cylinders[pair.Key] = new StepLineFaceCylinder
                {
                    Surface = pair.Key,
                    Axis = cylinder.Axis,
                    RimA = cylinder.RimA,
                    RimB = cylinder.RimB,
                    Radius = cylinder.Radius,
                    External = cylinder.ExternalCylinder,
                    TrimmedRimA = cylinder.TrimmedRimA,
                    TrimmedRimB = cylinder.TrimmedRimB
                };
            }
            return part;
        }
    }
}
