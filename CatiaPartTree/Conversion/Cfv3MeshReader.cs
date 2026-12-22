using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TxTools.CatiaPartTree.Conversion
{
    // UVR geometry in a 3DXML archive is stored as a CFV3 Skeleton stream.
    // Raw bytes and a single persistent little-endian bit stream are interleaved.
    internal static partial class Cfv3MeshReader
    {
        private static readonly byte[] SkeletonName = Encoding.BigEndianUnicode.GetBytes("Skeleton\0");

        // Both compact and packed face styles occupy eight bytes. Callers
        // check against their own leaf boundary before reading the record.
        internal static byte[] FaceColor(byte[] data, int offset)
        {
            byte style = data[offset];
            if ((style == 0x20 || style == 0x30 || style == 0xa0 || style == 0xb0) &&
                data[offset + 1] == 4 && data[offset + 2] == 4)
            {
                byte slot = data[offset + 3], alpha = data[offset + 4];
                // The unbound style has no RGB. ExportByColor's compact/line CGR
                // stores opacity in slot 3, packed 3DRep uses slot 4 with flag 0x80.
                if (slot == 0xfd && BitConverter.ToUInt32(data, offset + 4) == 0xff) return null;
                if (slot == 0xff || ((style & 0x80) == 0 && alpha == 255))
                {
                    byte opacity = slot == 0xff ? alpha : slot;
                    byte r = data[offset + 7], g = data[offset + 6], b = data[offset + 5];
                    return opacity == 255 ? new[] { r, g, b } : new[] { r, g, b, opacity };
                }
            }
            throw new NotSupportedException("CGR 面颜色布局未适配：" + style.ToString("X2") +
                "（offset=" + offset + "）");
        }

        private static int BigEndian(byte[] data, int offset)
        {
            if (offset < 0 || offset > data.Length - 4) throw new InvalidDataException("CFV3 目录截断");
            return data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3];
        }

        private static byte[] Skeleton(byte[] data)
        {
            int directory = BigEndian(data, 8), length = BigEndian(data, 12);
            if (directory < 64 || length < 54 || (long)directory + length > data.Length)
                throw new InvalidDataException("CFV3 目录范围无效");
            int end = directory + length, record = -1;
            for (int offset = directory + 4; offset <= end - SkeletonName.Length - 54; offset++)
            {
                if (data[offset] != 0 || data[offset + 1] != 'S' || BigEndian(data, offset - 4) != SkeletonName.Length)
                    continue;
                if (!SkeletonName.SequenceEqual(new ArraySegment<byte>(data, offset, SkeletonName.Length))) continue;
                if (record >= 0) throw new InvalidDataException("CFV3 有多个 Skeleton 记录");
                record = offset + SkeletonName.Length;
            }
            if (record < 0) throw new InvalidDataException("CFV3 缺少 Skeleton 流");
            int size = BigEndian(data, record), logicalSize = BigEndian(data, record + 14);
            int extents = BigEndian(data, record + 30);
            if (data[record + 8] != 0 || data[record + 9] != 2 || extents < 1 ||
                size != 34L + 20L * extents || size > end - record || logicalSize < 1 || logicalSize > data.Length)
                throw new InvalidDataException("CFV3 Skeleton 记录无效");
            var result = new byte[logicalSize];
            int position = 0;
            for (int i = 0; i < extents; i++)
            {
                int extent = record + 34 + 20 * i, start = BigEndian(data, extent), count = BigEndian(data, extent + 4);
                if (start < 64 || count < 0 || count != BigEndian(data, extent + 8) ||
                    position != BigEndian(data, extent + 12) || (long)start + count > data.Length || count > logicalSize - position)
                    throw new InvalidDataException("CFV3 Skeleton extent 范围无效");
                Buffer.BlockCopy(data, start, result, position, count);
                position += count;
            }
            if (position != logicalSize) throw new InvalidDataException("CFV3 Skeleton 长度不匹配");
            return result;
        }

        private sealed class SceneNode
        {
            internal Frame12 Local;
            internal MeshShape Mesh;
            internal byte? Opacity;
            internal readonly List<SceneNode> Children = new List<SceneNode>();
        }

        private sealed partial class Reader
        {
            private static readonly double[] Identity = Frame12.Identity.Components;
            private readonly byte[] _data;
            private readonly bool _packed;
            private readonly Dictionary<int, SceneNode> _references = new Dictionary<int, SceneNode>();
            private int _position, _end, _bitsLeft, _expanded;
            private uint _word;
            private int _leafCount, _faceCount, _emptyLeafCount;
            private bool _packedStateLost;
            private int _skippedMeshLeaves, _skippedAuxiliarySections, _partialLeaves, _skippedReferences;
            private int _skippedInvalidFaces, _fallbackNormals;
            private string _firstLeafIssue;

            internal Reader(byte[] data, bool packed) { _data = data; _packed = packed; _end = data.Length; }

            private void Need(int count)
            {
                if (count < 0 || count > _end - _position) throw new InvalidDataException("CFV3 Skeleton 数据截断");
            }
            private void Skip(int count) { Need(count); _position += count; }
            private byte Byte() { Need(1); return _data[_position++]; }
            private uint UInt32() { Need(4); uint result = BitConverter.ToUInt32(_data, _position); _position += 4; return result; }
            private int Count() { byte value = Byte(); return value == 0xff ? checked((int)UInt32()) : value; }
            private double Float(bool requireFinite = true)
            {
                Need(4); float value = BitConverter.ToSingle(_data, _position); _position += 4;
                if (requireFinite && (float.IsNaN(value) || float.IsInfinity(value))) throw new InvalidDataException("CFV3 浮点值无效");
                return value;
            }
            private int Bits(int count)
            {
                if (_bitsLeft >= count)
                {
                    int result = (int)(_word & ((1u << count) - 1));
                    _word >>= count;
                    _bitsLeft -= count;
                    return result;
                }
                int lowBits = _bitsLeft;
                uint low = _word;
                _word = UInt32();
                int highBits = count - lowBits;
                int value = (int)(low | ((_word & ((1u << highBits) - 1)) << lowBits));
                _word >>= highBits;
                _bitsLeft = 32 - highBits;
                return value;
            }

            internal MeshShape Read(string name, string source, string hash, out string warning)
            {
                var root = Node(0);
                int remaining = _end - _position;
                if (_legacyBlocks)
                {
                    // Block-aligned files pad the last page with zeroes.
                    while (_position < _end && _data[_position] == 0) _position++;
                    remaining = _end - _position;
                }
                // Compact V5 MainDataStream can carry the same float scale
                // trailer as packed Skeleton, instead of a one-byte terminator.
                if (remaining == 4 && Float() != 1)
                    throw new NotSupportedException("CGR 使用未支持的场景比例");
                if (!_packed && remaining == 1 && Byte() != 0)
                    throw new NotSupportedException("CGR SceneGraph 结束标记未适配");
                if (_position != _end) throw new NotSupportedException("CGR 场景流含未解析的节点数据");
                var vertices = new List<double[]>();
                var normals = new List<double[]>();
                var triangles = new List<int[]>();
                var colors = new List<byte[]>();
                var leafEnds = new List<int>();
                void Append(SceneNode node, Frame12 parent, int depth, byte? inheritedOpacity)
                {
                    if (depth > 100 || ++_expanded > 100000)
                        throw new InvalidDataException("CFV3 场景引用展开数或层级超限");
                    var frame = node.Local == null ? parent : parent == null ? node.Local : parent.ThenChild(node.Local);
                    // A reference can occur under several different instance styles.
                    // Resolve each path independently without editing the shared mesh.
                    byte? opacity = inheritedOpacity ?? node.Opacity;
                    var mesh = node.Mesh;
                    if (mesh != null && frame != null)
                    {
                        int collapsed;
                        mesh = mesh.BakeInstanceForJt(frame, out collapsed);
                    }
                    if (mesh != null)
                    {
                        int first = vertices.Count;
                        vertices.AddRange(mesh.vertices);
                        normals.AddRange(mesh.normals);
                        foreach (var t in mesh.triangles) triangles.Add(new[] { first + t[0], first + t[1], first + t[2] });
                        if (!opacity.HasValue) colors.AddRange(mesh.rgb);
                        else
                        {
                            var styles = new Dictionary<int, byte[]>();
                            foreach (byte[] color in mesh.rgb)
                            {
                                int key = color[0] | color[1] << 8 | color[2] << 16;
                                if (!styles.TryGetValue(key, out var style))
                                {
                                    style = opacity == 255 ? new[] { color[0], color[1], color[2] }
                                        : new[] { color[0], color[1], color[2], opacity.Value };
                                    styles.Add(key, style);
                                }
                                colors.Add(style);
                            }
                        }
                        leafEnds.Add(triangles.Count);
                    }
                    foreach (var child in node.Children) Append(child, frame, depth + 1, opacity);
                }
                Append(root, null, 0, null);
                string issue = LeafIssueDetails();
                if (triangles.Count == 0)
                {
                    if (_skippedMeshLeaves != 0)
                        throw new NotSupportedException("CFV3 网格未完整解码，无法确认是否有可转换的三角面。" + issue);
                    if (!_packed && _faceCount == 0 && !_hasAlternateFaces && issue == null)
                        throw new NoFaceMeshException();
                    throw new NotSupportedException("CFV3 表示中没有可转换的三角面（叶=" + _leafCount +
                        "，面=" + _faceCount + "，空叶=" + _emptyLeafCount + "）" +
                        (issue == null ? "" : "。" + issue));
                }
                var notices = new List<string>();
                if (issue != null) notices.Add("CFV3 仅导出已解码的面几何。" + issue);
                if (_skippedInvalidFaces != 0) notices.Add("已跳过 " + _skippedInvalidFaces + " 个索引越界或坐标无效的三角面。");
                if (_fallbackNormals != 0) notices.Add(_fallbackNormals + " 个网格块的顶点法向未识别，已从有效面重算法向。");
                warning = notices.Count == 0 ? null : string.Join(" ", notices);
                var result = new MeshShape { name = name, instanceId = "source/1", sourceFile = source, sourceSha256 = hash, leafEnds = leafEnds,
                    vertices = vertices.ToArray(), triangles = triangles.ToArray(), rgb = colors.ToArray(), normals = normals.ToArray(),
                    nativeNormalBindings = normals.All(value => value != null) };
                result.Validate();
                result.FillMissingNormals();
                return result;
            }

            private string LeafIssueDetails()
            {
                if (_firstLeafIssue == null) return null;
                return "跳过辅助区 " + _skippedAuxiliarySections + " 个、网格叶 " + _skippedMeshLeaves +
                    " 个、场景引用 " + _skippedReferences + " 个，部分恢复网格叶 " + _partialLeaves +
                    " 个。首个问题：" + _firstLeafIssue;
            }

            private void RecordLeafIssue(Exception error)
            {
                if (_firstLeafIssue == null) _firstLeafIssue = error.Message;
                if (_packed) _packedStateLost = true;
            }

            private static bool IsLeafFormatError(Exception error) =>
                error is InvalidDataException || error is NotSupportedException || error is OverflowException;

            // The inheritance mask is a compact unsigned integer. CATIA expands
            // the common header by four bytes for SetRealOpacity(..., 1).
            private byte? ReadStyle()
            {
                uint mask = Byte();
                if (mask == 0xff) mask = UInt32();
                byte state = Byte();
                Skip(3);
                byte opacity = Byte();
                Skip(29);
                return (mask & 0x1000) != 0 || (state & 0x80) != 0 ? (byte?)opacity : null;
            }

            private SceneNode Node(int depth)
            {
                if (depth > 100) throw new InvalidDataException("CFV3 场景层级超限");
                int start = _position;
                byte tag = Byte();
                if (tag == 0x95)
                {
                    var leaf = new SceneNode();
                    leaf.Mesh = Leaf(start, leaf);
                    return leaf;
                }
                if (!_packed && tag == 0x67) return new SceneNode { Mesh = LegacyLeaf(start) };
                if (tag == 0x64 || tag == 0x78 || tag == 0x73 || (_packed && tag == 0xa1) ||
                    (_legacyBlocks && (tag == 0x71 || tag == 0x74)))
                {
                    SkipNonMeshNode(start, tag);
                    return new SceneNode();
                }
                var node = new SceneNode();
                int restoreEnd = -1;
                if (tag == 0xa3)
                {
                    // The size field is relative to the tag/prefix. Root A3 scenes
                    // cover the whole stream; nested A3 scenes cover only their own
                    // payload and may carry trailing scene data.
                    int size = Count();
                    long a3End = (long)start + 2 + size;
                    if (a3End > _end || a3End < start + 41)
                        throw new InvalidDataException("CFV3 A3 场景长度超出父场景（offset=" + start +
                            ", size=" + size + ", end=" + _end + "）");
                    if (a3End < _end)
                    {
                        restoreEnd = _end;
                        _end = (int)a3End;
                    }
                    Skip(start + 6 - _position);
                    node.Opacity = ReadStyle();
                    if (!TryReadPackedSceneMaterial())
                    {
                        int header = Count();
                        // The short header layout stores its flags in four raw bytes.
                        if (header != 0x0103 && !(_packed && header == 0 && UInt32() == 0x0100))
                            throw new NotSupportedException("CFV3 A3 场景头变体未适配（offset=" + start +
                                ", value=" + header + "）");
                    }
                }
                else if (tag == 0x62 || (_legacyBlocks && tag == 0x70))
                {
                    // Legacy annotation groups have a shorter bounding record,
                    // then the same transform and child links as a scene group.
                    bool annotation = tag == 0x70;
                    if (annotation) Skip(30);
                    else if (_packed) node.Opacity = ReadStyle();
                    else
                    {
                        // Some compact CATPart scenes use a four-byte prefix
                        // before the style, extending the node by three bytes.
                        bool extended = _end - start >= 44 && (_legacyBlocks || BitConverter.ToUInt32(_data, start + 1) == 0) &&
                            _data[start + 7] == 4 && _data[start + 39] == 0xff &&
                            (_data[start + 40] == 3 || _data[start + 40] == 0xff);
                        if (extended) Skip(38);
                        else node.Opacity = ReadStyle();
                        if (extended && _shortStyle) Skip(4);
                    }
                    if (annotation || (!_shortStyle && !TryReadPackedSceneMaterial()))
                    {
                        if (!annotation) Skip(4);
                        byte matrixFlag = Byte();
                        if (matrixFlag == 1)
                        {
                            var m = new double[16];
                            for (int i = 0; i < m.Length; i++) m[i] = Float();
                            if (m[3] != 0 || m[7] != 0 || m[11] != 0 || m[15] != 1)
                                throw new NotSupportedException("CFV3 使用非仿射场景变换（offset=" + start + "）");
                            var values = new[] { m[0], m[1], m[2], m[4], m[5], m[6], m[8], m[9], m[10], m[12], m[13], m[14] };
                            if (!values.SequenceEqual(Identity)) node.Local = new Frame12(values);
                        }
                        else if (matrixFlag != 0) throw new NotSupportedException("CFV3 场景变换标志未适配：" + matrixFlag +
                            "（offset=" + start + "）");
                    }
                }
                else throw new NotSupportedException("CFV3 场景节点未适配：" + tag.ToString("X2") +
                    "（offset=" + start + "）");
                int count = Count();
                Need(count);
                for (int i = 0; i < count; i++)
                {
                    byte link = Byte();
                    if (link == 0) { node.Children.Add(Node(depth + 1)); continue; }
                    if (link != 1 && link != 2) throw new NotSupportedException("CFV3 场景引用标志未适配：" + link);
                    int id = Count();
                    if (!_references.TryGetValue(id, out var child))
                    {
                        if (link == 2)
                        {
                            _skippedReferences++;
                            if (_firstLeafIssue == null) _firstLeafIssue = "CFV3 场景引用不存在：" + id;
                            continue;
                        }
                        child = Node(depth + 1);
                        _references.Add(id, child);
                    }
                    node.Children.Add(child);
                }
                if (restoreEnd >= 0)
                {
                    if (_position > _end)
                        throw new InvalidDataException("CFV3 A3 子场景长度溢出（offset=" + start + "）");
                    _position = _end;
                    _end = restoreEnd;
                }
                return node;
            }

            private void SkipNonMeshNode(int start, byte tag)
            {
                // Analytic points and curves are length-delimited byte records and
                // do not use the shared mesh bit stream. A1 wraps a group of primitives.
                bool group = tag == 0xa1;
                if (Byte() != 0xff)
                    throw new NotSupportedException("CFV3 点线节点长度标记未适配（offset=" + start + "）");
                int size = unchecked((int)UInt32());
                // Point, text and curve variants 64/71/78 include the tag in a negated span.
                long end = tag == 0x64 || tag == 0x71 || tag == 0x78 ? (long)start - size : (long)start + 2 + size;
                if (end <= _position || end > _end)
                    throw new InvalidDataException("CFV3 点线节点长度超出父场景（offset=" + start + "）");
                if (group)
                {
                    // The nested primitive envelope must end with its outer group.
                    int payload = _position;
                    if (end - payload <= 5 || Byte() != 0xff ||
                        payload + 1L - unchecked((int)UInt32()) != end)
                        throw new NotSupportedException("CFV3 点线组结构未适配（offset=" + start + "）");
                }
                _position = (int)end;
            }

            private bool TryReadPackedSceneMaterial()
            {
                if (_end - _position < 5) return false;
                byte prefix = _data[_position];
                uint flags = BitConverter.ToUInt32(_data, _position + 1);
                bool hasAppearanceSlot;
                if (prefix == 0xff && (flags == 0x00010103 || flags == 0x01010103 || (!_packed && flags == 0x01010003)))
                    hasAppearanceSlot = (flags >> 24) != 0;
                else if (_packed && prefix == 0 && flags == 0x01010100)
                    hasAppearanceSlot = true;
                else return false;
                Skip(5);
                ReadSceneMaterial(hasAppearanceSlot);
                return true;
            }

            private void ReadSceneMaterial(bool hasAppearanceSlot)
            {
                // Scene appearance precedes the children. JT stores face RGBA,
                // so consume the environment image and its sampling parameters without applying them.
                if (hasAppearanceSlot) Count();
                if (Byte() != 1) throw new NotSupportedException("CFV3 场景材质头未适配");
                Skip(15 * sizeof(float));
                byte mapFlag = Byte(), imageFlag = Byte();
                if (mapFlag == 0 && imageFlag == 0)
                {
                    if (Byte() != 1 || Byte() != 1 || Byte() != 5 || Byte() != 0 || Byte() > 1 || Byte() > 1)
                        throw new NotSupportedException("CFV3 无环境贴图材质参数未适配");
                }
                else if (mapFlag == 1 && imageFlag == 1) ReadEnvironmentMap();
                else
                    throw new NotSupportedException("CFV3 场景环境贴图标志未适配");
                Skip(19 * sizeof(float) + 3);
            }

            private void ReadEnvironmentMap()
            {
                Count(); // Environment map reference.
                Need(1);
                if (_data[_position] == 0xff)
                {
                    // The image is embedded on its first use. Later slots may reference it.
                    // Older compact images omit the format byte before the width.
                    Need(6);
                    bool legacyImage = !_packed && BitConverter.ToUInt32(_data, _position) == 0xda01ffff &&
                        _data[_position + 4] == 0xfa && _data[_position + 5] == 0xff;
                    Skip(legacyImage ? 5 : 6);
                    int width = Count(), height = Count(), bytes = Count();
                    if (width == 0 || height == 0 || bytes % 4 != 0 || (long)width * height != bytes / 4)
                        throw new InvalidDataException("CFV3 场景环境贴图长度无效");
                    if (Byte() != 3 || Byte() != 1) throw new NotSupportedException("CFV3 场景环境贴图布局未适配");
                    Skip(2 * sizeof(float));
                    Skip(bytes);
                    Skip(Count()); // Environment image name.
                }
                if (Byte() != 0 || Byte() != 0 || Byte() != 1 || Byte() != 5 || Byte() != 3 || Byte() > 1 || Byte() > 1)
                    throw new NotSupportedException("CFV3 场景环境贴图参数未适配");
            }

            private MeshShape Leaf(int start, SceneNode leaf)
            {
                _leafCount++;
                if (Byte() != 0xff) throw new NotSupportedException("CFV3 网格叶头未适配");
                int end = checked(start + 1 + (int)UInt32());
                int sceneEnd = _end;
                if (end > sceneEnd || end < _position) throw new InvalidDataException("CFV3 网格叶范围无效");
                _end = end;
                MeshShape mesh = null;
                // A leaf's byte envelope can be traversed without consuming packed bits.
                // Later packed leaves depend on the previous index stream, so only their
                // envelopes and scene references remain readable after losing that state.
                if (_packedStateLost) _skippedMeshLeaves++;
                else
                {
                    try
                    {
                        leaf.Opacity = ReadStyle();
                        mesh = ReadLeaf();
                    }
                    catch (Exception error) when (IsLeafFormatError(error))
                    {
                        _skippedMeshLeaves++;
                        RecordLeafIssue(error);
                    }
                }
                _position = end;
                _end = sceneEnd;
                Count(); // SurfacicReps pick offset.
                return mesh;
            }

            private MeshShape ReadLeaf()
            {
                int partialLeaves = _partialLeaves;
                var mesh = ReadLeafFaces(out int indexWidth);
                if (_partialLeaves != partialLeaves) return mesh;
                try
                {
                    if (_packed) ReadLineDomains(indexWidth);
                    else if (_position < _end && Byte() != 1)
                        throw new NotSupportedException("CFV3 网格叶附加数据未适配");
                }
                catch (Exception error) when (IsLeafFormatError(error))
                {
                    _skippedAuxiliarySections++;
                    RecordLeafIssue(error);
                }
                return mesh;
            }

            private MeshShape ReadLeafFaces(out int indexWidth)
            {
                Need(8);
                if (Byte() != 0xff || Byte() != 0xff) throw new NotSupportedException("CFV3 网格叶标志未适配");
                byte variant = Byte(), reserved = Byte(), hasVertices = Byte();
                if ((variant != 0 && variant != 2) || reserved != 0)
                    throw new NotSupportedException("CFV3 网格叶类型未适配：" + variant);
                if (variant == 2 && hasVertices == 0)
                {
                    if (_packed) ReadUnindexedLineLeaf();
                    else _position = _end;
                    indexWidth = 0;
                    _emptyLeafCount++;
                    return null;
                }
                if (hasVertices != 1) throw new NotSupportedException("CFV3 网格叶顶点标志未适配：" + hasVertices);
                int nv = Count(), nn = Count();
                if (nv == 0 || nv > (_end - _position) * 4L || nn > (_end - _position) * 2L)
                    throw new InvalidDataException("CFV3 顶点或法向数量无效");
                if (Byte() != 0 || Byte() != 0 || Byte() != 0) throw new NotSupportedException("CFV3 顶点前缀未适配");
                int raw = _packed ? Bits(1) : Byte();
                if (raw > 1) throw new NotSupportedException("CGR 顶点编码标志未适配");
                var points = Coordinates(nv, raw != 0);
                var finitePoints = points.Select(MeshShape.IsFiniteVector).ToArray();
                var vertexNormals = Normals(nn, !_packed && variant == 0);
                Skip(sizeof(float)); // The source tessellation tolerance does not affect the decoded mesh.
                int width = 0;
                if (_packed)
                    for (int n = nv; n > 0; n >>= 1) width++;
                else width = nv > 65535 ? 24 : nv > 255 ? 16 : 8;
                indexWidth = width;

                int alternateDomains = Count();
                Need(alternateDomains);
                for (int i = 0; i < alternateDomains; i++)
                {
                    // Alternate meshes precede the primary face domains and share the index bit stream.
                    ReadFaceDomain(width, out _, keepFaces: false);
                    Skip(sizeof(float)); // Per-alternate parameter.
                    ReadFaceColor();
                }
                byte transition = Byte();
                if (transition < 1 || transition > 5 || Byte() != 2 || Byte() != 10)
                    throw new NotSupportedException("CGR 图元布局未适配");
                int domains = Count();
                Need(domains);
                var groups = new List<int[]>[domains];
                var domainNormals = new double[domains][];
                int decodedDomains = 0;
                bool paletteReadable = true;
                try
                {
                    for (; decodedDomains < domains; decodedDomains++)
                    {
                        groups[decodedDomains] = ReadFaceDomain(width, out domainNormals[decodedDomains]);
                        _faceCount += groups[decodedDomains].Count;
                    }
                }
                catch (Exception error) when (decodedDomains != 0 && IsLeafFormatError(error))
                {
                    paletteReadable = false;
                    _partialLeaves++;
                    RecordLeafIssue(error);
                }
                var vertices = new List<double[]>();
                var normals = new List<double[]>();
                var triangles = new List<int[]>();
                var colors = new List<byte[]>();
                var byCorner = new Dictionary<(int Point, int NormalDomain), int>();
                var defaultColor = new byte[] { 192, 192, 192 };
                for (int i = 0; i < decodedDomains; i++)
                {
                    var color = defaultColor;
                    if (paletteReadable)
                    {
                        try { color = ReadFaceColor() ?? defaultColor; }
                        catch (Exception error) when (IsLeafFormatError(error))
                        {
                            paletteReadable = false;
                            _partialLeaves++;
                            RecordLeafIssue(error);
                        }
                    }
                    var normal = domainNormals[i];
                    foreach (var face in groups[i])
                    {
                        if (face[0] >= nv || face[1] >= nv || face[2] >= nv ||
                            !finitePoints[face[0]] || !finitePoints[face[1]] || !finitePoints[face[2]])
                        {
                            _skippedInvalidFaces++;
                            continue;
                        }
                        if (face[0] == face[1] || face[1] == face[2] || face[2] == face[0]) continue;
                        var triangle = new int[3];
                        for (int corner = 0; corner < 3; corner++)
                        {
                            int point = face[corner];
                            var key = (point, normal == null ? -1 : i);
                            if (!byCorner.TryGetValue(key, out int index))
                            {
                                index = vertices.Count;
                                byCorner.Add(key, index);
                                vertices.Add(points[point]);
                                normals.Add(normal ?? (nn == nv ? vertexNormals?[point] : null));
                            }
                            triangle[corner] = index;
                        }
                        triangles.Add(triangle);
                        colors.Add(color);
                    }
                }
                if (triangles.Count == 0) { _emptyLeafCount++; return null; }
                var leaf = new MeshShape { instanceId = "leaf", vertices = vertices.ToArray(),
                    triangles = triangles.ToArray(), rgb = colors.ToArray(), normals = normals.ToArray() };
                var filtered = leaf.RemoveDegenerateTriangles();
                if (filtered == null) _emptyLeafCount++;
                return filtered;
            }

            private bool _hasAlternateFaces;

            private List<int[]> ReadFaceDomain(int width, out double[] normal, bool keepFaces = true)
            {
                byte opcode = Byte();
                int alternateLimit = int.MaxValue;
                if (!_packed && !keepFaces && opcode == 4)
                {
                    // Reduced LODs can specify a smaller vertex range using
                    // the primary index width, then narrow their own indices.
                    alternateLimit = Index();
                    if (alternateLimit == 0) throw new InvalidDataException("CGR 备用网格顶点数无效");
                    width = alternateLimit > 65535 ? 24 : alternateLimit > 255 ? 16 : 8;
                }
                else if (opcode != 1)
                    throw new NotSupportedException("CFV3 图元标志未适配（offset=" + (_position - 1) + "）");
                byte flags = Byte();
                // Packed triangle lists can omit bit 6. An empty 0x40 domain still has a style record.
                if ((flags < 0x40 || flags > 0x4f) && (!_packed || flags != 1))
                    throw new NotSupportedException("CFV3 图元类型未适配：" + flags.ToString("X2"));
                int singles = (flags & 1) == 0 ? 0 : Count();
                int strips = (flags & 2) == 0 ? 0 : Count();
                int fans = (flags & 4) == 0 ? 0 : Count();
                int total = Count();
                normal = (flags & 8) == 0 ? null : Unit(Float(false), Float(false), Float(false));
                long minimumBits = total * (long)width + (strips + (long)fans) * (_packed ? width : 8);
                if (minimumBits > (_end - _position) * 8L + _bitsLeft || singles * 3L > total)
                    throw new InvalidDataException("CFV3 图元计数无效");
                var lengths = new int[checked(strips + fans)];
                long consumed = singles * 3L;
                // Some compact writers use the same big-endian width as the
                // vertex indices for every strip/fan length (00 06, 00 06...).
                bool fixedWidth = !_packed && width > 8 && lengths.Length != 0 && _data[_position] == 0;
                for (int j = 0; j < lengths.Length; j++)
                {
                    lengths[j] = fixedWidth ? Index() : _packed ? Bits(width) : Count();
                    consumed += lengths[j];
                }
                if (total != consumed) throw new InvalidDataException("CFV3 三角索引计数不一致");
                int Index()
                {
                    int index;
                    if (_packed) index = Bits(width);
                    else
                    {
                        index = Byte();
                        for (int k = 8; k < width; k += 8) index = index << 8 | Byte();
                    }
                    return index;
                }
                if (!keepFaces)
                {
                    if (total != 0) _hasAlternateFaces = true;
                    for (int j = 0; j < total; j++)
                        if (Index() >= alternateLimit)
                            throw new InvalidDataException("CGR 备用网格索引越界");
                    return null;
                }
                var faces = new List<int[]>();
                for (int j = 0; j < singles; j++) faces.Add(new[] { Index(), Index(), Index() });
                for (int j = 0; j < lengths.Length; j++)
                {
                    if (lengths[j] < 3)
                    {
                        for (int k = 0; k < lengths[j]; k++) Index();
                        continue;
                    }
                    int a = Index(), b = Index();
                    for (int k = 2; k < lengths[j]; k++)
                    {
                        int c = Index();
                        faces.Add(j < strips && (k & 1) != 0 ? new[] { b, a, c } : new[] { a, b, c });
                        if (j < strips) a = b;
                        b = c;
                    }
                }
                return faces;
            }

            private byte[] ReadFaceColor()
            {
                Skip(8);
                return FaceColor(_data, _position - 8);
            }

            private void ReadLineDomains(int indexWidth)
            {
                // Lines are not exported as faces, but their indices share the bit stream
                // with triangle indices and the coordinate mode of subsequent leaves.
                while (_position < _end)
                {
                    if (Byte() != 1) throw new NotSupportedException("CFV3 轮廓线组标志未适配");
                    Byte(); // Line domain attribute.
                    ReadLinePrimitives(Count(), indexWidth);
                    int styleStart = _position;
                    byte styleTag = Byte(), style = Byte(), attributes = Byte();
                    // These line styles share the same five-byte payload.
                    bool supported = ((style == 0x14 || style == 0x24 || style == 0x94) && attributes == 4) ||
                        (style == 0x74 && (attributes == 7 || attributes == 0x0b)) ||
                        (style == 0x14 && attributes == 0x10) || (style == 0x24 && attributes == 8);
                    if (styleTag != 0x10 || !supported)
                        throw new NotSupportedException("CFV3 轮廓线样式未适配（offset=" + styleStart + "）");
                    Skip(5); // Line style payload.
                }
            }

            private void ReadUnindexedLineLeaf()
            {
                // With no vertex buffer, the point and polyline domains carry raw
                // coordinates. Their styles do not touch the mesh index stream.
                Skip(sizeof(float));
                if (Count() != 0) throw new NotSupportedException("CFV3 独立点线附加数据未适配");
                int domains = Count();
                Need(domains);
                for (int i = 0; i < domains; i++)
                {
                    byte kind = Byte();
                    if (kind != 1 && kind != 2) throw new NotSupportedException("CFV3 独立点线组未适配：" + kind);
                    Byte(); // Domain attribute.
                    int primitives = Count();
                    ReadLinePrimitives(primitives, 0);
                    int styles = kind == 1 ? 1 : primitives;
                    for (int j = 0; j < styles; j++)
                    {
                        if (Byte() != 0) throw new NotSupportedException("CFV3 独立点线样式未适配");
                        Skip(7);
                    }
                }
                if (_position != _end) throw new NotSupportedException("CFV3 独立点线记录未完整解码");
            }

            private void ReadLinePrimitives(int primitives, int indexWidth)
            {
                Need(primitives);
                for (int i = 0; i < primitives; i++)
                {
                    byte kind = Byte();
                    if (kind == 3)
                    {
                        int points = Count();
                        if (Byte() != 1) throw new NotSupportedException("CFV3 轮廓线坐标布局未适配（offset=" + (_position - 1) + "）");
                        Skip(checked(points * 3 * sizeof(float)));
                        continue;
                    }
                    if (kind == 5)
                    {
                        if (Byte() != 8 || Byte() != 1)
                            throw new NotSupportedException("CFV3 点记录布局未适配（offset=" + (_position - 1) + "）");
                        Skip(3 * sizeof(float));
                        continue;
                    }
                    if (kind != 2 || indexWidth == 0) throw new NotSupportedException("CFV3 轮廓线类型未适配：" + kind +
                        "（offset=" + (_position - 1) + "）");
                    int count = Count();
                    if ((long)count * indexWidth > (_end - _position) * 8L + _bitsLeft)
                        throw new InvalidDataException("CFV3 轮廓线索引数据截断");
                    for (int j = 0; j < count; j++) Bits(indexWidth);
                }
            }

            private double[][] Coordinates(int count, bool raw)
            {
                int bitmap = _position, expected = -1;
                if (!raw)
                {
                    Skip((count + 3) / 4);
                    int values = Count();
                    Need(checked(values * 4));
                    expected = _position + values * 4;
                }
                else Need(checked(count * 12));
                var result = new double[count][];
                double x = 0, y = 0, z = 0;
                for (int i = 0; i < count; i++)
                {
                    int code = raw ? 0 : (_data[bitmap + i / 4] >> (2 * (i % 4))) & 3;
                    if (code == 0) x = Float(false);
                    if (code == 0 || code == 3) y = Float(false);
                    if (code != 1) z = Float(false);
                    result[i] = new[] { x, y, z };
                }
                if (expected >= 0 && _position != expected) throw new InvalidDataException("CFV3 坐标位图计数不一致");
                return result;
            }

            private double[][] Normals(int count, bool zSignOnly)
            {
                if (count == 0) return Array.Empty<double[]>();
                int words = Count(), start = _position;
                Skip(checked(words * 2));
                int map = _position;
                Skip((count + 1) / 2);
                var result = NativeCadReader.DecodeVertexNormals(_data, start, map, count, words, zSignOnly);
                if (result == null) _fallbackNormals++;
                return result;
            }
            private static double[] Unit(double x, double y, double z)
            {
                double length = Math.Sqrt(x * x + y * y + z * z);
                return length > 0 && !double.IsInfinity(length) ? new[] { x / length, y / length, z / length } : null;
            }
        }

        internal static MeshShape Read(byte[] data, string name, string source, string digest, out string warning)
        {
            if (data.Length < 80 || Encoding.ASCII.GetString(data, 0, 8) != "V5_CFV3\0")
                throw new InvalidDataException("输入不是 V5_CFV3 CGR");
            return new Reader(Skeleton(data), true).Read(name, source, digest, out warning);
        }

        internal static MeshShape ReadCompactCgr(byte[] graph, string name, string source, string digest, out string warning)
        {
            return new Reader(graph, false).Read(name, source, digest, out warning);
        }
    }
}
