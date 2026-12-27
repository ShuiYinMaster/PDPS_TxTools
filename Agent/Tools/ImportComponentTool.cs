// 使用 ResourceImporter 的库路径插入和引用校验流程，保留已有 COJT 的原型数据。
using System;
using System.IO;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;
using TxTools.CrossEnvIO;
using TxTools.ResourceImporter;

namespace TxTools.Agent.Core
{
    public sealed class ImportComponentTool : TxAgentToolBase
    {
        public override string Name => "import_component";
        public override bool IsReadOnly => false;
        public override string Description =>
            "仅 PS，PD 资源导入请用 preview_pd_import 和 pd_resource。将已有 .cojt 目录插入当前离线工程的物理根树，并校验库引用。"
            + "库内模型直接插入，库外模型先复制到系统库，同名目标不会覆盖。";

        private static readonly JObject Schema = JObject.Parse(@"{
            'type': 'object', 'additionalProperties': false,
            'properties': {
                'path': { 'type': 'string', 'description': '已有 .cojt 目录的绝对路径，探查时可省略' },
                'name': { 'type': 'string', 'description': '可选的场景实例名，默认使用模型内置名称' },
                'library_dir': { 'type': 'string', 'description': '可选的系统库内目标目录绝对路径。默认沿用库内原位置，库外模型复制到库根' },
                'x': { 'type': 'number' },
                'y': { 'type': 'number' },
                'z': { 'type': 'number' },
                'probe': { 'type': 'boolean', 'description': '仅检查离线工程、系统库及指定路径，不复制或插入' }
            }
        }");

        public override JObject InputSchema => (JObject)Schema.DeepClone();

        public override string Execute(JObject input)
        {
            string status = "";
            try
            {
                if (input != null)
                    foreach (var field in input.Properties())
                        if (Schema["properties"][field.Name] == null) return "Error: 不支持参数 " + field.Name + "，请按当前工具定义调用。";
                bool probe = input?.Value<bool?>("probe") ?? false;
                string path = GetString(input, "path")?.Trim().Trim('"');
                if (!probe && string.IsNullOrWhiteSpace(path)) return "Error: path 不能为空。";

                var doc = TxApplication.ActiveDocument;
                var session = new ResourceImportSession();
                string library = session.Library;
                if (string.IsNullOrWhiteSpace(path)) return "离线工程已打开，系统库：" + library;

                string source = Path.GetFullPath(path).TrimEnd('\\', '/');
                if (!source.EndsWith(".cojt", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(source))
                    return "Error: 请指定已有的 .cojt 目录：" + source;

                string folder = GetString(input, "library_dir")?.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(folder))
                    folder = CojtTransfer.RelativeToRoot(source, library) == null ? library : Path.GetDirectoryName(source);
                folder = Path.GetFullPath(folder);
                session.CheckFolder(folder, allowMissing: true);
                string destination = Path.Combine(folder, Path.GetFileName(source));
                bool copy = !ResourceImportSession.SamePath(source, destination);
                if (copy && (Directory.Exists(destination) || File.Exists(destination)))
                    return "Error: 目标已存在，未覆盖：" + destination;
                string issue = LibraryInsertion.SupportIssue(destination);
                if (!string.IsNullOrEmpty(issue)) return "Error: " + issue;
                if (probe) return (copy ? "将复制后插入：" : "将直接插入：") + destination;

                string name = GetString(input, "name")?.Trim() ?? string.Empty;
                var position = input["x"] == null && input["y"] == null && input["z"] == null
                    ? null : new TxVector(input.Value<double>("x"), input.Value<double>("y"), input.Value<double>("z"));

                session.EnsureDocument();
                if (copy)
                {
                    string detail = "";
                    if (!CojtTransfer.CopyCojtDirectory(source, folder, message => detail = message))
                        return "Error: " + detail;
                    status = "\n已复制到系统库：" + destination;
                }

                // PS 报错时可能已创建实例，保留正式库文件并避免重复插入。
                session.EnsureDocument();
                using (var undo = SceneUndoScope.Begin(doc, "导入组件"))
                {
                    var result = ComponentIO.LoadCojts(new[] { destination }, library,
                        index => undo.EnsureDocument(), allowRoot: true, instanceName: index => name)[0];
                    undo.EnsureDocument();
                    if (result.Instance != null || result.CreatedBeforeError?.Count > 0)
                        status += "\n场景中已有新增对象，请核对后再试。";
                    ComponentIO.VerifyLoadedCojt(result, destination, library);
                    var instance = result.Instance;
                    if (name.Length > 0) instance.Name = name;
                    if (position != null)
                        ((ITxLocatableObject)instance).AbsoluteLocation = new TxTransformation { Translation = position };
                    return $"导入完成。对象：{instance.Name} [{instance.Id}]\n库路径：{destination}";
                }
            }
            catch (Exception error)
            {
                return "Error: " + error.Message + status;
            }
        }
    }
}
