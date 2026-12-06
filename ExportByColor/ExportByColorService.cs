using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using INFITF;
using ProductStructureTypeLib;
using Tecnomatix.Engineering;
using TxTools.Agent.Core;
using SysFile = System.IO.File;
using GeometryInstance = TxTools.ExportByColor.AppearanceGeometrySource.GeometryInstance;
using AppearanceReadScope = TxTools.ExportByColor.AppearanceGeometrySource.ReadScope;

namespace TxTools.ExportByColor
{
    public sealed class DeviceData
    {
        public string Name;
        public List<string> Path = new List<string>();   // PS 目录树路径(父级容器名,不含根)
        public List<ColorGroup> Colors = new List<ColorGroup>();
        internal List<string> PathKeys;
        internal List<(int Parent, string Name)> Hierarchy;
        internal int ProductIndex;
    }

    public sealed class ExportProgressInfo
    {
        public int Total;
        public int Collected;
        public int Completed;
        public int Failed;
        public string Stage;
        public string DeviceName;

        // Geometry collection determines the workload, while encoding/publishing
        // confirms it is usable.  Weight both phases so a full bar means done.
        public int Percent
        {
            get
            {
                if (Total <= 0) return 0;
                int scan = Math.Min(Total, Math.Max(0, Collected));
                int done = Math.Min(Total, Math.Max(0, Completed));
                return Math.Min(99, (scan * 65 + done * 35) / Total);
            }
        }
    }

    public class ExportByColorService
    {
        private readonly SynchronizationContext _psCtx;
        private INFITF.Application _catia;
        private ProductDocument _productDoc;                        // 导入目标文档（RunAsync 开头确定）

        public ExportByColorService(SynchronizationContext psCtx)
        {
            _psCtx = psCtx ?? new SynchronizationContext();
        }

        public void InvokeOnPs(Action action) { OnPs(action); }

        private void OnPs(Action action)
        {
            Exception ex = null;
            _psCtx.Send(delegate(object s)
            {
                try { action(); } catch (Exception e) { ex = e; }
            }, null);
            if (ex != null) throw ex;
        }

        private T OnPs<T>(Func<T> func)
        {
            T val = default(T); Exception ex = null;
            _psCtx.Send(delegate(object s)
            {
                try { val = func(); } catch (Exception e) { ex = e; }
            }, null);
            if (ex != null) throw ex;
            return val;
        }

        private T OnPsJt<T>(Func<T> func, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_psCtx.GetType().GetMethod("Post", new[] { typeof(SendOrPostCallback), typeof(object) }).DeclaringType == typeof(SynchronizationContext))
                throw new InvalidOperationException("JT 资源读取需要 PS 主线程上下文，请从 PS 导出命令启动");
            var completion = new TaskCompletionSource<T>(); int expired = 0;
            _psCtx.Post(s => {
                if (cancellation.IsCancellationRequested || Interlocked.CompareExchange(ref expired, 0, 0) != 0) return;
                try { completion.TrySetResult(func()); } catch (Exception ex) { completion.TrySetException(ex); }
            }, null);
            if (Task.WaitAny(new Task[] { completion.Task }, 120000, cancellation) < 0)
            {
                Interlocked.Exchange(ref expired, 1);
                throw new TimeoutException("PS 资源元数据读取超过 120 秒，请确认主界面未被对话框阻塞");
            }
            return completion.Task.GetAwaiter().GetResult();
        }

        // ── 枚举场景所有可见设备（保留可见性过滤）───────────────────────
        public List<ITxObject> EnumerateVisibleDevices(Action<string> onLog)
        {
            return OnPs(delegate()
            {
                var list = new List<ITxObject>();
                var doc = TxApplication.ActiveDocument;
                if (doc == null)
                {
                    SafeLog(onLog, "[PS] 无活动文档");
                    return list;
                }
                foreach (var rootName in new[] { "PhysicalRoot", "ResourceRoot", "ComponentRoot" })
                {
                    object root = null;
                    try { root = TryGetProp(doc, rootName); } catch { }
                    if (root == null) continue;
                    var rootObj = root as ITxObject;
                    foreach (var d in ExpandPicked(rootObj, onLog))
                        list.Add(d);
                }
                var visible = new List<ITxObject>();
                foreach (var d in list)
                    if (IsVisible(d)) visible.Add(d);
                SafeLog(onLog, "[PS] 场景资源(展开后) " + list.Count + " 个, 可见 " + visible.Count + " 个");
                return visible;
            });
        }

        private static object TryGetProp(object o, string name)
        {
            if (o == null) return null;
            var pi = o.GetType().GetProperty(name);
            return pi != null ? pi.GetValue(o, null) : null;
        }

        private static bool IsVisible(ITxObject o)
        {
            var d = o as ITxDisplayableObject;
            if (d == null) return true;
            try { return d.Visibility != TxDisplayableObjectVisibility.None; }
            catch { return true; }
        }

        private sealed class EncodedDevice
        {
            public DeviceData Device;
            public string ExportName;
            public string Path;
            public string SourcePath;
            public int[] CylinderCounts;
            public ThreeDXmlWriter.PartTicket PackagePart;
            public Cfv3EncodingStats Cfv3Stats;
            public Exception Error;
        }

        private sealed class ExportProgressState
        {
            internal int Total;
            internal int Collected;
            internal int Completed;
            internal int Failed;

            internal ExportProgressState(int total) { Total = total; }

            internal void Report(Action<ExportProgressInfo> callback, string stage, string deviceName)
            {
                if (callback == null) return;
                try
                {
                    callback(new ExportProgressInfo
                    {
                        Total = Total,
                        Collected = Collected,
                        Completed = Completed,
                        Failed = Failed,
                        Stage = stage,
                        DeviceName = deviceName
                    });
                }
                catch { }
            }
        }

        // PS reads stay on its synchronization context. Only detached mesh data reaches workers.
        // At most two devices are retained, including the device currently being collected.
        public void RunAsync(List<ITxObject> picked, string originName, string format, string outputRoot, bool mergeMeshes,
                             Action<string> onLog, Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete)
        {
            RunAsync(picked,originName,format,outputRoot,mergeMeshes,onLog,onProgress,onComplete,CgrBackend.Configured);
        }
        public void RunAsync(List<ITxObject> picked, string originName, string format, string outputRoot, bool mergeMeshes,
                             Action<string> onLog, Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete,CgrBackend backend)
        {
            RunAsync(picked,originName,format,outputRoot,mergeMeshes,onLog,onProgress,onComplete,backend,false);
        }

        public void RunAsync(List<ITxObject> picked, string originName, string format, string outputRoot, bool mergeMeshes,
                             Action<string> onLog, Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete,CgrBackend backend,bool reconstructCylinders)
        {
            RunAsync(picked, originName, format, outputRoot, mergeMeshes, onLog, onProgress, onComplete,
                backend, reconstructCylinders, null);
        }

        public void RunAsync(List<ITxObject> picked, string originName, string format, string outputRoot, bool mergeMeshes,
                             Action<string> onLog, Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete,
                             CgrBackend backend, bool reconstructCylinders, TxTransformation originLocation, CancellationToken cancellation = default)
        {
            RunAsync(picked, originName, format, outputRoot, mergeMeshes, onLog, onProgress, onComplete,
                backend, reconstructCylinders, originLocation, cancellation, includePsParents: true);
        }

        internal void RunAsync(List<ITxObject> picked, string originName, string format, string outputRoot, bool mergeMeshes,
            Action<string> onLog, Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete,
            CgrBackend backend, bool reconstructCylinders, TxTransformation originLocation, CancellationToken cancellation, bool includePsParents)
        {
            var selectedOriginInverse = originLocation == null ? null : new TxTransformation(originLocation).Inverse;
            // Capture the choice per export; never change a process-wide environment variable
            // while the device workers are encoding.
            CgrBackend runBackend=CgrWriter.ResolveBackend(backend);
            var thread = new Thread(() =>
            {
                var pending = new Queue<Task<EncodedDevice>>();
                int ok = 0, failed = 0;
                string output = null;
                string workDir = null;
                MeshExport.Archive merged = null;
                ThreeDXmlWriter package = null;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (reconstructCylinders && ((format != "CGR" && format != "3DXML") || runBackend != CgrBackend.LineFace))
                        throw new ArgumentException("PS 内外圆柱重建需要使用线面编码");
                    if(format=="3DXML"&&runBackend==CgrBackend.LineFacePlanar)
                        throw new ArgumentException("逐平面兼容方案尚未接入 3DXML，请选择直出 3DXML 或直出 3DXML（线面选择）");
                    if (format != "3DXML" && format != "CGR" && format != "STL" && format != "OBJ" && format != "PLY" && format != "FBX" && format != "FBX_BINARY" && format != "FBX_ASCII")
                        throw new ArgumentException("不支持的网格格式");
                    if (format == "CGR")
                    {
                        string error;
                        if (!Connect(out error)) throw new InvalidOperationException(error);
                        cancellation.ThrowIfCancellationRequested();
                    EnsureProductDocument(onLog);
                    }
                    if (format == "3DXML")
                    {
                        if (string.IsNullOrWhiteSpace(outputRoot)) throw new ArgumentException("未指定 3DXML 输出文件");
                        output = Path.GetFullPath(outputRoot);
                        if (!string.Equals(Path.GetExtension(output), ".3dxml", StringComparison.OrdinalIgnoreCase)) output += ".3dxml";
                        workDir = TxToolsTemp.SessionDirectory("ExportByColor", "3DXML");
                        package = new ThreeDXmlWriter(output, Path.GetFileNameWithoutExtension(output), cancellation);
                    }
                    else
                    {
                        var exportRoot = outputRoot ?? TxToolsTemp.DirectoryFor("ExportByColor");
                        output = Path.Combine(exportRoot, "TxTools_Export_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                        workDir = output;
                        Directory.CreateDirectory(workDir);
                    }
                    var devices = OnPs(() =>
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (format == "3DXML") return SelectSceneExportRoots(picked, cancellation);
                        var result = new List<ITxObject>();
                        var keys = new HashSet<string>();
                        foreach (var item in picked)
                            foreach (var device in ExpandPicked(item, onLog))
                                if (keys.Add(ObjKey(device))) result.Add(device);
                        return result;
                    });
                    int workers = Environment.Is64BitProcess ? Math.Min(2, Math.Max(1, Environment.ProcessorCount / 2)) : 1;
                    var progress = new ExportProgressState(devices.Count);
                    progress.Report(onProgress, "准备导出", null);
                    SafeLog(onLog, "[导出] " + devices.Count + " 个设备；" + (format == "3DXML" ? "直出装配 3DXML" : format) + "；编码并发 " + workers + " 路");
                    if(format=="CGR")SafeLog(onLog,reconstructCylinders?"[CGR] PS 三角网格 → 内外圆柱重建 → CATIA":runBackend==CgrBackend.LineFace?"[CGR] 线面压缩：连续曲面合域，保留网格测量":"[CGR] 原有生成方案");
                    if(format=="3DXML"&&runBackend==CgrBackend.LineFace)SafeLog(onLog,"[3DXML] 线面几何：写入 CFV3 面、边及对应的选择记录");
                    var names = new ExportNames();
                    if (mergeMeshes && format != "CGR" && format != "3DXML") merged = new MeshExport.Archive(output, cancellation);
                    foreach (var device in devices)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (pending.Count >= workers) FinishExport(WaitForEncoding(pending.Dequeue(), cancellation), format, package, onLog, progress, onProgress, ref ok, ref failed, cancellation);
                        string name = names.Next(OnPs(() => device.Name));
                        progress.Report(onProgress, "采集几何", name);
                        bool collectionCounted=false;
                        try
                        {
                            bool submitted = false;
                            var data = CollectDeviceGroups(new List<ITxObject> { device }, originName, message =>
                            {
                                if(message.StartsWith("[PS restore]",StringComparison.Ordinal))progress.Report(onProgress,"恢复 PS 表示",name);
                                SafeLog(onLog,message);
                            }, true,
                                merged == null ? null : new Action<DeviceData>(batch =>
                                {
                                    long batchTriangles = 0;
                                    foreach (var group in batch.Colors) batchTriangles += group.Tris.Count;
                                    if (batchTriangles == 0) return;
                                    merged.Add(batch, name);
                                    DetailLog(onLog, "[合并缓存] " + name + "：批次 " + batchTriangles + " 面；已落盘");
                                    batch.Colors.Clear();
                                }), originInverseOverride: selectedOriginInverse, cancellation: cancellation,
                                preserveHierarchy: format == "3DXML", includePsParents: includePsParents,
                                readFaceMaterials: format == "CGR" || format == "3DXML");
                            int treeOffset = format == "3DXML" && data.Count > 0
                                ? package.AppendResourceTree(data[0].Hierarchy, data[0].Hierarchy[0].Name,
                                    data[0].Path, data[0].PathKeys, isJt: false)
                                : -1;
                            progress.Collected++;
                            if (format == "3DXML" && data.Count > 1)
                            {
                                progress.Total += data.Count - 1;
                                progress.Collected += data.Count - 1;
                            }
                            collectionCounted=true;
                            foreach (var dd in data)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                long triangleCount = 0;
                                foreach (var group in dd.Colors) triangleCount += group.Tris.Count;
                                if (triangleCount == 0) continue;
                                progress.Report(onProgress, reconstructCylinders ? "圆柱重建" : "编码/写入", name);
                                SafeLog(onLog,"[采集完成] "+name+"："+triangleCount+" 个三角面，开始后台处理");
                                if (merged != null)
                                {
                                    try { merged.Add(dd, name); DetailLog(onLog, "[合并缓存] " + name + "：" + triangleCount + " 面"); submitted = true; }
                                    finally { dd.Colors.Clear(); }
                                    continue;
                                }
                                // Large devices run alone; avoid multiplying the topology workspace.
                                if (triangleCount > 500000)
                                    while (pending.Count > 0) FinishExport(WaitForEncoding(pending.Dequeue(), cancellation), format, package, onLog, progress, onProgress, ref ok, ref failed, cancellation);
                                if (pending.Count >= workers)
                                    FinishExport(WaitForEncoding(pending.Dequeue(), cancellation), format, package, onLog, progress, onProgress, ref ok, ref failed, cancellation);
                                ThreeDXmlWriter.PartTicket part = format == "3DXML" ? package.PrepareProductPart(treeOffset + dd.ProductIndex) : null;
                                string partName = part == null ? name : Path.GetFileNameWithoutExtension(part.MemberName);
                                pending.Enqueue(Task.Run(() =>
                                {
                                    var result = new EncodedDevice { Device = dd, ExportName = part == null ? name : dd.Name, PackagePart = part };
                                    try
                                    {
                                        cancellation.ThrowIfCancellationRequested();
                                        if (format == "CGR" || format == "3DXML")
                                        {
                                            string cgr = BuildCgr(dd.Colors, partName, workDir, message =>
                                            {
                                                if(message.StartsWith("[PS stage]",StringComparison.Ordinal))
                                                {
                                                    progress.Report(onProgress,message,name);
                                                    SafeLog(onLog,"["+name+"] "+message);
                                                }
                                                else if(message.StartsWith("[PS cylinders]",StringComparison.Ordinal))SafeLog(onLog,"["+name+"] "+message);
                                                else DetailLog(onLog,"["+name+"] "+message);
                                            },runBackend,reconstructCylinders,cancellation);
                                            if (format == "3DXML")
                                            {
                                                result.SourcePath = cgr;
                                                result.Path = Path.Combine(workDir, part.MemberName);
                                                result.Cfv3Stats = Cfv3Encoder.ConvertFile(cgr, result.Path, part.Identity, cancellation);
                                            }
                                            else result.Path = cgr;
                                        }
                                        else result.Path = MeshExport.Write(dd, name, output, format, originName, cancellation);
                                    }
                                    catch (Exception ex) { result.Error = ex; }
                                    finally { dd.Colors.Clear(); }
                                    return result;
                                }));
                                submitted = true;
                                if (triangleCount > 500000) FinishExport(WaitForPsEncoding(pending.Dequeue(),name,onLog,cancellation), format, package, onLog, progress, onProgress, ref ok, ref failed, cancellation);
                            }
                            if (merged != null || !submitted) progress.Completed++;
                            progress.Report(onProgress, submitted ? "编码/写入" : "无有效三角面，已跳过", name);
                        }
                        catch (Exception ex) when (!cancellation.IsCancellationRequested)
                        {
                            failed++;
                            if(!collectionCounted)progress.Collected++;
                            progress.Completed++;
                            progress.Failed++;
                            progress.Report(onProgress, "读取失败", name);
                            SafeLog(onLog, "[读取失败] " + name + ": " + ex.Message);
                        }
                    }
                    while (pending.Count > 0) FinishExport(WaitForEncoding(pending.Dequeue(), cancellation), format, package, onLog, progress, onProgress, ref ok, ref failed, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    if (merged != null)
                    {
                        string mergedName = names.Next("合并设备");
                        SafeLog(onLog, "[合并写入] 格式=" + format + "；设备=" + merged.Devices + "；二进制 FBX 使用 7500/64 位偏移");
                        string mergedPath = merged.Finish(output, mergedName, format, originName);
                        ok = merged.Devices;
                        SafeLog(onLog, "[合并完成] " + ok + " 个设备 → " + mergedPath);
                    }
                    if (format == "3DXML")
                    {
                        if (ok == 0 || failed != 0)
                        {
                            progress.Collected = progress.Total;
                            progress.Completed = progress.Total;
                            progress.Failed = failed;
                            progress.Report(onProgress, "导出结束，未发布不完整文件", null);
                            SafeComplete(onComplete, false, ok + " 个设备完成，" + failed + " 个失败；未生成不完整的 3DXML。恢复目录: " + workDir);
                            return;
                        }
                        package.Complete();
                        SafeLog(onLog, "[3DXML 完成] " + package.PartCount + " 个 3DRep，" +
                            (includePsParents ? "保留 PS 装配层级" : "资源位于装配根节点下") + " → " + output);
                        try { Directory.Delete(workDir, false); } catch (Exception cleanupError) { SafeLog(onLog, "[临时目录] " + cleanupError.Message); }
                    }
                    progress.Collected = progress.Total;
                    progress.Completed = progress.Total;
                    progress.Failed = failed;
                    progress.Report(onProgress, failed == 0 ? "导出完成" : "导出结束，存在失败", null);
                    SafeComplete(onComplete, ok > 0 && failed == 0, ok + (format == "3DXML" ? " 个零件表示完成，" : " 个设备完成，") + failed + " 个失败。文件: " + output + (format == "CGR" ? "；CATIA 添加调用已返回，显示仍需验证。" : ""));
                }
                catch (Exception) when (cancellation.IsCancellationRequested)
                {
                    SafeComplete(onComplete, false, "导出已取消");
                }
                catch (Exception ex)
                {
                    // Observe all workers before reporting completion; no orphan writes after a failed run.
                    while (pending.Count > 0) { try { pending.Dequeue().GetAwaiter().GetResult(); } catch { } }
                    SafeLog(onLog, "[详细错误] " + ex.ToString());
                    if (merged != null) { try { SafeLog(onLog, "[恢复缓存] " + merged.PreserveForRecovery()); } catch (Exception recoveryError) { SafeLog(onLog, "[恢复缓存] " + recoveryError.Message); } }
                    if (workDir != null) { try { SysFile.WriteAllText(Path.Combine(workDir, "export-error.txt"), ex.ToString(), Encoding.UTF8); } catch { } }
                    SafeComplete(onComplete, false, ex.Message + "；详细错误及恢复缓存: " + workDir);
                }
                finally
                {
                    if (package != null) { try { package.Dispose(); } catch (Exception ex) { SafeLog(onLog, "[3DXML 清理] " + ex.Message); } }
                    if (merged != null) { try { merged.Dispose(); } catch (Exception ex) { SafeLog(onLog, "[缓存清理] " + ex.Message); } }
                }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private static EncodedDevice WaitForPsEncoding(Task<EncodedDevice> task,string name,Action<string> log,CancellationToken cancellation)
        {
            var elapsed=System.Diagnostics.Stopwatch.StartNew();
            while(!task.Wait(15000, cancellation))SafeLog(log,"[后台处理中] "+name+"：等待 "+elapsed.Elapsed.TotalSeconds.ToString("F0")+" 秒，尚未完成");
            return task.GetAwaiter().GetResult();
        }

        private static EncodedDevice WaitForEncoding(Task<EncodedDevice> task, CancellationToken cancellation)
        {
            task.Wait(cancellation);
            return task.GetAwaiter().GetResult();
        }

        private void FinishExport(EncodedDevice result, string format, ThreeDXmlWriter package, Action<string> onLog,
            ExportProgressState progress, Action<ExportProgressInfo> onProgress, ref int ok, ref int failed, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (result.Error != null) throw result.Error;
                if (format == "CGR")
                {
                    Products current = _productDoc.Product.Products;
                    foreach (string segment in result.Device.Path)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        string partName = SafeFileName(segment);
                        int child = FindChildIndex(current, partName);
                        if (child <= 0)
                        {
                            string unique = GetUniqueChildName(current, partName);
                            cancellation.ThrowIfCancellationRequested();
                            Product node = current.AddNewProduct("");
                            node.set_PartNumber(unique);
                            child = current.Count;
                        }
                        current = current.Item(child).Products;
                    }
                    int before = current.Count;
                    string deviceName = GetUniqueChildName(current, SafeFileName(result.Device.Name));
                    cancellation.ThrowIfCancellationRequested();
                    current.AddComponentsFromFiles(new object[] { result.Path }, "All");
                    cancellation.ThrowIfCancellationRequested();
                    if (current.Count != before + 1) throw new InvalidOperationException("CATIA 未添加预期的单个 CGR 组件");
                    current.Item(before + 1).set_PartNumber(deviceName);
                }
                else if (format == "3DXML")
                {
                    if (package == null || result.PackagePart == null) throw new InvalidOperationException("3DXML 写入器未初始化");
                    package.AddEncodedPart(result.PackagePart, result.Path);
                    if (result.Cfv3Stats != null)
                        DetailLog(onLog, "[CFV3] " + result.ExportName + "：" + result.Cfv3Stats.Leaves + " 叶，Skeleton=" + result.Cfv3Stats.SkeletonBytes + "，SurfacicReps=" + result.Cfv3Stats.SurfacicRepBytes + (result.Cfv3Stats.FeatureGeometryBridge ? "；保留 CGR 线/面选择记录" : ""));
                    TryDeleteTemporary(result.Path, onLog);
                    TryDeleteTemporary(result.SourcePath, onLog);
                    foreach (string suffix in new[] { ".holes.csv", ".cylinders.csv", ".cylinders.log" })
                        TryDeleteTemporary(result.SourcePath + suffix, onLog);
                }
                ok++;
                progress.Completed++;
                progress.Report(onProgress, "已完成", result.Device.Name);
                SafeLog(onLog, "[完成] " + result.Device.Name + "（" + format + "）");
            }
            catch (Exception ex) when (!cancellation.IsCancellationRequested)
            {
                failed++;
                progress.Completed++;
                progress.Failed++;
                string name = result.Device?.Name ?? result.ExportName;
                progress.Report(onProgress, "编码失败", name);
                SafeLog(onLog, "[设备失败] " + name + ": " + ex.Message);
                DetailLog(onLog, "[设备失败详情] " + ex);
            }
        }

        private static void TryDeleteTemporary(string path, Action<string> onLog)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (SysFile.Exists(path)) SysFile.Delete(path); }
            catch (Exception ex) { DetailLog(onLog, "[临时文件] " + path + "：" + ex.Message); }
        }

        private static string BuildCgr(List<ColorGroup> groups, string name, string tmpDir, Action<string> onLog,CgrBackend backend=CgrBackend.Configured,bool reconstructCylinders=false, CancellationToken cancellation=default)
        {
            string path = Path.Combine(tmpDir, name + ".cgr");
            if (!cancellation.CanBeCanceled)
            {
                PsCgrPipeline.BuildFile(groups, path, backend, reconstructCylinders, onLog);
                return path;
            }
            string staged = path + ".pending";
            try
            {
                PsCgrPipeline.BuildFile(groups, staged, backend, reconstructCylinders, onLog, cancellation);
                cancellation.ThrowIfCancellationRequested();
                SysFile.Move(staged, path);
                foreach (string suffix in new[] { ".holes.csv", ".cylinders.csv", ".cylinders.log" })
                    if (SysFile.Exists(staged + suffix)) SysFile.Move(staged + suffix, path + suffix);
                return path;
            }
            finally
            {
                foreach (string suffix in new[] { "", ".holes.csv", ".cylinders.csv", ".cylinders.log" })
                    TryDeleteTemporary(staged + suffix, onLog);
            }
        }

        /// <summary>
        /// 从 PS 中已加载的单个资源采集几何，以工具自身坐标生成线面 CGR，供 ExportGun 复用。
        /// </summary>
        public string GenerateCgrForObject(ITxObject source, string outputPath, Action<string> onLog)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (string.IsNullOrEmpty(outputPath)) throw new ArgumentNullException("outputPath");

            string outputDir = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrEmpty(outputDir)) throw new ArgumentException("输出路径必须包含目录", "outputPath");
            Directory.CreateDirectory(outputDir);

            TxTransformation toolInverse = null;
            var locatableSource = source as ITxLocatableObject;
            if (locatableSource != null)
            {
                try { toolInverse = locatableSource.AbsoluteLocation.Inverse; }
                catch (Exception ex) { SafeLog(onLog, "[CGR] 工具自身坐标读取失败，将使用世界坐标：" + ex.Message); }
            }
            var devices = CollectDeviceGroups(new List<ITxObject> { source }, null, onLog, true, null, toolInverse);
            if (devices == null || devices.Count == 0)
                throw new InvalidOperationException("工具中未读取到可生成 CGR 的几何");

            var groups = new List<ColorGroup>();
            foreach (var device in devices) groups.AddRange(device.Colors);
            if (groups.Count == 0) throw new InvalidOperationException("工具中未读取到有效三角面");

            string name = Path.GetFileNameWithoutExtension(outputPath);
            // 导插枪固定使用线面记录，与全局默认编码方案无关。
            SafeLog(onLog, "[CGR] 导插枪采用线面生成：连续面域与边界折线");
            string generated = BuildCgr(groups, name, outputDir, onLog, CgrBackend.LineFace);
            if (!string.Equals(generated, outputPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("生成的 CGR 路径与请求路径不一致：" + generated);
            return generated;
        }

        private sealed class PendingJtConversion
        {
            internal EncodedDevice Result;
            internal Task<EncodedDevice> Task;
            internal List<string> Logs;
            internal ITxObject NativeFallback;
        }

        private PendingJtConversion StartNativeJtConversion(ITxObject device, string name, string directory,
            CgrBackend backend, bool reconstruct, TxTransformation originInverse, Action<string> onLog,
            CancellationToken cancellation, bool includePsParents)
        {
            var snapshot = new DeviceData { Name = name };
            foreach (var data in CollectDeviceGroups(new List<ITxObject> { device }, null, onLog, true,
                originInverseOverride: originInverse, cancellation: cancellation, preferPrimitiveColors: true,
                includePsParents: includePsParents))
            {
                snapshot.Path = data.Path;
                snapshot.Colors.AddRange(data.Colors);
            }
            var result = new EncodedDevice { Device = snapshot, ExportName = name };
            var logs = new List<string>();
            var task = Task.Run(() =>
            {
                try
                {
                    result.Path = BuildCgr(snapshot.Colors, name, directory,
                        message => { if (logs.Count < 4096) logs.Add(message); }, backend, reconstruct, cancellation);
                }
                catch (Exception ex) { result.Error = ex; }
                finally { snapshot.Colors.Clear(); }
                return result;
            });
            return new PendingJtConversion { Result = result, Task = task, Logs = logs };
        }

        private static Task<EncodedDevice> StartJtConversion(EncodedDevice result,
            string directory, string decoder, double[] placement, List<string> logs, CgrBackend backend, bool reconstructRoundHoles, CancellationToken cancellation)
        {
            return Task.Run(() =>
            {
                try
                {
                    result.CylinderCounts = JtCgrProcessBridge.ConvertCancelable(result.SourcePath, directory, decoder,
                        result.Path, placement, backend, reconstructRoundHoles, message => {
                            if (logs.Count < 4096) logs.Add(message);
                        }, 0, cancellation);
                }
                catch (Exception ex) { result.Error = ex; }
                return result;
            });
        }

        private static (string Path, string Trace, double[] Placement) ReadJtSource(ITxObject device, TxTransformation originInverse)
        {
            if (!JtResourceResolver.TryResolve(device, out string path, out string trace))
                throw new JtDirectBridge.SourceCompatibilityException("未能解析 JT 文件或 COJT 目录：" + trace);
            if (!SysFile.Exists(path) && !Directory.Exists(path))
                throw new JtDirectBridge.SourceCompatibilityException("JT 文件或 COJT 资源目录不存在：" + path);
            var located = device as ITxLocatableObject;
            if (located == null) throw new InvalidOperationException("资源没有可读取的放置坐标");
            var loc = located.AbsoluteLocation;
            if (originInverse != null) loc = TxTransformation.Multiply(originInverse, loc);
            var o = loc.Transform(new TxVector(0, 0, 0));
            var x = loc.Transform(new TxVector(1, 0, 0));
            var y = loc.Transform(new TxVector(0, 1, 0));
            var z = loc.Transform(new TxVector(0, 0, 1));
            return (path, trace, new[] { x.X-o.X, x.Y-o.Y, x.Z-o.Z, 0,
                y.X-o.X, y.Y-o.Y, y.Z-o.Z, 0, z.X-o.X, z.Y-o.Y, z.Z-o.Z, 0, o.X, o.Y, o.Z, 1 });
        }

        public void RunJtToThreeDXmlAsync(List<ITxObject> picked, string output,
            bool reconstructCylinders, TxTransformation originLocation, Action<string> onLog,
            Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete, CancellationToken cancellation)
        {
            RunJtToThreeDXmlAsync(picked, output, reconstructCylinders, originLocation, onLog, onProgress,
                onComplete, cancellation, includePsParents: true);
        }

        internal void RunJtToThreeDXmlAsync(List<ITxObject> picked, string output,
            bool reconstructCylinders, TxTransformation originLocation, Action<string> onLog,
            Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete, CancellationToken cancellation, bool includePsParents)
        {
            var originInverse = originLocation == null ? null : new TxTransformation(originLocation).Inverse;
            Task.Run(() =>
            {
                string workDir = null;
                try
                {
                    var devices = OnPsJt(() =>
                    {
                        if (FindOpenJtModelingResources(picked).Count != 0)
                            throw new InvalidOperationException("选中的资源仍处于建模状态。请先点击「结束建模」，再开始 JT 导出。");
                        return ExpandJtPicked(picked, onLog, cancellation);
                    }, cancellation);
                    if (devices.Count == 0) throw new InvalidOperationException("没有可转换的资源");

                    string decoder = null;
                    int failed = 0;
                    var progress = new ExportProgressState(devices.Count);
                    using (var package = new ThreeDXmlWriter(output, Path.GetFileNameWithoutExtension(output), cancellation))
                    {
                        foreach (var device in devices)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            string name = OnPsJt(() => device.Name, cancellation);
                            int before = package.PartCount;
                            try
                            {
                                (List<string> Path, List<string> Keys) paths = default;
                                if (includePsParents) paths = OnPsJt(() =>
                                {
                                    var keys = new List<string>();
                                    var path = GetTreePath(device, onLog, keys);
                                    return (Path: path, Keys: keys);
                                }, cancellation);
                                progress.Report(onProgress, "解析资源 JT 路径", name);
                                bool appearance = OnPsJt(() => AppearanceGeometrySource.IsAppearance(device), cancellation);
                                JtThreeDXmlExport.DecodedAssembly assembly = null;
                                if (!appearance)
                                {
                                    try
                                    {
                                        var source = OnPsJt(() =>
                                        {
                                            if (IsOpenForModeling(device))
                                                throw new InvalidOperationException("资源仍处于建模状态，请先结束建模。");
                                            return ReadJtSource(device, originInverse);
                                        }, cancellation);
                                        SafeLog(onLog, "[JT] " + name + " ← " + source.Path + "（" + source.Trace + "）");
                                        decoder = decoder ?? JtCgrProcessBridge.ResolveDecoder(typeof(ExportByColorService).Assembly,
                                            requireCgrWorker: false);
                                        assembly = JtThreeDXmlExport.Decode(source.Path, decoder, cancellation);
                                        JtDirectBridge.Place(assembly.Mesh, source.Placement, assembly.MillimetersPerUnit, cancellation);
                                        assembly.MillimetersPerUnit = 1;
                                    }
                                    catch (JtDirectBridge.SourceCompatibilityException ex)
                                    {
                                        SafeLog(onLog, "[JT 兼容回退] " + name + "：" + ex.Message + "；读取 PS 原生三角网格。");
                                    }
                                }

                                progress.Collected++;
                                progress.Report(onProgress, "编码 3DXML 线面", name);
                                if (assembly != null)
                                {
                                    int offset = package.AppendResourceTree(assembly.Products, name, paths.Path, paths.Keys, isJt: true);
                                    JtThreeDXmlExport.AppendGeometry(package, assembly, offset, reconstructCylinders,
                                        message => DetailLog(onLog, "[" + name + "] " + message), cancellation);
                                }
                                else
                                {
                                    workDir = workDir ?? TxToolsTemp.SessionDirectory("ExportByColor", "JT-3DXML");
                                    var data = CollectDeviceGroups(new List<ITxObject> { device }, null, onLog, true,
                                        originInverseOverride: originInverse, cancellation: cancellation,
                                        preferPrimitiveColors: true, preserveHierarchy: true, includePsParents: false);
                                    if (data.Count > 0)
                                    {
                                        int offset = package.AppendResourceTree(data[0].Hierarchy, name, paths.Path, paths.Keys, isJt: false);
                                        foreach (var part in data)
                                        {
                                            var ticket = package.PrepareProductPart(offset + part.ProductIndex);
                                            try
                                            {
                                                string cgr = BuildCgr(part.Colors, ticket.MemberName, workDir,
                                                    message => DetailLog(onLog, "[" + name + "] " + message),
                                                    CgrBackend.LineFace, reconstructCylinders, cancellation);
                                                string representation = Path.Combine(workDir, ticket.MemberName);
                                                Cfv3Encoder.ConvertFile(cgr, representation, ticket.Identity, cancellation);
                                                package.AddEncodedPart(ticket, representation);
                                            }
                                            finally { part.Colors.Clear(); }
                                        }
                                    }
                                }
                                if (before == package.PartCount) throw new InvalidDataException("资源没有可导出的几何表示");
                                SafeLog(onLog, "[完成] " + name + "：" + (package.PartCount - before) + " 个零件表示");
                            }
                            catch (Exception ex) when (!cancellation.IsCancellationRequested)
                            {
                                failed++;
                                SafeLog(onLog, "[JT→3DXML 失败] " + name + "：" + ex.Message);
                                DetailLog(onLog, ex.ToString());
                            }
                            progress.Completed++;
                            progress.Collected = progress.Completed;
                            progress.Failed = failed;
                            progress.Report(onProgress, "资源处理完成", name);
                        }
                        if (failed != 0)
                            throw new InvalidOperationException(failed + " 个资源导出失败，未生成不完整的 3DXML。请查看日志。");
                        package.Complete();
                        SafeComplete(onComplete, true, package.PartCount + " 个零件表示 → " + package.OutputPath);
                    }
                }
                catch (Exception) when (cancellation.IsCancellationRequested) { SafeComplete(onComplete, false, "导出已取消"); }
                catch (Exception ex) { SafeComplete(onComplete, false, ex.Message); }
                finally
                {
                    if (workDir != null)
                    {
                        try { Directory.Delete(workDir, true); }
                        catch (Exception ex) { DetailLog(onLog, "[临时目录] " + ex.Message); }
                    }
                }
            });
        }

        /// <summary>
        /// Snapshot resource metadata on PS, convert detached JT data in bounded workers,
        /// and insert completed CGRs from a single CATIA STA coordinator.
        /// </summary>
        public void RunJtToCgrAsync(List<ITxObject> picked,
                                    Action<string> onLog,
                                    Action<ExportProgressInfo> onProgress,
                                    Action<bool, string> onComplete, CgrBackend backend = CgrBackend.Compact, bool reconstructRoundHoles = false)
        {
            RunJtToCgrAsync(picked, onLog, onProgress, onComplete, backend, reconstructRoundHoles, null);
        }

        public void RunJtToCgrAsync(List<ITxObject> picked, Action<string> onLog,
                                    Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete,
                                    CgrBackend backend, bool reconstructRoundHoles, TxTransformation originLocation, CancellationToken cancellation = default)
        {
            RunJtToCgrAsync(picked, onLog, onProgress, onComplete, backend, reconstructRoundHoles, originLocation,
                cancellation, includePsParents: true);
        }

        internal void RunJtToCgrAsync(List<ITxObject> picked, Action<string> onLog,
            Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete,
            CgrBackend backend, bool reconstructRoundHoles, TxTransformation originLocation, CancellationToken cancellation, bool includePsParents)
        {
            var selectedOriginInverse = originLocation == null ? null : new TxTransformation(originLocation).Inverse;
            var thread = new Thread(() =>
            {
                int ok = 0, failed = 0;
                var pending = new List<PendingJtConversion>();
                string workDir = Path.Combine(Path.GetTempPath(),
                    "TxTools_JT_CGR_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" +
                    Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    var devices = OnPsJt(() =>
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (FindOpenJtModelingResources(picked).Count != 0)
                            throw new InvalidOperationException("选中的资源仍处于建模状态。请先点击「结束建模」，再开始 JT 导出。");
                        return ExpandJtPicked(picked, onLog, cancellation);
                    }, cancellation);
                    if (devices.Count == 0) throw new InvalidOperationException("没有可转换的设备");
                    string decoder = OnPsJt(() => devices.Exists(device => !AppearanceGeometrySource.IsAppearance(device)), cancellation)
                        ? JtCgrProcessBridge.ResolveDecoder(typeof(ExportByColorService).Assembly)
                        : null;
                    string error;
                    cancellation.ThrowIfCancellationRequested();
                    if (!Connect(out error)) throw new InvalidOperationException(error);
                    cancellation.ThrowIfCancellationRequested();
                    EnsureProductDocument(onLog);
                    Directory.CreateDirectory(workDir);
                    var progress = new ExportProgressState(devices.Count);
                    int workers = JtDirectBridge.ConversionWorkers;
                    if (decoder != null) SafeLog(onLog, "[JT] 解码器：" + decoder);
                    progress.Report(onProgress, "JT 准备", null);
                    SafeLog(onLog, "[JT→CGR parallel R56] isolated workers=" + workers + "; timeoutSeconds=" + JtCgrProcessBridge.TimeoutMs/1000 + "; backend=" + backend + "; resources=" + devices.Count + "; output=" + workDir);
                    SafeLog(onLog, "[JT] 优先使用 JT 文件内的姿态和材质；外观和无法直读的源文件使用 PS 原生网格。");
                    var names = new ExportNames();
                    Action<PendingJtConversion> finish = item =>
                    {
                        var result = item.Result;
                        try
                        {
                            result = WaitForEncoding(item.Task, cancellation);
                            cancellation.ThrowIfCancellationRequested();
                            foreach (string message in item.Logs) DetailLog(onLog, "[" + result.ExportName + "] " + message);
                            if (result.Error is JtDirectBridge.SourceCompatibilityException && item.NativeFallback != null)
                            {
                                var directError = result.Error;
                                try
                                {
                                    if (OnPsJt(() => IsOpenForModeling(item.NativeFallback), cancellation))
                                        throw new InvalidOperationException("资源仍处于建模状态，请先结束建模。");
                                    SafeLog(onLog, "[JT 兼容回退] " + result.ExportName + "："
                                        + directError.Message + "；尝试使用 PS 原生三角网格。");
                                    progress.Report(onProgress, "读取 PS 原生网格", result.ExportName);
                                    var fallback = StartNativeJtConversion(item.NativeFallback, result.ExportName, workDir,
                                        backend, reconstructRoundHoles, selectedOriginInverse, onLog, cancellation, includePsParents);
                                    var native = WaitForEncoding(fallback.Task, cancellation);
                                    foreach (string message in fallback.Logs) DetailLog(onLog, "[" + native.ExportName + "] " + message);
                                    if (native.Error != null) throw native.Error;
                                    result = native;
                                    SafeLog(onLog, "[JT 兼容回退] " + result.ExportName + "：已生成 PS 原生网格 CGR。");
                                }
                                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                                {
                                    result.Error = new InvalidOperationException("JT 直读失败：" + directError.Message
                                        + "；PS 原生网格回退失败：" + ex.Message, ex);
                                }
                            }
                            if (result.Error == null && reconstructRoundHoles && result.CylinderCounts != null)
                            {
                                SafeLog(onLog, "[圆柱 CGR] 内孔="+result.CylinderCounts[0]+"，外圆柱="+result.CylinderCounts[1]+"；圆柱壁与圆形端边已直接编码到单个 CGR；其余保留源网格");
                            }
                            FinishExport(result, "CGR", null, onLog, progress, onProgress, ref ok, ref failed, cancellation);
                        }
                        catch (Exception ex) when (!cancellation.IsCancellationRequested)
                        {
                            failed++; progress.Completed++; progress.Failed++;
                            progress.Report(onProgress, "JT 失败", result.ExportName);
                            SafeLog(onLog, "[JT 失败] " + result.ExportName + ": " + ex.Message);
                            DetailLog(onLog, "[JT 失败详情] " + ex);
                        }
                    };
                    foreach (var device in devices)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        // Drain before the next snapshot: at most 'workers' meshes in flight.
                        // A slow/bad first resource cannot hold up completed siblings.
                        if (pending.Count >= workers) finish(JtBatchSafety.TakeCompleted(pending, p => p.Task, cancellation));
                        string name = null;
                        try
                        {
                            // Appearances have no independent JT storage. Reading OriginPart's
                            // file would lose the appearance instance's current pose and colors.
                            // Collect on PS, then send only detached triangles to the encoder.
                            bool appearance = OnPsJt(() =>
                            {
                                if (IsOpenForModeling(device))
                                    throw new InvalidOperationException("资源仍处于建模状态。请先结束建模，再导出 JT。");
                                return AppearanceGeometrySource.IsAppearance(device);
                            }, cancellation);
                            if (appearance)
                            {
                                name = names.Next(OnPsJt(() => device.Name, cancellation));
                                progress.Report(onProgress, "外观三角面采集", name);
                                SafeLog(onLog, "[外观→CGR] " + name + "：按需临时显示关联零件，读取三角面和设计色，再映射到外观世界位置");
                                pending.Add(StartNativeJtConversion(device, name, workDir, backend, reconstructRoundHoles,
                                    selectedOriginInverse, onLog, cancellation, includePsParents));
                                progress.Collected++;
                                progress.Report(onProgress, "外观 CGR 编码", name);
                                continue;
                            }
                            string jtPath = null, trace = null;
                            double[] placement = null;
                            name = names.Next(OnPsJt(() => device.Name, cancellation));
                            var result = new EncodedDevice { ExportName = name, Path = Path.Combine(workDir, name + ".cgr") };
                            var logs = new List<string>();
                            Task<EncodedDevice> task;
                            try
                            {
                                result.Device = OnPsJt(() =>
                                {
                                    if (IsOpenForModeling(device))
                                        throw new InvalidOperationException("资源仍处于建模状态，请先结束建模。");
                                    (jtPath, trace, placement) = ReadJtSource(device, selectedOriginInverse);
                                    var data = new DeviceData { Name = name };
                                    if (includePsParents) data.Path = GetTreePath(device, onLog);
                                    return data;
                                }, cancellation);
                                result.SourcePath = jtPath;
                                SafeLog(onLog, "[JT] " + name + " ← " + jtPath + "（" + trace + "）");
                                task = StartJtConversion(result, workDir, decoder, placement, logs, backend, reconstructRoundHoles, cancellation);
                            }
                            catch (Exception ex) when (!cancellation.IsCancellationRequested)
                            {
                                result.Error = ex;
                                task = Task.FromResult(result);
                            }
                            pending.Add(new PendingJtConversion { Result=result, Task=task, Logs=logs, NativeFallback=device });
                            progress.Collected++;
                            progress.Report(onProgress, "JT 并行转码", name);
                        }
                        catch (Exception ex) when (!cancellation.IsCancellationRequested)
                        {
                            failed++; progress.Collected++; progress.Completed++; progress.Failed++;
                            progress.Report(onProgress, "JT 失败", name);
                            SafeLog(onLog, "[JT 失败] " + name + ": " + ex.Message);
                            DetailLog(onLog, "[JT 失败详情] " + ex);
                        }
                    }
                    while (pending.Count > 0) finish(JtBatchSafety.TakeCompleted(pending, p => p.Task, cancellation));
                    progress.Failed = failed;
                    progress.Report(onProgress, failed == 0 ? "JT→CGR 完成" : "JT→CGR 结束，存在失败", null);
                    SafeComplete(onComplete, ok > 0 && failed == 0,
                        ok + " 个资源已转换并插入 CATIA，" + failed + " 个失败；CGR 保留在 " + workDir);
                }
                catch (Exception) when (cancellation.IsCancellationRequested)
                {
                    SafeComplete(onComplete, false, "导出已取消");
                }
                catch (Exception ex)
                {
                    // Never synchronously drain jobs after a coordinator failure.
                    // The bounded, isolated workers can finish to recovery files;
                    // observe faults without making another CATIA or PS call.
                    foreach (var item in pending)
                        item.Task.ContinueWith(t => { if (t.IsFaulted) { var observed = t.Exception; }
                            SafeLog(onLog, "[JT 后台任务已结束] " + item.Result.ExportName); }, TaskScheduler.Default);
                    SafeLog(onLog, "[JT→CGR 详细错误] " + ex);
                    SafeComplete(onComplete, false, ex.Message + "；恢复目录: " + workDir);
                }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private static bool TryPrimitiveColor(object primitive, out byte r, out byte g, out byte b)
        {
            r=g=b=0;if(primitive==null)return false;
            try
            {
                object value=null;var type=primitive.GetType();
                foreach(string property in new[]{"Color","TxColor","Appearance"})
                { var p=type.GetProperty(property,BindingFlags.Instance|BindingFlags.Public);if(p!=null){value=p.GetValue(primitive,null);if(value!=null)break;} }
                if(value!=null && value.GetType().GetProperty("Color")!=null) value=value.GetType().GetProperty("Color").GetValue(value,null);
                var c=value as TxColor;if(c!=null){r=c.Red;g=c.Green;b=c.Blue;return true;}
                var method=type.GetMethod("GetColor",Type.EmptyTypes);if(method!=null){c=method.Invoke(primitive,null) as TxColor;if(c!=null){r=c.Red;g=c.Green;b=c.Blue;return true;}}
            }catch{}
            return false;
        }

        private static void StableGeometryColor(HashSet<TxColor> colors, ref byte r, ref byte g, ref byte b)
        {
            if(colors==null||colors.Count==0)return;
            TxColor best=null;
            foreach(var c in colors)
            {
                if(c==null)continue;
                if(best==null || (best.Red==0&&best.Green==0&&best.Blue==0) ||
                   c.Red<best.Red || (c.Red==best.Red && (c.Green<best.Green || (c.Green==best.Green&&c.Blue<best.Blue)))) best=c;
            }
            if(best!=null){r=best.Red;g=best.Green;b=best.Blue;}
            // Prefer the non-black color deterministically when a black placeholder exists.
            foreach(var c in colors) if(c!=null && (c.Red!=0||c.Green!=0||c.Blue!=0))
            {
                if(best==null || best.Red==0&&best.Green==0&&best.Blue==0 ||
                   c.Red<best.Red || (c.Red==best.Red&&(c.Green<best.Green || c.Green==best.Green&&c.Blue<best.Blue))) best=c;
            }
            if(best!=null){r=best.Red;g=best.Green;b=best.Blue;}
        }

        private static bool IsJtContainer(ITxObject obj)
        {
            if (AppearanceGeometrySource.IsAppearance(obj)) return false;
            if (obj is TxPhysicalRoot) return true;
            for (var type = obj.GetType(); type != null; type = type.BaseType)
                if (type.Name.IndexOf("EquipmentPrototype", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            // PS also exposes the prototype as a regular TxComponent.
            try { return string.Equals(obj.Name, "EquipmentPrototype", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        private static bool IsOpenForModeling(ITxObject resource)
        {
            return resource is ITxComponent component && component.IsOpenForModeling;
        }

        internal static List<ITxObject> FindOpenJtModelingResources(IEnumerable<ITxObject> picked)
        {
            var opened = new List<ITxObject>();
            var seenComponents = new HashSet<string>();
            var seenRoots = new HashSet<string>();
            var filter = new TxTypeFilter(typeof(ITxComponent));
            void Check(ITxObject candidate)
            {
                if (candidate is ITxComponent && seenComponents.Add(ObjKey(candidate)) && IsOpenForModeling(candidate))
                    opened.Add(candidate);
            }
            foreach (var root in picked)
            {
                if (root == null || !seenRoots.Add(ObjKey(root))) continue;
                Check(root);
                if (root is ITxObjectCollection collection && !AppearanceGeometrySource.IsAppearance(root))
                    foreach (ITxObject descendant in collection.GetAllDescendants(filter))
                        Check(descendant);
            }
            return opened;
        }

        internal static void EndJtModeling(List<ITxObject> opened, Action<string> onLog)
        {
            // Use the native multi-selection command: PS owns library paths, save dialogs and reference preservation.
            const string nativeId = "{4BF568FB-D075-11D2-A454-00104B17FE93}";
            const string teamcenterId = "DnProcessSimulateCommands.CCoTcEndModelingCmd";
            var document = TxApplication.ActiveDocument;
            var selection = TxApplication.ActiveSelection;
            var previous = selection.GetItems();
            var targets = new TxObjectList();
            var targetIds = new List<string>();
            foreach (var resource in opened)
            {
                if (!IsOpenForModeling(resource)) continue;
                targets.Add(resource);
                targetIds.Add(resource.Id);
            }
            if (targets.Count == 0) return;

            string registeredId;
            using (var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\" + nativeId + @"\ProgID"))
                registeredId = key?.GetValue(null) as string;
            var commands = TxApplication.CommandsManager;
            var platform = TxApplication.PlatformType;
            var commandIds = platform == TxPlatformType.Teamcenter || platform == TxPlatformType.TeamcenterOffline
                ? new[] { teamcenterId, registeredId, nativeId }
                : new[] { registeredId, nativeId, teamcenterId };
            bool restoreSelection = true;
            try
            {
                selection.SetItems(targets);
                var actualTargets = new HashSet<string>();
                foreach (ITxObject resource in selection.GetItems())
                    actualTargets.Add(resource.Id);
                if (!actualTargets.SetEquals(targetIds))
                    throw new InvalidOperationException("PS 未接受完整的建模资源选择。请在场景中确认这些资源后重试。");
                string commandId = Array.Find(commandIds, id => !string.IsNullOrEmpty(id)
                    && commands.IsCommandConnected(id) && commands.IsCommandEnabled(id, true));
                if (commandId == null)
                    throw new InvalidOperationException("当前工程的原生 End Modeling 命令不可用。");
                SafeLog(onLog, "[JT] 已选中 " + targets.Count + " 个建模资源。请完成 PS 原生保存界面的操作。");
                if (!commands.ExecuteCommand(commandId))
                {
                    SafeLog(onLog, "[JT] 原生 End Modeling 未完成，请检查建模状态后重试。");
                    return;
                }

                // Some native commands return as soon as their dialog opens. Keep only the targets selected while it is pending.
                restoreSelection = false;
                if (!ReferenceEquals(document, TxApplication.ActiveDocument))
                    throw new InvalidOperationException("PS 活动工程已切换，无法确认结束建模结果。");
                int remaining = 0;
                int unavailable = 0;
                foreach (string id in targetIds)
                {
                    if (!document.DoesObjectExist(id)) unavailable++;
                    else if (IsOpenForModeling(document.GetObjectById(id))) remaining++;
                }
                restoreSelection = remaining == 0;
                if (remaining > 0)
                    SafeLog(onLog, "[JT] 仍有 " + remaining + " 个资源处于建模状态。请完成 PS 保存操作后再开始导出。");
                else if (unavailable > 0)
                    SafeLog(onLog, "[JT] 有 " + unavailable + " 个资源在结束建模后无法定位。请重新拾取这些资源，再开始导出。");
                else
                    SafeLog(onLog, "[JT] 建模已结束。请点击「开始导出」重新检查 JT 路径。");
            }
            finally
            {
                if (restoreSelection && ReferenceEquals(document, TxApplication.ActiveDocument))
                {
                    try { selection.SetItems(previous); }
                    catch (Exception ex) { SafeLog(onLog, "[PS] 恢复场景选择失败：" + ex.Message); }
                }
            }
        }

        private static List<ITxObject> ExpandJtPicked(IEnumerable<ITxObject> picked, Action<string> onLog, CancellationToken cancellation)
        {
            var resources = JtBatchSafety.Expand(picked, ObjKey, IsJtContainer, obj => {
                if (AppearanceGeometrySource.IsAppearance(obj)) return true;
                string path, trace;
                if (!JtResourceResolver.TryResolve(obj, out path, out trace)) return false;
                if (Directory.Exists(path) && string.Equals(Path.GetExtension(path), ".cojt", StringComparison.OrdinalIgnoreCase))
                    return true;
                try { return SysFile.Exists(JtDirectBridge.ResolveFile(path)); }
                catch { return false; }
            }, obj => EnumerateJtKids(obj, onLog), (obj, ex) => SafeLog(onLog, "[JT 子项读取失败] " + ObjKey(obj) + ": " + ex.Message), cancellation);
            SafeLog(onLog, "[JT 资源展开] EquipmentPrototype/无 JT 容器展开后=" + resources.Count + " 个；每个子项使用自身绝对放置");
            return resources;
        }

        private static List<ITxObject> EnumerateJtKids(ITxObject obj, Action<string> onLog)
        {
            var kids = new List<ITxObject>(); var keys = new HashSet<string>();
            Action<ITxObject> add = child => {
                if (child != null && IsDeviceLike(child) && ObjKey(child) != ObjKey(obj) && keys.Add(ObjKey(child))) kids.Add(child);
            };
            try
            {
                var enumerable = obj as System.Collections.IEnumerable;
                if (enumerable != null) foreach (object child in enumerable) add(child as ITxObject);
            }
            catch (Exception ex) { DetailLog(onLog, "[JT 子项枚举] " + ex.Message); }
            AddPrototypeSubsetChildren(obj, add, onLog);
            if (kids.Count == 0) foreach (var child in EnumerateKids(obj)) add(child);
            // GetAllDescendants is a fallback, not a list of independent export
            // units. Remove entries under another returned resource/container.
            var direct = new List<ITxObject>();
            foreach (var child in kids)
            {
                var guard = new HashSet<string>(); bool nested = false;
                var parent = GetParentObject(child) as ITxObject;
                while (parent != null && ObjKey(parent) != ObjKey(obj) && guard.Add(ObjKey(parent)))
                {
                    if (keys.Contains(ObjKey(parent))) { nested = true; break; }
                    parent = GetParentObject(parent) as ITxObject;
                }
                if (!nested) direct.Add(child);
            }
            if (direct.Count != 0) SafeLog(onLog, "[JT 子项展开] " + obj.Name + " → " + direct.Count + " 个直接资源/子集");
            return direct;
        }

        // ── 展开：叶子设备直接加入；纯容器递归展开；静态资源兜底整体导出 ──
        // 判定逻辑（实测验证）：
        //   · 叶子设备 = 实现 ITxStorable（有 StorageObject）的对象
        //     (TxComponent/TxServoGun/TxRobot 等)——几何藏在 StorageObject 内部，
        //     需 Reload 解锁后由 EnumDeviceGeometries 枚举；它们大多也是
        //     ITxObjectCollection，若按"容器"递归展开子级，子级几何被 IsDeviceLike
        //     过滤后为空，兜底 HasGeometry(未Reload) 又返回 False → 真设备被丢弃。
        //   · 纯容器 = ITxObjectCollection 且无 ITxStorable
        //     (TxCompoundPart/TxCompoundResource/围栏/底座/柜体/夹具)
        //     → 自身不导出，递归展开子级
        //   · 根对象(TxPhysicalRoot)也实现 ITxStorable，必须排除，只递归不导出
        //   · 几何叶子(ITxGeometry)不单独作为导出单元，由所属对象统一收集
        private static List<ITxObject> SelectSceneExportRoots(IEnumerable<ITxObject> picked, CancellationToken cancellation)
        {
            var roots = new List<ITxObject>();
            var keys = new HashSet<string>();
            foreach (var item in picked)
            {
                cancellation.ThrowIfCancellationRequested();
                var candidates = item is TxPhysicalRoot ? (IEnumerable<ITxObject>)EnumerateKids(item) : new[] { item };
                foreach (var candidate in candidates)
                    if (IsDeviceLike(candidate) && keys.Add(ObjKey(candidate))) roots.Add(candidate);
            }
            return roots.FindAll(item =>
            {
                var visited = new HashSet<string> { ObjKey(item) };
                for (var parent = GetParentObject(item) as ITxObject; parent != null; parent = GetParentObject(parent) as ITxObject)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string key = ObjKey(parent);
                    if (!visited.Add(key)) break;
                    if (keys.Contains(key)) return false;
                }
                return true;
            });
        }

        private static List<ITxObject> ExpandPicked(ITxObject obj, Action<string> onLog)
        {
            var list = new List<ITxObject>();
            if (obj == null) return list;
            if (!IsDeviceLike(obj)) return list;

            // 根对象：只递归展开子级，自身不导出
            if (obj is TxPhysicalRoot)
            {
                foreach (var kid in EnumerateKids(obj))
                    list.AddRange(ExpandPicked(kid, onLog));
                return list;
            }

            // Appearance devices are also collections, but their child parts
            // belong to this placed instance and must remain one export unit.
            if (AppearanceGeometrySource.IsAppearance(obj))
            {
                list.Add(obj);
                return list;
            }

            // 叶子设备：实现 ITxStorable → 直接加入，不再当容器展开
            if (obj is ITxStorable)
            {
                list.Add(obj);
                return list;
            }

            // 纯容器（无 ITxStorable 的 ITxObjectCollection）→ 递归展开子级
            var coll = obj as ITxObjectCollection;
            if (coll != null)
            {
                foreach (var kid in EnumerateKids(obj))
                    list.AddRange(ExpandPicked(kid, onLog));
                if (list.Count > 0)
                {
                    SafeLog(onLog, "  组合展开: " + obj.Name + " → " + list.Count + " 个单元");
                    return list;
                }

                // 容器无子设备但自身含几何 → 整体导出（静态资源）
                if (HasGeometry(obj))
                {
                    list.Add(obj);
                    SafeLog(onLog, "  静态资源整体导出: " + obj.Name);
                }
                else
                {
                    SafeLog(onLog, "  skip(无几何): " + obj.Name);
                }
                return list;
            }

            // 其他非容器非几何 → 直接加入
            list.Add(obj);
            return list;
        }

        /// <summary>
        /// 枚举对象的设备类直接子级（多路径兜底）。
        /// 路径1：IEnumerable 枚举直接子级；
        /// 路径2：GetAllDescendants(TxNoTypeFilter) 全后代（某些集合不实现 IEnumerable 时兜底，
        ///        例如只有 ITxObjectCollection 的容器）。用 IsDeviceLike 过滤，仅收设备类。
        /// </summary>
        private static List<ITxObject> EnumerateKids(ITxObject obj)
        {
            var kids = new List<ITxObject>();
            if (obj == null) return kids;
            var coll = obj as ITxObjectCollection;
            if (coll == null) return kids;

            // 路径1：IEnumerable 直接子级
            try
            {
                var en = obj as System.Collections.IEnumerable;
                if (en != null)
                {
                    foreach (object k in en)
                    {
                        var itx = k as ITxObject;
                        if (itx != null && IsDeviceLike(itx)) kids.Add(itx);
                    }
                }
            }
            catch { }

            // 路径2：GetAllDescendants 全后代兜底（防中间层容器不实现 IEnumerable 断链）
            if (kids.Count == 0)
            {
                try
                {
                    var all = coll.GetAllDescendants(new TxNoTypeFilter());
                    if (all != null)
                        foreach (object o in all)
                        {
                            var itx = o as ITxObject;
                            if (itx != null && IsDeviceLike(itx)) kids.Add(itx);
                        }
                }
                catch { }
            }
            return kids;
        }

        /// <summary>
        /// 判断对象是否为可导出的设备/资源（黑名单式）：
        /// 排除操作类(ITxOperation)、焊点、坐标系、相机、注释、标注、零件外观、扫掠体、纯几何叶子。
        /// 注意：不用白名单(ITxDevice 等)，因为围栏/底座/柜体/夹具是 TxCompoundResource，
        /// 不实现 ITxDevice 但含几何、应整体导出——黑名单才能保住它们。
        /// </summary>
        private static bool IsDeviceLike(ITxObject o)
        {
            if (o == null) return false;
            // 几何一律排除：用 ITxGeometry 接口判断，
            // 因为 TxSolid 基类是 TxObjectBase 只实现 ITxGeometry（不是 TxGeometry 子类），
            // 单查 TxGeometry 会漏掉它。
            if (o is ITxGeometry) return false;
            if (o is ITxOperation) return false;
            if (o is TxWeldPoint) return false;
            if (o is TxFrame) return false;
            if (o is TxViewCamera) return false;
            if (o is TxNote) return false;
            if (o is TxLinearDimension) return false;
            if (o is TxSweptVolume) return false;
            return true;
        }

        /// <summary>唯一性键：优先 ITxObject.Id；无 Id 时必须按 COM 包装对象身份区分，名称可重复。</summary>
        private static string ObjKey(ITxObject o)
        {
            if (o == null) return "";
            try { var id = o.Id; if (!string.IsNullOrEmpty(id)) return "id:" + id; } catch { }
            return "ref:" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }

        /// <summary>
        /// 沿父容器链向上收集设备所在目录树路径（父级容器名数组，根级容器止步）。
        /// 用于在 CATIA 中按 PS 目录树归类导入的资源。
        /// 需在 PS 主线程调用。
        ///
        /// 关键：ITxObject 没有 Parent 属性（v6.5 文档确认），正确取父是
        ///   o.Collection（返回 ITxObjectCollection，即父容器）；多属性兜底
        ///   OwningObject/Owner/Container 兼容不同 SDK 版本。
        /// </summary>
        private static List<string> GetTreePath(ITxObject dev, Action<string> onLog, List<string> pathKeys = null)
        {
            var path = new List<string>();
            if (dev == null) return path;
            try
            {
                object cur = dev;
                var guard = new HashSet<string>();
                while (cur != null)
                {
                    ITxObject curObj = cur as ITxObject;
                    if (curObj == null) break;
                    string key = ObjKey(curObj);
                    if (!guard.Add(key)) break;               // 防环
                    object parent = GetParentObject(curObj);
                    if (parent == null) break;
                    ITxObject pObj = parent as ITxObject;
                    if (pObj == null) break;
                    string pName = null;
                    try { pName = pObj.Name; } catch { }
                    if (string.IsNullOrEmpty(pName)) break;
                    // 根级容器止步（PhysicalRoot/ResourceRoot/ComponentRoot 等顶层）
                    string pType = null;
                    try { pType = pObj.GetType().Name; } catch { }
                    if (pType != null &&
                        (pType.IndexOf("Root", StringComparison.OrdinalIgnoreCase) >= 0
                         || pName == "PhysicalRoot" || pName == "ResourceRoot" || pName == "ComponentRoot"))
                        break;
                    path.Insert(0, pName);
                    pathKeys?.Insert(0, ObjKey(pObj));
                    cur = parent;
                }
            }
            catch { }
            if (path.Count > 0)
                SafeLog(onLog, "  目录树: " + dev.Name + " → " + string.Join("/", path));
            return path;
        }

        /// <summary>
        /// 取 PS 对象的父容器。优先强类型 ITxObject.Collection；
        /// 再反射尝试 Parent/OwningObject/Owner/Container 多属性兜底。
        /// </summary>
        private static object GetParentObject(ITxObject o)
        {
            if (o == null) return null;
            // 1) 强类型 ITxObject.Collection → 父容器
            try
            {
                var coll = o.Collection;
                if (coll != null && !ReferenceEquals(coll, o)) return coll;
            }
            catch { }
            // 2) 反射多属性兜底（不同 SDK 版本命名不同）
            try
            {
                var t = o.GetType();
                foreach (var name in new[] { "Parent", "OwningObject", "Owner", "Container" })
                {
                    var p = t.GetProperty(name);
                    if (p != null)
                    {
                        var v = p.GetValue(o, null);
                        if (v is ITxObject && !ReferenceEquals(v, o)) return v;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>对象自身或其子树是否含几何（用于静态资源整体导出判断）。</summary>
        private static bool HasGeometry(ITxObject o)
        {
            var coll = o as ITxObjectCollection;
            if (coll == null) return false;
            try
            {
                // Include SDK geometry implementations/proxies through their interface.
                var geomFilter = new TxTypeFilter(typeof(ITxGeometry));
                var geoms = coll.GetAllDescendants(geomFilter);
                return geoms != null && geoms.Count > 0;
            }
            catch { return false; }
        }

        // ── 分组：PS 主线程枚举几何，按(设备×颜色)收集世界三角形 ──────────
        private sealed class SceneStructure
        {
            internal readonly List<(int Parent, string Name)> Nodes = new List<(int, string)>();
            internal readonly Dictionary<string, int> GeometryOwners = new Dictionary<string, int>();
            internal readonly List<TxLibraryStorage> UnitedStorages = new List<TxLibraryStorage>();

            internal void BeforeReload(ITxObject node, TxLibraryStorage storage)
            {
                if (node is ITxComponent component && component.RepresentationType == TxRepresentationType.United)
                    UnitedStorages.Add(storage);
            }
        }

        private List<DeviceData> CollectDeviceGroups(List<ITxObject> picked, string originName, Action<string> onLog,
            bool expandedAlready = false, Action<DeviceData> streamSink = null, TxTransformation extraInverse = null,
            TxTransformation originInverseOverride = null, CancellationToken cancellation = default,
            bool preferPrimitiveColors = false, bool preserveHierarchy = false, bool includePsParents = true,
            bool readFaceMaterials = true)
        {
            bool readPrimitiveColors = readFaceMaterials || preferPrimitiveColors ||
                Environment.GetEnvironmentVariable("TXTOOLS_CGR_PRIMITIVE_COLORS") == "1";
            return OnPs(delegate()
            {
                cancellation.ThrowIfCancellationRequested();
                // 1) 展开设备（无去重）
                var devices = new List<ITxObject>();
                foreach (var o in picked)
                {
                    var expanded = expandedAlready ? new List<ITxObject> { o } : ExpandPicked(o, onLog);
                    if (expanded.Count == 0)
                        SafeLog(onLog, "  skip(无可导出): " + (o != null ? o.Name : "null"));
                    devices.AddRange(expanded);
                }
                SafeLog(onLog, "[PS] 展开资源数: " + devices.Count);
                if (devices.Count == 0) return new List<DeviceData>();

                // 2) 输出坐标系：不能只减平移，原点对象可能包含旋转。
                TxTransformation originInverse = originInverseOverride;
                if (originInverse == null && !string.IsNullOrEmpty(originName))
                {
                    var lst = TxApplication.ActiveDocument.GetObjectsByName(originName);
                    if (lst != null && lst.Count > 0)
                    {
                        var lo = lst[0] as ITxLocatableObject;
                        if (lo != null)
                        {
                            originInverse = lo.AbsoluteLocation.Inverse;
                            SafeLog(onLog, "[PS] 原点: " + originName);
                        }
                    }
                }

                // 3) 每个设备按颜色分组收集三角形
                var result = new List<DeviceData>();
                foreach (var dev in devices)
                {
                    cancellation.ThrowIfCancellationRequested();
                    using var appearanceScope = new AppearanceReadScope(message => DetailLog(onLog, message));
                    var dd = new DeviceData { Name = dev.Name };
                    if (includePsParents)
                    {
                        dd.PathKeys = preserveHierarchy ? new List<string>() : null;
                        dd.Path = GetTreePath(dev, onLog, dd.PathKeys);
                    }
                    var structure = preserveHierarchy ? new SceneStructure() : null;
                    if (structure != null) structure.Nodes.Add((-1, dev.Name));

                    TxLibraryStorage st = null;
                    try
                    {
                        List<GeometryInstance> geoms = EnumDeviceGeometries(dev, ref st, onLog, appearanceScope, cancellation, structure);
                        if (geoms == null || geoms.Count == 0)
                        {
                            // 区分：无几何（对象本身就不含几何） vs 枚举失败（有 StorageObject 但拿不到）
                            bool hasAny = HasGeometry(dev);
                            if (hasAny)
                                SafeLog(onLog, "  " + dev.Name + ": 枚举几何失败(含几何但未解锁)，已跳过");
                            else
                                SafeLog(onLog, "  " + dev.Name + ": 无几何，已跳过");
                            continue;
                        }

                        bool nativeMaterials = readFaceMaterials && PsFaceMaterials.SupportsRuntime();
                        if (readFaceMaterials && !nativeMaterials)
                            SafeLog(onLog, "[逐面颜色] 当前 PS 原生库组合未适配，沿用 SDK 颜色");
                        var colorIndex = new Dictionary<(int Surface, uint Rgba), ColorGroup>();
                        var parts = structure == null ? null : new DeviceData[structure.Nodes.Count];
                        var rootData = dd;
                        const int streamBatchTriangles = 500000;
                        int bufferedTriangles = 0;
                        long totalTriangles = 0;
                        int colorFallbacks = 0;
                        long nativeTriangles = 0, paletteTriangles = 0;
                        int nativeFallbacks = 0;
                        int surfaceId = 0;
                        foreach (var instance in geoms)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (parts != null)
                            {
                                int index = structure.GeometryOwners[instance.InstanceKey];
                                dd = parts[index] ?? (parts[index] = new DeviceData
                                {
                                    Name = structure.Nodes[index].Name, ProductIndex = index,
                                    Path = rootData.Path, PathKeys = rootData.PathKeys, Hierarchy = structure.Nodes
                                });
                            }
                            var g = instance.Geometry;
                            surfaceId++;
                            byte gray = readFaceMaterials ? (byte)(PsFaceMaterials.ModelGray & 0xff) : (byte)160;
                            byte r = gray, gg2 = gray, bb2 = gray;
                            try
                            {
                                DetailLog(onLog, "[几何读取开始] " + dev.Name + "/" + surfaceId + "；" + ObjKey(g) + "；" + g.GetType().Name);
                                var a = g.Approximation;
                                DetailLog(onLog, "[几何读取完成] " + dev.Name + "/" + surfaceId + "；" + ObjKey(g));
                                var pts = a?.Points;
                                if (pts == null || pts.Length < 3) continue;
                                var primitives = a.Primitives;
                                PsFaceMaterials.Snapshot materials = null;
                                if (nativeMaterials)
                                {
                                    try
                                    {
                                        materials = PsFaceMaterials.Read(g, pts, EnumerateTriangles(primitives, pts.Length), cancellation);
                                    }
                                    catch (Exception ex) when (ex is InvalidDataException || ex is EntryPointNotFoundException ||
                                        ex is DllNotFoundException || ex is BadImageFormatException || ex is System.Runtime.InteropServices.SEHException)
                                    {
                                        DetailLog(onLog, "[逐面颜色回退] " + ObjKey(g) + "；" + ex.Message);
                                    }
                                    if (materials == null) nativeFallbacks++;
                                    else
                                    {
                                        nativeTriangles += materials.Rgba.Length;
                                        paletteTriangles += materials.PaletteTriangles;
                                    }
                                }
                                if (materials == null && !TryGeometryColor(g, onLog, ref r, ref gg2, ref bb2))
                                    colorFallbacks++;
                                var outputTransform = instance.WorldLocation;
                                if (originInverse != null) outputTransform = TxTransformation.Multiply(originInverse, outputTransform);
                                if (extraInverse != null) outputTransform = TxTransformation.Multiply(extraInverse, outputTransform);
                                int triangleIndex = 0;
                                foreach (var prim in primitives)
                                {
                                    byte pr = r, pg = gg2, pb = bb2;
                                    if (materials == null && readPrimitiveColors &&
                                        TryPrimitiveColor(prim, out byte tr, out byte tg, out byte tb))
                                    {
                                        pr = tr; pg = tg; pb = tb;
                                    }
                                    uint sdkRgba = 0xff000000u | (uint)(pr | (pg << 8) | (pb << 16));
                                    foreach (var idx in ApproximationTriangles.Indices(prim, pts.Length))
                                    {
                                        if ((totalTriangles & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                                        uint rgba = materials == null ? sdkRgba : materials.Rgba[triangleIndex];
                                        bool reverse = materials != null && materials.ReverseWinding[triangleIndex];
                                        triangleIndex++;
                                        var key = (surfaceId, rgba);
                                        if (!colorIndex.TryGetValue(key, out var primitiveGroup))
                                        {
                                            primitiveGroup = new ColorGroup
                                            {
                                                R = (byte)rgba, G = (byte)(rgba >> 8), B = (byte)(rgba >> 16),
                                                Opacity = (byte)(rgba >> 24), Surface = surfaceId,
                                                NativeWinding = materials != null
                                            };
                                            colorIndex.Add(key, primitiveGroup);
                                            dd.Colors.Add(primitiveGroup);
                                        }
                                        var p0 = outputTransform.Transform(pts[idx[0]]);
                                        var p1 = outputTransform.Transform(pts[idx[reverse ? 2 : 1]]);
                                        var p2 = outputTransform.Transform(pts[idx[reverse ? 1 : 2]]);
                                        primitiveGroup.Tris.Add(new float[]
                                        {
                                            (float)p0.X, (float)p0.Y, (float)p0.Z,
                                            (float)p1.X, (float)p1.Y, (float)p1.Z,
                                            (float)p2.X, (float)p2.Y, (float)p2.Z
                                        });
                                        bufferedTriangles++;
                                        totalTriangles++;
                                        if (streamSink != null && bufferedTriangles >= streamBatchTriangles)
                                        {
                                            streamSink(dd);
                                            dd = new DeviceData { Name = dev.Name, Path = dd.Path };
                                            colorIndex.Clear();
                                            bufferedTriangles = 0;
                                        }
                                    }
                                }
                            }
                            catch (Exception ex) when (!cancellation.IsCancellationRequested)
                            {
                                throw new InvalidOperationException("几何读取失败：" + dev.Name + "/" + surfaceId + "；" + ObjKey(g) + "。该设备未通过完整性检查", ex);
                            }
                        }
                        SafeLog(onLog, "[采集] " + dev.Name + "：" + geoms.Count + " 个几何，" + totalTriangles + " 个三角面" +
                            (colorFallbacks == 0 ? "" : "，" + colorFallbacks + " 个使用默认灰色"));
                        if (nativeMaterials)
                            SafeLog(onLog, "[逐面颜色] " + dev.Name + "：" + nativeTriangles + " 个原生材质三角面，其中 " +
                                paletteTriangles + " 个来自面组调色板；SDK 颜色回退 " + nativeFallbacks + " 个几何");
                        if (AppearanceGeometrySource.IsAppearance(dev) && totalTriangles == 0)
                            throw new InvalidOperationException("外观关联零件未提供有效三角面：" + dev.Name);
                        appearanceScope.Dispose(); // restore before any storage reload can invalidate objects
                        if (streamSink != null && bufferedTriangles > 0)
                        {
                            streamSink(dd);
                            dd = new DeviceData { Name = dev.Name, Path = dd.Path };
                            colorIndex.Clear();
                        }
                        if (parts != null)
                        {
                            foreach (var part in parts)
                                if (part != null && part.Colors.Exists(group => group.Tris.Count > 0)) result.Add(part);
                        }
                        else if (streamSink == null && dd.Colors.Count > 0) result.Add(dd);
                    }
                    finally
                    {
                        appearanceScope.Dispose();
                        if (structure != null)
                        {
                            for (int i = structure.UnitedStorages.Count - 1; i >= 0; i--)
                            {
                                try { structure.UnitedStorages[i].Reload(TxRepresentationLevel.United); }
                                catch (Exception ex) { SafeLog(onLog, "[PS restore] " + dev.Name + "：恢复表示失败：" + ex.Message); }
                            }
                        }
                        else if(st!=null)
                        {
                            var restoreWatch=System.Diagnostics.Stopwatch.StartNew();
                            SafeLog(onLog,"[PS restore] "+dev.Name+"：开始恢复 United 表示");
                            try { st.Reload(TxRepresentationLevel.United); }
                            catch(Exception restoreError){SafeLog(onLog,"[PS restore] 恢复失败："+restoreError.Message);}
                            SafeLog(onLog,"[PS restore] "+dev.Name+"：恢复调用返回，用时 "+restoreWatch.Elapsed.TotalSeconds.ToString("F1")+" 秒");
                        }
                    }
                }
                return result;
            });
        }

        private static bool TryGeometryColor(ITxGeometry geometry, Action<string> log, ref byte r, ref byte g, ref byte b)
        {
            try
            {
                if (geometry is ITxDisplayableObject displayable)
                {
                    var colors = displayable.GetColors();
                    if (colors != null && colors.Count > 0)
                    {
                        StableGeometryColor(colors, ref r, ref g, ref b);
                        return true;
                    }
                    var color = displayable.Color;
                    if (color != null && (color.Red != 0 || color.Green != 0 || color.Blue != 0))
                    {
                        r = color.Red; g = color.Green; b = color.Blue;
                        return true;
                    }
                }
                DetailLog(log, "[颜色缺失] " + ObjKey(geometry) + "；使用默认灰色 RGB=" + r);
            }
            catch (Exception ex)
            {
                DetailLog(log, "[颜色读取失败] " + ObjKey(geometry) + "；" + ex.Message);
            }
            return false;
        }

        private static IEnumerable<int[]> EnumerateTriangles(IEnumerable<TxPrimitiveData> primitives, int pointCount)
        {
            foreach (var primitive in primitives)
                foreach (var triangle in ApproximationTriangles.Indices(primitive, pointCount))
                    yield return triangle;
        }

        private static List<GeometryInstance> EnumDeviceGeometries(ITxObject dev, ref TxLibraryStorage st,
            Action<string> onLog, AppearanceReadScope appearanceScope, CancellationToken cancellation, SceneStructure structure = null)
        {
            var list = new List<GeometryInstance>();
            var rootStorable = dev as ITxStorable;
            if (rootStorable != null)
            {
                try { st = rootStorable.StorageObject as TxLibraryStorage; }
                catch (Exception ex) { SafeLog(onLog, "[Storage 读取失败] " + dev.Name + "：" + ex.Message); }
            }

            // A prototype frequently consists of nested storable subsets.  A single
            // GetAllDescendants call made before their Detailed reload sees only its
            // coarse proxy (or no child at all), which was the EquipmentPrototype loss.
            CollectGeometryChildren(dev, list, new HashSet<string>(), new HashSet<TxLibraryStorage>(), onLog,
                appearanceScope, cancellation, structure, isRoot: true);
            DetailLog(onLog, "  " + dev.Name + ": 几何 " + list.Count + " 个（Detailed，去重后）");
            return list;
        }

        private static void CollectGeometryChildren(ITxObject node, List<GeometryInstance> output,
            HashSet<string> seen, HashSet<TxLibraryStorage> loaded, Action<string> onLog,
            AppearanceReadScope appearanceScope, CancellationToken cancellation, SceneStructure structure, int owner = 0,
            bool isRoot = false)
        {
            cancellation.ThrowIfCancellationRequested();
            if (node == null || !seen.Add(ObjKey(node))) return;
            bool isAppearance = AppearanceGeometrySource.IsAppearance(node);
            if (structure != null && !isRoot &&
                (isAppearance || node is ITxComponent || node is ITxDevice ||
                 node is TxCompoundPart || node is TxCompoundResource || node is TxKinematicLink))
            {
                int parent = owner;
                owner = structure.Nodes.Count;
                structure.Nodes.Add((parent, node.Name));
            }
            void AddGeometry(GeometryInstance item)
            {
                output.Add(item);
                structure?.GeometryOwners.Add(item.InstanceKey, owner);
            }
            if (isAppearance)
            {
                var appearanceGeometry = appearanceScope.Collect(node);
                foreach (var item in appearanceGeometry)
                    if (seen.Add(item.InstanceKey)) AddGeometry(item);
                SafeLog(onLog, "[外观几何] " + node.Name + "：" + appearanceGeometry.Count +
                    " 个关联零件几何；按需显示并加载实体级后读取网格，按外观世界位置变换");
                return;
            }
            var geometry = node as ITxGeometry;
            // Kinematic links publish an aggregate proxy alongside their children;
            // preserve the children rather than exporting that uncoloured proxy twice.
            if (geometry != null && !(node is TxKinematicLink))
            {
                AddGeometry(new GeometryInstance(geometry, ObjKey(geometry)));
                return;
            }

            // Read modeling-state geometry as it currently exists in the scene.
            if (structure == null || !(node is ITxComponent component) || component.RepresentationType != TxRepresentationType.Modeling)
                GeometryEntityLoader.Load(node, loaded, message => DetailLog(onLog, message),
                    structure == null ? (Action<ITxObject, TxLibraryStorage>)null : structure.BeforeReload);

            var children = new List<ITxObject>();
            var childKeys = new HashSet<string>();
            Action<ITxObject> add = child =>
            {
                if (child != null && childKeys.Add(ObjKey(child))) children.Add(child);
            };
            if (structure != null && node is ITxObjectCollection directCollection)
            {
                try
                {
                    foreach (ITxObject child in directCollection.GetDirectDescendants(new TxNoTypeFilter())) add(child);
                }
                catch (Exception ex) { DetailLog(onLog, "[直接子项枚举] " + node.Name + "：" + ex.Message); }
            }
            try
            {
                var enumerable = node as System.Collections.IEnumerable;
                if (enumerable != null && children.Count == 0)
                    foreach (object child in enumerable) add(child as ITxObject);
            }
            catch (Exception ex)
            {
                DetailLog(onLog, "[子项枚举回退] " + node.Name + "：" + ex.Message);
            }

            // EquipmentPrototype implementations differ between PS releases.  Some
            // expose subsets through a property instead of ITxObjectCollection.  Probe
            // only conventional read-only subset names and only accept ITxObject values.
            AddPrototypeSubsetChildren(node, add, onLog);

            if (children.Count == 0)
            {
                var coll = node as ITxObjectCollection;
                if (coll != null)
                {
                    try
                    {
                        var all = coll.GetAllDescendants(new TxNoTypeFilter());
                        if (all != null)
                            foreach (ITxObject child in all)
                            {
                                var parent = structure == null ? null : GetParentObject(child) as ITxObject;
                                if (parent == null || ObjKey(parent) == ObjKey(node)) add(child);
                            }
                    }
                    catch (Exception ex) { DetailLog(onLog, "[后代枚举失败] " + node.Name + "：" + ex.Message); }
                }
            }

            foreach (var child in children)
                CollectGeometryChildren(child, output, seen, loaded, onLog, appearanceScope, cancellation, structure, owner);
            if (node is TxKinematicLink && children.Count == 0 && geometry != null)
            {
                DetailLog(onLog, "[连杆回退] " + node.Name + " 无可枚举子项，保留整体网格");
                AddGeometry(new GeometryInstance(geometry, ObjKey(geometry)));
            }
        }

        private static void AddPrototypeSubsetChildren(ITxObject node, Action<ITxObject> add, Action<string> onLog)
        {
            foreach (string member in new[] { "Subsets", "SubSets", "Subset", "EquipmentPrototype", "Prototype", "Components" })
            {
                try
                {
                    var property = node.GetType().GetProperty(member, BindingFlags.Instance | BindingFlags.Public);
                    if (property == null || property.GetIndexParameters().Length != 0) continue;
                    AddPrototypeSubsetValue(property.GetValue(node, null), add);
                }
                catch (Exception ex) { DetailLog(onLog, "[原型子集探测] " + node.Name + "." + member + "：" + ex.Message); }
            }
        }

        private static void AddPrototypeSubsetValue(object value, Action<ITxObject> add)
        {
            var objectValue = value as ITxObject;
            if (objectValue != null) { add(objectValue); return; }
            var enumerable = value as System.Collections.IEnumerable;
            if (enumerable == null) return;
            foreach (object child in enumerable) add(child as ITxObject);
        }

        /// <summary>递归遍历设备所有后代组件，无条件对每个对象 StorageObject.Reload(Detailed)。</summary>
        private static void ReloadRecursive(ITxObject node, Action<string> onLog)
        {
            if (node == null) return;

            // 当前节点 Reload(Detailed)
            try
            {
                object so = null;
                try { so = ((ITxStorable)node).StorageObject; } catch { }
                var nodeSt = so as TxLibraryStorage;
                if (nodeSt != null)
                    try { nodeSt.Reload(TxRepresentationLevel.Detailed); } catch { }
            }
            catch { }

            // 递归所有直接子组件（多路径：IEnumerable 或 GetAllDescendants 兜底）
            try
            {
                var kids = new List<ITxObject>();
                try
                {
                    foreach (object k in (System.Collections.IEnumerable)node)
                    {
                        var itx = k as ITxObject;
                        if (itx != null) kids.Add(itx);
                    }
                }
                catch { }
                if (kids.Count == 0)
                {
                    var coll = node as ITxObjectCollection;
                    if (coll != null)
                    {
                        try
                        {
                            var all = coll.GetAllDescendants(new TxNoTypeFilter());
                            if (all != null)
                                foreach (object o in all)
                                {
                                    var itx = o as ITxObject;
                                    if (itx != null) kids.Add(itx);
                                }
                        }
                        catch { }
                    }
                }
                foreach (var kid in kids)
                    if (kid != null)
                        ReloadRecursive(kid, onLog);
            }
            catch { }
        }

        // ── 写二进制 STL ────────────────────────────────────────────────
        private bool Connect(out string error)
        {
            error = null;
            try
            {
                _catia = (INFITF.Application)Marshal.GetActiveObject("CATIA.Application");
                try { _catia.Visible = true; } catch { }
                SafeLog(null, "✓ 已连接 CATIA");
                return true;
            }
            catch
            {
                _catia = null;
                error = "未检测到运行中的 CATIA V5，请先打开 CATIA";
                return false;
            }
        }

        // ── 前置确定导入目标文档：无活动文档/非 Product 文档时新建 ──────
        private void EnsureProductDocument(Action<string> onLog)
        {
            _productDoc = null;
            Document activeDoc = null;
            try { activeDoc = _catia.ActiveDocument; } catch { }
            if (activeDoc is ProductDocument existing)
            {
                _productDoc = existing;
                SafeLog(onLog, "[Catia] 使用当前 Product 文档");
            }
            else
            {
                try
                {
                    _productDoc = (ProductDocument)_catia.Documents.Add("Product");
                    SafeLog(onLog, "[Catia] 新建 Product 文档");
                }
                catch (Exception ex)
                {
                    SafeLog(onLog, "[Catia] 新建 Product 文档失败: " + ex.Message);
                    throw;
                }
            }
        }

        /// <summary>在 Products 集合里按名字找子 Product 的索引(1-based)；不存在返回 0。</summary>
        private static int FindChildIndex(Products prods, string name)
        {
            try
            {
                for (int i = 1; i <= prods.Count; i++)
                {
                    Product p = prods.Item(i);
                    string pn = null, pn2 = null;
                    try { pn = p.get_PartNumber(); } catch { }
                    try { pn2 = p.get_Name(); } catch { }
                    if ((!string.IsNullOrEmpty(pn) && string.Equals(pn, SafeFileName(name), StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(pn2) && string.Equals(pn2, SafeFileName(name), StringComparison.OrdinalIgnoreCase)))
                        return i;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// 生成父 Products 下的唯一名：若 baseName 已被占用，追加 _2/_3/... 区分标记，
        /// 避免 CATIA 同父级 Product 重名被自动改成 Product.1 之类的默认命名。
        /// </summary>
        private static string GetUniqueChildName(Products parent, string baseName)
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int cnt = 0;
            try { cnt = parent.Count; } catch { }
            for (int i = 1; i <= cnt; i++)
            {
                try
                {
                    Product ch = parent.Item(i);
                    try { existing.Add(ch.get_Name()); } catch { }
                    try { existing.Add(ch.get_PartNumber()); } catch { }
                }
                catch { }
            }
            if (!existing.Contains(baseName)) return baseName;
            for (int i = 2; i <= 999; i++)
            {
                string tryName = baseName + "_" + i;
                if (!existing.Contains(tryName)) return tryName;
            }
            return baseName + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        private static string SafeFileName(string name)
        {
            var inv = Path.GetInvalidFileNameChars();
            foreach (char c in inv) name = name.Replace(c.ToString(), "_");
            return name.Replace("(", "").Replace(")", "").Replace(" ", "_");
        }

        // Set TXTOOLS_EXPORT_VERBOSE=1 only while diagnosing a problematic PS object.
        // Normal export logs stay device-level so the UI remains responsive.
        private static void DetailLog(Action<string> cb, string msg)
        {
            if (Environment.GetEnvironmentVariable("TXTOOLS_EXPORT_VERBOSE") == "1") SafeLog(cb, msg);
        }

        private static void SafeLog(Action<string> cb, string msg)
        { if (cb != null) try { cb(msg); } catch { } }
        private static void SafeComplete(Action<bool, string> cb, bool ok, string msg)
        { if (cb != null) try { cb(ok, msg); } catch { } }
    }
}
