using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TxTools.CatiaPartTree.Conversion;
using TxTools.Common.TreeWorkflow;

namespace TxTools.CatiaPartTree.Core
{
    // V5 CFV2: the OSM object and relation tables are parallel. Only the ordered
    // _Component links define the tree. Other ASMPRODUCTs may be cached proxies.
    internal sealed class NativeProductReader
    {
        private readonly CancellationToken cancel;
        private readonly ProductReferenceResolver resolver;
        private readonly CatiaImportSource result = new CatiaImportSource();
        private readonly Dictionary<string, Document> documents = new Dictionary<string, Document>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int instances;

        private NativeProductReader(string file, CancellationToken token)
        {
            cancel = token;
            resolver = new ProductReferenceResolver(file, token);
            result.DocumentPath = file;
        }

        internal static CatiaImportSource Read(string path, CancellationToken token = default)
        {
            string file = Path.GetFullPath(path);
            if (!file.EndsWith(".CATProduct", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                throw new IOException("请选择存在的 CATProduct 装配文件。");
            var reader = new NativeProductReader(file, token);
            var doc = reader.Load(file);
            string name = doc.Product(2).Name;
            reader.result.Root = new StructureNode { SourceName = name, PartNumber = name };
            reader.Expand(doc, 2, reader.result.Root, Frame12.Identity, "root", 0);
            return reader.result;
        }

        private Document Load(string path)
        {
            cancel.ThrowIfCancellationRequested();
            if (!documents.TryGetValue(path, out var doc))
            {
                try { documents.Add(path, doc = new Document(path, cancel)); }
                catch (Exception ex) when (ex is InvalidDataException || ex is NotSupportedException)
                { throw new InvalidDataException(Path.GetFileName(path) + "：" + ex.Message, ex); }
            }
            return doc;
        }

        private void Expand(Document doc, int id, StructureNode parent, Frame12 world, string path, int depth)
        {
            string key = doc.FileName + "\0" + id;
            if (depth > 100 || !active.Add(key))
                throw new InvalidDataException("CATProduct 存在循环引用或层级过深：" + parent.SourceName);
            parent.IsContainer = true;
            int ordinal = 0;
            foreach (int child in doc.Children(id))
            {
                cancel.ThrowIfCancellationRequested();
                if (++instances > 1000000) throw new InvalidDataException("CATProduct 展开的实例过多。");
                var product = doc.Product(child);
                string instance = path + "/" + (++ordinal);
                if (product.Kind == "DNBIgpTagGroup")
                {
                    result.Warnings.Add(product.Name + " 为辅助坐标标记组，未作为零件转换。");
                    continue;
                }
                string name = doc.InstanceName(product);
                var node = new StructureNode { SourceName = name, PartNumber = product.Name };
                parent.Add(node);
                var frame = world.ThenChild(doc.Position(product, result.Warnings));
                var reference = doc.ResolveLink(product);
                if (reference.Path == null)
                {
                    Expand(doc, reference.Definition, node, frame, instance, depth + 1);
                    continue;
                }
                string target = resolver.Locate(doc.FileName, doc.OriginalPath, reference.Path, reference.Identity);
                if (target.EndsWith(".CATProduct", StringComparison.OrdinalIgnoreCase))
                    Expand(Load(target), 2, node, frame, instance, depth + 1);
                else
                {
                    if (!result.Files.ContainsKey(target))
                    {
                        using (var stream = File.OpenRead(target))
                        {
                            result.Files.Add(target, CatiaImportSource.Hash(stream));
                            if (target.EndsWith(".CATPart", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(product.Name, Path.GetFileNameWithoutExtension(target), StringComparison.Ordinal))
                            {
                                stream.Position = 0;
                                labels[target] = ReadPartName(stream);
                            }
                        }
                    }
                    if (labels.TryGetValue(target, out var label) && label != null) node.PartNumber = label;
                    result.Parts.Add(node.Key, new CatiaSourcePart { File = target, Frame = frame.Components, InstancePath = instance });
                }
            }
            active.Remove(key);
        }

        // A renamed part may have a newer part number than the assembly's
        // cached label. The dictionary can occur after a large geometry stream.
        private string ReadPartName(Stream stream)
        {
            var buffer = new byte[128 * 1024];
            int kept = 0, read;
            while ((read = stream.Read(buffer, kept, buffer.Length - kept)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                int length = kept + read;
                if (length < buffer.Length) Array.Clear(buffer, length, buffer.Length - length);
                var name = CfvContainer.ProductName(buffer);
                if (name != null) return name;
                kept = Math.Min(256, length);
                Buffer.BlockCopy(buffer, length - kept, buffer, 0, kept);
            }
            return null;
        }

        private sealed class Entry
        {
            internal string Name;
            internal string Kind;
            internal Cursor Values, Link, Relations;
        }

        private sealed class Document
        {
            internal readonly string FileName;
            internal string OriginalPath;
            private readonly Dictionary<int, Entry> objects = new Dictionary<int, Entry>();
            private readonly List<string> names = new List<string>();
            private readonly Dictionary<int, (string Key, string Path)> files = new Dictionary<int, (string, string)>();
            private readonly List<(int Slot, string Key)> references = new List<(int, string)>();
            private readonly Dictionary<int, Cursor> catalogDescriptors = new Dictionary<int, Cursor>();
            private static readonly byte[] PositionTag = { 0xe8, 0xf4, 7, 0x37, 0x8d, 0x81 };
            private static readonly byte[] ShapeTag = { 0xe9, 0xe0, 0x18, 0x40, 0x37, 0x82, 0x81 };
            private static readonly byte[] NameTag = { 0xe8, 0xc0, 0x12, 0x37 };

            internal Document(string path, CancellationToken cancel)
            {
                FileName = path;
                var streams = CfvContainer.Container(File.ReadAllBytes(path));
                var data = streams.SingleOrDefault(s => s.Kind == 2 && s.Name == "Data")?.Data;
                var properties = streams.SingleOrDefault(s => s.Kind == 2 && s.Name == "CATDocumentProperty")?.Data;
                if (data == null) throw new InvalidDataException("缺少装配 Data 流。");
                if (properties != null) ReadLinks(properties);
                var tables = Tables(data);
                ReadReferenceTable(data, data.Length - tables.Left);
                var records = tables.Block(4);
                var links = tables.Block(8);
                tables.Block(11);
                tables.Expect(0xfe);
                var strings = tables.Block(2);
                int count = strings.Number();
                for (int i = 0; i < count; i++)
                {
                    int size = strings.Byte();
                    names.Add(strings.Text(size == 0 ? strings.Int() : size - 1));
                }
                if (strings.Left != 0 || !names.Contains("ASMPRODUCT"))
                    throw new InvalidDataException("不支持的 CATProduct 字符串表。");
                while (records.Left > 1)
                {
                    cancel.ThrowIfCancellationRequested();
                    var record = records.Block(5);
                    var relation = links.Block(9);
                    record.Skip(1);
                    var header = record.Block(6);
                    header.Skip(2);
                    string kind = Name(header.Token());
                    if (!IsProduct(kind) && kind != "PRDBAGREP" && kind != "PRDREP") continue;
                    string label = Name(header.Token());
                    header.Expect(0xea);
                    int id = header.Int();
                    if (objects.ContainsKey(id)) throw new InvalidDataException("装配对象编号重复。");
                    // Older writers include the six-byte 07 header in its size.
                    // The enclosing 05 record always bounds this payload.
                    record.Expect(0x7c); record.Expect(7);
                    int size = record.Int();
                    if (size > record.Left && size <= record.Left + 6) size = record.Left;
                    var values = record.Take(size);
                    var link = relation.BeforeRelations();
                    if (link.Peek == 0x12 && kind != "ASMPRODUCT" && IsProduct(kind))
                    {
                        var index = link;
                        index.Skip(1);
                        int code = index.Number();
                        if (!header.EndsWithAlias(code)) catalogDescriptors[code] = header.TrailingDescriptor();
                    }
                    objects.Add(id, new Entry { Name = label, Kind = kind,
                        Values = values, Link = link, Relations = relation.Block(10) });
                }
                records.Expect(0xde);
                if (links.Left != 0) throw new InvalidDataException("装配对象和关系表数量不符。");
            }

            private static Cursor Tables(byte[] data)
            {
                for (int i = 0; i <= data.Length - 12; i++)
                {
                    if (data[i] != 0x7c || data[i + 1] != 4 || data[i + 6] != 0x7c || data[i + 7] != 5) continue;
                    int size = BitConverter.ToInt32(data, i + 2);
                    if (size >= 12 && size <= data.Length - i - 6 && data[i + size] == 0x7c && data[i + size + 1] == 8)
                        return new Cursor(data, i, data.Length);
                }
                throw new InvalidDataException("未找到支持的 V5 装配对象表。");
            }

            private string Name(int token)
            {
                if (token < 0 || token >= names.Count) throw new InvalidDataException("装配字符串引用越界。");
                return names[token];
            }

            private static bool IsProduct(string kind) =>
                kind == "ASMPRODUCT" || kind == "Part1" || kind == "STRMember" || kind == "STRPlate" ||
                kind == "DNBIgpTagGroup" || kind.StartsWith("ASMPRODUCTPart", StringComparison.Ordinal);

            internal Entry Product(int id)
            {
                if (!objects.TryGetValue(id, out var item) || !IsProduct(item.Kind))
                    throw new InvalidDataException("未找到装配对象 " + id + "。");
                return item;
            }

            internal IEnumerable<int> Children(int id)
            {
                var product = Product(id);
                // Empty products encode an empty _Component in the values table.
                var values = product.Values;
                bool empty = values.ContainsEmptyList(names.IndexOf("_Component"));
                return empty ? Enumerable.Empty<int>() : Members(product, "_Component");
            }

            private IEnumerable<int> Members(Entry item, string attribute, bool required = true)
            {
                var cursor = item.Relations;
                while (cursor.Peek != 0xfe)
                {
                    string key = Name(cursor.Token());
                    int count = cursor.Number();
                    if (key == "MaterialLiteral" || key == "_BOMRefLiterals" || key == "_RefProduct")
                        continue;
                    if (count == 0)
                    {
                        if (key == attribute) yield break;
                        continue;
                    }
                    if (cursor.Peek == 0xfe) break;
                    cursor.Number();
                    for (int i = 0; i < count; i++)
                    {
                        if (cursor.Peek == 0xe5 && key != attribute)
                        {
                            cursor.Skip(1);
                            cursor.Skip(cursor.Int());
                            cursor.Number();
                            cursor.Number();
                            continue;
                        }
                        int id = cursor.Number();
                        cursor.Number();
                        if (key == attribute) yield return id;
                    }
                    if (key == attribute) yield break;
                }
                if (required) throw new InvalidDataException(item.Name + " 缺少装配关系 " + attribute);
            }

            internal string InstanceName(Entry item)
            {
                var value = item.Values.Attribute(names.IndexOf("_InstanceName"), NameTag, item.Name);
                return Name(value.Token());
            }

            // A local leaf can point directly to one external CGR via
            // PRDBAGREP -> PRDREP -> _Shapes instead of a CATPart document.
            internal string CgrShape(int definition)
            {
                if (!files.Values.Any(f => f.Path != null && f.Path.EndsWith(".cgr", StringComparison.OrdinalIgnoreCase))) return null;
                var product = Product(definition);
                if (Members(product, "_Component", false).Any()) return null;
                int bagId = Members(product, "_BagRepsList").Single();
                if (!objects.TryGetValue(bagId, out var bag) || bag.Kind != "PRDBAGREP") return null;
                int shapeId = Members(bag, "_Reps").Single();
                if (!objects.TryGetValue(shapeId, out var shape) || shape.Kind != "PRDREP") return null;
                var attribute = shape.Values.Attribute(names.IndexOf("_Shapes"), ShapeTag, product.Name);
                if (!files.TryGetValue(attribute.Number(), out var file) ||
                    file.Path == null || !file.Path.EndsWith(".cgr", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("无法定位 CGR 表示：" + product.Name);
                return file.Path;
            }

            internal Frame12 Position(Entry item, List<string> warnings)
            {
                int id = Members(item, "_BagRepsList").FirstOrDefault();
                if (!objects.TryGetValue(id, out var bag) || bag.Kind != "PRDBAGREP")
                    throw new InvalidDataException(item.Name + " 缺少实例位姿记录。");
                // A default instance bag containing only an empty _Reps
                // collection omits _Position entirely. Don't infer identity
                // for unrecognized encodings or a truncated matrix.
                var fields = bag.Values;
                if (fields.Left >= 9 && fields.Token() == names.IndexOf("_Reps") &&
                    fields.Number() >= 0 && fields.Matches(0xe8, 0xe0, 0x1a, 0x37, 0xfe, 0xfe, 0xfe))
                {
                    warnings.Add(item.Name + " 使用默认实例记录，按单位变换读取。");
                    return Frame12.Identity;
                }
                var value = bag.Values.Attribute(names.IndexOf("_Position"), PositionTag, item.Name);
                var components = new double[12];
                for (int i = 0; i < components.Length; i++) components[i] = value.Scalar();
                value.Expect(0xfe);
                return new Frame12(components);
            }

            // CATDocumentProperty stores each document locator as a CATOctetArray.
            private void ReadLinks(byte[] bytes)
            {
                var locators = new List<(string Key, string Path)>();
                int tail = 0;
                for (int i = 0; i <= bytes.Length - 8; i++)
                {
                    if (tail > 0 && tail < bytes.Length && bytes[tail] == 0x24) break;
                    if (bytes[i] != 0x22 || bytes[i + 5] != 0x3b || bytes[i + 6] != 1) continue;
                    int length = BitConverter.ToInt32(bytes, i + 1);
                    if (length <= 0 || length > (bytes.Length - i - 5) / 3) continue;
                    var locator = new byte[length];
                    int start = i + 5;
                    for (int j = 0; j < length; j++, start += 3)
                    {
                        if (bytes[start] != 0x3b || bytes[start + 1] != 1)
                            throw new InvalidDataException("文档引用数组已损坏。");
                        locator[j] = bytes[start + 2];
                    }
                    i = start - 1;
                    tail = start + 23;
                    int ordinal = locators.Count;
                    locators.Add(default);
                    bool external = length >= 49 && locator[0] == 0x11 && locator[1] == 3;
                    if (!external && length < 44) continue;
                    var field = new Cursor(locator, external ? 32 : 24, length);
                    if (field.Byte() != 5 || field.Text(5) != "DocId") continue;
                    field.Skip(2);
                    if (field.Byte() != 1 || field.Byte() != 4 || field.Text(4) != "File") continue;
                    string type = field.Text(field.Byte());
                    if (!type.Equals("CATPart", StringComparison.OrdinalIgnoreCase) &&
                        !type.Equals("CATProduct", StringComparison.OrdinalIgnoreCase) &&
                        !type.Equals("cgr", StringComparison.OrdinalIgnoreCase)) continue;
                    string path = field.Text(field.Byte() + 256 * field.Byte()).Replace('/', '\\');
                    if (!path.EndsWith("." + type, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ordinal == 0) OriginalPath = path;
                    else locators[ordinal] = (external ? BitConverter.ToString(locator, 2, 16) : null, path);
                }
                // The first locator is the document itself. Following locators
                // have explicit 0x24 slot IDs, possibly sparse after deletions.
                if (locators.Count < 2) return;
                if (tail > bytes.Length) throw new InvalidDataException("文档引用表不完整。");
                var slots = new Cursor(bytes, tail, bytes.Length);
                for (int ordinal = 1; ordinal < locators.Count; ordinal++)
                {
                    slots.Expect(0x24);
                    int slot = slots.Int();
                    if (files.ContainsKey(slot)) throw new InvalidDataException("文档引用编号重复。");
                    files.Add(slot, locators[ordinal]);
                }
            }

            // V5 can intern frequently repeated descriptors in block 0C, just
            // before the object table. The relation uses a one-based index.
            private void ReadReferenceTable(byte[] data, int end)
            {
                for (int i = end - 7; i >= 0; i--)
                {
                    if (data[i] != 0x7c || data[i + 1] != 12) continue;
                    int length = BitConverter.ToInt32(data, i + 2);
                    if (length < 7 || length > end - i || end - i - length > 5) continue;
                    var cursor = new Cursor(data, i + 6, i + length);
                    int count = cursor.Number();
                    for (int n = 0; n < count; n++)
                    {
                        int slot = cursor.Number();
                        string key = Descriptor(ref cursor);
                        references.Add((slot, key));
                        cursor.Expect(0xe6);
                        cursor.Number();
                    }
                    return;
                }
            }

            private static string Descriptor(ref Cursor link)
            {
                link.Expect(0xe5);
                var descriptor = link.Take(link.Int());
                descriptor.Expect(0x11); descriptor.Expect(3);
                return descriptor.Identity();
            }

            internal (string Path, string Identity, int Definition) ResolveLink(Entry item)
            {
                var link = item.Link;
                int type = link.Byte(), mode = link.Byte();
                string key;
                int slot;
                if (type == 0x14 && mode == 1)
                {
                    int index = link.Number() - 1;
                    if (index < 0 || index >= references.Count)
                        throw new InvalidDataException("装配引用表越界：" + item.Name);
                    (slot, key) = references[index];
                }
                else
                {
                    // Some catalog components put the descriptor at the end
                    // of the object header instead of the relation record.
                    if (type == 0x12 && item.Kind != "ASMPRODUCT")
                    {
                        var index = item.Link;
                        index.Skip(1);
                        int code = index.Number();
                        if (!catalogDescriptors.TryGetValue(code, out link))
                            throw new InvalidDataException("未找到标准件引用：" + item.Name);
                    }
                    if (link.Peek != 0xe5)
                    {
                        int definition = link.Number();
                        return (CgrShape(definition), null, definition);
                    }
                    key = Descriptor(ref link);
                    slot = link.Number();
                }
                if (!files.TryGetValue(slot, out var file) || file.Key != key || file.Path == null)
                    throw new InvalidDataException("无法定位装配引用：" + item.Name + "（编号 " + slot + "）");
                return (file.Path, key, 0);
            }
        }

        // Bounded views keep property searches inside their owning object.
        private struct Cursor
        {
            private readonly byte[] data;
            private readonly int end;
            private int at;
            internal Cursor(byte[] bytes, int start, int limit) { data = bytes; at = start; end = limit; }
            internal int Left => end - at;
            private InvalidDataException Invalid() => new InvalidDataException("不支持或已损坏的装配记录，偏移 " + at + "。");
            internal byte Peek => at < end ? data[at] : throw Invalid();
            internal byte Byte() { byte value = Peek; at++; return value; }
            internal void Expect(byte b) { if (Byte() != b) throw Invalid(); }
            internal void Skip(int size) { if (size < 0 || size > Left) throw Invalid(); at += size; }
            internal int Int() { Skip(4); return BitConverter.ToInt32(data, at - 4); }
            internal string Text(int n) { Skip(n); return Encoding.UTF8.GetString(data, at - n, n); }
            internal string Identity() { Skip(16); return BitConverter.ToString(data, at - 16, 16); }
            internal Cursor Take(int n) { Skip(n); return new Cursor(data, at - n, at); }
            internal Cursor Block(byte type)
            {
                Expect(0x7c); Expect(type);
                int size = Int();
                if (size < 6) throw Invalid();
                return Take(size - 6);
            }
            internal Cursor BeforeRelations()
            {
                for (int i = at; i <= end - 6; i++)
                    if (data[i] == 0x7c && data[i + 1] == 10 && BitConverter.ToInt32(data, i + 2) == end - i)
                        return Take(i - at);
                throw Invalid();
            }
            internal bool EndsWithAlias(int code)
            {
                for (int i = Math.Max(at, end - 6); i < end - 1; i++)
                {
                    if (data[i] != 0xfd) continue;
                    var alias = new Cursor(data, i + 1, end);
                    int size = alias.Peek == 0x80 ? 5 : alias.Peek >= 0xd1 ? 2 : 1;
                    if (alias.Left == size && alias.Peek >= 0x80 && alias.Peek <= 0xe4 && alias.Number() == code) return true;
                }
                return false;
            }

            internal Cursor TrailingDescriptor()
            {
                for (int i = at; i <= end - 24; i++)
                {
                    if (data[i] != 0xe5 || data[i + 5] != 0x11 || data[i + 6] != 3) continue;
                    int size = BitConverter.ToInt32(data, i + 1);
                    if (size < 18 || size >= end - i - 5) continue;
                    var slot = new Cursor(data, i + 5 + size, end);
                    slot.Number();
                    if (slot.Left == 0) return new Cursor(data, i, end);
                }
                throw Invalid();
            }
            internal int Token()
            {
                byte n = Byte();
                if (n == 0x32) return Int() - 1;
                if (n >= 0x34 && n < 0xfe) return n - 0x34;
                throw Invalid();
            }
            internal int Number()
            {
                byte n = Byte();
                if (n == 0x80) return Int();
                if (n >= 0x81 && n <= 0xd0) return n - 0x81;
                if (n >= 0xd1 && n <= 0xe4) return (n - 0xd1) * 256 + Byte();
                throw Invalid();
            }
            internal Cursor Attribute(int token, byte[] signature, string name)
            {
                for (int i = at; token >= 0 && i <= end - signature.Length - 2; i++)
                {
                    if (data[i] != (token < 202 ? token + 52 : 0x32)) continue;
                    var test = new Cursor(data, i, end);
                    if (test.Token() != token || test.Left == 0 || test.Peek < 0x80 || test.Peek > 0xe4) continue;
                    test.Number();
                    if (test.Left < signature.Length) continue;
                    var extended = test;
                    if (test.Matches(signature)) return test;
                    if (signature.Length == 4 && extended.Matches(0xe9, 0xc0, 0x12, 4, 0x37)) return extended;
                    if (signature.Length == 6 && extended.Matches(0xe9, 0xf4, 7, 4, 0x37, 0x8d, 0x81)) return extended;
                    if (signature.Length == 7 && extended.Matches(0xe9, 0xe0, 0x18, 0x44, 0x37, 0x82, 0x81)) return extended;
                }
                throw new InvalidDataException(name + " 缺少可识别的实例名称或位姿。");
            }
            internal bool ContainsEmptyList(int token)
            {
                if (token < 0 || token >= 202) return false;
                for (int i = at; i <= end - 8; i++)
                    if (data[i] == token + 52 && data[i + 1] == 0x81 && data[i + 2] == 0xe8 &&
                        (data[i + 3] == 0xf4 || data[i + 3] == 0xe4) && data[i + 4] == 0x1a &&
                        data[i + 5] == 0x37 && data[i + 6] == 0xfe && data[i + 7] == 0xfe) return true;
                return false;
            }

            internal bool Matches(params byte[] pattern)
            {
                if (pattern.Length > Left) return false;
                foreach (byte b in pattern) if (Byte() != b) return false;
                return true;
            }
            internal double Scalar()
            {
                switch (Byte())
                {
                    case 0xe6: Skip(8); return BitConverter.ToDouble(data, at - 8);
                    case 0xe7: return 1;
                    case 0xe8: return 0;
                    case 0xe9: return -1;
                    default: throw Invalid();
                }
            }
        }
    }
}
