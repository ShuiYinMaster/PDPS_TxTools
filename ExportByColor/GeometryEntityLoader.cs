using System;
using System.Collections.Generic;
using Tecnomatix.Engineering;

namespace TxTools.ExportByColor
{
    // Reload may replace SDK wrappers. Never use Name/Id on a stale object,
    // including when reporting an error or unwinding a failed load.
    internal static class GeometryEntityLoader
    {
        internal static ITxObject Resolve(ITxObject node, string key, Func<string, ITxObject> lookup)
        {
            if (node != null && node.IsValid()) return node;
            if (lookup != null && key != null && key.StartsWith("id:", StringComparison.Ordinal))
            {
                var id = key.Substring(3);
                var current = lookup(id);
                if (current != null && current.IsValid() && current.Id == id) return current;
            }
            throw new InvalidOperationException("PS 对象已失效，停止读取：" + key);
        }

        internal static void Load(ITxObject node, HashSet<TxLibraryStorage> loaded,
            Action<string> log, Action<ITxObject> beforeReload, bool strictLevels)
        {
            if (!(node is ITxStorable stored)) return;
            var component = node as ITxComponent;
            var level = component?.RepresentationType ?? TxRepresentationType.NotDefined;
            if (level == TxRepresentationType.Modeling ||
                (level == TxRepresentationType.United && component.IsOpenForModeling))
            {
                if (strictLevels) throw new InvalidOperationException("建模中的组件不能重载：" + node.Name);
                return;
            }
            if (level == TxRepresentationType.Detailed) return;
            string name = node.Name;
            if (level != TxRepresentationType.United && !strictLevels)
            {
                log?.Invoke("[跳过重载] 未知加载级别，读取当前表示：" + name);
                return;
            }
            try
            {
                var storage = stored.StorageObject as TxLibraryStorage;
                if (storage == null) return;
                if (level != TxRepresentationType.United)
                    throw new InvalidOperationException("无法确定组件原始加载级别：" + name);
                if (!loaded.Add(storage)) return;
                log?.Invoke("[Load Entity Level 开始] " + name);
                beforeReload(node);
                storage.Reload(TxRepresentationLevel.Detailed);
                log?.Invoke("[Load Entity Level 完成] " + name + "；Detailed");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("实体级几何加载失败：" + name, ex);
            }
        }

        internal static void RestoreUnited(ITxObject node, string key)
        {
            if (!(node is ITxComponent component) || !(node is ITxStorable stored))
                throw new InvalidOperationException("无法恢复组件：" + key);
            var level = component.RepresentationType;
            if (level == TxRepresentationType.United) return;
            if (level != TxRepresentationType.Detailed || component.IsOpenForModeling ||
                !(stored.StorageObject is TxLibraryStorage storage))
                throw new InvalidOperationException("组件状态已变化，无法恢复 United：" + key);
            storage.Reload(TxRepresentationLevel.United);
        }
    }
}
