using System;
using System.Threading;
using System.Collections.Generic;
using System.IO;

namespace TxTools.ExportByColor
{
    public static partial class CgrWriter
    {
        // This is tessellated topology, not a reconstruction of analytic CAD surfaces.
        // The A3 shell and face/edge records follow the user-accepted fresh_planar_box.
        private sealed class FeatureEdge95
        {
            internal int A,B;
            internal readonly List<int> Corners=new List<int>();
        }
        private sealed class FeatureBoundary95
        {
            internal int A,B,Face,TopologyA,TopologyB;
            internal int Other=-1;
            internal List<int> Polyline;
        }
        // Quantised position identity. Patches that were tessellated separately keep
        // duplicated boundary vertices, so the source topology never joins them; the
        // 0.01 mm grid stitches those seams back together.
        private readonly struct FeaturePosition95 : IEquatable<FeaturePosition95>
        {
            internal readonly int X,Y,Z;
            internal FeaturePosition95(float[] v)
            {
                X=(int)Math.Round(v[0]*100.0);
                Y=(int)Math.Round(v[1]*100.0);
                Z=(int)Math.Round(v[2]*100.0);
            }
            public bool Equals(FeaturePosition95 other){return X==other.X&&Y==other.Y&&Z==other.Z;}
            public override bool Equals(object obj){return obj is FeaturePosition95 other&&Equals(other);}
            public override int GetHashCode(){return (X*73856093)^(Y*19349663)^(Z*83492791);}
            internal static bool Less(FeaturePosition95 a,FeaturePosition95 b)
            {
                if(a.X!=b.X)return a.X<b.X;
                if(a.Y!=b.Y)return a.Y<b.Y;
                return a.Z<b.Z;
            }
        }

        private static void WeldFeatureVertices(ref List<float[]> vertices,ref List<Face> faces,CancellationToken cancellation=default)
        {
            var output=new List<float[]>();var result=new List<Face>(faces.Count);
            var maps=new Dictionary<int,Dictionary<Tuple<float,float,float>,int>>();
            foreach(var source in faces)
            {
                if((result.Count&1023)==0)cancellation.ThrowIfCancellationRequested();
                Dictionary<Tuple<float,float,float>,int> map;
                if(!maps.TryGetValue(source.Surface,out map))
                {map=new Dictionary<Tuple<float,float,float>,int>();maps.Add(source.Surface,map);}
                var face=source;face.Idx=new int[3];
                for(int k=0;k<3;k++)
                {
                    var v=vertices[source.Idx[k]];var key=Tuple.Create(v[0],v[1],v[2]);int index;
                    if(!map.TryGetValue(key,out index)){index=output.Count;map.Add(key,index);output.Add(v);}
                    face.Idx[k]=index;
                }
                result.Add(face);
            }
            vertices=output;faces=result;
        }

        private static void BuildLineFace95(List<float[]> vertices,List<Face> faces,string path,int faceLimit,Action<string> progress,bool smoothDomains,Dictionary<int,RoundHoleCgrMesh.Cylinder> cylinders=null,CancellationToken cancellation=default)
        {
            var streams = BuildLineFaceStreams95(vertices, faces, faceLimit, smoothDomains, cylinders, progress, cancellation);
            cancellation.ThrowIfCancellationRequested();
            WriteContainer(streams.Scene, streams.Picks, path, vertices);
        }

        internal static (byte[] Scene, byte[] Picks) BuildLineFaceStreams95(List<float[]> vertices, List<Face> faces,
            int faceLimit, bool smoothDomains, Dictionary<int, RoundHoleCgrMesh.Cylinder> cylinders,
            Action<string> progress, CancellationToken cancellation)
        {
            var groups=new Dictionary<Tuple<int,int>,List<Face>>();var order=new List<List<Face>>();
            int processed=0;
            foreach(var f in faces)
            {
                if((processed++&1023)==0)cancellation.ThrowIfCancellationRequested();
                var key=Tuple.Create(f.Surface,f.R|(f.G<<8)|(f.B<<16)|((f.Opacity??255)<<24));List<Face> group;
                if(!groups.TryGetValue(key,out group)){group=new List<Face>();groups.Add(key,group);order.Add(group);}
                group.Add(f);
            }
            var children=new List<byte[]>();long changed=0,domains=0,edgeCount=0;int vertexCount=0;
            int encodedVertices=0;
            uint nextId=FirstId;
            using(var picks=new MemoryStream())
            {
                Action<List<float[]>,List<float[]>,List<int[]>,List<int[]>,Face> write=(vs,ns,tris,topology,color)=>
                {
                    cancellation.ThrowIfCancellationRequested();
                    CompactFeatureVertices95(ref vs,ref ns,ref tris);
                    encodedVertices+=vs.Count;
                    int nf,ne;byte[] payload,pick;
                    RoundHoleCgrMesh.Cylinder cylinder=null;if(cylinders!=null)cylinders.TryGetValue(color.Surface,out cylinder);
                    BuildFeaturePayload95(vs,ns,tris,topology,color,nextId,smoothDomains,out payload,out pick,out nf,out ne,cylinder);
                    nextId=checked(nextId+(uint)nf+(uint)ne);
                    children.Add(WrapFeature95(vs,payload,checked((uint)picks.Position)));
                    picks.Write(pick,0,pick.Length);domains+=nf;edgeCount+=ne;
                };
                // Reuse the established hard-edge normal splitting. Topological indices are
                // carried separately, so a shading split never becomes a missing adjacency.
                foreach(var group in order)
                    CompactGroup95(vertices,group,children,picks,ref changed,ref vertexCount,write,faceLimit,
                        smoothDomains?MaxFeatureVertsPerChunk:MaxVertsPerChunk,cylinders!=null&&cylinders.ContainsKey(group[0].Surface),cancellation);
                byte[] scene;
                float rootRadius;var rootCenter=SceneRootSphere(vertices,out rootRadius);
                using(var ms=new MemoryStream())using(var w=new BinaryWriter(ms))
                {
                    WriteLegacyRoot(w,checked((uint)children.Count),rootRadius,rootCenter);
                    foreach(var child in children){w.Write((byte)0);w.Write(child);}
                    scene=ms.ToArray();
                }
                cancellation.ThrowIfCancellationRequested();
                if (progress != null) progress("[CGR 线面] " + (smoothDomains ? "连续面压缩" : "逐平面兼容") + "；" +
                    children.Count + " 块，" + domains + " 个面域，" + edgeCount + " 条边，" + encodedVertices + " 顶点");
                return (scene, picks.ToArray());
            }
        }

        private static bool SameFeaturePlane95(List<float[]> vs,List<int[]> triangles,double[][] normals,int seed,int candidate)
        {
            // Compare every candidate with the seed plane, not just its neighbor: this
            // prevents a chain of small turns from turning a curved surface into one plane.
            if(Dot95(normals[seed],normals[candidate])<1-1e-12)return false;
            var origin=vs[triangles[seed][0]];double span=1;
            foreach(int i in triangles[seed])for(int k=0;k<3;k++)span=Math.Max(span,Math.Abs((double)vs[i][k]-origin[k]));
            double tolerance=Math.Max(1e-7,span*1e-8);
            foreach(int i in triangles[candidate])
            {
                double distance=0;for(int k=0;k<3;k++)distance+=((double)vs[i][k]-origin[k])*normals[seed][k];
                if(Math.Abs(distance)>tolerance)return false;
            }
            return true;
        }

        private static void BuildFeaturePayload95(List<float[]> vs,List<float[]> ns,List<int[]> triangles,List<int[]> topology,
            Face color,uint firstId,bool smoothDomains,out byte[] payload,out byte[] pick,out int faceCount,out int edgeCount,RoundHoleCgrMesh.Cylinder cylinder=null)
        {
            if(vs.Count<3||vs.Count>MaxSafeIndexedVerts||triangles.Count!=topology.Count||ns.Count!=vs.Count)
                throw new InvalidDataException("Invalid line/face block");
            var edgeMap=new Dictionary<long,FeatureEdge95>(EdgeKeyComparer.Instance);var edges=new List<FeatureEdge95>();
            var normals=new double[triangles.Count][];
            for(int f=0;f<triangles.Count;f++)
            {
                var t=triangles[f];normals[f]=Normal95(vs[t[0]],vs[t[1]],vs[t[2]]);
                for(int k=0;k<3;k++)
                {
                    int a=topology[f][k],b=topology[f][(k+1)%3];long key=EdgeKey(a,b);FeatureEdge95 edge;
                    if(!edgeMap.TryGetValue(key,out edge))
                    {edge=new FeatureEdge95{A=a,B=b};edgeMap.Add(key,edge);edges.Add(edge);}
                    edge.Corners.Add(f*3+k);
                }
            }
            var neighbors=new List<int>[triangles.Count];
            var continuous=new HashSet<long>(EdgeKeyComparer.Instance);
            for(int i=0;i<neighbors.Length;i++)neighbors[i]=new List<int>();
            foreach(var edge in edges)
            {
                if(edge.Corners.Count!=2)continue;
                int a=edge.Corners[0],b=edge.Corners[1];
                if(topology[a/3][a%3]!=topology[b/3][(b%3+1)%3])continue;
                neighbors[a/3].Add(b/3);neighbors[b/3].Add(a/3);
                // Both endpoints must have identical encoded shading normals. This
                // respects existing hard-normal splits, source groups and sheet topology.
                if(smoothDomains&&triangles[a/3][a%3]==triangles[b/3][(b%3+1)%3]
                    &&triangles[a/3][(a%3+1)%3]==triangles[b/3][b%3])
                    continuous.Add(EdgeKey(a/3,b/3));
            }
            // Stitch the seams that the source topology does not describe: build the
            // same edge set on quantised positions and pair opposed corners.
            var weldedEdges=new Dictionary<(FeaturePosition95,FeaturePosition95),List<int>>();
            for(int f=0;f<triangles.Count;f++)
            {
                var t=triangles[f];
                for(int k=0;k<3;k++)
                {
                    var p0=new FeaturePosition95(vs[t[k]]);var p1=new FeaturePosition95(vs[t[(k+1)%3]]);
                    var key=FeaturePosition95.Less(p0,p1)?(p0,p1):(p1,p0);
                    List<int> list;
                    if(!weldedEdges.TryGetValue(key,out list)){list=new List<int>();weldedEdges.Add(key,list);}
                    list.Add(f*3+k);
                }
            }
            var weldedPartner=new int[triangles.Count*3];
            for(int i=0;i<weldedPartner.Length;i++)weldedPartner[i]=-1;
            var outlineEdge=new bool[triangles.Count*3];
            // Front/back copies of one sheet triangle share all three positions; they
            // are one surface and must not become neighbours of each other.
            var triangleKey=new (FeaturePosition95,FeaturePosition95,FeaturePosition95)[triangles.Count];
            for(int f=0;f<triangles.Count;f++)
            {
                var lo=new FeaturePosition95(vs[triangles[f][0]]);
                var mid=new FeaturePosition95(vs[triangles[f][1]]);
                var hi=new FeaturePosition95(vs[triangles[f][2]]);
                if(FeaturePosition95.Less(mid,lo)){var swap=lo;lo=mid;mid=swap;}
                if(FeaturePosition95.Less(hi,mid)){var swap=mid;mid=hi;hi=swap;}
                if(FeaturePosition95.Less(mid,lo)){var swap=lo;lo=mid;mid=swap;}
                triangleKey[f]=(lo,mid,hi);
            }
            foreach(var list in weldedEdges.Values)
            {
                if(list.Count==1){outlineEdge[list[0]]=true;continue;}
                var key0=triangleKey[list[0]/3];
                bool single=true;
                for(int i=1;i<list.Count;i++)if(!triangleKey[list[i]/3].Equals(key0)){single=false;break;}
                if(single)foreach(int c in list)outlineEdge[c]=true;
            }
            foreach(var list in weldedEdges.Values)
            {
                if(list.Count<2)continue;
                for(int i=0;i<list.Count;i++)
                {
                    int c=list[i];int first=c/3;
                    if(weldedPartner[c]>=0)continue;
                    var c0=new FeaturePosition95(vs[triangles[first][c%3]]);
                    var c1=new FeaturePosition95(vs[triangles[first][(c%3+1)%3]]);
                    for(int j=i+1;j<list.Count;j++)
                    {
                        int d=list[j];int second=d/3;
                        if(second==first||weldedPartner[d]>=0)continue;
                        if(triangleKey[first].Equals(triangleKey[second]))continue;
                        var d0=new FeaturePosition95(vs[triangles[second][d%3]]);
                        var d1=new FeaturePosition95(vs[triangles[second][(d%3+1)%3]]);
                        if(!(c0.Equals(d1)&&c1.Equals(d0)))continue;
                        weldedPartner[c]=d;weldedPartner[d]=c;
                        break;
                    }
                }
            }
            for(int c=0;c<weldedPartner.Length;c++)
            {
                int d=weldedPartner[c];
                if(d<c)continue;
                int first=c/3,second=d/3;
                if(first==second)continue;
                neighbors[first].Add(second);neighbors[second].Add(first);
            }
            // Coincident triangles are one surface: duplicated sheets, front/back
            // layers and repeated picks must land in the same selectable domain.
            var coincident=new Dictionary<(FeaturePosition95,FeaturePosition95,FeaturePosition95),List<int>>();
            var canonical=new int[triangles.Count];
            for(int f=0;f<triangles.Count;f++)
            {
                canonical[f]=f;
                List<int> group;
                if(!coincident.TryGetValue(triangleKey[f],out group)){group=new List<int>();coincident.Add(triangleKey[f],group);}
                group.Add(f);
            }
            foreach(var group in coincident.Values)
            {
                if(group.Count<2)continue;
                int first=group[0];
                for(int i=1;i<group.Count;i++){canonical[group[i]]=first;neighbors[first].Add(group[i]);neighbors[group[i]].Add(first);}
            }
            var owner=new int[triangles.Count];for(int i=0;i<owner.Length;i++)owner[i]=-1;
            // Patch-mosaic blocks (one small patch per few triangles) need the wider
            // facet angle; ordinary parts keep the conservative crease angle.
            double mergeDegrees=coincident.Count>=Math.Max(80,0.02*triangles.Count)?FacetMergeDegrees:SmoothFeatureDegrees;
            var domains=new List<List<int>>();
            for(int seed=0;seed<triangles.Count;seed++)
            {
                if(owner[seed]>=0)continue;
                int id=domains.Count;var domain=new List<int>();var queue=new Queue<int>();
                domains.Add(domain);owner[seed]=id;queue.Enqueue(seed);
                while(queue.Count>0)
                {
                    int f=queue.Dequeue();domain.Add(f);
                    foreach(int other in neighbors[f])
                        if(owner[other]<0&&(continuous.Contains(EdgeKey(f,other))||SameFeaturePlane95(vs,triangles,normals,seed,other)
                            ||(smoothDomains&&SmoothFeatureEdge95(normals[f],normals[other],mergeDegrees))))
                        {owner[other]=id;queue.Enqueue(other);}
                }
            }
            var boundary=new List<FeatureBoundary95>();
            foreach(var edge in edges)
            {
                if(edge.Corners.Count==2)
                {
                    int a=edge.Corners[0],b=edge.Corners[1];
                    if(topology[a/3][a%3]==topology[b/3][(b%3+1)%3])
                    {
                        if(owner[a/3]!=owner[b/3])
                            boundary.Add(new FeatureBoundary95{A=triangles[a/3][a%3],B=triangles[a/3][(a%3+1)%3],TopologyA=topology[a/3][a%3],TopologyB=topology[a/3][(a%3+1)%3],Face=owner[a/3],Other=owner[b/3]});
                        continue;
                    }
                }
                // Open/chunk boundaries and ambiguous nonmanifold joins have one record
                // per incident face. Never invent a neighbor or silently discard a face.
                foreach(int a in edge.Corners)
                {
                    // Coincident duplicates share one surface record.
                    if(canonical[a/3]!=a/3)continue;
                    if(outlineEdge[a])
                    {
                        boundary.Add(new FeatureBoundary95{A=triangles[a/3][a%3],B=triangles[a/3][(a%3+1)%3],TopologyA=topology[a/3][a%3],TopologyB=topology[a/3][(a%3+1)%3],Face=owner[a/3]});
                        continue;
                    }
                    int partner=weldedPartner[a];
                    if(partner>=0)
                    {
                        int here=a/3,there=partner/3;
                        // The two sides are the same stitched surface: no line belongs here.
                        if(owner[here]==owner[there])continue;
                        // A smooth or coplanar stitch is not a selectable edge either.
                        if(SameFeaturePlane95(vs,triangles,normals,here,there)
                            ||SmoothFeatureEdge95(normals[here],normals[there]))continue;
                        // A real crease between two stitched patches: keep one record.
                        if(owner[here]<owner[there])
                            boundary.Add(new FeatureBoundary95{A=triangles[here][a%3],B=triangles[here][(a%3+1)%3],
                                TopologyA=topology[here][a%3],TopologyB=topology[here][(a%3+1)%3],
                                Face=owner[here],Other=owner[there]});
                        continue;
                    }
                    // Shared by two patches but not pair-able: an interior seam of the
                    // layered surface, not an outer boundary.
                }
            }
            if(smoothDomains)
            {
                boundary=ChainFeatureEdges95(boundary,vs,cylinder!=null);
            }
            boundary=DropScatteredFeatureEdges95(boundary,vs);
            if(smoothDomains)
            {
                ReorderFeatureDomains95(ref domains,boundary);
            }
            bool wide=vs.Count>255;
            var bounds=new List<double[]>();
            using(var ms=new MemoryStream())using(var w=new BinaryWriter(ms))
            {
                WriteFeatureVertices95(w,vs,ns);
                w.Write(.2f);w.Write(new byte[]{0,2,2,10});Compact(w,checked((uint)domains.Count));
                foreach(var domain in domains)
                {
                    var indices=new int[checked(domain.Count*3)];int cursor=0;
                    foreach(int f in domain)foreach(int i in triangles[f])indices[cursor++]=i;
                    bounds.Add(Bounds(vs,indices));
                    w.Write(CompressFeaturePacket95(triangles,domain,wide));
                }
                foreach(var domain in domains)w.Write(new byte[]{48,4,4,color.Opacity??255,255,color.B,color.G,color.R});
                w.Write(new byte[]{1,1});Compact(w,checked((uint)boundary.Count));
                foreach(var edge in boundary)
                {
                    w.Write((byte)2);Compact(w,(uint)(edge.Polyline==null?2:edge.Polyline.Count));
                    if(edge.Polyline==null){Index(w,edge.A,wide);Index(w,edge.B,wide);}
                    else foreach(int i in edge.Polyline)Index(w,i,wide);
                }
                w.Write(new byte[]{16,36,4,255,255,0,0,0});payload=ms.ToArray();
            }
            using(var ms=new MemoryStream())using(var w=new BinaryWriter(ms))
            {
                w.Write((byte)255);w.Write(0);WritePickControls(w);
                for(int i=0;i<domains.Count;i++)
                {
                    w.Write(checked(firstId+(uint)i));if(cylinder==null)w.Write((ushort)0);else WriteCanonicalCylinder95(w,cylinder);
                    foreach(double x in bounds[i])w.Write(Finite(x));w.Write(FaceSuffix);
                }
                for(int i=0;i<boundary.Count;i++)
                {
                    var edge=boundary[i];w.Write((byte)96);w.Write(checked(firstId+(uint)domains.Count+(uint)i));
                    if(cylinder==null||!WriteCanonicalCircle95(w,cylinder,edge,vs))w.Write((ushort)0);
                    Compact(w,(uint)edge.Face);Compact(w,edge.Other<0?uint.MaxValue:(uint)edge.Other);
                }
                pick=ms.ToArray();LE(pick,1,pick.Length);
            }
            faceCount=domains.Count;edgeCount=boundary.Count;
        }

        private static void WriteFeatureVertices95(BinaryWriter w,List<float[]> vs,List<float[]> ns)
        {
            w.Write(new byte[]{255,255,2,0,1});Compact(w,(uint)vs.Count);Compact(w,(uint)ns.Count);w.Write(0);
            var bitmap=new byte[(vs.Count+3)/4];var values=new List<float>();float[] previous=null;
            for(int i=0;i<vs.Count;i++)
            {
                var v=vs[i];int code;
                if(previous!=null&&v[0]==previous[0]&&v[1]==previous[1]&&v[2]==previous[2])code=1;
                else if(previous!=null&&v[0]==previous[0]&&v[1]==previous[1]){code=2;values.Add(v[2]);}
                else if(previous!=null&&v[0]==previous[0]){code=3;values.Add(v[1]);values.Add(v[2]);}
                else{code=0;values.AddRange(v);}
                bitmap[i/4]|=(byte)(code<<(2*(i%4)));previous=v;
            }
            w.Write(bitmap);Compact(w,(uint)values.Count);foreach(float x in values)w.Write(x);
            var codes=new ulong[ns.Count];uint words=0;
            for(int i=0;i<ns.Count;i++){codes[i]=FeatureNormalCode95(ns[i]);if((codes[i]>>32)<6)words+=2;}
            Compact(w,words);var normalMap=new byte[(ns.Count+1)/2];
            for(int i=0;i<ns.Count;i++)
            {
                ulong value=codes[i];int code=(int)(value>>32);
                if(code<6){w.Write((ushort)value);w.Write((ushort)(value>>16));}
                normalMap[i/2]|=(byte)(code<<(4*(i%2)));
            }
            w.Write(normalMap);
        }

        private static byte[] WrapFeature95(List<float[]> vertices,byte[] payload,uint pickOffset)
        {
            var all=new int[vertices.Count];for(int i=0;i<all.Length;i++)all[i]=i;
            var sphere=Bounds(vertices,all);double radius=sphere[9]+Math.Max(.2,sphere[9]*1e-6);
            return WriteAcceptedFeatureScene(payload,Finite(radius),new[]{Finite(sphere[0]),Finite(sphere[1]),Finite(sphere[2])},pickOffset);
        }
    }
}
