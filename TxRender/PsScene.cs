using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media.Media3D;
using Tecnomatix.Engineering;
using TxTools.Common;
using TxTools.ExportByColor;

namespace TxTools.TxRender
{
    // The only owner of PS objects. Access exclusively from the PS UI thread.
    internal sealed class PsScene
    {
        private readonly TxDocument document = TxApplication.ActiveDocument;
        private readonly long generation = SceneUndoScope.DocumentGeneration;
        private readonly List<ITxGeometry> objects = new List<ITxGeometry>();
        internal readonly List<SurfaceMesh> Meshes = new List<SurfaceMesh>();
        internal sealed class Body
        {
            public int group, first, count;
            public string name, id;
            public int[] color;
        }
        internal readonly List<Body> Metadata = new List<Body>();
        internal readonly string[] Names = new string[2];
        internal int FaceCount { get; private set; }
        internal int Skipped { get; private set; }
        internal TxRobot Robot { get; private set; }

        internal void CheckDocument()
        {
            if (generation != SceneUndoScope.DocumentGeneration || !Equals(document, TxApplication.ActiveDocument))
                throw new InvalidOperationException("工程已切换或重载，请重新读取。");
        }

        internal void ReadSelection()
        {
            if (document == null) throw new InvalidOperationException("请先打开工程。");
            var roots = (TxApplication.ActiveSelection.GetItems() ?? new TxObjectList()).Cast<ITxObject>().ToArray();
            if (roots.Length != 2) throw new InvalidOperationException("请在 PS 中同时选中机器人和夹具，再点击「读取选择」。");
            Robot = roots.OfType<TxRobot>().FirstOrDefault();
            var seen = new Dictionary<string, int>();
            for (int group = 0; group < roots.Length; group++)
            {
                var root = roots[group];
                Names[group] = root.Name;
                int before = FaceCount;
                foreach (var geometry in Geometries(root))
                {
                    CheckDocument();
                    string key = geometry.Id;
                    if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("几何体缺少 PS ID。");
                    if (seen.TryGetValue(key, out int owner))
                    {
                        if (owner != group) throw new InvalidOperationException("两个选择包含同一几何体，请选取互不包含的资源。");
                        continue;
                    }
                    seen.Add(key, group);
                    ReadGeometry(geometry, group);
                }
                if (FaceCount == before)
                    throw new InvalidOperationException(root.Name + " 没有可读取的三角面，请在 PS 中加载实体级几何后重试。");
            }
            CheckDocument();
        }

        private static IEnumerable<ITxGeometry> Geometries(ITxObject root)
        {
            if (root is ITxGeometry single && !(root is TxKinematicLink))
            {
                yield return single;
                yield break;
            }
            if (!(root is ITxObjectCollection collection)) yield break;
            if (root is TxKinematicLink singleLink &&
                singleLink.GetAllDescendants(new TxTypeFilter(typeof(ITxGeometry))).Count == 0)
            {
                yield return singleLink;
                yield break;
            }
            foreach (ITxGeometry geometry in collection.GetAllDescendants(new TxTypeFilter(typeof(ITxGeometry))))
            {
                // A link can expose both its aggregate mesh and individual bodies.
                if (geometry is TxKinematicLink link &&
                    link.GetAllDescendants(new TxTypeFilter(typeof(ITxGeometry))).Count > 0) continue;
                yield return geometry;
            }
        }

        private void ReadGeometry(ITxGeometry geometry, int group)
        {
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
            var indices = new List<int>();
            foreach (var primitive in primitives)
                foreach (var triangle in ApproximationTriangles.Indices(primitive, points.Length))
                {
                    // Bound managed and WebView upload memory in the PS process.
                    if (FaceCount + indices.Count / 3 >= 2000000)
                        throw new InvalidOperationException("超过原型的 200 万面上限，请缩小选择范围。");
                    indices.AddRange(triangle);
                }
            if (indices.Count == 0) { Skipped++; return; }
            var mesh = new SurfaceMesh(group, FaceCount, points, indices.ToArray());
            objects.Add(geometry);
            Meshes.Add(mesh);
            Metadata.Add(new Body { group = group, name = geometry.Name, id = geometry.Id, first = FaceCount,
                count = mesh.Count, color = ColorOf(geometry, group) });
            FaceCount += mesh.Count;
        }

        private static int[] ColorOf(ITxGeometry geometry, int group)
        {
            try
            {
                var c = (geometry as ITxDisplayableObject)?.Color;
                if (c != null && (c.Red | c.Green | c.Blue) != 0)
                    return new int[] { c.Red, c.Green, c.Blue };
            }
            catch (Exception) { /* Some PS representations have no display color. */ }
            return group == 0 ? new[] { 82, 166, 209 } : new[] { 220, 175, 94 };
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        internal Matrix3D[] Poses()
        {
            CheckDocument();
            var poses = new Matrix3D[objects.Count];
            for (int i = 0; i < poses.Length; i++)
            {
                var g = objects[i];
                if (!g.IsValid() || !(g is ITxLocatableObject located))
                    throw new InvalidOperationException("几何体已失效或缺少定位信息，请重新读取。");
                // Read the body's world pose (includes all joint and mounting offsets).
                var m = located.AbsoluteLocation;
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
                if (!objects[index].IsValid()) throw new InvalidOperationException("几何体已失效，请重新读取。");
                items.Add(objects[index]);
            }
            TxApplication.ActiveSelection.SetItems(items);
            TxApplication.CommandsManager.ExecuteCommand("GraphicViewer.ZoomToSelection");
            TxApplication.RefreshDisplay();
        }

        internal void Select(int face)
        {
            CheckDocument();
            int index = Meshes.FindIndex(m => face >= m.FirstFace && face < m.FirstFace + m.Count);
            if (index < 0 || !objects[index].IsValid()) throw new InvalidOperationException("请重新拾取有效三角面。");
            var items = new TxObjectList();
            items.Add(objects[index]);
            TxApplication.ActiveSelection.SetItems(items);
        }
    }
}
