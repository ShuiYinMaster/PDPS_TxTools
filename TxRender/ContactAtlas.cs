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
        private sealed class ContactSite
        {
            internal int A,B,Frame,LastFrame,Hits,Peak,Occurrences;
            internal int[] Faces;
            internal double? Start,End;
            internal bool Estimated,Approximate;
            internal Point3D Point;
            internal Rect3D Bounds;
            internal Matrix3D PoseA,PoseB;

            internal object Shot()
            {
                double[] Pose(Matrix3D m) => new[] { m.M11,m.M12,m.M13,m.M21,m.M22,m.M23,m.M31,m.M32,m.M33,m.OffsetX,m.OffsetY,m.OffsetZ };
                return new { a=A,b=B,ma=Pose(PoseA),mb=Pose(PoseB),faces=Faces,
                    point=new[]{Point.X,Point.Y,Point.Z},span=((Vector3D)Bounds.Size).Length };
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

        private static IEnumerable<ContactSite> Regions(SurfaceMesh.ContactPair pair,SurfaceMesh[] meshes,Sample row,CancellationToken token)
        {
            int a=pair.First,b=pair.Second,n=pair.Triangles.Count;
            var parents=Enumerable.Range(0,n).ToArray();
            var positions=new Point3D[n];
            var bounds=new Rect3D[n];
            var uncertain=new bool[n];
            int Root(int i)
            {
                while(parents[i]!=i) { parents[i]=parents[parents[i]]; i=parents[i]; }
                return i;
            }
            var vertices=new Dictionary<(long,long,long),int>();
            var left=new Point3D[3];var right=new Point3D[3];
            var points=new List<Point3D>(12);
            for(int i=0;i<n;i++)
            {
                token.ThrowIfCancellationRequested();
                var f=pair.Triangles[i];
                for(int k=0;k<3;k++)
                {
                    left[k]=row.Poses[a].Transform(meshes[a].Points[meshes[a].Indices[3*f.A+k]]);
                    right[k]=row.Poses[b].Transform(meshes[b].Points[meshes[b].Indices[3*f.B+k]]);
                }
                points.Clear();
                Clip(left,right,points);Clip(right,left,points);
                if(points.Count==0)
                {
                    uncertain[i]=true;
                    var box=Rect3D.Empty;var other=Rect3D.Empty;
                    foreach(var p in left)box.Union(p);
                    foreach(var p in right)other.Union(p);
                    box.Intersect(other);
                    points.Add(box.IsEmpty ? left[0] : box.Location+(Vector3D)box.Size*.5);
                }
                bounds[i]=Rect3D.Empty;
                var sum=new Vector3D();
                foreach(var p in points)
                {
                    sum+=(Vector3D)p;
                    bounds[i].Union(p);
                    var key=((long)Math.Round(p.X*1000),(long)Math.Round(p.Y*1000),(long)Math.Round(p.Z*1000));
                    if(vertices.TryGetValue(key,out int other)) parents[Root(i)]=Root(other);
                    else vertices[key]=i;
                }
                positions[i]=(Point3D)(sum/points.Count);
            }
            foreach(var region in Enumerable.Range(0,n).GroupBy(Root))
            {
                var box=Rect3D.Empty;
                var faces=new HashSet<int>();
                foreach(int i in region)
                {
                    box.Union(bounds[i]);
                    faces.Add(meshes[a].FirstFace+pair.Triangles[i].A);
                    faces.Add(meshes[b].FirstFace+pair.Triangles[i].B);
                }
                var mid=box.Location+(Vector3D)box.Size*.5;
                int nearest=region.OrderBy(i=>(positions[i]-mid).LengthSquared).First();
                yield return new ContactSite { A=a,B=b,Frame=row.Id,LastFrame=row.Id,Start=row.Seconds,End=row.Seconds,
                    Point=positions[nearest],Bounds=box,Approximate=uncertain[nearest],Estimated=row.Estimated,
                    PoseA=row.Poses[a],PoseB=row.Poses[b],Faces=faces.OrderBy(x=>x).ToArray(),
                    Hits=region.Count(),Peak=region.Count(),Occurrences=1 };
            }
        }

        private static List<ContactSite> FindSites(Sample[] samples,Matrix3D[] basis,SurfaceMesh[] meshes,
            SurfaceMesh.ContactScope filter,CancellationToken token)
        {
            var sites=new List<ContactSite>();
            var previous=new List<ContactSite>();
            foreach(var mark in samples)
            {
                token.ThrowIfCancellationRequested();
                if(mark.Break || mark.Pairs==0) previous.Clear();
                if(mark.Pairs==0)continue;
                var row=mark.Restore(basis);
                var pairs=new List<SurfaceMesh.ContactPair>();
                SurfaceMesh.Contacts(meshes,row.Poses,token,pairs,scope:filter,trace:true);
                var active=new List<ContactSite>();
                foreach(var pair in pairs.OrderBy(p=>p.First).ThenBy(p=>p.Second))
                    foreach(var site in Regions(pair,meshes,row,token))
                    {
                        // Keep separated regions of the same two bodies distinct, even in one frame.
                        var old=previous.Where(x=>x.A==site.A && x.B==site.B &&
                            (x.Bounds.IntersectsWith(site.Bounds) || (x.Point-site.Point).Length<=.1))
                            .OrderBy(x=>(x.Point-site.Point).LengthSquared).FirstOrDefault();
                        if(old==null) { sites.Add(site);active.Add(site); }
                        else
                        {
                            previous.Remove(old);
                            old.End=site.End;old.LastFrame=site.Frame;old.Occurrences++;
                            old.Peak=Math.Max(old.Peak,site.Hits);
                            active.Add(old);
                        }
                    }
                previous=active;
            }
            return sites;
        }

        private static string Seconds(double? t)=> t.HasValue ? t.Value.ToString("F6")+" s" : "时间不可用";

        private void WriteOverview(TextWriter file,List<ContactSite> sites,Sample[] samples,string image,
            SurfaceMesh.ContactScope filter,PsScene.Body[] bodies,int toolErrors)
        {
            file.Write(@"<!doctype html><html lang='zh-CN'><meta charset='utf-8'><title>TxRender · 连续干涉报告</title>
<style>body{max-width:1150px;margin:32px auto;padding:0 22px;color:#162e41;font:15px/1.7 'Microsoft YaHei',sans-serif}
h1{border-bottom:3px solid #228979}img{width:100%;border-radius:6px}nav{display:flex;gap:10px;flex-wrap:wrap}
a{color:#006865}section{border-top:1px solid #aac3cc;margin:28px 0;break-inside:avoid}b{color:#a33126}
details{overflow-wrap:anywhere}@media print{section{break-before:page}nav{display:none}}</style><body id='top'>");
            file.Write("<h1>连续干涉报告 · "+sites.Count+" 处</h1><p>"+WebUtility.HtmlEncode(filter.Label)+" · "+
                Seconds(samples.First().Seconds)+" 至 "+Seconds(samples.Last().Seconds)+" · "+samples.Length+" 帧 · 隐藏 "+
                filter.HiddenCount+" 件 · PS 工具免检 "+bodies.Count(m=>m.excluded)+" 件</p>");
            file.Write("<p>未确认区间 "+samples.Count(s=>s.Incomplete)+" 段 · 分段起点 "+samples.Count(s=>s.Break)+
                " 个 · 未执行区间检查 "+samples.Count(s=>s.Discrete)+" 帧 · 免检定义读取失败 "+toolErrors+" 把</p>");
            file.Write("<p>总图采用导出时的可见模型，标号按历史首次命中排序，指向各时刻的世界位置。相邻帧同一对对象的区域包围盒重叠或代表点距离不超过 0.1 mm 时合并，分离后再次接触另行编号。时间为首末命中，插值轨迹可能偏离实际运动。未计算穿透深度。</p>");
            file.Write("<img alt='编号总图' src='data:image/png;base64,"+image+"'><nav>");
            for(int i=0;i<sites.Count;i++)file.Write("<a href='#p"+(i+1)+"'>#"+(i+1)+" · "+Seconds(sites[i].Start)+"</a>");
            file.Write("</nav>");
        }

        private static void WriteDetail(TextWriter file,ContactSite site,int number,string image,
            PsScene.Body[] bodies,PsScene.Branch[] tree)
        {
            file.Write("<section id='p"+number+"'><h2>#"+number+"　"+Seconds(site.Start)+" — "+Seconds(site.End)+
                " · "+(site.Estimated?"插值接触":"PS 采样")+"</h2>");
            foreach(int i in new[]{site.A,site.B})
            {
                var m=bodies[i];
                var nodes=new Stack<string>();
                for(int parent=m.parent;parent>=0;parent=tree[parent].parent) nodes.Push(tree[parent].name);
                string path=m.kind+" · "+string.Join(" / ",nodes)+" / "+m.name+" · PS ID "+m.id;
                var faces=site.Faces.Where(f=>f>=m.first && f<m.first+m.count).Select(f=>f-m.first+1).ToArray();
                file.Write("<details><summary>"+(i==site.A?"A":"B")+"　"+WebUtility.HtmlEncode(path)+" · "+faces.Length+
                    " 面</summary>首次命中局部面号 "+string.Join(", ",faces)+"</details>");
            }
            var p=site.Point;
            file.Write($"<p>世界坐标{(site.Approximate?"（估算）":"")} · X {p.X:F3}　Y {p.Y:F3}　Z {p.Z:F3} mm · 历史帧 {site.Frame}–{site.LastFrame} · 命中 {site.Occurrences} 帧 · 三角面对 {site.Hits}，峰值 {site.Peak}</p>");
            file.Write("<img alt='干涉位置 "+number+"' src='data:image/png;base64,"+image+"'><a href='#top'>返回总图</a></section>");
        }
    }
}
