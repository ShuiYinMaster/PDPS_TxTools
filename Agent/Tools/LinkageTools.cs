using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;
using TxTools.Agent.Core;
using TxTools.Common;
using TxTools.LinkageKinematics;
using TxTools.WeldGunDefiner.Core;

namespace TxTools.Agent.Tools
{
    internal static class LinkageInput
    {
        internal static string Text(JObject item, string key)
        {
            if (item?[key]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)item[key]))
                throw new ArgumentException("缺少字符串 " + key);
            return ((string)item[key]).Trim();
        }

        internal static double Number(JToken value)
        {
            if ((value?.Type != JTokenType.Float && value?.Type != JTokenType.Integer) ||
                double.IsInfinity((double)value) || double.IsNaN((double)value))
                throw new ArgumentException("需要有限数值。");
            return (double)value;
        }

        internal static double[] Vector(JObject row, string field, int count)
        {
            if (!(row[field] is JArray values) || values.Count != count)
                throw new ArgumentException(field + " 需要 " + count + " 个数值。");
            return values.Select(Number).ToArray();
        }

        internal static string Formula(string type, string driver, JToken value)
        {
            double ratio = Number(value);
            if (ratio == 0 || !Regex.IsMatch(driver, @"\A[A-Za-z_][A-Za-z_0-9]*\z"))
                throw new ArgumentException("比例不能为零，驱动名必须能用于 PS 公式。");
            return "(" + ratio.ToString("R", CultureInfo.InvariantCulture) + ")*" +
                (type == "R" ? "T" : "D") + "(" + driver + ")";
        }

        internal static LinkagePlan Parse(JArray rows)
        {
            if (rows == null || rows.Count < 1 || rows.Count > 32) throw new ArgumentException("需要 1..32 个关节。");
            var plan = new LinkagePlan {
                Links = new List<LinkagePlan.Link> { new LinkagePlan.Link { Id = "base", Name = "base_link", Bindings = new string[0] } },
                Joints = new List<LinkagePlan.Joint>(), Formulas = new List<LinkagePlan.Formula>()
            };
            var bodies = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "base" };
            foreach (var token in rows)
            {
                var row = token as JObject;
                var name = Text(row, "name");
                string type = Text(row, "type"), parent = Text(row, "parent");
                if (!Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z_0-9]*\z") || !names.Add(name) ||
                    (type != "R" && type != "P") || !plan.Links.Any(l => l.Id == parent))
                    throw new ArgumentException("关节名重复、类型错误或父级未定义：" + name);
                var spec = new LinkagePlan.Joint { Name = name, Type = type, Parent = parent, Child = name,
                    Pivot = Vector(row, "pivot_mm", 3), Axis = Vector(row, "axis", 3) };
                if (Math.Abs(spec.Axis.Sum(v => v * v) - 1) > 1e-6) throw new ArgumentException(name + " 轴方向必须为单位向量。");
                if (!(row["body_ids"] is JArray ids) || ids.Count == 0 ||
                    ids.Any(id => id.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)id) || !bodies.Add(((string)id).Trim())))
                    throw new ArgumentException("运动件需要非空且不重复的几何 ID。");
                if (row["limits"] != null)
                {
                    if (row.Count != 7) throw new ArgumentException("驱动轴只接受 limits。");
                    var bounds = Vector(row, "limits", 2);
                    if (bounds[0] > 0 || bounds[1] < 0 || bounds[0] >= bounds[1]) throw new ArgumentException(name + " 限位应递增并包含零位。");
                    spec.Limits = bounds.Select(v => type == "R" ? v * (Math.PI / 180) : v).ToArray();
                }
                else
                {
                    string driver = Text(row, "driver");
                    if (row.Count != 8 || !plan.Joints.Any(j => j.Name == driver && j.Type == type && j.Limits != null))
                        throw new ArgumentException("从动轴需引用前面同类型的驱动轴。");
                    plan.Formulas.Add(new LinkagePlan.Formula { Name = name, Text = Formula(type, driver, row["ratio"]) });
                }
                plan.Links.Add(new LinkagePlan.Link { Id = name, Name = name + "_link", Bindings = ids.Select(id => ((string)id).Trim()).ToArray() });
                plan.Joints.Add(spec);
            }
            return plan;
        }
    }

    internal sealed class LinkageChange
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly DateTime Expires = DateTime.UtcNow.AddMinutes(10);
        internal readonly string Conversation = AgentContext.CurrentConvId();
        internal readonly TxDocument Document = TxApplication.ActiveDocument;
        internal readonly long Generation = SceneUndoScope.DocumentGeneration;
        internal readonly ITxKinematicsModellable Target;
        internal readonly JObject Request;
        internal readonly string Snapshot;
        internal readonly JObject Summary;
        private readonly LinkagePlan _plan;
        private readonly Dictionary<string, List<ITxObject>> _bindings = new Dictionary<string, List<ITxObject>>();
        private readonly TxJoint _joint;
        private readonly double[] _limits;
        private readonly string _formula;

        internal static ITxKinematicsModellable Selected()
        {
            if (TxApplication.ActiveDocument == null) throw new InvalidOperationException("请先打开 PS 工程。");
            var selection = TxApplication.ActiveSelection.GetItems().Cast<ITxObject>().ToList();
            if (selection.Count != 1 || !(selection[0] is ITxKinematicsModellable target))
                throw new InvalidOperationException("请只选中一个运动学设备。");
            return target;
        }

        private static double[] Location(ITxObject item)
        {
            var t = (item as ITxLocatableObject)?.AbsoluteLocation;
            return t == null ? null : Enumerable.Range(0, 12).Select(i => t[i / 4, i % 4]).ToArray();
        }

        private static string TypeOf(TxJoint j) => j.Type == TxJoint.TxJointType.Revolute ? "R" :
            j.Type == TxJoint.TxJointType.Prismatic ? "P" : null;

        internal static string Inspect(ITxKinematicsModellable target)
        {
            return JsonConvert.SerializeObject(new {
                device_id = target.Id, name = target.Name, modeling = target.IsOpenForKinematicsModeling,
                summary = new ExistingKinematics(target).Summary,
                links = target.Links.Cast<TxKinematicLink>().Select(l => new { id = l.Id, name = l.Name,
                    bodies = RprrBuilder.ReadLinkBodies(l).Select(b => new { id = b.Id, name = b.Name }) }),
                joints = target.Joints.Cast<TxJoint>().Select(j => {
                    var type = TypeOf(j);
                    double k = type == "R" ? 180 / Math.PI : 1;
                    var hard = j.HardLimits as TxJointConstantHardLimits;
                    return new { id = j.Id, name = j.Name, type, parent = j.ParentLink?.Id, child = j.ChildLink?.Id,
                        unit = type == "R" ? "deg" : type == "P" ? "mm" : "native",
                        current = j.CurrentValue * k, soft = new[] { j.LowerSoftLimit*k, j.UpperSoftLimit*k },
                        hard = hard == null ? null : new[] { hard.LowerLimit*k, hard.UpperLimit*k },
                        dependent = j.IsDependent, locked = j.IsLocked, coupled = j.IsPositionCoupled, formula = j.KinematicsFunction,
                        from_mm = new[] { j.Axis.FromPoint.X, j.Axis.FromPoint.Y, j.Axis.FromPoint.Z },
                        to_mm = new[] { j.Axis.ToPoint.X, j.Axis.ToPoint.Y, j.Axis.ToPoint.Z } };
                })
            });
        }

        internal LinkageChange(JObject request, LinkagePlan plan)
        {
            Request = (JObject)request.DeepClone();
            Target = Selected();
            if (Target.Id != LinkageInput.Text(request, "device_id") || !Target.IsOpenForKinematicsModeling)
                throw new InvalidOperationException("设备 ID 不符或未启用运动学建模。");
            string mode = LinkageInput.Text(request, "mode");
            var existing = new ExistingKinematics(Target);
            Summary = new JObject { ["device_id"] = Target.Id, ["device_name"] = Target.Name, ["mode"] = mode };
            var geometry = new List<ITxObject>();
            if (mode == "create")
            {
                LinkageBuilder.RequireEmpty(Target);
                _plan = plan;
                foreach (var key in plan.Links.SelectMany(l => l.Bindings))
                {
                    var obj = Document.GetObjectById(key);
                    if (obj == null || obj.Id != key) throw new ArgumentException("找不到几何 " + key);
                    _bindings.Add(key, new List<ITxObject> { obj });
                    geometry.Add(obj);
                }
                LinkageBuilder.Validate(plan, Target, _bindings);
                var remaining = PsSdkHelper.UnassignedLinkBodies(Target, geometry);
                geometry.AddRange(remaining);
                Summary["base_count"] = remaining.Count;
                Summary["joints"] = JArray.FromObject(plan.Joints.Select(j => j.Name));
                Summary["body_count"] = _bindings.Count;
                Summary["formulas"] = JArray.FromObject(plan.Formulas);
            }
            else
            {
                var joints = Target.Joints.Cast<TxJoint>().ToList();
                _joint = joints.SingleOrDefault(j => j.Id == LinkageInput.Text(request, "joint_id"));
                if (_joint == null || TypeOf(_joint) == null || _joint.IsLocked || _joint.IsPositionCoupled)
                    throw new ArgumentException("目标关节不存在、类型不支持、锁定或位置耦合。");
                Summary["joint_id"] = _joint.Id;
                Summary["joint"] = _joint.Name;
                bool Driver(TxJoint j) => !j.IsDependent && !j.IsLocked && !j.IsPositionCoupled &&
                    (!(Target is ITxDevice d) || d.DrivingJoints.Cast<ITxObject>().Any(a => a.Id == j.Id));
                if (mode == "limits")
                {
                    if (!Driver(_joint)) throw new ArgumentException("仅允许调整驱动轴软限位。");
                    var values = LinkageInput.Vector(request, "limits", 2);
                    double k = TypeOf(_joint) == "R" ? Math.PI / 180 : 1;
                    _limits = values.Select(v => v * k).ToArray();
                    var hard = _joint.HardLimits as TxJointConstantHardLimits;
                    if (!(_limits[0] < _limits[1] && _limits[0] <= _joint.CurrentValue && _joint.CurrentValue <= _limits[1]) ||
                        (hard == null ? !(_joint.HardLimits is TxJointNoneHardLimits) :
                            _limits[0] < hard.LowerLimit || _limits[1] > hard.UpperLimit))
                        throw new ArgumentException("软限位必须包含当前值且不越过固定硬限位，不支持可变硬限位。");
                    Summary["unit"] = k == 1 ? "mm" : "deg";
                    Summary["before"] = new JArray(_joint.LowerSoftLimit / k, _joint.UpperSoftLimit / k);
                    Summary["after"] = new JArray(values);
                }
                else
                {
                    var driver = joints.SingleOrDefault(j => j.Id == LinkageInput.Text(request, "driver_id"));
                    if (!_joint.IsDependent || string.IsNullOrWhiteSpace(_joint.KinematicsFunction) || driver == null ||
                        !Driver(driver) || TypeOf(driver) != TypeOf(_joint) ||
                        joints.Count(j => string.Equals(j.Name, driver.Name, StringComparison.OrdinalIgnoreCase)) != 1)
                        throw new ArgumentException("仅允许让已有从动轴引用唯一同类型驱动轴。");
                    _formula = LinkageInput.Formula(TypeOf(driver), driver.Name, request["ratio"]);
                    Summary["before"] = _joint.KinematicsFunction;
                    Summary["after"] = _formula;
                }
            }
            Snapshot = JsonConvert.SerializeObject(new { existing.Revision, summary = Summary, device = Location(Target),
                geometry = geometry.OrderBy(g => g.Id).Select(g => new { g.Id, pose = Location(g) }) });
        }

        internal string Apply()
        {
            if (Generation != SceneUndoScope.DocumentGeneration || !Equals(Document, TxApplication.ActiveDocument) ||
                Conversation != AgentContext.CurrentConvId()) return "Error: 工程或对话已切换，请重新预检。";
            var live = new LinkageChange(Request, _plan);
            if (live.Snapshot != Snapshot) return "Error: 机构、姿态或几何已改变，未执行，请重新预检。";
            try
            {
                string message;
                if (_plan != null)
                    message = LinkageBuilder.Create(Document, live.Target, _plan, live._bindings);
                else
                {
                    var joint = live._joint;
                    using (var undo = SceneUndoScope.Begin(Document, "智能体调整运动学"))
                    {
                        undo.EnsureDocument();
                        if (_formula != null)
                        {
                            joint.KinematicsFunction = _formula;
                            if (!joint.IsDependent || string.IsNullOrWhiteSpace(joint.KinematicsFunction) ||
                                Regex.Replace(joint.KinematicsFunction, @"\s", "") != _formula)
                                throw new InvalidOperationException("从动公式回读不一致。");
                        }
                        else
                        {
                            joint.LowerSoftLimit = _limits[0];
                            joint.UpperSoftLimit = _limits[1];
                            if (!(Math.Abs(joint.LowerSoftLimit - _limits[0]) < 1e-6 &&
                                  Math.Abs(joint.UpperSoftLimit - _limits[1]) < 1e-6))
                                throw new InvalidOperationException("软限位回读不一致。");
                        }
                        undo.EnsureDocument();
                    }
                    message = "已修改并回读。已有姿态未重算，请核对行程。";
                }
                return JsonConvert.SerializeObject(new { complete = true, message, device_id = live.Target.Id,
                    state = JObject.Parse(Inspect(live.Target)) });
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new { complete = false, error = ex.Message,
                    warning = "可能部分写入，请复查原工程，必要时 Ctrl+Z，勿自动重试。" });
            }
        }
    }

    internal sealed class PreviewLinkageTool : TxAgentToolBase
    {
        internal LinkageChange Pending;
        public override string Name => "preview_linkage";
        public override string Description => "validate 离线校验 joints；create 在已启用建模的空设备预检新建，未分配几何归 base；limits 修改驱动软限位；ratio 将已有从动公式替换为同类型驱动值乘比例。后三项先 inspect_selected_linkage 取设备和关节 ID。R 用度、P 用毫米，世界坐标。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'required':['mode'],'properties':{
                'mode':{'type':'string','enum':['validate','create','limits','ratio']},
                'device_id':{'type':'string'},'joint_id':{'type':'string'},'driver_id':{'type':'string'},
                'ratio':{'type':'number'},'limits':{'type':'array','minItems':2,'maxItems':2,'items':{'type':'number'}},
                'joints':{'type':'array','minItems':1,'maxItems':32,'items':{
                    'type':'object','additionalProperties':false,'required':['name','type','parent','body_ids','pivot_mm','axis'],
                    'properties':{'name':{'type':'string'},'type':{'type':'string','enum':['R','P']},
                        'parent':{'type':'string','description':'base 或前面关节名'},
                        'body_ids':{'type':'array','minItems':1,'items':{'type':'string'}},
                        'pivot_mm':{'type':'array','minItems':3,'maxItems':3,'items':{'type':'number'}},
                        'axis':{'type':'array','minItems':3,'maxItems':3,'items':{'type':'number'}},
                        'limits':{'type':'array','description':'驱动轴，范围包含零','minItems':2,'maxItems':2,'items':{'type':'number'}},
                        'driver':{'type':'string','description':'从动轴引用前面的同类型驱动轴名称，配合 ratio，不能同时传 limits'},
                        'ratio':{'type':'number'}}}}
            }}");

        public override string Execute(JObject input)
        {
            Pending = null;
            try
            {
                string mode = LinkageInput.Text(input, "mode");
                LinkagePlan plan = null;
                if (mode == "validate" || mode == "create")
                {
                    if (input.Count != (mode == "validate" ? 2 : 3)) return "Error: 参数应为 mode、joints，create 还需 device_id。";
                    plan = LinkageInput.Parse(input["joints"] as JArray);
                    if (mode == "validate")
                        return JsonConvert.SerializeObject(new { structure_valid = true, scene_checked = false,
                            links = plan.Links.Count, joints = plan.Joints.Count, formulas = plan.Formulas,
                            native_limits_rad_or_mm = plan.Joints.Select(j => new { j.Name, j.Limits }) });
                }
                else if (!(mode == "limits" && input.Count == 4 || mode == "ratio" && input.Count == 5))
                    return "Error: limits 需要 device_id、joint_id、limits；ratio 需要 device_id、joint_id、driver_id、ratio。";
                var change = new LinkageChange(input, plan);
                Pending = change;
                return JsonConvert.SerializeObject(new { plan_id = change.Id, expires_utc = change.Expires, change = change.Summary,
                    warning = "未仿真行程或检查碰撞。创建使用当前零位，不生成工作台草图。已有姿态不重算。" });
            }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }
    }

    internal sealed class ApplyLinkageTool : TxAgentToolBase
    {
        // JSON clients may serialize 90.0 as 90 when echoing the preview.
        private static bool SameSummary(JObject supplied, JObject expected)
        {
            if (supplied == null) return false;
            if ((string)expected["mode"] != "limits") return JToken.DeepEquals(supplied, expected);
            var copy = (JObject)supplied.DeepClone();
            foreach (string field in new[] { "before", "after" })
            {
                if (!(copy[field] is JArray values) || values.Count != 2 ||
                    values.Any(v => v.Type != JTokenType.Integer && v.Type != JTokenType.Float)) return false;
                copy[field] = new JArray(values.Values<double>());
            }
            return JToken.DeepEquals(copy, expected);
        }

        private readonly PreviewLinkageTool _preview;
        internal ApplyLinkageTool(PreviewLinkageTool preview) { _preview = preview; }
        public override string Name => "apply_linkage";
        public override bool IsReadOnly => false;
        public override string Description => "提交 preview_linkage 生成的最近一次计划，原样传 plan_id 和 change。需用户授权，10 分钟内限用一次。失败先复核，不自动重试。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'required':['plan_id','change'],
            'properties':{'plan_id':{'type':'string'},'change':{'type':'object','description':'预检返回的完整 change 对象'}}}");
        public override string Execute(JObject input)
        {
            var change = _preview.Pending;
            if (change == null || change.Expires <= DateTime.UtcNow || input?.Count != 2 ||
                !JToken.DeepEquals(input["plan_id"], new JValue(change.Id)) || !SameSummary(input["change"] as JObject, change.Summary))
                return "Error: 预检缺失、过期或修改范围不一致。";
            _preview.Pending = null;
            try { return change.Apply(); }
            catch (Exception ex) { return "Error: " + ex.Message; }
        }
    }
}
