using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.Agent.Core;
using IonicCulture = System.Globalization.CultureInfo;

namespace TxTools.ExportByColor
{
    internal static class MeshStepRuntime
    {
        internal static string ResolveRoot()
        {
            string overridden = Environment.GetEnvironmentVariable("TXTOOLS_MESHSTEP_ROOT");
            if (!string.IsNullOrWhiteSpace(overridden))
            {
                string path = Path.GetFullPath(overridden.Trim());
                if (IsComplete(path)) return path;
                throw new DirectoryNotFoundException("TXTOOLS_MESHSTEP_ROOT 指向的 STP 运行时不完整：" + path);
            }
            string root = Path.Combine(Path.GetDirectoryName(typeof(MeshStepRuntime).Assembly.Location), "MeshToStep");
            if (!IsComplete(root))
                throw new DirectoryNotFoundException("STP 转换组件缺失，请完整部署 MeshToStep 目录（Python、stl2step 与校验组件）：" + root);
            return root;
        }

        private static bool IsComplete(string root)
        {
            return File.Exists(Path.Combine(root, "ps_mesh_to_stp.py")) &&
                File.Exists(Path.Combine(root, "backend.lock.json")) &&
                File.Exists(Path.Combine(root, "python", "python.exe")) &&
                File.Exists(Path.Combine(root, "tools", "validate_step.py")) &&
                File.Exists(Path.Combine(root, "meshstep", "pipeline.py"));
        }
    }

    internal sealed class MeshStepSnapshot
    {
        internal string File;
        internal int Vertices;
        internal int Triangles;
    }

    internal static class MeshStepSnapshotWriter
    {
        // PS primitives do not guarantee edge-consistent winding. Treat the whole
        // resource as one weld/orientation domain so shared edges crossing PS surface
        // boundaries get consistent winding for the solid audit.
        internal static MeshStepSnapshot Write(string path, string objectId, DeviceData data,
            Action<string> log, CancellationToken cancellation)
        {
            if (data == null || data.Colors == null) throw new InvalidDataException("资源没有可用的三角面快照");
            var vertices = new List<float[]>();
            var faces = new List<CgrWriter.Face>();
            var maps = new Dictionary<int, Dictionary<Tuple<float, float, float>, int>>();
            foreach (ColorGroup group in data.Colors)
            {
                if (group == null) continue;
                Dictionary<Tuple<float, float, float>, int> map;
                if (!maps.TryGetValue(group.Surface, out map))
                    maps.Add(group.Surface, map = new Dictionary<Tuple<float, float, float>, int>());
                foreach (float[] triangle in group.Tris)
                {
                    if ((faces.Count & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (triangle == null || triangle.Length != 9)
                        throw new InvalidDataException("STP 三角面数据必须为 9 个坐标值");
                    var ids = new int[3];
                    for (int k = 0; k < 3; ++k)
                    {
                        float x = triangle[3 * k], y = triangle[3 * k + 1], z = triangle[3 * k + 2];
                        if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y) ||
                            float.IsNaN(z) || float.IsInfinity(z))
                            throw new InvalidDataException("STP 三角网格含非有限坐标");
                        var key = Tuple.Create(x, y, z);
                        int id;
                        if (!map.TryGetValue(key, out id))
                        {
                            id = vertices.Count;
                            map.Add(key, id);
                            vertices.Add(new[] { x, y, z });
                        }
                        ids[k] = id;
                    }
                    faces.Add(new CgrWriter.Face
                    {
                        Idx = ids, Surface = 0, R = group.R, G = group.G, B = group.B,
                        Opacity = group.Opacity
                    });
                }
            }
            if (faces.Count == 0) throw new InvalidDataException("资源没有有效三角面");
            int originalTriangles = faces.Count;
            CgrWriter.PreparePsReconstructionMesh(ref vertices, ref faces, null, false, cancellation);
            if (faces.Count == 0) throw new InvalidDataException("资源没有非退化三角面");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536))
            {
                writer.Write("{\"schema\":\"cgr.mesh.v1\",\"objectId\":");
                writer.Write(JsonConvert.ToString(objectId));
                writer.Write(",\"unit\":\"mm\",\"vertices\":[");
                for (int i = 0; i < vertices.Count; ++i)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (i != 0) writer.Write(',');
                    float[] point = vertices[i];
                    writer.Write('[');
                    writer.Write(point[0].ToString("R", IonicCulture.InvariantCulture));
                    writer.Write(',');
                    writer.Write(point[1].ToString("R", IonicCulture.InvariantCulture));
                    writer.Write(',');
                    writer.Write(point[2].ToString("R", IonicCulture.InvariantCulture));
                    writer.Write(']');
                }
                writer.Write("],\"triangles\":[");
                for (int i = 0; i < faces.Count; ++i)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (i != 0) writer.Write(',');
                    int[] ids = faces[i].Idx;
                    writer.Write('[');
                    writer.Write(ids[0].ToString(IonicCulture.InvariantCulture));
                    writer.Write(',');
                    writer.Write(ids[1].ToString(IonicCulture.InvariantCulture));
                    writer.Write(',');
                    writer.Write(ids[2].ToString(IonicCulture.InvariantCulture));
                    writer.Write(']');
                }
                writer.Write("]}\n");
            }
            if (originalTriangles != faces.Count)
                DetailLog(log, "[STP] " + data.Name + "：排除 " + (originalTriangles - faces.Count) + " 个零面积三角面");
            return new MeshStepSnapshot { File = path, Vertices = vertices.Count, Triangles = faces.Count };
        }

        private static void DetailLog(Action<string> log, string message)
        {
            if (Environment.GetEnvironmentVariable("TXTOOLS_EXPORT_VERBOSE") == "1") SafeLog(log, message);
        }

        private static void SafeLog(Action<string> log, string message)
        {
            if (log == null) return;
            try { log(message); } catch { }
        }
    }

    public partial class ExportByColorService
    {
        private sealed class MeshStepManifestSource
        {
            public string id;
            public string name;
            public string file;
        }

        // PS geometry collection stays on its UI thread. Every converted mesh is a
        // detached PS snapshot written in millimetres; the existing meshstep runtime
        // partitions, recognizes, validates and publishes independent solid bodies.
        internal void RunMeshToStepAsync(List<ITxObject> picked, string outputFile, bool allVisible,
            bool facetedFallback, TxTransformation originLocation, Action<string> onLog,
            Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete,
            CancellationToken cancellation)
        {
            if (string.IsNullOrWhiteSpace(outputFile)) throw new ArgumentException("未指定 STP 输出文件");
            outputFile = Path.GetFullPath(outputFile);
            var scene = OnPs(() => new ExportScene());
            TxTransformation originInverse = originLocation == null ? null : new TxTransformation(originLocation).Inverse;
            Task.Run(() =>
            {
                var progress = new ExportProgressState(0);
                int snapshotFailures = 0;
                string workDir = null;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    string runtime = MeshStepRuntime.ResolveRoot();
                    workDir = TxToolsTemp.SessionDirectory("ExportByColor", "STP");
                    string meshes = Path.Combine(workDir, "meshes");
                    Directory.CreateDirectory(meshes);
                    progress.StartTrace("PS 三角面 → STP", allVisible, false, onLog);
                    progress.Trace("读取设备和目录");
                    SafeLog(onLog, "[STP] 输出单位=mm，STEP AP214；解析重建使用 TrueForm，采样偏差门槛 0.02 mm。");
                    var resources = OnPs(() => SnapshotPsResources(scene, picked, allVisible, "STP", false,
                        onLog, cancellation, false, null, false));
                    progress.Total = resources.Count;
                    var manifest = new List<MeshStepManifestSource>();
                    var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int index = 0; index < resources.Count; ++index)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        SceneResource resource = resources[index];
                        progress.Report(onProgress, "STP 采集三角面", resource.Data.Name);
                        try
                        {
                            var collected = OnPs(() => CollectDeviceGroups(null, null, onLog, true,
                                originInverseOverride: originInverse, cancellation: cancellation,
                                snapshot: resource.Data, scene: scene, deviceKey: resource.Key));
                            if (collected == null || collected.Count == 0)
                                throw new InvalidDataException("未采集到可用的三角网格");
                            var combined = new DeviceData { Name = resource.Data.Name };
                            foreach (DeviceData part in collected)
                                if (part != null && part.Colors != null) combined.Colors.AddRange(part.Colors);
                            long triangles = 0;
                            foreach (ColorGroup group in combined.Colors) triangles += group.Tris.Count;
                            string snapshotPath = Path.Combine(meshes, index.ToString("D4", IonicCulture.InvariantCulture) + ".mesh.json");
                            MeshStepSnapshot snapshot = MeshStepSnapshotWriter.Write(snapshotPath, resource.Key,
                                combined, onLog, cancellation);
                            string displayName = UniqueMeshStepName(resource.Data.Name, usedNames);
                            manifest.Add(new MeshStepManifestSource { id = resource.Key, name = displayName, file = snapshot.File });
                            SafeLog(onLog, "[STP 采集] " + resource.Data.Name + "：" + triangles + " 个输入三角面，" +
                                snapshot.Vertices + " 个顶点；预处理后 " + snapshot.Triangles + " 个三角面");
                            progress.Collected++;
                        }
                        catch (SceneChangedException) { throw; }
                        catch (AppearanceGeometrySource.RestoreException) { throw; }
                        catch (Exception ex) when (!cancellation.IsCancellationRequested)
                        {
                            snapshotFailures++;
                            progress.Collected++;
                            progress.Failed++;
                            SafeLog(onLog, "[STP 采集失败] " + resource.Data.Name + "：" + ex.Message);
                        }
                        progress.Report(onProgress, "STP 采集三角面", resource.Data.Name);
                    }
                    OnPs(scene.Ensure);
                    if (manifest.Count == 0)
                        throw new InvalidOperationException(snapshotFailures == 0 ? "没有可转换为 STP 的资源" : "所有资源均未采集到可用的 STP 三角网格");
                    progress.Trace("STP 后台重建");
                    progress.Report(onProgress, "STP 后台重建与校验", null);

                    string manifestPath = Path.Combine(workDir, "request.json");
                    string summaryPath = Path.Combine(workDir, "summary.json");
                    string jobResult = Path.Combine(workDir, "result.stp");
                    var request = new
                    {
                        schema = "txtools.meshstep.ps.v1",
                        workDirectory = workDir,
                        assemblyName = Path.GetFileNameWithoutExtension(outputFile),
                        objects = manifest,
                        mode = "trueform",
                        facetedFallback,
                        toleranceMm = 0.02,
                        samples = 4096,
                        timeoutSeconds = 180,
                        noAssembly = snapshotFailures != 0,
                    };
                    File.WriteAllText(manifestPath, JsonConvert.SerializeObject(request, Formatting.Indented),
                        new UTF8Encoding(false));
                    string stdoutLog = Path.Combine(workDir, "python.log");
                    int exitCode = JtProcessRunner.Run(
                        Path.Combine(runtime, "python", "python.exe"),
                        "-B " + JtProcessRunner.Quote(Path.Combine(runtime, "ps_mesh_to_stp.py")) + " " +
                            JtProcessRunner.Quote(manifestPath),
                        stdoutLog, 12 * 60 * 60 * 1000, true, null, cancellation,
                        line => ReportMeshStepProgress(line, progress, onProgress));
                    cancellation.ThrowIfCancellationRequested();

                    JObject summary = File.Exists(summaryPath)
                        ? JObject.Parse(File.ReadAllText(summaryPath, Encoding.UTF8)) : null;
                    bool pythonAccepted = exitCode == 0 && summary != null && summary.Value<bool?>("accepted") == true;
                    int acceptedBodies = summary == null ? 0 : (summary.Value<int?>("acceptedBodies") ?? 0);
                    int rejectedResources = 0;
                    if (summary != null && summary["resources"] is JArray)
                        foreach (JToken resource in (JArray)summary["resources"])
                            if (resource.Value<bool?>("accepted") != true) rejectedResources++;
                    progress.Failed = snapshotFailures + rejectedResources;
                    progress.Completed = Math.Max(progress.Completed, progress.Total);
                    progress.Collected = progress.Total;

                    if (pythonAccepted && snapshotFailures == 0 && File.Exists(jobResult))
                    {
                        string outputDirectory = Path.GetDirectoryName(outputFile);
                        if (!string.IsNullOrEmpty(outputDirectory)) Directory.CreateDirectory(outputDirectory);
                        string reportPath = outputFile + ".report.json";
                        try
                        {
                            if (File.Exists(summaryPath)) File.Copy(summaryPath, reportPath, true);
                        }
                        catch (Exception reportError)
                        {
                            SafeLog(onLog, "[STP 报告] 无法写入伴随报告，保留工作目录报告：" + reportError.Message);
                            reportPath = summaryPath;
                        }
                        PublishMeshStep(jobResult, outputFile);
                        progress.Report(onProgress, "STP 写包完成", null);
                        SafeComplete(onComplete, true, acceptedBodies + " 个封闭实体已写入 " + outputFile +
                            "；质量报告: " + reportPath);
                        return;
                    }
                    string detail = FirstMeshStepProblem(summary, snapshotFailures);
                    progress.Report(onProgress, "STP 未通过检查", null);
                    SafeComplete(onComplete, false, "STP 重建未通过：" + detail + "；详细报告: " +
                        (File.Exists(summaryPath) ? summaryPath : stdoutLog));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    progress.Trace("已取消");
                    SafeComplete(onComplete, false, "导出已取消");
                }
                catch (Exception ex)
                {
                    progress.Trace("导出中止", ex.GetType().Name);
                    SafeLog(onLog, "[STP 详细错误] " + ex);
                    SafeComplete(onComplete, false, ex.Message + (workDir == null ? "" : "；STP 工作目录: " + workDir));
                }
            });
        }

        private static string UniqueMeshStepName(string name, HashSet<string> used)
        {
            string stem = string.IsNullOrWhiteSpace(name) ? "Resource" : name.Trim();
            string candidate = stem;
            for (int suffix = 2; !used.Add(candidate); ++suffix)
                candidate = stem + "_" + suffix.ToString(IonicCulture.InvariantCulture);
            return candidate;
        }

        private static void ReportMeshStepProgress(string line, ExportProgressState progress,
            Action<ExportProgressInfo> onProgress)
        {
            const string marker = "MESHSTEP_PROGRESS ";
            if (!line.StartsWith(marker, StringComparison.Ordinal)) return;
            try
            {
                JObject value = JObject.Parse(line.Substring(marker.Length));
                string evt = (string)value["event"];
                string name = (string)value["name"];
                if (evt == "resource-done")
                {
                    int completed = value.Value<int?>("completed") ?? progress.Completed;
                    progress.Completed = Math.Min(progress.Total, Math.Max(progress.Completed, completed));
                }
                string stage;
                switch (evt)
                {
                    case "start": stage = "STP 读取资源"; break;
                    case "resource-start": stage = "STP 分件与拓扑前检"; break;
                    case "attempt":
                        stage = string.Equals((string)value["mode"], "verbatim", StringComparison.Ordinal)
                            ? "STP 折面重建与回读" : "STP 解析重建与回读"; break;
                    case "body-accepted": stage = "STP 实体通过校验"; break;
                    case "body-rejected": case "body-attempt-failed":
                        stage = "STP 分件未通过"; break;
                    case "assembly-start": stage = "STP 装配与回读"; break;
                    case "assembly-done": stage = "STP 装配回读完成"; break;
                    case "resource-done": stage = "STP 资源完成"; break;
                    case "resource-rejected": stage = "STP 资源未通过"; break;
                    case "done": stage = "STP 重建结束"; break;
                    default: stage = "STP 后台重建"; break;
                }
                progress.Report(onProgress, stage, name);
            }
            catch (JsonException) { /* Keep the worker contract resilient to diagnostic stdout. */ }
            catch (FormatException) { }
            catch (InvalidCastException) { }
        }

        private static string FirstMeshStepProblem(JObject summary, int snapshotFailures)
        {
            if (snapshotFailures != 0) return snapshotFailures + " 个资源在 PS 三角面快照阶段失败";
            if (summary == null) return "STP 工作进程未生成质量报告";
            var errors = summary["errors"] as JArray;
            if (errors != null && errors.Count != 0)
                return errors[0].Value<string>("message") ?? "STP 工作进程失败";
            if (summary["resources"] is JArray resources)
                foreach (JToken resource in resources)
                {
                    if (resource.Value<bool?>("accepted") == true) continue;
                    string name = resource.Value<string>("resourceName") ?? "资源";
                    if (resource["errors"] is JArray resourceErrors && resourceErrors.Count != 0)
                        return name + "：" + (resourceErrors[0].Value<string>("message") ?? "未通过检查");
                    if (resource["bodies"] is JArray bodies)
                        foreach (JToken body in bodies)
                            if (body.Value<bool?>("accepted") != true)
                                return name + "：" + (body.Value<string>("error") ?? "存在未通过检查的分件");
                    return name + "：未通过 STP 检查";
                }
            return "未满足 STP 实体或装配回读条件";
        }

        private static void PublishMeshStep(string source, string destination)
        {
            string directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string pending = destination + ".pending-" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(source, pending, true);
                if (File.Exists(destination)) File.Replace(pending, destination, null, true);
                else File.Move(pending, destination);
            }
            finally
            {
                try { if (File.Exists(pending)) File.Delete(pending); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
