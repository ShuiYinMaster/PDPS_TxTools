using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Threading;

namespace TxTools.ExportByColor
{
    // Detached PS snapshots only. No SDK or CATIA object enters the encoder.
    public sealed class ColorGroup
    {
        public byte R, G, B;
        public byte Opacity = 255;
        public int Surface;
        internal bool NativeWinding;
        public List<float[]> Tris = new List<float[]>();
    }

    public static class PsCgrPipeline
    {
        public sealed class Result
        {
            public int Candidates, Cylinders, InnerCylinders, OuterCylinders;
        }

        // Preprocessed line-face geometry without CGR/CFV3 encoding. The native STEP
        // encoder consumes this state directly so the STP route shares the same weld,
        // cylinder reconstruction and winding as the line-face 3DXML route.
        internal sealed class PreparedLineFace
        {
            internal List<float[]> Vertices;
            internal List<CgrWriter.Face> Faces;
            internal Dictionary<int, RoundHoleCgrMesh.Cylinder> Cylinders;
            internal Result Stats;
            internal List<string> Diagnostics;
        }

        internal static PreparedLineFace PrepareLineFace(List<ColorGroup> groups, bool reconstructCylinders,
            Action<string> log, CancellationToken cancellation, int maxParallelism = 0)
        {
            cancellation.ThrowIfCancellationRequested();
            if (groups == null) throw new ArgumentNullException("groups");
            var vertices = new List<float[]>();
            var faces = new List<CgrWriter.Face>();
            var surfaces = new Dictionary<int, int>();
            var maps = new Dictionary<int, Dictionary<Tuple<float, float, float>, int>>();
            int nextSurface = 0;
            foreach (var group in groups)
            {
                if (group == null) throw new ArgumentException("Null triangle group", "groups");
                int surface;
                bool joinSurface = group.Surface > 0;
                if (!joinSurface || !surfaces.TryGetValue(group.Surface, out surface))
                {
                    surface = checked(++nextSurface);
                    if (joinSurface) surfaces.Add(group.Surface, surface);
                }
                Dictionary<Tuple<float, float, float>, int> map;
                if (!maps.TryGetValue(surface, out map)) maps.Add(surface, map = new Dictionary<Tuple<float, float, float>, int>());
                foreach (var triangle in group.Tris)
                {
                    if ((faces.Count & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (triangle == null || triangle.Length != 9) throw new ArgumentException("三角形数据必须为 9 个坐标值");
                    var ids = new int[3];
                    for (int k = 0; k < 3; k++)
                    {
                        var key = Tuple.Create(triangle[3 * k], triangle[3 * k + 1], triangle[3 * k + 2]);
                        int id;
                        if (!map.TryGetValue(key, out id))
                        {
                            id = vertices.Count; map.Add(key, id);
                            vertices.Add(new[] { key.Item1, key.Item2, key.Item3 });
                        }
                        ids[k] = id;
                    }
                    faces.Add(new CgrWriter.Face { Idx = ids, R = group.R, G = group.G, B = group.B, Opacity = group.Opacity, Surface = surface });
                }
            }
            if (faces.Count == 0) throw new InvalidOperationException("设备无有效三角面");
            maps.Clear(); surfaces.Clear();
            var result = new Result();
            var cylinders = new Dictionary<int, RoundHoleCgrMesh.Cylinder>();
            List<string> diagnostics = new List<string>();
            if (reconstructCylinders)
            {
                CgrWriter.PreparePsReconstructionMesh(ref vertices, ref faces, log, true, cancellation);
                var candidates = RoundHoleReconstruction.Find(vertices, faces, new RoundHoleReconstruction.Options
                {
                    IncludeExternalCylinders = true, IncludeTransitionRims = true,
                    IncludeOpenCylinderEnds = true, IncludeTrimmedCylinderEnds = true,
                    MaxDegreeOfParallelism = maxParallelism
                }, log, cancellation);
                result.Candidates = candidates.Count;
                var replacement = candidates.Count == 0
                    ? new RoundHoleCgrMesh.Result { Vertices = vertices, Faces = faces }
                    : RoundHoleCgrMesh.Replace(vertices, faces, candidates, log, cancellation: cancellation);
                cylinders = replacement.Cylinders;
                vertices = replacement.Vertices;
                faces = replacement.Faces;
                diagnostics = replacement.Diagnostics;
                result.Cylinders = cylinders.Count;
                foreach (var cylinder in cylinders.Values)
                    if (cylinder.ExternalCylinder) result.OuterCylinders++; else result.InnerCylinders++;
                CgrWriter.PreparePsCgrOutput(ref vertices, ref faces, log, cancellation,
                    orientOpenShells: true, cylinders: cylinders);
            }
            else
            {
                CgrWriter.PreparePsCgrOutput(ref vertices, ref faces, log, cancellation, orientOpenShells: true);
            }
            return new PreparedLineFace
            {
                Vertices = vertices, Faces = faces, Cylinders = cylinders, Stats = result, Diagnostics = diagnostics
            };
        }

        public static Result BuildFile(List<ColorGroup> groups, string output, CgrBackend backend,
            bool reconstructCylinders, Action<string> log = null, CancellationToken cancellation = default)
        {
            return BuildSnapshot(groups, output, backend, reconstructCylinders, log, cancellation, releaseTriangles: false);
        }

        internal static Result BuildSnapshot(List<ColorGroup> groups, string output, CgrBackend backend,
            bool reconstructCylinders, Action<string> log, CancellationToken cancellation, bool releaseTriangles)
        {
            cancellation.ThrowIfCancellationRequested();
            if (groups == null) throw new ArgumentNullException("groups");
            backend = CgrWriter.ResolveBackend(backend);
            bool lineFace = backend == CgrBackend.LineFace || backend == CgrBackend.LineFacePlanar;
            if (reconstructCylinders && backend != CgrBackend.LineFace)
                throw new ArgumentException("PS cylinder reconstruction requires continuous line/face CGR", "backend");
            var vertices = new List<float[]>();
            var watch = Stopwatch.StartNew();
            Action<string> stage = message => { cancellation.ThrowIfCancellationRequested(); if(log!=null)log("[PS stage] " + message + "；累计 " + watch.Elapsed.TotalSeconds.ToString("F1") + " 秒"); };
            stage("整理三角网格：" + groups.Count + " 个颜色组");
            var faces = new List<CgrWriter.Face>();
            var surfaces = new Dictionary<int, int>();
            var maps = new Dictionary<int, Dictionary<Tuple<float, float, float>, int>>();
            var sdkSurfaces = new HashSet<int>();
            int nextSurface = 0;
            bool nativeWinding = false, legacyOpacity = false;
            foreach (var group in groups)
            {
                if (group == null) throw new ArgumentException("Null triangle group", "groups");
                int surface;
                bool joinSurface = group.Surface > 0 && (lineFace || group.NativeWinding);
                if (!joinSurface || !surfaces.TryGetValue(group.Surface, out surface))
                {
                    surface = checked(++nextSurface);
                    if (joinSurface) surfaces.Add(group.Surface, surface);
                }
                nativeWinding |= group.NativeWinding;
                if (!group.NativeWinding) sdkSurfaces.Add(surface);
                byte opacity = group.Opacity;
                if (backend == CgrBackend.Legacy && opacity != 255)
                {
                    opacity = 255;
                    legacyOpacity = true;
                }
                Dictionary<Tuple<float, float, float>, int> map;
                if (!maps.TryGetValue(surface, out map)) maps.Add(surface, map = new Dictionary<Tuple<float, float, float>, int>());
                foreach (var triangle in group.Tris)
                {
                    if ((faces.Count & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (triangle == null || triangle.Length != 9) throw new ArgumentException("三角形数据必须为 9 个坐标值");
                    var ids = new int[3];
                    for (int k = 0; k < 3; k++)
                    {
                        var key = Tuple.Create(triangle[3 * k], triangle[3 * k + 1], triangle[3 * k + 2]);
                        int id;
                        if (!map.TryGetValue(key, out id))
                        {
                            id = vertices.Count; map.Add(key, id);
                            vertices.Add(new[] { key.Item1, key.Item2, key.Item3 });
                        }
                        ids[k] = id;
                    }
                    faces.Add(new CgrWriter.Face { Idx = ids, R = group.R, G = group.G, B = group.B, Opacity = opacity, Surface = surface });
                }
                // The export worker owns its snapshot. Release raw coordinates before
                // topology and cylinder fitting allocate their additional workspaces.
                if (releaseTriangles) group.Tris.Clear();
            }
            if (faces.Count == 0) throw new InvalidOperationException("设备无有效三角面");
            maps.Clear(); surfaces.Clear(); // Release vertex-lookup tables before topology work.
            var result = new Result();
            if (!reconstructCylinders)
            {
                if (legacyOpacity) log?.Invoke("[PS] 旧版 CGR 编码支持 RGB，半透明材质已写为不透明");
                bool preserveWinding = lineFace || (backend != CgrBackend.Legacy &&
                    (nativeWinding || faces.Exists(f => (f.Opacity ?? 255) != 255)));
                if (lineFace)
                {
                    CgrWriter.PreparePsCgrOutput(ref vertices, ref faces, log, cancellation, orientOpenShells: true);
                }
                else if (preserveWinding && sdkSurfaces.Count > 0)
                {
                    // Preserve the SDK fallback's orientation treatment in a mixed Compact export.
                    var sdkFaces = faces.FindAll(face => sdkSurfaces.Contains(face.Surface));
                    faces.RemoveAll(face => sdkSurfaces.Contains(face.Surface));
                    CgrWriter.PreparePsCgrOutput(ref vertices, ref sdkFaces, log, cancellation);
                    faces.AddRange(sdkFaces);
                }
                CgrWriter.BuildFile(vertices, faces, output, backend, CgrWriter.MaxFacesPerChunk, log,
                    preserveSourceWinding: preserveWinding, cancellation: cancellation);
                return result;
            }
            stage("整理绕序：" + vertices.Count + " 顶点，" + faces.Count + " 三角面");
            CgrWriter.PreparePsReconstructionMesh(ref vertices, ref faces, log, true, cancellation);
            stage("识别内外圆柱（多核并行）");
            var candidates = RoundHoleReconstruction.Find(vertices, faces, new RoundHoleReconstruction.Options
            {
                IncludeExternalCylinders = true, IncludeTransitionRims = true,
                IncludeOpenCylinderEnds = true, IncludeTrimmedCylinderEnds = true
            }, log, cancellation);
            result.Candidates = candidates.Count;
            stage("安全重建与细分：" + candidates.Count + " 个圆柱候选");
            var replacement = candidates.Count==0
                ? new RoundHoleCgrMesh.Result { Vertices=vertices, Faces=faces }
                : RoundHoleCgrMesh.Replace(vertices, faces, candidates, log, cancellation: cancellation);
            result.Cylinders = replacement.Cylinders.Count;
            foreach (var cylinder in replacement.Cylinders.Values)
                if (cylinder.ExternalCylinder) result.OuterCylinders++; else result.InnerCylinders++;
            stage("校正导出网格朝向");
            // Backfaces belong to the written mesh. Derive them after fitting, with the
            // accepted analytic wall winding held fixed.
            CgrWriter.PreparePsCgrOutput(ref replacement.Vertices, ref replacement.Faces, log, cancellation,
                orientOpenShells: true, cylinders: replacement.Cylinders);
            stage("线面压缩与 CGR 写入：" + result.Cylinders + " 个已接受圆柱");
            if (result.Cylinders == 0)
                CgrWriter.BuildFile(replacement.Vertices, replacement.Faces, output, CgrBackend.LineFace,
                    CgrWriter.MaxFacesPerChunk, log, true, cancellation);
            else
                CgrWriter.BuildFileWithCylinders(replacement.Vertices, replacement.Faces, output, replacement.Cylinders, log, cancellation);
            File.WriteAllLines(output + ".cylinders.log", replacement.Diagnostics);
            if (log != null) log("[PS cylinders] candidates=" + result.Candidates + "; accepted=" + result.Cylinders
                + "; inner=" + result.InnerCylinders + "; outer=" + result.OuterCylinders
                + "; continuous line/face compression; unsupported regions retain source mesh");
            return result;
        }
    }
}
