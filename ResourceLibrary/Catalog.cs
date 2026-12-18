using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json;
using TxTools.ResourceImporter;

namespace TxTools.ResourceLibrary
{
    internal sealed class CojtPrototype
    {
        public string Type, Family;
    }

    // IDs are scoped to one catalog snapshot. Never accept a file path from the page.
    internal sealed class LibraryItem
    {
        public string Id, Model, Kind, Folder, Format;
        public string Extension => Path.GetExtension(Source);
        public string Type, Transformer, Motor, Arm, Flange, TransformerPosition;
        public CojtPrototype[] Prototypes;
        public string ClassificationIssue;
        public double? Depth, Width, Force, Stroke, Offset;
        internal string Source, Picture, Drawing;
        public bool HasModel => Source != null;
        public bool HasPicture => Picture != null;
        public bool HasDrawing => Drawing != null;
        internal bool PreviewOnly;
        public string VersionId, VersionName, ParentId;
        public Dictionary<string, string> Parameters;
        internal string ModelKey => Path.Combine(Folder, Kind == "supplier" ? Model : Path.GetFileName(Source));
        internal LibraryItem CopyForVersion() => (LibraryItem)MemberwiseClone();
        public bool CanImport => CanPreview && !PreviewOnly;
        public bool CanPreview => HasModel;
    }

    internal sealed class Catalog
    {
        internal readonly Dictionary<string, LibraryItem> Items = new Dictionary<string, LibraryItem>();
        internal readonly List<string> Warnings = new List<string>();
        private readonly CancellationToken _cancel;
        private Catalog(CancellationToken cancel) { _cancel = cancel; }

        internal static Catalog Read(string root, string kind, CancellationToken cancel)
        {
            var result = new Catalog(cancel);
            root = Path.GetFullPath(root);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("资源目录不可用，请检查连接或重新选择目录。");
            if (kind == "supplier") result.ReadFst(root);
            else result.ReadFolder(root, kind);
            return result;
        }

        private void Add(LibraryItem item)
        {
            item.Id = Guid.NewGuid().ToString("N");
            Items.Add(item.Id, item);
        }

        // Bound the size of each WebView message, not the number of resources in a library.
        internal IEnumerable<string> Messages()
        {
            const int batchSize = 1024;
            var batch = new List<LibraryItem>(batchSize);
            var settings = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };
            foreach (var item in Items.Values)
            {
                _cancel.ThrowIfCancellationRequested();
                if (batch.Count == batchSize)
                {
                    yield return JsonConvert.SerializeObject(new { action = "catalogBatch", items = batch, total = Items.Count }, settings);
                    batch.Clear();
                }
                batch.Add(item);
            }
            yield return JsonConvert.SerializeObject(new { action = "catalog", items = batch, warnings = Warnings.Take(5) }, settings);
        }

        private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        // A CSV can annotate only files already discovered by ReadFolder. A cell never grants file access.
        internal void ReadParameters(string root)
        {
            string path = Path.Combine(root, "catalog.csv");
            if (IsLink(path)) throw new IOException("参数表不能使用文件链接。");
            var rows = Agent.Core.FileParserService.ParseCsvText(File.ReadAllText(path, new System.Text.UTF8Encoding(false, true)), ',');
            var fields = rows.FirstOrDefault()?.Select(f => f.Trim()).ToList();
            if (fields == null || !fields.Contains("路径") || fields.Any(string.IsNullOrEmpty) ||
                fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count)
                throw new InvalidDataException("catalog.csv 首行须包含“路径”，列名不能为空或重复。");
            var byPath = Items.Values.ToDictionary(i => i.ModelKey, StringComparer.OrdinalIgnoreCase);
            int key = fields.IndexOf("路径"), rejected = 0;
            foreach (var row in rows.Skip(1))
            {
                _cancel.ThrowIfCancellationRequested();
                if (row.All(string.IsNullOrWhiteSpace)) continue;
                if (row.Count != fields.Count || !byPath.TryGetValue(row[key].Trim().Replace('/', '\\').TrimEnd('\\'), out var item)
                    || item.Parameters != null) { rejected++; continue; }
                item.Parameters = new Dictionary<string, string>();
                for (int i = 0; i < fields.Count; i++)
                    if (i != key && !string.IsNullOrWhiteSpace(row[i])) item.Parameters.Add(fields[i], row[i].Trim());
                double? Metric(string field) => item.Parameters.TryGetValue(field, out var text) &&
                    double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) &&
                    n >= 0 && !double.IsInfinity(n) ? n : (double?)null;
                item.Depth = Metric("喉深");
                item.Width = Metric("喉宽");
                item.Force = Metric("加压力");
                item.Stroke = Metric("工作行程");
            }
            if (rejected > 0) Warnings.Add("catalog.csv 有 " + rejected + " 行路径未匹配、重复或列数不符。");
        }

        internal void AttachVersions(IEnumerable<ModelVersion> versions)
        {
            var lookup = versions.ToLookup(v => v.ModelKey, StringComparer.OrdinalIgnoreCase);
            if (lookup.Count == 0) return;
            foreach (var original in Items.Values.ToArray())
            {
                _cancel.ThrowIfCancellationRequested();
                foreach (var v in lookup[original.ModelKey])
                {
                    var item = original.CopyForVersion();
                    item.ParentId = original.Id;
                    item.VersionId = v.Id;
                    item.VersionName = v.Name;
                    item.Format = Path.GetExtension(v.Path).TrimStart('.').ToUpperInvariant();
                    item.Prototypes = null;
                    item.ClassificationIssue = null;
                    item.PreviewOnly = false;
                    item.Source = null;
                    try
                    {
                        FileSystemInfo file = item.Format == "COJT" ? (FileSystemInfo)new DirectoryInfo(v.Path) : new FileInfo(v.Path);
                        if ((item.Format != "COJT" && item.Format != "JT") || !file.Exists || IsLink(v.Path))
                            throw new IOException("关联文件不可用");
                        item.Source = v.Path;
                        if (file is DirectoryInfo) ReadPrototypes(item);
                        item.Picture = PictureFor(file, Path.GetDirectoryName(v.Path), Path.GetFileNameWithoutExtension(v.Path)) ?? original.Picture;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    { Warnings.Add(original.Model + " · " + v.Name + " · " + ex.Message); }
                    Add(item);
                }
            }
        }

        private static void ReadPrototypes(LibraryItem item)
        {
            var path = Path.Combine(item.Source, "TuneData.xml");
            try
            {
                if (IsLink(path)) { item.ClassificationIssue = "已跳过 TuneData.xml 链接"; return; }
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2 * 1024 * 1024
                }))
                {
                    // Only prototype declarations describe the resource. Other Type nodes can belong to model data.
                    string Field(XElement parent, string name) =>
                        parent.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
                    var records = XDocument.Load(reader).Descendants()
                        .Where(e => e.Name.LocalName == "ProcessModelPrototype")
                        .SelectMany(e => e.Elements().Where(c => c.Name.LocalName == "ProcessModelType"))
                        .Select(e => new { Type = Field(e, "Type"), Family = Field(e, "Family") })
                        .Where(p => !string.IsNullOrEmpty(p.Type)).Distinct()
                        .Select(p => new CojtPrototype { Type = p.Type, Family = p.Family }).ToArray();
                    if (records.Length == 0) item.ClassificationIssue = "TuneData.xml 未定义设备类型";
                    else item.Prototypes = records;
                }
            }
            catch (FileNotFoundException) { item.ClassificationIssue = "缺少 TuneData.xml"; }
            catch (XmlException) { item.ClassificationIssue = "TuneData.xml 无法解析或超出大小限制"; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            { item.ClassificationIssue = "TuneData.xml 无法读取"; }
        }

        private static string PictureFor(FileSystemInfo entry, string folder, string name)
        {
            if (entry is DirectoryInfo)
            {
                var bmp = Path.Combine(entry.FullName, "preview.bmp");
                if (File.Exists(bmp) && !IsLink(bmp)) return bmp;
                var preview = new DirectoryInfo(Path.Combine(entry.FullName, "preview"));
                if (preview.Exists && !IsLink(preview.FullName))
                {
                    var image = preview.EnumerateFiles("*.bmp")
                        .Where(f => !IsLink(f.FullName))
                        .OrderByDescending(f => f.Name.Equals(name + ".bmp", StringComparison.OrdinalIgnoreCase))
                        .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                    if (image != null) return image.FullName;
                }
            }
            var png = Path.Combine(folder, name + ".png");
            return File.Exists(png) && !IsLink(png) ? png : null;
        }

        private static string Match(string root, string folder, string file, params string[] formats)
        {
            if (string.IsNullOrWhiteSpace(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !formats.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) return null;
            var directory = Path.Combine(root, folder);
            var path = Path.Combine(directory, file);
            return File.Exists(path) && !IsLink(directory) && !IsLink(path) ? path : null;
        }

        private void ReadFst(string root)
        {
            var file = Path.Combine(root, "data.xls");
            if (!File.Exists(file) || IsLink(file)) throw new FileNotFoundException("请选择包含 data.xls、bmp、step、dwg 的菲斯特焊钳目录。");
            string provider = new[] { "Microsoft.ACE.OLEDB.16.0", "Microsoft.ACE.OLEDB.12.0" }
                .FirstOrDefault(p => System.Type.GetTypeFromProgID(p) != null);
            if (provider == null) throw new InvalidOperationException("读取 data.xls 需要 64 位 Microsoft Access 数据库引擎 (ACE)。");
            var settings = new OleDbConnectionStringBuilder { Provider = provider, DataSource = file,
                ["Mode"] = "Read", ["Extended Properties"] = "Excel 8.0;HDR=YES;IMEX=1" };
            var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var connection = new OleDbConnection(settings.ConnectionString))
            using (var query = new OleDbCommand("SELECT * FROM [Sheet1$]", connection))
            {
                connection.Open();
                using (var row = query.ExecuteReader())
                {
                    string Field(string name) => Convert.ToString(row[name], CultureInfo.InvariantCulture).Trim();
                    double? Number(string name) => double.TryParse(Field(name), NumberStyles.Float, CultureInfo.InvariantCulture,
                        out var n) && !double.IsInfinity(n) && !double.IsNaN(n) ? n : (double?)null;
                    while (row.Read())
                    {
                        _cancel.ThrowIfCancellationRequested();
                        var model = Field("XingHao");
                        if (model.Length == 0) continue;
                        if (!models.Add(model)) { Warnings.Add("重复型号已跳过 " + model); continue; }
                        Add(new LibraryItem
                        {
                            Model = model, Kind = "supplier", Folder = "", Format = "STEP",
                            Type = Field("QiangXing"), Transformer = Field("BianYaQi"), Motor = Field("MaDaWeiZhi"),
                            Arm = Field("DianJiBi"), Flange = Field("FaLanWeiZhi"), TransformerPosition = Field("BianYaQiWeiZhi"),
                            Depth = Number("HouShen"), Width = Number("HouKuan"), Force = Number("JiaYaLi"),
                            Stroke = Number("GongZuoXingCheng"), Offset = Number("PianXin"),
                            Source = Match(root, "step", Field("Tu"), ".stp", ".step"),
                            Picture = Match(root, "bmp", Field("Bmp"), ".png"),
                            Drawing = Match(root, "dwg", Field("Dwg"), ".dwg")
                        });
                    }
                }
            }
            if (Items.Count == 0) throw new InvalidDataException("参数表中没有可用的焊钳型号。");
        }

        private void ReadFolder(string root, string kind)
        {
            var dirs = new Stack<string>();
            dirs.Push(root);
            while (dirs.Count > 0)
            {
                _cancel.ThrowIfCancellationRequested();
                var folder = dirs.Pop();
                try
                {
                    foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                    {
                        _cancel.ThrowIfCancellationRequested();
                        if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0 ||
                            entry.Name.StartsWith(CojtFolderTree.StagePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var format = entry.Extension.TrimStart('.').ToUpperInvariant();
                        if (entry is DirectoryInfo)
                        {
                            if (format != "COJT") { dirs.Push(entry.FullName); continue; }
                        }
                        bool previewOnly = format == "STL" || format == "OBJ" || format == "JTMESH" || format == "3DREP";
                        if (!(entry is DirectoryInfo) && !previewOnly && !ResourceConversion.Supports(entry.FullName)) continue;
                        var name = Path.GetFileNameWithoutExtension(entry.Name);
                        string picture = null;
                        try { picture = PictureFor(entry, folder, name); }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        { Warnings.Add(entry.FullName + " · 无法读取预览图"); }
                        var item = new LibraryItem
                        {
                            Kind = kind, Folder = folder.Substring(root.Length).TrimStart('\\'), Model = name,
                            Format = format == "STP" ? "STEP" : format, Source = entry.FullName,
                            Picture = picture, PreviewOnly = previewOnly
                        };
                        if (entry is DirectoryInfo) ReadPrototypes(item);
                        Add(item);
                    }
                }
                catch (Exception ex) when (folder != root && (ex is UnauthorizedAccessException || ex is IOException))
                { Warnings.Add(folder + " · " + ex.Message); }
            }
        }
    }
}
