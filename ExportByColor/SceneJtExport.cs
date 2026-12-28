using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ProductStructureTypeLib;
using Tecnomatix.Engineering;

namespace TxTools.ExportByColor
{
    public partial class ExportByColorService
    {
        private sealed class SceneResource
        {
            internal string Key;
            internal DeviceData Data;
            internal string ExportName;
            internal PendingJtConversion ManualJt;
            internal string Source;
            internal byte Opacity = 255;
            internal double[] Placement;
            internal ScenePrototype Prototype;
        }

        // Check the whole export unit, including mechanisms nested under a static assembly.
        // A passive joint or link is sufficient; driving axes alone miss coupled devices.
        private static bool RequiresSceneGeometry(ITxObject item, CancellationToken cancellation)
        {
            if (RequiresNativePose(item)) return true;
            if (!(item is ITxObjectCollection group)) return false;
            var filter = new TxTypeFilter(new[] { typeof(ITxComponent), typeof(ITxDevice),
                typeof(ITxKinematicsModellable), typeof(TxJoint), typeof(TxKinematicLink),
                typeof(ITxPartAppearance), typeof(ITxSkidAppearance) });
            foreach (ITxObject child in group.GetAllDescendants(filter))
            {
                cancellation.ThrowIfCancellationRequested();
                if (RequiresNativePose(child)) return true;
            }
            return false;
        }

        private static bool RequiresNativePose(ITxObject item)
        {
            if (item == null || !item.IsValid() || item is TxJoint || item is TxKinematicLink ||
                AppearanceGeometrySource.IsAppearance(item) || IsOpenForModeling(item)) return true;
            if (item is ITxKinematicsModellable mechanism &&
                (mechanism.IsOpenForKinematicsModeling || mechanism.Joints.Count != 0 || mechanism.Links.Count != 0))
                return true;
            return item is ITxDevice device && (device.DrivingJoints.Count != 0 || !(item is ITxKinematicsModellable));
        }

        private static bool ContainsRobot(ITxObject item)
        {
            if (item is ITxRobot || item is TxRobot) return true;
            if (!(item is ITxObjectCollection group)) return false;
            var robots = group.GetAllDescendants(new TxTypeFilter(new[] { typeof(ITxRobot), typeof(TxRobot) }));
            return robots == null || robots.Count != 0;
        }

        private static void SnapshotSceneSource(ITxObject item, SceneResource resource, TxTransformation inverse,
            Action<string> log, CancellationToken cancellation, bool staticNonRobots)
        {
            try
            {
                if (staticNonRobots)
                {
                    if (AppearanceGeometrySource.IsAppearance(item) || IsOpenForModeling(item) || ContainsRobot(item)) return;
                }
                else if (RequiresSceneGeometry(item, cancellation)) return;
                var source = ReadJtSource(item, inverse);
                var m = source.Placement;
                if (JtDirectBridge.ValidatePlacement(m) < 0) return; // Reflections require corrected winding.
                resource.Placement = new[] { m[0], m[1], m[2], m[4], m[5], m[6],
                    m[8], m[9], m[10], m[12], m[13], m[14] };
                resource.Source = JtDirectBridge.ResolveFile(source.Path);
                resource.Opacity = source.Opacity;
                DetailLog(log, "[静态 JT] " + resource.Data.Name + " ← " + resource.Source);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && !(ex is SceneChangedException))
            {
                SafeLog(log, "[场景采集] " + resource.Data.Name + "：" + ex.Message);
            }
        }

        private sealed class ScenePrototype
        {
            internal string Source;
            internal byte Opacity = 255;
            internal string Cgr;
            internal double[] BakedPlacement;
            internal int[] CylinderCounts;
            internal byte? UniformOpacity;
            internal long MemoryMiB;
            internal readonly TaskCompletionSource<bool> Conversion = new TaskCompletionSource<bool>();
            internal Exception Failure;
            internal List<(int Parent, string Name)> Products;
            internal readonly List<(int Index, ThreeDXmlWriter.PartTicket Ticket)> Parts =
                new List<(int, ThreeDXmlWriter.PartTicket)>();

            // Only the STA coordinator touches the published instances.
            internal Product CatiaSource;
            internal int TreeOffset = -1;
        }

        // CGR occurrences are released as soon as their source is converted.
        // 3DXML uses the same workers but attaches its representation tickets in tree order.
        private sealed class SceneJtBatch : IDisposable
        {
            private readonly LinkedList<ScenePrototype> waiting = new LinkedList<ScenePrototype>();
            private readonly List<ScenePrototype> sources = new List<ScenePrototype>();
            private readonly List<Task> workers = new List<Task>();
            private readonly int processors = JtDirectBridge.ConversionWorkers;
            private long budget, reserved;
            private int active;
            internal int Peak { get; private set; }
            internal readonly SceneCgrQueue Cgr;

            // PS collection stays on its UI thread. Only detached triangle buffers can be encoded here.
            internal int MeshWorkers
            {
                get
                {
                    lock (waiting)
                    {
                        long memorySlots = JtBatchSafety.AvailableMiB() * 3 / 4 / JtBatchSafety.NativeMeshMiB;
                        return (int)Math.Max(1, Math.Min(processors - active, memorySlots));
                    }
                }
            }
            private readonly CancellationTokenSource stop;
            private readonly string directory, decoder;
            private readonly ThreeDXmlWriter package;
            private readonly CgrBackend backend;
            private readonly bool reconstruct;

            internal SceneJtBatch(List<SceneResource> resources, string directory, ThreeDXmlWriter package,
                CgrBackend backend, bool reconstruct, Action<string> log, CancellationToken cancellation)
            {
                this.directory = directory;
                this.package = package;
                this.backend = backend;
                this.reconstruct = reconstruct;
                var jobs = new Dictionary<string, ScenePrototype>(StringComparer.OrdinalIgnoreCase);
                int instances = 0;
                foreach (var resource in resources)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (resource.Source == null) continue;
                    string key = resource.ManualJt == null ? resource.Opacity + "|" + resource.Source : resource.ExportName;
                    if (!jobs.TryGetValue(key, out var job))
                    {
                        job = new ScenePrototype { Source = resource.Source, Opacity = resource.Opacity, MemoryMiB = JtBatchSafety.EstimateMiB(resource.Source),
                            BakedPlacement = resource.ManualJt?.Placement, Cgr = Path.Combine(directory, resource.ExportName + ".cgr") };
                        jobs.Add(key, job);
                        waiting.AddLast(job);
                        sources.Add(job);
                    }
                    resource.Prototype = job;
                    instances++;
                }
                int count = Math.Min(waiting.Count, processors);
                budget = JtBatchSafety.AvailableMiB() * 3 / 4;
                SafeLog(log, $"[导出分流] PS 采集 {resources.Count - instances} 个，JT {instances} 个实例，" +
                    $"{jobs.Count} 个转换任务，可用逻辑处理器 {JtDirectBridge.AvailableProcessors}，JT 调度 {count} 路，初始内存预算 {budget} MiB");
                try
                {
                    if (count != 0) decoder = JtCgrProcessBridge.ResolveDecoder(typeof(ExportByColorService).Assembly, package == null);
                }
                catch (FileNotFoundException ex)
                {
                    SafeLog(log, "[全部改用 PS 采集] " + ex.Message);
                    foreach (var resource in resources) resource.Prototype = null;
                    count = 0;
                }
                if (package == null) Cgr = new SceneCgrQueue(resources);
                if (count == 0) return;
                stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                try
                {
                    // Decoder and CGR processes have blocking waits. Leave the shared thread pool
                    // available for asynchronous pipe drains, part encoding and PS mesh work.
                    for (int i = 0; i < count; i++)
                        workers.Add(Task.Factory.StartNew(Work, CancellationToken.None,
                            TaskCreationOptions.LongRunning, TaskScheduler.Default));
                }
                catch { Dispose(); throw; }
            }

            private ScenePrototype TakeNext()
            {
                lock (waiting)
                {
                    while (waiting.Count != 0 && !stop.IsCancellationRequested)
                    {
                        budget = Math.Max(budget, JtBatchSafety.AvailableMiB() * 3 / 4);
                        long free = JtBatchSafety.FreeBudgetMiB(budget, reserved);
                        var node = waiting.First;
                        while (node != null && node.Value.MemoryMiB > free) node = node.Next;
                        if (node == null)
                        {
                            Monitor.Wait(waiting, 500);
                            continue;
                        }
                        waiting.Remove(node);
                        reserved += node.Value.MemoryMiB;
                        Peak = Math.Max(Peak, ++active);
                        return node.Value;
                    }
                    return null;
                }
            }

            private void Work()
            {
                ScenePrototype job;
                while ((job = TakeNext()) != null)
                {
                    try
                    {
                        var token = stop.Token;
                        if (package == null)
                        {
                            var counts = JtCgrProcessBridge.ConvertForCatia(job.Source, directory, decoder, job.Cgr,
                                job.BakedPlacement, backend, reconstruct, null, 0, token, job.BakedPlacement == null,
                                job.Opacity, out job.UniformOpacity);
                            if (reconstruct) job.CylinderCounts = counts;
                            continue;
                        }
                        var assembly = JtThreeDXmlExport.Decode(job.Source, decoder, token);
                        JtDirectBridge.ApplyDisplayOpacity(assembly.Mesh, job.Opacity, token);
                        job.Products = assembly.Products;
                        int partWorkers;
                        lock (waiting) partWorkers = Math.Max(1, processors / (active + waiting.Count));
                        JtThreeDXmlExport.EncodeGeometry(assembly, backend, reconstruct, directory, (index, encode) =>
                        {
                            var ticket = package.PreparePart(job.Products[index].Name, null);
                            lock (job.Parts) job.Parts.Add((index, ticket));
                            File.WriteAllBytes(Path.Combine(directory, ticket.MemberName), encode(ticket.Identity));
                        }, null, token, partWorkers);
                        job.Parts.Sort((a, b) => a.Index.CompareTo(b.Index));
                        if (job.Parts.Count == 0) throw new InvalidDataException("JT 没有有效三角面");
                    }
                    catch (Exception ex)
                    {
                        job.Failure = ex;
                        foreach (var part in job.Parts) TryDeleteTemporary(Path.Combine(directory, part.Ticket.MemberName), null);
                        job.Parts.Clear();
                        job.Products = null;
                    }
                    finally
                    {
                        lock (waiting)
                        {
                            reserved -= job.MemoryMiB;
                            active--;
                            Monitor.PulseAll(waiting);
                        }
                        job.Conversion.TrySetResult(job.Failure == null);
                        Cgr?.PublishSource(job);
                    }
                }
            }

            internal bool Ready(SceneResource resource, Action<string> log, CancellationToken cancellation)
            {
                var job = resource.Prototype;
                if (job == null) return false;
                job.Conversion.Task.Wait(cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (job.Failure == null) return true;
                SafeLog(log, "[JT 回退 PS] " + resource.ExportName + "：" + job.Failure.Message);
                return false;
            }

            internal void AppendInstance(SceneResource resource, Action<string> log)
            {
                var job = resource.Prototype;
                var data = resource.Data;
                if (job.TreeOffset >= 0)
                {
                    package.AppendResourceInstance(job.TreeOffset, data.Name, data.Path, data.PathKeys, resource.Placement);
                    return;
                }
                job.TreeOffset = package.AppendResourceTree(job.Products, data.Name, data.Path, data.PathKeys,
                    isJt: true, placement: resource.Placement);
                foreach (var part in job.Parts)
                {
                    part.Ticket.ProductIndex = job.TreeOffset + part.Index;
                    string path = Path.Combine(directory, part.Ticket.MemberName);
                    package.AddEncodedPart(part.Ticket, path);
                    TryDeleteTemporary(path, log);
                }
                job.Products = null;
                job.Parts.Clear();
            }

            public void Dispose()
            {
                if (stop == null) { Cgr?.Dispose(); return; }
                stop.Cancel();
                lock (waiting) Monitor.PulseAll(waiting);
                Task.WaitAll(workers.ToArray());
                Cgr?.Dispose();
                foreach (var job in sources)
                {
                    foreach (var part in job.Parts) TryDeleteTemporary(Path.Combine(directory, part.Ticket.MemberName), null);
                }
                stop.Dispose();
            }
        }

        private static bool? HasCatiaShape(Product instance)
        {
            // Do not force-load geometry. An unavailable shape API is inconclusive.
            Product reference = instance;
            try { reference = instance.ReferenceProduct ?? instance; } catch { }
            try
            {
                return reference.HasAMasterShapeRepresentation() || reference.GetNumberOfShapes() > 0;
            }
            catch { return null; }
        }

        private static bool IsEmptyCatiaComponent(Product instance)
        {
            if (HasCatiaShape(instance) != false) return false;
            try { return instance.Products.Count == 0; }
            catch { return false; }
        }

        private void InsertStaticCgr(Product parent, Products children, int before, string name,
            SceneResource resource, Action<string> log)
        {
            var job = resource.Prototype;
            if (job.CatiaSource != null)
            {
                try
                {
                    var selection = _productDoc.Selection;
                    try
                    {
                        selection.Clear();
                        selection.Add(job.CatiaSource);
                        selection.Copy();
                        selection.Clear();
                        selection.Add(parent);
                        selection.Paste();
                    }
                    finally { selection.Clear(); }
                }
                catch (Exception ex) { SafeLog(log, "[CATIA 复用] " + name + "：" + ex.Message); }
            }
            // A paste can append a blank component even when the COM call succeeds.
            // Only discard a new empty leaf if its source has a confirmed shape.
            if (job.CatiaSource != null && children.Count == before + 1)
            {
                var pasted = children.Item(before + 1);
                if (IsEmptyCatiaComponent(pasted) && HasCatiaShape(job.CatiaSource) == true)
                {
                    children.Remove(before + 1);
                    if (children.Count != before) throw new InvalidOperationException("CATIA 未撤回空粘贴：" + name);
                    SafeLog(log, "[CATIA 复用] " + name + " 粘贴后缺少几何，重新插入原 CGR");
                }
            }
            // CATIA may throw after a successful paste. Never add a second occurrence in that case.
            if (children.Count == before)
            {
                try { children.AddComponentsFromFiles(new object[] { job.Cgr }, "All"); }
                catch when (children.Count == before + 1)
                {
                    if (HasCatiaShape(children.Item(before + 1)) != true)
                    {
                        if (IsEmptyCatiaComponent(children.Item(before + 1))) children.Remove(before + 1);
                        throw;
                    }
                }
                if (job.CatiaSource != null && children.Count == before + 1 &&
                    IsEmptyCatiaComponent(children.Item(before + 1)) && HasCatiaShape(job.CatiaSource) == true)
                {
                    children.Remove(before + 1);
                    throw new InvalidOperationException("重新插入 CGR 后仍缺少几何：" + name);
                }
            }
            if (children.Count != before + 1) throw new InvalidOperationException("CATIA 未添加预期的单个 CGR 组件");
            var instance = children.Item(before + 1);
            try
            {
                instance.Position.SetComponents(Array.ConvertAll(resource.Placement, value => (object)value));
            }
            catch
            {
                children.Remove(before + 1);
                throw;
            }
        }
    }
}
