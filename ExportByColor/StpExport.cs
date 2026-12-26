using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Tecnomatix.Engineering;
using TxTools.Agent.Core;
using IonicCulture = System.Globalization.CultureInfo;

namespace TxTools.ExportByColor
{
    public partial class ExportByColorService
    {
        // Two stages on the worker thread: (1) every resource is collected one by one
        // on the PS UI thread into a detached triangle snapshot, (2) the snapshots are
        // prepared in parallel across parts up to the runtime logical processor count,
        // then encoded by the native line-face STEP encoder (parts or shells parallel).
        internal void RunStpExportAsync(List<ITxObject> picked, string outputFile, bool allVisible,
            TxTransformation originLocation, Action<string> onLog,
            Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete,
            CancellationToken cancellation, bool keepInferredCaps = true, bool allowUnsupportedCaps = false)
        {
            if (string.IsNullOrWhiteSpace(outputFile)) throw new ArgumentException("未指定 STP 输出文件");
            outputFile = Path.GetFullPath(outputFile);
            var scene = OnPs(() => new ExportScene());
            TxTransformation originInverse = originLocation == null ? null : new TxTransformation(originLocation).Inverse;
            Task.Run(() =>
            {
                var progress = new ExportProgressState(0);
                string workDir = null;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    workDir = TxToolsTemp.SessionDirectory("ExportByColor", "STP");
                    progress.StartTrace("PS 三角面 → STP", allVisible, false, onLog);
                    progress.Trace("读取设备和目录");
                    SafeLog(onLog, "[STP] 输出单位=mm，STEP AP214；按线面几何直出实体（平面/圆柱/倒角圆锥）。");
                    var resources = OnPs(() => SnapshotPsResources(scene, picked, allVisible, "STP", false,
                        onLog, cancellation, false, null, false));
                    progress.Total = resources.Count;
                    if (resources.Count == 0) throw new InvalidOperationException("没有可转换为 STP 的资源");

                    // Stage 1 — PS collection, strictly in resource order on the UI thread.
                    var collectedParts = new List<CollectedStpPart>(resources.Count);
                    var nativeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < resources.Count; ++i)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        SceneResource resource = resources[i];
                        progress.Report(onProgress, "STP 线面采集", resource.Data.Name);
                        try
                        {
                            var collected = OnPs(() => CollectDeviceGroups(null, null, onLog, true,
                                originInverseOverride: originInverse, cancellation: cancellation,
                                snapshot: resource.Data, scene: scene, deviceKey: resource.Key));
                            if (collected == null || collected.Count == 0)
                                throw new InvalidDataException("未采集到可用的三角网格");
                            var combined = new DeviceData { Name = resource.Data.Name };
                            foreach (DeviceData piece in collected)
                                if (piece != null && piece.Colors != null) combined.Colors.AddRange(piece.Colors);
                            collectedParts.Add(new CollectedStpPart
                            {
                                Resource = resource,
                                DisplayName = UniqueStpPartName(resource.Data.Name, nativeNames),
                                Colors = combined.Colors
                            });
                        }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                        catch (SceneChangedException) { throw; }
                        catch (AppearanceGeometrySource.RestoreException) { throw; }
                        catch (Exception ex)
                        {
                            throw new InvalidDataException("资源 " + resource.Data.Name + "：" + ex.Message, ex);
                        }
                    }
                    OnPs(scene.Ensure);

                    // Stage 2 — CPU-only preparation in parallel across parts. The runtime
                    // logical processor count is shared between part workers and the shape
                    // workers inside cylinder reconstruction, so parts never nest without a
                    // budget; a lone part keeps the existing automatic shape parallelism.
                    int processors = Math.Max(1, Environment.ProcessorCount);
                    int partWorkers = Math.Min(processors, Math.Max(1, collectedParts.Count));
                    int shapeWorkers = partWorkers > 1 ? Math.Max(1, processors / partWorkers) : 0;
                    var nativeParts = new StepLineFacePart[collectedParts.Count];
                    var partErrors = new Exception[collectedParts.Count];
                    object logGate = new object();
                    Action<string> prepareLog = onLog == null ? null : (Action<string>)(message =>
                    {
                        lock (logGate) onLog(message);
                    });
                    Action<int> preparePart = slot =>
                    {
                        CollectedStpPart item = collectedParts[slot];
                        try
                        {
                            nativeParts[slot] = StepLineFaceExport.Prepare(item.Resource.Key, item.DisplayName,
                                item.Colors, true, prepareLog, cancellation, shapeWorkers);
                        }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            partErrors[slot] = ex;
                        }
                        finally
                        {
                            item.Colors = null;
                        }
                    };
                    if (partWorkers > 1 && collectedParts.Count > 1)
                    {
                        var order = new List<int>(collectedParts.Count);
                        for (int i = 0; i < collectedParts.Count; i++) order.Add(i);
                        order.Sort((a, b) => TriangleEstimate(collectedParts[b]).CompareTo(TriangleEstimate(collectedParts[a])));
                        Parallel.For(0, order.Count, new ParallelOptions
                        {
                            MaxDegreeOfParallelism = partWorkers,
                            CancellationToken = cancellation
                        }, slot =>
                        {
                            int index = order[slot];
                            progress.Report(onProgress, "STP 线面重建", collectedParts[index].DisplayName);
                            preparePart(index);
                            Interlocked.Increment(ref progress.Collected);
                            progress.Report(onProgress, "STP 线面重建", collectedParts[index].DisplayName);
                        });
                    }
                    else
                    {
                        for (int i = 0; i < collectedParts.Count; i++)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            progress.Report(onProgress, "STP 线面重建", collectedParts[i].DisplayName);
                            preparePart(i);
                            progress.Collected++;
                            progress.Report(onProgress, "STP 线面重建", collectedParts[i].DisplayName);
                        }
                    }
                    for (int i = 0; i < collectedParts.Count; i++)
                    {
                        Exception error = partErrors[i];
                        if (error == null) continue;
                        if (error is OperationCanceledException && cancellation.IsCancellationRequested)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                        if (error is SceneChangedException || error is AppearanceGeometrySource.RestoreException)
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                        throw new InvalidDataException("资源 " + collectedParts[i].Resource.Data.Name + "：" + error.Message, error);
                    }
                    progress.Trace("STP 后台编码");
                    progress.Report(onProgress, "STP 生成实体", null);
                    string nativeFile = Path.Combine(workDir, "native.stp");
                    var options = new StepLineFaceOptions { KeepInferredCaps = keepInferredCaps, AllowUnsupportedCaps = allowUnsupportedCaps };
                    StepLineFaceResult encoded = StepLineFaceEncoder.Write(nativeParts, nativeFile, options, onLog, cancellation);
                    PublishStpFile(nativeFile, outputFile);
                    progress.Completed = progress.Total;
                    progress.Report(onProgress, "STP 写包完成", null);
                    SafeLog(onLog, "[STP 线面] " + encoded.Summary + " → " + outputFile);
                    SafeComplete(onComplete, true, encoded.Summary + " 已写入 " + outputFile);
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

        private sealed class CollectedStpPart
        {
            internal SceneResource Resource;
            internal string DisplayName;
            internal List<ColorGroup> Colors;
        }

        private static long TriangleEstimate(CollectedStpPart part)
        {
            long triangles = 0;
            if (part.Colors != null)
                foreach (ColorGroup group in part.Colors)
                    if (group != null && group.Tris != null) triangles += group.Tris.Count;
            return triangles;
        }

        private static string UniqueStpPartName(string name, HashSet<string> used)
        {
            string stem = string.IsNullOrWhiteSpace(name) ? "Resource" : name.Trim();
            string candidate = stem;
            for (int suffix = 2; !used.Add(candidate); ++suffix)
                candidate = stem + "_" + suffix.ToString(IonicCulture.InvariantCulture);
            return candidate;
        }

        private static void PublishStpFile(string source, string destination)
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
