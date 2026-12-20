using System;
using System.Collections.Generic;
using System.Linq;
using TxTools.Common.TreeWorkflow;

namespace TxTools.CatiaPartTree
{
    // Root is the existing PS parent. Only its children are editable or created.
    internal sealed class TargetTreeDraft
    {
        internal readonly StructureNode Root = new StructureNode { IsContainer = true, SkipLevel = true };
        private readonly Dictionary<string, StructureNode> _nodes;
        private readonly Stack<Action> _undo = new Stack<Action>();
        internal bool CanUndo => _undo.Count > 0;

        internal TargetTreeDraft(StructureNode source, bool wrapSinglePart)
        {
            var copy = source.Copy();
            if (wrapSinglePart && !copy.IsContainer)
            {
                var wrapper = new StructureNode { SourceName = copy.SourceName, IsContainer = true };
                wrapper.Add(copy);
                copy = wrapper;
            }
            Root.Add(copy);
            _nodes = Root.Walk().ToDictionary(n => n.Key);
        }

        internal StructureNode Find(string key) => key != null && _nodes.TryGetValue(key, out var node) ? node : null;

        internal void Undo()
        {
            if (CanUndo) _undo.Pop()();
        }

        internal void Rename(StructureNode node, string name)
        {
            string clean = StructureEngine.Clean(name);
            if (node.Label == clean) return;
            string previous = node.TargetName;
            _undo.Push(() => node.TargetName = previous);
            node.TargetName = clean;
        }

        internal void Include(StructureNode node, bool include)
        {
            var changed = node.Walk().Where(n => n.Include != include).ToList();
            if (include)
                for (var p = node.Parent; p != null; p = p.Parent)
                    if (!p.Include) changed.Add(p);
            if (changed.Count == 0) return;
            foreach (var child in changed) child.Include = include;
            _undo.Push(() => { foreach (var child in changed) child.Include = !include; });
        }

        internal StructureNode AddLevel(StructureNode parent, string name, bool wrap = false)
        {
            if (!parent.IsContainer) throw new InvalidOperationException("零件下不能新增层级。");
            var level = new StructureNode { IsContainer = true, SourceName = StructureEngine.Clean(name) };
            if (wrap)
            {
                foreach (var child in parent.Children) level.Add(child);
                parent.Children.Clear();
            }
            parent.Add(level);
            _nodes.Add(level.Key, level);
            _undo.Push(() => PromoteChildren(level));
            return level;
        }

        internal void Dissolve(StructureNode node)
        {
            if (node == Root || !node.IsContainer) throw new InvalidOperationException("只能移除目标中的复合零件层。");
            var parent = node.Parent;
            int index = parent.Children.IndexOf(node), count = node.Children.Count;
            PromoteChildren(node);
            _undo.Push(() =>
            {
                foreach (var child in parent.Children.GetRange(index, count)) node.Add(child);
                parent.Children.RemoveRange(index, count);
                parent.Children.Insert(index, node);
                node.Parent = parent;
                _nodes.Add(node.Key, node);
            });
        }

        private void PromoteChildren(StructureNode node)
        {
            var parent = node.Parent;
            int index = parent.Children.IndexOf(node);
            parent.Children.RemoveAt(index);
            foreach (var child in node.Children) child.Parent = parent;
            parent.Children.InsertRange(index, node.Children);
            node.Children.Clear();
            node.Parent = null;
            _nodes.Remove(node.Key);
        }

        internal static bool CanMove(StructureNode node, StructureNode parent)
        {
            if (node?.Parent == null || parent == null || !parent.IsContainer) return false;
            for (var p = parent; p != null; p = p.Parent)
                if (p == node) return false;
            return true;
        }

        internal void Move(StructureNode node, StructureNode parent, int index)
        {
            if (!CanMove(node, parent) || index < 0 || index > parent.Children.Count)
                throw new InvalidOperationException("请拖到其他容器内或节点之间。");
            var previous = node.Parent;
            int offset = previous.Children.IndexOf(node);
            if (previous == parent && offset < index) index--;
            if (previous == parent && offset == index) return;
            previous.Children.RemoveAt(offset);
            parent.Children.Insert(index, node);
            node.Parent = parent;
            _undo.Push(() =>
            {
                parent.Children.Remove(node);
                previous.Children.Insert(offset, node);
                node.Parent = previous;
            });
        }
    }
}
