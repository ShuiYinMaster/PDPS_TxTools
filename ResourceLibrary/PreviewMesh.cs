using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TxTools.CatiaPartTree.Core;
using TxTools.ExportByColor;
using TxTools.ResourceImporter;

namespace TxTools.ResourceLibrary
{
    // A four-byte count of incomplete definitions followed by interleaved float3/RGBA8 vertices.
    // Only the preview is tessellated. The importer always receives the original source file.
    internal static partial class PreviewMesh
    {
        private const int MaxTriangles = 3000000;
        private static readonly SemaphoreSlim Slot = new SemaphoreSlim(1, 1);

        internal static MemoryStream Build(LibraryItem item, CancellationToken cancel)
        {
            Slot.Wait(cancel);
            try
            {
                var directory = StepSource.CreateStaging();
                try
                {
                    var output = new MemoryStream();
                    using (var writer = new BinaryWriter(output, Encoding.UTF8, true))
                    {
                        writer.Write(0);
                        switch (item.Format)
                        {
                            case "STEP": WriteStep(item.Source, directory, writer, cancel); break;
                            case "JT":
                            case "COJT": WriteJt(item.Source, directory, writer, cancel); break;
                            case "OBJ":
                            case "STL":
                            case "JTMESH": WriteExchangeMesh(item, writer, cancel); break;
                            case "3DXML":
                            case "CATPRODUCT":
                            case "CATPART":
                            case "3DREP":
                            case "CGR":
                                // Reuse assembly placements and hidden-geometry filtering from import.
                                // No COJT, prototype or PS instance is created during preview.
                                string jt = Path.Combine(directory, "preview.jt");
                                var warnings = ResourceConversion.Convert(item.Source, jt, directory, cancel, skipHidden: true);
                                WriteJt(jt, directory, writer, cancel);
                                writer.BaseStream.Position = 0;
                                writer.Write(warnings.Length);
                                break;
                            default: throw new NotSupportedException("未支持的预览格式：" + item.Format);
                        }
                    }
                    if (output.Length <= 4) throw new InvalidDataException("没有可显示的三角面。");
                    output.Position = 0;
                    return output;
                }
                finally { Directory.Delete(directory, true); }
            }
            finally { Slot.Release(); }
        }

        private static void WriteStep(string path, string directory, BinaryWriter output, CancellationToken cancel)
        {
            using (File.OpenRead(path))
            {
                var source = StepSource.Read(path, cancel, true);
                var groups = source.Parts.Values.Where(p => !p.Hidden).GroupBy(p => p.StepDefinition).ToArray();
                StepSource.PrepareMeshes(path, groups.Select(g => g.Key), directory, cancel, true);
                int warnings = 0, count = 0;
                foreach (var group in groups)
                {
                    cancel.ThrowIfCancellationRequested();
                    string file = Path.Combine(directory, group.Key + ".mesh");
                    if (StepSource.MeshIssue(file) != null) { warnings++; continue; }
                    if (StepSource.MeshCoverageWarning(file) != null) warnings++;
                    foreach (var part in group)
                        WriteInstance(file, part.Frame, output, ref count, cancel);
                }
                output.BaseStream.Position = 0;
                output.Write(warnings);
            }
        }

        // Stream one face at a time. The full conversion worker also builds topology
        // and normals for the JT writer, neither of which is needed by the viewer.
        private static void WriteInstance(string file, double[] m, BinaryWriter output, ref int count, CancellationToken cancel)
        {
            using (var reader = new BinaryReader(new BufferedStream(File.OpenRead(file))))
            {
                string magic = Encoding.ASCII.GetString(reader.ReadBytes(8));
                if (magic != "TXSTPM01" && magic != "TXSTPM02" && magic != "TXSTPM03") throw new InvalidDataException("STEP 网格版本无效。");
                bool rgba = magic == "TXSTPM03";
                int vertices;
                var points = new float[192];
                while ((vertices = reader.ReadInt32()) != 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    int faces = reader.ReadInt32();
                    if ((rgba || magic == "TXSTPM02") && vertices >= -3 && vertices < 0 && faces > 0) continue;
                    if (vertices < 3 || vertices > 3000000 || faces < 1 ||
                        (rgba ? 4L : 3L) + 48L * vertices + 12L * faces + 4 > reader.BaseStream.Length - reader.BaseStream.Position)
                        throw new InvalidDataException("STEP 面数据不完整。");
                    count = checked(count + faces);
                    CheckLimit(count);
                    byte r = reader.ReadByte(), g = reader.ReadByte(), b = reader.ReadByte();
                    if (rgba) reader.ReadByte();
                    if (points.Length < vertices * 3) points = new float[vertices * 3];
                    for (int i = 0; i < vertices; i++)
                    {
                        double x = reader.ReadDouble(), y = reader.ReadDouble(), z = reader.ReadDouble();
                        reader.ReadDouble(); reader.ReadDouble(); reader.ReadDouble();
                        for (int axis = 0; axis < 3; axis++)
                            points[i * 3 + axis] = (float)(m[axis] * x + m[axis + 3] * y + m[axis + 6] * z + m[axis + 9]);
                    }
                    for (int i = 0; i < faces * 3; i++)
                    {
                        int index = reader.ReadInt32();
                        if (index < 0 || index >= vertices) throw new InvalidDataException("STEP 顶点索引无效。");
                        int k = index * 3;
                        Write(output, points[k], points[k + 1], points[k + 2], r, g, b);
                    }
                }
            }
        }

        private static void WriteJt(string path, string directory, BinaryWriter output, CancellationToken cancel)
        {
            var worker = JtCgrProcessBridge.ResolveDecoder(typeof(PreviewMesh).Assembly, requireCgrWorker: false);
            var mesh = JtDirectBridge.Convert(path, directory, worker, 60000, cancel);
            CheckLimit(mesh.Faces.Count);
            foreach (var face in mesh.Faces)
            {
                cancel.ThrowIfCancellationRequested();
                foreach (var index in face.Indices)
                {
                    var v = mesh.Vertices[index];
                    Write(output, v[0], v[1], v[2], face.R, face.G, face.B);
                }
            }
        }

        private static void CheckLimit(int count)
        {
            if (count > MaxTriangles) throw new InvalidDataException("模型超过 300 万三角面，已停止预览。");
        }

        private static void Write(BinaryWriter output, float x, float y, float z, byte r, byte g, byte b)
        {
            output.Write(x); output.Write(y); output.Write(z);
            output.Write(r); output.Write(g); output.Write(b); output.Write((byte)255);
        }
    }
}
