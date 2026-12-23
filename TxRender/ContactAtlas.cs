using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows.Media.Media3D;

namespace TxTools.TxRender
{
    internal sealed partial class RenderPanel
    {
        private sealed class ReportPart
        {
            internal string Resource, Name, Id, Path;
            internal readonly List<int> Members = new List<int>();
            internal int Index => Members[0];
        }

        // Branch indices identify occurrences within this scene, even for repeated names
        // and shared prototypes. A device without a part hierarchy must not collapse to one row.
        private static ReportPart[] IndexParts(PsScene.Body[] bodies, PsScene.Branch[] tree,
            SurfaceMesh.ContactScope filter)
        {
            var parts = new ReportPart[bodies.Length];
            var byNode = new Dictionary<int, ReportPart>();
            for (int i = 0; i < bodies.Length; i++)
            {
                var body = bodies[i];
                if (!filter.Includes(i) || body.excluded) continue;
                int node = body.parent;
                while (node >= 0 && !tree[node].IsPart) node = tree[node].parent;
                if (node < 0 || !byNode.TryGetValue(node, out var part))
                {
                    var path = new Stack<string>();
                    for (int p = node < 0 ? body.parent : node; p >= 0; p = tree[p].parent)
                        path.Push(tree[p].name);
                    string resource = path.Count > 0 ? path.Peek() : body.resource;
                    if (body.owner != body.root && (node < 0 || body.owner != tree[node].id))
                        resource += " / " + body.resource;
                    string fullPath = string.Join(" / ", path);
                    if (node < 0 && body.id != body.root) fullPath += " / " + body.name;
                    part = new ReportPart {
                        Resource = resource, Name = node < 0 ? body.name : tree[node].name,
                        Id = node < 0 ? body.id : tree[node].id, Path = fullPath
                    };
                    if (node >= 0) byNode.Add(node, part);
                }
                part.Members.Add(i);
                parts[i] = part;
            }
            return parts;
        }

        private sealed class HitRange
        {
            internal Sample First, Last;
            internal int Frames, Estimated;
        }

        private sealed class PartContact
        {
            internal ReportPart A, B;
            internal readonly List<HitRange> Ranges = new List<HitRange>();
            internal readonly HashSet<int> Bodies = new HashSet<int>();
            internal int Frames, LastIndex = -2;
            internal int GeometryA, GeometryB;
            internal int[] Faces;
            internal Point3D Point;
            internal bool Approximate;
            internal Sample First => Ranges[0].First;
            internal Sample Last => Ranges[Ranges.Count - 1].Last;

            internal void Record(Sample mark, int index)
            {
                if (mark.Break || LastIndex != index - 1) Ranges.Add(new HitRange { First = mark });
                var range = Ranges[Ranges.Count - 1];
                range.Last = mark;
                range.Frames++;
                if (mark.Estimated) range.Estimated++;
                LastIndex = index;
                Frames++;
            }

            internal object Shot(Matrix3D[] basis)
            {
                double[] Pose(Matrix3D m) => new[] { m.M11,m.M12,m.M13,m.M21,m.M22,m.M23,m.M31,m.M32,m.M33,m.OffsetX,m.OffsetY,m.OffsetZ };
                var poses = First.Restore(basis).Poses;
                var indices = new[] { GeometryA, GeometryB };
                return new { indices, poses = indices.Select(i => Pose(poses[i])).ToArray(), faces = Faces,
                    point = new[] { Point.X, Point.Y, Point.Z } };
            }
        }

        // Clip the three edges against the opposite plane and inward half-spaces.
        // Running both directions also covers coplanar containment.
        private static void Clip(Point3D[] a,Point3D[] b,List<Point3D> points)
        {
            const double eps=1e-6;
            var n=Vector3D.CrossProduct(b[1]-b[0],b[2]-b[0]);
            if (n.LengthSquared==0) return;
            n.Normalize();
            for(int i=0;i<3;i++)
            {
                var p=a[i]; var d=a[(i+1)%3]-p;
                double h=Vector3D.DotProduct(n,p-b[0]),v=Vector3D.DotProduct(n,d);
                double lo=0,hi=1;
                if (Math.Abs(v)<eps) { if (Math.Abs(h)>eps) continue; }
                else
                {
                    double t=-h/v;
                    if(t<0 || t>1)continue;
                    lo=hi=t;
                }
                for(int j=0;j<3 && lo<=hi;j++)
                {
                    var axis=Vector3D.CrossProduct(n,b[(j+1)%3]-b[j]);
                    axis.Normalize();
                    double u=Vector3D.DotProduct(axis,p-b[j])+eps;
                    double speed=Vector3D.DotProduct(axis,d);
                    if (speed>0) lo=Math.Max(lo,-u/speed);
                    else if (speed<0) hi=Math.Min(hi,-u/speed);
                    else if (u<0) lo=2;
                }
                if(lo>hi)continue;
                points.Add(p+lo*d);
                if(hi!=lo)points.Add(p+hi*d);
            }
        }

        // One actual intersecting triangle pair supplies the pin. Other contact patches
        // stay highlighted but never create additional report entries.
        private static Point3D Marker(SurfaceMesh.ContactPair pair, SurfaceMesh[] meshes, Matrix3D[] poses,
            out bool approximate)
        {
            Point3D[] Triangle(int i, int f)
            {
                var mesh = meshes[i];
                return Enumerable.Range(0, 3).Select(k => poses[i].Transform(mesh.Points[mesh.Indices[3*f+k]])).ToArray();
            }
            var left = Triangle(pair.First, pair.Witness.A);
            var right = Triangle(pair.Second, pair.Witness.B);
            var points = new List<Point3D>(12);
            Clip(left, right, points);
            Clip(right, left, points);
            approximate = points.Count == 0;
            if (approximate)
            {
                var box = Rect3D.Empty;
                var other = Rect3D.Empty;
                foreach (var p in left) box.Union(p);
                foreach (var p in right) other.Union(p);
                box.Intersect(other);
                return box.IsEmpty ? left[0] : box.Location + (Vector3D)box.Size * .5;
            }
            return new Point3D(points.Average(p => p.X), points.Average(p => p.Y), points.Average(p => p.Z));
        }

        private static List<PartContact> FindPartContacts(Sample[] samples, Matrix3D[] basis, SurfaceMesh[] meshes,
            SurfaceMesh.ContactScope filter, PsScene.Body[] bodies, PsScene.Branch[] tree, CancellationToken token)
        {
            var parts = IndexParts(bodies, tree, filter);
            var contacts = new List<PartContact>();
            var byPair = new Dictionary<(int, int), PartContact>();
            (int, int) Key(SurfaceMesh.ContactPair pair)
            {
                int a = parts[pair.First].Index, b = parts[pair.Second].Index;
                return a < b ? (a, b) : (b, a);
            }
            Matrix3D[] previous = null;
            SurfaceMesh.ContactPair[] prior = null;
            for (int index = 0; index < samples.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var mark = samples[index];
                if (mark.Pairs == 0) continue;
                var poses = mark.Restore(basis).Poses;
                var pairs = new List<SurfaceMesh.ContactPair>();
                SurfaceMesh.Contacts(meshes, poses, token, pairs, scope:filter, previous:previous, previousPairs:prior);
                previous = poses;
                prior = pairs.ToArray();
                foreach (var group in pairs.OrderBy(p => p.First).ThenBy(p => p.Second).GroupBy(Key))
                {
                    token.ThrowIfCancellationRequested();
                    if (!byPair.TryGetValue(group.Key, out var contact))
                    {
                        var first = group.OrderByDescending(p => p.Intersections).First();
                        contact = new PartContact {
                            A = parts[first.First], B = parts[first.Second],
                            GeometryA = first.First, GeometryB = first.Second,
                            Faces = first.Faces.OrderBy(f => f).ToArray()
                        };
                        contact.Point = Marker(first, meshes, poses, out contact.Approximate);
                        byPair.Add(group.Key, contact);
                        contacts.Add(contact);
                    }
                    contact.Record(mark, index);
                    foreach (var pair in group)
                    {
                        contact.Bodies.Add(pair.First);
                        contact.Bodies.Add(pair.Second);
                    }
                }
            }
            return contacts;
        }

        private static string Seconds(double? t) => t.HasValue ? t.Value.ToString("F6") + " s" : "时间不可用";
        private static string Html(string value) => WebUtility.HtmlEncode(value);
        private static string PartLabel(ReportPart part) =>
            "<span>" + Html(part.Resource) + "</span><strong>" + Html(part.Name) + "</strong> · PS ID " + Html(part.Id);

        private static void WriteOverview(TextWriter file, List<PartContact> contacts, Sample[] samples, string image,
            SurfaceMesh.ContactScope filter, PsScene.Body[] bodies, int toolErrors)
        {
            file.Write(@"<!doctype html><html lang='zh-CN'><meta charset='utf-8'><title>TxRender · 连续干涉报告</title>
<style>body{max-width:1150px;margin:32px auto;padding:0 22px;color:#162e41;font:15px/1.65 'Microsoft YaHei',sans-serif}
h1{border-bottom:3px solid #228979}img{width:100%;border-radius:6px}a{color:#006865}
table{width:100%;border-collapse:collapse;margin:16px 0}th,td{padding:9px 12px;border-bottom:1px solid #ccdbe3;text-align:left;vertical-align:top}
th{background:#18384a;color:white}tr:nth-child(even){background:#f3f7f8}td,details,h2{overflow-wrap:anywhere}
span{display:block;color:#516a78;font-size:13px}strong{color:#006865}summary{cursor:pointer}
section{border-top:1px solid #aac3cc;margin:28px 0}section:target h2{color:#006865}
@media print{section{break-before:page}tr,img{break-inside:avoid}th{color:#162e41}}</style><body id='top'>");
            file.Write("<h1>连续干涉报告 · " + contacts.Count + " 对零部件</h1><p>" + Html(filter.Label) + " · " +
                Seconds(samples.First().Seconds) + " 至 " + Seconds(samples.Last().Seconds) + " · " + samples.Length +
                " 帧 · 隐藏 " + filter.HiddenCount + " 个几何体 · PS 工具免检 " + bodies.Count(m => m.excluded) + " 个几何体</p>");
            file.Write("<p>未确认区间 " + samples.Count(s => s.Incomplete) + " 段 · 分段起点 " + samples.Count(s => s.Break) +
                " 个 · 未执行区间检查 " + samples.Count(s => s.Discrete) + " 帧 · 免检定义读取失败 " + toolErrors + " 把</p>");
            file.Write("<p>每对零部件只编号一次，按首次命中排序。多处接触和再次接触合并统计，命中段按连续命中帧划分。无独立零件节点时按几何实例列出。每张详情图只显示首次命中帧中相交三角面对最多的两个几何体。接触含共面，未计算穿透深度。插值轨迹可能偏离实际运动。</p>");
            file.Write("<table><thead><tr><th>编号</th><th>资源 / 零件 A</th><th>资源 / 零件 B</th><th>首次命中</th><th>命中段</th><th>命中帧</th></tr></thead><tbody>");
            for (int i = 0; i < contacts.Count; i++)
            {
                var c = contacts[i];
                file.Write($"<tr><td><a href='#p{i+1}'>#{i+1}</a></td><td>{PartLabel(c.A)}</td><td>{PartLabel(c.B)}</td>" +
                    $"<td>{Seconds(c.First.Seconds)}<span>帧 {c.First.Id} · {(c.First.Estimated ? "插值" : "采样")}</span></td>" +
                    $"<td>{c.Ranges.Count}</td><td>{c.Frames}</td></tr>");
            }
            file.Write("</tbody></table><p>总图仅显示历史命中几何体，位姿取自导出时刻。编号指向各对首次命中的世界位置。</p>");
            file.Write("<img alt='编号总图' src='data:image/png;base64," + image + "'>");
        }

        private static void WriteDetail(TextWriter file, PartContact c, int number, string image, PsScene.Body[] bodies)
        {
            file.Write($"<section id='p{number}'><h2>#{number}　{Html(c.A.Name)} × {Html(c.B.Name)}</h2>");
            for (int side = 0; side < 2; side++)
            {
                var part = side == 0 ? c.A : c.B;
                var hit = part.Members.Where(c.Bodies.Contains).Select(i => Html(bodies[i].name) + " · PS ID " + Html(bodies[i].id));
                file.Write("<details><summary>" + (side == 0 ? "A" : "B") + "　" + Html(part.Path) +
                    " · PS ID " + Html(part.Id) + "</summary>历史命中几何体　" + string.Join("、", hit) + "</details>");
            }
            file.Write($"<p>首次 {Seconds(c.First.Seconds)} · 末次 {Seconds(c.Last.Seconds)} · 共 {c.Ranges.Count} 段，{c.Frames} 帧</p>");
            file.Write("<details><summary>展开各段命中时间</summary><table><tr><th>历史帧</th><th>首次</th><th>末次</th><th>命中帧</th><th>其中插值帧</th></tr>");
            foreach (var r in c.Ranges)
                file.Write($"<tr><td>{r.First.Id}–{r.Last.Id}</td><td>{Seconds(r.First.Seconds)}</td><td>{Seconds(r.Last.Seconds)}</td><td>{r.Frames}</td><td>{r.Estimated}</td></tr>");
            var a = bodies[c.GeometryA];
            var b = bodies[c.GeometryB];
            file.Write($"</table></details><p>截图几何体　{Html(a.name)} · PS ID {Html(a.id)} × {Html(b.name)} · PS ID {Html(b.id)}</p>");
            var p = c.Point;
            file.Write($"<p>首次命中 · 帧 {c.First.Id} · {(c.First.Estimated ? "插值接触" : "PS 采样")} · " +
                $"代表点世界坐标{(c.Approximate ? "（估算）" : "")}　X {p.X:F3}　Y {p.Y:F3}　Z {p.Z:F3} mm</p>");
            file.Write("<img alt='首次命中的几何体对 " + number + "' src='data:image/png;base64," + image + "'><a href='#top'>返回清单</a></section>");
        }
    }
}
