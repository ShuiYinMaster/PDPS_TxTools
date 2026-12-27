using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.Agent.Core;
using TxTools.WeldPointImporter;
using TxTools.ProcessDesigner;

namespace TxTools.Agent.Tools
{
    // Only explicit interactive entry points. Never resolve types or methods from model input.
    internal sealed class PluginEntry
    {
        internal readonly string Id, Title;
        internal readonly Action Open;
        internal readonly string[] Tools;

        private PluginEntry(string id, string title, Action open, params string[] tools)
        {
            Id = id;
            Title = title;
            Open = open;
            Tools = tools;
        }

        internal static readonly PluginEntry[] All =
        {
            new PluginEntry("pd_part", "PD 零件导入 · PartLibrary 与复合零件", () => new DesignerPartTreeCommand().Execute(null), "preview_pd_import", "apply_pd_import", "pd_import_result", "catia_read_tree"),
            new PluginEntry("pd_resource", "PD 资源导入 · ResourceLibrary 与复合资源", () => new DesignerResourceImporterCommand().Execute(null), "preview_pd_import", "apply_pd_import", "pd_import_result"),
            new PluginEntry("pd_weld", "PD 焊点导入 · MfgLibrary", () => new DesignerWeldMfgImporterCommand().Execute(null), "preview_pd_import", "apply_pd_import", "pd_import_result", "preview_weld_duplicates"),
            new PluginEntry("weld_import", "焊点导入、查重、刷新同名 MFG 焊点", () => new WeldPointImporterCommand().Execute(null), "preview_weld_duplicates", "preview_weld_import", "apply_weld_import"),
            new PluginEntry("weld_matrix", "点位矩阵、顺序编辑与回放", () => new WeldPointMatrix.WeldPointMatrixCommand().Execute(null), "preview_weld_workflow", "apply_weld_workflow", "weld_workflow_result"),
            new PluginEntry("weld_group", "焊点自动分组、零件结构分序", () => new WeldSpotGrouper.WeldSpotGrouperCmd().Execute(null), "preview_weld_workflow", "apply_weld_workflow", "weld_workflow_result"),
            new PluginEntry("weld_allocate", "焊点分配、参考轨迹匹配、机器人负载均衡", () => new WeldSpotAllocator.AllocatorCommand().Execute(null), "preview_weld_workflow", "apply_weld_workflow", "weld_workflow_result"),
            new PluginEntry("weld_annotate", "焊点标注与截图", () => new WeldAnnotator.WeldPointAnnotatorCmd().Execute(null), "export_weld_screenshots"),
            new PluginEntry("linkage", "连杆运动学、已有机构关节与偏置", () => new LinkageKinematics.LinkageCommand().Execute(null), "inspect_selected_linkage", "preview_linkage", "apply_linkage"),
            new PluginEntry("robot_base", "机器人 BASE0 校验与修正", () => new RobotBaseChecker.RobotBaseCheckerCommand().Execute(null), "check_robot_base", "correct_robot_base"),
            new PluginEntry("reachability", "机器人可达性分析", () => new RobotReachabilityChecker.Plugin.RobotReachabilityCheckerCmd().Execute(null), "check_reachability", "preview_weld_workflow"),
            new PluginEntry("path", "焊接路径规划、焊序优化与动态干涉回放", () => new AutoPathPlanner.AutoPathPlannerCommand().Execute(null), "preview_weld_workflow", "apply_weld_workflow", "weld_workflow_result"),
            new PluginEntry("device_z", "设备调平与 Z 向落地", null, "scan_devices_z", "align_devices_z"),
            new PluginEntry("footing", "地脚图导出 DXF", () => new FootingPlanExport.FootingPlanExportCommand().Execute(null)),
            new PluginEntry("fence", "围栏创建与更新", () => new FenceBuilder.FenceBuilderCommand().Execute(null)),
            new PluginEntry("solid", "线转实体", () => new LineToSolid.LineToSolidCommand().Execute(null)),
            new PluginEntry("resource", "PS 资源模型转换与导入（直接工具仅插入已有 COJT）", () => new ResourceImporter.ResourceImporterCommand().Execute(null), "import_component"),
            new PluginEntry("catia_tree", "PS CATIA 零件树导入（直接工具仅建空层级）", () => new CatiaPartTree.CatiaPartTreeCmd().Execute(null), "catia_read_tree", "import_catia_tree_to_parts"),
            new PluginEntry("color_export", "按颜色导出", () => new ExportByColor.ExportByColorCmd().Execute(null)),
            new PluginEntry("cross_env", "跨环境导入导出", () => new CrossEnvIO.CrossEnvIOCmd().Execute(null)),
            new PluginEntry("record", "仿真录像", () => new AutoRecorder.AutoRecorderCmd().Execute(null))
        };
    }

    internal sealed class PluginCatalogTool : TxAgentToolBase
    {
        private readonly ToolRegistry _registry;
        internal PluginCatalogTool(ToolRegistry registry) { _registry = registry; }
        public override string Name => "list_txtools_plugins";
        public override string Description => "查询 TxTools 插件目录（静态能力，不检测当前宿主）。Process Designer 请查 PD，PS 与 PD 入口不可混用。按插件 ID、中文关键词或工具名搜索，返回可直接调用的相关工具及读写属性。指定 exact_id 获取参数说明。空列表表示没有匹配项。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'properties':{
                'query':{'type':'string'},'exact_id':{'type':'string'}}}");

        public override string Execute(JObject input)
        {
            string query = GetString(input, "query", "").Trim();
            string id = GetString(input, "exact_id", "").Trim();
            var result = new JArray();
            foreach (var entry in PluginEntry.All)
            {
                if (id.Length > 0 && id != entry.Id) continue;
                var related = new JArray();
                string host = entry.Id.StartsWith("pd_", StringComparison.Ordinal) ? "Process Designer" : "Process Simulate";
                var keywords = host + " " + entry.Id + " " + entry.Title;
                foreach (string name in entry.Tools)
                {
                    if (!ToolGate.ShouldExpose(name) || !_registry.TryGet(name, out var tool)) continue;
                    keywords += " " + name;
                    var info = new JObject { ["name"] = name, ["read_only"] = tool.IsReadOnly };
                    if (id.Length > 0)
                    {
                        info["description"] = tool.Description;
                        info["input_schema"] = tool.InputSchema;
                    }
                    related.Add(info);
                }
                if (keywords.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                result.Add(new JObject { ["id"] = entry.Id, ["title"] = entry.Title, ["host"] = host, ["can_open"] = entry.Open != null, ["related_tools"] = related });
            }
            return JsonConvert.SerializeObject(new { plugins = result, ui_only_action = "open_txtools_plugin" });
        }
    }

    public sealed class OpenPluginTool : TxAgentToolBase
    {
        public override string Name => "open_txtools_plugin";
        public override bool IsReadOnly => false;
        public override string Description => "仅在用户明确需要交互窗口时使用。按 list_txtools_plugins 返回的 id 打开对应宿主的插件窗口。PD 使用 pd_part、pd_resource、pd_weld。仅 pd_resource 可传 files 追加模型。不会提交入库，不得报告导入完成。";
        public override JObject InputSchema
        {
            get
            {
                var schema = JObject.Parse(@"{'type':'object','additionalProperties':false,
                    'required':['id'],'properties':{'id':{'type':'string'},
                    'files':{'type':'array','minItems':1,'items':{'type':'string'},'description':'仅 pd_resource，模型文件绝对路径'}}}");
                schema["properties"]["id"]["enum"] = new JArray(PluginEntry.All.Where(p => p.Open != null).Select(p => p.Id));
                return schema;
            }
        }
        public override string Execute(JObject input)
        {
            var id = input?["id"];
            if (id?.Type != JTokenType.String || input.Properties().Any(p => p.Name != "id" && p.Name != "files")) return "Error: 请检查 id 和 files。";
            var entry = PluginEntry.All.FirstOrDefault(p => p.Id == (string)id);
            if (entry?.Open == null) return "Error: 此 ID 不支持打开窗口，请先调用 list_txtools_plugins。";
            if (TxApplication.ActiveDocument == null) return "Error: 请先打开对应宿主的工程。";
            try
            {
                var files = DesignerImportPlan.FilesForWindow(entry.Id, input["files"]);
                if (entry.Id.StartsWith("pd_", StringComparison.Ordinal))
                {
                    if (TxApplication.PlatformType != TxPlatformType.EmServer)
                        return "Error: PD 导入需要 Process Designer on eMServer。";
                    DesignerLibraryImport.Services(TxApplication.ActiveDocument);
                }
                if (files != null) new DesignerResourceImporterCommand().Execute(files);
                else entry.Open();
            }
            catch (Exception error) { return "Error: " + error.GetBaseException().Message; }
            return JsonConvert.SerializeObject(new { id = entry.Id, status = "open_requested", needs_user_interaction = true });
        }
    }

    public sealed class InspectSelectedLinkageTool : TxAgentToolBase
    {
        public override string Name => "inspect_selected_linkage";
        public override string Description => "只读检查当前唯一选中的运动学设备，返回 Link、几何数量、关节连接和从动公式。无需打开编辑窗口。";
        public override string Execute(JObject input)
        {
            if (TxApplication.ActiveDocument == null) return "Error: 请先打开 PS 工程。";
            var selection = TxApplication.ActiveSelection.GetItems().Cast<ITxObject>().ToList();
            if (selection.Count != 1 || !(selection[0] is ITxKinematicsModellable target))
                return "Error: 请只选中一个支持运动学的设备。";
            return LinkageChange.Inspect(target);
        }
    }

    public sealed class PreviewWeldDuplicatesTool : TxAgentToolBase
    {
        public override string Name => "preview_weld_duplicates";
        public override string Description => "用焊点导入插件的查重算法预检同一坐标系的 XYZ 数组（毫米），按输入顺序保留，返回从 0 开始的索引和距离。只检查传入点，不读写场景。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'required':['points','tolerance_mm'],
            'properties':{'points':{'type':'array','minItems':1,'maxItems':2000,
                'items':{'type':'array','minItems':3,'maxItems':3,'items':{'type':'number'}}},
                'tolerance_mm':{'type':'number','minimum':0.000001,'maximum':1000}}}");

        private static bool Numeric(JToken t) => t?.Type == JTokenType.Float || t?.Type == JTokenType.Integer;

        public override string Execute(JObject input)
        {
            var rows = input?["points"] as JArray;
            var tolerance = input?["tolerance_mm"];
            if (rows == null || rows.Count < 1 || rows.Count > 2000 || !Numeric(tolerance) || input.Count != 2)
                return "Error: 需要 1..2000 个 points 和数值 tolerance_mm。";
            double mm = (double)tolerance;
            if (!ImportPoint.IsFinite(mm) || mm < 0.000001 || mm > 1000) return "Error: 容差范围 0.000001..1000 mm。";
            var points = new List<ImportPoint>();
            foreach (var row in rows)
            {
                if (!(row is JArray xyz) || xyz.Count != 3 || !xyz.All(t => Numeric(t) && ImportPoint.IsFinite((double)t)))
                    return "Error: 点 " + points.Count + " 需要三个有限数值。";
                points.Add(new ImportPoint("", xyz.Values<double>().ToArray()));
            }
            var matches = DuplicatePoints.Find(points, mm);
            return JsonConvert.SerializeObject(new {
                total = points.Count, kept = points.Count - matches.Count, duplicate_count = matches.Count,
                truncated = matches.Count > 100,
                duplicates = matches.OrderBy(m => m.Key).Take(100).Select(m => new {
                    index = m.Key, kept_index = m.Value.Kept, distance_mm = m.Value.Distance })
            });
        }
    }
}
