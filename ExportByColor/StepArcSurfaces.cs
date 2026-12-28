using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TxTools.ExportByColor
{
    public static partial class StepLineFaceEncoder
    {
        // A complete free-standing ring can have different sampling on its two
        // rims. Group by axial interval, then require two simple, one-turn loops.
        private sealed class RingSection
        {
            public double[] Center, Axis;
            public double Radius;
        }

        private static RingSection FitSection(List<int> ring, List<double[]> v)
        {
            if (ring.Count < 8) return null;
            var n = RingNormal(ring, v);
            double size = Length(n);
            if (size < 1e-6) return null;
            n = Scale(n, 1 / size);
            var origin = new double[3];
            foreach (int id in ring)
                for (int k = 0; k < 3; k++) origin[k] += v[id][k] / ring.Count;
            var u = Ortho(n); var w = Cross(n, u);
            double xx = 0, xy = 0, yy = 0, xr = 0, yr = 0;
            foreach (int id in ring)
            {
                var p = Sub(v[id], origin);
                if (Math.Abs(Dot(p, n)) > 0.005) return null;
                double x = Dot(p, u), y = Dot(p, w), rr = x * x + y * y;
                xx += x * x; xy += x * y; yy += y * y; xr += x * rr; yr += y * rr;
            }
            double det = 2 * (xx * yy - xy * xy);
            if (det < 1e-9) return null;
            for (int k = 0; k < 3; k++) origin[k] += (u[k] * (xr * yy - yr * xy) + w[k] * (yr * xx - xr * xy)) / det;
            double radius = 0;
            foreach (int id in ring) radius += Length(Sub(v[id], origin)) / ring.Count;
            double sweep = 0;
            var prev = Sub(v[ring[ring.Count - 1]], origin);
            foreach (int id in ring)
            {
                var p = Sub(v[id], origin);
                if (Math.Abs(Length(p) - radius) > 0.005) return null;
                double angle = Math.Atan2(Dot(Cross(prev, p), n), Dot(prev, p));
                if (angle <= 0 || radius * (1 - Math.Cos(angle / 2)) > 0.2) return null;
                sweep += angle;
                prev = p;
            }
            if (Math.Abs(sweep - 2 * Math.PI) > 0.001) return null;
            return new RingSection { Center = origin, Axis = n, Radius = radius };
        }

        // A fan of flat slivers may fill the space between two samplings
        // of the same rim. Absorb it only if the two directed rims and all
        // fan edges cancel, and every chord stays within the deviation budget.
        private static List<int[]> RimFan(List<int> a, List<int> b, ShellData sheet, CircleSpec circle)
        {
            var nodes = new HashSet<int>(a);
            nodes.UnionWith(b);
            var boundary = new HashSet<long>(CylinderEdgeComparer.Instance);
            bool Add(int x, int y)
            {
                return boundary.Remove(DirectedKey(y, x)) || boundary.Add(DirectedKey(x, y));
            }
            foreach (var ring in new[] { a, b })
                for (int j = 0; j < ring.Count; j++)
                    if (!Add(ring[j], ring[(j + 1) % ring.Count])) return null;
            var fan = new List<int[]>();
            foreach (var t in sheet.Triangles)
            {
                if (!nodes.Contains(t[0]) || !nodes.Contains(t[1]) || !nodes.Contains(t[2])) continue;
                for (int j = 0; j < 3; j++)
                {
                    int x = t[j], y = t[(j + 1) % 3];
                    if (!Add(x, y)) return null;
                    var half = Scale(Sub(sheet.Coords[y], sheet.Coords[x]), 0.5);
                    var mid = Sub(Sub(sheet.Coords[y], half), circle.Center);
                    if (Length(mid) < circle.Radius - 0.18) return null;
                }
                fan.Add(t);
            }
            return fan.Count > 0 && boundary.Count == 0 ? fan : null;
        }

        private static void StitchRoundBands(StepText writer, ShellData sheet, RingSection seed,
            Dictionary<long, List<int[]>> bands, HashSet<int[]> covered, List<int> ids,
            StepLineFaceResult result, CancellationToken token)
        {
            if (bands.Count < 2) return;
            var v = sheet.Coords;
            var axis = seed.Axis;
            var radial = Ortho(axis);
            var local = new ShellData { Coords = new List<double[]>() };
            var circles = new Dictionary<long, CircleSpec>(CylinderEdgeComparer.Instance);
            var rims = new Dictionary<int, HashSet<long>>();
            var outlines = new List<List<int>>();
            var domains = new List<Domain>();
            var used = new List<List<int[]>>();
            var fans = new Dictionary<int, List<int[]>>();
            var uses = new Dictionary<int, int>();
            foreach (var band in bands.Values)
            {
                token.ThrowIfCancellationRequested();
                var ends = OpenRings(band);
                if (ends == null || ends.Count != 2 || ends[0].Count + ends[1].Count != band.Count) continue;
                var a = RimIndex(ends[0]);
                var b = RimIndex(ends[1]);
                if (a < 0 || b < 0 || a == b) continue;
                var ca = circles[UndirectedKey(a, a) | CircleKeyBit];
                var cb = circles[UndirectedKey(b, b) | CircleKeyBit];
                double h = Dot(Sub(cb.Center, ca.Center), axis);
                double dr = cb.Radius - ca.Radius;
                if (Math.Abs(h) < 0.02 || Math.Abs(dr) > Math.Abs(h) * 6) continue;
                int sign = Dot(RingNormal(ends[0], v), axis) > 0 ? 1 : -1;
                if (Dot(RingNormal(ends[1], v), axis) * sign >= 0) continue;
                var d = new Domain { SameSense = h * sign > 0, RefDirection = radial };
                if (Math.Abs(dr) < 1e-9)
                {
                    d.IsCylinder = true;
                    d.Cylinder = new ResolvedCylinder { Axis = axis, Origin = h > 0 ? ca.Center : cb.Center,
                        Height = Math.Abs(h), Radius = ca.Radius };
                }
                else
                {
                    d.IsCone = true;
                    d.Cone = new ConeSpec { Origin = dr > 0 ? ca.Center : cb.Center, Radius = Math.Min(ca.Radius, cb.Radius),
                        Axis = h * dr > 0 ? axis : Scale(axis, -1), Ref = radial, SameSense = d.SameSense,
                        SemiAngle = Math.Atan2(Math.Abs(dr), Math.Abs(h)) };
                }
                var loop = new Loop { IsOuter = true };
                loop.Edges.Add(new HalfEdge { A = a, B = a, CircleDir = sign });
                loop.Edges.Add(new HalfEdge { A = a, B = b });
                loop.Edges.Add(new HalfEdge { A = b, B = b, CircleDir = -sign });
                loop.Edges.Add(new HalfEdge { A = b, B = a });
                d.Loops.Add(loop);
                domains.Add(d);
                used.Add(band);
                foreach (int id in new[] { a, b })
                    uses[id] = uses.ContainsKey(id) ? uses[id] + 1 : 1;
            }
            if (domains.Count < 2 || uses.Count >= domains.Count * 2) return;
            foreach (var pair in fans)
                if (!uses.ContainsKey(pair.Key) || uses[pair.Key] != 2) return;
            var precise = new StepLineFaceOptions { CoordinateDecimals = 10, DirectionDecimals = 12 };
            int checkpoint = writer.Count;
            try { WriteDomains(writer, null, precise, result, null, null, local, null, domains, circles, null, ids); }
            catch (InvalidDataException) { writer.Rollback(checkpoint); return; }
            foreach (var band in used) covered.UnionWith(band);
            foreach (var fan in fans.Values) covered.UnionWith(fan);

            int RimIndex(List<int> ring)
            {
                var section = FitSection(ring, v);
                if (section == null) return -1;
                var edges = new HashSet<long>(CylinderEdgeComparer.Instance);
                for (int j = 0; j < ring.Count; j++) edges.Add(UndirectedKey(ring[j], ring[(j + 1) % ring.Count]));
                foreach (var pair in rims) if (pair.Value.SetEquals(edges)) return pair.Key;
                double z = Dot(Sub(section.Center, seed.Center), axis);
                var center = Sub(seed.Center, Scale(axis, -z));
                double radius = section.Radius;
                foreach (var circle in circles.Values)
                    if (Math.Abs(circle.Radius - radius) < 0.002) { radius = circle.Radius; break; }
                foreach (int vertex in ring)
                {
                    var delta = Sub(v[vertex], center);
                    if (Math.Abs(Dot(delta, axis)) > 0.005 || Math.Abs(Length(delta) - radius) > 0.005) return -1;
                }
                for (int k = 0; k < outlines.Count; k++)
                {
                    var other = circles[UndirectedKey(k, k) | CircleKeyBit];
                    if (fans.ContainsKey(k) || Math.Abs(other.Radius - radius) > 0.002 ||
                        Length(Sub(other.Center, center)) > 0.002) continue;
                    var fan = RimFan(outlines[k], ring, sheet, other);
                    if (fan == null) continue;
                    fans.Add(k, fan);
                    return k;
                }
                int id = local.Coords.Count;
                outlines.Add(ring);
                local.Coords.Add(Sub(center, Scale(radial, -radius)));
                rims.Add(id, edges);
                circles.Add(UndirectedKey(id, id) | CircleKeyBit, new CircleSpec { Center = center,
                    Axis = axis, Radius = radius, Ref = radial, StartVertex = id, EndVertex = id });
                return id;
            }
        }

        private static ShellData WriteRoundSheets(StepText writer, ShellData sheet, StepLineFaceOptions options,
            List<int> ids, StepLineFaceResult result, CancellationToken token)
        {
            if (sheet.Triangles.Count < 16) return sheet;
            var v = sheet.Coords;
            var rings = OpenRings(sheet.Triangles);
            if (rings == null) return sheet;
            RingSection seed = null;
            foreach (var loop in rings)
            {
                var section = FitSection(loop, v);
                if (section != null && (seed == null || section.Radius > seed.Radius)) seed = section;
            }
            if (seed == null) return sheet;
            var levels = new List<double>();
            var index = new Dictionary<int, int>();
            var bands = new Dictionary<long, List<int[]>>(CylinderEdgeComparer.Instance);
            foreach (var t in sheet.Triangles)
            {
                token.ThrowIfCancellationRequested();
                foreach (int id in t)
                {
                    if (index.ContainsKey(id)) continue;
                    double z = Dot(Sub(v[id], seed.Center), seed.Axis);
                    int j = levels.FindIndex(h => Math.Abs(h - z) < 0.006);
                    if (j < 0)
                    {
                        if (levels.Count >= 64) return sheet;
                        j = levels.Count; levels.Add(z);
                    }
                    index[id] = j;
                }
                int a = index[t[0]], b = index[t[1]], c = index[t[2]];
                if (a == b && b == c) continue;
                if (a == b) b = c;
                else if (a != c && b != c) continue;
                long key = UndirectedKey(a, b);
                List<int[]> list;
                if (!bands.TryGetValue(key, out list)) bands[key] = list = new List<int[]>();
                list.Add(t);
            }
            var covered = new HashSet<int[]>();
            StitchRoundBands(writer, sheet, seed, bands, covered, ids, result, token);
            foreach (var band in bands.Values)
            {
                if (covered.Contains(band[0])) continue;
                var ends = OpenRings(band);
                if (ends == null || ends.Count != 2 || ends[0].Count + ends[1].Count != band.Count) continue;
                var a = FitSection(ends[0], v);
                var b = FitSection(ends[1], v);
                if (a == null || b == null || Dot(a.Axis, b.Axis) > -0.99995) continue;
                if (a.Radius > b.Radius) { var swap = a; a = b; b = swap; }
                var axis = Sub(b.Center, a.Center);
                double h = Length(axis), dr = b.Radius - a.Radius;
                if (h < 0.02 || dr > h * 6) continue;
                axis = Scale(axis, 1 / h);
                if (Math.Abs(Dot(a.Axis, axis)) < 0.99998 || Math.Abs(Dot(b.Axis, axis)) < 0.99998 ||
                    Length(Cross(a.Axis, axis)) * a.Radius > 0.005 || Length(Cross(b.Axis, axis)) * b.Radius > 0.005)
                {
                    // Short chamfers amplify float rounding when the axis is derived
                    // from two centres. Use the fitted rim normals and bound the
                    // displacement of BOTH circles, including the shifted centre.
                    var common = Sub(a.Axis, b.Axis);
                    common = Scale(common, (Dot(common, axis) < 0 ? -1 : 1) / Length(common));
                    double drift = Length(Cross(common, axis)) * h;
                    if (drift + Math.Max(Length(Cross(common, a.Axis)) * a.Radius,
                        Length(Cross(common, b.Axis)) * b.Radius) > 0.005) continue;
                    h *= Dot(common, axis);
                    if (h < 0.02 || dr > h * 6) continue;
                    axis = common;
                    b.Center = Sub(a.Center, Scale(axis, -h));
                }
                var radial = Ortho(axis);
                bool cylinder = dr < 0.005;
                if (cylinder) a.Radius = b.Radius = (a.Radius + b.Radius) / 2;
                int sign = Dot(a.Axis, axis) > 0 ? 1 : -1;
                var domain = new Domain { IsCylinder = cylinder, IsCone = !cylinder, SameSense = sign > 0, RefDirection = radial };
                if (cylinder) domain.Cylinder = new ResolvedCylinder { Origin = a.Center, Axis = axis, Height = h, Radius = a.Radius };
                else domain.Cone = new ConeSpec { Origin = a.Center, Axis = axis, Ref = radial, Radius = a.Radius, SemiAngle = Math.Atan2(dr, h), SameSense = sign > 0 };
                var trim = new Loop { IsOuter = true };
                trim.Edges.Add(new HalfEdge { A = 0, B = 0, CircleDir = sign });
                trim.Edges.Add(new HalfEdge { A = 0, B = 1 });
                trim.Edges.Add(new HalfEdge { A = 1, B = 1, CircleDir = -sign });
                trim.Edges.Add(new HalfEdge { A = 1, B = 0 });
                domain.Loops.Add(trim);
                var circles = new Dictionary<long, CircleSpec>(CylinderEdgeComparer.Instance);
                var local = new ShellData { Coords = new List<double[]>() };
                foreach (var end in new[] { a, b })
                {
                    int id = local.Coords.Count;
                    local.Coords.Add(Sub(end.Center, Scale(radial, -end.Radius)));
                    circles.Add(UndirectedKey(id, id) | CircleKeyBit, new CircleSpec
                    {
                        Center = end.Center,
                        Axis = axis,
                        Radius = end.Radius,
                        Ref = radial,
                        StartVertex = id,
                        EndVertex = id
                    });
                }
                int checkpoint = writer.Count;
                // Small cones at large world coordinates need the seam vertices
                // and circle placement to agree within the reader's angular tolerance.
                var precise = new StepLineFaceOptions
                {
                    CoordinateDecimals = Math.Max(options.CoordinateDecimals, 10),
                    DirectionDecimals = Math.Max(options.DirectionDecimals, 12)
                };
                try { WriteDomains(writer, null, precise, result, null, null, local, null, new List<Domain> { domain }, circles, null, ids); }
                catch (InvalidDataException) { writer.Rollback(checkpoint); continue; }
                covered.UnionWith(band);
            }
            if (covered.Count == 0) return sheet;
            return new ShellData { Coords = v, Triangles = sheet.Triangles.FindAll(t => !covered.Contains(t)) };
        }

        // One planar sheet can contain many cutouts. Project its boundary only
        // when all triangles agree with the plane and every inner loop survives.
        private static bool WritePerforatedSheet(StepText writer, List<int[]> group, List<double[]> v,
            StepLineFaceOptions options, List<int> ids, StepLineFaceResult result)
        {
            var rings = OpenRings(group);
            if (rings == null || rings.Count < 2) return false;
            var unique = new HashSet<int>();
            foreach (var ring in rings)
                foreach (int id in ring) if (!unique.Add(id)) return false;
            double[] normal, origin;
            double residual;
            FitPlane(new List<int>(unique), v, TriangleNormal(v, group[0]), out normal, out origin, out residual);
            if (residual > 0.002) return false;
            double area = 0;
            foreach (var t in group)
            {
                var n = TriangleNormal(v, t);
                if (Dot(n, normal) <= 0.999 * Length(n)) return false;
                area += Dot(n, normal);
                foreach (int id in t)
                    if (Math.Abs(Dot(Sub(v[id], origin), normal)) > 0.002) return false;
            }
            var face = new Domain { Origin = origin, Normal = normal };
            int outer = 0;
            foreach (var ring in rings)
            {
                double signed = Dot(RingNormal(ring, v), normal);
                if (Math.Abs(signed) < 1e-7) return false;
                var loop = new Loop { IsOuter = signed > 0 };
                area -= signed;
                for (int i = 0; i < ring.Count; i++)
                    loop.Edges.Add(new HalfEdge { A = ring[i], B = ring[(i + 1) % ring.Count] });
                if (loop.IsOuter) { outer++; face.Loops.Insert(0, loop); }
                else face.Loops.Add(loop);
            }
            if (outer != 1 || Math.Abs(area) > 1e-5 || PlanarLoopsCross(face.Loops, v, normal)) return false;
            var local = new ShellData { Coords = new List<double[]>(v) };
            foreach (int id in unique)
                local.Coords[id] = Sub(v[id], Scale(normal, Dot(Sub(v[id], origin), normal)));
            int checkpoint = writer.Count;
            try
            {
                WriteDomains(writer, null, options, result, null, null, local, null, new List<Domain> { face },
                    new Dictionary<long, CircleSpec>(CylinderEdgeComparer.Instance), null, ids);
                return true;
            }
            catch (InvalidDataException) { writer.Rollback(checkpoint); return false; }
        }

        private static void WriteSheetBands(StepText writer, ShellData sheet, List<List<int[]>> groups,
            StepLineFaceOptions options, List<int> ids, StepLineFaceResult result, CancellationToken token)
        {
            groups.RemoveAll(g => g.Count >= 6 && WritePerforatedSheet(writer, g, sheet.Coords, options, ids, result));
            var candidates = new List<Domain>();
            var circles = new Dictionary<long, CircleSpec>(CylinderEdgeComparer.Instance);
            for (int i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                if (group.Count != 2) continue;
                var rings = OpenRings(group);
                if (rings == null || rings.Count != 1 || rings[0].Count != 4) continue;
                var ring = rings[0];
                var domain = new Domain();
                var loop = new Loop { IsOuter = true };
                for (int j = 0; j < 4; j++) loop.Edges.Add(new HalfEdge { A = ring[j], B = ring[(j + 1) % 4] });
                domain.Loops.Add(loop);
                domain.Faces.Add(i);
                candidates.Add(domain);
            }
            if (candidates.Count < 4 || PromoteArcBands(candidates, sheet.Coords, circles, token, true) == 0) return;
            candidates.RemoveAll(d => !d.IsCylinder);
            int checkpoint = writer.Count;
            try
            {
                WriteDomains(writer, null, options, result, null, null, sheet, null, candidates, circles, null, ids);
            }
            catch (InvalidDataException)
            {
                writer.Rollback(checkpoint);
                return;
            }
            var merged = new HashSet<int>();
            foreach (var d in candidates) merged.UnionWith(d.Faces);
            for (int i = groups.Count - 1; i >= 0; i--) if (merged.Contains(i)) groups.RemoveAt(i);
        }

        // A partial cylinder has two open rims and two real end edges. It must
        // never be routed through the full-circle seam builder.
        private sealed class StripPanel
        {
            public Domain Wall;
            public StripPanel Lip;
            public Loop Lower, Upper;
            public int A, B, C, D;
        }

        private sealed class ArcBand
        {
            public List<StripPanel> Panels;
            public double[] Axis, Center;
            public double Height, Radius;
            public int Sense;
        }

        private static int PromoteArcBands(List<Domain> domains, List<double[]> v,
            Dictionary<long, CircleSpec> circles, CancellationToken token, bool open)
        {
            var owners = new Dictionary<long, Loop>(CylinderEdgeComparer.Instance);
            var planes = new Dictionary<Loop, Domain>();
            foreach (var face in domains)
            {
                if (face.Consumed) continue;
                foreach (var loop in face.Loops)
                {
                    planes[loop] = face;
                    foreach (var e in loop.Edges)
                    {
                        if (e.CircleDir != 0) continue;
                        long key = DirectedKey(e.A, e.B);
                        if (owners.ContainsKey(key)) return 0;
                        owners[key] = loop;
                    }
                }
            }
            var panels = new Dictionary<long, StripPanel>(CylinderEdgeComparer.Instance);
            foreach (var face in domains)
            {
                if (face.Consumed || face.IsCylinder || face.IsCone || face.Loops.Count != 1) continue;
                var edges = face.Loops[0].Edges;
                if (edges.Count != 4 || edges.Exists(e => e.CircleDir != 0)) continue;
                for (int k = 0; k < 4; k++)
                {
                    int a = edges[k].A, b = edges[k].B, c = edges[(k + 2) % 4].A, d = edges[(k + 2) % 4].B;
                    var h = Sub(v[d], v[a]);
                    double length = Length(h);
                    if (length < 0.01 || Length(Sub(Sub(v[c], v[b]), h)) > Math.Min(0.01, length * 0.01)) continue;
                    if (Math.Abs(Dot(Sub(v[b], v[a]), h)) > length * 0.01) continue;
                    Loop lower, upper;
                    StripPanel lip = null;
                    owners.TryGetValue(DirectedKey(b, a), out lower);
                    owners.TryGetValue(DirectedKey(d, c), out upper);
                    if (open)
                    {
                        if (lower != null || upper != null) continue;
                    }
                    else
                    {
                        if (lower == null || upper == null || lower == upper) continue;
                        if (!IsArcCap(planes[lower], h, length)) continue;
                        if (!IsArcCap(planes[upper], h, length))
                        {
                            var strip = planes[upper];
                            if (strip.IsCylinder || strip.IsCone || strip.Loops.Count != 1 || upper.Edges.Count != 4 ||
                                upper.Edges.Exists(e => e.CircleDir != 0)) continue;
                            int j = upper.Edges.FindIndex(e => e.A == d && e.B == c);
                            if (j < 0) continue;
                            var outer = upper.Edges[(j + 2) % 4];
                            if (!owners.TryGetValue(DirectedKey(outer.B, outer.A), out upper) ||
                                upper == lower || !IsArcCap(planes[upper], h, length)) continue;
                            lip = new StripPanel { Wall = strip, A = d, B = c, C = outer.A, D = outer.B };
                        }
                    }
                    panels[DirectedKey(a, d)] = new StripPanel { Wall = face, Lip = lip, Lower = lower, Upper = upper, A = a, B = b, C = c, D = d };
                }
            }

            var bands = new List<ArcBand>();
            foreach (var first in panels.Values)
            {
                token.ThrowIfCancellationRequested();
                var run = new List<StripPanel> { first };
                var p = first;
                while (run.Count < 128)
                {
                    StripPanel next;
                    if (!panels.TryGetValue(DirectedKey(p.B, p.C), out next) || next == first ||
                        next.Lower != first.Lower || next.Upper != first.Upper) break;
                    if ((p.Lip == null) != (next.Lip == null) || (p.Lip != null && p.Lip.C != next.Lip.D)) break;
                    var n1 = Sub(v[p.B], v[p.A]);
                    var n2 = Sub(v[next.B], v[next.A]);
                    double turn = Dot(n1, n2) / (Length(n1) * Length(n2));
                    if (!(turn > 0.64 && turn < 0.99999)) break;
                    run.Add(next);
                    p = next;
                }
                if (run.Count < 4) continue;
                for (int count = run.Count; count >= 4; count--)
                {
                    ArcBand arc = FitBand(run, count, v);
                    if (arc == null) continue;
                    bands.Add(arc);
                    break;
                }
            }
            bands.Sort((x, y) => y.Panels.Count.CompareTo(x.Panels.Count));
            int promoted = 0;
            var used = new HashSet<Domain>();
            foreach (var band in bands)
            {
                var run = band.Panels;
                if (run.Exists(p => used.Contains(p.Wall) || (p.Lip != null && used.Contains(p.Lip.Wall)))) continue;
                var first = run[0]; var last = run[run.Count - 1];
                if (run.Exists(p => p.Wall.Rgba != first.Wall.Rgba || p.Lip?.Wall.Rgba != first.Lip?.Wall.Rgba)) continue;
                if (!open && (planes[first.Lower].Consumed || planes[first.Upper].Consumed ||
                    planes[first.Lower].IsCylinder || planes[first.Upper].IsCylinder ||
                    planes[first.Lower].IsCone || planes[first.Upper].IsCone)) continue;
                long bottomKey = UndirectedKey(first.A, last.B) | CircleKeyBit;
                long topKey = UndirectedKey(last.C, first.D) | CircleKeyBit;
                if (circles.ContainsKey(bottomKey) || circles.ContainsKey(topKey) || bottomKey == topKey) continue;
                var bottom = new HalfEdge { A = first.A, B = last.B, CircleDir = band.Sense };
                var top = new HalfEdge { A = last.C, B = first.D, CircleDir = -band.Sense };
                var center2 = (double[])band.Center.Clone();
                for (int k = 0; k < 3; k++) center2[k] += band.Height * band.Axis[k];
                ConeSpec cone = null;
                CircleSpec outerCircle = null;
                HalfEdge outerArc = top;
                long outerKey = 0;
                if (first.Lip != null)
                {
                    outerArc = new HalfEdge { A = last.Lip.C, B = first.Lip.D, CircleDir = -band.Sense };
                    outerKey = EdgeLookupKey(outerArc);
                    if (circles.ContainsKey(outerKey) || outerKey == bottomKey || outerKey == topKey ||
                        !FitLip(band, center2, v, outerArc, out cone, out outerCircle)) continue;
                }
                if (!open)
                {
                    var lower = ReplaceChords(first.Lower, run, bottom, false);
                    var upper = ReplaceChords(first.Upper, cone == null ? run : run.ConvertAll(p => p.Lip), outerArc, true);
                    if (lower == null || upper == null) continue;
                    first.Lower.Edges.Clear(); first.Lower.Edges.AddRange(lower);
                    first.Upper.Edges.Clear(); first.Upper.Edges.AddRange(upper);
                    used.Add(planes[first.Lower]); used.Add(planes[first.Upper]);
                }
                if (cone != null)
                {
                    circles.Add(outerKey, outerCircle);
                    var lip = first.Lip.Wall;
                    foreach (var panel in run)
                    {
                        used.Add(panel.Lip.Wall);
                        if (panel == first) continue;
                        panel.Lip.Wall.Consumed = true;
                        lip.Faces.AddRange(panel.Lip.Wall.Faces);
                    }
                    lip.IsCone = true;
                    lip.Cone = cone;
                    var trim = new Loop { IsOuter = true };
                    trim.Edges.Add(new HalfEdge { A = top.B, B = top.A, CircleDir = -top.CircleDir });
                    trim.Edges.Add(new HalfEdge { A = top.A, B = outerArc.A });
                    trim.Edges.Add(outerArc);
                    trim.Edges.Add(new HalfEdge { A = outerArc.B, B = top.B });
                    lip.Loops.Clear(); lip.Loops.Add(trim);
                }
                circles.Add(bottomKey, BandCircle(bottom, band, band.Center, v));
                circles.Add(topKey, BandCircle(top, band, center2, v));
                var wall = first.Wall;
                foreach (var panel in run)
                {
                    used.Add(panel.Wall);
                    if (panel == first) continue;
                    panel.Wall.Consumed = true;
                    wall.Faces.AddRange(panel.Wall.Faces);
                }
                wall.IsCylinder = true;
                wall.SameSense = band.Sense > 0;
                wall.Cylinder = new ResolvedCylinder { Origin = band.Center, Axis = band.Axis, Height = band.Height, Radius = band.Radius };
                wall.RefDirection = circles[bottomKey].Ref;
                var loop = new Loop { IsOuter = true };
                loop.Edges.Add(bottom);
                loop.Edges.Add(new HalfEdge { A = last.B, B = last.C });
                loop.Edges.Add(top);
                loop.Edges.Add(new HalfEdge { A = first.D, B = first.A });
                wall.Loops.Clear(); wall.Loops.Add(loop);
                promoted++;
            }
            return promoted;
        }

        // A chamfer is promoted only if every generator lies in a radial plane
        // and its two circular boundaries have constant height and radius.
        private static bool FitLip(ArcBand band, double[] center, List<double[]> v, HalfEdge arc,
            out ConeSpec cone, out CircleSpec circle)
        {
            cone = null; circle = null;
            double h = Dot(Sub(v[arc.B], center), band.Axis);
            if (h < 0.01) return false;
            var end = (double[])center.Clone();
            for (int k = 0; k < 3; k++) end[k] += h * band.Axis[k];
            double radius = Length(Sub(v[arc.B], end));
            double delta = radius - band.Radius;
            if (radius < 0.01 || Math.Abs(delta) < 0.01 || Math.Abs(delta) > h * 5) return false;
            foreach (var panel in band.Panels)
            {
                var lip = panel.Lip;
                if (Length(Sub(Sub(v[lip.D], end), Scale(Sub(v[lip.A], center), radius / band.Radius))) > 0.005 ||
                    Length(Sub(Sub(v[lip.C], end), Scale(Sub(v[lip.B], center), radius / band.Radius))) > 0.005) return false;
            }
            circle = BandCircle(arc, band, end, v);
            circle.Radius = radius;
            cone = new ConeSpec
            {
                Origin = delta > 0 ? center : end,
                Axis = delta > 0 ? band.Axis : Scale(band.Axis, -1),
                Ref = circle.Ref,
                Radius = Math.Min(radius, band.Radius),
                SemiAngle = Math.Atan2(Math.Abs(delta), h),
                SameSense = band.Sense > 0
            };
            return true;
        }

        private static bool IsArcCap(Domain face, double[] axis, double length)
        {
            return !face.IsCylinder && !face.IsCone && face.Normal != null &&
                Math.Abs(Dot(face.Normal, axis)) > 0.9999 * length;
        }

        private static CircleSpec BandCircle(HalfEdge e, ArcBand band, double[] center, List<double[]> v)
        {
            int start = e.CircleDir > 0 ? e.A : e.B;
            var radial = Sub(v[start], center);
            return new CircleSpec
            {
                Center = center,
                Axis = band.Axis,
                Radius = band.Radius,
                Ref = Scale(radial, 1 / Length(radial)),
                StartVertex = start,
                EndVertex = start == e.A ? e.B : e.A
            };
        }

        private static List<HalfEdge> ReplaceChords(Loop cap, List<StripPanel> run, HalfEdge arc, bool upper)
        {
            var edges = cap.Edges;
            int start = edges.FindIndex(e => e.A == arc.B);
            if (start < 0 || edges.Count <= run.Count) return null;
            for (int k = 0; k < run.Count; k++)
            {
                var edge = edges[(start + k) % edges.Count];
                var panel = run[upper ? k : run.Count - 1 - k];
                if (edge.CircleDir != 0 || edge.A != (upper ? panel.D : panel.B) || edge.B != (upper ? panel.C : panel.A)) return null;
            }
            var result = new List<HalfEdge> { new HalfEdge { A = arc.B, B = arc.A, CircleDir = -arc.CircleDir } };
            for (int k = run.Count; k < edges.Count; k++) result.Add(edges[(start + k) % edges.Count]);
            return result;
        }

        private static ArcBand FitBand(List<StripPanel> run, int count, List<double[]> v)
        {
            var first = run[0];
            var p = v[first.A];
            var axis = Sub(v[first.D], p);
            double height = Length(axis);
            axis = Scale(axis, 1 / height);
            var x = Sub(v[run[count / 2].A], p);
            var y = Sub(v[run[count - 1].B], p);
            double det = 2 * Dot(axis, Cross(x, y));
            if (Math.Abs(det) < 1e-6) return null;
            var offset = Sub(Scale(Cross(y, axis), Dot(x, x) / det), Scale(Cross(x, axis), Dot(y, y) / det));
            double radius = Length(offset);
            if (!(radius > 0.01)) return null;
            var center = new[] { p[0] + offset[0], p[1] + offset[1], p[2] + offset[2] };
            double sweep = 0;
            for (int i = 0; i <= count; i++)
            {
                int id = i == count ? run[i - 1].B : run[i].A;
                int top = i == count ? run[i - 1].C : run[i].D;
                var a = Sub(v[id], center);
                var b = Sub(v[top], center);
                if (Math.Abs(Dot(a, axis)) > 0.005 || Math.Abs(Length(a) - radius) > 0.005 ||
                    Length(Sub(Sub(b, a), Scale(axis, height))) > 0.005) return null;
                if (i == 0) continue;
                var prev = Sub(v[run[i - 1].A], center);
                double angle = Math.Atan2(Dot(axis, Cross(prev, a)), Dot(prev, a));
                if (angle * sweep < 0 || radius * (1 - Math.Cos(angle / 2)) > 0.2) return null;
                sweep += angle;
            }
            if (Math.Abs(sweep) < 0.4 || Math.Abs(sweep) > Math.PI * 1.95) return null;
            return new ArcBand
            {
                Panels = run.GetRange(0, count),
                Center = center,
                Axis = axis,
                Height = height,
                Radius = radius,
                Sense = sweep > 0 ? 1 : -1
            };
        }
    }
}
