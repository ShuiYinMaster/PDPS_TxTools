using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TxTools.ExportByColor
{
    // No PS/COM objects cross the process boundary. No shell or PATH lookup.
    public static class JtDirectBridge
    {
        public sealed class SourceCompatibilityException : NotSupportedException
        {
            internal SourceCompatibilityException(string message, Exception inner = null) : base(message, inner) { }
        }

        public sealed class Triangle
        {
            public int[] Indices;
            public byte R,G,B; public byte Alpha = 255;
            public int Surface;
            public float[] Normal;
        }
        public sealed class Mesh
        {
            public readonly List<float[]> Vertices = new List<float[]>();
            public readonly List<Triangle> Faces = new List<Triangle>();
        }
        // Each call owns its decoder process, mesh, output file and log callback.
        // Callers must provide detached placement data and a unique output path.
        public static void ConvertToCgr(string source, string directory, string worker,
            string output, double[] placement, Action<string> log)
        {
            ConvertToCgr(source, directory, worker, output, placement, CgrBackend.Compact, log);
        }

        public static void ConvertToCgr(string source, string directory, string worker,
            string output, double[] placement, CgrBackend backend, Action<string> log)
        {
            ConvertToCgrCore(source, directory, worker, output, placement, backend, log, false);
        }

        public static List<RoundHoleReconstruction.Hole> ConvertToCgrWithHoles(string source, string directory,
            string worker, string output, double[] placement, CgrBackend backend, Action<string> log)
        {
            return ConvertToCgrCore(source, directory, worker, output, placement, backend, log, true);
        }

        public static List<RoundHoleReconstruction.Hole> ConvertToCgrCore(string source, string directory,
            string worker, string output, double[] placement, CgrBackend backend, Action<string> log, bool reconstruct,
            byte opacity = 255)
            => ConvertCgrJob(source, directory, worker, output, placement, backend, log, reconstruct, opacity, false, out _);

        // Report the effective material after applying the PS override, not
        // the requested opacity. A single JT can contain many different alphas.
        public static List<RoundHoleReconstruction.Hole> ConvertCgrJob(string source, string directory,
            string worker, string output, double[] placement, CgrBackend backend, Action<string> log, bool reconstruct,
            byte opacity, bool localPrototype, out byte? uniformOpacity)
        {
            if (backend != CgrBackend.Compact && backend != CgrBackend.LineFace && backend != CgrBackend.LineFacePlanar)
                throw new ArgumentException("JT output requires an explicit compact or line/face backend", "backend");
            Mesh mesh;
            if (localPrototype)
            {
                var assembly = JtThreeDXmlExport.Decode(source, worker, default);
                mesh = assembly.Mesh;
                if (assembly.MillimetersPerUnit != 1)
                    Place(mesh, new double[] { 1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1 }, assembly.MillimetersPerUnit, default);
            }
            else
            {
                mesh = Convert(source, directory, worker, 300000);
                Place(mesh, placement);
            }
            ApplyDisplayOpacity(mesh, opacity);
            return WriteCgr(mesh, output, backend, log, reconstruct, out uniformOpacity);
        }

        // The scene worker builds a local prototype. The assembly tree carries JT units,
        // while the occurrence's rotation and translation are applied only by CATIA.
        public static List<RoundHoleReconstruction.Hole> ConvertLocalToCgr(string source, string decoder,
            string output, CgrBackend backend, bool reconstruct, Action<string> log)
            => ConvertLocalToCgr(source, decoder, output, backend, reconstruct, log, 255);

        public static List<RoundHoleReconstruction.Hole> ConvertLocalToCgr(string source, string decoder,
            string output, CgrBackend backend, bool reconstruct, Action<string> log, byte opacity)
            => ConvertCgrJob(source, null, decoder, output, null, backend, log, reconstruct, opacity, true, out _);

        // The PS display value fills opaque materials only. An explicit JT
        // translucency already present on a face must survive a round trip.
        internal static void ApplyDisplayOpacity(Mesh mesh, byte opacity, System.Threading.CancellationToken cancellation = default)
        {
            if (opacity == 255) return;
            int index = 0;
            foreach (var face in mesh.Faces)
            {
                if ((index++ & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                if (face.Alpha == 255) face.Alpha = opacity;
            }
        }

        private static List<RoundHoleReconstruction.Hole> WriteCgr(Mesh mesh, string output,
            CgrBackend backend, Action<string> log, bool reconstruct, out byte? uniformOpacity)
        {
            var faces = new List<CgrWriter.Face>(mesh.Faces.Count);
            uniformOpacity = mesh.Faces.Count == 0 ? (byte)255 : mesh.Faces[0].Alpha;
            foreach (var face in mesh.Faces)
            {
                if (uniformOpacity.HasValue && uniformOpacity.Value != face.Alpha) uniformOpacity = null;
                faces.Add(new CgrWriter.Face { Idx=face.Indices, R=face.R, G=face.G, B=face.B,
                    Surface=face.Surface, Opacity=face.Alpha, Nx=face.Normal[0], Ny=face.Normal[1], Nz=face.Normal[2] });
            }
            // The CGR faces now own the index references. Release the decoder's face wrappers.
            mesh.Faces.Clear();
            mesh.Faces.TrimExcess();
            if (backend == CgrBackend.LineFace || backend == CgrBackend.LineFacePlanar)
                faces = CgrWriter.PrepareJtLineFaceWinding(mesh.Vertices, faces, log);
            if (!reconstruct){CgrWriter.BuildFile(mesh.Vertices, faces, output, backend, 20000, log, true);return null;}
            if(backend!=CgrBackend.LineFace)throw new ArgumentException("Cylinder reconstruction requires line/face CGR");
            var holes = RoundHoleReconstruction.Find(mesh.Vertices, faces,
                new RoundHoleReconstruction.Options { IncludeExternalCylinders = true, IncludeTransitionRims = true, IncludeOpenCylinderEnds = true, IncludeTrimmedCylinderEnds = true });
            string csv = output + ".holes.csv";
            RoundHoleReconstruction.WriteCsv(csv, holes);
            if (log != null) log("[JT cylinders] candidates=" + holes.Count + "; parameters=" + csv + "; tessellation fit, not original CAD feature history");
            var replacement=RoundHoleCgrMesh.Replace(mesh.Vertices,faces,holes,log);
            if(replacement.Cylinders.Count==0)CgrWriter.BuildFile(mesh.Vertices,faces,output,backend,20000,log,true);
            else CgrWriter.BuildFileWithCylinders(replacement.Vertices,replacement.Faces,output,replacement.Cylinders,log);
            var accepted=new HashSet<double[]>();foreach(var cylinder in replacement.Cylinders.Values)accepted.Add(cylinder.Center);
            var rebuilt=holes.FindAll(h=>accepted.Contains(h.Center));
            if(log!=null)log("[JT source open rims] reconstructed="+rebuilt.FindAll(h=>h.OpenRimA||h.OpenRimB).Count+"; complete projected rims fitted; no invented end caps");
            RoundHoleReconstruction.WriteCsv(output+".cylinders.csv",rebuilt);
            File.WriteAllLines(output+".cylinders.log",replacement.Diagnostics);
            return rebuilt;
        }

        internal static int AvailableProcessors
        {
            get
            {
                // .NET Framework can report all machine processors even under a restricted affinity mask.
                int system = Environment.ProcessorCount;
                if (system > IntPtr.Size * 8) return system;
                try
                {
                    using (var process = Process.GetCurrentProcess())
                    {
                        ulong mask = unchecked((ulong)process.ProcessorAffinity.ToInt64());
                        if (IntPtr.Size == 4) mask &= uint.MaxValue;
                        int count = 0;
                        for (; mask != 0; mask &= mask - 1) count++;
                        return count == 0 ? system : Math.Min(system, count);
                    }
                }
                catch (System.ComponentModel.Win32Exception) { return system; }
                catch (NotSupportedException) { return system; }
            }
        }

        public static int ConversionWorkers
        {
            get
            {
                int limit = AvailableProcessors;
                int requested;
                if (!int.TryParse(Environment.GetEnvironmentVariable("TXTOOLS_JT_WORKERS"), out requested)
                    || requested < 1) requested = limit;
                return Math.Max(1, Math.Min(limit, requested));
            }
        }
        public static string ResolveFile(string source)
        {
            source=Path.GetFullPath(source);
            if(File.Exists(source) && string.Equals(Path.GetExtension(source),".jt",StringComparison.OrdinalIgnoreCase))return source;
            if(!Directory.Exists(source))throw new InvalidDataException("直接解码需要 JT 文件或 COJT 目录");
            string[] files=Directory.GetFiles(source,"*.jt",SearchOption.TopDirectoryOnly);
            if (files.Length > 1 && string.Equals(Path.GetExtension(source.TrimEnd('\\', '/')), ".cojt", StringComparison.OrdinalIgnoreCase))
            {
                string expected = Path.GetFileNameWithoutExtension(source.TrimEnd('\\', '/')) + ".jt";
                string primary = Array.Find(files, file => string.Equals(Path.GetFileName(file), expected, StringComparison.OrdinalIgnoreCase));
                if (primary != null) return primary;
            }
            if(files.Length!=1)throw new InvalidDataException("COJT 目录需要唯一的顶层 JT 文件，实际="+files.Length);
            return files[0];
        }
        private static string Quote(string value)
        {
            var b=new StringBuilder("\"");int slashes=0;
            foreach(char c in value) {
                if(c=='\\'){slashes++;continue;}
                if(c=='\"')b.Append('\\',slashes*2+1);else b.Append('\\',slashes);
                b.Append(c);slashes=0;
            }
            b.Append('\\',slashes*2);return b.Append('"').ToString();
        }
        public static Mesh Convert(string source,string directory,string worker,int timeoutMs)
            => Convert(source, directory, worker, timeoutMs, default);

        internal static Mesh Convert(string source,string directory,string worker,int timeoutMs,System.Threading.CancellationToken cancel)
        {
            try { source = ResolveFile(source); }
            catch (InvalidDataException ex) { throw new SourceCompatibilityException(ex.Message, ex); }
            directory=Path.GetFullPath(directory);
            if(!Path.IsPathRooted(worker)||!File.Exists(worker))
                throw new FileNotFoundException("随插件部署的 C# JT 解码器不存在: "+worker);
            Directory.CreateDirectory(directory);
            string output=Path.Combine(directory,Guid.NewGuid().ToString("N")+".jtmesh");
            string log=output+".log";
            int exit=JtProcessRunner.Run(worker,Quote(source)+" "+Quote(output),log,timeoutMs,cancellation:cancel);
            cancel.ThrowIfCancellationRequested();
            if (exit == 2)
                throw new SourceCompatibilityException(JtProcessRunner.DescribeFailure("JT 版本或编码暂不支持直接解码", exit, log));
            if (exit != 0)
                throw new InvalidDataException(JtProcessRunner.DescribeFailure("JT 解码进程失败", exit, log));
            return Read(output,source);
        }
        private static float Finite(float v)
        {
            if(float.IsNaN(v)||float.IsInfinity(v))throw new InvalidDataException("非有限网格数据");return v;
        }
        public static Mesh Read(string path,string source)
        {
            return Read(path, source, out _);
        }

        internal static Mesh Read(string path, string source, out byte[] sourceHash)
        {
            using(var r=new BinaryReader(File.OpenRead(path))) {
                string magic=Encoding.ASCII.GetString(r.ReadBytes(8)); uint version=r.ReadUInt32();
                bool rgba=magic=="JTMESH02"&&version==2;
                if(!rgba && !(magic=="JTMESH01"&&version==1))throw new InvalidDataException("JT mesh 协议不支持");
                byte[] expected=r.ReadBytes(32),actual;
                using(var h=SHA256.Create())using(var s=File.OpenRead(source))actual=h.ComputeHash(s);
                if(expected.Length!=32)throw new InvalidDataException("摘要截断");
                for(int i=0;i<32;i++)if(expected[i]!=actual[i])throw new InvalidDataException("JT 文件已变化或网格来源不匹配");
                sourceHash = expected;
                uint nv=r.ReadUInt32(),nf=r.ReadUInt32();
                if(nv==0||nf==0||nv>int.MaxValue||nf>int.MaxValue||r.BaseStream.Length!=52L+nv*12L+nf*(rgba?32L:31L))
                    throw new InvalidDataException("JT 网格数量或长度无效：顶点=" + nv + "，三角面=" + nf);
                var mesh=new Mesh();
                mesh.Vertices.Capacity = (int)nv;
                mesh.Faces.Capacity = (int)nf;
                for(uint i=0;i<nv;i++)mesh.Vertices.Add(new[]{Finite(r.ReadSingle()),Finite(r.ReadSingle()),Finite(r.ReadSingle())});
                for(uint i=0;i<nf;i++) {
                    int[] ids={r.ReadInt32(),r.ReadInt32(),r.ReadInt32()};
                    foreach(int id in ids)if(id<0||id>=nv)throw new InvalidDataException("网格索引越界");
                    var face=new Triangle{Indices=ids,R=r.ReadByte(),G=r.ReadByte(),B=r.ReadByte(),Alpha=rgba?r.ReadByte():(byte)255,Surface=r.ReadInt32(),
                        Normal=new[]{Finite(r.ReadSingle()),Finite(r.ReadSingle()),Finite(r.ReadSingle())}};
                    if(face.Surface<=0)throw new InvalidDataException("缺少 Shape 面域");mesh.Faces.Add(face);
                }
                return mesh;
            }
        }
        public static void Place(Mesh mesh,double[] m)
        {
            Place(mesh,m,1,default);
        }

        internal static void Place(Mesh mesh,double[] m,double scale,System.Threading.CancellationToken cancellation)
        {
            double det = ValidatePlacement(m);
            for(int i=0;i<mesh.Vertices.Count;i++) {
                if((i&4095)==0)cancellation.ThrowIfCancellationRequested();
                var p=mesh.Vertices[i];
                double x=p[0]*scale,y=p[1]*scale,z=p[2]*scale;
                for(int k=0;k<3;k++)p[k]=Finite((float)(x*m[k]+y*m[4+k]+z*m[8+k]+m[12+k]));
            }
            for(int i=0;i<mesh.Faces.Count;i++) {
                if((i&4095)==0)cancellation.ThrowIfCancellationRequested();
                var f=mesh.Faces[i];
                double x=f.Normal[0],y=f.Normal[1],z=f.Normal[2];
                for(int k=0;k<3;k++)f.Normal[k]=Finite((float)(x*m[k]+y*m[4+k]+z*m[8+k]));
                // A reflection reverses the geometric winding, but the outward normal
                // still transforms as a vector under the same orthogonal matrix.
                if (det < 0)
                {
                    int second = f.Indices[1];
                    f.Indices[1] = f.Indices[2];
                    f.Indices[2] = second;
                }
            }
        }

        internal static double ValidatePlacement(double[] m)
        {
            if(m==null||m.Length!=16)throw new ArgumentException("放置矩阵需 16 项");
            foreach(double v in m)if(double.IsNaN(v)||double.IsInfinity(v))throw new ArgumentException("放置矩阵非有限");
            if(Math.Abs(m[3])+Math.Abs(m[7])+Math.Abs(m[11])+Math.Abs(m[15]-1)>1e-8)throw new ArgumentException("非仿射放置矩阵");
            for(int i=0;i<3;i++)for(int j=0;j<3;j++) {
                double dot=0;for(int k=0;k<3;k++)dot+=m[i*4+k]*m[j*4+k];
                if(Math.Abs(dot-(i==j?1:0))>1e-5)throw new ArgumentException("放置矩阵暂仅支持刚体变换");
            }
            return m[0]*(m[5]*m[10]-m[6]*m[9])-m[1]*(m[4]*m[10]-m[6]*m[8])+m[2]*(m[4]*m[9]-m[5]*m[8]);
        }
    }
}
