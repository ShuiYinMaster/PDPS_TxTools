using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.Agent.Core;
using TxTools.Common;

namespace TxTools.Agent.Tools
{
    // All scene access is dispatched by the standard agent host on the PS thread.
    internal sealed class WeldWorkflowRequest
    {
        internal string Mode, Target, Root;
        internal string[] Operations, References, Robots, Stations;
        internal double Tolerance;
        internal int First, Last;
        internal bool SameName;

        private static string[] Ids(JObject args, string key, int limit)
        {
            if (!(args[key] is JArray list) || list.Count < 1 || list.Count > limit ||
                list.Any(v => v.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)v)))
                throw new ArgumentException(key + " 需要 1.." + limit + " 个对象 ID。");
            var values = list.Select(v => ((string)v).Trim()).ToArray();
            if (values.Distinct().Count() != values.Length) throw new ArgumentException(key + " 存在重复 ID。");
            return values;
        }

        private static int Lock(JToken value, int min)
        {
            if (value == null) return 1;
            if (value.Type != JTokenType.Integer || (int)value < min || (int)value > 300)
                throw new ArgumentException("首尾锁定数量不合法。");
            return (int)value;
        }

        internal WeldWorkflowRequest(JObject args)
        {
            Mode = LinkageInput.Text(args, "mode");
            Operations = Ids(args, "operation_ids", 16);
            var allowed = new List<string> { "mode", "operation_ids" };
            switch (Mode)
            {
                case "group":
                    Target = LinkageInput.Text(args, "target_id");
                    allowed.Add("target_id");
                    if (args["part_root_id"] != null)
                    {
                        Root = LinkageInput.Text(args, "part_root_id");
                        Stations = Ids(args, "station_ids", 100);
                        allowed.AddRange(new[] { "part_root_id", "station_ids" });
                    }
                    break;
                case "map":
                    References = Ids(args, "reference_ids", 16);
                    if (Operations.Intersect(References).Any()) throw new ArgumentException("参考与目标操作不能重叠。");
                    Tolerance = LinkageInput.Number(args["tolerance_mm"]);
                    if (Tolerance <= 0 || Tolerance > 1000) throw new ArgumentException("匹配容差应在 (0,1000] mm。");
                    if (args["same_name"] != null && args["same_name"].Type != JTokenType.Boolean)
                        throw new ArgumentException("same_name 必须为布尔值。");
                    SameName = (bool?)args["same_name"] ?? true;
                    allowed.AddRange(new[] { "reference_ids", "tolerance_mm", "same_name" });
                    break;
                case "collision_sets":
                case "assign_path":
                case "assign":
                    Robots = Ids(args, "robot_ids", 8);
                    allowed.Add("robot_ids");
                    if (Mode == "assign_path") goto case "order_path";
                    break;
                case "audit": break;
                case "order":
                case "order_path":
                    First = Lock(args["lock_first"], 1);
                    Last = Lock(args["lock_last"], 0);
                    allowed.AddRange(new[] { "lock_first", "lock_last" });
                    break;
                case "path": break;
                default: throw new ArgumentException("未知焊接流程。");
            }
            if (args.Properties().Any(p => !allowed.Contains(p.Name))) throw new ArgumentException("存在不适用于该模式的参数。");
        }
    }

    internal sealed class PreviewWeldWorkflowTool : TxAgentToolBase, ICancellableSceneTool
    {
        internal sealed class Ticket
        {
            internal WeldWorkflowRequest Request;
            internal string Id, Signature, Conversation;
            internal TxDocument Document;
            internal long Generation;
            internal DateTime Expires;
            internal JObject Scope;
        }
        private Ticket _pending;
        private Ticket _last;
        private string _lastResult;

        internal string Result(string id)
        {
            if (_last == null || _last.Id != id || _last.Conversation != AgentContext.CurrentConvId() ||
                !Equals(_last.Document, TxApplication.ActiveDocument) || _last.Generation != SceneUndoScope.DocumentGeneration)
                return "Error: 当前工程与对话无匹配的最近提交记录，请先核对现场，不要重复提交。";
            return JsonConvert.SerializeObject(new { plan_id = id, scope = _last.Scope,
                status = _lastResult == null ? "running" : "finished",
                result = _lastResult == null ? null : JObject.Parse(_lastResult) });
        }
        // The planner pumps Windows messages. Block reentrant workflow requests, also across registries.
        private static int _busy;

        public override string Name => "preview_weld_workflow";
        public override string Description => "预检焊接工序。group 按绑定零件分序到目标复合操作；map 复制参考轨迹匹配新点；assign 对未分配工序按整条可达性、静态干涉和点数均衡选机器人；collision_sets 只创建缺失干涉集并开启碰撞检查；audit 批量检查；order 按关节节拍估算优化；path 动态规划；order_path 先排序再规划；assign_path 在未绑定机器人时组合分配、排序、路径和回放。仅返回预检，检查会临时切换并恢复姿态。";
        public override JObject InputSchema => JObject.Parse(@"{
          'type':'object','additionalProperties':false,'required':['mode','operation_ids'],
          'properties':{
            'mode':{'type':'string','enum':['group','map','assign','assign_path','collision_sets','audit','order','path','order_path']},
            'operation_ids':{'type':'array','items':{'type':'string'},'minItems':1,'maxItems':16,'description':'明确的焊接操作 ID。map 时为新点所属操作。'},
            'target_id':{'type':'string','description':'group 必填，目标复合操作 ID。默认按绑定零件实例组合分组。'},
            'part_root_id':{'type':'string','description':'group 可选，结构分组的零件根 ID，与 station_ids 同传'},
            'station_ids':{'type':'array','items':{'type':'string'},'description':'作为工序的零件节点 ID'},
            'reference_ids':{'type':'array','items':{'type':'string'},'description':'map 必填，参考焊接操作 ID'},
            'tolerance_mm':{'type':'number','description':'map 必填，正匹配半径，最大 1000 mm'},
            'same_name':{'type':'boolean','default':true,'description':'map 是否同时要求同名'},
            'robot_ids':{'type':'array','items':{'type':'string'},'description':'assign/assign_path/collision_sets 必填，最多 8 台候选机器人'},
            'lock_first':{'type':'integer','minimum':1,'default':1,'description':'含排序时固定前 N 点'},
            'lock_last':{'type':'integer','minimum':0,'default':1,'description':'含排序时固定后 N 点'}
          }}");

        public override string Execute(JObject input) => Execute(input, CancellationToken.None);
        public string Execute(JObject input, CancellationToken token) => Run(input, token, false);

        internal string Run(JObject input, CancellationToken token, bool apply)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return "Error: 另一个焊接流程正在运行。";
            bool started = false;
            try
            {
                token.ThrowIfCancellationRequested();
                var prior = _pending;
                if (apply && (prior == null || prior.Expires <= DateTime.UtcNow || input?.Count != 2 ||
                    !JToken.DeepEquals(input["plan_id"], new JValue(prior.Id)) || !JToken.DeepEquals(input["scope"], prior.Scope)))
                    return "Error: 计划不存在、已过期或审批范围不一致，请重新预检。";
                _pending = null;
                var request = apply ? prior.Request : new WeldWorkflowRequest(input);
                var doc = TxApplication.ActiveDocument ?? throw new InvalidOperationException("请先打开 PS 工程。");
                long generation = SceneUndoScope.DocumentGeneration;
                string conversation = AgentContext.CurrentConvId();
                if (apply && (prior.Generation != generation || !Equals(doc, prior.Document) || conversation != prior.Conversation))
                    return "Error: 工程或对话已切换，请重新预检。";
                var work = new WeldWorkflow(doc, generation, request, token);
                work.Prepare();
                work.Check();
                if (conversation != AgentContext.CurrentConvId()) return "Error: 对话已切换，请重新预检。";
                if (apply)
                {
                    if (work.Write == null || work.Signature != prior.Signature || !JToken.DeepEquals(work.Scope, prior.Scope))
                        return "Error: 场景、检查结果或计划已变化，未写入，请重新预检。";
                    if (DateTime.UtcNow >= prior.Expires) return "Error: 复核时计划已过期，请重新预检。";
                    _last = prior;
                    _lastResult = null;
                    started = true;
                    var result = work.Write();
                    work.Check();
                    return _lastResult = JsonConvert.SerializeObject(result, Formatting.None);
                }
                if (work.Write != null)
                {
                    _pending = new Ticket { Request = request, Document = doc, Generation = generation,
                        Conversation = conversation, Id = Guid.NewGuid().ToString("N"), Scope = work.Scope,
                        Signature = work.Signature, Expires = DateTime.UtcNow.AddMinutes(10) };
                }
                return JsonConvert.SerializeObject(new { plan_id = _pending?.Id, expires_utc = _pending?.Expires,
                    scope = work.Scope, can_apply = work.Write != null, details = work.Details });
            }
            catch (Exception ex)
            {
                string error = ex is OperationCanceledException ? "已取消" : ex.Message;
                if (!started) return "Error: " + error;
                return _lastResult = JsonConvert.SerializeObject(new { complete = false, error,
                    warning = "已进入写入阶段，可能部分完成。检查场景，必要时 Ctrl+Z，不要自动重试。" });
            }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }
    }

    internal sealed class WeldWorkflowResultTool : TxAgentToolBase
    {
        private readonly PreviewWeldWorkflowTool _preview;
        internal WeldWorkflowResultTool(PreviewWeldWorkflowTool preview) { _preview = preview; }
        public override string Name => "weld_workflow_result";
        public override string Description => "只读查询本工程、当前对话最近一次已经进入写入阶段的焊接流程结果。超时或断连后用原 plan_id 检查，禁止自动重发写入。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'required':['plan_id'],'properties':{'plan_id':{'type':'string'}}}");
        public override string Execute(JObject input) => _preview.Result(GetString(input, "plan_id"));
    }

    internal sealed class ApplyWeldWorkflowTool : TxAgentToolBase, ICancellableSceneTool
    {
        private readonly PreviewWeldWorkflowTool _preview;
        internal ApplyWeldWorkflowTool(PreviewWeldWorkflowTool preview) { _preview = preview; }
        public override string Name => "apply_weld_workflow";
        public override bool IsReadOnly => false;
        public override string Description => "仅经授权后提交 preview_weld_workflow 的 plan_id 和原样 scope。一次有效，10 分钟过期。动态规划可能保留部分路径；仅整段回放通过才算路径完成。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'required':['plan_id','scope'],
            'properties':{'plan_id':{'type':'string'},'scope':{'type':'object','description':'最近预检的完整 scope'}}}");
        public override string Execute(JObject input) => Execute(input, CancellationToken.None);
        public string Execute(JObject input, CancellationToken token) => _preview.Run(input, token, true);
    }
}
