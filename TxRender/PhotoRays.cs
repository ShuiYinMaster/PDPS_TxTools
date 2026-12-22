using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Media.Media3D;

namespace TxTools.TxRender
{
    internal sealed partial class SurfaceMesh
    {
        internal struct Hit
        {
            internal double Distance;
            internal Vector3D Normal;
            internal uint Color;
        }

        private readonly struct Ray
        {
            internal readonly Point3D Origin;
            internal readonly Vector3D Direction;
            private readonly Vector3D inverse;

            internal Ray(Point3D origin, Vector3D direction)
            {
                Origin = origin;
                Direction = direction;
                // Finite reciprocals also handle rays parallel to a box face on its boundary.
                double Inv(double d) => d == 0 ? 1e30 : 1 / d;
                inverse = new Vector3D(Inv(direction.X), Inv(direction.Y), Inv(direction.Z));
            }

            internal double Entry(in Rect3D box)
            {
                double x = (box.X - Origin.X) * inverse.X, xx = (box.X + box.SizeX - Origin.X) * inverse.X;
                double y = (box.Y - Origin.Y) * inverse.Y, yy = (box.Y + box.SizeY - Origin.Y) * inverse.Y;
                double z = (box.Z - Origin.Z) * inverse.Z, zz = (box.Z + box.SizeZ - Origin.Z) * inverse.Z;
                double near = Math.Max(Math.Min(x,xx), Math.Max(Math.Min(y,yy), Math.Min(z,zz)));
                double far = Math.Min(Math.Max(x,xx), Math.Min(Math.Max(y,yy), Math.Max(z,zz)));
                return far >= Math.Max(0,near) ? near : double.PositiveInfinity;
            }
        }

        // A top-level tree over frozen poses shares the original local mesh BVHs and face numbers.
        internal sealed class RayTree
        {
            private sealed class Branch
            {
                internal Rect3D Bounds;
                internal Branch Left, Right;
                internal SurfaceMesh Mesh;
                internal Matrix3D Pose, Inverse;
            }

            private readonly Branch top;
            private readonly HashSet<int> visible;

            internal RayTree(SurfaceMesh[] meshes, Matrix3D[] poses, ContactPair pair,
                HashSet<int> visible, CancellationToken token, HashSet<int> hidden = null)
            {
                this.visible = visible;
                var leaves = new List<Branch>();
                for (int i = 0; i < meshes.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (hidden != null && hidden.Contains(i)) continue;
                    if (pair != null && i != pair.First && i != pair.Second) continue;
                    var instance = new Instance { Mesh = meshes[i], Pose = poses[i] };
                    var inverse = poses[i];
                    inverse.Invert();
                    leaves.Add(new Branch { Bounds = instance.World(meshes[i].root), Mesh = meshes[i],
                        Pose = poses[i], Inverse = inverse });
                }
                if (leaves.Count == 0) throw new InvalidOperationException("当前没有可渲染的模型。");
                top = Split(leaves, 0, leaves.Count, token);
            }

            private static Branch Split(List<Branch> items, int start, int count, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (count == 1) return items[start];
                var box = Rect3D.Empty;
                for (int i = start; i < start + count; i++) box.Union(items[i].Bounds);
                int axis = box.SizeX > box.SizeY ? 0 : 1;
                if (box.SizeZ > Math.Max(box.SizeX,box.SizeY)) axis = 2;
                double Center(Rect3D b) => axis == 0 ? b.X+b.SizeX*.5 : axis == 1 ? b.Y+b.SizeY*.5 : b.Z+b.SizeZ*.5;
                items.Sort(start, count, Comparer<Branch>.Create((a,b) => Center(a.Bounds).CompareTo(Center(b.Bounds))));
                int half = count/2;
                return new Branch { Bounds = box, Left = Split(items,start,half,token),
                    Right = Split(items,start+half,count-half,token) };
            }

            internal bool Trace(Point3D origin, Vector3D direction, double limit, out Hit hit, bool shadow = false)
            {
                var ray = new Ray(origin,direction);
                hit = new Hit { Distance = limit };
                return ray.Entry(top.Bounds) < limit && Visit(top,ray,shadow,ref hit);
            }

            private bool Visit(Branch branch, in Ray ray, bool shadow, ref Hit hit)
            {
                if (branch.Mesh != null)
                {
                    var local = new Ray(branch.Inverse.Transform(ray.Origin), branch.Inverse.Transform(ray.Direction));
                    if (!Intersect(branch.Mesh,branch.Mesh.root,local,shadow,ref hit)) return false;
                    if (!shadow) hit.Normal = branch.Pose.Transform(hit.Normal);
                    return true;
                }
                var a = branch.Left;
                var b = branch.Right;
                double x = ray.Entry(a.Bounds), y = ray.Entry(b.Bounds);
                if (y < x) { (x,y) = (y,x); (a,b) = (b,a); }
                bool found = x < hit.Distance && Visit(a,ray,shadow,ref hit);
                if (shadow && found) return true;
                return (y < hit.Distance && Visit(b,ray,shadow,ref hit)) || found;
            }

            private bool Intersect(SurfaceMesh mesh, Node node, in Ray ray, bool shadow, ref Hit hit)
            {
                if (node.Left != null)
                {
                    var a = node.Left;
                    var b = node.Right;
                    double x = ray.Entry(a.Bounds), y = ray.Entry(b.Bounds);
                    if (y < x) { (x,y) = (y,x); (a,b) = (b,a); }
                    bool found = x < hit.Distance && Intersect(mesh,a,ray,shadow,ref hit);
                    if (shadow && found) return true;
                    return (y < hit.Distance && Intersect(mesh,b,ray,shadow,ref hit)) || found;
                }
                bool changed = false;
                for (int j = node.Start; j < node.End; j++)
                {
                    int face = mesh.order[j];
                    if (visible != null && !visible.Contains(mesh.FirstFace+face)) continue;
                    int index = face*3;
                    var p = mesh.Points[mesh.Indices[index]];
                    var e = mesh.Points[mesh.Indices[index+1]]-p;
                    var f = mesh.Points[mesh.Indices[index+2]]-p;
                    var h = Vector3D.CrossProduct(ray.Direction,f);
                    double det = Vector3D.DotProduct(e,h);
                    if (Math.Abs(det) < 1e-14) continue;
                    var delta = ray.Origin-p;
                    double u = Vector3D.DotProduct(delta,h)/det;
                    if (u < 0 || u > 1) continue;
                    var q = Vector3D.CrossProduct(delta,e);
                    double v = Vector3D.DotProduct(ray.Direction,q)/det;
                    if (v < 0 || u+v > 1) continue;
                    double t = Vector3D.DotProduct(f,q)/det;
                    if (t <= Epsilon || t >= hit.Distance) continue;
                    if (shadow) return true;
                    changed = true;
                    hit.Distance = t;
                    var n = Vector3D.CrossProduct(e,f);
                    hit.Normal = n*((det > 0 ? 1 : -1)/Math.Sqrt(n.LengthSquared));
                    hit.Color = mesh.FaceColors?[face] ?? mesh.Color;
                }
                return changed;
            }
        }
    }
}
