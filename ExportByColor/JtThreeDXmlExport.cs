using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TxTools.ExportByColor
{
    public static class JtThreeDXmlExport
    {
        internal sealed class DecodedAssembly
        {
            internal JtDirectBridge.Mesh Mesh;
            internal List<(int Parent, string Name)> Products;
            internal int[] Owners;
            internal double MillimetersPerUnit;
        }

        public static int Convert(string source, string output, IProgress<string> progress = null,
            CancellationToken cancellation = default)
        {
            return Convert(source, output, false, progress, cancellation);
        }

        public static int Convert(string source, string output, bool reconstructCylinders, IProgress<string> progress = null,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            output = Path.GetFullPath(output);
            source = JtDirectBridge.ResolveFile(source);
            string decoder = JtCgrProcessBridge.ResolveDecoder(typeof(JtThreeDXmlExport).Assembly, requireCgrWorker: false);
            if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择独立的 3DXML 输出文件");

            progress?.Report("读取 JT 装配树和三角网格");
            var assembly = Decode(source, decoder, cancellation);
            using (var package = new ThreeDXmlWriter(output, assembly.Products[0].Name, cancellation))
            {
                package.SetProductTree(assembly.Products);
                AppendGeometry(package, assembly, 0, reconstructCylinders,
                    progress == null ? (Action<string>)null : progress.Report, cancellation);
                package.Complete();
                return package.PartCount;
            }
        }

        internal static DecodedAssembly Decode(string source, string decoder, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            try { source = JtDirectBridge.ResolveFile(source); }
            catch (InvalidDataException ex) { throw new JtDirectBridge.SourceCompatibilityException(ex.Message, ex); }

            string work = Path.Combine(Path.GetTempPath(), "TxTools-Jt3dxml-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                string meshPath = Path.Combine(work, "assembly.jtmesh");
                string treePath = Path.Combine(work, "assembly.jttree");
                string log = Path.Combine(work, "decoder.log");
                string args = JtProcessRunner.Quote(source) + " " + JtProcessRunner.Quote(meshPath) + " " + JtProcessRunner.Quote(treePath);
                int exit = JtProcessRunner.Run(decoder, args, log, JtCgrProcessBridge.TimeoutMs, cancellation: cancellation);
                if (exit == 2)
                    throw new JtDirectBridge.SourceCompatibilityException(
                        JtProcessRunner.DescribeFailure("JT 版本或编码暂不支持直接解码", exit, log, includeLogPath: false));
                if (exit != 0)
                    throw new InvalidDataException(JtProcessRunner.DescribeFailure("JT 解码进程失败", exit, log, includeLogPath: false));

                var mesh = JtDirectBridge.Read(meshPath, source, out byte[] hash);
                var products = ReadTree(treePath, hash, out int[] owners, out double millimetersPerUnit);
                return new DecodedAssembly { Mesh = mesh, Products = products, Owners = owners, MillimetersPerUnit = millimetersPerUnit };
            }
            finally
            {
                try { Directory.Delete(work, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static void AppendGeometry(ThreeDXmlWriter package, DecodedAssembly assembly, int offset,
            bool reconstructCylinders, Action<string> progress, CancellationToken cancellation)
        {
            EncodeGeometry(assembly, CgrBackend.LineFace, reconstructCylinders, null,
                (index, encode) => package.AddProductPart(offset + index, encode), progress, cancellation);
        }

        internal static void EncodeGeometry(DecodedAssembly assembly, CgrBackend backend, bool reconstructCylinders,
            string workDir, Action<int, Func<string, byte[]>> write, Action<string> progress, CancellationToken cancellation,
            int partWorkers = 1)
        {
            // Link face indices in reverse to preserve the decoder's order without
            // allocating a second set of growable triangle lists in the PS process.
            IList<JtDirectBridge.Triangle> source = assembly.Mesh.Faces;
            var first = new int[assembly.Products.Count];
            var next = new int[source.Count];
            int total = 0;
            for (int index = source.Count - 1; index >= 0; index--)
            {
                if ((index & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                var face = source[index];
                if (face.Surface <= 0 || face.Surface >= assembly.Owners.Length) throw new InvalidDataException("JT 网格缺少零件归属");
                int owner = assembly.Owners[face.Surface];
                if (first[owner] == 0) total++;
                next[index] = first[owner];
                first[owner] = index + 1;
            }
            int processed = 0;
            long removed = 0;
            partWorkers = Math.Min(partWorkers, total);
            if (partWorkers > 1)
            {
                // Each face belongs to exactly one part. Clearing disjoint array slots is safe,
                // whereas concurrent List index writes would race on its version counter.
                source = assembly.Mesh.Faces.ToArray();
                assembly.Mesh.Faces.Clear();
            }
            void EncodePart(int i)
            {
                cancellation.ThrowIfCancellationRequested();
                if (first[i] == 0) return;
                int current = Interlocked.Increment(ref processed);
                if (current % 25 == 1) progress?.Invoke("处理零件线面几何 " + current + "/" + total);
                ReadPartMesh(assembly.Mesh.Vertices, source, first[i], next, assembly.MillimetersPerUnit, cancellation,
                    out var vertices, out var faces);
                int originalCount = faces.Count;
                faces = CgrWriter.FilterZeroArea(vertices, faces, null, cancellation, allowEmpty: true);
                Interlocked.Add(ref removed, originalCount - faces.Count);
                if (faces.Count == 0) return;
                if (backend != CgrBackend.LineFace)
                {
                    string cgr = Path.Combine(workDir, Guid.NewGuid().ToString("N") + ".cgr");
                    try
                    {
                        CgrWriter.BuildFile(vertices, faces, cgr, backend, 20000, null, true, cancellation);
                        write(i, identity => Cfv3Encoder.Encode(File.ReadAllBytes(cgr), identity, out _, cancellation));
                    }
                    finally { File.Delete(cgr); }
                    return;
                }
                CgrWriter.PrepareJtLineFaceWinding(vertices, faces, null, cancellation);
                Dictionary<int, RoundHoleCgrMesh.Cylinder> cylinders = null;
                if (reconstructCylinders)
                {
                    var holes = RoundHoleReconstruction.Find(vertices, faces, new RoundHoleReconstruction.Options
                    {
                        MaxDegreeOfParallelism = partWorkers > 1 ? 1 : 0,
                        IncludeExternalCylinders = true,
                        IncludeTransitionRims = true,
                        IncludeOpenCylinderEnds = true,
                        IncludeTrimmedCylinderEnds = true
                    }, null, cancellation);
                    if (holes.Count > 0)
                    {
                        var replacement = RoundHoleCgrMesh.Replace(vertices, faces, holes, cancellation: cancellation);
                        vertices = replacement.Vertices;
                        faces = replacement.Faces;
                        cylinders = replacement.Cylinders;
                    }
                }
                var streams = CgrWriter.BuildLineFaceStreams95(vertices, faces, int.MaxValue,
                    true, cylinders, null, cancellation);
                write(i, identity =>
                    Cfv3Encoder.EncodeFeatureStreams(streams.Scene, streams.Picks, identity, out _, cancellation));
            }
            if (partWorkers > 1)
                Parallel.For(0, first.Length, new ParallelOptions { MaxDegreeOfParallelism = partWorkers,
                    CancellationToken = cancellation }, EncodePart);
            else
                for (int i = 0; i < first.Length; i++) EncodePart(i);
            if (removed != 0) progress?.Invoke("跳过 " + removed + " 个零面积三角面");
        }

        private static void ReadPartMesh(IList<float[]> allVertices, IList<JtDirectBridge.Triangle> triangles,
            int first, int[] next, double scale, CancellationToken cancellation, out List<float[]> vertices, out List<CgrWriter.Face> faces)
        {
            vertices = new List<float[]>();
            faces = new List<CgrWriter.Face>();
            var indexMap = new Dictionary<int, int>();
            for (int index = first - 1; index >= 0; index = next[index] - 1)
            {
                if ((faces.Count & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                var triangle = triangles[index];
                triangles[index] = null; // AppendGeometry consumes the private decoded mesh.
                var indices = triangle.Indices;
                for (int i = 0; i < 3; i++)
                {
                    int sourceIndex = triangle.Indices[i];
                    if (!indexMap.TryGetValue(sourceIndex, out int targetIndex))
                    {
                        targetIndex = vertices.Count;
                        var point = allVertices[sourceIndex];
                        vertices.Add(scale == 1 ? point : new[] { (float)(point[0] * scale),
                            (float)(point[1] * scale), (float)(point[2] * scale) });
                        indexMap.Add(sourceIndex, targetIndex);
                    }
                    indices[i] = targetIndex;
                }
                faces.Add(new CgrWriter.Face
                {
                    Idx = indices, Surface = triangle.Surface, R = triangle.R, G = triangle.G,
                    B = triangle.B, Opacity = triangle.Alpha, Nx = triangle.Normal[0],
                    Ny = triangle.Normal[1], Nz = triangle.Normal[2]
                });
            }
        }

        private static List<(int Parent, string Name)> ReadTree(string path, byte[] hash,
            out int[] owners, out double millimetersPerUnit)
        {
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                if (reader.ReadString() != "JT-PRODUCT-TREE-1" || !reader.ReadBytes(hash.Length).SequenceEqual(hash))
                    throw new InvalidDataException("JT 零件树协议或来源摘要不匹配");
                millimetersPerUnit = reader.ReadDouble();
                if (millimetersPerUnit <= 0 || double.IsNaN(millimetersPerUnit) || double.IsInfinity(millimetersPerUnit))
                    throw new InvalidDataException("JT 零件树单位无效");
                int count = reader.ReadInt32();
                if (count < 1 || count > (reader.BaseStream.Length - reader.BaseStream.Position) / 5)
                    throw new InvalidDataException("JT 产品数量无效");
                var products = new List<(int Parent, string Name)>(count);
                for (int i = 0; i < count; i++)
                {
                    int parent = reader.ReadInt32();
                    string name = reader.ReadString();
                    if ((i == 0 ? parent != -1 : parent < 0 || parent >= i) || string.IsNullOrWhiteSpace(name))
                        throw new InvalidDataException("JT 产品节点无效");
                    products.Add((parent, name));
                }
                int shapes = reader.ReadInt32();
                if (shapes < 1 || shapes == int.MaxValue || reader.BaseStream.Length - reader.BaseStream.Position != 4L * shapes)
                    throw new InvalidDataException("JT 表示数量无效");
                owners = new int[shapes + 1];
                for (int i = 1; i <= shapes; i++)
                {
                    owners[i] = reader.ReadInt32();
                    if ((uint)owners[i] >= (uint)count) throw new InvalidDataException("JT 表示引用不存在的零件");
                }
                return products;
            }
        }
    }
}
