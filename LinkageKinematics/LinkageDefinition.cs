using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;
using TxTools.WeldGunDefiner.Core;

namespace TxTools.LinkageKinematics
{
    // Only definitions created by this tool on this device may be reopened for limit edits.
    internal sealed class LinkageDefinition
    {
        private const string AttributeName = "TxTools.LinkageSetup.v1";
        public string Device { get; set; }
        public JObject Model { get; set; }
        public Dictionary<string, double[]> Frames { get; set; } = new Dictionary<string, double[]>();
        public Dictionary<string, string[]> Bodies { get; set; } = new Dictionary<string, string[]>();
        public Dictionary<string, string> Links { get; set; }
        public Dictionary<string, string> Joints { get; set; }
        public Dictionary<string, string> Functions { get; set; }
        [JsonIgnore] internal string Revision;
        [JsonIgnore] internal readonly Dictionary<string, double[]> DriverLimits = new Dictionary<string, double[]>();

        internal bool SameMechanism(LinkageDefinition next)
        {
            // Only limit and preview fields may change without recompiling the existing dependency chain.
            JArray Shape(JObject model) => new JArray(
                model["nodes"].Select(n => new JArray(n["id"], n["type"])),
                model["members"].Select(m => new JArray(m["id"], m["type"], m["a"], m["b"],
                    m["driver"], (double)m["gain"], (string)m["ref"] ?? "",
                    (double?)m["pinOffset"] ?? 0d, (string)m["third"] ?? "")));
            return JToken.DeepEquals(Shape(Model), Shape(next.Model)) &&
                Frames.Count == next.Frames.Count && Frames.All(pair =>
                    next.Frames.TryGetValue(pair.Key, out var frame) &&
                    pair.Value.Zip(frame, (a, b) => Math.Abs(a - b)).All(d => d < 1e-6)) &&
                Bodies.Count == next.Bodies.Count && Bodies.All(pair =>
                    next.Bodies.TryGetValue(pair.Key, out var ids) && new HashSet<string>(pair.Value).SetEquals(ids));
        }

        internal void AddFrame(string key, TxTransformation local, bool normal)
        {
            var values = new double[13];
            for (int i = 0; i < 12; i++) values[i] = local[i / 4, i % 4];
            values[12] = normal ? 1 : 0;
            Frames.Add(key, values);
        }

        internal Dictionary<string, TxTransformation> WorldFrames(ITxKinematicsModellable target)
        {
            var device = ((ITxLocatableObject)target).AbsoluteLocation;
            return Frames.ToDictionary(pair => pair.Key, pair =>
            {
                var local = new TxTransformation();
                var values = pair.Value;
                if (values.Length != 13 || values.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
                    throw new InvalidOperationException("保存的坐标无效 · " + pair.Key);
                for (int i = 0; i < 12; i++) local[i / 4, i % 4] = values[i];
                return device * local;
            });
        }

        internal void Save(TxKinematicLink root)
        {
            var text = JsonConvert.SerializeObject(this);
            root.SetAttribute(new TxStringAttribute(AttributeName, text));
            if ((root.GetAttribute(AttributeName) as TxStringAttribute)?.Value != text)
                throw new InvalidOperationException("设备未完整保存连杆定义。");
            Revision = text;
        }

        internal static bool HasSketch(ITxKinematicsModellable target)
            => target.Links.Cast<TxKinematicLink>().Any(link => link.GetAttribute(AttributeName) is TxStringAttribute);

        internal static LinkageDefinition Read(ITxKinematicsModellable target)
        {
            foreach (TxKinematicLink link in target.Links)
            {
                if (!(link.GetAttribute(AttributeName) is TxStringAttribute attribute)) continue;
                var setup = JsonConvert.DeserializeObject<LinkageDefinition>(attribute.Value);
                if (setup?.Model == null)
                    throw new InvalidOperationException("已保存的连杆定义缺少草图数据，无法载入。");
                if (setup?.Device != target.Id || setup.Links["base"] != link.Id ||
                    !new HashSet<string>(setup.Links.Values).SetEquals(target.Links.Cast<ITxObject>().Select(x => x.Id)) ||
                    !new HashSet<string>(setup.Joints.Values).SetEquals(target.Joints.Cast<ITxObject>().Select(x => x.Id)))
                    throw new InvalidOperationException("设备或机构结构已改变，无法匹配已保存的连杆定义。");
                // Legacy definitions stored a standalone plane. Recompute from the hinges;
                // the update path still checks every live joint axis before writing limits.
                setup.Frames.Remove("plane");
                setup.Revision = attribute.Value;
                return setup;
            }
            throw new InvalidOperationException("此机构没有保存草图。点「编辑关节」可直接修改已有 PS 关节，或在新草图中选取原 Link 复用几何。");
        }

        internal void ReadDriverLimits(ITxKinematicsModellable target)
        {
            var joints = target.Joints.Cast<TxJoint>().ToDictionary(j => j.Id);
            foreach (var m in Model["members"].OfType<JObject>())
            {
                var name = (string)m["driver"];
                if (!new[] { "linear", "rotary", "cylinder" }.Contains((string)m["type"]) || string.IsNullOrEmpty(name) ||
                    !Joints.TryGetValue(name, out string id) || !joints.TryGetValue(id, out var joint)) continue;
                DriverLimits[name] = new[] { joint.LowerSoftLimit, joint.UpperSoftLimit };
                double factor = joint.Type == TxJoint.TxJointType.Revolute ? 180 / Math.PI : 1;
                m["low"] = joint.LowerSoftLimit * factor;
                m["high"] = joint.UpperSoftLimit * factor;
                m["value"] = 0;
                if ((string)m["type"] == "cylinder") m["autoLimits"] = false;
            }
        }

        internal Dictionary<string, List<ITxObject>> ResolveBodies(ITxKinematicsModellable target)
        {
            var available = target.Links.Cast<TxKinematicLink>().SelectMany(RprrBuilder.ReadLinkBodies)
                .GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First());
            return Bodies.ToDictionary(pair => pair.Key, pair => pair.Value.Select(id =>
            {
                if (!available.TryGetValue(id, out var body) || !LinkageBuilder.ValidateBody(body, target, out _))
                    throw new InvalidOperationException("已绑定几何失效 · " + pair.Key + " / " + id);
                return body;
            }).ToList());
        }
    }
}
