using System;
using System.Collections.Generic;
using System.IO;

namespace TxTools.CatiaPartTree.Conversion
{
    // Only raised after the full scene was traversed with no face primitives.
    internal sealed class NoFaceMeshException : NotSupportedException
    {
        internal NoFaceMeshException() : base("CATPart 可视化缓存中没有面网格，仅包含点线或空场景。") { }
    }

    internal static partial class Cfv3MeshReader
    {
        // A pre-CFV cache is page aligned and starts with a fixed control page
        // header. The optional 49-byte bounding record precedes the scene root.
        internal static int LegacyRoot(byte[] data)
        {
            if (data.Length < 4096 || data.Length % 4096 != 0 || BitConverter.ToUInt32(data, 0) != 1 ||
                BitConverter.ToUInt32(data, 109) != 7 || data[119] != 0x4f) return -1;
            int start = data[120] == 0xff && BitConverter.ToInt32(data, 121) == 49 ? 170 : 120;
            return data[start] == 0x62 && BitConverter.ToUInt32(data, start + 1) == 0 ? start : -1;
        }

        internal static MeshShape ReadLegacy(byte[] data, int start, string name, string source, string hash, out string warning)
        {
            return new Reader(data, start).Read(name, source, hash, out warning);
        }

        private sealed partial class Reader
        {
            private readonly bool _legacyBlocks, _shortStyle;
            internal Reader(byte[] data, int start) : this(data, false)
            {
                _position = start;
                _legacyBlocks = true;
                _shortStyle = start == 120;
            }

            // A 67 node stores a negative byte span including its tag. Coordinates
            // use the same two-bit reuse codes as 95 leaves, but the first count
            // is a number of scalar components, not a number of points.
            private MeshShape LegacyLeaf(int start)
            {
                if (Byte() != 0xff) throw new InvalidDataException("旧版 CGR 网格长度标记无效。");
                long end = start - (long)unchecked((int)UInt32());
                if (end > _end || end < start + 63) throw new InvalidDataException("旧版 CGR 网格长度越界。");
                int outer = _end;
                _end = (int)end;
                _leafCount++;
                try
                {
                    Skip(38);
                    if (Byte() != 0xff || Byte() != 0xff) throw new NotSupportedException("旧版 CGR 网格标记未适配。");
                    byte variant = Byte();
                    if (variant != 0 && (variant != 2 || Byte() != 0)) throw new NotSupportedException("旧版 CGR 网格类型未适配。");
                    int components = Count(), domains = Count();
                    Skip(13);
                    if (Byte() != 0 || components % 3 != 0) throw new InvalidDataException("旧版 CGR 坐标记录无效。");
                    int count = components / 3;
                    if (count == 0 && domains == 0) { _emptyLeafCount++; return null; }
                    if (count < 3 || count > 0x1000000 || count > 4L * (_end - _position) || domains < 1)
                        throw new InvalidDataException("旧版 CGR 顶点或面组数量无效。");
                    int bitmap = _position;
                    Skip((count + 3) / 4);
                    int values = checked((int)UInt32());
                    if (values > components) throw new InvalidDataException("旧版 CGR 坐标数量无效。");
                    Need(checked(values * 4));
                    int stop = _position + values * 4;
                    var vertices = new double[count][];
                    double x = 0, y = 0, z = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int code = (_data[bitmap + i / 4] >> (2 * (i % 4))) & 3;
                        if (code == 0) x = Float();
                        if (code == 0 || code == 3) y = Float();
                        if (code != 1) z = Float();
                        vertices[i] = new[] { x, y, z };
                    }
                    if (_position != stop || Byte() != 0) throw new InvalidDataException("旧版 CGR 坐标位图不匹配。");

                    // Two different normal layouts exist. Rebuild normals from
                    // the decoded triangles to avoid guessing corner bindings.
                    int normalComponents = Count();
                    if (normalComponents % 3 != 0) throw new InvalidDataException("旧版 CGR 法向数无效。");
                    int normals = normalComponents / 3;
                    if (normals > 0)
                    {
                        if (_legacyBlocks) Skip(checked(4 * normals + (normals + 7) / 8));
                        else Skip(checked(2 * Count() + (normals + 1) / 2));
                    }
                    Need(checked(domains * 47));
                    int width = count > 65535 ? 3 : count > 255 ? 2 : 1;
                    var faces = new List<int[]>();
                    var colors = new List<byte[]>();
                    for (int i = 0; i < domains; i++)
                    {
                        byte tag = Byte();
                        if (tag != 0x50 && tag != 0x51) throw new NotSupportedException("旧版 CGR 面组未适配。");
                        Skip(4);
                        int extra = Byte() | Byte() << 8;
                        Skip(40 + (extra == 0xffff ? 0 : extra));
                        int binding = Byte() << 8 | Byte();
                        int singles = Count(), strips = Count(), fans = Count();
                        byte orientation = Byte(), normal = Byte();
                        if ((binding != 0 && binding != 3) || (orientation != 1 && orientation != 255) ||
                            (normal != 0 && normal != 4)) throw new NotSupportedException("旧版 CGR 图元属性未适配。");
                        if (normal == 4) Skip(6);
                        Need(checked((singles * 3 + strips + fans) * width));
                        for (int k = 0; k < singles; k++)
                            faces.Add(new[] { LegacyIndex(width, count), LegacyIndex(width, count), LegacyIndex(width, count) });
                        LegacyRuns(strips, false, width, count, faces);
                        LegacyRuns(fans, true, width, count, faces);
                        if (Byte() != 0) throw new InvalidDataException("旧版 CGR 面组结束标记无效。");
                        var color = ReadFaceColor() ?? new byte[] { 192, 192, 192 };
                        while (colors.Count < faces.Count) colors.Add(color);
                    }
                    _faceCount += faces.Count;
                    if (faces.Count == 0) { _emptyLeafCount++; return null; }
                    var mesh = new MeshShape { instanceId = "leaf", vertices = vertices, triangles = faces.ToArray(),
                        rgb = colors.ToArray(), normals = new double[count][] };
                    return mesh.RemoveDegenerateTriangles();
                }
                finally
                {
                    // The trailing line and point representations have their
                    // own format and are inside the same bounded leaf.
                    _position = _end;
                    _end = outer;
                }
            }

            private int LegacyIndex(int width, int limit)
            {
                int n = 0;
                for (int i = 0; i < width; i++) n = (n << 8) | Byte();
                if (n >= limit) throw new InvalidDataException("旧版 CGR 三角面索引越界。");
                return n;
            }

            private void LegacyRuns(int runs, bool fan, int width, int count, List<int[]> faces)
            {
                if (runs == 0) return;
                Need(checked(runs * width));
                var lengths = new int[runs];
                for (int i = 0; i < runs; i++) lengths[i] = LegacyIndex(width, int.MaxValue);
                foreach (int length in lengths)
                {
                    if (length < 3) throw new InvalidDataException("旧版 CGR 三角带长度无效。");
                    Need(checked(length * width));
                    int a = LegacyIndex(width, count), b = LegacyIndex(width, count);
                    for (int i = 2; i < length; i++)
                    {
                        int c = LegacyIndex(width, count);
                        faces.Add(!fan && (i & 1) != 0 ? new[] { b, a, c } : new[] { a, b, c });
                        if (!fan) a = b;
                        b = c;
                    }
                }
            }
        }
    }
}
