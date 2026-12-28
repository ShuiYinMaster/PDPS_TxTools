using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TxTools.CatiaPartTree.Conversion
{
    internal static class StepMeshReader
    {
        // One vertex array per CAD face preserves normals at hard boundaries.
        // Invalid faces inside an otherwise readable part are dropped so a single
        // bad triangle cannot abort the whole STEP assembly.
        internal static SourceMeshScene Read(string path, string name, string source, string digest, out int skippedFaces)
        {
            skippedFaces = 0;
            var points = new List<double[]>();
            var normals = new List<double[]>();
            var triangles = new List<int[]>();
            var colors = new List<byte[]>();
            var bodies = new List<MeshShape>();
            string bodyName = name;
            int removed = 0;
            void FinishBody()
            {
                if (triangles.Count != 0)
                {
                    var mesh = new MeshShape { name = bodyName, instanceId = "source/" + (bodies.Count + 1),
                        sourceFile = source, sourceSha256 = digest, vertices = points.ToArray(), normals = normals.ToArray(),
                        triangles = triangles.ToArray(), rgb = colors.ToArray(), nativeNormalBindings = normals.All(n => n != null) };
                    var filtered = mesh.KeepUsableFaces(out int unusable);
                    removed += unusable;
                    if (filtered != null)
                    {
                        var ready = filtered.BakeInstanceForJt(Frame12.Identity, out int rounded);
                        removed += rounded;
                        if (ready != null)
                        {
                            ready.Validate();
                            ready.FillMissingNormals();
                            bodies.Add(ready);
                        }
                    }
                }
                points.Clear();
                normals.Clear();
                triangles.Clear();
                colors.Clear();
            }
            using (var file = File.OpenRead(path))
            using (var reader = new BinaryReader(file))
            {
                string header = Encoding.ASCII.GetString(reader.ReadBytes(8));
                if (header != "TXSTPM01" && header != "TXSTPM02" && header != "TXSTPM03")
                    throw new InvalidDataException("STEP 网格文件头无效。");
                int colorBytes = header == "TXSTPM03" ? 4 : 3;
                int vertices;
                while ((vertices = reader.ReadInt32()) != 0)
                {
                    int faces = reader.ReadInt32();
                    if ((header == "TXSTPM02" || header == "TXSTPM03") && vertices >= -3 && vertices <= -1 && faces > 0)
                    {
                        FinishBody();
                        bodyName = (vertices == -1 ? "Solid_" : vertices == -2 ? "Shell_" : "Face_") + faces.ToString("D4");
                        continue;
                    }
                    if (vertices < 3 || faces < 1 || colorBytes + 48L * vertices + 12L * faces + 4 > file.Length - file.Position ||
                        vertices > int.MaxValue - points.Count || faces > int.MaxValue - triangles.Count)
                        throw new InvalidDataException("STEP 面网格范围无效。");
                    byte[] rgb = reader.ReadBytes(colorBytes);
                    int start = points.Count;
                    for (int i = 0; i < vertices; i++)
                    {
                        points.Add(ReadVector(reader));
                        normals.Add(ReadVector(reader, isNormal: true));
                    }
                    for (int i = 0; i < faces; i++)
                    {
                        var face = new[] { reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32() };
                        if (face.Any(index => index < 0 || index >= vertices))
                        {
                            skippedFaces++;
                            continue;
                        }
                        triangles.Add(new[] { start + face[0], start + face[1], start + face[2] });
                        colors.Add(rgb);
                    }
                }
                if (file.Position != file.Length) throw new InvalidDataException("STEP 网格存在额外数据。");
            }
            FinishBody();
            skippedFaces += removed;
            if (bodies.Count == 0) throw new NotSupportedException("STEP 零件没有可转换的三角面。");
            if (bodies.Count == 1) bodies[0].name = name;
            return new SourceMeshScene { name = name, sourceFile = source, sourceSha256 = digest, shapes = bodies.ToArray() };
        }

        private static double[] ReadVector(BinaryReader reader, bool isNormal = false)
        {
            var vector = new[] { reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble() };
            if (!MeshShape.IsFiniteVector(vector)) return null;
            if (isNormal)
            {
                double length = Math.Sqrt(vector[0]*vector[0]+vector[1]*vector[1]+vector[2]*vector[2]);
                if (length == 0 || double.IsInfinity(length)) return null;
            }
            return vector;
        }
    }
}
