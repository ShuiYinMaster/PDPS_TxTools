using System;
using System.Threading;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace TxTools.ExportByColor
{
    /// <summary>Incremental 3DXML archive writer with Process Simulate hierarchy preservation.</summary>
    public sealed class ThreeDXmlWriter : IDisposable
    {
        internal sealed class PartTicket
        {
            internal string DisplayName;
            internal string MemberName;
            internal string Identity;
            internal string[] ParentPath;
            internal string[] ParentKeys;
            internal int ProductIndex = -1;
            internal bool Added;
        }

        private sealed class AssemblyNode
        {
            internal readonly string Name;
            internal readonly bool PreserveInstanceName;
            internal readonly List<AssemblyNode> Children = new List<AssemblyNode>();
            internal readonly Dictionary<string, AssemblyNode> ChildrenByName =
                new Dictionary<string, AssemblyNode>(StringComparer.Ordinal);
            internal readonly List<PartTicket> Parts = new List<PartTicket>();
            internal PartTicket Geometry;
            internal string Matrix = IdentityMatrix;
            internal AssemblyNode Definition;
            internal int ReferenceId;

            internal AssemblyNode(string name, bool preserveInstanceName = false)
            {
                Name = name;
                PreserveInstanceName = preserveInstanceName;
            }

            internal AssemblyNode GetOrAdd(string name, string key)
            {
                AssemblyNode value;
                if (ChildrenByName.TryGetValue(key, out value)) return value;
                value = new AssemblyNode(name);
                ChildrenByName.Add(key, value);
                Children.Add(value);
                return value;
            }
        }

        private const string Namespace3DXml = "http://www.3ds.com/xsd/3DXML";
        private const string NamespaceXsi = "http://www.w3.org/2001/XMLSchema-instance";
        private const string NamespaceXlink = "http://www.w3.org/1999/xlink";
        private const string IdentityMatrix = "1 0 0 0 1 0 0 0 1 0 0 0";

        private readonly string _outputPath;
        private readonly string _partialPath;
        private readonly string _title;
        private readonly string _rootMember;
        private readonly string _identitySeed = Guid.NewGuid().ToString("N");
        private readonly string _memberPrefix;
        private readonly FileStream _file;
        private readonly CancellationToken _cancellation;
        private ZipArchive _archive;
        private readonly Dictionary<string, int> _memberCounts =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _memberNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<ushort> _usedDiscriminators = new HashSet<ushort>();
        private readonly HashSet<uint> _usedTokens = new HashSet<uint>();
        private readonly List<PartTicket> _parts = new List<PartTicket>();
        private readonly List<AssemblyNode> _productNodes = new List<AssemblyNode>();
        private AssemblyNode _root;
        private bool _includesJtTree;
        private bool _completed;
        private bool _disposed;

        public ThreeDXmlWriter(string outputPath, string title, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            _cancellation = cancellation;
            if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentNullException("outputPath");
            _outputPath = Path.GetFullPath(outputPath);
            _title = string.IsNullOrWhiteSpace(title) ? "DirectCGRAssembly" : title.Trim();
            _root = new AssemblyNode(_title);
            _rootMember = ArchiveStem(_title) + ".3dxml";
            _memberPrefix = "R" + _identitySeed.Substring(0, 8) + "_";
            string directory = Path.GetDirectoryName(_outputPath);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                throw new DirectoryNotFoundException("3DXML 输出目录不存在: " + directory);
            _partialPath = _outputPath + "." + Guid.NewGuid().ToString("N") + ".partial";
            _file = new FileStream(_partialPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            _archive = new ZipArchive(_file, ZipArchiveMode.Create, true, Encoding.UTF8);
        }

        public int PartCount { get { return _parts.Count; } }
        public string OutputPath { get { return _outputPath; } }

        internal PartTicket PreparePart(string exportName, IList<string> parentPath, IList<string> parentKeys = null)
        {
            // JT workers reserve unique shell identities. Only the coordinator writes the archive and tree.
            lock (_memberNames) return ReservePart(exportName, parentPath, parentKeys);
        }

        private PartTicket ReservePart(string exportName, IList<string> parentPath, IList<string> parentKeys)
        {
            ThrowIfClosed();
            _cancellation.ThrowIfCancellationRequested();
            if (_usedDiscriminators.Count > ushort.MaxValue)
                throw new InvalidDataException("单个 3DXML 包已分配 65,536 个表示标识，请分批导出。");
            string stem = ArchiveStem(exportName);
            int count;
            _memberCounts.TryGetValue(stem, out count);
            string unique;
            do
            {
                count++;
                unique = count == 1 ? stem : stem + "_" + count.ToString(CultureInfo.InvariantCulture);
            } while (!_memberNames.Add(unique));
            _memberCounts[stem] = count;
            // CATIA caches associated representation names for the entire session.
            // Package-local prefixes prevent two simultaneously open 3DXML files
            // with the same Process Simulate device names from aliasing each other.
            string member = _memberPrefix + unique + ".3DRep";

            int nonce = 0;
            string identity;
            while (true)
            {
                _cancellation.ThrowIfCancellationRequested();
                string localIdentity = nonce == 0 ? member : member + "#" + nonce.ToString(CultureInfo.InvariantCulture);
                identity = _identitySeed + "|" + localIdentity;
                ushort discriminator; uint token;
                Cfv3Encoder.ShellIdentityValues(identity, out discriminator, out token);
                if (!_usedDiscriminators.Contains(discriminator) && !_usedTokens.Contains(token))
                {
                    _usedDiscriminators.Add(discriminator);
                    _usedTokens.Add(token);
                    break;
                }
                nonce = checked(nonce + 1);
            }

            string[] path = new string[parentPath == null ? 0 : parentPath.Count];
            for (int i = 0; i < path.Length; i++) path[i] = string.IsNullOrWhiteSpace(parentPath[i]) ? "未命名层级" : parentPath[i].Trim();
            return new PartTicket
            {
                DisplayName = string.IsNullOrWhiteSpace(exportName) ? unique : exportName.Trim(),
                MemberName = member,
                Identity = identity,
                ParentPath = path,
                ParentKeys = parentKeys == null ? null : new List<string>(parentKeys).ToArray()
            };
        }

        internal void SetProductTree(IList<(int Parent, string Name)> products)
        {
            ThrowIfClosed();
            if (_productNodes.Count != 0 || _parts.Count != 0) throw new InvalidOperationException("3DXML 产品树已初始化");
            _root = new AssemblyNode(products[0].Name, preserveInstanceName: true);
            AppendTree(products, _root, isJt: true);
        }

        internal int AppendResourceTree(IList<(int Parent, string Name)> products, string name, IList<string> parentPath,
            IList<string> parentKeys, bool isJt, double[] placement = null)
        {
            ThrowIfClosed();
            var parent = FindParent(parentPath, parentKeys);
            var root = new AssemblyNode(name, preserveInstanceName: true) { Matrix = MatrixText(placement) };
            parent.Children.Add(root);
            return AppendTree(products, root, isJt);
        }

        internal void AppendResourceInstance(int definition, string name, IList<string> path,
            IList<string> keys, double[] placement)
        {
            ThrowIfClosed();
            _cancellation.ThrowIfCancellationRequested();
            FindParent(path, keys).Children.Add(new AssemblyNode(name, preserveInstanceName: true)
            {
                Definition = _productNodes[definition],
                Matrix = MatrixText(placement)
            });
        }

        private static string MatrixText(double[] placement)
        {
            if (placement == null) return IdentityMatrix;
            if (placement.Length != 12) throw new ArgumentException("3DXML 实例矩阵需要 12 项");
            return string.Join(" ", Array.ConvertAll(placement, v => v.ToString("R", CultureInfo.InvariantCulture)));
        }

        private int AppendTree(IList<(int Parent, string Name)> products, AssemblyNode root, bool isJt)
        {
            int offset = _productNodes.Count;
            _includesJtTree |= isJt;
            _productNodes.Add(root);
            for (int i = 1; i < products.Count; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                var product = products[i];
                if (product.Parent < 0 || product.Parent >= i)
                    throw new InvalidDataException("3DXML 产品父级无效：" + i);
                var node = new AssemblyNode(product.Name, preserveInstanceName: true);
                _productNodes[offset + product.Parent].Children.Add(node);
                _productNodes.Add(node);
            }
            return offset;
        }

        private AssemblyNode FindParent(IList<string> path, IList<string> keys)
        {
            var node = _root;
            if (path == null) return node;
            for (int i = 0; i < path.Count; i++)
                node = node.GetOrAdd(path[i], keys == null ? path[i] : keys[i]);
            return node;
        }

        internal PartTicket PrepareProductPart(int productIndex)
        {
            var node = _productNodes[productIndex];
            if (node.Geometry != null || node.Parts.Count != 0) throw new InvalidOperationException("3DXML 零件已有几何表示");
            // V5 may hide descendants of a product with its own representation.
            string name = node.Children.Count == 0 ? node.Name : node.Name + " Geometry";
            PartTicket part = PreparePart(name, null);
            part.ProductIndex = productIndex;
            return part;
        }

        internal void AddProductPart(int productIndex, Func<string, byte[]> encode)
        {
            PartTicket part = PrepareProductPart(productIndex);
            byte[] representation = encode(part.Identity);
            _cancellation.ThrowIfCancellationRequested();
            ZipArchiveEntry entry = _archive.CreateEntry(part.MemberName, CompressionLevel.Optimal);
            using (Stream stream = entry.Open()) stream.Write(representation, 0, representation.Length);
            AttachPart(part);
        }

        internal void AddEncodedPart(PartTicket ticket, string representationPath)
        {
            ThrowIfClosed();
            if (ticket == null) throw new ArgumentNullException("ticket");
            if (ticket.Added) throw new InvalidOperationException("3DXML part 已写入: " + ticket.MemberName);
            if (!File.Exists(representationPath)) throw new FileNotFoundException("3DRep 临时文件不存在", representationPath);
            ZipArchiveEntry entry = _archive.CreateEntry(ticket.MemberName, CompressionLevel.Optimal);
            using (Stream target = entry.Open())
            using (var source = new FileStream(representationPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var buffer = new byte[1024 * 1024];
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) != 0)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    target.Write(buffer, 0, count);
                }
            }
            AttachPart(ticket);
        }

        private void AttachPart(PartTicket ticket)
        {
            ticket.Added = true;
            _parts.Add(ticket);
            if (ticket.ProductIndex < 0) return;
            var node = _productNodes[ticket.ProductIndex];
            if (node.Children.Count == 0) node.Geometry = ticket;
            else node.Parts.Add(ticket);
        }

        public void Complete() => Complete(overwrite: true);

        internal void Complete(bool overwrite)
        {
            _cancellation.ThrowIfCancellationRequested();
            ThrowIfClosed();
            if (_parts.Count == 0) throw new InvalidOperationException("没有可写入 3DXML 的表示数据");
            WriteEntry("Manifest.xml", BuildManifestXml());
            WriteEntry(_rootMember, BuildProductXml());
            _archive.Dispose();
            _archive = null;
            _file.Flush(true);
            _file.Dispose();
            _cancellation.ThrowIfCancellationRequested();
            if (overwrite && File.Exists(_outputPath)) File.Replace(_partialPath, _outputPath, null);
            else File.Move(_partialPath, _outputPath);
            _completed = true;
        }

        private void WriteEntry(string name, byte[] data)
        {
            ZipArchiveEntry entry = _archive.CreateEntry(name, CompressionLevel.Optimal);
            using (Stream stream = entry.Open()) stream.Write(data, 0, data.Length);
        }

        private byte[] BuildManifestXml()
        {
            return WriteXml(delegate(XmlWriter writer)
            {
                writer.WriteStartElement("Manifest");
                writer.WriteAttributeString("xmlns", "xsi", null, NamespaceXsi);
                writer.WriteAttributeString("xsi", "noNamespaceSchemaLocation", NamespaceXsi, "Manifest.xsd");
                writer.WriteElementString("Root", _rootMember);
                writer.WriteElementString("Date", DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                writer.WriteElementString("WithAuthoringData", "false");
                writer.WriteEndElement();
            });
        }

        private byte[] BuildProductXml()
        {
            foreach (PartTicket part in _parts)
                if (part.ProductIndex < 0) FindParent(part.ParentPath, part.ParentKeys).Parts.Add(part);
            var rootNode = _root;

            return WriteXml(delegate(XmlWriter writer)
            {
                writer.WriteStartElement("Model_3dxml", Namespace3DXml);
                writer.WriteAttributeString("xmlns", "xsi", null, NamespaceXsi);
                writer.WriteAttributeString("xmlns", "xlink", null, NamespaceXlink);
                writer.WriteStartElement("Header", Namespace3DXml);
                writer.WriteElementString("SchemaVersion", Namespace3DXml, "4.3");
                writer.WriteElementString("Title", Namespace3DXml, _title);
                writer.WriteElementString("Author", Namespace3DXml, "TxTools");
                writer.WriteElementString("Generator", Namespace3DXml, _includesJtTree ? "TxTools JT to 3DXML" : "TxTools direct CGR to 3DXML");
                writer.WriteElementString("Created", Namespace3DXml, DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                writer.WriteEndElement();

                writer.WriteStartElement("ProductStructure", Namespace3DXml);
                writer.WriteAttributeString("root", "1");
                WriteReference3D(writer, 1, rootNode.Name);
                int nextId = 2;
                EmitTree(writer, rootNode, ref nextId);
                writer.WriteEndElement();
                writer.WriteEndElement();
            });
        }

        private void EmitTree(XmlWriter writer, AssemblyNode root, ref int nextId)
        {
            // Preserve depth-first IDs and emit a product's parts after its children.
            var stack = new Stack<(AssemblyNode Node, int Reference, int Child)>();
            stack.Push((root, 1, 0));
            while (stack.Count > 0)
            {
                _cancellation.ThrowIfCancellationRequested();
                var (node, parentId, index) = stack.Pop();
                if (index == 0 && node.Geometry != null) EmitRepresentation(writer, parentId, node.Geometry, ref nextId);
                if (index < node.Children.Count)
                {
                    var child = node.Children[index];
                    int instanceId = nextId++;
                    // Folder traversal can encounter a copy before the original occurrence.
                    var definition = child.Definition ?? child;
                    bool first = definition.ReferenceId == 0;
                    if (first) definition.ReferenceId = nextId++;
                    WriteInstance3D(writer, instanceId, child.PreserveInstanceName ? child.Name : child.Name + ".1",
                        parentId, definition.ReferenceId, child.Matrix);
                    stack.Push((node, parentId, index + 1));
                    if (first)
                    {
                        WriteReference3D(writer, definition.ReferenceId, definition.Name);
                        stack.Push((definition, definition.ReferenceId, 0));
                    }
                    continue;
                }
                foreach (PartTicket part in node.Parts)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    EmitPart(writer, parentId, part, ref nextId);
                }
            }
        }

        private static void EmitPart(XmlWriter writer, int parentId, PartTicket part, ref int nextId)
        {
            int instanceId = nextId++;
            int referenceId = nextId++;
            WriteInstance3D(writer, instanceId, part.DisplayName + ".1", parentId, referenceId);
            WriteReference3D(writer, referenceId, part.DisplayName);
            EmitRepresentation(writer, referenceId, part, ref nextId);
        }

        private static void EmitRepresentation(XmlWriter writer, int referenceId, PartTicket part, ref int nextId)
        {
            int instanceRepId = nextId++;
            int referenceRepId = nextId++;
            string repName = part.DisplayName + "_ReferenceRep";
            writer.WriteStartElement("InstanceRep", Namespace3DXml);
            writer.WriteAttributeString("xsi", "type", NamespaceXsi, "InstanceRepType");
            writer.WriteAttributeString("id", instanceRepId.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("name", part.DisplayName + "_InstanceRep");
            writer.WriteElementString("IsAggregatedBy", Namespace3DXml, referenceId.ToString(CultureInfo.InvariantCulture));
            writer.WriteElementString("IsInstanceOf", Namespace3DXml, referenceRepId.ToString(CultureInfo.InvariantCulture));
            writer.WriteEndElement();

            writer.WriteStartElement("ReferenceRep", Namespace3DXml);
            writer.WriteAttributeString("xsi", "type", NamespaceXsi, "ReferenceRepType");
            writer.WriteAttributeString("id", referenceRepId.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("name", repName);
            writer.WriteAttributeString("format", "UVR");
            writer.WriteAttributeString("version", "1.0");
            writer.WriteAttributeString("associatedFile", "urn:3DXML:" + part.MemberName);
            writer.WriteElementString("PLM_ExternalID", Namespace3DXml, repName);
            writer.WriteElementString("V_discipline", Namespace3DXml, "Design");
            writer.WriteElementString("V_usage", Namespace3DXml, "3DShape");
            writer.WriteElementString("V_nature", Namespace3DXml, "1");
            writer.WriteEndElement();
        }

        private static void WriteInstance3D(XmlWriter writer, int id, string name, int parentId, int referenceId,
            string matrix = IdentityMatrix)
        {
            writer.WriteStartElement("Instance3D", Namespace3DXml);
            writer.WriteAttributeString("xsi", "type", NamespaceXsi, "Instance3DType");
            writer.WriteAttributeString("id", id.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("name", name);
            writer.WriteElementString("IsAggregatedBy", Namespace3DXml, parentId.ToString(CultureInfo.InvariantCulture));
            writer.WriteElementString("IsInstanceOf", Namespace3DXml, referenceId.ToString(CultureInfo.InvariantCulture));
            writer.WriteElementString("RelativeMatrix", Namespace3DXml, matrix);
            writer.WriteEndElement();
        }

        private static void WriteReference3D(XmlWriter writer, int id, string name)
        {
            writer.WriteStartElement("Reference3D", Namespace3DXml);
            writer.WriteAttributeString("xsi", "type", NamespaceXsi, "Reference3DType");
            writer.WriteAttributeString("id", id.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("name", name);
            writer.WriteElementString("PLM_ExternalID", Namespace3DXml, name);
            writer.WriteEndElement();
        }

        private static byte[] WriteXml(Action<XmlWriter> write)
        {
            using (var stream = new MemoryStream())
            {
                var settings = new XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false),
                    Indent = true,
                    IndentChars = "\t",
                    NewLineChars = "\n",
                    NewLineHandling = NewLineHandling.Replace,
                    CloseOutput = false
                };
                using (XmlWriter writer = XmlWriter.Create(stream, settings))
                {
                    writer.WriteStartDocument();
                    write(writer);
                    writer.WriteEndDocument();
                }
                return stream.ToArray();
            }
        }

        private static string ArchiveStem(string value)
        {
            // Callers already pass a logical stem. Do not treat dotted PS names
            // such as "2026.2.11" as if ".11" were a file extension.
            string source = value ?? "";
            string result = Regex.Replace(source, "[^0-9A-Za-z_.-]+", "_").Trim('.', '_');
            return result.Length == 0 ? "Part" : result;
        }

        private void ThrowIfClosed()
        {
            if (_disposed || _completed || _archive == null) throw new ObjectDisposedException("ThreeDXmlWriter");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_archive != null) { try { _archive.Dispose(); } catch { } _archive = null; }
            try { _file.Dispose(); } catch { }
            if (!_completed && File.Exists(_partialPath))
            {
                try { File.Delete(_partialPath); } catch { }
            }
        }
    }
}
