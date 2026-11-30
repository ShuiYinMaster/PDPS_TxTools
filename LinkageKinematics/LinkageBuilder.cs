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
                throw new InvalidOperationException("目标已有 Link 或 Joint。请选择未定义运动学的设备，或在 PS 中移除已有定义后再创建。");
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
            LinkagePlan plan, IReadOnlyDictionary<string, List<ITxObject>> bindings)
        {
            var geometry = Validate(plan, target, bindings);
            bool writing = false;
            try
            {
                using (var undo = SceneUndoScope.Begin(document, "创建连杆运动学"))
                {
                    undo.EnsureDocument();
                    if (!target.IsOpenForKinematicsModeling)
                        throw new InvalidOperationException("设备未开启运动学建模，请在插件中重新启用建模。");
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

                    var renamed = joints.Where(pair => !string.Equals(pair.Key, pair.Value.Name, StringComparison.Ordinal))
                        .Select(pair => pair.Key + " → " + pair.Value.Name).ToList();
                    return $"已创建 {links.Count} 个 Link、{joints.Count} 个 Joint，并写入 {plan.Formulas.Count} 条公式。" +
                        (renamed.Count == 0 ? "" : " PS 实际关节名 · " + string.Join("、", renamed));
                }
            }
            catch (Exception ex) when (writing)
            {
                throw new InvalidOperationException(ex.Message + " 如已产生部分变更，请在当前 PS 图形窗口用 Ctrl+Z 撤销本批次。", ex);
            }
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
                double low = spec.Limits[0], high = spec.Limits[1];
                joint.HardLimits = new TxJointConstantHardLimits(low, high);
                joint.LowerSoftLimit = low;
                joint.UpperSoftLimit = high;
            }
            else
            {
                joint.HardLimits = new TxJointNoneHardLimits();
            }
            return joint;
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
                link.AddObject(body);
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

        private static bool SameLocation(TxTransformation first, TxTransformation second)
        {
            if (second == null) return false;
            for (int row = 0; row < 3; row++)
                for (int column = 0; column < 4; column++)
                    if (Math.Abs(first[row, column] - second[row, column]) > 1e-8) return false;
            return true;
        }

        private static Dictionary<string, List<ITxObject>> Validate(LinkagePlan plan, ITxKinematicsModellable target,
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
