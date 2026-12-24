using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;
using Scope = TxTools.TxRender.SurfaceMesh.ContactScope;

namespace TxTools.TxRender
{
    internal sealed partial class PsScene
    {
        internal readonly string NativeId;
        internal sealed class Branch
        {
            public int parent;
            public string name, id, kind;
            internal bool IsPart;
        }

        internal readonly List<Branch> Tree = new List<Branch>();
        private readonly Dictionary<string,List<int>> members = new Dictionary<string,List<int>>();
        private int indexed;
        private readonly Dictionary<string,int> groups = new Dictionary<string,int>();
        private readonly Dictionary<string,ITxTool> tools = new Dictionary<string,ITxTool>();
        internal int ToolReadErrors { get; private set; }

        private static string Kind(ITxObject item)
        {
            if (item is ITxRobot) return "机器人";
            if (item is ITxGun) return "焊钳";
            if (item is ITxPartAppearance) return "零件外观";
            if (item is ITxTool) return "工具";
            if (item is ITxDevice) return "设备";
            if (item is TxCompoundResource) return "复合资源";
            if (item is TxCompoundPart) return "复合零件";
            if (item is TxKinematicLink) return "连杆";
            if (item is ITxComponent component) return component.IsEquipment ? "设备组件" : "零件";
            return item is ITxGeometry ? "几何体" : item.GetType().Name;
        }

        private void ReadToolExclusions()
        {
            foreach (var entry in tools)
            {
                try
                {
                    var excluded = entry.Value.NonCollidingEntities;
                    if (excluded == null || !members.TryGetValue(entry.Key,out var owned)) continue;
                    var indices = new HashSet<int>(MatchMembers(excluded,out _));
                    // A kinematic link may refer to elements whose Collection is the tool itself.
                    foreach (var link in excluded.OfType<TxKinematicLink>())
                        foreach (ITxObject child in link.Elements)
                            if (members.TryGetValue(child.Id,out var elements)) indices.UnionWith(elements);
                    foreach (int i in owned)
                        if (indices.Contains(i)) Meshes[i].ExcludedByTool = Metadata[i].excluded = true;
                }
                catch (Exception) { ToolReadErrors++; }
            }
        }

        // Retain the selected root even when PS exposes its nested occurrences through a prototype.
        private void IndexGroup(ITxObject root)
        {
            int Add(ITxObject item, int parent)
            {
                bool part = item is ITxPartAppearance || item is TxKinematicLink || item.GetType().Name == "TxPart" ||
                    (item is ITxComponent component && !(item is ITxDevice || item is ITxTool ||
                        item is TxCompoundPart || item is TxCompoundResource) && !component.IsEquipment);
                Tree.Add(new Branch { id = item.Id, name = item.Name, parent = parent, kind = Kind(item), IsPart = part });
                return Tree.Count-1;
            }
            int rootNode = Add(root,-1);
            var branches = new Dictionary<string,int>();
            for (; indexed < objects.Count; indexed++)
            {
                var pose = objects[indexed];
                var instance = pose.Instance;
                var body = Metadata[indexed];
                var seen = new HashSet<string>();
                void Include(string id)
                {
                    if (string.IsNullOrEmpty(id) || !seen.Add(id)) return;
                    if (!members.TryGetValue(id,out var list)) members[id] = list = new List<int>();
                    list.Add(indexed);
                }
                Include(root.Id);
                Include(body.id);
                var chain = new Stack<ITxObject>();
                var visited = new HashSet<string>();
                bool belowRoot = body.id != root.Id;
                ITxObject resource = null, component = null;
                ITxObject current = pose.Anchor ?? instance?.Appearance ?? instance?.Geometry;
                while (current != null && current.IsValid() && visited.Add(current.Id))
                {
                    Include(current.Id);
                    if (current is TxRobot robot && Robots.All(r=>r.Id!=robot.Id)) Robots.Add(robot);
                    if (current is ITxTool tool) tools[current.Id]=tool;
                    if (resource == null && (current is ITxDevice || current is ITxTool || current is ITxPartAppearance))
                        resource=current;
                    if (current is ITxComponent equipment && (component == null || (belowRoot && equipment.IsEquipment)))
                        component=current;
                    if (current.Id == root.Id) belowRoot = false;
                    if (belowRoot && current.Id != body.id) chain.Push(current);
                    if (current is TxPhysicalRoot) break;
                    try { current = current.Collection as ITxObject; }
                    catch (Exception) { break; }
                }
                int parent = rootNode;
                while (chain.Count != 0)
                {
                    var branch = chain.Pop();
                    if (!branches.TryGetValue(branch.Id,out int node)) branches[branch.Id] = node = Add(branch,parent);
                    parent = node;
                }
                body.parent = parent;
                var owner=resource ?? component ?? root;
                body.root=root.Id;
                body.owner=owner.Id;
                body.kind=Kind(owner);
                body.resource=owner.Name;
                string key = root is TxCompoundResource || root is TxCompoundPart ? body.owner : root.Id;
                if (!groups.TryGetValue(key,out int group)) groups[key]=group=groups.Count;
                Meshes[indexed].Group=group;
            }
        }

        internal int[] MatchMembers(TxObjectList list, out int missing)
        {
            var result = new HashSet<int>();
            missing = 0;
            foreach (ITxObject item in list)
            {
                if (item != null && item.IsValid() && !string.IsNullOrEmpty(item.Id) && members.TryGetValue(item.Id,out var indices))
                    result.UnionWith(indices);
                else missing++;
            }
            return result.OrderBy(i => i).ToArray();
        }
    }

    internal sealed partial class RenderPanel
    {
        private Scope scope = Scope.Default;
        private System.Threading.CancellationTokenSource contactJob;
        private TxDocument setDocument;
        private long setGeneration;

        private static IEnumerable<TxCollisionPair> NativePairs(TxDocument document)
        {
            var pairs = document?.CollisionRoot?.Pairs;
            if (pairs == null) yield break;
            foreach (var entry in pairs)
                if (entry is TxCollisionPair pair && pair.IsValid()) yield return pair;
        }

        private sealed class NativeSet
        {
            public string id, name;
            public bool active;
            public string[] first, second;
            public int[] a, b;
            public int missing;
            public double? nearMiss, penetration;

            internal Scope AsScope(int count) => new Scope("ps:"+id, "PS · "+name+
                (missing == 0 ? "" : "（仅已载入，未匹配 "+missing+" 项）"), count, a, b);
        }

        private NativeSet ReadSet(TxCollisionPair pair)
        {
            var left = pair.FirstList ?? new TxObjectList();
            var right = pair.SecondList ?? new TxObjectList();
            string[] Names(TxObjectList list) => list.Cast<ITxObject>()
                .Select(x => x != null && x.IsValid() ? x.Name : "失效对象").ToArray();
            int l = left.Count, r = right.Count;
            var a = scene?.MatchMembers(left,out l) ?? Array.Empty<int>();
            var b = scene?.MatchMembers(right,out r) ?? Array.Empty<int>();
            return new NativeSet { id = pair.Id, name = pair.Name, active = pair.Active,
                nearMiss = pair.IsNearMissDefined ? pair.NearMissDistance : (double?)null,
                penetration = pair.IsAllowedPenetrationValueDefined ? pair.AllowedPenetrationValue : (double?)null,
                first = Names(left), second = Names(right), a = a, b = b, missing = l+r };
        }

        private void ReadNativeSets(string apply = null)
        {
            var list = new List<NativeSet>();
            string error = null;
            try
            {
                scene?.CheckDocument();
                setDocument = TxApplication.ActiveDocument ?? throw new InvalidOperationException("请先打开 PS 工程。");
                setGeneration = SceneUndoScope.DocumentGeneration;
                foreach (var pair in NativePairs(setDocument))
                {
                    try { list.Add(ReadSet(pair)); }
                    catch (Exception ex) { error = "部分干涉集读取失败。"+ex.Message; }
                }
                if (apply != null)
                {
                    var selected = list.FirstOrDefault(s => s.id == apply);
                    if (selected == null) throw new InvalidOperationException("原生干涉集已失效，请刷新。");
                    scope = selected.AsScope(scene.Meshes.Count);
                }
            }
            catch (Exception ex) { error = ex.Message; }
            Send(new { type = "sets", revision, sets = list, error });
        }

        private bool HandleSets(string message)
        {
            if (message == "sets") { ReadNativeSets(); return true; }
            if (!message.StartsWith("scope:",StringComparison.Ordinal)) return false;
            try
            {
                if (Pending) throw new InvalidOperationException("请等待报告导出完成。");
                var data = JObject.Parse(message.Substring(6));
                if ((int)data["revision"] != revision) throw new InvalidOperationException("模型已变化，请重新选择干涉集。");
                string key = (string)data["key"];
                var hidden = scope.HiddenIndices();
                var filter = scope;
                bool visibility = data["hidden"] is JArray && key == null;
                if (data["hidden"] is JArray saved) hidden = saved.ToObject<int[]>();
                if (visibility) filter = scope;
                else if (key.StartsWith("ps:",StringComparison.Ordinal))
                {
                    if (setGeneration != SceneUndoScope.DocumentGeneration || !Equals(setDocument,TxApplication.ActiveDocument))
                        throw new InvalidOperationException("工程已切换，请刷新干涉集。");
                    var pair = NativePairs(setDocument).FirstOrDefault(p => p.Id == key.Substring(3));
                    if (pair == null) throw new InvalidOperationException("原生干涉集已删除，请刷新。");
                    if ((bool?)data["load"] == true)
                    {
                        var a = pair.FirstList;
                        var b = pair.SecondList;
                        if (a == null || b == null || a.Count == 0 || b.Count == 0)
                            throw new InvalidOperationException("原生干涉集存在空侧。");
                        var items = a.Cast<ITxObject>().Concat(b.Cast<ITxObject>()).GroupBy(o => o.Id).Select(g => g.First());
                        var next = new PsScene(items,pair.Id);
                        RequestScene(next);
                        picker?.Close();
                        return true;
                    }
                    scene.CheckDocument();
                    filter = ReadSet(pair).AsScope(scene.Meshes.Count);
                }
                else if (key == "all") filter = Scope.Default;
                else
                {
                    string name = ((string)data["name"])?.Trim();
                    if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || !key.StartsWith("local:",StringComparison.Ordinal))
                        throw new ArgumentException("请填写 1 到 80 个字符的干涉集名称。");
                    filter = new Scope(key,"自定义 · "+name,scene.Meshes.Count,
                        data["a"].ToObject<int[]>(),data["b"].ToObject<int[]>());
                }
                if (current == null) throw new InvalidOperationException("请先等待模型载入。");
                scope = new Scope(filter,hidden,scene.Meshes.Count);
                ResetTrack();
                gapJob?.Cancel();
                contactJob?.Cancel();
                Send(new { type = "scopePending", label = scope.Label, hidden, visibility, fit = (bool?)data["fit"] == true });
                if (!busy) RefreshScene();
            }
            catch (Exception ex) { Send(new { type = "scopeError", text = "检查范围未更改。"+ex.Message }); }
            return true;
        }
    }
}
