using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Media3D;
using Tecnomatix.Engineering;
using TxTools.Common;
using TxTools.ExportByColor;
using GeometryInstance = TxTools.ExportByColor.AppearanceGeometrySource.GeometryInstance;

namespace TxTools.TxRender
{
    // The only owner of PS objects. Access exclusively from the PS UI thread.
    internal sealed partial class PsScene : IDisposable
    {
        private readonly TxDocument document = TxApplication.ActiveDocument;
        private readonly long generation = SceneUndoScope.DocumentGeneration;

        // One pose source may drive many meshes, e.g. all JT parts of a static resource.
        private sealed class PoseSource
        {
            internal GeometryInstance Instance;
            internal ITxLocatableObject Root;
            internal ITxObject Anchor;
            internal string Id;

            internal bool Alive()
            {
                if (Instance != null) return Instance.Geometry != null && Instance.Geometry.IsValid();
                return Root is ITxObject item && item.IsValid();
            }

            internal TxTransformation Location()
            {
                if (Instance != null) return Instance.WorldLocation;
                var world = Root.AbsoluteLocation;
                if (world == null) throw new InvalidOperationException("PS 返回了空位姿。");
                return world;
            }

            internal ITxObject Target => Instance != null ? (ITxObject)Instance.Geometry : Anchor ?? (ITxObject)Root;
        }

        private readonly List<PoseSource> objects = new List<PoseSource>();
        private readonly List<(ITxObject Item, string Key)> inputs = new List<(ITxObject Item, string Key)>();
        private readonly HashSet<string> inputKeys = new HashSet<string>();
        private readonly HashSet<string> seen = new HashSet<string>();
        private readonly List<string> names = new List<string>();
        private int processedInputs;
        private AppearanceGeometrySource.ReadScope scope;
        internal readonly List<uint[]> Materials = new List<uint[]>();
        internal int MaterialCount { get; private set; }
        internal readonly List<SurfaceMesh> Meshes = new List<SurfaceMesh>();
        internal sealed class Body
        {
            public int group, first, count, parent, material = -1;
            public string name, id, key, resource, kind, owner, root;
            public bool excluded;
            public int[] color;
        }
        internal readonly List<Body> Metadata = new List<Body>();
        internal string[] Names { get; private set; }
        internal int FaceCount { get; private set; }
        internal int Skipped { get; private set; }
        internal readonly List<TxRobot> Robots = new List<TxRobot>();

        internal void CheckDocument()
        {
            if (generation != SceneUndoScope.DocumentGeneration || !Equals(document, TxApplication.ActiveDocument))
                throw new InvalidOperationException("工程已切换或重载，请重新读取。");
        }

        internal PsScene(IEnumerable<ITxObject> selected, string nativeId = null)
        {
            NativeId = nativeId;
            if (document == null) throw new InvalidOperationException("请先打开工程。");
            AppendInputs(selected, false);
            if (inputs.Count == 0) throw new InvalidOperationException("请在当前 PS 工程中选取至少一个资源或复合资源。");
        }

        internal bool HasPendingInputs => processedInputs < inputs.Count;

        // Subsequent resource input appends to the current input set; exact duplicates are ignored.
        internal int AppendInputs(IEnumerable<ITxObject> selected, bool requireNew = true)
        {
            int added = 0;
            if (selected != null)
                foreach (var item in selected)
                {
                    if (item == null) continue;
                    var key = AppearanceGeometrySource.Key(item);
                    if (!inputKeys.Add(key)) continue;
                    inputs.Add((item, key));
                    added++;
                }
            if (requireNew && added == 0)
                throw new InvalidOperationException("所选资源已在当前输入中，未重复加载。");
            return added;
        }

        private ITxObject Lookup(string id)
        {
            CheckDocument();
            return document.GetObjectById(id);
        }

        // Returns how many resource entries were added to Names by this call.
        internal int ReadSelection(CancellationToken token)
        {
            CheckDocument();
            if (SceneUndoScope.HasActiveTransaction)
                throw new InvalidOperationException("场景事务进行中，请在结束后读取模型。");
            int start = processedInputs;
            if (start >= inputs.Count) return 0;
            if (scope == null)
                scope = new AppearanceGeometrySource.ReadScope(null, ensureDocument: CheckDocument, lookup: Lookup);
            int namesBefore = names.Count;
            bool native;
            try { native = PsFaceMaterials.SupportsRuntime(); }
            catch (System.ComponentModel.Win32Exception) { native = false; }

            // Robots keep PS triangles so their current pose is sampled. Static resources
            // decode JT files concurrently in worker processes; failures fall back to PS.
            string decoder = null;
            try { decoder = JtCgrProcessBridge.ResolveDecoder(typeof(PsScene).Assembly, requireCgrWorker: false); }
            catch (Exception) { decoder = null; }
            int count = inputs.Count - start;
            var jobs = new JtJob[count];
            var prepared = new PsPrepared[count];
            int pending = 0;
            if (decoder != null)
                for (int i = start; i < inputs.Count; i++)
                {
                    if (IsCoveredByEarlierInput(i) || !TryPrepareJt(inputs[i].Item, out string source)) continue;
                    jobs[i - start] = new JtJob { Source = source };
                    pending++;
                }
            if (pending > 0)
            {
                var queue = new System.Collections.Concurrent.ConcurrentQueue<JtJob>();
                foreach (var item in jobs) if (item != null) queue.Enqueue(item);
                int workers = JtWorkers(pending);
                string decoderPath = decoder;
                for (int w = 0; w < workers; w++)
                {
                    // Blocking worker processes occupy dedicated threads instead of starving the shared pool.
                    var thread = new Thread(() =>
                    {
                        while (queue.TryDequeue(out var next))
                        {
                            try
                            {
                                if (token.IsCancellationRequested) next.Canceled = true;
                                else next.Assembly = JtThreeDXmlExport.Decode(next.Source, decoderPath, token);
                            }
                            catch (OperationCanceledException) { next.Canceled = true; }
                            catch (Exception ex) { next.Error = ex; }
                            finally { next.Done.Set(); }
                        }
                    }) { IsBackground = true, Name = "TxRender JT decoder" };
                    thread.Start();
                }
            }
            // Finish every PS reload before sampling any mesh, as detailed reloads can
            // replace wrappers in other branches.
            for (int i = start; i < inputs.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                CheckDocument();
                int slot = i - start;
                if (jobs[slot] != null || IsCoveredByEarlierInput(i)) continue;
                var root = scope.Resolve(inputs[i].Item, inputs[i].Key);
                prepared[slot] = new PsPrepared
                {
                    Groups = ExportByColorService.ReadGeometries(root, scope, token)
                };
            }

            for (int i = start; i < inputs.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                CheckDocument();
                var input = inputs[i];
                int slot = i - start;
                if (IsCoveredByEarlierInput(i))
                {
                    processedInputs = i + 1;
                    continue;
                }
                bool added = false;
                var job = jobs[slot];
                if (job != null)
                {
                    job.Done.Wait(token);
                    token.ThrowIfCancellationRequested();
                    if (job.Canceled) throw new OperationCanceledException(token);
                    var assembly = job.Assembly;
                    job.Assembly = null; // release decoded JT buffers after conversion
                    if (assembly != null)
                    {
                        var root = scope.Resolve(input.Item, input.Key);
                        try { added = AddJtResource(root, input.Key, assembly, token); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception) { added = false; }
                        if (!added) Skipped++; // PS fallback below may still add it
                    }
                    if (!added)
                        prepared[slot] = new PsPrepared
                        {
                            Groups = ExportByColorService.ReadGeometries(scope.Resolve(input.Item, input.Key), scope, token)
                        };
                }
                if (!added)
                    added = CommitPsResource(prepared[slot], input.Item, input.Key, native, token);
                processedInputs = i + 1;
            }

            CheckDocument();
            Names = names.ToArray();
            ReadToolExclusions();
            if (FaceCount == 0) throw new InvalidOperationException("所选对象展开后仍无可读取的三角面，请检查模型文件和加载状态。");
            return names.Count - namesBefore;
        }

        public void Dispose()
        {
            scope?.Dispose();
            scope = null;
        }

        private static int JtWorkers(int jobs)
        {
            int processors = JtDirectBridge.ConversionWorkers;
            long memorySlots = JtBatchSafety.AvailableMiB() * 3 / 4 / JtBatchSafety.NativeMeshMiB;
            int workers = Math.Min(processors, (int)Math.Max(1, Math.Min(int.MaxValue, memorySlots)));
            return Math.Max(1, Math.Min(jobs, workers));
        }

        private bool IsCoveredByEarlierInput(int index)
        {
            var current = inputs[index].Item;
            var visited = new HashSet<string>();
            while (current != null)
            {
                string id;
                try { id = current.Id; } catch { break; }
                if (string.IsNullOrEmpty(id) || !visited.Add(id)) break;
                for (int j = 0; j < index; j++)
                    if (inputs[j].Key == "id:" + id) return true;
                try { current = current.Collection as ITxObject; } catch { break; }
            }
            return false;
        }

        private static bool IsOpenForModeling(ITxObject item)
        {
            try { return item is ITxComponent component && component.IsOpenForModeling; }
            catch (Exception) { return false; }
        }

        private static bool ContainsRobot(ITxObject item)
        {
            if (item is ITxRobot || item is TxRobot) return true;
            if (!(item is ITxObjectCollection group)) return false;
            try
            {
                var robots = group.GetAllDescendants(new TxTypeFilter(new[] { typeof(ITxRobot), typeof(TxRobot) }));
                return robots == null || robots.Count != 0;
            }
            catch (Exception) { return true; }
        }

        private static double[] PlacementOf(ITxLocatableObject located, out bool valid)
        {
            valid = false;
            var loc = located.AbsoluteLocation;
            if (loc == null) return null;
            var o = loc.Transform(new TxVector(0, 0, 0));
            var x = loc.Transform(new TxVector(1, 0, 0));
            var y = loc.Transform(new TxVector(0, 1, 0));
            var z = loc.Transform(new TxVector(0, 0, 1));
            valid = true;
            return new[] { x.X-o.X, x.Y-o.Y, x.Z-o.Z, 0,
                y.X-o.X, y.Y-o.Y, y.Z-o.Z, 0, z.X-o.X, z.Y-o.Y, z.Z-o.Z, 0, o.X, o.Y, o.Z, 1 };
        }

        private bool TryPrepareJt(ITxObject root, out string source)
        {
            source = null;
            try
            {
                if (root == null || !root.IsValid()) return false;
                if (AppearanceGeometrySource.IsAppearance(root) || IsOpenForModeling(root) || ContainsRobot(root)) return false;
                if (!(root is ITxLocatableObject located)) return false;
                if (!JtResourceResolver.TryResolve(root, out string path, out string trace)) return false;
                if (string.IsNullOrEmpty(path) || (!System.IO.File.Exists(path) && !System.IO.Directory.Exists(path))) return false;
                source = JtDirectBridge.ResolveFile(path);
                var placement = PlacementOf(located, out bool valid);
                // Mirrored occurrences need corrected winding; let PS read them.
                if (!valid || JtDirectBridge.ValidatePlacement(placement) < 0) { source = null; return false; }
                return true;
            }
            catch (Exception) { source = null; return false; }
        }

        private bool AddJtResource(ITxObject root, string key, JtThreeDXmlExport.DecodedAssembly assembly,
            CancellationToken token)
        {
            if (assembly?.Mesh == null || assembly.Products == null || assembly.Owners == null) return false;
            var faces = assembly.Mesh.Faces;
            var vertices = assembly.Mesh.Vertices;
            if (faces.Count == 0 || vertices.Count == 0) return false;
            int ownerCount = assembly.Products.Count;
            var buckets = new SortedDictionary<int, List<int>>();
            for (int i = 0; i < faces.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var face = faces[i];
                if (face == null || face.Indices == null || face.Indices.Length != 3)
                    throw new System.IO.InvalidDataException("JT 三角面数据无效。");
                if (face.Surface <= 0 || face.Surface >= assembly.Owners.Length)
                    throw new System.IO.InvalidDataException("JT 网格缺少零件归属。");
                int owner = assembly.Owners[face.Surface];
                if ((uint)owner >= (uint)ownerCount) throw new System.IO.InvalidDataException("JT 零件归属无效。");
                if (!buckets.TryGetValue(owner, out var list)) buckets[owner] = list = new List<int>();
                list.Add(i);
            }
            double scale = assembly.MillimetersPerUnit;
            if (!(scale > 0) || double.IsNaN(scale) || double.IsInfinity(scale))
                throw new System.IO.InvalidDataException("JT 单位无效。");
            if (!(root is ITxLocatableObject located)) return false;
            int group = names.Count;
            var pose = new PoseSource { Root = located, Anchor = root, Id = root.Id };
            int before = FaceCount;
            foreach (var bucket in buckets)
            {
                token.ThrowIfCancellationRequested();
                var faceIndexes = bucket.Value;
                var remap = new Dictionary<int, int>();
                var points = new List<Point3D>();
                var indices = new List<int>(faceIndexes.Count * 3);
                var colors = new List<uint>(faceIndexes.Count);
                uint first = 0;
                bool mixed = false;
                foreach (int faceIndex in faceIndexes)
                {
                    var face = faces[faceIndex];
                    uint color = Rgb(face.R, face.G, face.B);
                    if (colors.Count == 0) first = color;
                    else if (!mixed && color != first) mixed = true;
                    colors.Add(color);
                    for (int k = 0; k < 3; k++)
                    {
                        int vi = face.Indices[k];
                        if ((uint)vi >= (uint)vertices.Count)
                            throw new System.IO.InvalidDataException("JT 网格索引越界。");
                        if (!remap.TryGetValue(vi, out int local))
                        {
                            local = points.Count;
                            remap.Add(vi, local);
                            var v = vertices[vi];
                            points.Add(new Point3D(v[0] * scale, v[1] * scale, v[2] * scale));
                        }
                        indices.Add(local);
                    }
                }
                if (indices.Count == 0) continue;
                uint[] faceColors = mixed ? colors.ToArray() : null;
                var mesh = new SurfaceMesh(group, FaceCount, points.ToArray(), indices.ToArray(), first, faceColors);
                string product = bucket.Key < ownerCount ? assembly.Products[bucket.Key].Name : null;
                if (string.IsNullOrWhiteSpace(product)) product = "JT#" + bucket.Key;
                var body = new Body
                {
                    group = group, name = product, id = root.Id, key = key + ":jt:" + bucket.Key, first = FaceCount,
                    count = mesh.Count, resource = root.Name, owner = root.Id, root = root.Id, kind = Kind(root),
                    color = new[] { (int)(first & 255), (int)(first >> 8 & 255), (int)(first >> 16 & 255) }
                };
                if (mixed)
                {
                    body.material = MaterialCount;
                    Materials.Add(faceColors);
                    MaterialCount = checked(MaterialCount + mesh.Count);
                }
                objects.Add(pose);
                Meshes.Add(mesh);
                Metadata.Add(body);
                FaceCount = checked(FaceCount + mesh.Count);
            }
            if (FaceCount == before) return false;
            IndexGroup(root);
            names.Add(root.Name);
            return true;
        }

        private sealed class PsPrepared
        {
            internal List<GeometryInstance> Groups;
        }

        private bool CommitPsResource(PsPrepared prepared, ITxObject item, string key, bool native, CancellationToken token)
        {
            var root = scope.Resolve(item, key);
            var groups = prepared?.Groups ?? new List<GeometryInstance>();
            var fallback = new Lazy<uint>(() => ColorOf(root));
            int group = names.Count;
            int before = FaceCount;
            if (groups.Count == 0) Skipped++;
            foreach (var instance in groups)
            {
                token.ThrowIfCancellationRequested();
                CheckDocument();
                if (seen.Add(instance.InstanceKey))
                    ReadGeometry(instance.Resolve(Lookup), group, fallback, native, token);
            }
            if (FaceCount == before) return false;
            IndexGroup(root);
            names.Add(root.Name);
            return true;
        }

        private void ReadGeometry(GeometryInstance instance, int group, Lazy<uint> fallback, bool native, CancellationToken token)
        {
            var geometry = instance.Geometry;
            var approximation = geometry.Approximation;
            var vertices = approximation?.Points;
            var primitives = approximation?.Primitives;
            if (vertices == null || vertices.Length < 3 || primitives == null)
            {
                Skipped++;
                return;
            }
            var points = new Point3D[vertices.Length];
            for (int i = 0; i < points.Length; i++)
            {
                var v = vertices[i];
                if (!Finite(v.X) || !Finite(v.Y) || !Finite(v.Z))
                    throw new InvalidOperationException(geometry.Name + " 包含无效坐标。");
                points[i] = new Point3D(v.X, v.Y, v.Z);
            }
            var materials = native ? ExportByColorService.ReadFaceMaterials(geometry, vertices, primitives,
                token, null, instance.InstanceKey) : null;
            uint baseColor = materials == null ? ColorOf(geometry, fallback) : 0;
            var indices = new List<int>();
            // Keep uniform meshes allocation-free for colours. Native palettes already follow SDK face order.
            List<uint> colors = null;
            uint rgb = 0;
            bool mixed = false;
            foreach (var primitive in primitives)
            {
                uint color = baseColor;
                if (materials == null && ExportByColorService.TryPrimitiveColor(primitive, out var r, out var g, out var b))
                    color = Rgb(r, g, b);
                foreach (var triangle in ApproximationTriangles.Indices(primitive, points.Length))
                {
                    int face = indices.Count / 3;
                    if ((face & 1023) == 0) token.ThrowIfCancellationRequested();
                    if (materials != null) color = materials.Rgba[face] | 0xff000000u;
                    if (face == 0) rgb = color;
                    else if (!mixed && rgb != color)
                    {
                        mixed = true;
                        if (materials == null) colors = new List<uint>(Enumerable.Repeat(rgb, face));
                    }
                    colors?.Add(color);
                    bool reverse = materials != null && materials.ReverseWinding[face];
                    indices.Add(triangle[0]);
                    indices.Add(triangle[reverse ? 2 : 1]);
                    indices.Add(triangle[reverse ? 1 : 2]);
                }
            }
            if (indices.Count == 0) { Skipped++; return; }
            var mesh = new SurfaceMesh(group, FaceCount, points, indices.ToArray(), rgb,
                mixed ? materials?.Rgba ?? colors.ToArray() : null);
            var body = new Body { group = group, name = geometry.Name, id = geometry.Id, key = instance.InstanceKey, first = FaceCount,
                count = mesh.Count, color = new[] { (int)(rgb & 255), (int)(rgb >> 8 & 255), (int)(rgb >> 16 & 255) } };
            if (mixed)
            {
                body.material = MaterialCount;
                Materials.Add(mesh.FaceColors);
                MaterialCount = checked(MaterialCount + mesh.Count);
            }
            objects.Add(new PoseSource { Instance = instance, Id = instance.InstanceKey });
            Meshes.Add(mesh);
            Metadata.Add(body);
            FaceCount = checked(FaceCount + mesh.Count);
        }

        private static uint Rgb(byte r, byte g, byte b) => 0xff000000u | (uint)(r | g << 8 | b << 16);

        private static uint ColorOf(ITxObject item, Lazy<uint> fallback = null)
        {
            byte r = 0, g = 0, b = 0;
            return ExportByColorService.TryGeometryColor(item, null, ref r, ref g, ref b)
                ? Rgb(r, g, b) : fallback?.Value ?? PsFaceMaterials.ModelGray;
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private bool Refresh(PoseSource source)
        {
            if (source.Alive()) return true;
            // A later detailed reload may replace wrappers; reacquire by stable identifier.
            try
            {
                if (source.Instance != null) source.Instance = source.Instance.Resolve(Lookup);
                else if (!string.IsNullOrEmpty(source.Id)) source.Root = Lookup(source.Id) as ITxLocatableObject;
            }
            catch (Exception) { }
            return source.Alive();
        }

        internal Matrix3D[] Poses()
        {
            CheckDocument();
            var poses = new Matrix3D[objects.Count];
            var cache = new Dictionary<PoseSource, Matrix3D>();
            for (int i = 0; i < poses.Length; i++)
            {
                var source = objects[i];
                if (!Refresh(source))
                    throw new InvalidOperationException("几何体已失效，请重新读取。");
                if (!cache.TryGetValue(source, out var pose))
                {
                    var m = source.Location();
                    double Read(int row, int col)
                    {
                        double value = m[row, col];
                        if (!Finite(value)) throw new InvalidOperationException("PS 返回了无效位姿。");
                        return value;
                    }
                    pose = new Matrix3D(Read(0, 0), Read(1, 0), Read(2, 0), 0, Read(0, 1), Read(1, 1), Read(2, 1), 0,
                        Read(0, 2), Read(1, 2), Read(2, 2), 0, Read(0, 3), Read(1, 3), Read(2, 3), 1);
                    cache[source] = pose;
                }
                poses[i] = pose;
            }
            return poses;
        }

        internal void ZoomPair(SurfaceMesh.ContactPair pair)
        {
            CheckDocument();
            var items = new TxObjectList();
            foreach (int index in new[] { pair.First, pair.Second })
            {
                if (!Refresh(objects[index])) throw new InvalidOperationException("几何体已失效，请重新读取。");
                items.Add(objects[index].Target);
            }
            TxApplication.ActiveSelection.SetItems(items);
            TxApplication.CommandsManager.ExecuteCommand("GraphicViewer.ZoomToSelection");
            TxApplication.RefreshDisplay();
        }

        internal void Select(int face, string level)
        {
            CheckDocument();
            int index = Meshes.FindIndex(m => face >= m.FirstFace && face < m.FirstFace + m.Count);
            if (index < 0 || !Refresh(objects[index])) throw new InvalidOperationException("请重新拾取有效三角面。");
            var items = new TxObjectList();
            var body = Metadata[index];
            ITxObject selected = level == "root" ? Lookup(body.root) : level == "resource" ? Lookup(body.owner) : objects[index].Target;
            if (selected == null || !selected.IsValid()) throw new InvalidOperationException("所选层级已失效，请重新读取。");
            items.Add(selected);
            TxApplication.ActiveSelection.SetItems(items);
        }
    }
}
