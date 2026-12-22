using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Media.Media3D;
using Tecnomatix.Engineering;
using TxTools.Common;
using TxTools.ExportByColor;
using GeometryInstance = TxTools.ExportByColor.AppearanceGeometrySource.GeometryInstance;

namespace TxTools.TxRender
{
    // The only owner of PS objects. Access exclusively from the PS UI thread.
    internal sealed partial class PsScene : IDisposable
    {
        private readonly TxDocument document = TxApplication.ActiveDocument;
        private readonly long generation = SceneUndoScope.DocumentGeneration;
        private readonly List<GeometryInstance> objects = new List<GeometryInstance>();
        private readonly (ITxObject Item, string Key)[] inputs;
        private AppearanceGeometrySource.ReadScope scope;
        internal readonly List<uint[]> Materials = new List<uint[]>();
        internal int MaterialCount { get; private set; }
        internal readonly List<SurfaceMesh> Meshes = new List<SurfaceMesh>();
        internal sealed class Body
        {
            public int group, first, count, parent, material = -1;
            public string name, id, key, resource, kind, owner, root;
            public bool excluded;
            public int[] color;
        }
        internal readonly List<Body> Metadata = new List<Body>();
        internal string[] Names { get; private set; }
        internal int FaceCount { get; private set; }
        internal int Skipped { get; private set; }
        internal readonly List<TxRobot> Robots = new List<TxRobot>();

        internal void CheckDocument()
        {
            if (generation != SceneUndoScope.DocumentGeneration || !Equals(document, TxApplication.ActiveDocument))
                throw new InvalidOperationException("工程已切换或重载，请重新读取。");
        }

        internal PsScene(IEnumerable<ITxObject> selected, string nativeId = null)
        {
            NativeId = nativeId;
            if (document == null) throw new InvalidOperationException("请先打开工程。");
            inputs = selected.Select(o => (o, AppearanceGeometrySource.Key(o))).ToArray();
            if (inputs.Length == 0) throw new InvalidOperationException("请在当前 PS 工程中选取至少一个资源或复合资源。");
        }

        private ITxObject Lookup(string id)
        {
            CheckDocument();
            return document.GetObjectById(id);
        }

        internal void ReadSelection(CancellationToken token)
        {
            CheckDocument();
            if (SceneUndoScope.HasActiveTransaction)
                throw new InvalidOperationException("场景事务进行中，请在结束后读取模型。");
            scope = new AppearanceGeometrySource.ReadScope(null, ensureDocument: CheckDocument, lookup: Lookup);
            // Detailed reloads can replace wrappers in other branches. Finish loading before sampling any mesh.
            var groups = new List<List<GeometryInstance>>();
            foreach (var input in inputs)
            {
                var root = scope.Resolve(input.Item, input.Key);
                groups.Add(ExportByColorService.ReadGeometries(root, scope, token));
            }
            var seen = new HashSet<string>();
            var names = new List<string>();
            bool native;
            try { native = PsFaceMaterials.SupportsRuntime(); }
            catch (System.ComponentModel.Win32Exception) { native = false; }
            for (int i = 0; i < groups.Count; i++)
            {
                var root = scope.Resolve(inputs[i].Item, inputs[i].Key);
                var fallback = new Lazy<uint>(() => ColorOf(root));
                int before = FaceCount;
                if (groups[i].Count == 0) Skipped++;
                foreach (var item in groups[i])
                {
                    token.ThrowIfCancellationRequested();
                    CheckDocument();
                    if (seen.Add(item.InstanceKey))
                        ReadGeometry(item.Resolve(Lookup), names.Count, fallback, native, token);
                }
                if (FaceCount == before) continue;
                IndexGroup(root);
                names.Add(root.Name);
            }
            CheckDocument();
            Names = names.ToArray();
            ReadToolExclusions();
            if (FaceCount == 0) throw new InvalidOperationException("所选对象展开后仍无可读取的三角面，请检查模型文件和加载状态。");
        }

        public void Dispose()
        {
            scope?.Dispose();
            scope = null;
        }

        private void ReadGeometry(GeometryInstance instance, int group, Lazy<uint> fallback, bool native, CancellationToken token)
        {
            var geometry = instance.Geometry;
            var approximation = geometry.Approximation;
            var vertices = approximation?.Points;
            var primitives = approximation?.Primitives;
            if (vertices == null || vertices.Length < 3 || primitives == null)
            {
                Skipped++;
                return;
            }
            var points = new Point3D[vertices.Length];
            for (int i = 0; i < points.Length; i++)
            {
                var v = vertices[i];
                if (!Finite(v.X) || !Finite(v.Y) || !Finite(v.Z))
                    throw new InvalidOperationException(geometry.Name + " 包含无效坐标。");
                points[i] = new Point3D(v.X, v.Y, v.Z);
            }
            var materials = native ? ExportByColorService.ReadFaceMaterials(geometry, vertices, primitives,
                token, null, instance.InstanceKey) : null;
            uint baseColor = materials == null ? ColorOf(geometry, fallback) : 0;
            var indices = new List<int>();
            // Keep uniform meshes allocation-free for colours. Native palettes already follow SDK face order.
            List<uint> colors = null;
            uint rgb = 0;
            bool mixed = false;
            foreach (var primitive in primitives)
            {
                uint color = baseColor;
                if (materials == null && ExportByColorService.TryPrimitiveColor(primitive, out var r, out var g, out var b))
                    color = Rgb(r, g, b);
                foreach (var triangle in ApproximationTriangles.Indices(primitive, points.Length))
                {
                    int face = indices.Count / 3;
                    if ((face & 1023) == 0) token.ThrowIfCancellationRequested();
                    if (materials != null) color = materials.Rgba[face] | 0xff000000u;
                    if (face == 0) rgb = color;
                    else if (!mixed && rgb != color)
                    {
                        mixed = true;
                        if (materials == null) colors = new List<uint>(Enumerable.Repeat(rgb, face));
                    }
                    colors?.Add(color);
                    bool reverse = materials != null && materials.ReverseWinding[face];
                    indices.Add(triangle[0]);
                    indices.Add(triangle[reverse ? 2 : 1]);
                    indices.Add(triangle[reverse ? 1 : 2]);
                }
            }
            if (indices.Count == 0) { Skipped++; return; }
            var mesh = new SurfaceMesh(group, FaceCount, points, indices.ToArray(), rgb,
                mixed ? materials?.Rgba ?? colors.ToArray() : null);
            var body = new Body { group = group, name = geometry.Name, id = geometry.Id, key = instance.InstanceKey, first = FaceCount,
                count = mesh.Count, color = new[] { (int)(rgb & 255), (int)(rgb >> 8 & 255), (int)(rgb >> 16 & 255) } };
            if (mixed)
            {
                body.material = MaterialCount;
                Materials.Add(mesh.FaceColors);
                MaterialCount = checked(MaterialCount + mesh.Count);
            }
            objects.Add(instance);
            Meshes.Add(mesh);
            Metadata.Add(body);
            FaceCount = checked(FaceCount + mesh.Count);
        }

        private static uint Rgb(byte r, byte g, byte b) => 0xff000000u | (uint)(r | g << 8 | b << 16);

        private static uint ColorOf(ITxObject item, Lazy<uint> fallback = null)
        {
            byte r = 0, g = 0, b = 0;
            return ExportByColorService.TryGeometryColor(item, null, ref r, ref g, ref b)
                ? Rgb(r, g, b) : fallback?.Value ?? PsFaceMaterials.ModelGray;
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        internal Matrix3D[] Poses()
        {
            CheckDocument();
            var poses = new Matrix3D[objects.Count];
            for (int i = 0; i < poses.Length; i++)
            {
                if (!objects[i].Geometry.IsValid())
                    throw new InvalidOperationException("几何体已失效，请重新读取。");
                var m = objects[i].WorldLocation;
                double Read(int row, int col)
                {
                    double value = m[row,col];
                    if (!Finite(value)) throw new InvalidOperationException("PS 返回了无效位姿。");
                    return value;
                }
                poses[i] = new Matrix3D(Read(0,0),Read(1,0),Read(2,0),0, Read(0,1),Read(1,1),Read(2,1),0,
                    Read(0,2),Read(1,2),Read(2,2),0, Read(0,3),Read(1,3),Read(2,3),1);
            }
            return poses;
        }

        internal void ZoomPair(SurfaceMesh.ContactPair pair)
        {
            CheckDocument();
            var items = new TxObjectList();
            foreach (int index in new[] { pair.First, pair.Second })
            {
                if (!objects[index].Geometry.IsValid()) throw new InvalidOperationException("几何体已失效，请重新读取。");
                items.Add(objects[index].Geometry);
            }
            TxApplication.ActiveSelection.SetItems(items);
            TxApplication.CommandsManager.ExecuteCommand("GraphicViewer.ZoomToSelection");
            TxApplication.RefreshDisplay();
        }

        internal void Select(int face, string level)
        {
            CheckDocument();
            int index = Meshes.FindIndex(m => face >= m.FirstFace && face < m.FirstFace + m.Count);
            if (index < 0 || !objects[index].Geometry.IsValid()) throw new InvalidOperationException("请重新拾取有效三角面。");
            var items = new TxObjectList();
            var body = Metadata[index];
            ITxObject selected = level=="root" ? Lookup(body.root) : level=="resource" ? Lookup(body.owner) : objects[index].Geometry;
            if (selected == null || !selected.IsValid()) throw new InvalidOperationException("所选层级已失效，请重新读取。");
            items.Add(selected);
            TxApplication.ActiveSelection.SetItems(items);
        }
    }
}
