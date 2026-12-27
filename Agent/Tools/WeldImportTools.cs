using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.Agent.Core;
using TxTools.Common;
using TxTools.WeldPointImporter;

namespace TxTools.Agent.Tools
{
    // Both tools share one short-lived plan per registry. SDK access stays on the PS UI thread.
    internal sealed class WeldImportPlan
    {
        internal string Id, Conversation, Operation, Mode, Snapshot;
        internal DateTime Expires;
        internal TxDocument Document;
        internal long Generation;
        internal ImportPoint[] Points;
        internal HashSet<string> Existing;
        internal int NearCount, ProjectionCount;

        internal void CheckDocument()
        {
            if (Document == null || !Equals(Document, TxApplication.ActiveDocument) ||
                Generation != SceneUndoScope.DocumentGeneration || Conversation != AgentContext.CurrentConvId())
                throw new InvalidOperationException("工程或对话已切换，请重新预检。");
        }

        internal Dictionary<string, TxWeldPoint> ReadTargets()
        {
            CheckDocument();
            var names = new HashSet<string>(Points.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
            var found = new Dictionary<string, TxWeldPoint>(StringComparer.OrdinalIgnoreCase);
            foreach (TxWeldPoint weld in Document.MfgRoot.GetAllDescendants(new TxTypeFilter(typeof(TxWeldPoint))))
            {
                if (!names.Contains(weld.Name)) continue;
                if (found.ContainsKey(weld.Name))
                    throw new InvalidOperationException("MFG 存在同名焊点，无法唯一复核：" + weld.Name);
                found.Add(weld.Name, weld);
            }
            return found;
        }

        internal static double[] XYZ(TxVector v) => new[] { v.X, v.Y, v.Z };

        internal string Capture(Dictionary<string, TxWeldPoint> found)
        {
            if (found.Count < Points.Length)
            {
                var root = Document.OperationRoot;
                foreach (ITxObject op in root.GetDirectDescendants(new TxTypeFilter(typeof(ITxOperation))))
                    if (string.Equals(op.Name, Operation, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("根操作已存在，请使用新的操作名称。");
                if (!root.CanCreateWeldOperation(new TxWeldOperationCreationData(Operation)))
                    throw new InvalidOperationException("当前工程不能新建焊接操作。");
            }
            return JsonConvert.SerializeObject(found.Values.OrderBy(w => w.Name, StringComparer.Ordinal).Select(w => new {
                w.Id, w.Name, xyz = XYZ(w.AbsoluteLocation.Translation),
                projections = w.WeldLocationOperations.Cast<TxWeldLocationOperation>().OrderBy(l => l.Id.ToString()).Select(l => new {
                    l.Id, xyz = l.ProjectedLocation == null ? null : XYZ(l.ProjectedLocation.Translation)
                })
            }));
        }

        internal static bool At(ImportPoint point, TxVector v)
        {
            const double epsilon = 0.001;
            return Math.Abs(point.X - v.X) <= epsilon && Math.Abs(point.Y - v.Y) <= epsilon &&
                   Math.Abs(point.Z - v.Z) <= epsilon;
        }

        internal string Apply()
        {
            var before = ReadTargets();
            if (Capture(before) != Snapshot) return "Error: 焊点或关联投影已改变，未写入，请重新预检。";
            var expected = before.Values.ToDictionary(w => w.Name,
                w => new {
                    w.Id, locations = new HashSet<string>(w.WeldLocationOperations.Cast<TxWeldLocationOperation>()
                        .Select(l => l.Id.ToString()), StringComparer.Ordinal)
                }, StringComparer.OrdinalIgnoreCase);
            var choice = Mode == "new_only" ? PsPointWriter.ConflictChoice.NewOnly : PsPointWriter.ConflictChoice.RefreshAll;
            PointWriteResult result = null;
            try
            {
                result = PsPointWriter.Create(Document, Generation, Operation, Points, true, (existing, added) =>
                    existing == Existing.Count ? choice : PsPointWriter.ConflictChoice.Cancel);
                if (result == null) return "Error: 匹配数量发生变化，已取消。";
                if (result.Error != null) throw new InvalidOperationException(result.Error);
                var after = ReadTargets();
                int verified = 0, projections = 0;
                var failures = new List<string>();
                foreach (var p in Points)
                {
                    if (Mode == "new_only" && Existing.Contains(p.Name)) continue;
                    if (!after.TryGetValue(p.Name, out var weld) || !At(p, weld.AbsoluteLocation.Translation) ||
                        (expected.TryGetValue(p.Name, out var old) && !Equals(old.Id, weld.Id)))
                    {
                        failures.Add(p.Name);
                        continue;
                    }
                    expected.TryGetValue(p.Name, out var original);
                    bool valid = true;
                    int count = 0;
                    foreach (TxWeldLocationOperation loc in weld.WeldLocationOperations)
                    {
                        if (loc.ProjectedLocation == null || !At(p, loc.ProjectedLocation.Translation)) valid = false;
                        if (original != null && !original.locations.Remove(loc.Id.ToString())) valid = false;
                        count++;
                    }
                    if (original == null ? count == 0 : original.locations.Count != 0) valid = false;
                    if (!valid) failures.Add(p.Name);
                    else { verified++; projections += count; }
                }
                CheckDocument();
                bool complete = failures.Count == 0 && verified == result.Created + result.Updated &&
                    verified + result.Skipped == Points.Length;
                return JsonConvert.SerializeObject(new {
                    complete, operation = result.OperationName,
                    operation_ids = result.OperationId == null ? new string[0] : new[] { result.OperationId },
                    created = result.Created, refreshed = result.Updated,
                    skipped = result.Skipped, verified, verified_projections = projections,
                    failed_count = failures.Count, failed_sample = failures.Take(20),
                    warning = complete ? null : "复核未通过，可能部分写入；检查场景，必要时 Ctrl+Z，勿自动重试。"
                });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { complete = false, error = ex.Message,
                    created = result?.Created, refreshed = result?.Updated,
                    warning = "可能部分写入，未自动回滚。复查原工程，必要时 Ctrl+Z，勿自动重试。" });
            }
        }
    }

    internal sealed class PreviewWeldImportTool : TxAgentToolBase
    {
        internal WeldImportPlan Pending;
        public override string Name => "preview_weld_import";
        public override string Description => "只读预检世界坐标焊点（毫米，每批 1–2000 个，点名唯一）。增改模式仅用于 PS，必须提供 operation。传当前对话的 CSV/TSV/XLSX file_id（首表）或 points 数组，二选一。validate 仅校验数据；new_only 跳过同名；refresh_all 刷新同名 MFG 和关联投影并新增其余点。预检不自动删近点。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'required':['mode'],
            'properties':{
                'mode':{'type':'string','enum':['validate','new_only','refresh_all']},
                'operation':{'type':'string','description':'写入预检必填，新增点使用的根操作名称'},
                'file_id':{'type':'string'},
                'points':{'type':'array','minItems':1,'maxItems':2000,'items':{
                    'type':'object','additionalProperties':false,'required':['name','xyz_mm'],
                    'properties':{'name':{'type':'string'},'xyz_mm':{'type':'array','minItems':3,'maxItems':3,'items':{'type':'number'}}}}},
                'tolerance_mm':{'type':'number','minimum':0.000001,'maximum':1000,'default':0.1}
            }}");

        private static double Number(JToken t)
        {
            if ((t?.Type != JTokenType.Float && t?.Type != JTokenType.Integer) || !ImportPoint.IsFinite((double)t))
                throw new ArgumentException("坐标和容差必须为有限数值。");
            return (double)t;
        }

        internal static ImportPoint[] Read(JObject input)
        {
            if ((input["file_id"] == null) == (input["points"] == null))
                throw new ArgumentException("必须且只能提供 file_id 或 points 之一。");
            if (input["file_id"] != null)
            {
                var id = input["file_id"];
                var file = id.Type == JTokenType.String ? UploadStore.Get((string)id) : null;
                var conv = AgentContext.CurrentConvId();
                if (file == null || string.IsNullOrEmpty(conv) || file.ConvId != conv)
                    throw new ArgumentException("请使用本对话上传的文件。");
                if (!new[] { ".csv", ".tsv", ".xlsx" }.Contains(file.Extension))
                    throw new ArgumentException("仅支持 CSV、TSV、XLSX。");
                var data = PointTableFile.Read(file.LocalPath, requireName: true);
                if (data.WarningCount > 0) throw new ArgumentException("文件异常行 " + data.WarningCount + "：" + string.Join("；", data.Warnings.Take(3)));
                return data.Points.ToArray();
            }
            var rows = input["points"] as JArray;
            if (rows == null || rows.Count > 2000) throw new ArgumentException("points 需为最多 2000 项的数组。");
            return rows.Select((row, index) => {
                if (!(row is JObject item) || item.Count != 2 || item["name"]?.Type != JTokenType.String ||
                    !(item["xyz_mm"] is JArray xyz) || xyz.Count != 3)
                    throw new ArgumentException("第 " + (index + 1) + " 个点需要 name 和 xyz_mm 三元数组。");
                return new ImportPoint((string)item["name"], xyz.Select(Number).ToArray());
            }).ToArray();
        }

        public override string Execute(JObject input)
        {
            Pending = null;
            try
            {
                var fields = new[] { "mode", "operation", "file_id", "points", "tolerance_mm" };
                if (input == null || input.Properties().Any(p => !fields.Contains(p.Name))) return "Error: 非法预检参数。";
                string mode = (string)input["mode"];
                if (mode != "validate" && mode != "new_only" && mode != "refresh_all") return "Error: 必须明确选择 mode。";
                string operation = input["operation"]?.Type == JTokenType.String ? ((string)input["operation"]).Trim() : "";
                if (mode != "validate" && operation.Length == 0) return "Error: 请输入 operation。";
                double mm = input["tolerance_mm"] == null ? 0.1 : Number(input["tolerance_mm"]);
                if (mm < 0.000001 || mm > 1000) return "Error: 容差范围 0.000001..1000 mm。";
                var points = Read(input);
                if (points.Length == 0 || points.Length > 2000) return "Error: 每批需 1..2000 个点。";
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in points)
                    if (p.Name.Length == 0 || !names.Add(p.Name)) return "Error: 点名为空或重复：" + p.Name;
                var duplicates = DuplicatePoints.Find(points, mm);
                var report = JObject.FromObject(new {
                    mode, operation, total = points.Length, frame = "world_mm", tolerance_mm = mm,
                    near_count = duplicates.Count, near_sample = duplicates.OrderBy(d => d.Key).Take(10).Select(d => new {
                        name = points[d.Key].Name, near = points[d.Value.Kept].Name, distance_mm = d.Value.Distance }),
                    min_mm = Enumerable.Range(0, 3).Select(i => points.Min(p => p.Axis(i))),
                    max_mm = Enumerable.Range(0, 3).Select(i => points.Max(p => p.Axis(i))),
                    sample = points.Take(5).Select(p => new { name = p.Name, xyz_mm = new[] { p.X, p.Y, p.Z } })
                });
                if (mode == "validate") return JsonConvert.SerializeObject(report, Formatting.None);
                var plan = new WeldImportPlan {
                    Document = TxApplication.ActiveDocument, Generation = SceneUndoScope.DocumentGeneration,
                    Conversation = AgentContext.CurrentConvId(), Operation = operation, Mode = mode, Points = points,
                    Id = Guid.NewGuid().ToString("N"), Expires = DateTime.UtcNow.AddMinutes(10)
                };
                var found = plan.ReadTargets();
                plan.Existing = new HashSet<string>(found.Keys, StringComparer.OrdinalIgnoreCase);
                plan.Snapshot = plan.Capture(found);
                report["create"] = points.Length - found.Count;
                report["refresh"] = mode == "refresh_all" ? found.Count : 0;
                report["skip"] = mode == "new_only" ? found.Count : 0;
                plan.NearCount = duplicates.Count;
                plan.ProjectionCount = mode == "refresh_all" ?
                    found.Values.Sum(w => w.WeldLocationOperations.Cast<TxWeldLocationOperation>().Count()) : 0;
                report["affected_projections"] = plan.ProjectionCount;
                report["existing_sample"] = JArray.FromObject(points.Where(p => found.ContainsKey(p.Name)).Take(10)
                    .Select(p => new { name = p.Name, current_mm = WeldImportPlan.XYZ(found[p.Name].AbsoluteLocation.Translation),
                        input_mm = new[] { p.X, p.Y, p.Z } }));
                if (mode == "new_only" && points.Length == found.Count) report["status"] = "nothing_to_create";
                else
                {
                    report["plan_id"] = plan.Id;
                    report["expires_utc"] = plan.Expires;
                    Pending = plan;
                }
                return JsonConvert.SerializeObject(report, Formatting.None);
            }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }
    }

    internal sealed class ApplyWeldImportTool : TxAgentToolBase
    {
        private readonly PreviewWeldImportTool _preview;
        internal ApplyWeldImportTool(PreviewWeldImportTool preview) { _preview = preview; }
        public override string Name => "apply_weld_import";
        public override bool IsReadOnly => false;
        public override string Description => "仅 PS 场景，PD 入库请用 pd_weld。提交已预检的世界坐标焊点，按原计划创建或刷新并读回验证。仅在用户授权相应范围后调用，近点不会自动排除。计划限用一次，10 分钟有效。部分失败勿自动重试。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'required':['plan_id','operation','mode','create','refresh','near_count','affected_projections'],
            'properties':{'plan_id':{'type':'string'},'operation':{'type':'string'},
                'mode':{'type':'string','enum':['new_only','refresh_all']},
                'create':{'type':'integer','minimum':0},'refresh':{'type':'integer','minimum':0},
                'near_count':{'type':'integer','minimum':0},'affected_projections':{'type':'integer','minimum':0}}}");
        public override string Execute(JObject input)
        {
            var plan = _preview.Pending;
            if (plan == null || DateTime.UtcNow >= plan.Expires || input?.Count != 7 ||
                !JToken.DeepEquals(input["near_count"], new JValue(plan.NearCount)) ||
                !JToken.DeepEquals(input["affected_projections"], new JValue(plan.ProjectionCount)) ||
                !JToken.DeepEquals(input["plan_id"], new JValue(plan.Id)) ||
                !JToken.DeepEquals(input["operation"], new JValue(plan.Operation)) ||
                !JToken.DeepEquals(input["mode"], new JValue(plan.Mode)) ||
                !JToken.DeepEquals(input["create"], new JValue(plan.Points.Length - plan.Existing.Count)) ||
                !JToken.DeepEquals(input["refresh"], new JValue(plan.Mode == "refresh_all" ? plan.Existing.Count : 0)))
                return "Error: 计划缺失、已过期或范围不符，请重新预检。";
            _preview.Pending = null;
            try { return plan.Apply(); }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }
    }
}
