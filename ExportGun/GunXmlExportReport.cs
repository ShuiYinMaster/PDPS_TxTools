// GunXmlExportReport.cs  —  C# 7.3
// 插枪 3DXML 导出结果模型与 HTML 汇总报告。
// 导出结束后把失败操作（操作名称 + 失败原因）写成独立 HTML，用户无需翻运行日志。

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TxTools.ExportGun
{
    /// <summary>单个操作在 3DXML 导出中的结果。</summary>
    internal sealed class GunXmlExportItem
    {
        internal string OperationName;
        internal string OutputPath;      // 成功时生成的 3DXML 路径
        internal int PointCount;
        internal string FailureReason;   // null = 成功
        internal string FailureDetail;   // 技术详情（异常链），仅报告折叠区展示

        internal bool Succeeded { get { return FailureReason == null; } }
    }

    /// <summary>一次 3DXML 导出的完整结果，用于完成弹窗与报告生成。</summary>
    internal sealed class GunXmlExportResult
    {
        internal bool Completed;          // false = 流程未走完（致命错误），此时看 FatalError
        internal string FatalError;
        internal string OutputDirectory;
        internal int Saved;
        internal int Instances;
        internal List<GunXmlExportItem> Items = new List<GunXmlExportItem>();
        internal string ReportPath;       // 仅存在失败项时生成
        internal string ReportError;      // 报告写出失败时的原因

        internal int Failed
        {
            get
            {
                int n = 0;
                foreach (GunXmlExportItem item in Items)
                    if (!item.Succeeded) n++;
                return n;
            }
        }

        internal bool HasFailures { get { return Failed > 0; } }
    }

    /// <summary>把导出结果写成自包含 HTML 报告（无外部依赖，双击即可用浏览器打开）。</summary>
    internal static class GunXmlExportReport
    {
        private const string ReportPrefix = "插枪3DXML导出报告_";

        /// <summary>在输出目录生成报告文件，返回完整路径。</summary>
        internal static string Write(GunXmlExportResult result, DateTime generatedAt)
        {
            if (result == null) throw new ArgumentNullException("result");
            string dir = result.OutputDirectory;
            if (string.IsNullOrWhiteSpace(dir))
                throw new InvalidOperationException("未指定输出目录，无法生成失败报告。");
            if (!Directory.Exists(dir))
                throw new DirectoryNotFoundException("输出目录不存在：" + dir);

            string baseName = ReportPrefix + generatedAt.ToString("yyyyMMdd_HHmmss");
            string path = Path.Combine(dir, baseName + ".html");
            int index = 2;
            while (File.Exists(path))
                path = Path.Combine(dir, baseName + "_" + index++ + ".html");

            File.WriteAllText(path, BuildHtml(result, generatedAt), new UTF8Encoding(true));
            return path;
        }

        /// <summary>生成完整 HTML 文本（独立出来便于离线测试）。</summary>
        internal static string BuildHtml(GunXmlExportResult result, DateTime generatedAt)
        {
            var failures = new List<GunXmlExportItem>();
            var successes = new List<GunXmlExportItem>();
            foreach (GunXmlExportItem item in result.Items)
            {
                if (item.Succeeded) successes.Add(item);
                else failures.Add(item);
            }

            bool hasFailures = failures.Count > 0;
            string statusText = hasFailures ? "部分失败" : "全部成功";
            string statusClass = hasFailures ? "badge badge-fail" : "badge badge-ok";

            var sb = new StringBuilder(16384);
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html lang=\"zh-CN\">");
            sb.AppendLine("<head>");
            sb.AppendLine("<meta charset=\"utf-8\">");
            sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
            sb.AppendLine("<title>插枪 3DXML 导出报告 — " + H(generatedAt.ToString("yyyy-MM-dd HH:mm:ss")) + "</title>");
            sb.AppendLine("<style>");
            sb.AppendLine(Css);
            sb.AppendLine("</style>");
            sb.AppendLine("</head>");
            sb.AppendLine("<body>");
            sb.AppendLine("<div class=\"page\">");

            // ── 页头 ──
            sb.AppendLine("<header>");
            sb.AppendLine("  <div class=\"title-row\">");
            sb.AppendLine("    <h1>插枪 3DXML 导出报告</h1>");
            sb.AppendLine("    <span class=\"" + statusClass + "\">" + H(statusText) + "</span>");
            sb.AppendLine("  </div>");
            sb.AppendLine("  <div class=\"meta\">");
            sb.AppendLine("    <div class=\"meta-item\"><span class=\"meta-label\">生成时间</span><span>" +
                H(generatedAt.ToString("yyyy-MM-dd HH:mm:ss")) + "</span></div>");
            sb.AppendLine("    <div class=\"meta-item\"><span class=\"meta-label\">输出目录</span><code>" +
                H(result.OutputDirectory) + "</code></div>");
            sb.AppendLine("  </div>");
            sb.AppendLine("</header>");

            // ── 统计卡片 ──
            sb.AppendLine("<section class=\"stats\">");
            AppendStat(sb, "stat-ok", successes.Count.ToString(), "成功操作");
            AppendStat(sb, "stat-fail", failures.Count.ToString(), "失败操作");
            AppendStat(sb, "", result.Instances.ToString(), "插枪实例");
            sb.AppendLine("</section>");

            // ── 失败明细（核心内容，放最前）──
            if (hasFailures)
            {
                sb.AppendLine("<section class=\"card card-fail\">");
                sb.AppendLine("  <h2>失败项目 <span class=\"count count-fail\">" + failures.Count + "</span></h2>");
                sb.AppendLine("  <p class=\"hint\">以下操作没有生成 3DXML 文件。请按“失败原因”在 Process Simulate 中处理后重新导出；其余已成功的文件不受影响。</p>");
                sb.AppendLine("  <div class=\"table-wrap\">");
                sb.AppendLine("  <table>");
                sb.AppendLine("    <thead><tr>" +
                    "<th class=\"col-no\">序号</th>" +
                    "<th class=\"col-name\">操作名称</th>" +
                    "<th class=\"col-pts\">点数</th>" +
                    "<th class=\"col-reason\">失败原因</th></tr></thead>");
                sb.AppendLine("    <tbody>");
                for (int i = 0; i < failures.Count; i++)
                {
                    GunXmlExportItem item = failures[i];
                    sb.AppendLine("      <tr>");
                    sb.AppendLine("        <td class=\"col-no\">" + (i + 1) + "</td>");
                    sb.AppendLine("        <td class=\"col-name\">" + H(DisplayName(item.OperationName)) + "</td>");
                    sb.AppendLine("        <td class=\"col-pts\">" + item.PointCount + "</td>");
                    sb.AppendLine("        <td class=\"col-reason\"><div class=\"reason\">" +
                        H(item.FailureReason ?? "未知错误") + "</div>");
                    if (!string.IsNullOrWhiteSpace(item.FailureDetail) &&
                        !string.Equals(item.FailureDetail, item.FailureReason, StringComparison.Ordinal))
                    {
                        sb.AppendLine("          <details><summary>技术详情</summary><pre>" +
                            H(item.FailureDetail) + "</pre></details>");
                    }
                    sb.AppendLine("        </td>");
                    sb.AppendLine("      </tr>");
                }
                sb.AppendLine("    </tbody>");
                sb.AppendLine("  </table>");
                sb.AppendLine("  </div>");
                sb.AppendLine("</section>");
            }

            // ── 成功列表 ──
            if (successes.Count > 0)
            {
                sb.AppendLine("<section class=\"card\">");
                sb.AppendLine("  <h2>已成功导出 <span class=\"count count-ok\">" + successes.Count + "</span></h2>");
                sb.AppendLine("  <div class=\"table-wrap\">");
                sb.AppendLine("  <table>");
                sb.AppendLine("    <thead><tr>" +
                    "<th class=\"col-no\">序号</th>" +
                    "<th class=\"col-name\">操作名称</th>" +
                    "<th class=\"col-pts\">点数</th>" +
                    "<th>输出文件</th></tr></thead>");
                sb.AppendLine("    <tbody>");
                for (int i = 0; i < successes.Count; i++)
                {
                    GunXmlExportItem item = successes[i];
                    string file = string.IsNullOrEmpty(item.OutputPath) ? "" : Path.GetFileName(item.OutputPath);
                    sb.AppendLine("      <tr>");
                    sb.AppendLine("        <td class=\"col-no\">" + (i + 1) + "</td>");
                    sb.AppendLine("        <td class=\"col-name\">" + H(DisplayName(item.OperationName)) + "</td>");
                    sb.AppendLine("        <td class=\"col-pts\">" + item.PointCount + "</td>");
                    sb.AppendLine("        <td><code title=\"" + H(item.OutputPath ?? "") + "\">" + H(file) + "</code></td>");
                    sb.AppendLine("      </tr>");
                }
                sb.AppendLine("    </tbody>");
                sb.AppendLine("  </table>");
                sb.AppendLine("  </div>");
                sb.AppendLine("</section>");
            }

            sb.AppendLine("<footer>由 TxTools「插枪与焊点导出」生成 · 本报告仅汇总本次导出的操作结果</footer>");
            sb.AppendLine("</div>");
            sb.AppendLine("</body>");
            sb.AppendLine("</html>");
            return sb.ToString();
        }

        private static void AppendStat(StringBuilder sb, string cssClass, string number, string label)
        {
            sb.AppendLine("  <div class=\"stat " + cssClass + "\">" +
                "<div class=\"stat-num\">" + H(number) + "</div>" +
                "<div class=\"stat-label\">" + H(label) + "</div></div>");
        }

        private static string DisplayName(string name)
        {
            return string.IsNullOrWhiteSpace(name) ? "(未命名操作)" : name;
        }

        /// <summary>HTML 转义，避免操作名/异常信息中的特殊字符破坏报告结构。</summary>
        internal static string H(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length + 16);
            foreach (char c in value)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&#39;"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        private const string Css = @"
:root {
  --bg: #f2f4f7;
  --card: #ffffff;
  --border: #dfe4ea;
  --text: #1f2933;
  --muted: #6b7785;
  --fail: #b9382c;
  --fail-bg: #fdecea;
  --fail-border: #f3c4be;
  --ok: #2e7d32;
  --ok-bg: #e8f5e9;
  --accent: #0064a7;
}
* { box-sizing: border-box; }
html, body { margin: 0; padding: 0; }
body {
  background: var(--bg);
  color: var(--text);
  font: 14px/1.65 'Microsoft YaHei', 'PingFang SC', 'Segoe UI', Arial, sans-serif;
  padding: 28px 18px 40px;
}
.page { max-width: 1040px; margin: 0 auto; }
header { margin-bottom: 18px; }
.title-row { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
h1 { margin: 0; font-size: 24px; font-weight: 600; letter-spacing: .5px; }
.badge {
  display: inline-block; padding: 2px 12px; border-radius: 999px;
  font-size: 12px; font-weight: 600; line-height: 20px;
}
.badge-fail { color: var(--fail); background: var(--fail-bg); border: 1px solid var(--fail-border); }
.badge-ok { color: var(--ok); background: var(--ok-bg); border: 1px solid #b9dfbc; }
.meta { margin-top: 10px; display: flex; flex-direction: column; gap: 4px; color: var(--muted); font-size: 13px; }
.meta-item { display: flex; gap: 10px; align-items: baseline; flex-wrap: wrap; }
.meta-label { flex: 0 0 60px; color: var(--muted); }
.meta code { color: var(--text); font-family: Consolas, 'Cascadia Mono', monospace; font-size: 12.5px; word-break: break-all; }
.stats { display: grid; grid-template-columns: repeat(3, 1fr); gap: 12px; margin-bottom: 18px; }
.stat {
  background: var(--card); border: 1px solid var(--border); border-radius: 10px;
  padding: 14px 18px; box-shadow: 0 1px 2px rgba(15, 23, 42, .04);
}
.stat-num { font-size: 26px; font-weight: 700; line-height: 1.2; }
.stat-label { color: var(--muted); font-size: 12.5px; margin-top: 2px; }
.stat-ok .stat-num { color: var(--ok); }
.stat-fail .stat-num { color: var(--fail); }
.card {
  background: var(--card); border: 1px solid var(--border); border-radius: 10px;
  padding: 16px 18px 14px; margin-bottom: 16px; box-shadow: 0 1px 2px rgba(15, 23, 42, .04);
}
.card-fail { border-color: var(--fail-border); border-left: 4px solid var(--fail); }
h2 { margin: 0 0 8px; font-size: 16px; font-weight: 600; display: flex; align-items: center; gap: 8px; }
.count {
  display: inline-block; min-width: 22px; text-align: center; padding: 0 8px;
  border-radius: 999px; font-size: 12px; line-height: 20px; font-weight: 600;
}
.count-fail { color: var(--fail); background: var(--fail-bg); }
.count-ok { color: var(--ok); background: var(--ok-bg); }
.hint { margin: 0 0 12px; color: var(--muted); font-size: 13px; }
.table-wrap { overflow-x: auto; }
table { width: 100%; border-collapse: collapse; font-size: 13.5px; }
th, td { padding: 9px 10px; border-bottom: 1px solid var(--border); text-align: left; vertical-align: top; }
thead th { background: #f7f9fb; color: #42505e; font-weight: 600; font-size: 12.5px; white-space: nowrap; }
tbody tr:last-child td { border-bottom: none; }
tbody tr:hover td { background: #fafbfc; }
.col-no { width: 54px; white-space: nowrap; color: var(--muted); }
.col-name { width: 220px; font-weight: 600; word-break: break-word; }
.col-pts { width: 60px; white-space: nowrap; }
.col-reason { word-break: break-word; }
.reason { white-space: pre-wrap; color: #8c2f25; }
code {
  font-family: Consolas, 'Cascadia Mono', monospace; font-size: 12.5px;
  background: #f5f7f9; border: 1px solid #e5e9ee; border-radius: 4px; padding: 1px 5px;
  word-break: break-all;
}
details { margin-top: 6px; }
summary { cursor: pointer; color: var(--muted); font-size: 12px; user-select: none; }
summary:hover { color: var(--accent); }
pre {
  margin: 6px 0 0; padding: 8px 10px; background: #f7f8fa; border: 1px solid var(--border);
  border-radius: 6px; font: 12px/1.55 Consolas, 'Cascadia Mono', monospace;
  white-space: pre-wrap; word-break: break-word; color: #42505e; max-height: 240px; overflow: auto;
}
footer { color: var(--muted); font-size: 12px; text-align: center; margin-top: 22px; }
@media print {
  body { background: #fff; padding: 0; }
  .card, .stat { box-shadow: none; }
  details { display: none; }
}
";
    }
}
