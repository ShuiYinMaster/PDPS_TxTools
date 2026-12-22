using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Media.Media3D;

namespace TxTools.TxRender
{
    internal sealed partial class SurfaceMesh
    {
        internal sealed class SweepResult
        {
            internal readonly List<double> Times = new List<double>();
            internal bool Incomplete;
        }

        // Rigid poses use WPF row vectors. Interpolate translation and the shortest relative rotation.
        private sealed class Motion
        {
            internal readonly Instance Start, End;
            internal readonly Vector3D Travel;
            internal readonly double Angle;
            internal readonly Rect3D Bounds;
            private readonly Vector3D axis;

            internal Motion(int index, SurfaceMesh mesh, Matrix3D a, Matrix3D b)
            {
                Start = new Instance { Index = index, Mesh = mesh, Pose = a };
                End = new Instance { Index = index, Mesh = mesh, Pose = b };
                Travel = b.Transform(new Point3D()) - a.Transform(new Point3D());
                a.OffsetX = a.OffsetY = a.OffsetZ = b.OffsetX = b.OffsetY = b.OffsetZ = 0;
                if (a != b)
                {
                    a.Invert();
                    var m = a*b;
                    var v = new Vector3D(m.M23-m.M32,m.M31-m.M13,m.M12-m.M21);
                    double cos = (m.M11+m.M22+m.M33-1)*.5;
                    Angle = Math.Atan2(v.Length*.5,cos);
                    if (cos < -.999999)
                    {
                        // Near 180 degrees, use the largest diagonal of the symmetric part.
                        var x = new Vector3D(m.M11-cos,(m.M12+m.M21)*.5,(m.M13+m.M31)*.5);
                        var y = new Vector3D(x.Y,m.M22-cos,(m.M23+m.M32)*.5);
                        var z = new Vector3D(x.Z,y.Z,m.M33-cos);
                        axis = x.X >= y.Y && x.X >= z.Z ? x : y.Y >= z.Z ? y : z;
                        if (Vector3D.DotProduct(axis,v)<0) axis = -axis;
                    }
                    else axis = v;
                    if (Angle > 0) axis = axis / axis.Length;
                }
                if (mesh != null) Bounds = Box(mesh.root);
            }

            internal Matrix3D At(double t)
            {
                var m = Start.Pose;
                if (Angle > 0)
                {
                    m.OffsetX = m.OffsetY = m.OffsetZ = 0;
                    m.Rotate(new Quaternion(axis, Angle*t*180/Math.PI));
                    m.Translate(new Vector3D(Start.Pose.OffsetX,Start.Pose.OffsetY,Start.Pose.OffsetZ));
                }
                m.Translate(Travel*t);
                return m;
            }

            internal Rect3D Box(Node node)
            {
                var box = Start.World(node);
                if (Start.Pose == End.Pose) return box;
                box.Union(End.World(node));
                if (Angle == 0) return box;
                // Bound deviation from the endpoint chord using the maximum second derivative.
                double pad = Radius(node)*Angle*Angle/8;
                return new Rect3D(box.X-pad,box.Y-pad,box.Z-pad,box.SizeX+2*pad,box.SizeY+2*pad,box.SizeZ+2*pad);
            }

            internal static double Radius(Node node)
            {
                var b = node.Bounds;
                double x = Math.Max(Math.Abs(b.X),Math.Abs(b.X+b.SizeX));
                double y = Math.Max(Math.Abs(b.Y),Math.Abs(b.Y+b.SizeY));
                double z = Math.Max(Math.Abs(b.Z),Math.Abs(b.Z+b.SizeZ));
                return Math.Sqrt(x*x+y*y+z*z);
            }
        }

        internal static Matrix3D[] Between(Matrix3D[] a, Matrix3D[] b, double t)
        {
            var poses = (Matrix3D[])a.Clone();
            for (int i=0;i<a.Length;i++)
                if (a[i] != b[i]) poses[i] = new Motion(i,null,a[i],b[i]).At(t);
            return poses;
        }

        // Find the first new contact of each initially separated body pair.
        internal static SweepResult Sweep(SurfaceMesh[] meshes, Matrix3D[] from, Matrix3D[] to,
            ContactPair[] active, ContactScope scope, CancellationToken token)
        {
            var result = new SweepResult();
            if (!scope.CanCompare(meshes)) return result;
            var live = new HashSet<(int,int)>(active.Select(p => (p.First,p.Second)));
            var bodies = new List<Motion>();
            for (int i=0;i<meshes.Length;i++)
                if (!meshes[i].ExcludedByTool && scope.Includes(i)) bodies.Add(new Motion(i,meshes[i],from[i],to[i]));
            bodies.Sort((a,b) => a.Bounds.X.CompareTo(b.Bounds.X));
            var moving = MovingIndices(bodies.Count,i=>bodies[i].Start.Pose != bodies[i].End.Pose);
            int budget = 200000;
            for (int i=0;i<bodies.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var a = bodies[i];
                bool fixedBody = moving[i]!=i;
                for (int j=fixedBody ? moving[i+1] : i+1;j<bodies.Count;j=fixedBody ? moving[j+1] : j+1)
                {
                    var b = bodies[j];
                    if (b.Bounds.X > a.Bounds.X+a.Bounds.SizeX) break;
                    if (!a.Bounds.IntersectsWith(b.Bounds) ||
                        (a.Angle == 0 && b.Angle == 0 && a.Travel == b.Travel)) continue;
                    int x = a.Start.Index, y = b.Start.Index;
                    if (!scope.Match(x,y,meshes[x].Group,meshes[y].Group,out bool forward) ||
                        live.Contains(forward ? (x,y) : (y,x))) continue;
                    var search = new SweepPair { A=a, B=b, Best=1, Budget=budget, Token=token };
                    search.Visit(meshes[x].root,meshes[y].root);
                    if (search.Best < 1 && search.Best > 0) result.Times.Add(search.Best);
                    // Refine the first witness to one billionth of a sampling interval.
                    result.Incomplete |= search.Unresolved < search.Best-1e-9 ||
                        (search.Best == 1 && search.Unresolved < 1);
                    budget = search.Budget;
                    if (budget <= 0)
                    {
                        result.Incomplete = true;
                        return result;
                    }
                }
            }
            return result;
        }

        private sealed class SweepPair
        {
            internal Motion A, B;
            internal double Best;
            internal int Budget;
            internal double Unresolved = 1;
            internal CancellationToken Token;

            internal void Visit(Node a, Node b)
            {
                if (--Budget < 0 || !A.Box(a).IntersectsWith(B.Box(b))) return;
                Token.ThrowIfCancellationRequested();
                if (a.Left != null && (b.Left == null || a.End-a.Start >= b.End-b.Start))
                {
                    Visit(a.Left,b);
                    Visit(a.Right,b);
                }
                else if (b.Left != null)
                {
                    Visit(a,b.Left);
                    Visit(a,b.Right);
                }
                else
                {
                    double angular = A.Angle*Motion.Radius(a)+B.Angle*Motion.Radius(b);
                    for (int i=a.Start;i<a.End && Budget>0;i++)
                        for (int j=b.Start;j<b.End && Budget>0;j++)
                            Test(A.Start.Mesh.order[i],B.Start.Mesh.order[j],0,Best,angular,0);
                }
            }

            private void Test(int f, int g, double start, double end, double angular, int depth)
            {
                if (start >= Best || --Budget < 0) return;
                if ((Budget & 255) == 0) Token.ThrowIfCancellationRequested();
                end = Math.Min(end,Best);
                var a = A.At(start);
                var b = B.At(start);
                Point3D P(int i) => a.Transform(A.Start.Mesh.Points[A.Start.Mesh.Indices[f*3+i]]);
                Point3D Q(int i) => b.Transform(B.Start.Mesh.Points[B.Start.Mesh.Indices[g*3+i]]);
                double dt = end-start;
                // Project translation exactly. Bound the additional motion of every rotating vertex.
                if (!Overlap(P(0),P(1),P(2),Q(0),Q(1),Q(2),(B.Travel-A.Travel)*dt,
                    angular*dt+Epsilon,out double enter,out double exit)) return;
                if (angular == 0)
                {
                    // Nudge inside the tolerance interval so the static test reproduces the hit.
                    Best = start+dt*(enter+Math.Min((exit-enter)*.5,Epsilon*.25/Math.Max(Epsilon,(B.Travel-A.Travel).Length*dt)));
                    return;
                }
                if (Intersects(P(0),P(1),P(2),Q(0),Q(1),Q(2))) { Best = start; return; }
                if (depth >= 40 || dt < 1e-13) { Unresolved = Math.Min(Unresolved,start); return; }
                double mid = (start+end)*.5;
                if (enter <= .5) Test(f,g,start,mid,angular,depth+1);
                if (exit >= .5 && Budget>0) Test(f,g,mid,end,angular,depth+1);
            }
        }
    }
}
