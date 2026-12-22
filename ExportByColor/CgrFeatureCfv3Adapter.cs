using System;
using System.IO;
using System.Text;
using System.Threading;

namespace TxTools.ExportByColor
{
    public static partial class Cfv3Encoder
    {
        private static readonly byte[] FeatureSignature = { 255, 255, 2, 0, 1 };
        private const int FeatureBranchHeaderSize = 41;
        private const int FeatureDirectoryRecordSize = 86;
        private const int ExtentSize = 20;

        private static bool HasFeatureLeaf(byte[] data)
        {
            for (int p = 0; p + LeafHeaderSize + FeatureSignature.Length <= data.Length; p++)
                if (data[p] == 0x95 && data[p + 1] == 0xff && Matches(data, p + LeafHeaderSize, FeatureSignature))
                    return true;
            return false;
        }

        private static byte[] ReadFeatureStream(byte[] data, string name, int recordId)
        {
            RequireBytes(data, 0, Encoding.ASCII.GetBytes("V5_CFV2\0"), "线面 CGR 文件头");
            int directory = ReadFeatureBigEndian(data, 8);
            int size = ReadFeatureBigEndian(data, 12);
            RequireRange(data, directory, size, "CGR 目录");
            var label = Encoding.BigEndianUnicode.GetBytes(name + "\0");
            int end = directory + size;
            for (int index = directory; (index = IndexOf(data, label, index)) >= 0; index += label.Length)
            {
                int record = index + label.Length;
                if (record > end - FeatureDirectoryRecordSize) break;
                if (index < directory + 4 || ReadFeatureBigEndian(data, index - 4) != label.Length ||
                    ReadFeatureBigEndian(data, record + 4) != recordId) continue;
                int logicalSize = ReadFeatureBigEndian(data, record + 14);
                int count = ReadFeatureBigEndian(data, record + 82);
                int extentStart = record + FeatureDirectoryRecordSize;
                if (count < 1 || logicalSize < 1 || logicalSize > data.Length ||
                    count > (end - extentStart) / ExtentSize ||
                    ReadFeatureBigEndian(data, record) != FeatureDirectoryRecordSize + count * ExtentSize)
                    throw new InvalidDataException("线面 CGR 流目录无效：" + name);
                var result = new byte[logicalSize];
                int written = 0;
                for (int i = 0; i < count; i++)
                {
                    int extent = extentStart + i * ExtentSize;
                    int physical = ReadFeatureBigEndian(data, extent);
                    int length = ReadFeatureBigEndian(data, extent + 4);
                    if (physical < 64 || physical > directory - length || length > result.Length - written ||
                        length != ReadFeatureBigEndian(data, extent + 8) ||
                        written != ReadFeatureBigEndian(data, extent + 12))
                        throw new InvalidDataException("线面 CGR 流分段无效：" + name);
                    Buffer.BlockCopy(data, physical, result, written, length);
                    written += length;
                }
                if (written != result.Length) throw new InvalidDataException("线面 CGR 流长度不符：" + name);
                return result;
            }
            throw new InvalidDataException("线面 CGR 缺少流：" + name);
        }

        private static int ReadFeatureBigEndian(byte[] data, int offset)
        {
            RequireRange(data, offset, 4, "CGR 目录项");
            return checked((int)((uint)data[offset] << 24 | (uint)data[offset + 1] << 16 |
                (uint)data[offset + 2] << 8 | data[offset + 3]));
        }

        internal static byte[] EncodeFeatureStreams(byte[] scene, byte[] picks, string identity,
            out Cfv3EncodingStats stats, CancellationToken cancellation)
        {
            var reader = new FeatureSceneReader(scene, picks, cancellation);
            byte[] skeleton = reader.Pack();
            cancellation.ThrowIfCancellationRequested();
            // CATIA's native CFV3 export of the same feature CGR stores one
            // Skeleton extent and retains the complete SurfacicReps byte stream.
            byte[] result = WrapSingleExtent(skeleton, picks, identity);
            stats = new Cfv3EncodingStats
            {
                FeatureGeometryBridge = true,
                Leaves = reader.LeafCount,
                SkeletonBytes = skeleton.Length,
                SurfacicRepBytes = picks.Length,
                OutputBytes = result.Length
            };
            return result;
        }

        private sealed class FeatureSceneReader
        {
            private readonly byte[] _scene;
            private readonly byte[] _picks;
            private readonly CancellationToken _cancellation;
            private int _position;
            private int _pickPosition;
            internal int LeafCount { get; private set; }

            internal FeatureSceneReader(byte[] scene, byte[] picks, CancellationToken cancellation)
            {
                _scene = scene;
                _picks = picks;
                _cancellation = cancellation;
            }

            internal byte[] Pack()
            {
                using (var writer = new CatBitWriter())
                {
                    var prefix = (byte[])SceneStreamPrefix.Clone();
                    prefix[2] = 0; // Native CFV3 feature-scene root flags.
                    writer.WriteRaw(prefix);
                    WriteNode(writer, _scene.Length, 0);
                    if (_position != _scene.Length || LeafCount == 0 || _pickPosition != _picks.Length)
                        throw new InvalidDataException("线面 CGR 场景与选择流未完整匹配");
                    return writer.ToArray();
                }
            }

            private void WriteNode(CatBitWriter writer, int parentEnd, int depth)
            {
                _cancellation.ThrowIfCancellationRequested();
                if (depth > 16) throw new InvalidDataException("线面 CGR 场景层级超限");
                int start = _position;
                byte tag = Byte(parentEnd);
                _position = start;
                if (tag == 0x95)
                {
                    WriteFeatureLeaf(writer, parentEnd);
                    return;
                }
                if (tag != 0x62 && tag != 0xa3) throw new InvalidDataException("线面 CGR 场景节点无效");
                int end = parentEnd;
                long outputStart = writer.Length;
                if (tag == 0xa3)
                {
                    end = EnvelopeEnd(parentEnd, 2);
                    _position = start;
                }

                // A3 has the extended envelope followed by five scene option bytes.
                var header = new byte[tag == 0xa3 ? FeatureBranchHeaderSize + 5 : FeatureBranchHeaderSize];
                Need(header.Length, end);
                Buffer.BlockCopy(_scene, start, header, 0, header.Length);
                _position += header.Length;
                if (depth == 0)
                {
                    header[11] = 0;
                    Array.Clear(header, 16, 4);
                }
                if (tag == 0xa3) header[16] = 0;
                writer.WriteRaw(header);
                int children = CopyCount(writer, end, forceExtended: true);
                if (children > end - _position) throw new InvalidDataException("线面 CGR 子节点数无效");
                for (int i = 0; i < children; i++)
                {
                    if (Byte(end) != 0) throw new InvalidDataException("线面 CGR 子节点链接无效");
                    writer.WriteRaw(new byte[] { 0 });
                    WriteNode(writer, end, depth + 1);
                }
                if (tag != 0xa3) return;
                if (end - _position != 4 || BitConverter.ToSingle(_scene, _position) != 1)
                    throw new InvalidDataException("线面 CGR 场景比例无效");
                Copy(writer, 4, end);
                writer.PatchUInt32(outputStart + 2, checked((uint)(writer.Length - outputStart - 2)));
            }

            private void WriteFeatureLeaf(CatBitWriter writer, int parentEnd)
            {
                int start = _position;
                int end = EnvelopeEnd(parentEnd, 1);
                long outputStart = writer.Length;
                _position = start;
                Copy(writer, LeafHeaderSize, end);
                Need(FeatureSignature.Length, end);
                RequireBytes(_scene, _position, FeatureSignature, "线面叶签名");
                Copy(writer, FeatureSignature.Length, end);
                int vertices = CopyCount(writer, end);
                int normals = CopyCount(writer, end);
                if (vertices < 3 || vertices > 65536 || normals != vertices)
                    throw new InvalidDataException("线面 CGR 顶点数量无效");
                Copy(writer, 3, end);
                if (Byte(end) != 0) throw new InvalidDataException("线面 CGR 坐标编码无效");
                writer.WriteBit(0);
                Copy(writer, (vertices + 3) / 4, end);
                int coordinates = CopyCount(writer, end);
                if (coordinates > vertices * 3) throw new InvalidDataException("线面 CGR 坐标值数量无效");
                Copy(writer, coordinates * 4, end);
                int normalWords = CopyCount(writer, end);
                if (normalWords > normals * 2) throw new InvalidDataException("线面 CGR 法向值数量无效");
                Copy(writer, normalWords * 2 + (normals + 1) / 2, end);
                Copy(writer, 8, end); // Tolerance and primitive layout marker.
                int domains = CopyCount(writer, end);
                if (domains < 1 || domains > (end - _position) / 8)
                    throw new InvalidDataException("线面 CGR 面域数量无效");
                int outputWidth = BitLength(vertices);
                for (int i = 0; i < domains; i++)
                {
                    if ((i & 1023) == 0) _cancellation.ThrowIfCancellationRequested();
                    WriteFacePacket(writer, end, vertices, outputWidth);
                }
                for (int i = 0; i < domains; i++)
                {
                    Need(8, end);
                    if (_scene[_position] == 0xb0 && _scene[_position + 3] == 255)
                    {
                        Copy(writer, 8, end);
                        continue;
                    }
                    if (_scene[_position] != 0x30 || _scene[_position + 4] != 255)
                        throw new InvalidDataException("线面 CGR 面颜色无效");
                    if (_scene[_position + 3] == 255) Copy(writer, 8, end);
                    else
                    {
                        writer.WriteRaw(new byte[] { 0xb0, 4, 4, 255, _scene[_position + 3],
                            _scene[_position + 5], _scene[_position + 6], _scene[_position + 7] });
                        _position += 8;
                    }
                }
                while (_position < end)
                {
                    if (Byte(end) != 1 || Byte(end) != 1) throw new InvalidDataException("线面 CGR 边线组无效");
                    writer.WriteRaw(new byte[] { 1, 1 });
                    int lines = CopyCount(writer, end);
                    for (int i = 0; i < lines; i++)
                    {
                        if ((i & 1023) == 0) _cancellation.ThrowIfCancellationRequested();
                        if (Byte(end) != 2) throw new InvalidDataException("线面 CGR 边线类型无效");
                        writer.WriteRaw(new byte[] { 2 });
                        int points = CopyCount(writer, end);
                        if (points < 2) throw new InvalidDataException("线面 CGR 边线缺少端点");
                        WriteIndices(writer, points, vertices, outputWidth, end);
                    }
                    Copy(writer, 8, end); // Line graphic attributes.
                }
                writer.PatchUInt32(outputStart + 2, checked((uint)(writer.Length - outputStart - 1)));
                int pick = CopyCount(writer, parentEnd);
                if (pick != _pickPosition || pick > _picks.Length - 14 || _picks[pick] != 255)
                    throw new InvalidDataException("线面 CGR 选择记录位置无效");
                uint length = ReadUInt32LE(_picks, pick + 1);
                if (length < 14 || length > _picks.Length - pick)
                    throw new InvalidDataException("线面 CGR 选择记录长度无效");
                _pickPosition += (int)length;
                LeafCount++;
            }

            private void WriteFacePacket(CatBitWriter writer, int end, int vertices, int indexWidth)
            {
                if (Byte(end) != 1) throw new InvalidDataException("线面 CGR 面图元无效");
                byte flags = Byte(end);
                if (flags < 0x41 || flags > 0x47) throw new InvalidDataException("线面 CGR 面图元类型无效");
                int triangles = (flags & 1) == 0 ? 0 : Count(end);
                int strips = (flags & 2) == 0 ? 0 : Count(end);
                int fans = (flags & 4) == 0 ? 0 : Count(end);
                int total = Count(end);
                long count = triangles * 3L;
                if (count + 3L * (strips + (long)fans) > total)
                    throw new InvalidDataException("线面 CGR 面索引数量无效");
                var lengths = new int[strips + fans];
                bool unpack = false;
                for (int i = 0; i < lengths.Length; i++)
                {
                    int points = Count(end);
                    if (points < 3) throw new InvalidDataException("线面 CGR 条带顶点数量无效");
                    lengths[i] = points;
                    unpack |= points >= 1 << indexWidth;
                    count += points;
                }
                if (count != total) throw new InvalidDataException("线面 CGR 面索引计数不匹配");
                if (unpack)
                {
                    // V2 uses Compact lengths, while CFV3 uses the index bit
                    // width. A strip can revisit vertices and exceed that width.
                    int triangleCount = checked(triangles + (total - triangles * 3) - lengths.Length * 2);
                    writer.WriteRaw(new byte[] { 1, 0x41 });
                    writer.WriteRaw(EncodeCompact(triangleCount, false));
                    writer.WriteRaw(EncodeCompact(checked(triangleCount * 3), false));
                    WriteIndices(writer, checked(triangles * 3), vertices, indexWidth, end);
                    for (int i = 0; i < lengths.Length; i++)
                    {
                        uint a = ReadIndex(vertices, end), b = ReadIndex(vertices, end);
                        for (int k = 2; k < lengths[i]; k++)
                        {
                            uint c = ReadIndex(vertices, end);
                            bool reverse = i < strips && (k & 1) != 0;
                            writer.WriteBits(reverse ? b : a, indexWidth);
                            writer.WriteBits(reverse ? a : b, indexWidth);
                            writer.WriteBits(c, indexWidth);
                            if (i < strips) a = b;
                            b = c;
                        }
                    }
                    return;
                }
                writer.WriteRaw(new byte[] { 1, flags });
                if ((flags & 1) != 0) writer.WriteRaw(EncodeCompact(triangles, false));
                if ((flags & 2) != 0) writer.WriteRaw(EncodeCompact(strips, false));
                if ((flags & 4) != 0) writer.WriteRaw(EncodeCompact(fans, false));
                writer.WriteRaw(EncodeCompact(total, false));
                foreach (int length in lengths) writer.WriteBits((uint)length, indexWidth);
                WriteIndices(writer, total, vertices, indexWidth, end);
            }

            private void WriteIndices(CatBitWriter writer, int count, int vertexCount, int outputWidth, int end)
            {
                if (count > (end - _position) / (vertexCount > 255 ? 2 : 1))
                    throw new InvalidDataException("线面 CGR 图元索引数据截断");
                for (int i = 0; i < count; i++)
                    writer.WriteBits(ReadIndex(vertexCount, end), outputWidth);
            }

            private uint ReadIndex(int vertexCount, int end)
            {
                int index = Byte(end);
                if (vertexCount > 255) index = (index << 8) | Byte(end);
                if (index >= vertexCount) throw new InvalidDataException("线面 CGR 顶点索引越界");
                return (uint)index;
            }

            private int EnvelopeEnd(int parentEnd, int relative)
            {
                Need(6, parentEnd);
                int start = _position;
                if (_scene[start + 1] != 255) throw new InvalidDataException("线面 CGR 封装头无效");
                long end = (long)start + relative + ReadUInt32LE(_scene, start + 2);
                if (end < start + LeafHeaderSize || end > parentEnd)
                    throw new InvalidDataException("线面 CGR 封装长度无效");
                return (int)end;
            }

            private int CopyCount(CatBitWriter writer, int end, bool forceExtended = false)
            {
                int start = _position;
                int count = Count(end);
                if (forceExtended) writer.WriteRaw(EncodeCompact(count, true));
                else writer.WriteRaw(_scene, start, _position - start);
                return count;
            }

            private int Count(int end)
            {
                byte value = Byte(end);
                if (value != 255) return value;
                Need(4, end);
                int count = checked((int)ReadUInt32LE(_scene, _position));
                _position += 4;
                return count;
            }

            private byte Byte(int end)
            {
                Need(1, end);
                return _scene[_position++];
            }

            private void Copy(CatBitWriter writer, int size, int end)
            {
                Need(size, end);
                writer.WriteRaw(_scene, _position, size);
                _position += size;
            }

            private void Need(int size, int end)
            {
                if (size < 0 || size > end - _position)
                    throw new InvalidDataException("线面 CGR 场景数据截断");
            }
        }
    }
}
