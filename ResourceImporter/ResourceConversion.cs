using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TxTools.Agent.Core;
using TxTools.CatiaPartTree.Conversion;
using TxTools.CatiaPartTree.Core;
using TxTools.Common.TreeWorkflow;

namespace TxTools.ResourceImporter
{
    internal sealed class HiddenResourceGeometryException : InvalidOperationException
    {
        internal HiddenResourceGeometryException() : base("源装配的几何实例均为隐藏，已跳过。") { }
    }

    internal static class ResourceConversion
    {
        private const string Patterns = "*.jt;*.step;*.stp;*.3dxml;*.cgr;*.catpart;*.catproduct";
        internal const string FileFilter = "支持的模型文件|" + Patterns +
            "|JT|*.jt|STEP|*.step;*.stp|3DXML|*.3dxml|CGR|*.cgr|CATPart / CATProduct|*.catpart;*.catproduct";

        internal static bool Supports(string path)
        {
            return Patterns.Split(';').Any(pattern => string.Equals(pattern.Substring(1),
                Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));
        }

        internal static (string Package, string[] Warnings) PreparePackage(string source, string finalPackage,
            CancellationToken cancel, bool skipHidden = false, bool flattenRoot = false)
        {
            cancel.ThrowIfCancellationRequested();
            string workspace = null, stage = null;
            string operation = "转换资源", path = source;
            try
            {
                source = Path.GetFullPath(source);
                string converted = source;
                var warnings = Array.Empty<string>();
                if (!Path.GetExtension(source).Equals(".jt", StringComparison.OrdinalIgnoreCase))
                {
                    workspace = TxToolsTemp.SessionDirectory("ResourceImporter", "jt");
                    converted = Path.Combine(workspace, "model.jt");
                    warnings = Convert(source, converted, workspace, cancel, skipHidden, flattenRoot);
                }
                cancel.ThrowIfCancellationRequested();

                // Stage on the target volume without materializing a planned folder.
                operation = "生成 COJT";
                path = finalPackage;
                finalPackage = Path.GetFullPath(finalPackage);
                string parent = Path.GetDirectoryName(finalPackage);
                while (!Directory.Exists(parent))
                    parent = Path.GetDirectoryName(parent) ?? throw new DirectoryNotFoundException("找不到可访问的系统库目录。");
                string reservation = Path.Combine(parent, CojtFolderTree.StagePrefix + Path.GetRandomFileName());
                path = reservation;
                CatiaLibraryDestination.CreatePackage(reservation);
                stage = reservation;
                string package = Path.Combine(stage, Path.GetFileName(finalPackage));
                path = package;
                Directory.CreateDirectory(package);
                string jt = PackageJtPath(package);
                path = jt;
                using (var input = File.OpenRead(converted))
                    CopyJt(input, jt, cancel);
                cancel.ThrowIfCancellationRequested();
                stage = null; // The caller owns the staging directory after success.
                return (package, warnings);
            }
            catch (Exception error) when (ResourceImportDiagnostics.IsPathLengthError(error))
            {
                throw new PathTooLongException(ResourceImportDiagnostics.Describe(operation, error, ("相关路径", path)), error);
            }
            finally
            {
                DeleteWorkDirectory(stage);
                DeleteWorkDirectory(workspace);
            }
        }

        internal static string PackageJtPath(string package) => Path.Combine(package, Path.GetFileNameWithoutExtension(package) + ".jt");

        internal static void DeleteWorkDirectory(string directory)
        {
            if (directory == null) return;
            try { Directory.Delete(directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static string[] Convert(string source, string jt, string workspace, CancellationToken cancel, bool skipHidden = false,
            bool flattenRoot = false, Action<string> modelName = null)
        {
            cancel.ThrowIfCancellationRequested();
            source = Path.GetFullPath(source);
            jt = Path.GetFullPath(jt);
            workspace = Path.GetFullPath(workspace);
            string extension = Path.GetExtension(source).ToLowerInvariant();
            var warnings = new List<string>();
            using (var input = File.OpenRead(source))
            {
                if (extension == ".jt")
                {
                    CopyJt(input, jt, cancel);
                    return Array.Empty<string>();
                }
                string digest, option = null;
                switch (extension)
                {
                    case ".step":
                    case ".stp":
                    case ".3dxml":
                        option = "assembly=" + PrepareAssembly(source, extension == ".3dxml", skipHidden, workspace, cancel, warnings, out digest, flattenRoot, modelName);
                        break;
                    case ".3drep":
                    case ".cgr":
                        digest = CatiaImportSource.Hash(input);
                        option = "cgr";
                        break;
                    case ".catpart":
                        digest = CatiaImportSource.Hash(input);
                        break;
                    case ".catproduct":
                        string index = source + ".jtcoords.json";
                        digest = CatiaImportSource.Hash(input);
                        // Real V5 documents own their references. Keep sidecars for
                        // legacy packages and layouts the native reader cannot decode.
                        try
                        {
                            option = "assembly=" + ReadCatiaAssembly(source, workspace, cancel, modelName, warnings);
                        }
                        catch (Exception error) when ((error is NotSupportedException || error is InvalidDataException) && File.Exists(index))
                        {
                            option = "assembly=" + CatProductConversion.WriteIndexedAssembly(source, index, digest, workspace, cancel, modelName);
                            warnings.Add("原生装配解析未完成，已使用校验通过的旧版索引。" + error.Message);
                        }
                        break;
                    default:
                        throw new NotSupportedException("不支持的模型格式：" + extension);
                }
                var arguments = new List<string> { source, jt, digest };
                if (option != null) arguments.Add(option);
                if (skipHidden && extension == ".3dxml") arguments.Add("skiphidden");
                string worker = Path.Combine(Path.GetDirectoryName(typeof(ResourceConversion).Assembly.Location),
                    "CatiaPartTree", "TxTools.CatiaConverter.exe");
                if (!File.Exists(worker)) throw new FileNotFoundException("缺少 JT 转换程序，请完整部署插件运行目录。", worker);
                warnings.AddRange(RunConverter(worker, arguments, workspace, cancel, warnings));
            }
            if (!File.Exists(jt) || new FileInfo(jt).Length < 105)
                throw new IOException("转换程序未生成有效的 JT。");
            return warnings.ToArray();
        }

        private static string ReadCatiaAssembly(string file, string workspace, CancellationToken cancel, Action<string> modelName,
            List<string> warnings)
        {
            var source = NativeProductReader.Read(file, cancel);
            warnings.AddRange(source.Warnings);
            if (!ResourceImportSession.SamePath(file, source.DocumentPath) || source.Parts.Count == 0)
                throw new InvalidDataException("未从所选 CATProduct 读取到可转换的零件实例。");
            var records = new List<AssemblyPartRecord>();
            var indices = new Dictionary<string, int>();
            foreach (var node in source.Root.Walk())
            {
                cancel.ThrowIfCancellationRequested();
                if (!source.Parts.TryGetValue(node.Key, out var part)) continue;
                if (!source.Files.TryGetValue(part.File, out var digest))
                    throw new IOException("请检查 CATIA 装配引用，无法读取 " + part.File);
                indices.Add(node.Key, records.Count);
                records.Add(new AssemblyPartRecord { Name = InstanceName(node), GeometryPath = part.File,
                    Frame = part.Frame, Digest = digest });
            }
            var structure = MapStructure(source.Root, indices);
            if (structure == null) throw new InvalidDataException("CATProduct 中没有可转换的装配结构。");
            string manifest = Path.Combine(workspace, "assembly.bin");
            using (var stream = File.Create(manifest)) AssemblyManifest.Write(stream, records, structure, true);
            modelName?.Invoke(structure.Name);
            return manifest;
        }

        private static void CopyJt(Stream input, string output, CancellationToken cancel)
        {
            var header = new byte[8];
            if (input.Length < 105 || input.Read(header, 0, header.Length) != header.Length ||
                Encoding.ASCII.GetString(header) != "Version ")
                throw new InvalidDataException("JT 文件头无效。");
            input.Position = 0;
            using (var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[1024 * 1024];
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    target.Write(buffer, 0, count);
                }
            }
        }

        private static string PrepareAssembly(string file, bool threeDXml, bool skipHidden, string workspace, CancellationToken cancel,
            List<string> warnings, out string digest, bool flattenRoot, Action<string> modelName)
        {
            var source = threeDXml ? ThreeDXmlSource.Read(file, cancel, allowXmlGeometry: true, readVisibility: skipHidden)
                : StepSource.Read(file, cancel, readVisibility: skipHidden);
            modelName?.Invoke(ProductName(source.Root));
            warnings.AddRange(source.Warnings);
            digest = source.Files[file];
            var candidates = source.Parts.Where(pair => !skipHidden || !pair.Value.Hidden).ToArray();
            if (candidates.Length == 0 && source.Parts.Count != 0)
                throw new HiddenResourceGeometryException();
            var nodes = new Dictionary<string, StructureNode>();
            IndexNodes(source.Root, nodes);
            var definitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (threeDXml)
            {
                int representationIndex = 0;
                using (var archive = ZipFile.OpenRead(file))
                {
                    foreach (var group in candidates.GroupBy(pair => pair.Value.GeometryEntry, StringComparer.OrdinalIgnoreCase))
                    {
                        cancel.ThrowIfCancellationRequested();
                        string issue = group.First().Value.ConversionIssue;
                        if (issue == null)
                        {
                            string extension = ThreeDXmlSource.IsXmlRepresentation(group.Key) ? ".3drep" : ".cgr";
                            string extracted = Path.Combine(workspace, representationIndex++ + extension);
                            try
                            {
                                ThreeDXmlSource.ExtractGeometry(archive, group.Key, extracted, cancel);
                                definitions.Add(group.Key, extracted);
                            }
                            catch (InvalidDataException error) { issue = error.Message; }
                        }
                        if (issue != null)
                            warnings.Add("已跳过 " + InstanceName(nodes[group.First().Key]) + "（" + group.Count() + " 个实例）：" + issue);
                    }
                }
            }
            else
            {
                var groups = candidates.GroupBy(pair => pair.Value.StepDefinition).ToArray();
                var meshable = groups.Where(group => group.First().Value.ConversionIssue == null).Select(group => group.Key).ToArray();
                if (meshable.Length != 0)
                    warnings.AddRange(StepSource.PrepareMeshesWithFallback(file, meshable, workspace, cancel, skipHidden));
                foreach (var group in groups)
                {
                    cancel.ThrowIfCancellationRequested();
                    var first = group.First();
                    string mesh = Path.Combine(workspace, group.Key + ".mesh");
                    string issue = first.Value.ConversionIssue ?? StepSource.MeshIssue(mesh);
                    var node = nodes[first.Key];
                    string label = string.IsNullOrWhiteSpace(node.PartNumber) ? InstanceName(node) : node.PartNumber;
                    if (issue == null)
                    {
                        definitions.Add(group.Key, mesh);
                        string coverage = StepSource.MeshCoverageWarning(mesh);
                        if (coverage != null) warnings.Add(label + "（" + group.Count() + " 个实例）：" + coverage);
                    }
                    else
                        warnings.Add("已跳过 " + label + "（" + group.Count() + " 个实例）：" + issue);
                }
            }
            string GeometryKey(CatiaSourcePart part) => threeDXml ? part.GeometryEntry : part.StepDefinition;
            var parts = candidates.Where(pair => definitions.ContainsKey(GeometryKey(pair.Value))).ToArray();
            if (parts.Length == 0)
                throw new InvalidDataException(string.Join(Environment.NewLine,
                    new[] { "装配没有可导入的面几何。" }.Concat(warnings)));
            var records = new List<AssemblyPartRecord>(parts.Length);
            var partIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var pair in parts)
            {
                cancel.ThrowIfCancellationRequested();
                var part = pair.Value;
                partIndex.Add(pair.Key, records.Count);
                records.Add(new AssemblyPartRecord
                {
                    GeometryPath = definitions[GeometryKey(part)],
                    Name = InstanceName(nodes[pair.Key]),
                    Frame = part.Frame
                });
            }
            // 合成根只为给清单一个非零件的根。它与源根同名时，PS 里会在实例下再套一层同名节点；
            // flattenRoot 时直接把映射后的源根当作清单根，少掉这一层。
            var mapped = MapStructure(source.Root, partIndex);
            var structure = flattenRoot && mapped != null && !mapped.IsPart
                ? mapped
                : new AssemblyStructureNode { Name = ProductName(source.Root) ?? Path.GetFileNameWithoutExtension(file) };
            if (ReferenceEquals(structure, mapped))
                // 直接复用源根时，名称仍取产品名，避免落到节点键（GUID）上。
                structure.Name = ProductName(source.Root) ?? Path.GetFileNameWithoutExtension(file);
            else if (mapped != null) structure.Add(mapped);
            if (structure.Children.Count == 0)
                throw new InvalidDataException("装配层级没有可导入的几何。");
            string manifest = Path.Combine(workspace, "assembly.bin");
            using (var stream = File.Create(manifest))
                AssemblyManifest.Write(stream, records, structure, false);
            return manifest;
        }

        // Convert the source product tree to the output tree and drop branches
        // whose geometry was skipped. Geometry owned by an assembly becomes a
        // part node beneath it, matching ThreeDXmlSource's classification.
        private static AssemblyStructureNode MapStructure(StructureNode node, IDictionary<string, int> partIndex)
        {
            if (!node.IsContainer)
                return partIndex.TryGetValue(node.Key, out int index)
                    ? new AssemblyStructureNode { Name = InstanceName(node), IsPart = true, PartIndex = index }
                    : null;
            var container = new AssemblyStructureNode { Name = InstanceName(node) };
            if (partIndex.TryGetValue(node.Key, out int own))
                container.Add(new AssemblyStructureNode { Name = InstanceName(node), IsPart = true, PartIndex = own });
            foreach (var child in node.Children) container.Add(MapStructure(child, partIndex));
            return container.Children.Count == 0 ? null : container;
        }

        private static string InstanceName(StructureNode node) => string.IsNullOrWhiteSpace(node.SourceName) ? node.Key : node.SourceName;

        // 根产品的真实名称：优先源文件里的实例/文档名，其次是零件号，都没有才退回文件名。
        // 该名称会写进装配清单并成为 JT 的产品名，即 PS 里的「模型默认实例名称」。
        private static string ProductName(StructureNode node)
        {
            if (node == null) return null;
            if (!string.IsNullOrWhiteSpace(node.SourceName)) return node.SourceName.Trim();
            if (!string.IsNullOrWhiteSpace(node.PartNumber)) return node.PartNumber.Trim();
            return null;
        }

        private static void IndexNodes(StructureNode node, IDictionary<string, StructureNode> nodes)
        {
            nodes.Add(node.Key, node);
            foreach (var child in node.Children) IndexNodes(child, nodes);
        }

        private static string[] RunConverter(string executable, IEnumerable<string> arguments, string workspace, CancellationToken cancel,
            IReadOnlyCollection<string> preparationWarnings)
        {
            cancel.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(executable, string.Join(" ", arguments.Select(QuoteArgument)))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                RedirectStandardOutput = true, StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = workspace
            };
            using (var process = Process.Start(start))
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEndAsync();
                try
                {
                    while (!process.WaitForExit(200)) cancel.ThrowIfCancellationRequested();
                    Task.WaitAll(error, output);
                    cancel.ThrowIfCancellationRequested();
                    var warnings = output.Result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .Where(line => line.StartsWith("STEP-WARNING ", StringComparison.Ordinal) ||
                            line.StartsWith("3DXML-WARNING ", StringComparison.Ordinal) ||
                            line.StartsWith("JT-WARNING ", StringComparison.Ordinal))
                        .Select(line => line.Substring(line.IndexOf(' ') + 1)).ToArray();
                    if (process.ExitCode != 0)
                    {
                        string detail = error.Result.Trim();
                        if (detail.Length == 0) detail = output.Result.Trim();
                        string failure = "JT 转换失败（退出码 " + process.ExitCode + "）";
                        throw new IOException(string.Join(Environment.NewLine,
                            new[] { detail.Length == 0 ? failure : failure + "：" + detail }.Concat(preparationWarnings).Concat(warnings)));
                    }
                    return warnings;
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(); }
                        catch (InvalidOperationException) when (process.HasExited) { }
                        process.WaitForExit();
                    }
                }
            }
        }

        private static string QuoteArgument(string value)
        {
            if (value.IndexOf('"') >= 0) throw new IOException("转换路径包含无效引号。");
            int trailing = value.Length - value.TrimEnd('\\').Length;
            return "\"" + value + new string('\\', trailing) + "\"";
        }
    }
}
