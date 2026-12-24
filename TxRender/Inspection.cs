using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TxTools.Agent.Core;

namespace TxTools.TxRender
{
    internal sealed class InspectContactsTool : TxAgentToolBase
    {
        public override string Name => "txrender_contacts";
        public override string Description => "读取已打开的 TxRender 当前采样帧和上次报告状态。按命中面数排序，offset 从 0 起，每页 20 对。pair 为 1 起的几何体对序号，查询单对返回两侧全部局部三角面号。接触包括共面，不代表穿透深度。";
        public override JObject InputSchema => JObject.Parse(@"{'type':'object','properties':{'frame':{'type':'integer','minimum':1},'offset':{'type':'integer','minimum':0},'pair':{'type':'integer','minimum':1}}}");
        public override string Execute(JObject input) => RenderPanel.AgentRequest(input, false);
    }

    internal sealed class ExportInspectionTool : TxAgentToolBase
    {
        public override string Name => "export_txrender_report";
        public override bool IsReadOnly => false;
        public override string Description => "冻结 TxRender 显示帧并异步导出含选中几何体对、局部和隔离图的本地 HTML 干涉报告。pair 从 1 起，默认首对。可指定 txrender_contacts 返回的 frame 防止误用新帧。通过 txrender_contacts 查看完成状态，不暂停 PS。";
        public override JObject InputSchema => JObject.Parse(@"{'type':'object','properties':{'pair':{'type':'integer','minimum':1},'frame':{'type':'integer','minimum':1}}}");
        public override string Execute(JObject input) => RenderPanel.AgentRequest(input, true);
    }

    internal sealed partial class RenderPanel
    {
        private sealed class Snapshot
        {
            internal string Json;
            internal SurfaceMesh.ContactScope Scope;
            internal int Number, Count;
            internal DateTime Sampled;
            internal double? Seconds;
            internal bool Estimated;
            internal SurfaceMesh.ContactPair[] Pairs;
        }

        private Snapshot current;
        private static int sequence;
        private string exportStatus = "idle", exportPath, exportError;
        private int exportPair, exportFrame;
        private int request;
        private DateTime deadline;
        private bool Pending => exportStatus == "pending";

        private void ClearInspection()
        {
            current = null;
            exportStatus = "idle";
            exportFrame = 0;
            exportPath = exportError = null;
        }

        internal static string AgentRequest(JObject input, bool export)
        {
            return PsContext.Current.Run<string>(() => {
                try
                {
                    var panel = Current;
                    if (panel == null || panel.IsDisposed || panel.current == null)
                        return "Error: 请先打开 TxRender 渲染器，读取资源并等待首帧。";
                    panel.scene.CheckDocument();
                    if (panel.current.Scope != panel.scope) return "Error: 正在切换干涉集，请等待重新计算。";
                    int pair = input?["pair"]?.Value<int>() ?? (export ? 1 : 0);
                    if (export)
                    {
                        int frame = input?["frame"]?.Value<int>() ?? panel.current.Number;
                        panel.StartExport(frame, pair - 1);
                        return JsonConvert.SerializeObject(new { status = "pending", frame, pair,
                            next = "txrender_contacts" });
                    }
                    if (input?["frame"] != null && input["frame"].Value<int>() != panel.current.Number)
                        return "Error: 帧已变化，请重新查询最新列表。";
                    return panel.Query(pair, input?["offset"]?.Value<int>() ?? 0);
                }
                catch (Exception ex) { return "Error: " + ex.Message; }
            });
        }

        private string Query(int number, int offset)
        {
            var pairs = current.Pairs;
            if (number < 0 || number > pairs.Length || offset < 0) throw new ArgumentException("几何体对序号或偏移超出范围。");
            int start = number == 0 ? offset : number - 1;
            var rows = pairs.Skip(start).Take(number == 0 ? 20 : 1).Select((p,i) => new {
                pair = start+i+1, first = Describe(p, p.First, number != 0), second = Describe(p, p.Second, number != 0),
                triangle_pairs = p.Intersections, world_bounds_mm = number == 0 ? null : HitBounds(p)
            });
            return JsonConvert.SerializeObject(new {
                frame = current.Number, sampled_local = current.Sampled, paused, resources = scene.Names,
                simulation_seconds = current.Seconds, interpolated = current.Estimated,
                collision_set = current.Scope.Label, hidden_bodies = current.Scope.HiddenCount,
                skipped = scene.Skipped, contact_faces = current.Count, pair_count = pairs.Length, pairs = rows,
                report = new { status = exportStatus, frame = exportFrame, pair = exportFrame == 0 ? 0 : exportPair+1,
                    path = exportPath, error = exportError },
                scope = "当前网格表面相交或接触，含共面，不测穿透深度"
            });
        }

        private double[][] HitBounds(SurfaceMesh.ContactPair pair)
        {
            var box = System.Windows.Media.Media3D.Rect3D.Empty;
            foreach (int index in new[] { pair.First, pair.Second })
            {
                var mesh = scene.Meshes[index];
                foreach (int face in pair.Faces)
                {
                    int local = face - mesh.FirstFace;
                    if (local < 0 || local >= mesh.Count) continue;
                    for (int v = local*3; v < local*3+3; v++)
                        box.Union(displayed[index].Transform(mesh.Points[mesh.Indices[v]]));
                }
            }
            return new[] { new[] {box.X, box.Y, box.Z}, new[] {box.X+box.SizeX, box.Y+box.SizeY, box.Z+box.SizeZ} };
        }

        private object Describe(SurfaceMesh.ContactPair pair, int index, bool detailed)
        {
            var m = scene.Metadata[index];
            var faces = pair.Faces.Where(f => f >= m.first && f < m.first + m.count).Select(f => f - m.first + 1);
            return new { resource = scene.Names[m.group], m.name, m.id, count = faces.Count(), faces = detailed ? faces.OrderBy(f => f).ToArray() : null };
        }

        private void StartExport(int frame, int index)
        {
            if (production!=null) throw new InvalidOperationException("请等待当前输出完成。");
            scene.CheckDocument();
            if (Pending) throw new InvalidOperationException("当前报告仍在导出。");
            if (current?.Scope != scope) throw new InvalidOperationException("正在切换干涉集。");
            if (current == null || current.Number != frame) throw new InvalidOperationException("显示帧已更新，请暂停同步后重试。");
            if (index < 0 || index >= current.Pairs.Length) throw new InvalidOperationException("当前帧没有对应的接触几何体对。");
            exportFrame = frame;
            exportPair = index;
            request++;
            paused = true;
            exportPath = exportError = null;
            exportStatus = "pending";
            deadline = DateTime.UtcNow.AddSeconds(45);
            Send(new { type = "pause", paused });
            Send(new { type = "capture", frame, index, request });
        }

        private void ExportFailed(string error)
        {
            exportStatus = "failed";
            exportError = error;
            Send(new { type = "notice", text = error });
        }

        private bool HandleInspection(string message)
        {
            if (message == "stop") return false;
            if (message.StartsWith("zoom:", StringComparison.Ordinal))
            {
                try
                {
                    var args = message.Split(':');
                    int index = int.Parse(args[2]);
                    if (current == null || int.Parse(args[1]) != current.Number || index < 0 || index >= current.Pairs.Length)
                        throw new InvalidOperationException("已切换采样帧，请重新定位。");
                    scene.ZoomPair(current.Pairs[index]);
                }
                catch (Exception ex) { Send(new { type = "notice", text = ex.Message }); }
                return true;
            }
            if (message == "orientation")
            {
                var c = PsViewerHelper.GetCurrentCamera(PsViewerHelper.GetViewer());
                if (c == null) Send(new { type = "notice", text = "当前 PS 相机不可用。" });
                else
                {
                    var p = c.Position; var t = c.ReferencePoint; var u = c.UpVector;
                    Send(new { type = "orientation", direction = new[] { p.X-t.X,p.Y-t.Y,p.Z-t.Z }, up = new[] {u.X,u.Y,u.Z} });
                }
                return true;
            }
            if (message.StartsWith("export:", StringComparison.Ordinal))
            {
                try
                {
                    var args = message.Split(':');
                    StartExport(int.Parse(args[1]), int.Parse(args[2]));
                }
                catch (Exception ex) { Send(new { type = "notice", text = ex.Message }); }
                return true;
            }
            if (message.StartsWith("images:", StringComparison.Ordinal))
            {
                if (!Pending || current == null) return true;
                try
                {
                    var data = JObject.Parse(message.Substring(7));
                    if ((int)data["request"] != request || (int)data["frame"] != current.Number || (int)data["index"] != exportPair) return true;
                    if (data["error"] != null) throw new InvalidOperationException((string)data["error"]);
                    scene.CheckDocument();
                    var images = data["images"].Values<string>().ToArray();
                    var html = InspectionReport.Build(scene.Names, scene.Metadata.ToArray(), scene.Skipped,
                        current.Pairs, current.Count, current.Sampled, current.Number, exportPair, images, current.Scope,
                        current.Seconds, current.Estimated);
                    var filename = "TxRender_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N").Substring(0,6) + ".html";
                    string path = Path.Combine(DocxExportTool.GetExportDir(), filename);
                    using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(file, new UTF8Encoding(false))) writer.Write(html);
                    exportPath = path;
                    exportStatus = "completed";
                    Send(new { type = "notice", text = "已导出 " + path });
                }
                catch (Exception ex) { ExportFailed(ex.Message); }
                return true;
            }
            if (Pending && (message == "pause" || message == "load"))
            {
                Send(new { type = "notice", text = "等待当前报告导出完成…" });
                return true;
            }
            return false;
        }
    }

    internal static class InspectionReport
    {
        internal static string Build(string[] names, PsScene.Body[] bodies, int skipped,
            SurfaceMesh.ContactPair[] pairs, int count, DateTime sampled, int frame, int focus, string[] images,
            SurfaceMesh.ContactScope scope, double? seconds = null, bool estimated = false)
        {
            if (images.Length != 3) throw new InvalidDataException("缺少报告截图。");
            string H(string value) => WebUtility.HtmlEncode(value);
            var html = new StringBuilder(@"<!doctype html><html lang='zh-CN'><meta charset='utf-8'>
<meta name='viewport' content='width=device-width'><title>TxRender · 干涉检查</title>
<style>body{max-width:1060px;margin:30px auto;padding:0 20px;font:15px/1.6 'Microsoft YaHei',sans-serif;color:#172e41}
h1{border-bottom:3px solid #168879;padding-bottom:12px}p{color:#41586a}h2{font-size:18px}
img{width:100%;display:block}figure{margin:0 0 20px;break-inside:avoid}figcaption{padding:6px 0}
table{border-collapse:collapse;width:100%;font-size:13px}td,th{border:1px solid #ccd8df;padding:6px;text-align:left;overflow-wrap:anywhere}
tr{break-inside:avoid}th{background:#eaf1f6}small{display:block;color:#475d6f}b{color:#b53722}
@media print{body{margin:0}figure{max-width:78%;margin:auto}}</style><body>");
            html.Append("<h1>TxRender · 干涉检查</h1><h2>").Append(H(string.Join("、", names)))
                .Append("</h2><p>干涉集 · ").Append(H(scope.Label)).Append(" · 排除隐藏几何体 ").Append(scope.HiddenCount)
                .Append(" 个</p><p>").Append(estimated ? "插值接触帧" : "PS 采样帧").Append(" · 仿真时间 ")
                .Append(seconds.HasValue ? seconds.Value.ToString("F6")+" s" : "不可用")
                .Append(" · 本地采集时间 ").Append(sampled.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(" · 帧 ").Append(frame)
                .Append(" · ").Append(pairs.Length).Append(" 对几何体 · ").Append(count).Append(" 个去重命中面 · 跳过 ")
                .Append(skipped).Append(" 个无面对象</p><p>红色表示当前网格相交或接触，含共面。结果仅对应本帧，未计算穿透深度或安全间隙。插值帧按相邻采样位姿推算。</p>");
            var labels = new[] { "几何体 · 第 " + (focus+1) + " 对", "局部 · 第 " + (focus+1) + " 对", "隔离 · 第 " + (focus+1) + " 对命中面" };
            for (int i=0;i<images.Length;i++)
            {
                string image = images[i];
                if (string.IsNullOrEmpty(image) || image.Length > 12000000 || !image.StartsWith("iVBORw0KGgo",StringComparison.Ordinal))
                    throw new InvalidDataException("无效的 PNG 截图。");
                html.Append("<figure><figcaption>").Append(labels[i]).Append("</figcaption><img alt='").Append(labels[i])
                    .Append("' src='data:image/png;base64,").Append(Convert.ToBase64String(Convert.FromBase64String(image))).Append("'></figure>");
            }
            html.Append("<h2>几何体对与局部面号</h2><table><thead><tr><th>序号</th><th>资源 A</th><th>资源 B</th><th>相交三角面对数</th></tr></thead><tbody>");
            for (int i=0;i<pairs.Length;i++)
            {
                var pair = pairs[i];
                html.Append("<tr><td>").Append(i==focus ? "<b>★</b>" : "").Append(i+1).Append("</td>");
                foreach (var m in new[] {bodies[pair.First], bodies[pair.Second]})
                {
                    var ids = pair.Faces.Where(f => f >= m.first && f < m.first+m.count).Select(f => f-m.first+1).OrderBy(f=>f).ToArray();
                    html.Append("<td>").Append(H(names[m.group])).Append(" / ").Append(H(m.name)).Append("<small>PS ID ").Append(H(m.id)).Append(" · ").Append(ids.Length)
                        .Append(" 面</small><details><summary>局部面号</summary>").Append(string.Join(", ",ids)).Append("</details></td>");
                }
                html.Append("<td>").Append(pair.Intersections).Append("</td></tr>");
            }
            return html.Append("</tbody></table></body></html>").ToString();
        }
    }
}
