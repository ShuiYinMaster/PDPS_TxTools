using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TxTools.ResourceImporter;

namespace TxTools.ResourceLibrary
{
    internal sealed class ModelVersion
    {
        public string Id, Root, ModelKey, Name, Path;
    }

    internal sealed class SupplierLibrary
    {
        public string Id, Name, Category, Path;
        public bool Fst, Csv;
        public List<ModelVersion> Versions = new List<ModelVersion>();
    }

    internal sealed partial class ResourceLibraryForm
    {
        private List<SupplierLibrary> _suppliers = new List<SupplierLibrary>();
        private bool _invalidSuppliers;
        private bool IsLibrary(string id) => id == "project" || id == "personal" || id == "shared" ||
            _suppliers.Any(p => p.Id == id);

        private void LoadSuppliers()
        {
            if (!File.Exists(SuppliersFile))
            {
                _roots.TryGetValue("supplier", out var oldPath);
                _suppliers.Add(new SupplierLibrary { Id = "supplier", Name = "菲斯特焊钳", Category = "焊钳", Path = oldPath, Fst = true });
                return;
            }
            try
            {
                var data = JsonConvert.DeserializeObject<List<SupplierLibrary>>(File.ReadAllText(SuppliersFile));
                if (data == null || data.Any(p => p == null || string.IsNullOrWhiteSpace(p.Name) ||
                    (p.Id != "supplier" && !(p.Id?.StartsWith("supplier-", StringComparison.Ordinal) ?? false)) ||
                    p.Versions == null || p.Versions.Any(v => v == null || string.IsNullOrEmpty(v.Root) || string.IsNullOrEmpty(v.Path))) ||
                    data.Select(p => p.Id).Distinct().Count() != data.Count) throw new JsonException();
                _suppliers = data;
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException)
            {
                _invalidSuppliers = true;
                _configWarning = "无法读取供应商配置，请检查 " + SuppliersFile;
            }
        }

        private async Task EditSuppliers(string action, JObject message)
        {
            if (_invalidSuppliers) throw new IOException(_configWarning);
            // Use a copy so a cancelled picker or failed write never changes a running scan.
            var next = JsonConvert.DeserializeObject<List<SupplierLibrary>>(JsonConvert.SerializeObject(_suppliers));
            bool link = action == "link" || action == "unlink";
            string id = link ? _kind : (string)message["kind"];
            var profile = next.Find(p => p.Id == id);
            var name = ((string)message["name"] ?? "").Trim();
            string focus = null;
            if (action == "supplierSave")
            {
                if (name.Length == 0 || name.Length > 64 || next.Any(p => p != profile && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("请填写不重复的库名称，最多 64 个字符。");
                if (profile == null)
                {
                    if (!string.IsNullOrEmpty(id)) throw new InvalidOperationException("供应商库已变更。");
                    profile = new SupplierLibrary { Id = "supplier-" + Guid.NewGuid().ToString("N") };
                    next.Add(profile);
                }
                profile.Name = name;
                profile.Category = ((string)message["category"] ?? "").Trim();
                if (profile.Category.Length == 0) profile.Category = "通用";
                if (profile.Category.Length > 24) throw new InvalidOperationException("分类名称过长。");
                profile.Fst = (bool?)message["fst"] == true;
                profile.Csv = !profile.Fst && (bool?)message["csv"] == true;
                if (string.IsNullOrEmpty(profile.Path) || (bool?)message["pick"] == true)
                {
                    using (var picker = new FolderBrowserDialog { Description = profile.Fst ?
                        "选择包含 data.xls 的菲斯特兼容目录" : "选择厂商模型或非标件目录",
                        ShowNewFolderButton = false, SelectedPath = profile.Path ?? "" })
                    {
                        if (picker.ShowDialog(this) != DialogResult.OK) return;
                        profile.Path = picker.SelectedPath;
                    }
                }
                if (profile.Fst && !File.Exists(Path.Combine(profile.Path, "data.xls")))
                    throw new IOException("该目录没有 data.xls。普通模型请选择“模型目录”。");
                if (profile.Csv && !File.Exists(Path.Combine(profile.Path, "catalog.csv")))
                    throw new IOException("请选择包含 catalog.csv 和模型文件的目录。");
                id = profile.Id;
            }
            else if (profile == null) throw new InvalidOperationException("请先选择供应商库。");
            else if (action == "supplierRemove")
            {
                next.Remove(profile);
                id = _kind == id ? "project" : _kind;
            }
            else
            {
                var item = Lookup((string)message["id"]);
                if (action == "unlink")
                {
                    if (item.VersionId == null || profile.Versions.RemoveAll(v => v.Id == item.VersionId) != 1)
                        throw new InvalidOperationException("找不到已关联的版本。");
                    focus = Lookup(item.ParentId).ModelKey;
                }
                else
                {
                    var original = item.ParentId == null ? item : Lookup(item.ParentId);
                    if (name.Length == 0 || name.Length > 48 || profile.Versions.Any(v =>
                        ResourceImportSession.SamePath(v.Root, profile.Path) &&
                        string.Equals(v.ModelKey, original.ModelKey, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("请为该型号填写不重复的版本名称。");
                    string path;
                    if ((bool?)message["cojt"] == true)
                    {
                        using (var picker = new FolderBrowserDialog { Description = "选择 .cojt 文件夹", ShowNewFolderButton = false })
                        {
                            if (picker.ShowDialog(this) != DialogResult.OK) return;
                            path = picker.SelectedPath;
                            if (!path.EndsWith(".cojt", StringComparison.OrdinalIgnoreCase))
                                throw new IOException("请选择 .cojt 文件夹。");
                        }
                    }
                    else using (var picker = new OpenFileDialog { Filter = "JT 模型|*.jt", CheckFileExists = true })
                    {
                        if (picker.ShowDialog(this) != DialogResult.OK) return;
                        path = picker.FileName;
                        if (!path.EndsWith(".jt", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择 JT 模型。");
                    }
                    CrossEnvIO.TransferPaths.CheckParents(path);
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("不能关联文件链接。");
                    focus = Guid.NewGuid().ToString("N");
                    profile.Versions.Add(new ModelVersion { Id = focus, Root = profile.Path, Name = name, Path = path, ModelKey = original.ModelKey });
                }
            }
            var temp = SuppliersFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonConvert.SerializeObject(next, Formatting.Indented));
                if (File.Exists(SuppliersFile)) File.Replace(temp, SuppliersFile, null);
                else File.Move(temp, SuppliersFile);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            _suppliers = next;
            await Scan(id);
            if (focus != null && _kind == id && _catalog != null)
            {
                var target = _catalog.Items.Values.FirstOrDefault(r => action == "link" ? r.VersionId == focus :
                    r.VersionId == null && r.ModelKey == focus);
                if (target != null) Send(new { action = "focus", id = target.Id });
            }
        }
    }
}
