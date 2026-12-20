using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Media.Media3D;

namespace TxTools.TxRender
{
    // Immutable local geometry. BVH partitioning permutes face numbers only, never the source indices.
    internal sealed class SurfaceMesh
    {
        // Millimetres. Contacts (including coplanar edges) are included.
        private const double Epsilon = 1e-7;
        internal readonly Point3D[] Points;
        internal readonly int[] Indices;
        internal readonly int FirstFace;
        internal readonly int Group;
        internal int Count => Indices.Length / 3;
        private readonly int[] order;
        private Node root;

        private sealed class Node
        {
            internal Rect3D Bounds;
            internal int Start, End;
            internal Node Left, Right;
        }

        internal SurfaceMesh(int group, int firstFace, Point3D[] points, int[] indices)
        {
            Group = group;
            FirstFace = firstFace;
            Points = points;
            Indices = indices;
            order = new int[Count];
            for (int i = 0; i < Count; i++) order[i] = i;
        }

        internal void Build(CancellationToken token)
        {
            var centers = new Point3D[Count];
            for (int i = 0; i < Count; i++)
            {
                var a = Points[Indices[3*i]];
                centers[i] = a + ((Points[Indices[3*i+1]] - a) + (Points[Indices[3*i+2]] - a)) / 3;
            }
            root = Partition(0, Count, centers, token);
        }

        private Node Partition(int start, int end, Point3D[] centers, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var box = Rect3D.Empty;
            for (int i = start; i < end; i++)
                for (int j = 0; j < 3; j++) box.Union(Points[Indices[order[i]*3+j]]);
            var node = new Node { Start = start, End = end, Bounds = box };
            if (end - start <= 6) return node;
            int axis = box.SizeX >= box.SizeY ? 0 : 1;
            if (box.SizeZ > Math.Max(box.SizeX, box.SizeY)) axis = 2;
            double Coordinate(Point3D p) => axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;
            double split = Coordinate(box.Location + (Vector3D)box.Size * 0.5);
            int mid = start;
            for (int i = start; i < end; i++)
            {
                if (Coordinate(centers[order[i]]) >= split) continue;
                int temp = order[mid];
                order[mid++] = order[i];
                order[i] = temp;
            }
            // Bound recursion even for identical centroids and very uneven CAD tessellation.
            int margin = (end - start) / 8 + 1;
            if (mid - start < margin || end - mid < margin) mid = (start + end) / 2;
            node.Left = Partition(start, mid, centers, token);
            node.Right = Partition(mid, end, centers, token);
            return node;
        }

        private sealed class Instance
        {
            internal int Index;
            internal double Margin;
            internal SurfaceMesh Mesh;
            internal Matrix3D Pose;
            internal Rect3D Bounds;

            internal Rect3D World(Node node)
            {
                var b = node.Bounds;
                double x = b.SizeX/2, y = b.SizeY/2, z = b.SizeZ/2;
                var c = Pose.Transform(new Point3D(b.X+x, b.Y+y, b.Z+z));
                double dx = Math.Abs(Pose.M11)*x + Math.Abs(Pose.M21)*y + Math.Abs(Pose.M31)*z + Epsilon + Margin;
                double dy = Math.Abs(Pose.M12)*x + Math.Abs(Pose.M22)*y + Math.Abs(Pose.M32)*z + Epsilon + Margin;
                double dz = Math.Abs(Pose.M13)*x + Math.Abs(Pose.M23)*y + Math.Abs(Pose.M33)*z + Epsilon + Margin;
                return new Rect3D(c.X-dx, c.Y-dy, c.Z-dz, 2*dx, 2*dy, 2*dz);
            }

            internal Point3D Vertex(int face, int k) => Pose.Transform(Mesh.Points[Mesh.Indices[face*3+k]]);
        }

        // Optional, frozen-frame clearance pass. One byte per source face; 0 = outside range.
        internal sealed class Clearance
        {
            internal readonly byte[] Values;
            internal readonly double Range;

            internal Clearance(int faces, double range)
            {
                Range = range;
                Values = new byte[faces];
            }

            internal void Measure(int first, int second, Point3D a, Point3D b, Point3D c,
                Point3D d, Point3D e, Point3D f)
            {
                if (Values[first] == 254 && Values[second] == 254) return;
                if (Vector3D.CrossProduct(b-a,c-a).LengthSquared == 0 ||
                    Vector3D.CrossProduct(e-d,f-d).LengthSquared == 0) return;
                double distance = Intersects(a,b,c,d,e,f) ? 0 : Math.Sqrt(DistanceSquared(a,b,c,d,e,f));
                if (distance > Range) return;
                byte value = (byte)(254 - Math.Round(distance / Range * 253));
                if (value > Values[first]) Values[first] = value;
                if (value > Values[second]) Values[second] = value;
            }

            // Disjoint triangles attain their minimum at a vertex/face or an edge/edge pair.
            private static double DistanceSquared(Point3D a, Point3D b, Point3D c, Point3D d, Point3D e, Point3D f)
            {
                double best = double.PositiveInfinity;
                void Vertex(Point3D p, Point3D x, Point3D y, Point3D z)
                {
                    var n = Vector3D.CrossProduct(y-x,z-x);
                    if (Vector3D.DotProduct(n,Vector3D.CrossProduct(y-x,p-x)) < 0 ||
                        Vector3D.DotProduct(n,Vector3D.CrossProduct(z-y,p-y)) < 0 ||
                        Vector3D.DotProduct(n,Vector3D.CrossProduct(x-z,p-z)) < 0) return;
                    double h = Vector3D.DotProduct(n,p-x);
                    best = Math.Min(best,h*h/n.LengthSquared);
                }
                double Clamp(double t) => Math.Max(0, Math.Min(1,t));
                void Edges(Point3D x, Point3D y, Point3D u, Point3D v)
                {
                    var s = y-x; var t = v-u; var r = x-u;
                    double ss=s.LengthSquared, tt=t.LengthSquared, st=Vector3D.DotProduct(s,t);
                    double sr=Vector3D.DotProduct(s,r), tr=Vector3D.DotProduct(t,r);
                    double det = Vector3D.CrossProduct(s,t).LengthSquared;
                    double h = det > 0 ? Clamp((st*tr-tt*sr)/det) : 0;
                    double k = Clamp((st*h+tr)/tt);
                    h = Clamp((st*k-sr)/ss);
                    best = Math.Min(best, (r+h*s-k*t).LengthSquared);
                }
                Vertex(a,d,e,f); Vertex(b,d,e,f); Vertex(c,d,e,f);
                Vertex(d,a,b,c); Vertex(e,a,b,c); Vertex(f,a,b,c);
                Edges(a,b,d,e); Edges(a,b,e,f); Edges(a,b,f,d);
                Edges(b,c,d,e); Edges(b,c,e,f); Edges(b,c,f,d);
                Edges(c,a,d,e); Edges(c,a,e,f); Edges(c,a,f,d);
                return best;
            }
        }

        internal sealed class ContactPair
        {
            internal int First, Second;
            internal long Intersections;
            internal readonly HashSet<int> Faces = new HashSet<int>();
        }

        internal static HashSet<int> Contacts(SurfaceMesh[] meshes, Matrix3D[] poses, CancellationToken token,
            List<ContactPair> pairs = null, Clearance clearance = null)
        {
            var sorted = new Instance[meshes.Length];
            for (int i = 0; i < meshes.Length; i++)
            {
                var obj = new Instance { Index = i, Mesh = meshes[i], Pose = poses[i], Margin = (clearance?.Range ?? 0) / 2 };
                obj.Bounds = obj.World(meshes[i].root);
                sorted[i] = obj;
            }
            Array.Sort(sorted, (a,b) => a.Bounds.X.CompareTo(b.Bounds.X));
            var hits = new HashSet<int>();
            var pair = new ContactPair();
            for (int i = 0; i < sorted.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var a = sorted[i];
                for (int j = i+1; j < sorted.Length; j++)
                {
                    var b = sorted[j];
                    if (b.Bounds.X > a.Bounds.X + a.Bounds.SizeX) break;
                    if (a.Mesh.Group == b.Mesh.Group || !a.Bounds.IntersectsWith(b.Bounds)) continue;
                    Visit(a, a.Mesh.root, a.Bounds, b, b.Mesh.root, b.Bounds, pair, token, clearance);
                    if (pair.Faces.Count == 0) continue;
                    pair.First = a.Mesh.Group == 0 ? a.Index : b.Index;
                    pair.Second = a.Mesh.Group == 0 ? b.Index : a.Index;
                    hits.UnionWith(pair.Faces);
                    pairs?.Add(pair);
                    pair = new ContactPair();
                }
            }
            return hits;
        }

        private static void Visit(Instance a, Node na, Rect3D ba, Instance b, Node nb, Rect3D bb,
            ContactPair pair, CancellationToken token, Clearance clearance)
        {
            if (!ba.IntersectsWith(bb)) return;
            token.ThrowIfCancellationRequested();
            if (na.Left != null && (nb.Left == null || na.End-na.Start >= nb.End-nb.Start))
            {
                Visit(a, na.Left, a.World(na.Left), b, nb, bb, pair, token, clearance);
                Visit(a, na.Right, a.World(na.Right), b, nb, bb, pair, token, clearance);
                return;
            }
            if (nb.Left != null)
            {
                Visit(a, na, ba, b, nb.Left, b.World(nb.Left), pair, token, clearance);
                Visit(a, na, ba, b, nb.Right, b.World(nb.Right), pair, token, clearance);
                return;
            }
            for (int i = na.Start; i < na.End; i++)
            {
                int f = a.Mesh.order[i];
                var p = a.Vertex(f, 0);
                var q = a.Vertex(f, 1);
                var r = a.Vertex(f, 2);
                for (int j = nb.Start; j < nb.End; j++)
                {
                    int g = b.Mesh.order[j];
                    if (clearance != null)
                    {
                        clearance.Measure(a.Mesh.FirstFace+f, b.Mesh.FirstFace+g, p,q,r,
                            b.Vertex(g,0), b.Vertex(g,1), b.Vertex(g,2));
                        continue;
                    }
                    if (!Intersects(p, q, r, b.Vertex(g,0), b.Vertex(g,1), b.Vertex(g,2))) continue;
                    pair.Intersections++;
                    pair.Faces.Add(a.Mesh.FirstFace + f);
                    pair.Faces.Add(b.Mesh.FirstFace + g);
                }
            }
        }

        // Separating axes in the common frame, translated to p to avoid projecting large offsets.
        // Edge-in-plane axes also separate disjoint coplanar triangles. Zero-area faces are ignored.
        internal static bool Intersects(Point3D p, Point3D q, Point3D r, Point3D u, Point3D v, Point3D w)
        {
            var x = q-p; var y = r-p;
            var a = u-p; var b = v-p; var c = w-p;
            var n = Vector3D.CrossProduct(x,y);
            var m = Vector3D.CrossProduct(v-u,w-u);
            if (n.LengthSquared == 0 || m.LengthSquared == 0) return false;

            bool Separate(Vector3D axis)
            {
                double s = Vector3D.DotProduct(axis,x), t = Vector3D.DotProduct(axis,y);
                double i = Vector3D.DotProduct(axis,a), j = Vector3D.DotProduct(axis,b), k = Vector3D.DotProduct(axis,c);
                double tolerance = Epsilon * axis.Length;
                return Math.Min(i, Math.Min(j,k)) > Math.Max(0,Math.Max(s,t)) + tolerance ||
                       Math.Max(i, Math.Max(j,k)) < Math.Min(0,Math.Min(s,t)) - tolerance;
            }
            bool Edge(Vector3D e) => Separate(Vector3D.CrossProduct(e, b-a)) ||
                                     Separate(Vector3D.CrossProduct(e, c-b)) ||
                                     Separate(Vector3D.CrossProduct(e, a-c)) ||
                                     Separate(Vector3D.CrossProduct(e, n));
            return !(Separate(n) || Separate(m) || Edge(x) || Edge(y) || Edge(y-x) ||
                     Separate(Vector3D.CrossProduct(b-a,m)) || Separate(Vector3D.CrossProduct(c-b,m)) ||
                     Separate(Vector3D.CrossProduct(a-c,m)));
        }
    }
}
