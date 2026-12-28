using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TxTools.ExportByColor
{
    public static partial class StepLineFaceEncoder
    {
        // Only incomplete components enter this pass. Each trial owns its connectivity
        // and coordinates; an unsuccessful trial cannot modify the surface fallback.
        private static void RecoverOpenShells(ShellPartition partition, StepLineFacePart part, StepLineFaceOptions options, Action<string> log, CancellationToken token)
        {
            var remaining = new List<ShellData>();
            // Rebuilding a separate wall as one cylinder must not erase a
            // material boundary. Mixed finishes remain as original sheets.
            var walls = partition.Sheets.FindAll(w => w.Triangles.Count >= 16 && w.Triangles.Count <= 4096 &&
                w.Surfaces.TrueForAll(id => Finish(part, id) == Finish(part, w.Surfaces[0])));
            foreach (var sheet in partition.Sheets)
            {
                token.ThrowIfCancellationRequested();
                if (sheet.Triangles.Count < 12) { remaining.Add(sheet); continue; }
                foreach (var island in SplitOpenIslands(sheet))
                {
                    ShellData recovered = null;
                    if (island.Triangles.Count >= 12)
                    {
                        try
                        {
                            recovered = TryCloseIsland(island, walls, token);
                            if (recovered != null && options.KeepInferredCaps && !options.AllowUnsupportedCaps)
                            {
                                CheckCaps(recovered, partition, token);
                                if (log != null && recovered.UnsupportedCaps.Count > 0)
                                    log("[STP 修复] 缺少网格支撑，保留开口 " + recovered.UnsupportedCaps.Count +
                                        "，保留已验证补面 " + (recovered.CapStarts.Count - recovered.UnsupportedCaps.Count));
                            }
                        }
                        catch (InvalidDataException ex)
                        {
                            if (log != null) log("[STP 修复] 保留原曲面 " + island.Triangles.Count + " 面：" + ex.Message);
                        }
                    }
                    if (recovered == null) remaining.Add(island);
                    else
                    {
                        partition.Shells.Add(recovered);
                        if (log != null) log("[STP 修复] " + island.Triangles.Count + " 面，修复边界环 " +
                            recovered.InferredLoops + "，候选体积 " + Math.Abs(ShellVolume(recovered)).ToString("F2") + " mm³");
                    }
                }
            }
            partition.Sheets.Clear();
            partition.Sheets.AddRange(remaining);
        }

        private static double[] TriangleNormal(List<double[]> coords, int[] t)
        {
            return Cross(Sub(coords[t[1]], coords[t[0]]), Sub(coords[t[2]], coords[t[0]]));
        }

        // Do not pair through branching edges. A thin folded web with both ends open
        // may also attach an otherwise independent sheet to the body at a single fold.
        private static IEnumerable<ShellData> SplitOpenIslands(ShellData sheet)
        {
            var tris = sheet.Triangles;
            var edges = new Dictionary<long, List<int>>(CylinderEdgeComparer.Instance);
            var parent = new int[tris.Count];
            for (int i = 0; i < tris.Count; i++)
            {
                parent[i] = i;
                for (int k = 0; k < 3; k++)
                {
                    long key = UndirectedKey(tris[i][k], tris[i][(k + 1) % 3]);
                    List<int> uses;
                    if (!edges.TryGetValue(key, out uses)) edges[key] = uses = new List<int>();
                    uses.Add(i);
                }
            }
            var rim = new HashSet<int>();
            foreach (var p in edges)
                if (p.Value.Count == 1) { rim.Add((int)(p.Key >> 32)); rim.Add((int)p.Key); }
            foreach (var p in edges)
            {
                if (p.Value.Count != 2) continue;
                int a = (int)(p.Key >> 32), b = (int)p.Key;
                int i = p.Value[0], j = p.Value[1];
                if (rim.Contains(a) && rim.Contains(b))
                {
                    var n = TriangleNormal(sheet.Coords, tris[i]);
                    var m = TriangleNormal(sheet.Coords, tris[j]);
                    if (Math.Abs(Dot(n, m)) < 0.01 * Length(n) * Length(m) &&
                        (IsWebEdge(tris[i], a, b, sheet.Coords, edges) || IsWebEdge(tris[j], a, b, sheet.Coords, edges)))
                        continue;
                }
                JoinDomains(parent, i, j);
            }
            var groups = new Dictionary<int, ShellData>();
            for (int i = 0; i < tris.Count; i++)
            {
                int r = FindRoot(parent, i);
                ShellData g;
                if (!groups.TryGetValue(r, out g))
                    groups[r] = g = new ShellData { Coords = sheet.Coords, Triangles = new List<int[]>(), Surfaces = new List<int>() };
                g.Triangles.Add(tris[i]);
                g.Surfaces.Add(sheet.Surfaces[i]);
            }
            return groups.Values;
        }

        private static bool IsWebEdge(int[] t, int a, int b, List<double[]> v, Dictionary<long, List<int>> edges)
        {
            int c = t[0] ^ t[1] ^ t[2] ^ a ^ b;
            int end = edges[UndirectedKey(a, c)].Count == 1 ? a : edges[UndirectedKey(b, c)].Count == 1 ? b : -1;
            if (end < 0) return false;
            double[] side = Sub(v[c], v[end]), span = Sub(v[a], v[b]);
            return Length(side) * 8 < Length(span) && Math.Abs(Dot(side, span)) < 0.01 * Length(side) * Length(span);
        }

        private static List<List<int>> OpenRings(List<int[]> tris)
        {
            var uses = new Dictionary<long, int>(CylinderEdgeComparer.Instance);
            foreach (var t in tris)
                for (int k = 0; k < 3; k++)
                {
                    long key = DirectedKey(t[k], t[(k + 1) % 3]);
                    if (uses.ContainsKey(key)) return null;
                    uses[key] = t[(k + 2) % 3];
                }
            var next = new Dictionary<long, long>(CylinderEdgeComparer.Instance);
            foreach (long key in uses.Keys)
            {
                int a = (int)(key >> 32), b = (int)key;
                if (uses.ContainsKey(DirectedKey(b, a))) continue;
                int c = uses[key], guard = 0;
                while (uses.ContainsKey(DirectedKey(c, b)))
                {
                    c = uses[DirectedKey(c, b)];
                    if (++guard > tris.Count) return null;
                }
                next[key] = DirectedKey(b, c);
            }
            var rings = new List<List<int>>();
            var seen = new HashSet<long>(CylinderEdgeComparer.Instance);
            foreach (long key in next.Keys)
            {
                if (seen.Contains(key)) continue;
                var ring = new List<int>();
                long e = key;
                do
                {
                    if (!seen.Add(e) || !next.ContainsKey(e)) return null;
                    ring.Add((int)(e >> 32));
                    e = next[e];
                } while (e != key);
                if (ring.Count < 3 || ring.Count > 512) return null;
                rings.Add(ring);
            }
            return rings;
        }

        private static double[] RingNormal(List<int> ring, List<double[]> coords)
        {
            double[] n = new double[3], o = coords[ring[0]];
            for (int i = 1; i + 1 < ring.Count; i++)
            {
                double[] d = Cross(Sub(coords[ring[i]], o), Sub(coords[ring[i + 1]], o));
                for (int k = 0; k < 3; k++) n[k] += d[k];
            }
            return n;
        }

        private static ShellData TryCloseIsland(ShellData source, List<ShellData> sheets, CancellationToken token)
        {
            var rings = OpenRings(source.Triangles);
            if (rings == null) return null;
            // A stand-alone tube or an open trough has no evidence for end caps.
            // Require an existing body around the gaps, not just a small opening ratio.
            var rimVertices = new HashSet<int>();
            foreach (var ring in rings) rimVertices.UnionWith(ring);
            if (source.Triangles.TrueForAll(t => rimVertices.Contains(t[0]) &&
                rimVertices.Contains(t[1]) && rimVertices.Contains(t[2]))) return null;
            var s = new ShellData
            {
                Coords = new List<double[]>(source.Coords),
                Triangles = source.Triangles.ConvertAll(t => (int[])t.Clone()),
                Surfaces = new List<int>(source.Surfaces),
                InferredLoops = rings.Count,
                Original = source
            };
            double area = 0, missing = 0;
            foreach (var t in s.Triangles) area += Length(TriangleNormal(s.Coords, t));
            foreach (var ring in rings) missing += Length(RingNormal(ring, s.Coords));
            // Both measures are twice the area in mm². Limit the projected patches
            // to 8% of the source surface before generating any new geometry.
            if (missing > area * 0.08 || area < 1e-6) return null;
            foreach (var ring in rings)
            {
                token.ThrowIfCancellationRequested();
                if (!StitchSlit(s, ring)) SplitStraightReturns(s, ring);
            }
            rings = OpenRings(s.Triangles);
            if (rings == null) throw new InvalidDataException("接缝不构成简单环");
            // A separate sleeve can meet an opening on the far side of the
            // body. Join both rims before attempting any blind-hole caps.
            if (rings.Count > 1 && sheets.Count > 0) BridgeThroughBores(s, rings, sheets, token);
            foreach (var ring in rings)
            {
                token.ThrowIfCancellationRequested();
                if (new HashSet<int>(ring).Count != ring.Count || !PatchRing(s, ring, sheets))
                    throw new InvalidDataException("边界无法安全补面，环顶点 " + ring.Count + "，面积 " +
                        (Length(RingNormal(ring, s.Coords)) / 2).ToString("F2"));
                // Wall bands precede the n-2 closing triangles. Tag only the cap.
                s.CapStarts.Add(s.Triangles.Count - (ring.Count - 2));
            }
            int[] opposite;
            string error;
            if (!BuildOpposite(s.Coords, s.Triangles, out opposite, out error)) throw new InvalidDataException(error);
            foreach (var t in s.Triangles) if (Length(TriangleNormal(s.Coords, t)) < 1e-9) throw new InvalidDataException("补面退化");
            if (Math.Abs(ShellVolume(s)) < area * 0.001) return null;
            return s;
        }

        private static void SplitRimEdge(ShellData s, int a, int b, int middle)
        {
            for (int i = 0; i < s.Triangles.Count; i++)
            {
                int[] t = s.Triangles[i];
                for (int k = 0; k < 3; k++)
                {
                    int u = t[k], v = t[(k + 1) % 3], w = t[(k + 2) % 3];
                    if (!((u == a && v == b) || (u == b && v == a))) continue;
                    s.Triangles[i] = new[] { u, middle, w };
                    s.Triangles.Add(new[] { middle, v, w });
                    s.Surfaces.Add(s.Surfaces[i]);
                    return;
                }
            }
            throw new InvalidDataException("未找到待拆分边");
        }

        private static void SplitStraightReturns(ShellData s, List<int> ring)
        {
            for (int i = 0; i < ring.Count && ring.Count > 3; i++)
            {
                int a = ring[(i + ring.Count - 1) % ring.Count], b = ring[i], c = ring[(i + 1) % ring.Count];
                var u = Sub(s.Coords[a], s.Coords[b]);
                var v = Sub(s.Coords[c], s.Coords[b]);
                if (Dot(u, v) <= 0 || Length(Cross(u, v)) > 0.005 * Math.Max(Length(u), Length(v))) continue;
                if (Length(u) > Length(v)) SplitRimEdge(s, a, b, c);
                else SplitRimEdge(s, b, c, a);
                ring.RemoveAt(i--);
            }
        }

        // Two tessellations of the same arc have common end points but usually
        // different subdivision counts. Resample at the union of both knot sets.
        private static bool StitchSlit(ShellData s, List<int> ring)
        {
            if (ring.Count < 4 || ring.Count > 128) return false;
            var v = s.Coords;
            int start = 0, end = 0;
            double span = 0;
            for (int i = 0; i < ring.Count; i++)
                for (int j = i + 1; j < ring.Count; j++)
                {
                    double d = Length(Sub(v[ring[i]], v[ring[j]]));
                    if (d > span) { span = d; start = i; end = j; }
                }
            if (span < 1 || Length(RingNormal(ring, v)) > span * 0.4) return false;
            var a = ring.GetRange(start, end - start + 1);
            var b = new List<int>();
            for (int i = start; ; i = (i + ring.Count - 1) % ring.Count)
            {
                b.Add(ring[i]);
                if (i == end) break;
            }
            if (a.Count < b.Count) { var swap = a; a = b; b = swap; }
            double[] x = Knots(a, v), y = Knots(b, v);
            var weld = new Dictionary<int, int>();
            var move = new Dictionary<int, double[]>();
            var splits = new List<int[]>();
            int ia = 1, ib = 1, prev = a[0];
            while (ia < a.Count - 1 || ib < b.Count - 1)
            {
                if (ia < a.Count - 1 && ib < b.Count - 1 && Math.Abs(x[ia] - y[ib]) * span < 0.01)
                {
                    if (Length(Sub(v[a[ia]], v[b[ib]])) > 0.01) return false;
                    weld[b[ib]] = a[ia];
                    prev = a[ia++]; ib++;
                    continue;
                }
                bool left = x[ia] < y[ib];
                var other = left ? b : a;
                var knots = left ? y : x;
                int j = left ? ib : ia;
                int node = left ? a[ia] : b[ib];
                double f = ((left ? x[ia] : y[ib]) - knots[j - 1]) / (knots[j] - knots[j - 1]);
                var p = v[other[j - 1]];
                var delta = Scale(Sub(v[other[j]], p), f);
                var target = new[] { p[0] + delta[0], p[1] + delta[1], p[2] + delta[2] };
                if (Length(Sub(v[node], target)) > 0.2) return false;
                if (!left) move[node] = target;
                splits.Add(new[] { prev, other[j], node });
                prev = node;
                if (left) ia++; else ib++;
            }
            foreach (var pair in move) v[pair.Key] = pair.Value;
            foreach (var t in s.Triangles)
                for (int k = 0; k < 3; k++)
                {
                    int id;
                    if (weld.TryGetValue(t[k], out id)) t[k] = id;
                }
            foreach (var split in splits)
            {
                int id;
                if (weld.TryGetValue(split[1], out id)) split[1] = id;
                SplitRimEdge(s, split[0], split[1], split[2]);
            }
            return true;
        }

        private static double[] Knots(List<int> path, List<double[]> v)
        {
            var knots = new double[path.Count];
            for (int i = 1; i < path.Count; i++)
                knots[i] = knots[i - 1] + Length(Sub(v[path[i]], v[path[i - 1]]));
            for (int i = 1; i < path.Count; i++) knots[i] /= knots[path.Count - 1];
            return knots;
        }

        private const int InferredCap = int.MaxValue;

        private static void BridgeThroughBores(ShellData s, List<List<int>> rings, List<ShellData> walls,
            CancellationToken token)
        {
            var paired = new HashSet<List<int>>();
            var sections = new Dictionary<List<int>, RingSection>();
            foreach (var ring in rings)
            {
                var section = FitSection(ring, s.Coords);
                if (section != null) sections.Add(ring, section);
            }
            if (sections.Count < 2) return;
            foreach (var rim in rings)
            {
                token.ThrowIfCancellationRequested();
                RingSection near;
                if (paired.Contains(rim) || !sections.TryGetValue(rim, out near)) continue;
                foreach (var farRim in rings)
                {
                    if (farRim == rim || paired.Contains(farRim) || rim.Count != farRim.Count) continue;
                    RingSection far;
                    if (!sections.TryGetValue(farRim, out far) || Dot(near.Axis, far.Axis) > -0.99999 ||
                        Math.Abs(near.Radius - far.Radius) > 0.005) continue;
                    var span = Sub(far.Center, near.Center);
                    double depth = Dot(span, near.Axis);
                    if (depth < 0.05 || Length(Cross(span, near.Axis)) > 0.005) continue;
                    int offset = farRim.FindIndex(id => Length(Sub(Sub(s.Coords[id], s.Coords[rim[0]]), span)) < 0.005);
                    if (offset < 0) continue;
                    int Opposite(int i) => farRim[(offset + rim.Count - i) % rim.Count];
                    bool aligned = true;
                    for (int j = 1; j < rim.Count; j++)
                        if (Length(Sub(Sub(s.Coords[Opposite(j)], s.Coords[rim[j]]), span)) > 0.005) { aligned = false; break; }
                    if (!aligned) continue;
                    // Use the same full-wall checks as a blind bore, including
                    // sampling at both ends. Never extrapolate across empty space.
                    var match = walls.FindAll(w => !s.JoinedWalls.Contains(w) && w.Coords != s.Original.Coords &&
                        w.Coords.TrueForAll(p =>
                        {
                            var d = Sub(p, near.Center);
                            double z = Dot(d, near.Axis);
                            return z >= -0.005 && z <= depth + 0.005 &&
                                Math.Abs(Length(Cross(d, near.Axis)) - near.Radius) < 0.005;
                        }) && w.Coords.Exists(p => Math.Abs(Dot(Sub(p, far.Center), near.Axis)) < 0.005));
                    if (match.Count != 1) continue;
                    int start = s.Triangles.Count;
                    var floor = ExtendBore(s, rim, near.Axis, match);
                    if (floor == rim) continue;
                    int first = floor[0];
                    for (int fi = start; fi < s.Triangles.Count; fi++)
                        for (int j = 0; j < 3; j++)
                            if (s.Triangles[fi][j] >= first) s.Triangles[fi][j] = Opposite(s.Triangles[fi][j] - first);
                    s.Coords.RemoveRange(first, floor.Count);
                    paired.Add(rim);
                    paired.Add(farRim);
                    break;
                }
            }
            rings.RemoveAll(paired.Contains);
        }

        private static void PatchTriangle(ShellData s, int a, int b, int c)
        {
            s.Triangles.Add(new[] { a, b, c });
            s.Surfaces.Add(InferredCap);
        }

        // Require a full, separate wall with both rims present. A circular cutout alone
        // cannot tell us the depth of a recess. Keep the original wall until the
        // reconstructed shell has passed the solid writer's topology checks.
        private static List<int> ExtendBore(ShellData s, List<int> ring, double[] axis, List<ShellData> sheets)
        {
            if (ring.Count < 8) return ring;
            var v = s.Coords;
            double[] center = new double[3];
            foreach (int id in ring)
                for (int k = 0; k < 3; k++) center[k] += v[id][k] / ring.Count;
            double radius = Length(Sub(v[ring[0]], center));
            if (radius < 0.1) return ring;
            foreach (int id in ring)
                if (Math.Abs(Length(Sub(v[id], center)) - radius) > 0.01) return ring;

            foreach (var wall in sheets)
            {
                if (wall.Coords == s.Original.Coords || wall.Triangles.Count < 16 ||
                    wall.Triangles.Count > 4096 || s.JoinedWalls.Contains(wall)) continue;
                double depth = 0, inner = radius;
                bool match = true;
                foreach (var point in wall.Coords)
                {
                    var delta = Sub(point, center);
                    double z = Dot(delta, axis);
                    double r = Length(Sub(delta, Scale(axis, z)));
                    if (z < -0.01 || Math.Abs(r - radius) > Math.Min(radius * 0.02, 0.25)) { match = false; break; }
                    if (z > depth) { depth = z; inner = r; }
                }
                if (!match || depth < 0.05) continue;
                var ends = OpenRings(wall.Triangles);
                if (ends == null || ends.Count != 2) continue;
                double shoulder = 0;
                int endMask = 0;
                foreach (var end in ends)
                {
                    bool bottom = Dot(Sub(wall.Coords[end[0]], center), axis) > depth * 0.5;
                    endMask |= bottom ? 2 : 1;
                    double r = bottom ? inner : radius;
                    if (Length(RingNormal(end, wall.Coords)) < 1.9 * Math.PI * r * r) match = false;
                    foreach (int id in end)
                    {
                        var delta = Sub(wall.Coords[id], center);
                        double z = Dot(delta, axis);
                        if (Math.Abs(z - (bottom ? depth : 0)) > 0.01 ||
                            Math.Abs(Length(Sub(delta, Scale(axis, z))) - r) > 0.01) match = false;
                    }
                }
                if (!match || endMask != 3) continue;
                foreach (var point in wall.Coords)
                {
                    var delta = Sub(point, center);
                    double z = Dot(delta, axis);
                    if (z < 0.01) continue;
                    double r = Length(Sub(delta, Scale(axis, z)));
                    if (Math.Abs(r - inner) > 0.01) { match = false; break; }
                    if (z < depth - 0.01 && (shoulder == 0 || z < shoulder)) shoulder = z;
                }
                if (!match) continue;
                if (Math.Abs(inner - radius) < 0.01) { inner = radius; shoulder = 0; }
                else if (shoulder <= 0 || shoulder >= depth) continue;

                var top = ring;
                if (shoulder > 0)
                    top = AddWallBand(s, ring, center, axis, shoulder, inner / radius, -1);
                int key = int.MinValue + s.BoreSurfaces.Count;
                var floor = AddWallBand(s, top, center, axis, depth - shoulder, 1, key);
                double[] origin = (double[])center.Clone();
                for (int k = 0; k < 3; k++) origin[k] += shoulder * axis[k];
                s.BoreSurfaces.Add(new ResolvedCylinder
                {
                    Surface = key,
                    Origin = origin,
                    Axis = axis,
                    Height = depth - shoulder,
                    Radius = inner
                });
                s.JoinedWalls.Add(wall);
                return floor;
            }
            return ring;
        }

        private static List<int> AddWallBand(ShellData s, List<int> top, double[] center,
            double[] axis, double depth, double ratio, int surface)
        {
            var floor = new List<int>();
            foreach (int id in top)
            {
                var p = new double[3];
                for (int k = 0; k < 3; k++)
                    p[k] = center[k] + (s.Coords[id][k] - center[k]) * ratio + axis[k] * depth;
                floor.Add(s.Coords.Count);
                s.Coords.Add(p);
            }
            for (int i = 0; i < top.Count; i++)
            {
                int j = (i + 1) % top.Count;
                s.Triangles.Add(new[] { top[j], top[i], floor[i] });
                s.Triangles.Add(new[] { top[j], floor[i], floor[j] });
                s.Surfaces.Add(surface);
                s.Surfaces.Add(surface);
            }
            return floor;
        }

        // Merge only simple planar disks. Holes, folds, branching boundaries and
        // excessive fitting residuals retain their original independent triangles.
        private static List<List<int[]>> SurfaceGroups(ShellData sheet, CancellationToken token)
        {
            var v = sheet.Coords;
            var tris = sheet.Triangles;
            var edges = new Dictionary<long, int>(CylinderEdgeComparer.Instance);
            var normals = new double[tris.Count][];
            var parent = new int[tris.Count];
            for (int i = 0; i < tris.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                parent[i] = i;
                var t = tris[i];
                normals[i] = TriangleNormal(v, t);
                for (int k = 0; k < 3; k++)
                {
                    long key = DirectedKey(t[k], t[(k + 1) % 3]);
                    edges[key] = edges.ContainsKey(key) ? -1 : i;
                }
            }
            foreach (var pair in edges)
            {
                int i = pair.Value, j;
                if (i < 0 || !edges.TryGetValue(DirectedKey((int)pair.Key, (int)(pair.Key >> 32)), out j) || j < 0) continue;
                if (Dot(normals[i], normals[j]) > 0.99996 * Length(normals[i]) * Length(normals[j]))
                    JoinDomains(parent, i, j);
            }
            var groups = new Dictionary<int, List<int[]>>();
            for (int i = 0; i < tris.Count; i++)
            {
                int r = FindRoot(parent, i);
                List<int[]> group;
                if (!groups.TryGetValue(r, out group)) groups[r] = group = new List<int[]>();
                group.Add(tris[i]);
            }
            return new List<List<int[]>>(groups.Values);
        }

        // A pinched boundary cannot be emitted as one planar wire. Grow simple
        // adjacent patches instead of discarding every merge in the component.
        private static void SplitPinchedGroups(List<List<int[]>> groups, List<double[]> v, CancellationToken token)
        {
            for (int i = groups.Count - 1; i >= 0; i--)
            {
                var g = groups[i];
                if (g.Count < 3 || g.Count > 256 || FitSurfacePolygon(g, v) != null) continue;
                var pool = new List<int[]>(g);
                groups.RemoveAt(i);
                while (pool.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var piece = new List<int[]> { pool[0] };
                    pool.RemoveAt(0);
                    var vertices = new HashSet<int>(piece[0]);
                    for (int j = 0; j < pool.Count && piece.Count < 64; j++)
                    {
                        var t = pool[j];
                        int shared = 0;
                        foreach (int id in t) if (vertices.Contains(id)) shared++;
                        if (shared != 2) continue;
                        piece.Add(t);
                        if (FitSurfacePolygon(piece, v) == null) { piece.RemoveAt(piece.Count - 1); continue; }
                        vertices.UnionWith(t);
                        pool.RemoveAt(j);
                        j = -1;
                    }
                    groups.Add(piece);
                }
            }
        }

        // Share STEP edges across folded patches. Intersect incident planes at
        // each vertex, dropping inconsistent constraints back to POLY_LOOP.
        private static void StitchSheetFaces(StepText writer, ShellData sheet, List<List<int[]>> groups,
            List<int> ids, StepLineFaceResult result, CancellationToken token)
        {
            if (groups.Count < 2) return;
            var v = sheet.Coords;
            var local = new ShellData { Coords = new List<double[]>(v) };
            var domains = new List<Domain>();
            var incident = new Dictionary<int, List<Domain>>();
            for (int i = 0; i < groups.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var g = groups[i];
                if (g.Count > 1 && FitSurfacePolygon(g, v) == null) continue;
                var rings = OpenRings(g);
                if (rings == null || rings.Count != 1) continue;
                var ring = rings[0];
                var d = new Domain();
                double residual;
                FitPlane(ring, v, RingNormal(ring, v), out d.Normal, out d.Origin, out residual);
                if (residual > 0.002 || !(Length(d.Normal) > 0.99)) continue;
                var loop = new Loop { IsOuter = true };
                for (int j = 0; j < ring.Count; j++)
                {
                    int id = ring[j];
                    loop.Edges.Add(new HalfEdge { A = id, B = ring[(j + 1) % ring.Count] });
                    List<Domain> faces;
                    if (!incident.TryGetValue(id, out faces)) incident[id] = faces = new List<Domain>();
                    faces.Add(d);
                }
                d.Loops.Add(loop);
                d.Faces.Add(i);
                domains.Add(d);
            }
            foreach (var pair in incident)
            {
                var p = v[pair.Key];
                var basis = new List<double[]>(3);
                foreach (var d in pair.Value)
                {
                    var n = d.Normal;
                    foreach (var u in basis) n = Sub(n, Scale(u, Dot(n, u)));
                    double size = Length(n);
                    if (size < 1e-6 || basis.Count == 3) continue;
                    n = Scale(n, 1 / size);
                    var next = Sub(p, Scale(n, Dot(d.Normal, Sub(p, d.Origin)) / size));
                    if (Length(Sub(next, v[pair.Key])) > 0.002) continue;
                    p = next;
                    basis.Add(n);
                }
                local.Coords[pair.Key] = p;
            }
            // Four or more incident planes can overconstrain a shared point.
            // Keep already fitted polygons fixed and refit short strips to their
            // common edge. Triangles always follow their three final vertices.
            var anchored = new HashSet<int>();
            foreach (var d in domains)
            {
                var border = d.Loops[0].Edges;
                if (border.Count > 3 && border.TrueForAll(e =>
                    Math.Abs(Dot(d.Normal, Sub(local.Coords[e.A], d.Origin))) < 1e-9))
                    foreach (var e in border) anchored.Add(e.A);
            }
            foreach (var d in domains)
            {
                var border = d.Loops[0].Edges;
                if (border.Count != 4) continue;
                int j = border.FindIndex(e => !anchored.Contains(e.A));
                if (j < 0) continue;
                var a = local.Coords[border[(j + 1) % 4].A];
                var b = local.Coords[border[(j + 2) % 4].A];
                var c = local.Coords[border[(j + 3) % 4].A];
                var n = Cross(Sub(b, a), Sub(c, a));
                if (Length(n) < 1e-9 || Math.Abs(Dot(n, d.Normal)) < 0.9998 * Length(n)) continue;
                n = Scale(n, (Dot(n, d.Normal) > 0 ? 1 : -1) / Length(n));
                int id = border[j].A;
                var fit = Sub(v[id], Scale(n, Dot(n, Sub(v[id], a))));
                if (Length(Sub(fit, v[id])) > 0.002) continue;
                local.Coords[id] = fit;
                d.Normal = n;
                d.Origin = a;
                foreach (var e in border) anchored.Add(e.A);
            }
            domains.RemoveAll(d =>
            {
                if (d.Loops[0].Edges.Count == 3 && groups[d.Faces[0]].Count == 1)
                {
                    var t0 = groups[d.Faces[0]][0];
                    var n = TriangleNormal(local.Coords, t0);
                    if (Length(n) < 1e-9 || Dot(n, d.Normal) < 0.9998 * Length(n)) return true;
                    d.Normal = Scale(n, 1 / Length(n));
                    d.Origin = local.Coords[t0[0]];
                }
                foreach (var e in d.Loops[0].Edges)
                {
                    var p = local.Coords[e.A];
                    if (Math.Abs(Dot(d.Normal, Sub(p, d.Origin))) > 1e-9 ||
                        Length(Sub(p, local.Coords[e.B])) < 1e-5) return true;
                }
                foreach (var t in groups[d.Faces[0]])
                    if (Dot(TriangleNormal(local.Coords, t), d.Normal) < 1e-9) return true;
                return PlanarLoopsCross(d.Loops, local.Coords, d.Normal);
            });
            var edges = new Dictionary<long, Domain>(CylinderEdgeComparer.Instance);
            var joined = new HashSet<Domain>();
            foreach (var d in domains)
                foreach (var e in d.Loops[0].Edges)
                {
                    Domain other;
                    if (edges.TryGetValue(DirectedKey(e.B, e.A), out other)) { joined.Add(other); joined.Add(d); }
                    edges[DirectedKey(e.A, e.B)] = d;
                }
            domains.RemoveAll(d => !joined.Contains(d));
            if (domains.Count == 0) return;
            int checkpoint = writer.Count;
            var precise = new StepLineFaceOptions { CoordinateDecimals = 10, DirectionDecimals = 12 };
            try
            {
                WriteDomains(writer, null, precise, result, null, null, local, null, domains,
                    new Dictionary<long, CircleSpec>(CylinderEdgeComparer.Instance), null, ids);
            }
            catch (InvalidDataException) { writer.Rollback(checkpoint); return; }
            for (int i = domains.Count - 1; i >= 0; i--) groups.RemoveAt(domains[i].Faces[0]);
        }

        private static IEnumerable<double[][]> SurfacePolygons(ShellData sheet, List<List<int[]>> groups)
        {
            var v = sheet.Coords;
            foreach (var group in groups)
            {
                var polygon = group.Count > 1 ? FitSurfacePolygon(group, v) : null;
                if (polygon != null) yield return polygon;
                else foreach (var t in group) yield return new[] { v[t[0]], v[t[1]], v[t[2]] };
            }
        }

        private static double[][] FitSurfacePolygon(List<int[]> group, List<double[]> v)
        {
            var rings = OpenRings(group);
            if (rings == null || rings.Count != 1) return null;
            var ring = rings[0];
            if (ring.Count < 4 || new HashSet<int>(ring).Count != ring.Count) return null;
            var n = RingNormal(ring, v);
            if (Length(n) < 1e-8) return null;
            double[] normal, origin;
            double residual;
            FitPlane(ring, v, n, out normal, out origin, out residual);
            if (residual > 0.002) return null;
            foreach (var t in group)
            {
                var cross = TriangleNormal(v, t);
                if (Dot(cross, normal) <= 0.9998 * Length(cross)) return null;
                foreach (int id in t)
                    if (Math.Abs(Dot(Sub(v[id], origin), normal)) > 0.002) return null;
            }
            var loop = new Loop();
            for (int i = 0; i < ring.Count; i++)
                loop.Edges.Add(new HalfEdge { A = ring[i], B = ring[(i + 1) % ring.Count] });
            if (PlanarLoopsCross(new List<Loop> { loop }, v, normal)) return null;
            var points = new double[ring.Count][];
            for (int i = 0; i < ring.Count; i++)
            {
                var p = v[ring[i]];
                points[i] = Sub(p, Scale(normal, Dot(Sub(p, origin), normal)));
            }
            return points;
        }

        // Test the interior of inferred patches against the input only. Previously
        // repaired solids must never serve as evidence for a neighbouring bore.
        private static void CheckCaps(ShellData s, ShellPartition source, CancellationToken token)
        {
            // Preserve the elementary triangular/quad gap repair. A circular
            // opening or a matched bore always takes the evidence path.
            int count = 0;
            foreach (int id in s.Surfaces) if (id == InferredCap && ++count > 2) break;
            if (count <= 2 && s.JoinedWalls.Count == 0) return;
            var samples = new List<double[]>();
            var edges = new HashSet<long>(CylinderEdgeComparer.Instance);
            int patch = -1;
            for (int i = 0; i < s.Triangles.Count; i++)
            {
                if (s.Surfaces[i] != InferredCap) continue;
                token.ThrowIfCancellationRequested();
                var t = s.Triangles[i];
                var a = s.Coords[t[0]]; var b = s.Coords[t[1]]; var c = s.Coords[t[2]];
                if (patch + 1 < s.CapStarts.Count && s.CapStarts[patch + 1] == i) patch++;
                var p = new double[] { 0, 0, 0, patch };
                for (int k = 0; k < 3; k++) p[k] = (a[k] + b[k] + c[k]) / 3;
                samples.Add(p);
                for (int j = 0; j < 3; j++)
                {
                    int x = t[j], y = t[(j + 1) % 3];
                    if (edges.Add(UndirectedKey(x, y))) continue;
                    var mid = new double[] { 0, 0, 0, patch };
                    for (int k = 0; k < 3; k++) mid[k] = (s.Coords[x][k] + s.Coords[y][k]) / 2;
                    samples.Add(mid);
                }
            }
            samples.Sort((x, y) => x[0].CompareTo(y[0]));
            var matched = new bool[samples.Count];
            int remaining = samples.Count;
            if (MatchSamples(samples, matched, ref remaining, source.Sheets, token) ||
                MatchSamples(samples, matched, ref remaining, source.Shells, token)) return;
            for (int i = 0; i < samples.Count; i++)
                if (!matched[i]) s.UnsupportedCaps.Add((int)samples[i][3]);
        }

        // Visit source triangles once, restricting each test to samples within
        // the expanded bounds. The axis ordering does not affect acceptance.
        private static bool MatchSamples(List<double[]> samples, bool[] matched, ref int remaining,
            List<ShellData> bodies, CancellationToken token)
        {
            const double tol = 0.15;
            int visits = 0;
            foreach (var body in bodies)
            {
                if (body.Original != null) continue;
                foreach (var t in body.Triangles)
                {
                    if ((++visits & 1023) == 0) token.ThrowIfCancellationRequested();
                    var a = body.Coords[t[0]]; var b = body.Coords[t[1]]; var c = body.Coords[t[2]];
                    double min = Math.Min(a[0], Math.Min(b[0], c[0])) - tol;
                    double max = Math.Max(a[0], Math.Max(b[0], c[0])) + tol;
                    int lo = 0, hi = samples.Count;
                    while (lo < hi)
                    {
                        int mid = lo + (hi - lo) / 2;
                        if (samples[mid][0] < min) lo = mid + 1; else hi = mid;
                    }
                    for (int i = lo; i < samples.Count && samples[i][0] <= max; i++)
                    {
                        if (matched[i]) continue;
                        var p = samples[i];
                        if (p[1] < Math.Min(a[1], Math.Min(b[1], c[1])) - tol ||
                            p[1] > Math.Max(a[1], Math.Max(b[1], c[1])) + tol ||
                            p[2] < Math.Min(a[2], Math.Min(b[2], c[2])) - tol ||
                            p[2] > Math.Max(a[2], Math.Max(b[2], c[2])) + tol) continue;
                        if (!NearTriangle(p, a, b, c, tol)) continue;
                        matched[i] = true;
                        if (--remaining == 0) return true;
                    }
                }
            }
            return false;
        }

        private static bool NearTriangle(double[] p, double[] a, double[] b, double[] c, double tol)
        {
            var ab = Sub(b, a); var ac = Sub(c, a); var ap = Sub(p, a);
            var normal = Cross(ab, ac);
            double nn = Dot(normal, normal), d = Dot(normal, ap);
            if (nn < 1e-18 || d * d > tol * tol * nn) return false;
            double u = Dot(Cross(ap, ac), normal), v = Dot(Cross(ab, ap), normal);
            if (u >= 0 && v >= 0 && u + v <= nn) return true;
            for (int j = 0; j < 3; j++)
            {
                var x = j == 0 ? a : j == 1 ? b : c;
                var edge = Sub(j == 0 ? b : j == 1 ? c : a, x);
                var delta = Sub(p, x);
                double f = Math.Max(0, Math.Min(1, Dot(delta, edge) / Dot(edge, edge)));
                if (Length(Sub(delta, Scale(edge, f))) <= tol) return true;
            }
            return false;
        }

        // A translated three-point profile has a crease along the middle
        // generator. A planar ear cut across that crease shaves off the corner.
        private static bool PatchFold(ShellData s, List<int> ring)
        {
            for (int i = 0; i < 3; i++)
            {
                int a = ring[i], b = ring[i + 1], c = ring[i + 2];
                int d = ring[i + 3], e = ring[(i + 4) % 6], f = ring[(i + 5) % 6];
                var v = s.Coords;
                var span = Sub(v[f], v[a]);
                if (Length(span) <= Math.Max(Length(Sub(v[b], v[a])), Length(Sub(v[c], v[b]))) ||
                    Length(Sub(Sub(v[e], v[b]), span)) > 0.01 ||
                    Length(Sub(Sub(v[d], v[c]), span)) > 0.01) continue;
                PatchTriangle(s, f, b, a); PatchTriangle(s, f, e, b);
                PatchTriangle(s, e, c, b); PatchTriangle(s, e, d, c);
                return true;
            }
            return false;
        }

        private static bool PatchRing(ShellData s, List<int> ring, List<ShellData> sheets)
        {
            var v = s.Coords;
            double[] n = RingNormal(ring, v);
            double size = Length(n);
            if (size < 1e-8) return false;
            n = Scale(n, 1 / size);
            var origin = v[ring[0]];
            var u = Sub(v[ring[1]], origin);
            u = Scale(u, 1 / Length(u));
            var w = Cross(n, u);
            var xy = new double[ring.Count * 2];
            double height = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                var p = Sub(v[ring[i]], origin);
                height = Math.Max(height, Math.Abs(Dot(n, p)));
                xy[i * 2] = Dot(u, p); xy[i * 2 + 1] = Dot(w, p);
            }
            if (height > 0.02 && (ring.Count > 6 || height > 1.0)) return false;
            var loop = new Loop();
            for (int i = 0; i < ring.Count; i++)
                loop.Edges.Add(new HalfEdge { A = ring[i], B = ring[(i + 1) % ring.Count] });
            if (PlanarLoopsCross(new List<Loop> { loop }, v, n)) return false;
            if (height > 0.02 && ring.Count == 6 && PatchFold(s, ring)) return true;
            var indices = Vendor.EarCut.EarCut.Calculate(xy);
            if (indices.Count != (ring.Count - 2) * 3) return false;
            if (height <= 0.01) ring = ExtendBore(s, ring, n, sheets);
            for (int i = 0; i < indices.Count; i += 3)
            {
                int a = ring[indices[i]], b = ring[indices[i + 1]], c = ring[indices[i + 2]];
                if (Dot(Cross(Sub(v[b], v[a]), Sub(v[c], v[a])), n) <= 1e-9) return false;
                PatchTriangle(s, c, b, a);
            }
            return true;
        }
    }
}
