using System;
using System.Threading;
using System.Collections.Generic;

namespace TxTools.ExportByColor
{
    public static partial class CgrWriter
    {
        // Int64's default hash XORs its halves. Packed adjacent vertex IDs then collide
        // heavily (a^b), making large mesh dictionaries approach quadratic time.
        private sealed class EdgeKeyComparer : IEqualityComparer<long>
        {
            public static readonly EdgeKeyComparer Instance=new EdgeKeyComparer();
            public bool Equals(long a,long b) { return a==b; }
            public int GetHashCode(long value)
            {
                unchecked {
                    ulong z=(ulong)value+0x9e3779b97f4a7c15UL;
                    z=(z^(z>>30))*0xbf58476d1ce4e5b9UL;
                    z=(z^(z>>27))*0x94d049bb133111ebUL;
                    return (int)(z^(z>>31));
                }
            }
        }
        private sealed class SurfaceEdge { public List<int> Faces=new List<int>();public List<bool> Directions=new List<bool>(); }
        // PS triangle primitives do not guarantee consistent winding. Solve adjacency first;
        // choose outward winding by signed volume only for closed connected components.
        public static void PreparePsReconstructionMesh(ref List<float[]> vertices,ref List<Face> faces,Action<string> progress=null)
        { PreparePsReconstructionMesh(ref vertices,ref faces,progress,false); }

        internal static void PreparePsReconstructionMesh(ref List<float[]> vertices,ref List<Face> faces,Action<string> progress,bool alreadyWelded,CancellationToken cancellation=default)
        {
            if(vertices==null||faces==null)throw new ArgumentNullException("mesh");
            faces=FilterZeroArea(vertices,faces,progress,cancellation);
            if(!alreadyWelded)WeldFeatureVertices(ref vertices,ref faces,cancellation);
            PrepareSurfaces(ref vertices,ref faces,progress,true,false,cancellation:cancellation);
        }

        internal static void PreparePsCgrOutput(ref List<float[]> vertices, ref List<Face> faces,
            Action<string> progress, CancellationToken cancellation, bool orientOpenShells = false,
            Dictionary<int, RoundHoleCgrMesh.Cylinder> cylinders = null)
        {
            faces = FilterZeroArea(vertices, faces, progress, cancellation);
            PrepareSurfaces(ref vertices, ref faces, progress, cancellation: cancellation, orientOpenShells: orientOpenShells,
                cylinders: cylinders);
        }

        internal static List<Face> PrepareJtLineFaceWinding(List<float[]> vertices, List<Face> faces, Action<string> progress,
            CancellationToken cancellation = default)
        {
            // The decoder emits each JT Shape as a contiguous run with its own indices.
            // Keep the edge graph limited to one Shape and leave coincident sheets separate.
            for (int start = 0; start < faces.Count;)
            {
                cancellation.ThrowIfCancellationRequested();
                int surface = faces[start].Surface;
                int end = start + 1;
                while (end < faces.Count && faces[end].Surface == surface) end++;
                if (end - start > 1)
                {
                    var shape = faces.GetRange(start, end - start);
                    PrepareSurfaces(ref vertices, ref shape, progress, preserveSurfaces: false, addBackfaces: false,
                        repairJtWinding: true, cancellation: cancellation);
                    for (int i = start; i < end; i++) faces[i] = shape[i - start];
                }
                start = end;
            }
            return faces;
        }

        private static void PrepareSurfaces(ref List<float[]> vertices,ref List<Face> faces,Action<string> progress,
            bool preserveSurfaces=true,bool addBackfaces=true,bool repairJtWinding=false,CancellationToken cancellation=default,
            bool orientOpenShells=false, Dictionary<int, RoundHoleCgrMesh.Cylinder> cylinders=null)
        {
            int[] canonical = null;
            if (!repairJtWinding)
            {
                faces=new List<Face>(faces);
                vertices=new List<float[]>(vertices);
                var positions=new Dictionary<Tuple<float,float,float>,int>();
                canonical=new int[vertices.Count];
                for(int i=0;i<vertices.Count;i++)
                {
                    if((i&1023)==0)cancellation.ThrowIfCancellationRequested();
                    var v=vertices[i];if(v==null||v.Length!=3) throw new ArgumentException("Expected XYZ");
                    foreach(float x in v) Finite(x);
                    var key=Tuple.Create(v[0],v[1],v[2]);int id;if(!positions.TryGetValue(key,out id)) {id=positions.Count;positions.Add(key,id);}canonical[i]=id;
                }
            }
            var edges=new Dictionary<long,SurfaceEdge>(EdgeKeyComparer.Instance);var faceEdges=new long[faces.Count][];
            var surfaceVertices=new Dictionary<Tuple<int,int>,int>();
            bool hasCylinders = cylinders != null && cylinders.Count != 0;
            var fixedWinding = hasCylinders ? new bool[faces.Count] : null;
            var sourceSurfaces = hasCylinders ? new int[faces.Count] : null;
            var cylinderEdges = hasCylinders ? new Dictionary<long, int>(EdgeKeyComparer.Instance) : null;
            if (hasCylinders)
            {
                for (int i = 0; i < faces.Count; i++)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    var face = faces[i];
                    if (!cylinders.TryGetValue(face.Surface, out var cylinder)) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        long key = WindingEdgeKey(face.Idx[k], face.Idx[(k + 1) % 3]);
                        if (!cylinderEdges.TryGetValue(key, out int owner)) cylinderEdges.Add(key, cylinder.SourceSurface);
                        else if (owner != cylinder.SourceSurface) cylinderEdges[key] = 0;
                    }
                }
            }
            for(int i=0;i<faces.Count;i++)
            {
                if((i&1023)==0)cancellation.ThrowIfCancellationRequested();
                var face = faces[i];
                var ids=face.Idx;if(ids==null||ids.Length!=3) throw new ArgumentException("Expected triangle");
                foreach(int j in ids) if(j<0||j>=vertices.Count) throw new ArgumentException("Invalid index");
                int surface = face.Surface;
                if (hasCylinders)
                {
                    // The writer uses distinct IDs for analytic walls. Rejoin their source
                    // topology for orientation while leaving the encoded IDs intact.
                    if (cylinders.TryGetValue(surface, out var cylinder))
                    {
                        fixedWinding[i] = true;
                        surface = cylinder.SourceSurface;
                    }
                    sourceSurfaces[i] = surface;
                }
                faceEdges[i]=new long[3];
                for(int k=0;k<3;k++)
                {
                    int a=ids[k],b=ids[(k+1)%3];
                    int edgeSurface = surface;
                    // A cap in another source shape can share indices with the rebuilt rim
                    // after a verified join. Match that edge without joining by proximity.
                    if (hasCylinders && !fixedWinding[i] && cylinderEdges.TryGetValue(WindingEdgeKey(a, b), out int rimSurface) && rimSurface != 0)
                        edgeSurface = rimSurface;
                    if (canonical != null) { a=canonical[a]; b=canonical[b]; }
                    if(preserveSurfaces)
                    {
                        var ka=Tuple.Create(edgeSurface,a);var kb=Tuple.Create(edgeSurface,b);
                        if(!surfaceVertices.TryGetValue(ka,out a)){a=surfaceVertices.Count;surfaceVertices.Add(ka,a);}
                        if(!surfaceVertices.TryGetValue(kb,out b)){b=surfaceVertices.Count;surfaceVertices.Add(kb,b);}
                    }
                    if(a==b) throw new ArgumentException("Degenerate triangle");
                    long key=WindingEdgeKey(a,b);faceEdges[i][k]=key;
                    SurfaceEdge e;if(!edges.TryGetValue(key,out e)) {e=new SurfaceEdge();edges.Add(key,e);}e.Faces.Add(i);e.Directions.Add(a<b);
                }
            }
            if (repairJtWinding)
            {
                bool hasSameDirectionEdge = false;
                foreach (var edge in edges.Values)
                {
                    if (edge.Faces.Count != 2 || edge.Directions[0] != edge.Directions[1]) continue;
                    hasSameDirectionEdge = true;
                    break;
                }
                if (!hasSameDirectionEdge) return;
            }
            else if (progress != null)
            {
                int nonmanifold = 0;
                foreach (var edge in edges.Values) if (edge.Faces.Count > 2) nonmanifold++;
                progress("[CGR] 拓扑检查：" + nonmanifold + " 条多邻面边；保留输入三角面");
            }
            var state=new int[faces.Count];var backFaces=new List<int>();
            var conflicts=new HashSet<long>();var forcedBackFaces=new HashSet<int>();
            var visibility = orientOpenShells ? new PsOpenMeshVisibility(vertices, faces, cancellation, sourceSurfaces) : null;
            var exposure = orientOpenShells ? new byte[faces.Count] : null;
            int repaired = 0, inconsistentComponents = 0, conflictingCylinderComponents = 0;
            int visited=0;
            for(int seed=0;seed<faces.Count;seed++)
            {
                if(state[seed]!=0) continue;
                var component=new List<int>();var queue=new Queue<int>();queue.Enqueue(seed);state[seed]=1;bool closed=true;bool conflicting=false;
                int cylinderState = 0;
                bool cylinderConflict = false;
                while(queue.Count>0)
                {
                    if((visited++&1023)==0)cancellation.ThrowIfCancellationRequested();
                    int f=queue.Dequeue();component.Add(f);
                    if (fixedWinding != null && fixedWinding[f])
                    {
                        if (cylinderState == 0) cylinderState = state[f];
                        else if (cylinderState != state[f]) cylinderConflict = true;
                    }
                    foreach(long key in faceEdges[f])
                    {
                        var e=edges[key];if(e.Faces.Count!=2) {closed=false;continue;}
                        int slot=e.Faces[0]==f?0:1,other=e.Faces[1-slot];
                        int required=e.Directions[0]==e.Directions[1]?-state[f]:state[f];
                        if(state[other]==0) {state[other]=required;queue.Enqueue(other);}
                        else if(state[other]!=required) {closed=false;conflicting=true;conflicts.Add(key);}
                    }
                }
                bool invert=false;
                bool planar = false;
                bool anchored = cylinderState != 0;
                if (anchored)
                {
                    if (conflicting || cylinderConflict) { conflictingCylinderComponents++; continue; }
                    invert = cylinderState < 0;
                }
                else if (repairJtWinding)
                {
                    // Optimize for the source winding on orientable components only.
                    if (conflicting) { inconsistentComponents++; continue; }
                    int balance = 0;
                    foreach (int f in component) balance += state[f];
                    invert = balance < 0;
                }
                else if(closed)
                {
                    // Translate origin near the component for stable volume at plant coordinates.
                    var origin=vertices[faces[seed].Idx[0]];double volume=0;
                    foreach(int f in component)
                    {
                        var ids=faces[f].Idx;var a=vertices[ids[0]];var b=vertices[ids[1]];var c=vertices[ids[2]];
                        double ax=(double)a[0]-origin[0],ay=(double)a[1]-origin[1],az=(double)a[2]-origin[2];
                        double bx=(double)b[0]-origin[0],by=(double)b[1]-origin[1],bz=(double)b[2]-origin[2];
                        double cx=(double)c[0]-origin[0],cy=(double)c[1]-origin[1],cz=(double)c[2]-origin[2];
                        volume+=state[f]*(ax*(by*cz-bz*cy)+ay*(bz*cx-bx*cz)+az*(bx*cy-by*cx));
                    }
                    invert=volume<0;
                    if(volume==0) closed=false;
                }
                else if (orientOpenShells && !conflicting)
                {
                    invert = ShouldReverseOpenShell(vertices, faces, state, component, cancellation, out planar);
                }
                else
                {
                    int sum=0;foreach(int f in component) sum+=state[f];invert=sum<0;
                }
                if (visibility != null && !anchored && !closed && !planar)
                {
                    // Local curvature cannot tell which side faces out of the whole part.
                    // Prioritize triangles that have an unobstructed view from just one side.
                    double vote = 0;
                    foreach (int f in component)
                    {
                        if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                        exposure[f] = visibility.GetExposure(f, out double area);
                        if (exposure[f] == PsOpenMeshVisibility.Front) vote += state[f] * area;
                        if (exposure[f] == PsOpenMeshVisibility.Back) vote -= state[f] * area;
                    }
                    if (vote != 0 && !conflicting) invert = vote < 0;
                }
                foreach(int f in component)
                {
                    if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    bool reverse = (state[f] < 0) ^ invert;
                    if (reverse)
                    {
                        var face=faces[f];face.Idx=new[]{face.Idx[0],face.Idx[2],face.Idx[1]};
                        if (repairJtWinding || hasCylinders) { face.Nx=-face.Nx;face.Ny=-face.Ny;face.Nz=-face.Nz;repaired++; }
                        faces[f]=face;
                    }
                    // A second translucent sheet would blend the same material twice.
                    if (!addBackfaces || closed || anchored || (faces[f].Opacity ?? 255) != 255) continue;
                    if (visibility != null)
                    {
                        // A point contact does not give a planar sheet an outside. Also fill
                        // the exposed reverse side of open patches without splitting their winding.
                        byte back = reverse ? PsOpenMeshVisibility.Front : PsOpenMeshVisibility.Back;
                        if (planar || (exposure[f] & back) != 0 || (exposure[f] == 0 && visibility.HasObliqueBackExposure(f)))
                            backFaces.Add(f);
                        continue;
                    }
                    backFaces.Add(f);
                    if(conflicting) forcedBackFaces.Add(f);
                }
            }
            if (repairJtWinding && progress != null && (repaired != 0 || inconsistentComponents != 0))
                progress("[JT 线面] Shape " + faces[0].Surface + "：已校正 " + repaired
                    + " 个三角面的绕序；跳过 " + inconsistentComponents + " 个方向约束冲突的连通块");
            if (conflictingCylinderComponents != 0)
                progress?.Invoke("[PS 圆柱] 保留 " + conflictingCylinderComponents + " 个绕序约束冲突的圆柱连通块");
            // Represent two-sided sheets with reverse triangles using independent vertex indices.
            if(!addBackfaces)return;
            var reverseVertices=new Dictionary<int,int>();
            bool duplicateBackfaces=Environment.GetEnvironmentVariable("TXTOOLS_CGR_DUPLICATE_BACKFACES")!="0";
            if(progress!=null && conflicts.Count>0) progress("[CGR] 绕序冲突："+conflicts.Count+" 条约束边；补背面 "+forcedBackFaces.Count+" 个冲突面");
            HashSet<(int Surface, int A, int B, int C)> missingBackfaces = null;
            if (visibility != null && duplicateBackfaces && backFaces.Count != 0)
            {
                missingBackfaces = new HashSet<(int, int, int, int)>();
                foreach (int f in backFaces) missingBackfaces.Add(OrientedTriangleKey(faces[f], canonical, true));
                foreach (Face face in faces)
                {
                    if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if ((face.Opacity ?? 255) == 255) missingBackfaces.Remove(OrientedTriangleKey(face, canonical, false));
                }
            }
            foreach(int i in backFaces)
            {
                if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                if(!duplicateBackfaces&&!forcedBackFaces.Contains(i)) continue;
                if (missingBackfaces != null && !missingBackfaces.Remove(OrientedTriangleKey(faces[i], canonical, true))) continue;
                var face=faces[i];var ids=new int[3];int[] order={0,2,1};
                for(int k=0;k<3;k++)
                {
                    int old=face.Idx[order[k]],id;if(!reverseVertices.TryGetValue(old,out id)) {id=vertices.Count;vertices.Add(vertices[old]);reverseVertices.Add(old,id);}ids[k]=id;
                }
                face.Idx=ids;faces.Add(face);
            }
        }

        private static long WindingEdgeKey(int a, int b) => ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);

        private static (int Surface, int A, int B, int C) OrientedTriangleKey(Face face, int[] canonical, bool reverse)
        {
            int a = canonical[face.Idx[0]], b = canonical[face.Idx[reverse ? 2 : 1]], c = canonical[face.Idx[reverse ? 1 : 2]];
            if (b < a && b < c) return (face.Surface, b, c, a);
            if (c < a && c < b) return (face.Surface, c, a, b);
            return (face.Surface, a, b, c);
        }

        private sealed class PsOpenMeshVisibility
        {
            internal const byte Front = 1, Back = 2;
            private const double ObliqueSlope = 0.35;
            private readonly List<float[]> _vertices;
            private readonly List<Face> _faces;
            private readonly CancellationToken _cancellation;
            private readonly int[] _sourceSurfaces;
            private Dictionary<int, List<int>> _surfaces;
            private readonly Dictionary<int, Node> _trees = new Dictionary<int, Node>();

            private sealed class Node
            {
                internal readonly float[] Min = { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
                internal readonly float[] Max = { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
                internal int Start, Count;
                internal Node Left, Right;
            }

            internal PsOpenMeshVisibility(List<float[]> vertices, List<Face> faces, CancellationToken cancellation,
                int[] sourceSurfaces)
            {
                _vertices = vertices;
                _faces = faces;
                _cancellation = cancellation;
                _sourceSurfaces = sourceSurfaces;
            }

            private int SurfaceOf(int face) => _sourceSurfaces == null ? _faces[face].Surface : _sourceSurfaces[face];

            internal byte GetExposure(int face, out double area)
            {
                int axis = DominantAxis(face, out double normal);
                var ids = _faces[face].Idx;
                var a = _vertices[ids[0]]; var b = _vertices[ids[1]]; var c = _vertices[ids[2]];
                area = Math.Abs(normal);
                int p = (axis + 1) % 3, q = (axis + 2) % 3;
                int surface = SurfaceOf(face);
                Node tree = GetTree(surface);
                var group = _surfaces[surface];
                double x = ((double)a[axis] + b[axis] + c[axis]) / 3;
                double y = ((double)a[p] + b[p] + c[p]) / 3;
                double z = ((double)a[q] + b[q] + c[q]) / 3;
                byte exposed = 0;
                if (!HasHit(tree, group, face, axis, p, q, x, y, z, true, 0, 0))
                    exposed |= normal > 0 ? Front : Back;
                if (!HasHit(tree, group, face, axis, p, q, x, y, z, false, 0, 0))
                    exposed |= normal > 0 ? Back : Front;
                return exposed;
            }

            internal bool HasObliqueBackExposure(int face)
            {
                // A recessed lip can be hidden on the axis and visible from a tilt.
                int axis = DominantAxis(face, out double normal);
                int p = (axis + 1) % 3, q = (axis + 2) % 3;
                var ids = _faces[face].Idx;
                var a = _vertices[ids[0]]; var b = _vertices[ids[1]]; var c = _vertices[ids[2]];
                int surface = SurfaceOf(face);
                Node tree = GetTree(surface);
                var group = _surfaces[surface];
                bool positive = normal < 0;
                double x = ((double)a[axis] + b[axis] + c[axis]) / 3;
                double y = ((double)a[p] + b[p] + c[p]) / 3;
                double z = ((double)a[q] + b[q] + c[q]) / 3;
                return !HasHit(tree, group, face, axis, p, q, x, y, z, positive, ObliqueSlope, ObliqueSlope) ||
                    !HasHit(tree, group, face, axis, p, q, x, y, z, positive, -ObliqueSlope, ObliqueSlope) ||
                    !HasHit(tree, group, face, axis, p, q, x, y, z, positive, ObliqueSlope, -ObliqueSlope) ||
                    !HasHit(tree, group, face, axis, p, q, x, y, z, positive, -ObliqueSlope, -ObliqueSlope);
            }

            private int DominantAxis(int face, out double normal)
            {
                var ids = _faces[face].Idx;
                var a = _vertices[ids[0]]; var b = _vertices[ids[1]]; var c = _vertices[ids[2]];
                double ux = (double)b[0] - a[0], uy = (double)b[1] - a[1], uz = (double)b[2] - a[2];
                double vx = (double)c[0] - a[0], vy = (double)c[1] - a[1], vz = (double)c[2] - a[2];
                double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
                int axis = Math.Abs(nx) >= Math.Abs(ny) ? 0 : 1;
                normal = axis == 0 ? nx : ny;
                if (Math.Abs(nz) <= Math.Abs(normal)) return axis;
                normal = nz;
                return 2;
            }

            private Node GetTree(int surface)
            {
                if (_surfaces == null)
                {
                    _surfaces = new Dictionary<int, List<int>>();
                    for (int f = 0; f < _faces.Count; f++)
                    {
                        if ((f & 1023) == 0) _cancellation.ThrowIfCancellationRequested();
                        int id = SurfaceOf(f);
                        if (!_surfaces.TryGetValue(id, out var group)) _surfaces.Add(id, group = new List<int>());
                        group.Add(f);
                    }
                }
                if (_trees.TryGetValue(surface, out Node tree)) return tree;
                var indices = _surfaces[surface];
                tree = BuildTree(indices, 0, indices.Count);
                _trees.Add(surface, tree);
                return tree;
            }

            private Node BuildTree(List<int> indices, int start, int count)
            {
                _cancellation.ThrowIfCancellationRequested();
                var node = new Node { Start = start, Count = count };
                for (int i = start; i < start + count; i++)
                {
                    if ((i & 1023) == 0) _cancellation.ThrowIfCancellationRequested();
                    foreach (int id in _faces[indices[i]].Idx)
                    {
                        var v = _vertices[id];
                        for (int k = 0; k < 3; k++)
                        {
                            node.Min[k] = Math.Min(node.Min[k], v[k]);
                            node.Max[k] = Math.Max(node.Max[k], v[k]);
                        }
                    }
                }
                if (count <= 12) return node;
                int axis = 0;
                for (int k = 1; k < 3; k++)
                    if ((double)node.Max[k] - node.Min[k] > (double)node.Max[axis] - node.Min[axis]) axis = k;
                indices.Sort(start, count, Comparer<int>.Create((a, b) => CenterCoordinate(a, axis).CompareTo(CenterCoordinate(b, axis))));
                int left = count / 2;
                node.Left = BuildTree(indices, start, left);
                node.Right = BuildTree(indices, start + left, count - left);
                return node;
            }

            private double CenterCoordinate(int face, int axis)
            {
                var ids = _faces[face].Idx;
                return (double)_vertices[ids[0]][axis] + _vertices[ids[1]][axis] + _vertices[ids[2]][axis];
            }

            private bool HasHit(Node node, List<int> group, int face, int axis, int p, int q,
                double x, double y, double z, bool positive, double slopeP, double slopeQ)
            {
                double low = node.Min[axis] - x, high = node.Max[axis] - x;
                // Ignore coincident triangles and contacts at the ray origin, not thin walls.
                double epsilon = Math.Max(1e-9, Math.Abs(x) * 1e-12);
                if (positive) low = Math.Max(low, epsilon);
                else high = Math.Min(high, -epsilon);
                if (low > high || !OverlapsRange(y, slopeP, low, high, node.Min[p], node.Max[p]) ||
                    !OverlapsRange(z, slopeQ, low, high, node.Min[q], node.Max[q])) return false;
                if (node.Left != null)
                    return HasHit(node.Left, group, face, axis, p, q, x, y, z, positive, slopeP, slopeQ) ||
                        HasHit(node.Right, group, face, axis, p, q, x, y, z, positive, slopeP, slopeQ);
                for (int i = node.Start; i < node.Start + node.Count; i++)
                {
                    if (group[i] == face) continue;
                    var ids = _faces[group[i]].Idx;
                    var a = _vertices[ids[0]]; var b = _vertices[ids[1]]; var c = _vertices[ids[2]];
                    // Shear the projection so it is perpendicular to the test ray in screen space.
                    double ax = a[axis] - x, ux = (double)b[axis] - a[axis], vx = (double)c[axis] - a[axis];
                    double up = (double)b[p] - a[p] - slopeP * ux, uq = (double)b[q] - a[q] - slopeQ * ux;
                    double vp = (double)c[p] - a[p] - slopeP * vx, vq = (double)c[q] - a[q] - slopeQ * vx;
                    double det = up * vq - uq * vp;
                    if (det == 0) continue;
                    double dp = y - a[p] + slopeP * ax, dq = z - a[q] + slopeQ * ax;
                    double u = (dp * vq - dq * vp) / det, v = (up * dq - uq * dp) / det;
                    if (u < -1e-9 || v < -1e-9 || u + v > 1 + 1e-9) continue;
                    double hit = ax + u * ux + v * vx;
                    if (positive ? hit > epsilon : hit < -epsilon) return true;
                }
                return false;
            }

            private static bool OverlapsRange(double origin, double slope, double low, double high, float min, float max)
            {
                double a = origin + slope * low, b = origin + slope * high;
                return Math.Max(a, b) >= min && Math.Min(a, b) <= max;
            }
        }

        private static bool ShouldReverseOpenShell(List<float[]> vertices, List<Face> faces, int[] state,
            List<int> component, CancellationToken cancellation, out bool planar)
        {
            var origin = vertices[faces[component[0]].Idx[0]];
            float[] planePoint = origin;
            double area = 0, largest = 0, moment = 0, scale = 0;
            double centerX = 0, centerY = 0, centerZ = 0;
            double sumX = 0, sumY = 0, sumZ = 0, planeX = 0, planeY = 0, planeZ = 0;
            int visited = 0;
            foreach (int f in component)
            {
                if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                var ids = faces[f].Idx;
                var a = vertices[ids[0]]; var b = vertices[ids[1]]; var c = vertices[ids[2]];
                double ax = (double)a[0] - origin[0], ay = (double)a[1] - origin[1], az = (double)a[2] - origin[2];
                double ux = (double)b[0] - a[0], uy = (double)b[1] - a[1], uz = (double)b[2] - a[2];
                double vx = (double)c[0] - a[0], vy = (double)c[1] - a[1], vz = (double)c[2] - a[2];
                double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
                double weight = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (weight > largest)
                {
                    largest = weight; planePoint = a;
                    planeX = nx / weight; planeY = ny / weight; planeZ = nz / weight;
                }
                area += weight;
                centerX += weight * (ax + (ux + vx) / 3);
                centerY += weight * (ay + (uy + vy) / 3);
                centerZ += weight * (az + (uz + vz) / 3);
                scale = Math.Max(scale, Math.Max(Math.Abs(ax) + Math.Abs(ux) + Math.Abs(vx),
                    Math.Max(Math.Abs(ay) + Math.Abs(uy) + Math.Abs(vy), Math.Abs(az) + Math.Abs(uz) + Math.Abs(vz))));
                int sign = state[f];
                sumX += sign * nx; sumY += sign * ny; sumZ += sign * nz;
                moment += sign * (nx * ax + ny * ay + nz * az);
            }

            // Area-weighted dot product of the oriented normals with the direction
            // away from the shell's local centroid. Open rims need no synthetic cap.
            moment -= (sumX * centerX + sumY * centerY + sumZ * centerZ) / area;
            double tolerance = scale * 1e-6;
            planar = Math.Abs(moment) <= area * tolerance;
            if (!planar) return moment < 0;

            foreach (int f in component)
            {
                if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                foreach (int index in faces[f].Idx)
                {
                    var p = vertices[index];
                    double distance = planeX * ((double)p[0] - planePoint[0]) +
                        planeY * ((double)p[1] - planePoint[1]) + planeZ * ((double)p[2] - planePoint[2]);
                    if (Math.Abs(distance) <= tolerance) continue;
                    planar = false;
                    break;
                }
                if (!planar) break;
            }

            int balance = 0;
            foreach (int f in component) balance += state[f];
            return balance < 0;
        }
    }
}
