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
            foreach (CgrWriter.Face face in prepared.Faces)
            {
                part.Triangles.Add(face.Idx);
                part.TriangleSurface.Add(face.Surface);
            }
            foreach (KeyValuePair<int, RoundHoleCgrMesh.Cylinder> pair in prepared.Cylinders)
            {
                RoundHoleCgrMesh.Cylinder cylinder = pair.Value;
                if (cylinder == null) continue;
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
