using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace TxTools.ResourceLibrary
{
    internal static partial class PreviewMesh
    {
        private const int MaxPoints = MaxTriangles * 3;

        // Preview-only formats never pass through ResourceImporter. Material references in
        // text files are not followed and a standalone JT mesh is not a verified JT source.
        private static void WriteExchangeMesh(LibraryItem item, BinaryWriter output, CancellationToken cancel)
        {
            using (var file = File.OpenRead(item.Source))
            using (var input = new BinaryReader(file))
            {
                if (item.Format == "JTMESH") { ReadCache(input, output, cancel); return; }
                if (item.Format == "STL" && file.Length >= 84)
                {
                    file.Position = 80;
                    uint count = input.ReadUInt32();
                    if (84L + 50L * count == file.Length)
                    {
                        CheckLimit(checked((int)count));
                        for (int i = 0; i < count; i++)
                        {
                            cancel.ThrowIfCancellationRequested();
                            input.ReadSingle(); input.ReadSingle(); input.ReadSingle();
                            for (int j = 0; j < 3; j++)
                                Write(output, input.ReadSingle(), input.ReadSingle(), input.ReadSingle(), 163, 188, 211);
                            input.ReadUInt16();
                        }
                        return;
                    }
                    file.Position = 0;
                }
                using (var reader = new StreamReader(file))
                    ReadTextMesh(reader, item.Format == "OBJ", output, cancel);
            }
        }

        private static void ReadTextMesh(StreamReader input, bool obj, BinaryWriter output, CancellationToken cancel)
        {
            var points = new List<(float X, float Y, float Z)>();
            int count = 0;
            void Emit(int index)
            {
                var v = points[index];
                Write(output, v.X, v.Y, v.Z, 163, 188, 211);
            }
            int Index(string field)
            {
                int raw = int.Parse(field.Split('/')[0], CultureInfo.InvariantCulture);
                int i = raw < 0 ? points.Count + raw : raw - 1;
                if (i < 0 || i >= points.Count) throw new InvalidDataException("OBJ 顶点索引越界。");
                return i;
            }
            string line;
            while ((line = input.ReadLine()) != null)
            {
                cancel.ThrowIfCancellationRequested();
                int comment = line.IndexOf('#');
                if (comment >= 0) line = line.Substring(0, comment);
                var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0) continue;
                if (fields[0].Equals(obj ? "v" : "vertex", StringComparison.OrdinalIgnoreCase))
                {
                    if (fields.Length < 4 || points.Count >= MaxPoints) throw new InvalidDataException("模型顶点数据无效或超限。");
                    float Coord(int k) => float.Parse(fields[k], NumberStyles.Float, CultureInfo.InvariantCulture);
                    points.Add((Coord(1), Coord(2), Coord(3)));
                    if (!obj && points.Count == 3)
                    {
                        CheckLimit(++count);
                        Emit(0); Emit(1); Emit(2);
                        points.Clear();
                    }
                }
                else if (obj && fields[0] == "f")
                {
                    if (fields.Length < 4) throw new InvalidDataException("OBJ 面缺少顶点。");
                    int first = Index(fields[1]), previous = Index(fields[2]);
                    for (int k = 3; k < fields.Length; k++)
                    {
                        CheckLimit(++count);
                        int next = Index(fields[k]);
                        Emit(first); Emit(previous); Emit(next);
                        previous = next;
                    }
                }
            }
            if (!obj && points.Count != 0) throw new InvalidDataException("STL 三角面不完整。");
        }

        private static void ReadCache(BinaryReader input, BinaryWriter output, CancellationToken cancel)
        {
            string magic = Encoding.ASCII.GetString(input.ReadBytes(8));
            int version = input.ReadInt32();
            if (!((magic == "JTMESH01" && version == 1) || (magic == "JTMESH02" && version == 2)))
                throw new InvalidDataException("不支持的 JT 网格缓存。");
            input.ReadBytes(32);
            int vertices = input.ReadInt32(), faces = input.ReadInt32();
            CheckLimit(faces);
            if (vertices < 3 || vertices > MaxPoints || faces < 1 ||
                input.BaseStream.Length != 52L + 12L * vertices + (version == 2 ? 32L : 31L) * faces)
                throw new InvalidDataException("JT 网格缓存范围无效。");
            var points = new float[vertices * 3];
            for (int i = 0; i < points.Length; i++)
            {
                if ((i & 8191) == 0) cancel.ThrowIfCancellationRequested();
                points[i] = input.ReadSingle();
            }
            var ids = new int[3];
            for (int i = 0; i < faces; i++)
            {
                cancel.ThrowIfCancellationRequested();
                for (int k = 0; k < 3; k++) ids[k] = input.ReadInt32();
                byte r = input.ReadByte(), g = input.ReadByte(), b = input.ReadByte();
                if (version == 2) input.ReadByte();
                input.ReadInt32();
                input.ReadSingle(); input.ReadSingle(); input.ReadSingle();
                foreach (int id in ids)
                {
                    if (id < 0 || id >= vertices) throw new InvalidDataException("JT 缓存顶点索引越界。");
                    Write(output, points[id * 3], points[id * 3 + 1], points[id * 3 + 2], r, g, b);
                }
            }
        }
    }
}
