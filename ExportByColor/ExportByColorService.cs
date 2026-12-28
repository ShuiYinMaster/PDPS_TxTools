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
using TxTools.Common;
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

    public partial class ExportByColorService
    {
        private readonly SynchronizationContext _psCtx;
        private INFITF.Application _catia;
        private ProductDocument _productDoc;                        // 导入目标文档（RunAsync 开头确定）

        private sealed class SceneChangedException : InvalidOperationException
        {
            internal SceneChangedException(string message) : base(message) { }
        }

        // PS 2402 may reuse the document wrapper when a study is reloaded.
        private sealed class ExportScene
        {
            private readonly int threadId = Thread.CurrentThread.ManagedThreadId;
            private readonly long generation = SceneUndoScope.DocumentGeneration;
            private readonly TxDocument document = TxApplication.ActiveDocument
                ?? throw new InvalidOperationException("没有可导出的活动工程");

            internal FolderIndex Folders { get; private set; }

            internal void EnsureGeneration()
            {
                if (generation != SceneUndoScope.ObservedDocumentGeneration)
                    throw new SceneChangedException("工程已切换或重载，已停止导出");
            }

            internal void CaptureFolders(Action<string> log, CancellationToken cancellation)
            {
                Ensure();
                Folders = new FolderIndex();
                try
                {
                    foreach (ITxMainFolder main in document.MainFolders)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var type = main.FolderType;
                        if (type == TxMainFolderType.Resources || type == TxMainFolderType.Parts ||
                            type == TxMainFolderType.PartAppearances || type == TxMainFolderType.Assemblies ||
                            type == TxMainFolderType.AssignedPrototypes)
                            Folders.Index(main, log, cancellation);
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    SafeLog(log, "[目录树] 无法完整枚举 PS 文件夹，使用可读取的父级：" + ex.Message);
                }
                Ensure();
            }

            internal void Ensure()
            {
                if (Thread.CurrentThread.ManagedThreadId != threadId)
                    throw new SceneChangedException("必须在 PS 主线程读取几何");
                if (generation != SceneUndoScope.DocumentGeneration || !Equals(document, TxApplication.ActiveDocument))
                    throw new SceneChangedException("工程已切换或重载，已停止导出");
            }

            internal ITxObject ResolveJt(string id)
            {
                var item = Lookup(id);
                if (item == null || !item.IsValid() || item.Id != id)
                    throw new InvalidOperationException("JT 资源已失效，请重新拾取：" + id);
                if (IsOpenForModeling(item))
                    throw new InvalidOperationException("资源仍处于建模状态，请先结束建模。");
                return item;
            }

            internal bool CheckActive()
            {
                Ensure();
                return true;
            }

            internal ITxObject Lookup(string id)
            {
                Ensure();
                return document.GetObjectById(id);
            }
        }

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
            => OnPs(() => SelectVisible(TxApplication.ActiveDocument?.PhysicalRoot, null, onLog, default));

        // Enumerate one physical level at a time. Flattening all descendants can
        // schedule a component and its internal links as separate export jobs.
        private static List<ITxObject> SelectVisible(ITxObjectCollection root, FolderIndex folders,
            Action<string> log, CancellationToken cancellation)
        {
            var result = new List<ITxObject>();
            if (root == null) return result;
            var seen = new HashSet<string> { ObjKey(root) };
            var pending = new Stack<(ITxObjectCollection Parent, ITxObject Item)>();
            int skipped = 0;
            bool EnqueueChildren(ITxObjectCollection parent)
            {
                cancellation.ThrowIfCancellationRequested();
                var children = parent.GetDirectDescendants(new TxNoTypeFilter());
                if (children == null) return false;
                bool geometry = false, hasResources = false;
                for (int i = children.Count - 1; i >= 0; --i)
                {
                    var child = children[i];
                    if (child == null || child is ITxObjectRoot) continue;
                    if (child is ITxGeometry) geometry = true;
                    else if (IsDeviceLike(child) && (child is ITxObjectCollection || child is ITxStorable ||
                             AppearanceGeometrySource.IsAppearance(child)))
                    {
                        pending.Push((parent, child));
                        hasResources = true;
                    }
                }
                return geometry && !hasResources;
            }
            EnqueueChildren(root);
            while (pending.Count != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                var (parent, item) = pending.Pop();
                try
                {
                    if (!item.IsValid()) { skipped++; continue; }
                    var id = item.Id;
                    if (string.IsNullOrEmpty(id)) { skipped++; continue; }
                    if (!seen.Add("id:" + id)) continue;

                    bool visible = false;
                    if (item is ITxDisplayableObject display)
                    {
                        var state = display.Visibility;
                        if (state == TxDisplayableObjectVisibility.None) continue;
                        visible = state == TxDisplayableObjectVisibility.All ||
                                  state == TxDisplayableObjectVisibility.Partial;
                    }
                    if (!ReferenceEquals(parent, root)) folders?.Record(parent, item);
                    if (item is ITxStorable || AppearanceGeometrySource.IsAppearance(item))
                    {
                        if (visible) result.Add(item);
                        continue;
                    }
                    if (!(item is ITxObjectCollection group)) continue;
                    if (EnqueueChildren(group) && visible) result.Add(item);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    skipped++;
                    DetailLog(log, "[可见资源] 跳过不可读取的对象：" + ex.Message);
                }
            }
            SafeLog(log, "[PS] 可见资源 " + result.Count + " 个，不可读取或缺少标识 " + skipped + " 个");
            return result;
        }

        private sealed class EncodedDevice
        {
            public DeviceData Device;
            public SceneResource Instance;
            public string ExportName;
            public string Path;
            public string SourcePath;
            public int[] CylinderCounts;
            public byte? UniformOpacity = 255;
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

            // Native failures can terminate PS before the UI or a catch block
            // gets control. Close each write before entering the next SDK call.
            private string tracePath;
            private readonly object traceLock = new object();

            internal void StartTrace(string route, bool allVisible, bool hierarchy, Action<string> log)
            {
                try
                {
                    tracePath = TxToolsTemp.FileFor("ExportByColor", "last-cgr-export.log");
                    SysFile.WriteAllText(tracePath, DateTime.Now.ToString("s") + " " + route +
                        (allVisible ? " 全部可见" : " 手动选择") + (hierarchy ? " 保留层级" : " 无层级") +
                        Environment.NewLine, Encoding.UTF8);
                    SafeLog(log, "[导出诊断] " + tracePath);
                }
                catch { tracePath = null; }
            }

            internal void Trace(string stage, string name = null)
            {
                if (tracePath == null) return;
                lock (traceLock)
                {
                    try
                    {
                        SysFile.AppendAllText(tracePath, DateTime.Now.ToString("HH:mm:ss.fff") + " " +
                            Completed + "/" + Total + " " + stage + " " +
                            name?.Replace('\r', ' ').Replace('\n', ' ') + Environment.NewLine, Encoding.UTF8);
                    }
                    catch { tracePath = null; }
                }
            }

            internal void Report(Action<ExportProgressInfo> callback, string stage, string deviceName)
            {
                Trace(stage, deviceName);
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

        // Capture the tree before the first representation change. Between
        // devices retain only IDs and managed data, never the old SDK wrappers.
        private static List<SceneResource> SnapshotPsResources(ExportScene scene,
            List<ITxObject> picked, bool allVisible, string format, bool includePsParents,
            Action<string> log, CancellationToken cancellation, bool hybrid, TxTransformation inverse, bool staticNonRobots)
        {
            cancellation.ThrowIfCancellationRequested();
            scene.Ensure();
            if (includePsParents && (format == "CGR" || format == "3DXML"))
                scene.CaptureFolders(log, cancellation);
            var units = new List<ITxObject>();
            if (allVisible)
                units = SelectVisible(TxApplication.ActiveDocument.PhysicalRoot, scene.Folders, log, cancellation);
            else
            {
                foreach (var item in picked)
                    if (item == null || !item.IsValid()) throw new InvalidOperationException("所选资源已失效，请重新选择");
                if (format == "3DXML" && !staticNonRobots) units = SelectSceneExportRoots(picked, cancellation);
                else
                {
                    foreach (var item in picked)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        units.AddRange(ExpandWithFolders(item, log, scene.Folders));
                    }
                }
            }
            var result = new List<SceneResource>();
            var keys = new HashSet<string>();
            foreach (var unit in units)
            {
                cancellation.ThrowIfCancellationRequested();
                string key = AppearanceGeometrySource.Key(unit);
                if (!keys.Add(key)) continue;
                if (!key.StartsWith("id:", StringComparison.Ordinal))
                    throw new InvalidOperationException("资源缺少稳定标识，无法在重载后重新定位：" + unit.Name);
                var data = new DeviceData { Name = unit.Name, PathKeys = new List<string>() };
                if (scene.Folders != null) data.Path = GetTreePath(unit, log, data.PathKeys, scene.Folders);
                var resource = new SceneResource { Key = key, Data = data };
                if (hybrid) SnapshotSceneSource(unit, resource, inverse, log, cancellation, staticNonRobots);
                result.Add(resource);
            }
            scene.Ensure();
            if (result.Count == 0) throw new InvalidOperationException(allVisible ? "场景中没有可见资源可导出。" : "没有可导出的资源。");
            return result;
        }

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
            CgrBackend backend, bool reconstructCylinders, TxTransformation originLocation, CancellationToken cancellation,
            bool includePsParents, bool allVisible = false, bool staticNonRobots = false, bool manualJtCgr = false)
        {
            var scene = OnPs(() => new ExportScene());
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
                var progress = new ExportProgressState(0);
                MeshExport.Archive merged = null;
                ThreeDXmlWriter package = null;
                SceneJtBatch jtBatch = null;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (reconstructCylinders && ((format != "CGR" && format != "3DXML") || runBackend != CgrBackend.LineFace))
                        throw new ArgumentException("PS 内外圆柱重建需要使用线面编码");
                    if(format=="3DXML"&&runBackend==CgrBackend.LineFacePlanar)
                        throw new ArgumentException("逐平面兼容方案尚未接入 3DXML，请选择直出 3DXML 或直出 3DXML（线面选择）");
                    if (format != "3DXML" && format != "CGR" && format != "STL" && format != "OBJ" && format != "PLY" && format != "FBX" && format != "FBX_BINARY" && format != "FBX_ASCII")
                        throw new ArgumentException("不支持的网格格式");
                    if (format == "CGR") progress.StartTrace(manualJtCgr ? "JT → CGR" : "PS → CGR", allVisible, includePsParents, onLog);
                    progress.Trace("读取设备和目录");
                    bool hybrid = (allVisible || staticNonRobots) && (format == "CGR" || format == "3DXML");
                    if (staticNonRobots) SafeLog(onLog, "[静态 JT] 机器人采集当前姿态，其他设备优先使用 JT 文件姿态");
                    else if (hybrid) SafeLog(onLog, "[全场景] 检查设备及子机构运动学，静态资源按 JT 源文件合并转换");
                    if (hybrid && selectedOriginInverse == null && !string.IsNullOrEmpty(originName))
                        selectedOriginInverse = OnPs(() => ResolveOriginInverse(originName, onLog));
                    var devices = manualJtCgr
                        ? OnPsJt(() => SnapshotManualJtCgr(scene, picked, includePsParents, selectedOriginInverse, onLog, cancellation), cancellation)
                        : OnPs(() => SnapshotPsResources(scene, picked, allVisible, format, includePsParents,
                            onLog, cancellation, hybrid, selectedOriginInverse, staticNonRobots));
                    progress.Total = devices.Count;
                    progress.Trace("准备输出");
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
                        output = manualJtCgr ? Path.Combine(Path.GetTempPath(), "TxTools_JT_CGR_" + Guid.NewGuid().ToString("N"))
                            : Path.Combine(exportRoot, "TxTools_Export_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                        workDir = output;
                        Directory.CreateDirectory(workDir);
                    }
                    // Keep PS reloads and CATIA insertions serial. Detached JT jobs run independently.
                    int workers = hybrid || format == "CGR" ? JtDirectBridge.ConversionWorkers :
                        Environment.Is64BitProcess ? Math.Min(2, Math.Max(1, Environment.ProcessorCount / 2)) : 1;
                    progress.Report(onProgress, "准备导出", null);
                    SafeLog(onLog, "[导出] " + devices.Count + " 个设备；" + (format == "3DXML" ? "直出装配 3DXML" : format) +
                        (hybrid || format == "CGR" ? "；后台编码按 CPU 和内存动态调度" : "；编码并发 " + workers + " 路"));
                    if(format=="CGR")SafeLog(onLog,reconstructCylinders?"[CGR] 三角网格 → 内外圆柱重建 → CATIA":runBackend==CgrBackend.LineFace?"[CGR] 线面压缩：连续曲面合域，保留网格测量":"[CGR] 原有生成方案");
                    if(format=="3DXML"&&runBackend==CgrBackend.LineFace)SafeLog(onLog,"[3DXML] 线面几何：写入 CFV3 面、边及对应的选择记录");
                    var names = new ExportNames();
                    foreach (var device in devices) device.ExportName = names.Next(device.Data.Name);
                    if (format == "CGR")
                    {
                        RunCgrPipeline(scene, devices, workDir, hybrid ? null : originName, selectedOriginInverse,
                            runBackend, reconstructCylinders, onLog, progress, onProgress, ref ok, ref failed, cancellation);
                        progress.Report(onProgress, failed == 0 ? "导出完成" : "导出结束，存在失败", null);
                        SafeComplete(onComplete, ok > 0 && failed == 0,
                            ok + " 个设备已插入 CATIA，" + failed + " 个失败。CGR 保留在 " + output);
                        return;
                    }
                    if (hybrid)
                        jtBatch = new SceneJtBatch(devices, workDir, package, runBackend, reconstructCylinders, onLog, cancellation);
                    if (mergeMeshes && format != "CGR" && format != "3DXML") merged = new MeshExport.Archive(output, cancellation);
                    foreach (var device in devices)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (jtBatch != null) workers = jtBatch.MeshWorkers;
                        while (pending.Count >= workers) FinishExport(WaitForEncoding(pending.Dequeue(), cancellation), format, package, onLog, progress, onProgress, ref ok, ref failed, cancellation);
                        string name = device.ExportName;
                        bool collectionCounted=false;
                        try
                        {
                            if (device.Prototype != null)
                            {
                                bool reuse = device.Prototype.TreeOffset >= 0;
                                progress.Report(onProgress, reuse ? "复用静态实例" : "后台 JT 转换", name);
                                if (jtBatch.Ready(device, onLog, cancellation))
                                {
                                    OnPs(scene.Ensure);
                                    progress.Collected++;
                                    collectionCounted = true;
                                    jtBatch.AppendInstance(device, onLog);
                                    ok++;
                                    progress.Completed++;
                                    progress.Report(onProgress, "JT 实例已写入", name);
                                    continue;
                                }
                            }
                            progress.Report(onProgress, "采集几何", name);
                            bool submitted = false;
                            var data = CollectDeviceGroups(null, hybrid ? null : originName, message =>
                            {
                                if (message.StartsWith("[PS restore]", StringComparison.Ordinal))
                                    progress.Report(onProgress, message, name);
                                else if (message.StartsWith("[PS] 展开资源数", StringComparison.Ordinal))
                                    progress.Trace("PS 枚举几何", name);
                                else if (message.StartsWith("[采集]", StringComparison.Ordinal))
                                    progress.Trace("PS 三角面采集完成", name);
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
                                preserveHierarchy: format == "3DXML", snapshot: device.Data,
                                readFaceMaterials: format == "3DXML", scene: scene, deviceKey: device.Key);
                            if (device.Source != null && data.Count == 0)
                                throw new InvalidDataException("JT 转换失败且 PS 回退未采集到有效三角面");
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
                                        if (format == "3DXML")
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
                                            result.SourcePath = cgr;
                                            result.Path = Path.Combine(workDir, part.MemberName);
                                            result.Cfv3Stats = Cfv3Encoder.ConvertFile(cgr, result.Path, part.Identity, cancellation);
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
                        catch (SceneChangedException) { throw; }
                        catch (AppearanceGeometrySource.RestoreException) { throw; }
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
                    if (jtBatch != null) SafeLog(onLog, "[3DXML] JT 文件实际并发峰值 " + jtBatch.Peak + " 路");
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
                        if (hybrid) OnPs(scene.Ensure);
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
                    SafeComplete(onComplete, ok > 0 && failed == 0, (package?.PartCount ?? ok) + (format == "3DXML" ? " 个零件表示完成，" : " 个设备完成，") + failed + " 个失败。文件: " + output);
                }
                catch (Exception ex) when (cancellation.IsCancellationRequested && !(ex is AppearanceGeometrySource.RestoreException))
                {
                    progress.Trace("已取消");
                    SafeComplete(onComplete, false, "导出已取消");
                }
                catch (Exception ex)
                {
                    // Observe all workers before reporting completion; no orphan writes after a failed run.
                    while (pending.Count > 0) { try { pending.Dequeue().GetAwaiter().GetResult(); } catch { } }
                    SafeLog(onLog, "[详细错误] " + ex.ToString());
                    if (merged != null) { try { SafeLog(onLog, "[恢复缓存] " + merged.PreserveForRecovery()); } catch (Exception recoveryError) { SafeLog(onLog, "[恢复缓存] " + recoveryError.Message); } }
                    if (workDir != null) { try { SysFile.WriteAllText(Path.Combine(workDir, "export-error.txt"), ex.ToString(), Encoding.UTF8); } catch { } }
                    progress.Trace("导出中止", ex.GetType().Name);
                    SafeComplete(onComplete, false, ex.Message + "；详细错误及恢复缓存: " + workDir);
                }
                finally
                {
                    jtBatch?.Dispose();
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
            List<CreatedFolder> created = null;
            try
            {
                if (result.Error != null) throw result.Error;
                if (format == "CGR")
                {
                    created = new List<CreatedFolder>();
                    progress.Trace("CATIA 定位目录", result.Device.Name);
                    Product parent = _productDoc.Product;
                    Products current = parent.Products;
                    for (int i = 0; i < result.Device.Path.Count; i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        string segment = result.Device.Path[i];
                        string key = result.Device.PathKeys[i];
                        string parentKey = i == 0 ? "" : result.Device.PathKeys[i - 1];
                        parent = GetCatiaFolder(parent, current, parentKey, key, segment, created, onLog);
                        current = parent.Products;
                    }
                    if (result.Device.Path.Count > 0)
                        SafeLog(onLog, "[CATIA 目录] " + result.Device.Name + " → " + string.Join("/", result.Device.Path));
                    int before = current.Count;
                    var parentKeys = result.Device.PathKeys;
                    string ownerKey = parentKeys == null || parentKeys.Count == 0 ? "" : parentKeys[parentKeys.Count - 1];
                    catiaNames.Observe(current, ownerKey, before);
                    string deviceName = catiaNames.Next(result.Device.Name);
                    cancellation.ThrowIfCancellationRequested();
                    progress.Trace("CATIA 插入 CGR", result.Device.Name);
                    if (result.Instance != null)
                        InsertStaticCgr(parent, current, before, deviceName, result.Instance, onLog);
                    else current.AddComponentsFromFiles(new object[] { result.Path }, "All");
                    progress.Trace("CATIA 插入已返回", result.Device.Name + "，CGR 不透明度=" +
                        (result.UniformOpacity.HasValue ? result.UniformOpacity.Value + "/255" : "逐面或未知"));
                    if (current.Count != before + 1) throw new InvalidOperationException("CATIA 未添加预期的单个 CGR 组件");
                    claimedFolders.Add((ownerKey, before + 1)); // A CGR leaf cannot own a later folder's children.
                    var instance = current.Item(before + 1);
                    var prototype = result.Instance?.Prototype;
                    NameCatiaOccurrence(parent, instance, before + 1, result.Device.Name, deviceName,
                        prototype?.CatiaSource == null, onLog);
                    ApplyCatiaOpacity(instance, result.UniformOpacity, deviceName, onLog);
                    if (prototype != null && prototype.CatiaSource == null) prototype.CatiaSource = instance;
                    created = null;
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
                progress.Trace("设备失败 " + name, ex.Message);
                progress.Report(onProgress, format == "CGR" ? "CGR 导出失败" : "编码失败", name);
                SafeLog(onLog, "[设备失败] " + name + ": " + ex.Message);
                DetailLog(onLog, "[设备失败详情] " + ex);
            }
            finally { if (created != null) DiscardEmptyFolders(created, onLog); }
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
                PsCgrPipeline.BuildSnapshot(groups, path, backend, reconstructCylinders, onLog, cancellation, releaseTriangles: true);
                return path;
            }
            string staged = path + ".pending";
            try
            {
                PsCgrPipeline.BuildSnapshot(groups, staged, backend, reconstructCylinders, onLog, cancellation, releaseTriangles: true);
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
            return GenerateCgrForObject(source, outputPath, onLog, null);
        }

        internal string GenerateCgrForObject(ITxObject source, string outputPath, Action<string> onLog,
            TxTransformation toolInverse)
        {
            if (source == null) throw new ArgumentNullException("source");
            if (string.IsNullOrEmpty(outputPath)) throw new ArgumentNullException("outputPath");

            string outputDir = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrEmpty(outputDir)) throw new ArgumentException("输出路径必须包含目录", "outputPath");
            Directory.CreateDirectory(outputDir);

            var locatableSource = source as ITxLocatableObject;
            if (toolInverse == null && locatableSource != null)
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

        // Only detached identity and hierarchy cross the asynchronous JT boundary.
        private sealed class JtResource
        {
            internal string Id;
            internal bool Appearance;
            internal DeviceData Data;
        }

        private static List<JtResource> SnapshotJtResources(ExportScene scene, List<ITxObject> picked,
            bool includePsParents, Action<string> onLog, CancellationToken cancellation)
        {
            scene.Ensure();
            if (includePsParents) scene.CaptureFolders(onLog, cancellation);
            if (FindOpenJtModelingResources(picked).Count != 0)
                throw new InvalidOperationException("选中的资源仍处于建模状态。请先点击「结束建模」，再开始 JT 导出。");
            var result = new List<JtResource>();
            foreach (var item in ExpandJtPicked(picked, onLog, cancellation, scene.Folders))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!item.IsValid() || string.IsNullOrEmpty(item.Id))
                    throw new InvalidOperationException("JT 资源缺少有效标识，请重新选择");
                var data = new DeviceData { Name = item.Name, PathKeys = new List<string>() };
                if (includePsParents) data.Path = GetTreePath(item, onLog, data.PathKeys, scene.Folders);
                result.Add(new JtResource { Id = item.Id, Appearance = AppearanceGeometrySource.IsAppearance(item), Data = data });
            }
            scene.Ensure();
            return result;
        }

        // Manual JT exports bake each occurrence into its own CGR as before.
        private sealed class PendingJtConversion
        {
            internal double[] Placement;
            internal JtResource NativeFallback;
        }

        private static List<SceneResource> SnapshotManualJtCgr(ExportScene scene, List<ITxObject> picked,
            bool includePsParents, TxTransformation inverse, Action<string> log, CancellationToken cancellation)
        {
            var result = new List<SceneResource>();
            foreach (var item in SnapshotJtResources(scene, picked, includePsParents, log, cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                var device = new SceneResource { Key = "id:" + item.Id, Data = item.Data,
                    ManualJt = new PendingJtConversion { NativeFallback = item } };
                result.Add(device);
                if (item.Appearance) continue;
                try
                {
                    var source = ReadJtSource(scene.ResolveJt(item.Id), inverse);
                    device.Source = JtDirectBridge.ResolveFile(source.Path);
                    device.Opacity = source.Opacity;
                    device.ManualJt.Placement = source.Placement;
                    DetailLog(log, "[JT] " + item.Data.Name + " ← " + source.Path);
                }
                catch (SceneChangedException) { throw; }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    SafeLog(log, "[JT 回退 PS] " + item.Data.Name + "：" + ex.Message);
                }
            }
            scene.Ensure();
            if (result.Count == 0) throw new InvalidOperationException("没有可转换的设备");
            return result;
        }

        private static (string Path, string Trace, double[] Placement, byte Opacity) ReadJtSource(ITxObject device, TxTransformation originInverse)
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
                y.X-o.X, y.Y-o.Y, y.Z-o.Z, 0, z.X-o.X, z.Y-o.Y, z.Z-o.Z, 0, o.X, o.Y, o.Z, 1 }, ObjectOpacity(device));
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
            Action<ExportProgressInfo> onProgress, Action<bool, string> onComplete, CancellationToken cancellation, bool includePsParents, bool allVisible = false)
        {
            if (allVisible)
            {
                RunAsync(picked, null, "3DXML", output, false, onLog, onProgress, onComplete,
                    CgrBackend.LineFace, reconstructCylinders, originLocation, cancellation, includePsParents, true);
                return;
            }
            var scene = OnPs(() => new ExportScene());
            var originInverse = originLocation == null ? null : new TxTransformation(originLocation).Inverse;
            Task.Run(() =>
            {
                string workDir = null;
                try
                {
                    var devices = OnPsJt(() => SnapshotJtResources(scene, picked, includePsParents, onLog, cancellation), cancellation);
                    if (devices.Count == 0) throw new InvalidOperationException("没有可转换的资源");

                    string decoder = null;
                    int failed = 0;
                    var progress = new ExportProgressState(devices.Count);
                    using (var package = new ThreeDXmlWriter(output, Path.GetFileNameWithoutExtension(output), cancellation))
                    {
                        foreach (var device in devices)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            string name = device.Data.Name;
                            int before = package.PartCount;
                            try
                            {
                                var paths = device.Data;
                                progress.Report(onProgress, "解析资源 JT 路径", name);
                                bool appearance = device.Appearance;
                                JtThreeDXmlExport.DecodedAssembly assembly = null;
                                if (!appearance)
                                {
                                    try
                                    {
                                        var source = OnPsJt(() => ReadJtSource(scene.ResolveJt(device.Id), originInverse), cancellation);
                                        SafeLog(onLog, "[JT] " + name + " ← " + source.Path + "（" + source.Trace + "）");
                                        decoder = decoder ?? JtCgrProcessBridge.ResolveDecoder(typeof(ExportByColorService).Assembly,
                                            requireCgrWorker: false);
                                        assembly = JtThreeDXmlExport.Decode(source.Path, decoder, cancellation);
                                        JtDirectBridge.ApplyDisplayOpacity(assembly.Mesh, source.Opacity, cancellation);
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
                                    int offset = package.AppendResourceTree(assembly.Products, name, paths.Path, paths.PathKeys, isJt: true);
                                    JtThreeDXmlExport.AppendGeometry(package, assembly, offset, reconstructCylinders,
                                        message => DetailLog(onLog, "[" + name + "] " + message), cancellation);
                                }
                                else
                                {
                                    workDir = workDir ?? TxToolsTemp.SessionDirectory("ExportByColor", "JT-3DXML");
                                    var data = CollectDeviceGroups(null, null, onLog, true,
                                        originInverseOverride: originInverse, cancellation: cancellation, preferPrimitiveColors: true,
                                        preserveHierarchy: true, scene: scene, jtId: device.Id);
                                    if (data.Count > 0)
                                    {
                                        int offset = package.AppendResourceTree(data[0].Hierarchy, name, paths.Path, paths.PathKeys, isJt: false);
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
                            catch (SceneChangedException) { throw; }
                            catch (AppearanceGeometrySource.RestoreException) { throw; }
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
                        OnPsJt(scene.CheckActive, cancellation);
                        package.Complete();
                        SafeComplete(onComplete, true, package.PartCount + " 个零件表示 → " + package.OutputPath);
                    }
                }
                catch (Exception ex) when (cancellation.IsCancellationRequested && !(ex is AppearanceGeometrySource.RestoreException)) { SafeComplete(onComplete, false, "导出已取消"); }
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
            CgrBackend backend, bool reconstructRoundHoles, TxTransformation originLocation, CancellationToken cancellation, bool includePsParents, bool allVisible = false)
        {
            RunAsync(picked, null, "CGR", null, false, onLog, onProgress, onComplete,
                backend, reconstructRoundHoles, originLocation, cancellation, includePsParents, allVisible,
                manualJtCgr: !allVisible);
        }

        // TxColor and display overrides share the PS transparency convention.
        // Calibrate its opaque endpoint once on the PS thread, before dispatch.
        private static readonly Lazy<bool> ColorUsesAlpha = new Lazy<bool>(() =>
            new TxColor(1, 2, 3).Transparency == 1);

        private static byte DisplayOpacity(double transparency, bool usesAlpha)
        {
            if (!(transparency >= 0 && transparency <= 1)) return 255;
            double opacity = usesAlpha ? transparency : 1 - transparency;
            return (byte)Math.Round(opacity * 255, MidpointRounding.AwayFromZero);
        }

        private static byte ObjectOpacity(ITxObject obj)
        {
            try
            {
                if (!(obj is ITxDisplayableObject display)) return 255;
                double value = display.Transparency;
                // PS may report zero on a container with mixed child styles.
                if (value == 0 && obj is ITxObjectCollection) return 255;
                return DisplayOpacity(value, ColorUsesAlpha.Value);
            }
            catch { return 255; } // Some unloaded resources expose no display properties.
        }

        private static byte ColorOpacity(TxColor color)
        {
            try { return DisplayOpacity(color.Transparency, ColorUsesAlpha.Value); }
            catch { return 255; }
        }

        internal static bool TryPrimitiveColor(object primitive, out byte r, out byte g, out byte b)
            => TryPrimitiveMaterial(primitive, out r, out g, out b, out _);

        private static bool TryPrimitiveMaterial(object primitive, out byte r, out byte g, out byte b, out byte opacity)
        {
            r = g = b = 0;
            opacity = 255;
            if (primitive == null) return false;
            try
            {
                object value = null;
                var type = primitive.GetType();
                foreach (string property in new[] { "Color", "TxColor", "Appearance" })
                {
                    value = type.GetProperty(property, BindingFlags.Instance | BindingFlags.Public)?.GetValue(primitive, null);
                    if (value != null) break;
                }
                if (value != null && !(value is TxColor) && !(value is System.Drawing.Color))
                    value = value.GetType().GetProperty("Color")?.GetValue(value, null);
                if (value == null) value = type.GetMethod("GetColor", Type.EmptyTypes)?.Invoke(primitive, null);
                if (value is TxColor color)
                {
                    r = color.Red; g = color.Green; b = color.Blue; opacity = ColorOpacity(color);
                    return true;
                }
                if (value is System.Drawing.Color drawing && !drawing.IsEmpty)
                {
                    r = drawing.R; g = drawing.G; b = drawing.B; opacity = drawing.A;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static TxColor StableGeometryColor(HashSet<TxColor> colors)
        {
            // Prefer a non-black material over a black placeholder, with an
            // explicit tie-break for two materials sharing the same RGB.
            TxColor best = null;
            int bestKey = int.MaxValue;
            foreach (var color in colors)
            {
                if (color == null) continue;
                int key = (color.Red << 16) | (color.Green << 8) | color.Blue;
                if (key == 0) key = 1 << 24;
                if (key < bestKey || (key == bestKey && ColorOpacity(color) > ColorOpacity(best)))
                {
                    best = color;
                    bestKey = key;
                }
            }
            return best;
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
                if (candidate == null || !candidate.IsValid()) throw new InvalidOperationException("所选资源已失效，请重新选择");
                if (candidate is ITxComponent && seenComponents.Add(ObjKey(candidate)) && IsOpenForModeling(candidate))
                    opened.Add(candidate);
            }
            foreach (var root in picked)
            {
                if (root == null || !root.IsValid()) throw new InvalidOperationException("所选资源已失效，请重新选择");
                if (!seenRoots.Add(ObjKey(root))) continue;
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
            var scene = new ExportScene();
            var document = TxApplication.ActiveDocument;
            var selection = TxApplication.ActiveSelection;
            var previous = new List<string>();
            foreach (ITxObject item in selection.GetItems())
                if (item != null && item.IsValid() && !string.IsNullOrEmpty(item.Id)) previous.Add(item.Id);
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
                scene.Ensure();
                int remaining = 0;
                int unavailable = 0;
                foreach (string id in targetIds)
                {
                    var current = document.DoesObjectExist(id) ? scene.Lookup(id) : null;
                    if (current == null || !current.IsValid() || current.Id != id) unavailable++;
                    else if (IsOpenForModeling(current)) remaining++;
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
                if (restoreSelection)
                {
                    try
                    {
                        scene.Ensure();
                        var valid = new TxObjectList();
                        foreach (var id in previous)
                        {
                            if (!document.DoesObjectExist(id)) continue;
                            var current = scene.Lookup(id);
                            if (current != null && current.IsValid() && current.Id == id) valid.Add(current);
                        }
                        scene.Ensure();
                        TxApplication.ActiveSelection.SetItems(valid);
                    }
                    catch (Exception ex) { SafeLog(onLog, "[PS] 恢复场景选择失败：" + ex.Message); }
                }
            }
        }

        private static List<ITxObject> ExpandJtPicked(IEnumerable<ITxObject> picked, Action<string> onLog, CancellationToken cancellation, FolderIndex folders)
        {
            var resources = JtBatchSafety.Expand(picked, AppearanceGeometrySource.Key, IsJtContainer, obj => {
                if (AppearanceGeometrySource.IsAppearance(obj)) return true;
                string path, trace;
                if (!JtResourceResolver.TryResolve(obj, out path, out trace)) return false;
                if (Directory.Exists(path) && string.Equals(Path.GetExtension(path), ".cojt", StringComparison.OrdinalIgnoreCase))
                    return true;
                try { return SysFile.Exists(JtDirectBridge.ResolveFile(path)); }
                catch { return false; }
            }, obj =>
            {
                var kids = EnumerateJtKids(obj, onLog);
                if (folders != null) foreach (var child in kids) folders.Record(obj, child);
                return kids;
            }, (obj, ex) => SafeLog(onLog, "[JT 子项读取失败] " + ObjKey(obj) + ": " + ex.Message), cancellation);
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
            => ExpandWithFolders(obj, onLog, null);

        private static List<ITxObject> ExpandWithFolders(ITxObject obj, Action<string> onLog, FolderIndex folders)
        {
            var list = new List<ITxObject>();
            var expanded = new Dictionary<string, bool>();
            bool Visit(ITxObject item)
            {
                System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
                if (item == null || !IsDeviceLike(item)) return false;
                string key = AppearanceGeometrySource.Key(item);
                if (expanded.TryGetValue(key, out bool hasUnits)) return hasUnits;
                expanded.Add(key, false);
                bool root = item is TxPhysicalRoot;
                if (!root && (AppearanceGeometrySource.IsAppearance(item) || item is ITxStorable ||
                    !(item is ITxObjectCollection)))
                {
                    list.Add(item);
                    expanded[key] = true;
                    return true;
                }

                int before = list.Count;
                foreach (var child in EnumerateKids(item))
                {
                    folders?.Record(item, child);
                    hasUnits |= Visit(child);
                }
                if (!root && list.Count > before)
                    SafeLog(onLog, "  组合展开: " + item.Name + " → " + (list.Count - before) + " 个单元");
                else if (!root && !hasUnits && HasGeometry(item))
                {
                    list.Add(item);
                    hasUnits = true;
                    SafeLog(onLog, "  静态资源整体导出: " + item.Name);
                }
                expanded[key] = hasUnits;
                return hasUnits;
            }
            Visit(obj);
            return list;
        }

        /// <summary>
        /// 枚举对象的设备类直接子级（多路径兜底）。
        /// 优先枚举直接子级，不支持时再回退到全部后代。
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

            if (kids.Count == 0)
            {
                try
                {
                    var direct = coll.GetDirectDescendants(new TxNoTypeFilter());
                    if (direct != null)
                        foreach (ITxObject child in direct)
                            if (child != null && IsDeviceLike(child)) kids.Add(child);
                }
                catch { }
            }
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

        // Object-tree folders are logical containers. Their children can have
        // PhysicalRoot as Collection, so capture the folder edges before any Reload.
        private sealed class FolderIndex
        {
            private readonly Dictionary<string, (string Key, string Name)> parents =
                new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            private readonly HashSet<string> visited = new HashSet<string>(StringComparer.Ordinal);

            internal void Index(ITxFolder main, Action<string> log, CancellationToken cancellation)
            {
                // The Object Viewer is not made of TxFolder nodes only: resources,
                // stations and compound lines are non-storable collections too.
                // Index the same hierarchy top-down, without descending into leaf
                // resources (ITxStorable) or their internal geometry prototypes.
                var pending = new Stack<ITxObject>();
                Action<ITxObject, ITxObject> visit = (parent, child) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (child == null) return;
                    string parentKey = null, childKey;
                    try
                    {
                        if (parent != null) parentKey = ObjKey(parent);
                        childKey = ObjKey(child);
                    }
                    catch { return; }
                    if (childKey == parentKey) return;
                    Record(parent, child);
                    if (IsHierarchyContainer(child)) pending.Push(child);
                };
                try
                {
                    var roots = main.GetDirectDescendants(new TxNoTypeFilter());
                    if (roots == null) return;
                    foreach (ITxObject child in roots) visit(main, child);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    SafeLog(log, "[目录树] 根目录枚举失败：" + ex.Message);
                }
                while (pending.Count != 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var folder = pending.Pop();
                    string folderKey;
                    try
                    {
                        if (!folder.IsValid()) continue;
                        folderKey = ObjKey(folder);
                        if (!visited.Add(folderKey)) continue;
                        var children = ((ITxObjectCollection)folder).GetDirectDescendants(new TxNoTypeFilter());
                        if (children == null) continue;
                        foreach (ITxObject child in children) visit(folder, child);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        SafeLog(log, "[目录树] 文件夹枚举失败：" + ex.Message);
                    }
                }
            }

            internal void Record(ITxObject parent, ITxObject child)
            {
                if (parent == null || child == null) return;
                if (parent is ITxMainFolder || parent is ITxObjectRoot)
                {
                    // Explicit root boundary: an indexed object with no parent entry
                    // is complete and must not fall back to the physical prototype chain.
                    string rootChildKey = ObjKey(child);
                    if (!parents.ContainsKey(rootChildKey)) parents.Add(rootChildKey, (null, null));
                    return;
                }
                Record(ObjKey(parent), DirectoryName(parent), child);
            }

            private void Record(string key, string name, ITxObject child)
            {
                var childKey = ObjKey(child);
                if (!parents.ContainsKey(childKey))
                    parents.Add(childKey, (key, name));
            }

            internal void AppendParents(string key, HashSet<string> seen, List<string> names, List<string> keys)
            {
                while (parents.TryGetValue(key, out var parent))
                {
                    if (parent.Key == null) break;
                    if (!seen.Add(parent.Key)) break;
                    names.Add(parent.Name);
                    keys.Add(parent.Key);
                    key = parent.Key;
                }
            }

            internal bool Contains(string key) { return parents.ContainsKey(key); }
        }

        private static bool IsHierarchyContainer(ITxObject item)
        {
            if (item == null || item is ITxMainFolder || item is ITxObjectRoot || !(item is ITxObjectCollection))
                return false;
            if (item is ITxFolder) return true;
            if (item is ITxGeometry || item is ITxStorable || AppearanceGeometrySource.IsAppearance(item) ||
                !IsDeviceLike(item)) return false;
            return true;
        }

        private static string DirectoryName(ITxObject item)
        {
            string name = item.Name;
            return string.IsNullOrWhiteSpace(name) ? "未命名层级" : name.Trim();
        }

        private static List<string> GetTreePath(ITxObject dev, Action<string> onLog, List<string> pathKeys, FolderIndex folders)
        {
            var path = new List<string>();
            var seen = new HashSet<string>();
            string devKey = AppearanceGeometrySource.Key(dev);
            if (folders != null && folders.Contains(devKey))
            {
                folders.AppendParents(devKey, seen, path, pathKeys);
                path.Reverse();
                pathKeys.Reverse();
                SafeLog(onLog, "[目录树] " + dev.Name + " → " + (path.Count == 0 ? "装配根节点" : string.Join("/", path)));
                return path;
            }
            // No indexed object-tree path: fall back to the physical Collection chain.
            var current = dev;
            while (current != null)
            {
                string key = AppearanceGeometrySource.Key(current);
                if (!seen.Add(key)) break;
                if (!ReferenceEquals(current, dev))
                {
                    path.Add(DirectoryName(current));
                    pathKeys.Add(key);
                }
                var parent = GetParentObject(current) as ITxObject;
                if (parent == null || parent is ITxObjectRoot || parent is ITxMainFolder)
                {
                    folders?.AppendParents(key, seen, path, pathKeys);
                    break;
                }
                current = parent;
            }
            path.Reverse();
            pathKeys.Reverse();
            SafeLog(onLog, "[目录树] " + dev.Name + " → " + (path.Count == 0 ? "装配根节点" : string.Join("/", path)));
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
        }

        private static TxTransformation ResolveOriginInverse(string originName, Action<string> onLog)
        {
            if (string.IsNullOrEmpty(originName)) return null;
            var matches = TxApplication.ActiveDocument.GetObjectsByName(originName);
            if (matches == null || matches.Count == 0 || !(matches[0] is ITxLocatableObject origin)) return null;
            SafeLog(onLog, "[PS] 原点: " + originName);
            return origin.AbsoluteLocation.Inverse;
        }

        private List<DeviceData> CollectDeviceGroups(List<ITxObject> picked, string originName, Action<string> onLog,
            bool expandedAlready = false, Action<DeviceData> streamSink = null, TxTransformation extraInverse = null,
            TxTransformation originInverseOverride = null, CancellationToken cancellation = default,
            bool preferPrimitiveColors = false, bool preserveHierarchy = false, DeviceData snapshot = null,
            bool readFaceMaterials = true, ExportScene scene = null, string deviceKey = null, string jtId = null)
        {
            bool readPrimitiveColors = readFaceMaterials || preferPrimitiveColors ||
                Environment.GetEnvironmentVariable("TXTOOLS_CGR_PRIMITIVE_COLORS") == "1";
            return OnPs(delegate()
            {
                cancellation.ThrowIfCancellationRequested();
                scene = scene ?? new ExportScene();
                scene.Ensure();
                if (SceneUndoScope.HasActiveTransaction)
                    throw new InvalidOperationException("场景事务进行中，无法重载导出几何");
                var devices = new List<ITxObject>();
                if (jtId != null) devices.Add(scene.ResolveJt(jtId));
                else if (deviceKey != null) devices.Add(GeometryEntityLoader.Resolve(null, deviceKey, scene.Lookup));
                else
                {
                    foreach (var selected in picked)
                    {
                        var o = GeometryEntityLoader.Resolve(selected, null, scene.Lookup);
                        if (expandedAlready) devices.Add(o);
                        else devices.AddRange(ExpandPicked(o, onLog));
                    }
                }
                SafeLog(onLog, "[PS] 展开资源数: " + devices.Count);
                if (devices.Count == 0) return new List<DeviceData>();

                // 2) 输出坐标系：不能只减平移，原点对象可能包含旋转。
                TxTransformation originInverse = originInverseOverride ?? ResolveOriginInverse(originName, onLog);

                // 3) 每个设备按颜色分组收集三角形
                var result = new List<DeviceData>();
                foreach (var dev in devices)
                {
                    cancellation.ThrowIfCancellationRequested();
                    scene.Ensure();
                    var appearanceScope = new AppearanceReadScope(message => DetailLog(onLog, message),
                        ensureDocument: scene.Ensure, lookup: scene.Lookup) { VisibleOnly = true };
                    string deviceName = snapshot?.Name ?? dev.Name;
                    var dd = new DeviceData { Name = deviceName };
                    if (snapshot != null)
                    {
                        dd.Path = snapshot.Path;
                        dd.PathKeys = snapshot.PathKeys;
                    }
                    var structure = preserveHierarchy ? new SceneStructure() : null;
                    if (structure != null) structure.Nodes.Add((-1, deviceName));

                    try
                    {
                        // Reload may replace dev and discard its display override.
                        byte deviceOpacity = readFaceMaterials ? ObjectOpacity(dev) : (byte)255;
                        List<GeometryInstance> geoms = EnumDeviceGeometries(dev, onLog, appearanceScope, cancellation, structure);
                        scene.Ensure();
                        if (geoms == null || geoms.Count == 0)
                        {
                            // Reload may have invalidated dev. Do not probe its old
                            // wrapper again just to refine a diagnostic message.
                            SafeLog(onLog, "  " + dd.Name + (appearanceScope.HiddenCount > 0
                                ? "：没有可见几何，已跳过" : "：未采集到可读取的几何，已跳过"));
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
                        foreach (var collected in geoms)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var instance = collected.Resolve(scene.Lookup);
                            // Loading a sibling may have replaced or blanked this entity.
                            if (appearanceScope.SkipHidden(instance.Appearance) || appearanceScope.SkipHidden(instance.Geometry))
                                continue;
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
                                DetailLog(onLog, "[几何读取开始] " + deviceName + "/" + surfaceId + "；" + instance.InstanceKey + "；" + g.GetType().Name);
                                var a = g.Approximation;
                                DetailLog(onLog, "[几何读取完成] " + deviceName + "/" + surfaceId + "；" + instance.InstanceKey);
                                var pts = a?.Points;
                                if (pts == null || pts.Length < 3) continue;
                                var primitives = a.Primitives;
                                PsFaceMaterials.Snapshot materials = null;
                                if (nativeMaterials)
                                {
                                    materials = ReadFaceMaterials(g, pts, primitives, cancellation, onLog, instance.InstanceKey);
                                    if (materials == null) nativeFallbacks++;
                                    else
                                    {
                                        nativeTriangles += materials.Rgba.Length;
                                        paletteTriangles += materials.PaletteTriangles;
                                    }
                                }
                                byte displayOpacity = readFaceMaterials ? ObjectOpacity(instance.Appearance ?? g) : (byte)255;
                                if (readFaceMaterials && instance.Appearance != null && displayOpacity == 255)
                                    displayOpacity = ObjectOpacity(g);
                                if (displayOpacity == 255) displayOpacity = deviceOpacity;
                                byte geometryOpacity = 255;
                                if (materials == null && !TryGeometryMaterial(g, onLog, ref r, ref gg2, ref bb2, out geometryOpacity))
                                    colorFallbacks++;
                                var outputTransform = instance.WorldLocation;
                                if (originInverse != null) outputTransform = TxTransformation.Multiply(originInverse, outputTransform);
                                if (extraInverse != null) outputTransform = TxTransformation.Multiply(extraInverse, outputTransform);
                                int triangleIndex = 0;
                                foreach (var prim in primitives)
                                {
                                    byte pr = r, pg = gg2, pb = bb2, pa = geometryOpacity;
                                    if (materials == null && readPrimitiveColors &&
                                        TryPrimitiveMaterial(prim, out byte tr, out byte tg, out byte tb, out byte ta))
                                    {
                                        pr = tr; pg = tg; pb = tb; pa = ta;
                                    }
                                    uint sdkRgba = ((uint)pa << 24) | (uint)(pr | (pg << 8) | (pb << 16));
                                    foreach (var idx in ApproximationTriangles.Indices(prim, pts.Length))
                                    {
                                        if ((totalTriangles & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                                        uint rgba = materials == null ? sdkRgba : materials.Rgba[triangleIndex];
                                        if (displayOpacity != 255 && (rgba >> 24) == 255)
                                            rgba = (rgba & 0xffffffu) | ((uint)displayOpacity << 24);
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
                                            dd = new DeviceData { Name = deviceName, Path = dd.Path };
                                            colorIndex.Clear();
                                            bufferedTriangles = 0;
                                        }
                                    }
                                }
                            }
                            catch (Exception ex) when (!cancellation.IsCancellationRequested)
                            {
                                throw new InvalidOperationException("几何读取失败：" + deviceName + "/" + surfaceId + "；" + instance.InstanceKey + "。该设备未通过完整性检查", ex);
                            }
                        }
                        SafeLog(onLog, "[采集] " + deviceName + "：" + surfaceId + " 个几何，" + totalTriangles + " 个三角面" +
                            (appearanceScope.HiddenCount == 0 ? "" : "，跳过 " + appearanceScope.HiddenCount + " 个隐藏对象或分支") +
                            (colorFallbacks == 0 ? "" : "，" + colorFallbacks + " 个使用默认灰色"));
                        if (nativeMaterials)
                            SafeLog(onLog, "[逐面颜色] " + deviceName + "：" + nativeTriangles + " 个原生材质三角面，其中 " +
                                paletteTriangles + " 个来自面组调色板；SDK 颜色回退 " + nativeFallbacks + " 个几何");
                        if (AppearanceGeometrySource.IsAppearance(dev) && surfaceId > 0 && totalTriangles == 0)
                            throw new InvalidOperationException("外观关联零件未提供有效三角面：" + deviceName);
                        if (streamSink != null && bufferedTriangles > 0)
                        {
                            streamSink(dd);
                            dd = new DeviceData { Name = deviceName, Path = dd.Path };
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
                        bool restore = appearanceScope.HasLevelChanges;
                        if (restore) SafeLog(onLog, "[PS restore] " + deviceName + "：开始恢复原始表示");
                        appearanceScope.Dispose();
                        if (restore) SafeLog(onLog, "[PS restore] " + deviceName + "：原始表示已恢复");
                    }
                }
                return result;
            });
        }

        internal static PsFaceMaterials.Snapshot ReadFaceMaterials(ITxGeometry geometry, TxVector[] points,
            IEnumerable<TxPrimitiveData> primitives, CancellationToken cancellation, Action<string> log, string key)
        {
            try
            {
                return PsFaceMaterials.Read(geometry, points, EnumerateTriangles(primitives, points.Length), cancellation);
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is EntryPointNotFoundException ||
                ex is DllNotFoundException || ex is BadImageFormatException || ex is System.Runtime.InteropServices.SEHException)
            {
                DetailLog(log, "[逐面颜色回退] " + key + "；" + ex.Message);
                return null;
            }
        }

        internal static bool TryGeometryColor(ITxObject geometry, Action<string> log, ref byte r, ref byte g, ref byte b)
            => TryGeometryMaterial(geometry, log, ref r, ref g, ref b, out _);

        private static bool TryGeometryMaterial(ITxObject geometry, Action<string> log, ref byte r, ref byte g, ref byte b, out byte opacity)
        {
            opacity = 255;
            try
            {
                if (geometry is ITxDisplayableObject displayable)
                {
                    TxColor color = null;
                    try
                    {
                        var colors = displayable.GetColors();
                        if (colors != null) color = StableGeometryColor(colors);
                    }
                    catch (Exception ex) { DetailLog(log, "[颜色集合读取失败] " + ex.Message); }
                    if (color == null) color = displayable.Color;
                    if (color != null)
                    {
                        r = color.Red; g = color.Green; b = color.Blue;
                        opacity = ColorOpacity(color);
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

        internal static List<GeometryInstance> ReadGeometries(ITxObject root, AppearanceReadScope scope,
            CancellationToken cancellation) => EnumDeviceGeometries(root, null, scope, cancellation);

        private static List<GeometryInstance> EnumDeviceGeometries(ITxObject dev,
            Action<string> onLog, AppearanceReadScope appearanceScope, CancellationToken cancellation, SceneStructure structure = null)
        {
            var list = new List<GeometryInstance>();
            string name = dev.Name;

            // A prototype frequently consists of nested storable subsets.  A single
            // GetAllDescendants call made before their Detailed reload sees only its
            // coarse proxy (or no child at all), which was the EquipmentPrototype loss.
            CollectGeometryChildren(dev, list, new HashSet<string>(), onLog,
                appearanceScope, cancellation, structure, isRoot: true);
            DetailLog(onLog, "  " + name + ": 几何 " + list.Count + " 个（去重后）");
            return list;
        }

        private static void CollectGeometryChildren(ITxObject node, List<GeometryInstance> output,
            HashSet<string> seen, Action<string> onLog,
            AppearanceReadScope appearanceScope, CancellationToken cancellation, SceneStructure structure, int owner = 0,
            bool isRoot = false)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            cancellation.ThrowIfCancellationRequested();
            if (node == null || !seen.Add(AppearanceGeometrySource.Key(node))) return;
            if (appearanceScope.SkipHidden(node)) return;
            bool isAppearance = AppearanceGeometrySource.IsAppearance(node);
            if (!isAppearance && node is ITxStorable && (!(node is ITxGeometry) || node is TxKinematicLink))
            {
                node = appearanceScope.Load(node);
                if (appearanceScope.SkipHidden(node)) return;
            }
            int firstGeometry = output.Count;
            int firstNode = structure?.Nodes.Count ?? 0;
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
                if (structure != null && output.Count == firstGeometry && structure.Nodes.Count > firstNode)
                    structure.Nodes.RemoveAt(firstNode);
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

            var children = new List<(ITxObject Object, string Key)>();
            var childKeys = new HashSet<string>();
            Action<ITxObject> add = child =>
            {
                if (child == null) return;
                string key = ObjKey(child);
                if (childKeys.Add(key)) children.Add((child, key));
            };
            if (node is ITxObjectCollection directCollection)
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
                                var parent = structure == null && !appearanceScope.VisibleOnly ? null : GetParentObject(child) as ITxObject;
                                if (parent == null || ObjKey(parent) == ObjKey(node)) add(child);
                            }
                    }
                    catch (Exception ex) { DetailLog(onLog, "[后代枚举失败] " + node.Name + "：" + ex.Message); }
                }
            }

            foreach (var child in children)
            {
                cancellation.ThrowIfCancellationRequested();
                if (seen.Contains(child.Key)) continue;
                var current = appearanceScope.Resolve(child.Object, child.Key);
                CollectGeometryChildren(current, output, seen, onLog, appearanceScope, cancellation, structure, owner);
            }
            if (node is TxKinematicLink && children.Count == 0 && geometry != null && appearanceScope.CanUseAggregate(node))
            {
                DetailLog(onLog, "[连杆回退] " + node.Name + " 无可枚举子项，保留整体网格");
                AddGeometry(new GeometryInstance(geometry, ObjKey(geometry)));
            }
            if (structure != null && output.Count == firstGeometry && structure.Nodes.Count > firstNode)
                structure.Nodes.RemoveRange(firstNode, structure.Nodes.Count - firstNode);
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
            catiaNames = new CatiaOccurrenceNames();
            catiaFolders.Clear();
            claimedFolders.Clear();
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

        // Internal components are owned by the current CATProduct. Bind PS identities
        // once; the same visible name may occur under every station in the line.
        private readonly Dictionary<(string Parent, string Key), Product> catiaFolders =
            new Dictionary<(string, string), Product>();
        private readonly HashSet<(string Parent, int Index)> claimedFolders = new HashSet<(string, int)>();

        private sealed class CreatedFolder
        {
            internal string ParentKey, Key;
            internal Products Siblings;
            internal int Index;
            internal Product Component;
        }

        private Product GetCatiaFolder(Product parent, Products current, string parentKey, string key, string segment,
            List<CreatedFolder> created, Action<string> onLog)
        {
            var identity = (parentKey, key);
            if (catiaFolders.TryGetValue(identity, out var cached)) return cached;

            string stem = CatiaDisplayName(segment);
            int before = current.Count;
            catiaNames.Observe(current, parentKey, before);
            bool siblingConflict = false;
            for (int i = 1; i <= before; i++)
            {
                Product child = current.Item(i);
                string label = null;
                try { label = child.get_Name(); } catch { }
                if (!string.Equals(label, stem, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ReadCatiaPartNumber(child), stem, StringComparison.OrdinalIgnoreCase)) continue;
                siblingConflict = true;
                if (claimedFolders.Contains((parentKey, i)) || HasCatiaShape(child) == true) continue;
                // Reuse existing components without renaming a reference that may
                // already be used elsewhere in the user's active document.
                claimedFolders.Add((parentKey, i));
                catiaFolders.Add(identity, child);
                return child;
            }

            string error = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                string number = attempt == 0 ? catiaNames.FolderNumber(stem) : catiaNames.Next(stem);
                string label = siblingConflict || attempt > 0 ? number : stem;
                // Products.AddNewProduct(iPartNumber) creates an internal component.
                // Keep the hierarchy in the same document as the pasted CGR instances.
                try { current.AddNewProduct(number); }
                catch (Exception ex)
                {
                    error = ex.Message;
                    // CATIA can report a COM error after appending the component.
                    if (current.Count == before) continue;
                }
                if (current.Count != before + 1)
                    throw new InvalidOperationException("CATIA 目录新增数量异常：" + number);
                int index = before + 1;
                var component = current.Item(index);
                if (!TryNameCatiaChild(parent, component, index, number, label, out error))
                {
                    if (current.Count != index || component.Products.Count != 0)
                        throw new InvalidOperationException("CATIA 目录状态已变化，无法重试：" + error);
                    current.Remove(index);
                    if (current.Count != before) throw new InvalidOperationException("CATIA 未撤回空目录：" + number);
                    continue;
                }
                created.Add(new CreatedFolder { ParentKey = parentKey, Key = key, Siblings = current,
                    Index = index, Component = component });
                catiaFolders.Add(identity, component);
                claimedFolders.Add((parentKey, index));
                SafeLog(onLog, "[CATIA 部件] " + segment + " → " + number + " (" + label + ")");
                return component;
            }
            throw new InvalidOperationException("CATIA 无法创建内部部件：" + stem + "，" + error);
        }

        private void DiscardEmptyFolders(List<CreatedFolder> created, Action<string> log)
        {
            // A failed paste must not leave an empty path. Only undo this insertion's
            // own newly appended, still-empty components, from the leaf upwards.
            for (int i = created.Count - 1; i >= 0; i--)
            {
                var folder = created[i];
                try
                {
                    if (folder.Siblings.Count != folder.Index || folder.Component.Products.Count != 0 ||
                        !ReferenceEquals(folder.Siblings.Item(folder.Index), folder.Component)) break;
                    folder.Siblings.Remove(folder.Index);
                    catiaFolders.Remove((folder.ParentKey, folder.Key));
                    claimedFolders.Remove((folder.ParentKey, folder.Index));
                }
                catch (Exception ex) { SafeLog(log, "[CATIA 空部件清理] " + ex.Message); break; }
            }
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
