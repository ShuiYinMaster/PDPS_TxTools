using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ProductStructureTypeLib;
using Tecnomatix.Engineering;

namespace TxTools.ExportByColor
{
    public partial class ExportByColorService
    {
        private CatiaOccurrenceNames catiaNames;

        // Only the CATIA STA allocates names. Include the first occurrence and avoid
        // repeatedly enumerating thousands of existing siblings across the COM boundary.
        private sealed class CatiaOccurrenceNames
        {
            private readonly HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, int> counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, int> scanned = new Dictionary<string, int>();

            internal void Observe(Products children, string key, int count)
            {
                scanned.TryGetValue(key, out int before);
                if (before > count) before = 0;
                for (int i = before + 1; i <= count; i++)
                {
                    var child = children.Item(i);
                    try { used.Add(child.get_Name()); } catch { }
                    try { used.Add(child.get_PartNumber()); } catch { }
                }
                scanned[key] = count;
            }

            // Reference numbers must also be unique across different station branches.
            // The visible instance label, in contrast, need only be unique among siblings.
            internal string FolderNumber(string stem) => used.Add(stem) ? stem : Next(stem);

            internal string Next(string name)
            {
                string stem = CatiaDisplayName(name);
                if (string.IsNullOrWhiteSpace(stem)) stem = "Product";
                counters.TryGetValue(stem, out int number);
                string value;
                do { value = stem + "_" + (++number).ToString("D3", System.Globalization.CultureInfo.InvariantCulture); }
                while (!used.Add(value));
                counters[stem] = number;
                return value;
            }
        }

        private void NameCatiaOccurrence(Product parent, Product instance, int index, string original,
            string name, bool newReference, Action<string> log)
        {
            // PartNumber is shared by all pasted occurrences. Only their Name can vary.
            string error = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) name = catiaNames.Next(original);
                if (TryNameCatiaChild(parent, instance, index, newReference ? name : null, name, out error))
                {
                    SafeLog(log, "[CATIA 实例] " + original + " → " + name);
                    return;
                }
            }
            throw new InvalidOperationException("CATIA 已插入组件，但编号写入失败：" + name + "，" + error);
        }

        private static bool TryNameCatiaChild(Product parent, Product instance, int index,
            string number, string label, out string error)
        {
            // V5 stores the instance name on the parent's reference. Check the actual
            // occurrence again through the assembly tree, not just the write proxy.
            Product target = instance;
            try { target = parent.ReferenceProduct.Products.Item(index) ?? instance; } catch { }
            error = null;
            if (number != null && ReadCatiaPartNumber(instance) != number)
            {
                error = TrySetCatiaPartNumber(target, instance, number);
                if (error != null) return false;
            }
            foreach (var candidate in ReferenceEquals(target, instance) ? new[] { instance } : new[] { target, instance })
            {
                try
                {
                    candidate.set_Name(label);
                    if (VerifyCatiaChild(parent, index, number, label, out error)) return true;
                }
                catch (Exception ex) { error = ex.Message; }
                if (TrySetCatiaName(candidate, label, out error) &&
                    VerifyCatiaChild(parent, index, number, label, out error)) return true;
            }
            return false;
        }

        private static bool VerifyCatiaChild(Product parent, int index, string number, string label, out string error)
        {
            try
            {
                Product actual = parent.Products.Item(index);
                string name = actual.get_Name();
                string part = ReadCatiaPartNumber(actual);
                if (name == label && (number == null || part == number)) { error = null; return true; }
                error = "期望 " + (number ?? part) + " (" + label + ")，读回 " + part + " (" + name + ")";
            }
            catch (Exception ex) { error = ex.Message; }
            return false;
        }

        private static string TrySetCatiaPartNumber(Product target, Product instance, string name)
        {
            var candidates = new List<Product>();
            Action<Product> add = value =>
            {
                if (value != null && !candidates.Exists(item => ReferenceEquals(item, value))) candidates.Add(value);
            };
            add(instance);
            add(target);
            try { add(target.ReferenceProduct); } catch { }
            try { add(instance.ReferenceProduct); } catch { }
            string error = null;
            foreach (Product candidate in candidates)
            {
                try { candidate.set_PartNumber(name); }
                catch (Exception ex) { error = ex.Message; continue; }
                string actual = ReadCatiaPartNumber(target) ?? ReadCatiaPartNumber(instance) ?? ReadCatiaPartNumber(candidate);
                if (string.Equals(actual, name, StringComparison.Ordinal)) return null;
                error = "产品编号未生效：" + name + "，读回=" + (actual ?? "空");
            }
            return error ?? "未能写入产品编号：" + name;
        }

        // CATIA can retain an opaque occurrence style after loading or pasting
        // a CGR. Never force one opacity onto a multi-material transparency map.
        private void ApplyCatiaOpacity(Product instance, byte? uniformOpacity, string name, Action<string> log)
        {
            if (uniformOpacity == 255) return;
            if (!uniformOpacity.HasValue)
            {
                SafeLog(log, "[透明度] " + name + "：保留 CGR 逐面材质，未覆盖实例透明度");
                return;
            }
            int expected = uniformOpacity.Value;
            try
            {
                var selection = _productDoc.Selection;
                selection.Clear();
                try
                {
                    selection.Add(instance);
                    if (selection.Count2 != 1)
                        throw new InvalidOperationException("未能单独选中新插入的实例");
                    var properties = selection.VisProperties;
                    properties.SetRealOpacity(expected, 1);
                    var status = properties.GetVisibleOpacity(out int actual);
                    if (status != INFITF.CatVisPropertyStatus.catVisPropertyDefined || actual != expected)
                        throw new InvalidOperationException("CATIA 可见不透明度读回 " + actual + "（" + status + "）");
                    SafeLog(log, "[透明度] " + name + "：CATIA 可见不透明度 " + actual + "/255");
                }
                finally { selection.Clear(); }
            }
            catch (Exception ex)
            {
                // Keep a successfully placed CGR. Do not retry insertion or
                // apply the override to the shared reference or its parent.
                SafeLog(log, "[透明度警告] " + name + "：预期不透明度 " + expected + "/255，" + ex.Message);
            }
        }

        private static string ReadCatiaPartNumber(Product product)
        {
            if (product == null) return null;
            try { return product.get_PartNumber(); } catch { return null; }
        }

        private static bool TrySetCatiaName(Product product, string name, out string error)
        {
            error = null;
            if (product == null) { error = "Product 为空"; return false; }
            try
            {
                product.GetType().InvokeMember("Name", BindingFlags.SetProperty, null, product, new object[] { name });
                string actual = null;
                try { actual = product.get_Name(); } catch { }
                if (actual == name) return true;
                error = "CATIA 未接受名称：" + name + "，读回=" + (actual ?? "空");
                return false;
            }
            catch (Exception ex) { error = ex.GetBaseException().Message; return false; }
        }

        // CATIA object names accept spaces, parentheses and Unicode. Only replace
        // control/path-invalid characters and cap length; do not "file-systemise"
        // user-visible hierarchy names.
        internal static string CatiaDisplayName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "Unnamed";
            var text = new StringBuilder();
            foreach (char c in value.Trim())
                text.Append(char.IsControl(c) || "/\\:*?\"<>|".IndexOf(c) >= 0 ? '_' : c);
            string name = text.ToString().Trim(' ', '.');
            if (name.Length == 0) return "Unnamed";
            if (name.Length > 80) name = name.Substring(0, 80).TrimEnd(' ', '.');
            return name.Length == 0 ? "Unnamed" : name;
        }

        // Exactly one result per occurrence. A failed JT source sends all of its
        // occurrences back to PS, where their current poses can differ.
        private sealed class SceneCgrQueue : IDisposable
        {
            internal readonly BlockingCollection<SceneResource> Native = new BlockingCollection<SceneResource>();
            internal readonly BlockingCollection<EncodedDevice> Ready = new BlockingCollection<EncodedDevice>();
            private readonly Dictionary<ScenePrototype, List<SceneResource>> occurrences =
                new Dictionary<ScenePrototype, List<SceneResource>>();
            private int remaining;

            internal SceneCgrQueue(List<SceneResource> resources)
            {
                foreach (var device in resources)
                {
                    var source = device.Prototype;
                    if (source == null) { Native.Add(device); continue; }
                    if (!occurrences.TryGetValue(source, out var list))
                        occurrences.Add(source, list = new List<SceneResource>());
                    list.Add(device);
                }
                remaining = occurrences.Count;
                if (remaining == 0) Native.CompleteAdding();
            }

            internal void PublishSource(ScenePrototype source)
            {
                foreach (var device in occurrences[source])
                {
                    if (source.Failure != null) Native.Add(device);
                    else Ready.Add(new EncodedDevice { Device = device.Data, ExportName = device.ExportName,
                        Instance = device.ManualJt == null ? device : null, Path = source.Cgr, CylinderCounts = source.CylinderCounts,
                        UniformOpacity = source.UniformOpacity });
                }
                if (Interlocked.Decrement(ref remaining) == 0) Native.CompleteAdding();
            }

            public void Dispose()
            {
                Native.Dispose();
                Ready.Dispose();
            }
        }

        // Called on the CATIA STA. Never Send to PS between ready items: the UI thread
        // may be inside a long representation reload or triangle collection.
        private void RunCgrPipeline(ExportScene scene, List<SceneResource> devices, string workDir,
            string originName, TxTransformation inverse, CgrBackend backend, bool reconstruct,
            Action<string> log, ExportProgressState progress, Action<ExportProgressInfo> onProgress,
            ref int ok, ref int failed, CancellationToken cancellation)
        {
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (var batch = new SceneJtBatch(devices, workDir, null, backend, reconstruct, log, stop.Token))
            {
                var queue = batch.Cgr;
                var producer = Task.Factory.StartNew(() =>
                {
                    try
                    {
                        ProduceNativeCgr(scene, batch, workDir, originName, inverse, backend, reconstruct,
                            log, progress, onProgress, stop.Token);
                        // Native is closed by the last JT publisher and all PS encoders have drained.
                        queue.Ready.CompleteAdding();
                    }
                    catch (Exception ex)
                    {
                        queue.Ready.Add(new EncodedDevice { Error = ex });
                        throw;
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                try
                {
                    foreach (var result in queue.Ready.GetConsumingEnumerable(cancellation))
                    {
                        if (result.Device == null) throw result.Error;
                        scene.EnsureGeneration();
                        progress.Collected++;
                        if (result.Error == null && result.Path == null)
                        {
                            progress.Completed++;
                            progress.Report(onProgress, "无有效三角面，已跳过", result.ExportName);
                            continue;
                        }
                        if (result.CylinderCounts != null)
                            SafeLog(log, $"[圆柱 CGR] {result.ExportName} 内孔 {result.CylinderCounts[0]}，外圆柱 {result.CylinderCounts[1]}");
                        progress.Report(onProgress, "CATIA 插入", result.ExportName);
                        FinishExport(result, "CGR", null, log, progress, onProgress, ref ok, ref failed, cancellation);
                    }
                    cancellation.ThrowIfCancellationRequested();
                    if (progress.Completed != devices.Count) throw new InvalidDataException("CGR 导出结果数量不完整");
                    SafeLog(log, "[CGR] JT 文件实际并发峰值 " + batch.Peak + " 路");
                }
                finally
                {
                    stop.Cancel();
                    try { producer.GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }
        }

        private void ProduceNativeCgr(ExportScene scene, SceneJtBatch batch, string workDir, string originName,
            TxTransformation inverse, CgrBackend backend, bool reconstruct, Action<string> log,
            ExportProgressState progress, Action<ExportProgressInfo> onProgress, CancellationToken cancellation)
        {
            var pending = new List<Task>();
            void DrainOne()
            {
                int index = Task.WaitAny(pending.ToArray(), cancellation);
                pending[index].GetAwaiter().GetResult();
                pending.RemoveAt(index);
            }
            try
            {
                foreach (var device in batch.Cgr.Native.GetConsumingEnumerable(cancellation))
                {
                    while (pending.Count >= batch.MeshWorkers) DrainOne();
                    string name = device.ExportName;
                    var result = new EncodedDevice { Device = device.Data, ExportName = name };
                    if (device.Prototype?.Failure != null)
                        SafeLog(log, "[JT 回退 PS] " + name + "：" + device.Prototype.Failure.Message);
                    progress.Report(onProgress, "采集几何", name);
                    try
                    {
                        var data = CollectDeviceGroups(null, originName, message =>
                        {
                            if (message.StartsWith("[PS restore]", StringComparison.Ordinal))
                                progress.Report(onProgress, message, name);
                            SafeLog(log, message);
                        }, true, originInverseOverride: inverse, cancellation: cancellation, snapshot: device.Data,
                            preferPrimitiveColors: device.ManualJt != null, jtId: device.ManualJt?.NativeFallback.Id,
                            scene: scene, deviceKey: device.Key);
                        foreach (var part in data) device.Data.Colors.AddRange(part.Colors);
                    }
                    catch (SceneChangedException) { throw; }
                    catch (AppearanceGeometrySource.RestoreException) { throw; }
                    catch (Exception ex) when (!cancellation.IsCancellationRequested) { result.Error = ex; }

                    long triangles = 0;
                    foreach (var group in device.Data.Colors)
                    {
                        if (group.Tris.Count == 0) continue;
                        if (triangles == 0) result.UniformOpacity = group.Opacity;
                        else if (result.UniformOpacity != group.Opacity) result.UniformOpacity = null;
                        triangles += group.Tris.Count;
                    }
                    if (result.Error != null || triangles == 0)
                    {
                        if (result.Error == null && (device.Source != null || device.ManualJt != null))
                            result.Error = new InvalidDataException("JT 转换失败且 PS 回退未采集到有效三角面");
                        batch.Cgr.Ready.Add(result);
                        continue;
                    }
                    if (triangles > 500000) while (pending.Count != 0) DrainOne();
                    progress.Report(onProgress, reconstruct ? "圆柱重建" : "后台 CGR 编码", name);
                    pending.Add(Task.Run(() =>
                    {
                        try
                        {
                            result.Path = BuildCgr(device.Data.Colors, name, workDir, message =>
                            {
                                if (message.StartsWith("[PS stage]", StringComparison.Ordinal) ||
                                    message.StartsWith("[PS cylinders]", StringComparison.Ordinal))
                                    SafeLog(log, "[" + name + "] " + message);
                                else DetailLog(log, "[" + name + "] " + message);
                            }, backend, reconstruct, cancellation);
                        }
                        catch (Exception ex) { result.Error = ex; }
                        finally { device.Data.Colors.Clear(); }
                        batch.Cgr.Ready.Add(result);
                    }));
                    if (triangles > 500000) DrainOne();
                }
            }
            finally { Task.WaitAll(pending.ToArray()); }
        }
    }
}
