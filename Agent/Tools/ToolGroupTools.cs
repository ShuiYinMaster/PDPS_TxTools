// TxTools.Agent / Tools / ToolGroupTools.cs
//
// 工具组开关入口。对应 Core/ToolGate —— 工具按组暴露,避免 40+ 个工具
// 的 schema 挤占模型注意力。默认 code/cee 两组关闭。
//
// 本工具保存配置，Harness 在下一轮重建工具列表。

using System;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace TxTools.Agent.Core
{
    /// <summary>列出所有工具组及启用状态。只读。</summary>
    public sealed class ListToolGroupsTool : TxAgentToolBase
    {
        public override string Name { get { return "list_tool_groups"; } }

        public override string Description
        {
            get
            {
                return "列出所有工具组及其启用状态(每组包含哪些工具)。"
                     + "工具按组暴露给模型,未启用组的工具当前不可用。"
                     + "需要知道某能力(如改源码/虚拟调试)为什么不可用时先调它。";
            }
        }

        public override bool IsReadOnly { get { return true; } }

        public override string Execute(JObject input)
        {
            var enabled = ToolGate.EnabledGroups();
            var sb = new StringBuilder();
            sb.AppendLine("工具组配置（实际可调用工具以本轮工具列表为准）");
            foreach (var g in ToolGate.AllGroups())
            {
                bool on = enabled.Contains(g);
                sb.Append("  ").Append(on ? "[✓]" : "[✗]").Append(' ').Append(g);
                sb.AppendLine("  " + string.Join(", ", ToolGate.GroupTools(g)));
            }
            sb.AppendLine();
            sb.Append("当前启用: " + (enabled.Count == 0 ? "(无)" : string.Join(", ", enabled)));
            sb.AppendLine();
            sb.Append("用 set_tool_groups 调整，下一轮核对工具列表。");
            return sb.ToString();
        }


    }

    /// <summary>开/关工具组并持久化。变更,走审批;下一轮核对工具列表。</summary>
    public sealed class SetToolGroupsTool : TxAgentToolBase
    {
        public override string Name { get { return "set_tool_groups"; } }

        public override string Description
        {
            get
            {
                return "开关工具组(如 code=改源码、cee=虚拟调试)。"
                     + "enable:要启用的组名数组;disable:要关闭的组名数组。"
                     + "不传则只列出当前状态。"
                     + "调整后下一轮核对工具列表。"
                     + "没列在组里的核心工具不受影响。";
            }
        }

        /// <summary>改变 agent 能力范围,走审批让用户确认。</summary>
        public override bool IsReadOnly { get { return false; } }

        public override JObject InputSchema
        {
            get
            {
                return JObject.Parse(
                    "{ \"type\":\"object\", \"properties\": {" +
                    " \"enable\": { \"type\":\"array\", \"items\":{ \"type\":\"string\" }, \"description\":\"要启用的组名,如 code\" }," +
                    " \"disable\": { \"type\":\"array\", \"items\":{ \"type\":\"string\" }, \"description\":\"要关闭的组名,如 cee\" }" +
                    "} }");
            }
        }

        public override string Execute(JObject input)
        {
            foreach (var key in new[] { "enable", "disable" }) {
                var values = input == null ? null : input[key];
                if (values == null) continue;
                if (!(values is JArray) || ((JArray)values).Any(t => t.Type != JTokenType.String || !ToolGate.AllGroups().Contains((string)t, StringComparer.OrdinalIgnoreCase))) return "Error: 工具组无效。可用: " + string.Join(", ", ToolGate.AllGroups());
            }
            var enable = input?["enable"]?.Values<string>().ToArray() ?? Array.Empty<string>();
            var disable = input?["disable"]?.Values<string>().ToArray() ?? Array.Empty<string>();
            if (enable.Intersect(disable, StringComparer.OrdinalIgnoreCase).Any())
                return "Error: 同一工具组不能同时启用和关闭。";
            var changed = new System.Collections.Generic.List<string>();
            foreach (var group in ToolGate.AllGroups())
            {
                bool on = enable.Contains(group, StringComparer.OrdinalIgnoreCase);
                if (!on && !disable.Contains(group, StringComparer.OrdinalIgnoreCase)) continue;
                if (ToolGate.IsEnabled(group) != on && ToolGate.SetEnabled(group, on))
                    changed.Add((on ? "启用 " : "关闭 ") + group);
            }
            if (changed.Count > 0) UserPrefsStore.UpdateToolGroups(ToolGate.SnapshotEnabled());
            var enabled = ToolGate.EnabledGroups();
            var sb = new StringBuilder();
            if (changed.Count > 0)
                sb.AppendLine("已" + string.Join("、", changed) + "。");
            else
                sb.AppendLine("(未变更)");

            sb.Append("当前启用: " + (enabled.Count == 0 ? "(无)" : string.Join(", ", enabled)));
            sb.AppendLine();
            sb.Append("下一轮核对工具列表，组配置可用 list_tool_groups 查询。");
            return sb.ToString();
        }
    }
}
