using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;
using TxTools.Common;
using TxTools.WeldGunDefiner.Core;

namespace TxTools.LinkageKinematics
{
    internal sealed class LinkagePlan
    {
        public List<Link> Links { get; set; }
        public List<Joint> Joints { get; set; }
        public List<Formula> Formulas { get; set; }

        internal sealed class Link
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string[] Bindings { get; set; }
            public Binding[] RequiredBindings { get; set; }
        }

        internal sealed class Binding
        {
            public string Key { get; set; }
            public string Caption { get; set; }
        }

        internal sealed class Joint
        {
            public string Parent { get; set; }
            public string Child { get; set; }
            public string Name { get; set; }
            public string Type { get; set; }
            public double[] Pivot { get; set; }
            public double[] Axis { get; set; }
            public double[] Limits { get; set; }
        }

        internal sealed class Formula
        {
            public string Name { get; set; }
            [Newtonsoft.Json.JsonProperty("formula")]
            public string Text { get; set; }
        }
    }

    internal static class LinkageBuilder
    {
        private static readonly Regex JointReference = new Regex(@"\b([DT])\(([A-Za-z_][A-Za-z_0-9]*)\)");
        private static readonly Regex JointName = new Regex(@"\A[A-Za-z_][A-Za-z_0-9]*\z");

        internal static void RequireEmpty(ITxKinematicsModellable device)
        {
            if (device.Links.Count != 0 || device.Joints.Count != 0)
                throw new InvalidOperationException("目标已有运动学，请编辑已有机构，或选择清理后重建。");
        }

        internal static bool ValidateBody(ITxObject body, ITxKinematicsModellable target, out string reason)
        {
            bool valid = PsSdkHelper.ValidateLinkBody(body, target, out reason);
            if (!valid) reason = reason?.Replace("焊钳", "设备");
            return valid;
        }

        internal static bool OverlapsBody(ITxObject first, ITxObject second)
            => first.Id == second.Id || PsSdkHelper.IsDescendantOf(first, second) || PsSdkHelper.IsDescendantOf(second, first);

        internal static string Create(TxDocument document, ITxKinematicsModellable target,
            LinkagePlan plan, IReadOnlyDictionary<string, List<ITxObject>> bindings, bool createPoses = false,
            LinkageDefinition definition = null, ExistingKinematics replacement = null)
        {
            var geometry = Validate(plan, target, bindings);
            var remaining = PsSdkHelper.UnassignedLinkBodies(target, geometry.Values.SelectMany(items => items));
            geometry["base"].AddRange(remaining);
            if (definition != null && remaining.Count > 0)
            {
                var explicitBase = definition.Bodies.TryGetValue("base", out var ids) ? ids : Array.Empty<string>();
                definition.Bodies["base"] = explicitBase.Concat(remaining.Select(item => item.Id)).ToArray();
            }
            bool writing = false;
            try
            {
                using (var undo = SceneUndoScope.Begin(document, replacement == null ? "创建连杆运动学" : "清理并重建连杆运动学"))
                {
                    undo.EnsureDocument();
                    if (!target.IsOpenForKinematicsModeling)
                        throw new InvalidOperationException("设备未开启运动学建模，请在插件中重新启用建模。");
                    if (replacement != null)
                    {
                        writing = true;
                        replacement.DetachAndRemove(target, undo);
                        foreach (var body in geometry.Values.SelectMany(items => items))
                            if (!ValidateBody(body, target, out var error)) throw new InvalidOperationException(error);
                    }
                    RequireEmpty(target);

                    var links = new Dictionary<string, TxKinematicLink>();
                    foreach (var spec in plan.Links)
                    {
                        undo.EnsureDocument();
                        var data = new TxKinematicLinkCreationData { Name = spec.Name };
                        if (!target.CanCreateLink(data)) throw new InvalidOperationException("PS 无法创建 Link " + spec.Name);
                        writing = true;
                        var link = target.CreateLink(data);
                        if (link == null) throw new InvalidOperationException("创建 Link 失败 · " + spec.Name);
                        links.Add(spec.Id, link);
                        Bind(link, geometry[spec.Id]);
                    }

                    var joints = new Dictionary<string, TxJoint>();
                    var actualNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var spec in plan.Joints)
                    {
                        undo.EnsureDocument();
                        var joint = CreateJoint(target, spec, links[spec.Parent], links[spec.Child]);
                        if (!JointName.IsMatch(joint.Name ?? "") || !actualNames.Add(joint.Name))
                            throw new InvalidOperationException("PS 分配的关节名无法用于公式 · " + joint.Name);
                        joints.Add(spec.Name, joint);
                    }

                    foreach (var spec in plan.Formulas)
                    {
                        undo.EnsureDocument();
                        var joint = joints[spec.Name];
                        var formula = JointReference.Replace(spec.Text, match =>
                            match.Groups[1].Value + "(" + joints[match.Groups[2].Value].Name + ")");
                        joint.KinematicsFunction = formula;
                        if (string.IsNullOrWhiteSpace(joint.KinematicsFunction) || !joint.IsDependent)
                            throw new InvalidOperationException("PS 未将公式编译为从动关节 · " + joint.Name);
                    }

                    if (target is ITxDevice device)
                    {
                        var active = new HashSet<string>(device.DrivingJoints.Cast<ITxObject>().Select(joint => joint.Id));
                        if (!active.SetEquals(plan.Joints.Where(spec => spec.Limits != null).Select(spec => joints[spec.Name].Id)))
                            throw new InvalidOperationException("PS 编译后的驱动关节与创建方案不一致。");
                    }

                    undo.EnsureDocument();
                    string saved = "";
                    if (definition != null)
                    {
                        try
                        {
                            definition.Links = links.ToDictionary(pair => pair.Key, pair => pair.Value.Id);
                            definition.Joints = joints.ToDictionary(pair => pair.Key, pair => pair.Value.Id);
                            definition.Functions = plan.Formulas.ToDictionary(f => f.Name, f => joints[f.Name].KinematicsFunction);
                            definition.Save(links["base"]);
                        }
                        catch (Exception ex) { saved = " 未能保存重载信息。" + ex.Message; }
                    }
                    var poses = createPoses ? CreatePoses(target as ITxDevice, plan, joints) : "";
                    var renamed = joints.Where(pair => !string.Equals(pair.Key, pair.Value.Name, StringComparison.Ordinal))
                        .Select(pair => pair.Key + " → " + pair.Value.Name).ToList();
                    return $"已创建 {links.Count} 个 Link、{joints.Count} 个 Joint，并写入 {plan.Formulas.Count} 条公式。" +
                        $" base_link 自动归入 {remaining.Count} 件。" + saved + poses +
                        (renamed.Count == 0 ? "" : " PS 实际关节名 · " + string.Join("、", renamed));
                }
            }
            catch (Exception ex) when (writing)
            {
                throw new InvalidOperationException(ex.Message + " 如已产生部分变更，请在当前 PS 图形窗口用 Ctrl+Z 撤销本批次。", ex);
            }
        }

        internal static List<ITxObject> Geometry(TxKinematicLink link) =>
            RprrBuilder.ReadLinkBodies(link).Where(o => (o is ITxGeometry || o is ITxComponent) &&
                !(o is TxKinematicLink) && !(o is ITxDevice) && !(o is ITxFace) && !(o is TxFrame)).ToList();

        // Links can own objects directly or reference them through Elements. Move only changed objects.
        internal static List<Action> PrepareGeometry(ITxKinematicsModellable target,
            Dictionary<string, List<ITxObject>> desired, string baseId)
        {
            var links = target.Links.Cast<TxKinematicLink>().ToDictionary(l => l.Id);
            var current = links.ToDictionary(p => p.Key, p => Geometry(p.Value));
            var owners = new Dictionary<string, string>();
            foreach (var pair in current)
            {
                if (!desired.ContainsKey(pair.Key)) desired.Add(pair.Key, pair.Value.ToList());
                foreach (var body in pair.Value)
                {
                    if (owners.ContainsKey(body.Id)) throw new InvalidOperationException(body.Name + " 已在多个 Link 中，请先检查现有归属。");
                    owners.Add(body.Id, pair.Key);
                }
            }
            var assigned = new Dictionary<string, string>();
            foreach (var pair in desired)
            {
                if (!links.ContainsKey(pair.Key)) throw new InvalidOperationException("目标 Link 已失效，请重新载入。");
                foreach (var body in pair.Value)
                {
                    if (!ValidateBody(body, target, out string reason)) throw new InvalidOperationException(reason);
                    if (assigned.ContainsKey(body.Id)) throw new InvalidOperationException(body.Name + " 重复绑定。");
                    assigned.Add(body.Id, pair.Key);
                }
            }
            // Unbound moving geometry returns to the existing root. Do not absorb unrelated device objects.
            var selected = desired.Values.SelectMany(items => items).ToList();
            foreach (var body in current.Values.SelectMany(items => items).Where(b => !assigned.ContainsKey(b.Id)))
            {
                if (selected.Any(item => OverlapsBody(item, body)))
                    throw new InvalidOperationException(body.Name + " 涉及父子层级变化，请在同一几何层级重新归组。");
                if (baseId == null || !desired.ContainsKey(baseId))
                    throw new InvalidOperationException("无法唯一确定机架，请为移出的几何指定目标 Link。");
                desired[baseId].Add(body);
            }
            var moves = desired.SelectMany(pair => pair.Value.Where(b => !owners.TryGetValue(b.Id, out var from) || from != pair.Key)
                .Select(b => new { Body = b, To = links[pair.Key], From = owners.TryGetValue(b.Id, out var id) ? links[id] : null,
                    World = (b as ITxLocatableObject)?.AbsoluteLocation })).ToList();
            var actions = new List<Action>();
            if (moves.Count == 0) return actions;
            if (!(target is ITxObjectCollection owner)) throw new InvalidOperationException("设备无法接收移出的几何。");
            foreach (var move in moves)
            {
                if (selected.Any(o => o.Id != move.Body.Id && OverlapsBody(o, move.Body)))
                    throw new InvalidOperationException(move.Body.Name + " 与其他绑定存在父子重叠。");
                actions.Add(() => {
                    var body = move.Body;
                    if (move.From != null)
                    {
                        if (body.Collection is ITxObject parent && parent.Id == move.From.Id) owner.AddObject(body);
                        if (body is ITxKinematicLinkElement element && move.From.Elements.Cast<ITxObject>().Any(o => o.Id == body.Id))
                            move.From.RemoveElements(new TxObjectList<ITxKinematicLinkElement> { element });
                    }
                    PsSdkHelper.BindLinkBody(move.To, body);
                    if (move.World != null && body is ITxLocatableObject loc && !SameLocation(move.World, loc.AbsoluteLocation))
                    {
                        loc.AbsoluteLocation = move.World;
                        if (!SameLocation(move.World, loc.AbsoluteLocation))
                            throw new InvalidOperationException(body.Name + " 重新绑定后姿态发生变化。");
                    }
                });
            }
            actions.Add(() => {
                foreach (var pair in desired)
                    if (!new HashSet<string>(pair.Value.Select(b => b.Id)).SetEquals(Geometry(links[pair.Key]).Select(b => b.Id)))
                        throw new InvalidOperationException(links[pair.Key].Name + " 几何绑定回读不一致。");
            });
            return actions;
        }

        internal static string UpdateExisting(TxDocument document, ITxKinematicsModellable target, LinkagePlan plan,
            IReadOnlyDictionary<string, List<ITxObject>> bindings, LinkageDefinition original, LinkageDefinition next,
            List<Action> edits, HashSet<string> editedLimits)
        {
            var live = LinkageDefinition.Read(target);
            if (live.Revision != original.Revision || !target.IsOpenForKinematicsModeling)
                throw new InvalidOperationException("机构已变化，请重新载入定义。");
            var geometry = Validate(plan, target, bindings);
            var links = target.Links.Cast<TxKinematicLink>().ToDictionary(link => link.Id);
            var joints = target.Joints.Cast<TxJoint>().ToDictionary(joint => joint.Id);
            const string changed = "轴线、结构或倍率发生变化。请核对方案后选择「清理后重建」。";
            if (!live.SameMechanism(next) || links.Count != plan.Links.Count || joints.Count != plan.Joints.Count)
                throw new InvalidOperationException(changed);
            var previousBindings = live.ResolveBodies(target);
            foreach (var spec in plan.Links)
            {
                var previousIds = spec.Bindings.Where(previousBindings.ContainsKey).SelectMany(key => previousBindings[key]).Select(b => b.Id);
                if (!live.Links.TryGetValue(spec.Id, out string id) ||
                    !new HashSet<string>(previousIds).SetEquals(Geometry(links[id]).Select(b => b.Id)))
                    throw new InvalidOperationException("几何归属已在外部变化，请重新载入草图。");
            }
            var moves = PrepareGeometry(target, geometry.ToDictionary(p => live.Links[p.Key], p => p.Value), live.Links["base"]);
            var grouped = new HashSet<string>(next.Bodies.Where(p => p.Key != "base").SelectMany(p => p.Value));
            next.Bodies["base"] = geometry["base"].Select(b => b.Id).Where(id => !grouped.Contains(id)).ToArray();
            foreach (var spec in plan.Joints)
            {
                if (!live.Joints.TryGetValue(spec.Name, out string id)) throw new InvalidOperationException(changed);
                var joint = joints[id];
                if (joint.ParentLink.Id != live.Links[spec.Parent] || joint.ChildLink.Id != live.Links[spec.Child] ||
                    joint.Type != (spec.Type == "R" ? TxJoint.TxJointType.Revolute : TxJoint.TxJointType.Prismatic) ||
                    joint.IsDependent != (spec.Limits == null)) throw new InvalidOperationException(changed);
                VerifyAxis(joint, spec);
                if (joint.IsDependent && joint.KinematicsFunction != live.Functions[spec.Name])
                    throw new InvalidOperationException("从动公式已在外部修改，取消更新。");
                if (!joint.IsDependent && Math.Abs(joint.CurrentValue) > 1e-6)
                    throw new InvalidOperationException("请在 PS 中将驱动轴回到零位再更新限位。");
            }
            var drivers = new List<LinkagePlan.Joint>();
            foreach (var spec in plan.Joints.Where(j => j.Limits != null))
            {
                var joint = joints[live.Joints[spec.Name]];
                if (editedLimits.Contains(joint.Id)) continue;
                if (!original.DriverLimits.TryGetValue(spec.Name, out var previous) ||
                    Math.Abs(previous[0] - joint.LowerSoftLimit) > 1e-6 || Math.Abs(previous[1] - joint.UpperSoftLimit) > 1e-6)
                    throw new InvalidOperationException("限位已在外部变化，请重新载入草图。");
                if (Math.Abs(spec.Limits[0] - previous[0]) <= 1e-9 && Math.Abs(spec.Limits[1] - previous[1]) <= 1e-9) continue;
                if (!(joint.HardLimits is TxJointConstantHardLimits hard) ||
                    Math.Abs(hard.LowerLimit - previous[0]) > 1e-6 || Math.Abs(hard.UpperLimit - previous[1]) > 1e-6)
                    throw new InvalidOperationException(joint.Name + " 的软硬限位不同，请通过「编辑关节」分别修改。");
                drivers.Add(spec);
            }
            if (drivers.Count + moves.Count + edits.Count == 0) return "关节和几何绑定未变化。";
            using (var undo = SceneUndoScope.Begin(document, "应用连杆运动学修改"))
            {
                try
                {
                    foreach (var action in moves.Concat(edits)) { undo.EnsureDocument(); action(); }
                    foreach (var spec in drivers)
                    {
                        undo.EnsureDocument();
                        SetLimits(joints[live.Joints[spec.Name]], spec.Limits);
                    }
                    live.Model = next.Model;
                    live.Bodies = next.Bodies;
                    foreach (var name in live.Functions.Keys.ToList()) live.Functions[name] = joints[live.Joints[name]].KinematicsFunction;
                    live.ReadDriverLimits(target);
                    live.Save(links[live.Links["base"]]);
                    original.Revision = live.Revision;
                    original.Model = next.Model;
                    foreach (var spec in drivers) original.DriverLimits[spec.Name] = spec.Limits;
                }
                catch (Exception ex) { throw new InvalidOperationException(ex.Message + " 如有部分变更，可在 PS 按 Ctrl+Z 撤销。", ex); }
            }
            return $"已更新 {drivers.Count+edits.Count} 个关节，重新绑定 {Math.Max(0,moves.Count-1)} 件几何。";
        }

        private static string CreatePoses(ITxDevice device, LinkagePlan plan, Dictionary<string, TxJoint> joints)
        {
            if (device == null) return " 当前目标不支持设备姿态。";
            var drivers = plan.Joints.Where(j => j.Limits != null).ToList();
            var values = drivers.ToDictionary(j => joints[j.Name], j => 0.0);
            var names = new HashSet<string>(device.PoseList.Cast<ITxObject>().Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
            var skipped = new List<string>();
            int created = 0;
            void Add(string name)
            {
                if (!names.Add(name)) skipped.Add(name + " 已存在");
                else if (PsSdkHelper.CreatePose(device, name, values, out string error)) created++;
                else skipped.Add(name + " · " + error);
            }
            Add("HOME");
            // The solver checks one driver at a time. Combined extremes may not be reachable.
            foreach (var driver in drivers)
            {
                var joint = joints[driver.Name];
                values[joint] = driver.Limits[0];
                Add(joint.Name + "_MIN");
                values[joint] = driver.Limits[1];
                Add(joint.Name + "_MAX");
                values[joint] = 0;
            }
            return $" 新增姿态 {created} 个。" + (skipped.Count == 0 ? "" : " 未创建 " + string.Join("、", skipped));
        }

        private static TxJoint CreateJoint(ITxKinematicsModellable target, LinkagePlan.Joint spec,
            TxKinematicLink parent, TxKinematicLink child)
        {
            var data = new TxJointCreationData
            {
                Name = spec.Name,
                JointType = spec.Type == "R" ? TxJoint.TxJointType.Revolute : TxJoint.TxJointType.Prismatic,
                ParentLink = parent,
                ChildLink = child
            };
            var from = new TxVector(spec.Pivot[0], spec.Pivot[1], spec.Pivot[2]);
            var to = new TxVector(from.X + spec.Axis[0], from.Y + spec.Axis[1], from.Z + spec.Axis[2]);
            data.SetAxisPoints(from, to);
            if (!target.CanCreateJoint(data)) throw new InvalidOperationException("PS 无法创建关节 " + spec.Name);
            var joint = target.CreateJoint(data);
            if (joint == null || joint.Type != data.JointType || !parent.Equals(joint.ParentLink) || !child.Equals(joint.ChildLink))
                throw new InvalidOperationException("关节类型或父子 Link 回读不一致 · " + spec.Name);
            VerifyAxis(joint, spec);
            if (spec.Limits != null)
            {
                SetLimits(joint, spec.Limits);
            }
            else
            {
                joint.HardLimits = new TxJointNoneHardLimits();
            }
            return joint;
        }

        private static void SetLimits(TxJoint joint, double[] limits)
        {
            joint.HardLimits = new TxJointConstantHardLimits(limits[0], limits[1]);
            joint.LowerSoftLimit = limits[0];
            joint.UpperSoftLimit = limits[1];
            if (Math.Abs(joint.LowerSoftLimit - limits[0]) > 1e-6 || Math.Abs(joint.UpperSoftLimit - limits[1]) > 1e-6)
                throw new InvalidOperationException("关节限位回读不一致 · " + joint.Name);
        }

        private static void VerifyAxis(TxJoint joint, LinkagePlan.Joint spec)
        {
            var axis = joint.Axis;
            var from = axis.FromPoint;
            var to = axis.ToPoint;
            var dx = to.X - from.X;
            var dy = to.Y - from.Y;
            var dz = to.Z - from.Z;
            var length = System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
            var alignment = (dx * spec.Axis[0] + dy * spec.Axis[1] + dz * spec.Axis[2]) / length;
            var x = from.X - spec.Pivot[0];
            var y = from.Y - spec.Pivot[1];
            var z = from.Z - spec.Pivot[2];
            var cx = y * spec.Axis[2] - z * spec.Axis[1];
            var cy = z * spec.Axis[0] - x * spec.Axis[2];
            var cz = x * spec.Axis[1] - y * spec.Axis[0];
            var offset = System.Math.Sqrt(cx * cx + cy * cy + cz * cz);
            if (!Finite(alignment) || alignment < 1 - 1e-8 || !Finite(offset) || offset > 0.05)
                throw new InvalidOperationException("PS 回读的关节轴方向或铰点与创建方案不一致 · " + joint.Name);
        }

        private static void Bind(TxKinematicLink link, List<ITxObject> bodies)
        {
            foreach (var body in bodies)
            {
                var locatable = body as ITxLocatableObject;
                var world = locatable?.AbsoluteLocation;
                PsSdkHelper.BindLinkBody(link, body);
                if (world != null && !SameLocation(world, locatable.AbsoluteLocation))
                {
                    locatable.AbsoluteLocation = world;
                    if (!SameLocation(world, locatable.AbsoluteLocation))
                        throw new InvalidOperationException("无法保持几何的零位姿态 · " + body.Name);
                }
            }
            var actual = new HashSet<string>(RprrBuilder.ReadLinkBodies(link).Select(body => body.Id));
            foreach (var body in bodies)
                if (!actual.Contains(body.Id)) throw new InvalidOperationException(link.Name + " 无法回读几何 " + body.Name);
        }

        internal static bool SameLocation(TxTransformation first, TxTransformation second)
        {
            if (second == null) return false;
            for (int row = 0; row < 3; row++)
                for (int column = 0; column < 4; column++)
                    if (Math.Abs(first[row, column] - second[row, column]) > 1e-8) return false;
            return true;
        }

        internal static Dictionary<string, List<ITxObject>> Validate(LinkagePlan plan, ITxKinematicsModellable target,
            IReadOnlyDictionary<string, List<ITxObject>> bindings)
        {
            if (plan?.Links == null || plan.Joints == null || plan.Formulas == null || plan.Joints.Count == 0)
                throw new InvalidOperationException("没有可创建的机构。");
            var links = new Dictionary<string, List<ITxObject>>();
            var bodyOwners = new Dictionary<string, string>();
            var selected = new List<Tuple<ITxObject, string>>();
            foreach (var link in plan.Links)
            {
                var bodies = new List<ITxObject>();
                links.Add(link.Id, bodies);
                foreach (var key in link.Bindings)
                {
                    if (!bindings.TryGetValue(key, out var objects)) continue;
                    foreach (var body in objects)
                    {
                        if (!ValidateBody(body, target, out var reason)) throw new InvalidOperationException(reason);
                        if (bodyOwners.TryGetValue(body.Id, out var owner))
                        {
                            if (owner != link.Name)
                                throw new InvalidOperationException(body.Name + " 同时绑定到 " + owner + " 和 " + link.Name);
                            continue;
                        }
                        foreach (var item in selected)
                            if (OverlapsBody(body, item.Item1))
                                throw new InvalidOperationException("拾取了存在包含关系的几何 · " + item.Item1.Name + " / " + body.Name +
                                    "（" + item.Item2 + " / " + link.Name + "）。请保留其中一层。");
                        bodyOwners.Add(body.Id, link.Name);
                        selected.Add(Tuple.Create(body, link.Name));
                        bodies.Add(body);
                    }
                }
                foreach (var required in link.RequiredBindings ?? Array.Empty<LinkagePlan.Binding>())
                    if (!bindings.TryGetValue(required.Key, out var requiredBodies) || requiredBodies.Count == 0)
                        throw new InvalidOperationException("尚未绑定「" + required.Caption + "」。请在绑定清单点选该项。");
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var attached = new HashSet<string> { "base" };
            var joints = new Dictionary<string, LinkagePlan.Joint>();
            foreach (var joint in plan.Joints)
            {
                if (!JointName.IsMatch(joint.Name ?? "") || !names.Add(joint.Name) ||
                    (joint.Type != "R" && joint.Type != "P") || !attached.Contains(joint.Parent) ||
                    !links.ContainsKey(joint.Child) || !attached.Add(joint.Child) ||
                    !ValidTriple(joint.Pivot) || !ValidTriple(joint.Axis) ||
                    Math.Abs(joint.Axis.Sum(value => value * value) - 1) > 1e-6)
                    throw new InvalidOperationException("关节结构或轴线无效 · " + joint.Name);
                if (joint.Limits != null && (joint.Limits.Length != 2 || !joint.Limits.All(Finite) ||
                    joint.Limits[0] > 0 || joint.Limits[1] < 0 || joint.Limits[0] >= joint.Limits[1]))
                    throw new InvalidOperationException("驱动限位无效 · " + joint.Name);
                joints.Add(joint.Name, joint);
            }
            if (!attached.SetEquals(links.Keys)) throw new InvalidOperationException("机构含有游离 Link。");

            var available = new HashSet<string>(plan.Joints.Where(joint => joint.Limits != null).Select(joint => joint.Name));
            foreach (var formula in plan.Formulas)
            {
                if (!joints.ContainsKey(formula.Name) || available.Contains(formula.Name) || string.IsNullOrWhiteSpace(formula.Text))
                    throw new InvalidOperationException("从动公式无效 · " + formula.Name);
                foreach (Match match in JointReference.Matches(formula.Text))
                {
                    var name = match.Groups[2].Value;
                    var type = match.Groups[1].Value == "T" ? "R" : "P";
                    if (!available.Contains(name) || joints[name].Type != type)
                        throw new InvalidOperationException(formula.Name + " 引用了无效的上游关节 · " + name);
                }
                available.Add(formula.Name);
            }
            if (available.Count != joints.Count) throw new InvalidOperationException("有从动关节缺少公式。");
            return links;
        }

        private static bool ValidTriple(double[] vector) => vector != null && vector.Length == 3 && vector.All(Finite);
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    }
}
