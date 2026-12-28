using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TxTools.ExportByColor
{
    // Native STEP (AP214) encoder.
    // Input is the line-face preprocessed state: welded, oriented triangles plus the
    // reconstructed analytic cylinders. Faces are rebuilt as a B-Rep solid:
    //   planar domains  -> PLANE + EDGE_LOOP (LINE edges shared by both neighbours)
    //   cylinder walls  -> CYLINDRICAL_SURFACE + seam + circular or polygonal rims
    //   other triangles -> their own PLANE faces (facet fallback)
    // Unclosed components remain separate surface models and contribute no solid volume.
    public sealed class StepLineFacePart
    {
        public string Id;
        public string Name;
        public List<float[]> Vertices = new List<float[]>();
        public List<int[]> Triangles = new List<int[]>();
        public List<int> TriangleSurface = new List<int>();
        // Low to high bytes: red, green, blue, opacity. No entry means unstyled.
        public readonly Dictionary<int, uint> SurfaceRgba = new Dictionary<int, uint>();
        public Dictionary<int, StepLineFaceCylinder> Cylinders = new Dictionary<int, StepLineFaceCylinder>();
    }

    public sealed class StepLineFaceCylinder
    {
        public int Surface;
        public double[] Axis;
        public double[] RimA;
        public double[] RimB;
        public double Radius;
        public bool External;
        public bool TrimmedRimA;
        public bool TrimmedRimB;
    }

    public sealed class StepLineFaceOptions
    {
        public double PlaneToleranceMm = 0.12;
        public double PlaneNormalDegrees = 1.0;
        public double CylinderToleranceMm = 0.05;
        public double RimToleranceMm = 0.05;
        public double WeldToleranceMm = 0.001;
        // Coincident boundary vertices of tessellated CAD often arrive a few microns
        // apart (float32 rounding). Snap them before topology is built, otherwise the
        // residual micro edges form self-crossing sliver loops that STEP readers reject.
        public double VertexSnapToleranceMm = 0.01;
        // Sliver triangles carry unreliable normals (a needle can report a reversed one).
        // When a coplanar domain is at least this large (mm2), decide sliver membership by
        // plane distance alone so stray degenerate faces do not reach the STEP reader.
        // Clusters of slivers smaller than this keep the normal test and stay separate.
        public double SliverHostAreaMm2 = 1.0;
        public double RimCircleToleranceMm = 0.02;
        public bool PromoteCylinderRims = true;
        public bool KeepInferredCaps = true;
        public bool AllowUnsupportedCaps;
        public int CoordinateDecimals = 6;
        public int DirectionDecimals = 10;
    }

    public sealed class StepLineFaceResult
    {
        public int Parts, Solids, Faces, PlanarFaces, CylinderFaces, ConeFaces, FacetFaces, Edges, VertexCount;
        public int SurfaceFaces, DegenerateFaces, RepairedSolids, OpenShells;
        public long Bytes;

        public string Summary
        {
            get
            {
                return "实体 " + Solids + "，面 " + Faces + "（平面 " + PlanarFaces + "，圆柱 " + CylinderFaces +
                    "，圆锥 " + ConeFaces + "，折面 " + FacetFaces + "），边 " + Edges + "，顶点 " + VertexCount +
                    (RepairedSolids == 0 ? "" : "；其中推断补面实体 " + RepairedSolids + " 个，请核对尺寸和孔位") +
                    (OpenShells == 0 ? "" : "；未补底开放壳 " + OpenShells + " 个") +
                    (SurfaceFaces == 0 ? "" : "；另有 " + SurfaceFaces + " 个开放面，非实体") +
                    (DegenerateFaces == 0 ? "" : "；忽略零面积面 " + DegenerateFaces);
            }
        }
    }

    public static partial class StepLineFaceEncoder
    {
        private sealed class FaceRec
        {
            public uint? Rgba;
            public bool Omit;
            public int A, B, C;
            public int Surface;
            public double[] Normal;
            public double Area;
            public bool Sliver;
            public double[] Centroid;
        }

        private struct HalfEdge
        {
            public int A, B;
            // 0 = segment; +/-1 = oriented arc, or a full circle when A == B.
            public int CircleDir;
        }

        private sealed class CircleSpec
        {
            public double[] Center;
            public double[] Axis;
            public double[] Ref;
            public double Radius;
            public int StartVertex, EndVertex;
        }

        private sealed class ConeSpec
        {
            public double[] Origin;
            public double[] Axis;
            public double[] Ref;
            public double Radius;
            public double SemiAngle;
            public bool SameSense;
        }

        private sealed class Loop
        {
            public readonly List<HalfEdge> Edges = new List<HalfEdge>();
            public bool IsOuter;
        }

        private sealed class ResolvedCylinder
        {
            public int Surface;
            public double[] Origin;
            public double[] Axis;
            public double Height;
            public double Radius;
        }

        private sealed class Domain
        {
            public uint? Rgba;
            public bool IsCylinder;
            public readonly List<int> Faces = new List<int>();
            public double[] Normal;
            public double[] Origin;
            public double[] RefDirection;
            public bool SameSense = true;
            public ResolvedCylinder Cylinder;
            public readonly List<Loop> Loops = new List<Loop>();
            public Loop RimA, RimB;
            public int SeamBottom, SeamTop;
            public bool ResampleRims;
            public bool IsCone;
            public ConeSpec Cone;
            public bool Consumed;
            public int FaceEntityId;
        }

        private sealed class EdgeRec
        {
            public int V0, V1;
            public int Forward, Backward;
            public int EntityId;
            public int FirstDomain = -1;
            public CircleSpec Circle;
        }

        private sealed class ShellData
        {
            public int InferredLoops;
            public readonly List<int> CapStarts = new List<int>();
            public readonly HashSet<int> UnsupportedCaps = new HashSet<int>();
            public ShellData Original;
            public readonly List<ShellData> JoinedWalls = new List<ShellData>();
            public readonly List<ResolvedCylinder> BoreSurfaces = new List<ResolvedCylinder>();
            public List<double[]> Coords;
            public List<int[]> Triangles;
            public List<int> Surfaces;
        }

        // Result of splitting canonical triangles into closed manifold shells. Faces that
        // belong to open sheets or to components whose non-manifold edges cannot be split
        // into clean shells are counted here instead of aborting the whole part.
        private sealed class ShellPartition
        {
            public readonly List<ShellData> Shells = new List<ShellData>();
            public readonly List<ShellData> Sheets = new List<ShellData>();
            public int OpenEdges;
            public int NonManifoldEdges;
        }

        private struct VertexKey : IEquatable<VertexKey>
        {
            private readonly float _x, _y, _z;
            internal VertexKey(float x, float y, float z)
            {
                _x = x == 0f ? 0f : x;
                _y = y == 0f ? 0f : y;
                _z = z == 0f ? 0f : z;
            }
            public bool Equals(VertexKey other) { return _x == other._x && _y == other._y && _z == other._z; }
            public override bool Equals(object obj) { return obj is VertexKey && Equals((VertexKey)obj); }
            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = _x.GetHashCode();
                    hash = (hash * 397) ^ _y.GetHashCode();
                    hash = (hash * 397) ^ _z.GetHashCode();
                    return hash;
                }
            }
        }

        private struct TriangleKey : IEquatable<TriangleKey>
        {
            private readonly int _a, _b, _c;
            internal TriangleKey(int a, int b, int c) { _a = a; _b = b; _c = c; }
            public bool Equals(TriangleKey other) { return _a == other._a && _b == other._b && _c == other._c; }
            public override bool Equals(object obj) { return obj is TriangleKey && Equals((TriangleKey)obj); }
            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = _a;
                    hash = (hash * 397) ^ _b;
                    hash = (hash * 397) ^ _c;
                    return hash;
                }
            }
        }

        private sealed class StepText
        {
            private struct Entry
            {
                internal string Line;      // own entity, or null for a spliced block
                internal StepText Block;   // independently numbered block (worker output)
                internal int Offset;       // parent-local entity count before the block
            }
            internal readonly List<int> SurfaceModels = new List<int>();
            private readonly List<KeyValuePair<int, uint>> _finishes = new List<KeyValuePair<int, uint>>();
            internal uint? SheetRgba;
            internal void Paint(int entity, uint? rgba)
            {
                if (rgba.HasValue) _finishes.Add(new KeyValuePair<int, uint>(entity, rgba.Value));
            }
            internal void WritePresentation(int context)
            {
                if (_finishes.Count == 0) return;
                var styles = new Dictionary<uint, int>();
                var items = new List<int>();
                foreach (var entry in _finishes)
                {
                    uint color = entry.Value;
                    int style;
                    if (!styles.TryGetValue(color, out style))
                    {
                        int rgb = Add("COLOUR_RGB(''," + Number((color & 255) / 255.0, 8) + "," +
                            Number(((color >> 8) & 255) / 255.0, 8) + "," + Number(((color >> 16) & 255) / 255.0, 8) + ")");
                        int fill = Add("FILL_AREA_STYLE_COLOUR('',#" + rgb + ")");
                        int area = Add("FILL_AREA_STYLE('',(#" + fill + "))");
                        string side = "#" + Add("SURFACE_STYLE_FILL_AREA(#" + area + ")");
                        uint alpha = color >> 24;
                        if (alpha < 255)
                        {
                            int trans = Add("SURFACE_STYLE_TRANSPARENT(" + Number(1 - alpha / 255.0, 8) + ")");
                            side += ",#" + Add("SURFACE_STYLE_RENDERING_WITH_PROPERTIES(.NORMAL_SHADING.,#" + rgb + ",(#" + trans + "))");
                        }
                        int surface = Add("SURFACE_SIDE_STYLE('',(" + side + "))");
                        int usage = Add("SURFACE_STYLE_USAGE(.BOTH.,#" + surface + ")");
                        styles.Add(color, style = Add("PRESENTATION_STYLE_ASSIGNMENT((#" + usage + "))"));
                    }
                    items.Add(Add("STYLED_ITEM('',(#" + style + "),#" + entry.Key + ")"));
                }
                Add("MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION('',(#" + string.Join(",#", items) + "),#" + context + ")");
            }
            private readonly List<Entry> _entries = new List<Entry>();
            private int _count;
            internal int Count { get { return _count; } }
            internal void Rollback(int count)
            {
                _finishes.RemoveAll(p => p.Key > count);
                while (_count > count && _entries.Count > 0)
                {
                    Entry last = _entries[_entries.Count - 1];
                    _entries.RemoveAt(_entries.Count - 1);
                    _count -= last.Block == null ? 1 : last.Block._count;
                }
            }
            internal int Add(string body)
            {
                _count++;
                _entries.Add(new Entry { Line = "#" + _count.ToString(CultureInfo.InvariantCulture) + "=" + body + ";" });
                return _count;
            }
            // Splice an independently numbered block (one shell or part encoded on a
            // worker) after this writer's last entity. '#' references are shifted while
            // the file text is built, quoted literals stay verbatim, so merged entity
            // numbering and bytes match a serial encode.
            internal int AppendBlock(StepText block)
            {
                int offset = _count;
                _entries.Add(new Entry { Block = block, Offset = offset });
                foreach (int id in block.SurfaceModels) SurfaceModels.Add(id + offset);
                foreach (var entry in block._finishes) Paint(entry.Key + offset, entry.Value);
                _count += block._count;
                return offset;
            }
            internal void Write(string path, string title)
            {
                var builder = new StringBuilder(1 << 20);
                builder.Append("ISO-10303-21;\nHEADER;\n");
                builder.Append("FILE_DESCRIPTION((\'TxTools line-face triangles to solid\'),\'2;1\');\n");
                builder.Append("FILE_NAME(" + Text(Path.GetFileName(path)) + ",'" +
                    DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) +
                    "',('TxTools'),(''),'TxTools StepLineFaceEncoder','TxTools','');\n");
                builder.Append("FILE_SCHEMA(('AUTOMOTIVE_DESIGN { 1 0 10303 214 1 1 1 1 }'));\nENDSEC;\nDATA;\n");
                AppendEntries(builder, 0);
                builder.Append("ENDSEC;\nEND-ISO-10303-21;\n");
                File.WriteAllText(path, builder.ToString(), Encoding.ASCII);
            }
            private void AppendEntries(StringBuilder builder, int shift)
            {
                foreach (Entry entry in _entries)
                {
                    if (entry.Block == null) AppendShifted(builder, entry.Line, shift);
                    else entry.Block.AppendEntries(builder, shift + entry.Offset);
                }
            }
            private static void AppendShifted(StringBuilder builder, string line, int shift)
            {
                if (shift == 0) { builder.Append(line).Append('\n'); return; }
                bool quoted = false;
                int start = 0;
                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];
                    if (c == '\'')
                    {
                        if (quoted && i + 1 < line.Length && line[i + 1] == '\'') { i++; continue; }
                        quoted = !quoted;
                        continue;
                    }
                    if (quoted || c != '#' || i + 1 >= line.Length || line[i + 1] < '0' || line[i + 1] > '9') continue;
                    int end = i + 1;
                    while (end < line.Length && line[end] >= '0' && line[end] <= '9') end++;
                    int id = 0;
                    for (int k = i + 1; k < end; k++) id = id * 10 + (line[k] - '0');
                    builder.Append(line, start, i - start + 1);
                    builder.Append((id + shift).ToString(CultureInfo.InvariantCulture));
                    start = end;
                    i = end - 1;
                }
                builder.Append(line, start, line.Length - start).Append('\n');
            }
        }

        public static StepLineFaceResult Write(IList<StepLineFacePart> parts, string path,
            StepLineFaceOptions options = null, Action<string> log = null, CancellationToken cancellation = default)
        {
            if (parts == null) throw new ArgumentNullException("parts");
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("STEP 输出路径为空", "path");
            options = options ?? new StepLineFaceOptions();
            if (options.PlaneToleranceMm <= 0 || options.CylinderToleranceMm <= 0 || options.RimToleranceMm <= 0)
                throw new ArgumentOutOfRangeException("options");
            var writer = new StepText();
            var result = new StepLineFaceResult();

            int appContext = writer.Add("APPLICATION_CONTEXT('core data for automotive mechanical design processes')");
            writer.Add("APPLICATION_PROTOCOL_DEFINITION('international standard','automotive_design',2000,#" + appContext + ")");
            int productContext = writer.Add("PRODUCT_CONTEXT('',#" + appContext + ",'mechanical')");
            string title = parts.Count == 1 && !string.IsNullOrWhiteSpace(parts[0].Name) ? parts[0].Name : Path.GetFileNameWithoutExtension(path);
            int product = writer.Add("PRODUCT(" + Text(title) + "," + Text(title) + ",'',(#" + productContext + "))");
            int formation = writer.Add("PRODUCT_DEFINITION_FORMATION('','',#" + product + ")");
            int definitionContext = writer.Add("PRODUCT_DEFINITION_CONTEXT('part definition',#" + appContext + ",'design')");
            int definition = writer.Add("PRODUCT_DEFINITION('design','',#" + formation + ",#" + definitionContext + ")");
            int definitionShape = writer.Add("PRODUCT_DEFINITION_SHAPE('','',#" + definition + ")");
            int lengthUnit = writer.Add("(LENGTH_UNIT()NAMED_UNIT(*)SI_UNIT(.MILLI.,.METRE.))");
            int angleUnit = writer.Add("(NAMED_UNIT(*)PLANE_ANGLE_UNIT()SI_UNIT($,.RADIAN.))");
            int solidAngleUnit = writer.Add("(NAMED_UNIT(*)SOLID_ANGLE_UNIT()SI_UNIT($,.STERADIAN.))");
            int uncertainty = writer.Add("UNCERTAINTY_MEASURE_WITH_UNIT(LENGTH_MEASURE(1.E-4),#" + lengthUnit + ",'distance_accuracy_value','')");
            int context = writer.Add("(GEOMETRIC_REPRESENTATION_CONTEXT(3)GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT((#" + uncertainty + "))" +
                "GLOBAL_UNIT_ASSIGNED_CONTEXT((#" + lengthUnit + ",#" + angleUnit + ",#" + solidAngleUnit + "))" +
                "REPRESENTATION_CONTEXT('',''))");
            int originPoint = writer.Add("CARTESIAN_POINT('',(0.,0.,0.))");
            int zDirection = writer.Add("DIRECTION('',(0.,0.,1.))");
            int xDirection = writer.Add("DIRECTION('',(1.,0.,0.))");
            int rootPlacement = writer.Add("AXIS2_PLACEMENT_3D('',#" + originPoint + ",#" + zDirection + ",#" + xDirection + ")");

            var brepIds = new List<int>();
            var slots = new List<int>();
            for (int index = 0; index < parts.Count; index++) if (parts[index] != null) slots.Add(index);
            int processors = Math.Max(1, Environment.ProcessorCount);
            int partWorkers = Math.Min(processors, Math.Max(1, slots.Count));
            // Multiple parts take the processor budget first; their shells stay serial
            // inside each part so worker tasks never nest. A lone part parallelises its shells.
            int shellWorkers = slots.Count > 1 && partWorkers > 1 ? 1 : processors;
            // Every part is an independent entity block. Multiple parts run concurrently
            // up to the runtime logical processor count (scheduled largest first), each
            // encoding its own shells serially; a single part instead parallelises its
            // shells. Either way blocks are spliced in input order below.
            var outcomes = new PartOutcome[parts.Count];
            Action<PartOutcome, StepLineFacePart, int> encodePart = (outcome, part, workers) =>
            {
                try
                {
                    AppendPart(outcome.Text, part, options, outcome.Result, outcome.Log.Add, cancellation,
                        outcome.BrepIds, workers);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    outcome.Error = ex;
                }
            };
            if (slots.Count > 1 && partWorkers > 1)
            {
                foreach (int index in slots) outcomes[index] = new PartOutcome();
                var order = new List<int>(slots);
                order.Sort((a, b) => (parts[b].Triangles == null ? 0 : parts[b].Triangles.Count)
                    .CompareTo(parts[a].Triangles == null ? 0 : parts[a].Triangles.Count));
                Parallel.For(0, order.Count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = partWorkers,
                    CancellationToken = cancellation
                }, slot =>
                {
                    int index = order[slot];
                    encodePart(outcomes[index], parts[index], shellWorkers);
                });
            }
            else
            {
                foreach (int index in slots)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var outcome = new PartOutcome();
                    encodePart(outcome, parts[index], shellWorkers);
                    outcomes[index] = outcome;
                }
            }
            for (int index = 0; index < parts.Count; index++)
            {
                StepLineFacePart part = parts[index];
                if (part == null) continue;
                cancellation.ThrowIfCancellationRequested();
                PartOutcome outcome = outcomes[index];
                if (log != null) foreach (string line in outcome.Log) log(line);
                if (outcome.Error != null)
                {
                    var invalid = outcome.Error as InvalidDataException;
                    if (invalid == null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(outcome.Error).Throw();
                    string partName = string.IsNullOrWhiteSpace(part.Name) ? (part.Id ?? "Part") : part.Name;
                    string message = invalid.Message;
                    const string prefix = "STP 线面：";
                    if (message.StartsWith(prefix, StringComparison.Ordinal)) message = message.Substring(prefix.Length);
                    throw new InvalidDataException("STP 线面[" + partName + "]：" + message, invalid);
                }
                int offset = writer.AppendBlock(outcome.Text);
                foreach (int id in outcome.BrepIds) brepIds.Add(id + offset);
                AddPartCounts(result, outcome.Result);
            }
            if (brepIds.Count == 0 && writer.SurfaceModels.Count == 0)
                throw new InvalidOperationException("没有可写入 STP 的几何");
            int representation = 0;
            if (brepIds.Count > 0)
                representation = writer.Add("ADVANCED_BREP_SHAPE_REPRESENTATION(" + Text(title) + ",(#" +
                    rootPlacement + ",#" + string.Join(",#", brepIds) + "),#" + context + ")");
            if (writer.SurfaceModels.Count > 0)
            {
                int sheets = writer.Add("MANIFOLD_SURFACE_SHAPE_REPRESENTATION(" + Text(title) + ",(#" +
                    rootPlacement + ",#" + string.Join(",#", writer.SurfaceModels) + "),#" + context + ")");
                if (representation == 0) representation = sheets;
                else writer.Add("SHAPE_REPRESENTATION_RELATIONSHIP('','',#" + representation + ",#" + sheets + ")");
            }
            writer.Add("SHAPE_DEFINITION_REPRESENTATION(#" + definitionShape + ",#" + representation + ")");
            writer.WritePresentation(context);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            writer.Write(path, title);
            result.Bytes = new FileInfo(path).Length;
            if (log != null) log("[STP 线面] 写出 " + result.Summary);
            return result;
        }

        private static void AppendPart(StepText writer, StepLineFacePart part, StepLineFaceOptions options,
            StepLineFaceResult result, Action<string> log, CancellationToken cancellation, List<int> brepIds,
            int shellWorkers)
        {
            List<double[]> coords;
            List<int[]> tri;
            List<int> surfaces;
            string error;
            int filledHoles;
            ShellPartition partition;
            double snap = options.VertexSnapToleranceMm;
            bool canonical = TryCanonicalize(part, snap, out coords, out tri, out surfaces, out filledHoles, out error);
            if (!canonical && snap > 0)
                canonical = TryCanonicalize(part, 0, out coords, out tri, out surfaces, out filledHoles, out error);
            if (!canonical) throw new InvalidDataException("STP 线面：" + error);
            partition = PartitionShells(coords, tri, surfaces, out error);
            if (partition == null) throw new InvalidDataException("STP 线面：" + error);
            if (partition.Shells.Count == 0 && snap > 0)
            {
                int exactHoles;
                if (TryCanonicalize(part, 0, out coords, out tri, out surfaces, out exactHoles, out error))
                {
                    var exact = PartitionShells(coords, tri, surfaces, out error);
                    if (exact != null && exact.Shells.Count > 0)
                    {
                        partition = exact;
                        filledHoles = exactHoles;
                    }
                }
            }
            RecoverOpenShells(partition, part, options, log, cancellation);
            List<ShellData> shells = partition.Shells;
            if (filledHoles > 0 && log != null)
                log("[STP 线面] " + (part.Name ?? "?") + "：闭合微小缺面 " + filledHoles + " 处");
            int shellCount = shells.Count;
            int before = result.Solids + result.SurfaceFaces + result.OpenShells;
            var joined = new HashSet<List<double[]>>();
            // Solid shells are independent entity blocks. Encode them across the runtime
            // logical processor count into private writers, then splice them in shell order
            // so entity numbering, surface-model lists and log order stay identical to a
            // serial encode.
            var solidShells = new List<int>();
            for (int i = 0; i < shellCount; i++)
                if (Math.Abs(ShellVolume(shells[i])) > 1e-6) solidShells.Add(i);
            var outcomes = new ShellOutcome[shellCount];
            foreach (int i in solidShells) outcomes[i] = new ShellOutcome();
            if (solidShells.Count > 0)
            {
                Action<int> encodeShell = i =>
                {
                    ShellOutcome outcome = outcomes[i];
                    string suffix = shellCount > 1 ? "_" + (i + 1).ToString(CultureInfo.InvariantCulture) : "";
                    try
                    {
                        AppendShell(outcome.Text, part, options, outcome.Result, outcome.Log.Add, cancellation,
                            outcome.BrepIds, shells[i], suffix);
                    }
                    catch (InvalidDataException ex) when (outcome.BrepIds.Count == 0)
                    {
                        outcome.Failed = ex;
                    }
                    catch (Exception ex)
                    {
                        outcome.Error = ex;
                    }
                };
                int workers = shellWorkers;
                if (workers <= 1 || solidShells.Count == 1)
                {
                    foreach (int i in solidShells) encodeShell(i);
                }
                else
                {
                    Parallel.For(0, solidShells.Count, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(workers, solidShells.Count),
                        CancellationToken = cancellation
                    }, j => encodeShell(solidShells[j]));
                }
            }
            for (int i = 0; i < shellCount; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                ShellOutcome outcome = outcomes[i];
                if (outcome == null)
                {
                    partition.Sheets.Add(shells[i]);
                    continue;
                }
                string nameSuffix = shellCount > 1 ? "_" + (i + 1).ToString(CultureInfo.InvariantCulture) : "";
                if (log != null) foreach (string message in outcome.Log) log(message);
                if (outcome.Error != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(outcome.Error).Throw();
                if (outcome.Failed != null)
                {
                    // Topology failed before the shell committed any solids. Retain its
                    // triangles and continue processing independent bodies in this part.
                    partition.Sheets.Add(shells[i].Original ?? shells[i]);
                    if (log != null) log("[STP 线面] " + part.Name + nameSuffix + " 转为曲面：" + outcome.Failed.Message);
                    continue;
                }
                int offset = writer.AppendBlock(outcome.Text);
                foreach (int id in outcome.BrepIds) brepIds.Add(id + offset);
                AddShellCounts(result, outcome.Result);
                if (shells[i].InferredLoops > 0)
                {
                    if (shells[i].CapStarts.Count > 0) result.RepairedSolids += outcome.BrepIds.Count;
                    foreach (var wall in shells[i].JoinedWalls) joined.Add(wall.Coords);
                }
            }
            if (joined.Count > 0)
            {
                partition.Sheets.RemoveAll(sheet => joined.Contains(sheet.Coords));
                if (log != null) log("[STP 修复] 已连接独立孔壁 " + joined.Count + " 处");
            }
            if (partition.Sheets.Count > 0)
            {
                int start = result.SurfaceFaces;
                AppendSheets(writer, part, partition.Sheets, options, result, cancellation);
                if (log != null) log("[STP 线面] " + part.Name + "：以开放曲面保留 " +
                    (result.SurfaceFaces - start) + " 个面，修复前开放边 " + partition.OpenEdges +
                    "，非流形边 " + partition.NonManifoldEdges + "。这些曲面不计入实体体积。");
            }
            if (result.Solids + result.SurfaceFaces + result.OpenShells == before) throw new InvalidDataException("STP 线面：没有有效几何");
            result.Parts++;
        }

        // One part encoded into a private writer and entity range so parts (or the
        // shells inside one part) can be encoded concurrently and spliced in order.
        private sealed class PartOutcome
        {
            internal readonly StepText Text = new StepText();
            internal readonly StepLineFaceResult Result = new StepLineFaceResult();
            internal readonly List<int> BrepIds = new List<int>();
            internal readonly List<string> Log = new List<string>();
            internal Exception Error;
        }

        private static void AddPartCounts(StepLineFaceResult target, StepLineFaceResult source)
        {
            target.Parts += source.Parts;
            target.Solids += source.Solids;
            target.Faces += source.Faces;
            target.PlanarFaces += source.PlanarFaces;
            target.CylinderFaces += source.CylinderFaces;
            target.ConeFaces += source.ConeFaces;
            target.FacetFaces += source.FacetFaces;
            target.Edges += source.Edges;
            target.VertexCount += source.VertexCount;
            target.SurfaceFaces += source.SurfaceFaces;
            target.DegenerateFaces += source.DegenerateFaces;
            target.RepairedSolids += source.RepairedSolids;
            target.OpenShells += source.OpenShells;
        }

        // One solid shell encoded into a private writer so independent shells can fill
        // their own entity ranges concurrently, then be spliced in shell order.
        private sealed class ShellOutcome
        {
            internal readonly StepText Text = new StepText();
            internal readonly StepLineFaceResult Result = new StepLineFaceResult();
            internal readonly List<int> BrepIds = new List<int>();
            internal readonly List<string> Log = new List<string>();
            internal InvalidDataException Failed;
            internal Exception Error;
        }

        private static void AddShellCounts(StepLineFaceResult target, StepLineFaceResult source)
        {
            target.Solids += source.Solids;
            target.Faces += source.Faces;
            target.PlanarFaces += source.PlanarFaces;
            target.CylinderFaces += source.CylinderFaces;
            target.ConeFaces += source.ConeFaces;
            target.FacetFaces += source.FacetFaces;
            target.Edges += source.Edges;
            target.VertexCount += source.VertexCount;
            target.SurfaceFaces += source.SurfaceFaces;
            target.DegenerateFaces += source.DegenerateFaces;
            target.OpenShells += source.OpenShells;
        }

        // Independent planar trims keep open and branching boundaries out of the solid topology.
        private static uint? Finish(StepLineFacePart part, int surface)
        {
            uint value;
            return part.SurfaceRgba.TryGetValue(surface, out value) ? value : (uint?)null;
        }

        private static IEnumerable<ShellData> SheetMaterials(List<ShellData> sheets, StepLineFacePart part)
        {
            foreach (var sheet in sheets)
            {
                var byColor = new Dictionary<long, ShellData>();
                for (int i = 0; i < sheet.Triangles.Count; i++)
                {
                    long color = (long?)Finish(part, sheet.Surfaces[i]) ?? -1;
                    ShellData patch;
                    if (!byColor.TryGetValue(color, out patch))
                        byColor.Add(color, patch = new ShellData { Coords = sheet.Coords,
                            Triangles = new List<int[]>(), Surfaces = new List<int>() });
                    patch.Triangles.Add(sheet.Triangles[i]);
                    patch.Surfaces.Add(sheet.Surfaces[i]);
                }
                foreach (var patch in byColor.Values) yield return patch;
            }
        }

        private static void AppendSheets(StepText writer, StepLineFacePart part, List<ShellData> sheets,
            StepLineFaceOptions options, StepLineFaceResult result, CancellationToken cancellation)
        {
            var ids = new List<int>();
            foreach (ShellData sheet in SheetMaterials(sheets, part))
            {
                writer.SheetRgba = Finish(part, sheet.Surfaces[0]);
                if (sheet.Triangles.Count >= 6 && WritePerforatedSheet(writer, sheet.Triangles, sheet.Coords, options, ids, result)) continue;
                var rest = WriteRoundSheets(writer, sheet, options, ids, result, cancellation);
                var groups = SurfaceGroups(rest, cancellation);
                WriteSheetBands(writer, sheet, groups, options, ids, result, cancellation);
                SplitPinchedGroups(groups, sheet.Coords, cancellation);
                StitchSheetFaces(writer, sheet, groups, ids, result, cancellation);
                foreach (var polygon in SurfacePolygons(sheet, groups))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var points = new int[polygon.Length];
                    // Build the plane from exactly the serialized points. Rounding XYZ
                    // after computing the plane can leave the trim off its support.
                    double[] a = polygon.Length == 3 ? RoundedPoint(polygon[0], options) : polygon[0];
                    double[] axis = Sub(polygon.Length == 3 ? RoundedPoint(polygon[1], options) : polygon[1], a);
                    double[] normal = Cross(axis, Sub(polygon.Length == 3 ? RoundedPoint(polygon[2], options) : polygon[2], a));
                    for (int k = 3; k < polygon.Length; k++)
                    {
                        var candidate = Cross(Sub(polygon[k - 1], a), Sub(polygon[k], a));
                        for (int j = 0; j < 3; j++) normal[j] += candidate[j];
                    }
                    double length = Length(normal);
                    if (!(length > 1e-12)) { result.DegenerateFaces++; continue; }
                    // POLY_LOOP readers may sew edges by point identity across shells.
                    int decimals = polygon.Length == 3 ? options.CoordinateDecimals : 10;
                    for (int i = 0; i < points.Length; i++)
                    {
                        double[] p = polygon[i];
                        points[i] = writer.Add("CARTESIAN_POINT('',(" + Number(p[0], decimals) + "," +
                            Number(p[1], decimals) + "," + Number(p[2], decimals) + "))");
                    }
                    int first = points[0];
                    int loop = writer.Add("POLY_LOOP('',(#" + string.Join(",#", points) + "))");
                    int bound = writer.Add("FACE_OUTER_BOUND('',#" + loop + ",.T.)");
                    int z = WriteDirection(writer, Scale(normal, 1 / length), options);
                    int x = WriteDirection(writer, Scale(axis, 1 / Length(axis)), options);
                    int placement = writer.Add("AXIS2_PLACEMENT_3D('',#" + first + ",#" + z + ",#" + x + ")");
                    int plane = writer.Add("PLANE('',#" + placement + ")");
                    int face = writer.Add("FACE_SURFACE('',(#" + bound + "),#" + plane + ",.T.)");
                    writer.Paint(face, writer.SheetRgba);
                    ids.Add(writer.Add("OPEN_SHELL('',(#" + face + "))"));
                    result.SurfaceFaces++;
                }
            }
            if (ids.Count == 0) return;
            writer.SurfaceModels.Add(writer.Add("SHELL_BASED_SURFACE_MODEL(" + Text(part.Name ?? "Surface") +
                ",(#" + string.Join(",#", ids) + "))"));
        }

        private static int WriteDirection(StepText writer, double[] d, StepLineFaceOptions options)
        {
            return writer.Add("DIRECTION('',(" + Dir(d[0], options) + "," + Dir(d[1], options) + "," +
                Dir(d[2], options) + "))");
        }

        private static double[] RoundedPoint(double[] p, StepLineFaceOptions options)
        {
            return new[] {
                Math.Round(p[0], options.CoordinateDecimals, MidpointRounding.AwayFromZero),
                Math.Round(p[1], options.CoordinateDecimals, MidpointRounding.AwayFromZero),
                Math.Round(p[2], options.CoordinateDecimals, MidpointRounding.AwayFromZero)
            };
        }

        private static double ShellVolume(ShellData shell)
        {
            List<int[]> triangles = shell.Triangles;
            if (triangles.Count == 0) return 0;
            double[] origin = shell.Coords[triangles[0][0]];
            double volume = 0;
            foreach (int[] triangle in triangles)
            {
                double[] p0 = shell.Coords[triangle[0]];
                double[] p1 = shell.Coords[triangle[1]];
                double[] p2 = shell.Coords[triangle[2]];
                volume += Dot(Sub(p0, origin), Cross(Sub(p1, origin), Sub(p2, origin))) / 6.0;
            }
            return volume;
        }

        private static void AppendShell(StepText writer, StepLineFacePart part, StepLineFaceOptions options,
            StepLineFaceResult result, Action<string> log, CancellationToken cancellation, List<int> brepIds,
            ShellData shell, string nameSuffix, bool promoteBands = true)
        {
            List<double[]> coords = shell.Coords;
            List<int[]> tri = shell.Triangles;
            List<int> surfaces = shell.Surfaces;
            string error;
            int[] opposite;
            if (!BuildOpposite(coords, tri, out opposite, out error))
                throw new InvalidDataException("STP 线面：" + error);
            // Decoders may deliver a closed component with inward winding. Normalise each
            // connected shell to outward orientation before face normals and loops are built.
            if (OrientComponentsOutward(tri, coords, opposite))
            {
                if (!BuildOpposite(coords, tri, out opposite, out error))
                    throw new InvalidDataException("STP 线面：" + error);
            }
            int faceCount = tri.Count;
            uint? fallback = null;
            foreach (int id in surfaces) if ((fallback = Finish(part, id)).HasValue) break;
            var faces = new List<FaceRec>(faceCount);
            double volume = 0;
            double[] volumeOrigin = coords.Count > 0 ? coords[0] : new double[3];
            int patch = -1;
            for (int fi = 0; fi < faceCount; fi++)
            {
                if (patch + 1 < shell.CapStarts.Count && shell.CapStarts[patch + 1] == fi) patch++;
                int surface = fi < surfaces.Count ? surfaces[fi] : -1;
                uint? finish = Finish(part, surface);
                if (surface < int.MinValue + shell.JoinedWalls.Count)
                    finish = Finish(part, shell.JoinedWalls[surface - int.MinValue].Surfaces[0]);
                cancellation.ThrowIfCancellationRequested();
                int[] t = tri[fi];
                double[] p0 = coords[t[0]], p1 = coords[t[1]], p2 = coords[t[2]];
                double[] cross = Cross(Sub(p1, p0), Sub(p2, p0));
                double length = Length(cross);
                if (!(length > 1e-12)) throw new InvalidDataException("STP 线面：存在零面积三角面");
                double maxEdge = Math.Max(Length(Sub(p1, p0)), Math.Max(Length(Sub(p2, p1)), Length(Sub(p0, p2))));
                double area = length * 0.5;
                faces.Add(new FaceRec
                {
                    A = t[0],
                    B = t[1],
                    C = t[2],
                    Surface = surface,
                    Rgba = finish ?? fallback,
                    Omit = surface == InferredCap && (!options.KeepInferredCaps || shell.UnsupportedCaps.Contains(patch)),
                    Normal = new[] { cross[0] / length, cross[1] / length, cross[2] / length },
                    Area = area,
                    // Long thin slivers have unreliable normals; keep them eligible for
                    // planar merging while real creases (chamfer strips) keep the tight angle.
                    Sliver = maxEdge > 1e-9 && area < 0.02 * maxEdge * maxEdge,
                    Centroid = new[] { (p0[0] + p1[0] + p2[0]) / 3, (p0[1] + p1[1] + p2[1]) / 3, (p0[2] + p1[2] + p2[2]) / 3 }
                });
                volume += Dot(Sub(p0, volumeOrigin), Cross(Sub(p1, volumeOrigin), Sub(p2, volumeOrigin))) / 6.0;
            }
            if (!(volume > 0))
                throw new InvalidDataException("STP 线面：三角网格不是外向绕序或体积为零");

            // Colour a repair from the longest adjacent original edge, rather
            // than whichever surface happened to be first in the part.
            for (int cap = 0; cap < shell.CapStarts.Count; cap++)
            {
                int start = shell.CapStarts[cap];
                int end = start;
                int limit = cap + 1 < shell.CapStarts.Count ? shell.CapStarts[cap + 1] : faces.Count;
                double longest = 0;
                uint? color = fallback;
                while (end < limit && faces[end].Surface == InferredCap)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        var other = faces[opposite[end * 3 + k]];
                        if (other.Surface == InferredCap) continue;
                        double span = Length(Sub(coords[tri[end][k]], coords[tri[end][(k + 1) % 3]]));
                        if (span > longest) { longest = span; color = other.Rgba; }
                    }
                    end++;
                }
                for (int j = start; j < end; j++) faces[j].Rgba = color;
            }

            // Resolve cylinders: only untrimmed, fully closed walls with all vertices on
            // the analytic surface qualify. Anything else degrades to planar/facet faces.
            var cylinders = new Dictionary<int, ResolvedCylinder>();
            foreach (var bore in shell.BoreSurfaces) cylinders.Add(bore.Surface, bore);
            foreach (KeyValuePair<int, StepLineFaceCylinder> pair in part.Cylinders)
            {
                StepLineFaceCylinder c = pair.Value;
                if (c == null || c.TrimmedRimA || c.TrimmedRimB) continue;
                if (c.RimA == null || c.RimB == null || c.RimA.Length != 3 || c.RimB.Length != 3) continue;
                double[] axis = Sub(c.RimB, c.RimA);
                double height = Length(axis);
                if (!(height > 1e-3) || !(c.Radius > 0)) continue;
                cylinders[pair.Key] = new ResolvedCylinder
                {
                    Surface = pair.Key,
                    Origin = c.RimA,
                    Axis = new[] { axis[0] / height, axis[1] / height, axis[2] / height },
                    Height = height,
                    Radius = c.Radius
                };
            }
            // A cylinder surface is all-or-nothing: if any wall triangle leaves the fitted
            // cylinder beyond tolerance, keep that group as ordinary mesh faces.
            var cylinderFaces = new Dictionary<int, List<int>>();
            for (int fi = 0; fi < faceCount; fi++)
            {
                ResolvedCylinder resolved;
                if (!cylinders.TryGetValue(faces[fi].Surface, out resolved)) continue;
                List<int> list;
                if (!cylinderFaces.TryGetValue(faces[fi].Surface, out list))
                    cylinderFaces.Add(faces[fi].Surface, list = new List<int>());
                list.Add(fi);
            }
            foreach (KeyValuePair<int, ResolvedCylinder> pair in new List<KeyValuePair<int, ResolvedCylinder>>(cylinders))
            {
                List<int> list;
                if (!cylinderFaces.TryGetValue(pair.Key, out list) || list.Count == 0)
                {
                    cylinders.Remove(pair.Key);
                    continue;
                }
                bool ok = true;
                foreach (int fi in list)
                {
                    int[] ids = { faces[fi].A, faces[fi].B, faces[fi].C };
                    foreach (int id in ids)
                    {
                        if (!OnCylinder(coords[id], pair.Value, options.CylinderToleranceMm)) { ok = false; break; }
                    }
                    if (!ok) break;
                }
                if (!ok)
                {
                    cylinders.Remove(pair.Key);
                    if (log != null) log("[STP 线面] " + part.Name + "：圆柱组 " + pair.Key + " 超出容差，降级为折面");
                }
            }

            var domains = new List<Domain>();
            var faceDomain = new int[faceCount];
            for (int i = 0; i < faceCount; i++) faceDomain[i] = -1;
            for (int fi = 0; fi < faceCount; fi++)
            {
                ResolvedCylinder cylinder;
                if (!cylinders.TryGetValue(faces[fi].Surface, out cylinder)) continue;
                int domainIndex;
                Domain domain = null;
                for (domainIndex = 0; domainIndex < domains.Count; domainIndex++)
                    if (domains[domainIndex].IsCylinder && domains[domainIndex].Cylinder.Surface == cylinder.Surface) { domain = domains[domainIndex]; break; }
                if (domain == null)
                {
                    domain = new Domain { IsCylinder = true, Cylinder = cylinder };
                    domains.Add(domain);
                }
                domain.Faces.Add(fi);
                faceDomain[fi] = domains.Count - 1;
            }
            // Cylinder domains may have been interleaved with planar faces: rebuild the
            // index map now that all cylinder domains exist.
            for (int di = 0; di < domains.Count; di++)
                if (domains[di].IsCylinder) foreach (int fi in domains[di].Faces) faceDomain[fi] = di;

            // Planar domains: flood-fill adjacent coplanar triangles from a seed plane.
            // Planar membership is decided by the vertex-to-seed-plane distance: long thin
            // sliver triangles have noisy normals (several degrees off) even when they lie
            // within tolerance of the plane, and keeping them separate left visible slits
            // across otherwise planar faces. Opposite-facing folds are still rejected.
            double minNormalDot = Math.Cos(5.0 * Math.PI / 180.0);
            var assigned = new bool[faceCount];
            for (int fi = 0; fi < faceCount; fi++) assigned[fi] = faceDomain[fi] >= 0;
            var seedPlanePoint = new double[3];
            int regular = 0, remaining = 0;
            while (true)
            {
                // Assignment is monotone. Preserve regular-first, index order without
                // rescanning the assigned prefix for every planar patch.
                while (regular < faceCount && (assigned[regular] || faces[regular].Sliver)) regular++;
                int seed = regular;
                if (seed == faceCount)
                {
                    while (remaining < faceCount && assigned[remaining]) remaining++;
                    if (remaining == faceCount) break;
                    seed = remaining;
                }
                cancellation.ThrowIfCancellationRequested();
                double[] seedNormal = faces[seed].Normal;
                seedPlanePoint[0] = coords[faces[seed].A][0];
                seedPlanePoint[1] = coords[faces[seed].A][1];
                seedPlanePoint[2] = coords[faces[seed].A][2];
                var component = new List<int> { seed };
                assigned[seed] = true;
                var queue = new Queue<int>();
                queue.Enqueue(seed);
                while (queue.Count > 0)
                {
                    int f = queue.Dequeue();
                    FaceRec face = faces[f];
                    int[] ids = { face.A, face.B, face.C };
                    for (int k = 0; k < 3; k++)
                    {
                        int g = opposite[f * 3 + k];
                        if (assigned[g]) continue;
                        FaceRec candidate = faces[g];
                        if (candidate.Rgba != face.Rgba || candidate.Omit != face.Omit) continue;
                        // Sliver triangles have noisy normals; real creases (chamfer strips)
                        // keep the tight angle. Membership is bounded by the seed plane.
                        double requiredDot = candidate.Sliver || face.Sliver ? 0.5 : minNormalDot;
                        if (Dot(candidate.Normal, seedNormal) < requiredDot) continue;
                        int[] gids = { candidate.A, candidate.B, candidate.C };
                        bool coplanar = true;
                        foreach (int id in gids)
                            if (Math.Abs(Dot(Sub(coords[id], seedPlanePoint), seedNormal)) > options.PlaneToleranceMm) { coplanar = false; break; }
                        if (!coplanar) continue;
                        assigned[g] = true;
                        component.Add(g);
                        queue.Enqueue(g);
                    }
                }
                // Slivers with unreliable (even reversed) normals that the flood fill left
                // out would become standalone degenerate faces; STEP readers heal those into
                // digon wires and reject the shape. Absorb them into this domain once it is
                // substantial enough, keeping the sliver normal test in absolute terms: a
                // needle can report a flipped normal of the same plane, but a micro triangle
                // lying in a perpendicular surface is tiny enough to pass any plane-distance
                // test and must stay out (absorbing it folds a spike into the face loop).
                double componentArea = 0;
                foreach (int f in component) componentArea += faces[f].Area;
                if (componentArea >= options.SliverHostAreaMm2)
                {
                    bool absorbed = true;
                    while (absorbed)
                    {
                        absorbed = false;
                        for (int ci = 0; ci < component.Count; ci++)
                        {
                            int f = component[ci];
                            for (int k = 0; k < 3; k++)
                            {
                                int g = opposite[f * 3 + k];
                                if (assigned[g] || !faces[g].Sliver) continue;
                                FaceRec sliver = faces[g];
                                if (sliver.Rgba != faces[f].Rgba || sliver.Omit != faces[f].Omit) continue;
                                if (Math.Abs(Dot(sliver.Normal, seedNormal)) < 0.5) continue;
                                bool fits = true;
                                foreach (int id in new[] { sliver.A, sliver.B, sliver.C })
                                    if (Math.Abs(Dot(Sub(coords[id], seedPlanePoint), seedNormal)) > options.PlaneToleranceMm) { fits = false; break; }
                                if (!fits) continue;
                                assigned[g] = true;
                                component.Add(g);
                                absorbed = true;
                            }
                        }
                    }
                }
                // Fit the final plane over the merged component: least squares normal with
                // the offset centred between the extreme vertices, so the worst distance stays
                // at half the surface range (warped plates stay one planar face).
                var memberVertices = new List<int>();
                var seenVertices = new HashSet<int>();
                double[] sumNormal = new double[3];
                double totalArea = 0;
                foreach (int f in component)
                {
                    FaceRec face = faces[f];
                    totalArea += face.Area;
                    for (int k = 0; k < 3; k++) sumNormal[k] += face.Normal[k] * face.Area;
                    foreach (int id in new[] { face.A, face.B, face.C })
                        if (seenVertices.Add(id)) memberVertices.Add(id);
                }
                double nLength = Length(sumNormal);
                double[] seedFit = nLength > 1e-12
                    ? new[] { sumNormal[0] / nLength, sumNormal[1] / nLength, sumNormal[2] / nLength }
                    : seedNormal;
                double[] normal, origin;
                double residual;
                FitPlane(memberVertices, coords, seedFit, out normal, out origin, out residual);
                bool planeOk = residual <= options.PlaneToleranceMm;
                if (planeOk)
                {
                    var domain = new Domain
                    {
                        IsCylinder = false,
                        Normal = normal,
                        Origin = origin
                    };
                    domain.Faces.AddRange(component);
                    int domainIndex = domains.Count;
                    domains.Add(domain);
                    foreach (int f in component) faceDomain[f] = domainIndex;
                }
                else
                {
                    // Cannot hold one plane within tolerance: keep single-triangle faces.
                    foreach (int f in component)
                    {
                        FaceRec face = faces[f];
                        double[] faceOrigin = new double[] { coords[face.A][0], coords[face.A][1], coords[face.A][2] };
                        var domain = new Domain { IsCylinder = false, Normal = face.Normal, Origin = faceOrigin };
                        domain.Faces.Add(f);
                        faceDomain[f] = domains.Count;
                        domains.Add(domain);
                    }
                }
            }

            // Boundary loops per domain come from the triangle winding of its faces, so
            // loop orientation already encodes the material side for planar and cylinder faces.
            // A merged planar domain with a self-touching boundary is split into several
            // smaller planar domains along shared cut edges instead of demoting to triangles.
            for (int di = 0; di < domains.Count;)
            {
                cancellation.ThrowIfCancellationRequested();
                Domain domain = domains[di];
                if (!domain.IsCylinder)
                {
                    List<Loop> ordered;
                    if (TryBuildPlanarLoops(domain.Faces, faces, opposite, coords, domain.Normal, domain.Origin, out ordered))
                    {
                        domain.Loops.AddRange(ordered);
                        di++;
                        continue;
                    }
                    if (!SplitPlanarDomain(domain, di, domains, faceDomain, faces, coords, opposite, log, part.Name))
                    {
                        DemotePlanarDomain(domain, di, domains, faceDomain, faces, coords);
                        if (log != null)
                            log("[STP 线面] " + (part.Name ?? "?") + "：平面域降级为单三角面（边界环自接触且无法拆分）");
                    }
                    // Re-process the current index: it now holds the first piece.
                }
                else
                {
                    try
                    {
                        List<Loop> loops = ExtractLoops(domain.Faces, faces, opposite, coords, null);
                        BuildCylinderLoops(domain, loops, coords, options, faces);
                        di++;
                    }
                    catch (InvalidDataException cylinderError)
                    {
                        // A wall whose rims are not simple full circles (or whose loop cannot
                        // be closed against the analytic cylinder) degrades to facet triangles.
                        DemotePlanarDomain(domain, di, domains, faceDomain, faces, coords);
                        if (log != null)
                            log("[STP 线面] " + (part.Name ?? "?") + "：圆柱域降级为单三角面（" + cylinderError.Message + "）");
                    }
                }
            }

            // P2: promote complete circular cylinder rims to exact full-circle edges and
            // rewrite the adjacent planar loop so both faces share the same EDGE_CURVE.
            var circles = new Dictionary<long, CircleSpec>(CylinderEdgeComparer.Instance);
            foreach (var domain in domains)
                if (domain.Faces.Count > 0) domain.Rgba = faces[domain.Faces[0]].Rgba;
            PromoteCylinderRims(domains, coords, options, circles, log, part.Name, faces, opposite, faceDomain);
            int arcs = promoteBands ? PromoteArcBands(domains, coords, circles, cancellation, false) : 0;
            if (arcs > 0 && log != null) log("[STP] " + part.Name + nameSuffix + " 合并局部圆柱面 " + arcs);
            int checkpoint = writer.Count, solids = brepIds.Count;
            try
            {
                WriteDomains(writer, part, options, result, log, brepIds, shell, nameSuffix, domains, circles, faces, null);
            }
            catch (InvalidDataException ex) when (arcs > 0 && brepIds.Count == solids)
            {
                writer.Rollback(checkpoint);
                if (log != null) log("[STP] 局部圆弧拓扑未通过，保留折面重试：" + ex.Message);
                AppendShell(writer, part, options, result, log, cancellation, brepIds, shell, nameSuffix, false);
            }
        }

        private static void WriteDomains(StepText writer, StepLineFacePart part, StepLineFaceOptions options,
            StepLineFaceResult result, Action<string> log, List<int> brepIds, ShellData shell, string nameSuffix,
            List<Domain> domains, Dictionary<long, CircleSpec> circles, List<FaceRec> faces, List<int> surfaceShells)
        {
            var coords = shell.Coords;
            // Global edge table: one edge entity per undirected vertex pair, shared by
            // both adjacent faces. The seam of a cylinder face appears twice in its loop.
            var edgeMap = new Dictionary<long, EdgeRec>(CylinderEdgeComparer.Instance);
            var edgeOrder = new List<EdgeRec>();
            var usedVertices = new bool[coords.Count];
            var parent = new int[domains.Count];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;
            for (int di = 0; di < domains.Count; di++)
            {
                if (domains[di].Consumed) continue;
                foreach (Loop loop in domains[di].Loops)
                {
                    if (loop.Edges.Count == 0) throw new InvalidDataException("STP 线面：空边界环");
                    for (int i = 0; i < loop.Edges.Count; i++)
                    {
                        HalfEdge edge = loop.Edges[i];
                        if (edge.CircleDir == 0 && edge.A == edge.B)
                            throw new InvalidDataException("STP 线面：边界环含零长度边");
                        HalfEdge next = loop.Edges[(i + 1) % loop.Edges.Count];
                        if (edge.B != next.A) throw new InvalidDataException("STP 线面：边界环不闭合");
                    }
                    foreach (HalfEdge edge in loop.Edges)
                    {
                        long key = EdgeLookupKey(edge);
                        EdgeRec record;
                        if (!edgeMap.TryGetValue(key, out record))
                        {
                            CircleSpec spec = null;
                            if (edge.CircleDir != 0 && !circles.TryGetValue(key, out spec))
                                throw new InvalidDataException("STP 线面：缺少圆弧几何定义");
                            record = new EdgeRec
                            {
                                V0 = Math.Min(edge.A, edge.B),
                                V1 = Math.Max(edge.A, edge.B),
                                Circle = spec
                            };
                            edgeMap.Add(key, record);
                            edgeOrder.Add(record);
                            usedVertices[record.V0] = true;
                            usedVertices[record.V1] = true;
                            if (spec != null) { usedVertices[spec.StartVertex] = true; usedVertices[spec.EndVertex] = true; }
                        }
                        if (edge.CircleDir != 0)
                        {
                            if (edge.CircleDir > 0) record.Forward++; else record.Backward++;
                        }
                        else if (edge.A == record.V0) record.Forward++;
                        else record.Backward++;
                        if (record.FirstDomain < 0) record.FirstDomain = di;
                        else JoinDomains(parent, record.FirstDomain, di);
                    }
                }
            }
            foreach (EdgeRec record in edgeOrder)
            {
                if (surfaceShells != null && record.Forward + record.Backward == 1) continue;
                if (record.Forward != 1 || record.Backward != 1)
                    throw new InvalidDataException("STP 线面：边未按两面共享（正向 " + record.Forward + "，反向 " + record.Backward + "）");
            }

            // Emit vertices / edges. Only vertices referenced by an edge are written; the
            // intermediate rim vertices absorbed into a full-circle edge stay out of the file.
            var pointIds = new int[coords.Count];
            var vertexIds = new int[coords.Count];
            int emittedVertices = 0;
            for (int v = 0; v < coords.Count; v++)
            {
                if (!usedVertices[v]) continue;
                pointIds[v] = writer.Add("CARTESIAN_POINT('',(" + Coord(coords[v][0], options) + "," + Coord(coords[v][1], options) + "," + Coord(coords[v][2], options) + "))");
                vertexIds[v] = writer.Add("VERTEX_POINT('',#" + pointIds[v] + ")");
                emittedVertices++;
            }
            foreach (EdgeRec record in edgeOrder)
            {
                if (record.Circle != null)
                {
                    CircleSpec circle = record.Circle;
                    int centerPoint = writer.Add("CARTESIAN_POINT('',(" + Coord(circle.Center[0], options) + "," + Coord(circle.Center[1], options) + "," + Coord(circle.Center[2], options) + "))");
                    int axisDir = writer.Add("DIRECTION('',(" + Dir(circle.Axis[0], options) + "," + Dir(circle.Axis[1], options) + "," + Dir(circle.Axis[2], options) + "))");
                    int refDir = writer.Add("DIRECTION('',(" + Dir(circle.Ref[0], options) + "," + Dir(circle.Ref[1], options) + "," + Dir(circle.Ref[2], options) + "))");
                    int placement = writer.Add("AXIS2_PLACEMENT_3D('',#" + centerPoint + ",#" + axisDir + ",#" + refDir + ")");
                    int circleId = writer.Add("CIRCLE('',#" + placement + "," + Coord(circle.Radius, options) + ")");
                    record.EntityId = writer.Add("EDGE_CURVE('',#" + vertexIds[circle.StartVertex] + ",#" + vertexIds[circle.EndVertex] + ",#" + circleId + ",.T.)");
                    continue;
                }
                double[] delta = Sub(coords[record.V1], coords[record.V0]);
                double length = Length(delta);
                if (!(length > 1e-9)) throw new InvalidDataException("STP 线面：零长度边");
                int direction = writer.Add("DIRECTION('',(" + Dir(delta[0] / length, options) + "," + Dir(delta[1] / length, options) + "," + Dir(delta[2] / length, options) + "))");
                int vector = writer.Add("VECTOR('',#" + direction + "," + Coord(length, options) + ")");
                int line = writer.Add("LINE('',#" + pointIds[record.V0] + ",#" + vector + ")");
                record.EntityId = writer.Add("EDGE_CURVE('',#" + vertexIds[record.V0] + ",#" + vertexIds[record.V1] + ",#" + line + ",.T.)");
            }

            // Keep temporary closure faces through rim matching and edge validation.
            // Suppress them only at serialization so the remaining rims stay analytic.
            var openRoots = new HashSet<int>();
            if (surfaceShells == null && (!options.KeepInferredCaps || shell.UnsupportedCaps.Count > 0) && shell.Original != null)
                for (int di = 0; di < domains.Count; di++)
                {
                    var d = domains[di];
                    if (d.Consumed || d.Faces.Count == 0 || !d.Faces.TrueForAll(f => faces[f].Omit)) continue;
                    d.Consumed = true;
                    openRoots.Add(FindRoot(parent, di));
                }
            // Use one style on a uniform solid, avoiding thousands of redundant
            // STYLED_ITEMs on large dies. Open shells retain explicit face styles.
            uint? solidColor = null;
            if (surfaceShells == null && openRoots.Count == 0 && domains.Count > 0)
            {
                solidColor = domains[0].Rgba;
                if (domains.Exists(d => !d.Consumed && d.Rgba != solidColor)) solidColor = null;
            }
            // Emit faces.
            for (int di = 0; di < domains.Count; di++)
            {
                Domain domain = domains[di];
                if (domain.Consumed) continue;
                var bounds = new List<int>();
                foreach (Loop loop in domain.Loops)
                {
                    var oriented = new List<int>();
                    foreach (HalfEdge edge in loop.Edges)
                    {
                        EdgeRec record = edgeMap[EdgeLookupKey(edge)];
                        bool forward = edge.CircleDir != 0 ? edge.CircleDir > 0 : edge.A == record.V0;
                        oriented.Add(writer.Add("ORIENTED_EDGE('',*,*,#" + record.EntityId + "," + (forward ? ".T." : ".F.") + ")"));
                    }
                    var referenceText = new StringBuilder();
                    for (int i = 0; i < oriented.Count; i++)
                    {
                        if (i > 0) referenceText.Append(',');
                        referenceText.Append('#').Append(oriented[i]);
                    }
                    int loopId = writer.Add("EDGE_LOOP('',(" + referenceText + "))");
                    if (loop.IsOuter)
                        bounds.Add(writer.Add("FACE_OUTER_BOUND('',#" + loopId + ",.T.)"));
                    else
                        bounds.Add(writer.Add("FACE_BOUND('',#" + loopId + ",.T.)"));
                }
                string boundText = new StringBuilder().Append('#').Append(bounds[0]).ToString();
                for (int i = 1; i < bounds.Count; i++) boundText += ",#" + bounds[i];
                int surfaceId;
                string sameSense;
                if (domain.IsCone)
                {
                    ConeSpec cone = domain.Cone;
                    int originPt = writer.Add("CARTESIAN_POINT('',(" + Coord(cone.Origin[0], options) + "," + Coord(cone.Origin[1], options) + "," + Coord(cone.Origin[2], options) + "))");
                    int axisDir = writer.Add("DIRECTION('',(" + Dir(cone.Axis[0], options) + "," + Dir(cone.Axis[1], options) + "," + Dir(cone.Axis[2], options) + "))");
                    int refDirId = writer.Add("DIRECTION('',(" + Dir(cone.Ref[0], options) + "," + Dir(cone.Ref[1], options) + "," + Dir(cone.Ref[2], options) + "))");
                    int placement = writer.Add("AXIS2_PLACEMENT_3D('',#" + originPt + ",#" + axisDir + ",#" + refDirId + ")");
                    surfaceId = writer.Add("CONICAL_SURFACE('',#" + placement + "," + Coord(cone.Radius, options) + "," + Dir(cone.SemiAngle, options) + ")");
                    sameSense = cone.SameSense ? ".T." : ".F.";
                }
                else if (!domain.IsCylinder)
                {
                    double[] normal = domain.Normal;
                    double[] refDir = Ortho(normal);
                    int originPt = writer.Add("CARTESIAN_POINT('',(" + Coord(domain.Origin[0], options) + "," + Coord(domain.Origin[1], options) + "," + Coord(domain.Origin[2], options) + "))");
                    int axisDir = writer.Add("DIRECTION('',(" + Dir(normal[0], options) + "," + Dir(normal[1], options) + "," + Dir(normal[2], options) + "))");
                    int refDirId = writer.Add("DIRECTION('',(" + Dir(refDir[0], options) + "," + Dir(refDir[1], options) + "," + Dir(refDir[2], options) + "))");
                    int placement = writer.Add("AXIS2_PLACEMENT_3D('',#" + originPt + ",#" + axisDir + ",#" + refDirId + ")");
                    surfaceId = writer.Add("PLANE('',#" + placement + ")");
                    sameSense = ".T.";
                }
                else
                {
                    ResolvedCylinder c = domain.Cylinder;
                    int originPt = writer.Add("CARTESIAN_POINT('',(" + Coord(c.Origin[0], options) + "," + Coord(c.Origin[1], options) + "," + Coord(c.Origin[2], options) + "))");
                    int axisDir = writer.Add("DIRECTION('',(" + Dir(c.Axis[0], options) + "," + Dir(c.Axis[1], options) + "," + Dir(c.Axis[2], options) + "))");
                    int refDirId = writer.Add("DIRECTION('',(" + Dir(domain.RefDirection[0], options) + "," + Dir(domain.RefDirection[1], options) + "," + Dir(domain.RefDirection[2], options) + "))");
                    int placement = writer.Add("AXIS2_PLACEMENT_3D('',#" + originPt + ",#" + axisDir + ",#" + refDirId + ")");
                    surfaceId = writer.Add("CYLINDRICAL_SURFACE('',#" + placement + "," + Coord(c.Radius, options) + ")");
                    sameSense = domain.SameSense ? ".T." : ".F.";
                }
                domain.FaceEntityId = writer.Add("ADVANCED_FACE('',(" + boundText + "),#" + surfaceId + "," + sameSense + ")");
                if (!solidColor.HasValue)
                    writer.Paint(domain.FaceEntityId, surfaceShells == null ? domain.Rgba : writer.SheetRgba);
            }

            // Closed-shell grouping by shared edges.
            var shells = new Dictionary<int, List<int>>();
            var shellOrder = new List<int>();
            for (int di = 0; di < domains.Count; di++)
            {
                if (domains[di].Consumed) continue;
                int root = FindRoot(parent, di);
                List<int> list;
                if (!shells.TryGetValue(root, out list))
                {
                    shells.Add(root, list = new List<int>());
                    shellOrder.Add(root);
                }
                list.Add(domains[di].FaceEntityId);
            }
            int solidIndex = 0;
            foreach (int root in shellOrder)
            {
                solidIndex++;
                var faceText = new StringBuilder();
                List<int> shellFaces = shells[root];
                for (int i = 0; i < shellFaces.Count; i++)
                {
                    if (i > 0) faceText.Append(',');
                    faceText.Append('#').Append(shellFaces[i]);
                }
                if (surfaceShells != null)
                {
                    surfaceShells.Add(writer.Add("OPEN_SHELL('',(" + faceText + "))"));
                    result.SurfaceFaces += shellFaces.Count;
                    continue;
                }
                string solidName = (part.Name ?? "Solid") + nameSuffix;
                if (shellOrder.Count > 1) solidName += "_" + solidIndex.ToString(CultureInfo.InvariantCulture);
                if (openRoots.Contains(root))
                {
                    int open = writer.Add("OPEN_SHELL('',(" + faceText + "))");
                    writer.SurfaceModels.Add(writer.Add("SHELL_BASED_SURFACE_MODEL(" + Text(solidName) + ",(#" + open + "))"));
                    result.OpenShells++;
                    continue;
                }
                int shellEntity = writer.Add("CLOSED_SHELL('',(" + faceText + "))");
                brepIds.Add(writer.Add("MANIFOLD_SOLID_BREP(" + Text(solidName) + ",#" + shellEntity + ")"));
                writer.Paint(brepIds[brepIds.Count - 1], solidColor);
                result.Solids++;
            }
            if (surfaceShells != null) return;
            int totalFaces = 0, cylinderCount = 0, coneCount = 0, facetCount = 0;
            foreach (Domain domain in domains)
            {
                if (domain.Consumed) continue;
                totalFaces++;
                if (domain.IsCylinder) cylinderCount++;
                else if (domain.IsCone) coneCount++;
                else if (domain.Faces.Count == 1) facetCount++;
            }
            result.Faces += totalFaces;
            result.CylinderFaces += cylinderCount;
            result.ConeFaces += coneCount;
            result.FacetFaces += facetCount;
            result.PlanarFaces += totalFaces - cylinderCount - coneCount - facetCount;
            result.Edges += edgeOrder.Count;
            result.VertexCount += emittedVertices;
            if (log != null)
            {
                log("[STP 线面] " + (part.Name ?? "?") + nameSuffix + "：" + faces.Count + " 三角面 → " + totalFaces + " 面（圆柱 " +
                    cylinderCount + "，圆锥 " + coneCount + "，折面 " + facetCount + "），" + edgeOrder.Count + " 边，" + emittedVertices + " 顶点");
            }
        }

        // Split canonical triangles into edge-connected manifold shells. Undirected edges
        // used by more than two faces (for example adjacent boxes sharing an edge, or two
        // bodies stacked on a common face) are resolved by pairing forward and backward
        // faces geometrically: prefer the pairing whose normals are least parallel (the
        // real crease of each body), breaking ties in favour of same-facing coplanar
        // triangles so coincident contact faces stay with their own bodies. Separate
        // bodies keep independent STEP vertices and edges instead of becoming one
        // non-manifold shell.
        //
        // Real 3DXML/CFAO tessellations also carry open surface sheets and small defect
        // clusters (dangling fins, T-junction slivers) whose edges cannot be paired into a
        // closed manifold. Preserve those separately from the closed solids.
        private static ShellPartition PartitionShells(List<double[]> coords, List<int[]> triangles, List<int> surfaces,
            out string error)
        {
            error = null;
            int count = triangles.Count;
            if (count == 0) { error = "没有三角面"; return null; }
            var normals = new double[count][];
            for (int fi = 0; fi < count; fi++)
            {
                int[] t = triangles[fi];
                double[] p0 = coords[t[0]], p1 = coords[t[1]], p2 = coords[t[2]];
                double[] cross = Cross(Sub(p1, p0), Sub(p2, p0));
                double length = Length(cross);
                normals[fi] = length > 1e-12
                    ? new[] { cross[0] / length, cross[1] / length, cross[2] / length }
                    : new[] { 0.0, 0.0, 0.0 };
            }
            var directed = new Dictionary<long, List<int>>(CylinderEdgeComparer.Instance);
            for (int fi = 0; fi < count; fi++)
            {
                int[] t = triangles[fi];
                for (int k = 0; k < 3; k++)
                {
                    long key = DirectedKey(t[k], t[(k + 1) % 3]);
                    List<int> uses;
                    if (!directed.TryGetValue(key, out uses)) directed.Add(key, uses = new List<int>());
                    uses.Add(fi);
                }
            }
            var parent = new int[count];
            for (int i = 0; i < count; i++) parent[i] = i;
            var visited = new HashSet<long>(CylinderEdgeComparer.Instance);
            foreach (KeyValuePair<long, List<int>> pair in directed)
            {
                long key = pair.Key;
                if (visited.Contains(key)) continue;
                int a = (int)(key >> 32), b = (int)(uint)key;
                long reverse = DirectedKey(b, a);
                visited.Add(key);
                visited.Add(reverse);
                List<int> backward;
                if (!directed.TryGetValue(reverse, out backward)) continue;
                if (pair.Value.Count == 1 && backward.Count == 1)
                {
                    JoinDomains(parent, pair.Value[0], backward[0]);
                    continue;
                }
                List<int> forward = pair.Value;
                int[] pairing = BestNonManifoldPairing(forward, backward, normals);
                if (pairing == null) continue;
                for (int i = 0; i < pairing.Length; i++)
                    if (pairing[i] >= 0) JoinDomains(parent, forward[i], backward[pairing[i]]);
            }
            var partition = new ShellPartition();
            var groups = new Dictionary<int, List<int>>();
            var order = new List<int>();
            for (int fi = 0; fi < count; fi++)
            {
                int root = FindRoot(parent, fi);
                List<int> list;
                if (!groups.TryGetValue(root, out list))
                {
                    groups.Add(root, list = new List<int>());
                    order.Add(root);
                }
                list.Add(fi);
            }
            foreach (int root in order)
            {
                List<int> faces = groups[root];
                var local = new Dictionary<long, int>(CylinderEdgeComparer.Instance);
                foreach (int fi in faces)
                {
                    int[] t = triangles[fi];
                    for (int k = 0; k < 3; k++)
                    {
                        long key = DirectedKey(t[k], t[(k + 1) % 3]);
                        int uses;
                        local.TryGetValue(key, out uses);
                        local[key] = uses + 1;
                    }
                }
                bool closed = true;
                foreach (KeyValuePair<long, int> pair in local)
                {
                    int a = (int)(pair.Key >> 32), b = (int)(uint)pair.Key;
                    int reverseUses;
                    bool hasReverse = local.TryGetValue(DirectedKey(b, a), out reverseUses);
                    if (pair.Value != 1)
                    {
                        partition.NonManifoldEdges++;
                        closed = false;
                    }
                    else if (!hasReverse || reverseUses == 0)
                    {
                        partition.OpenEdges++;
                        closed = false;
                    }
                    else if (reverseUses != 1)
                    {
                        partition.NonManifoldEdges++;
                        closed = false;
                    }
                }
                var remap = new Dictionary<int, int>();
                var localCoords = new List<double[]>();
                var localTriangles = new List<int[]>(faces.Count);
                var localSurfaces = new List<int>(faces.Count);
                foreach (int fi in faces)
                {
                    int[] t = triangles[fi];
                    var ids = new int[3];
                    for (int k = 0; k < 3; k++)
                    {
                        int id;
                        if (!remap.TryGetValue(t[k], out id))
                        {
                            id = localCoords.Count;
                            remap.Add(t[k], id);
                            localCoords.Add(coords[t[k]]);
                        }
                        ids[k] = id;
                    }
                    localTriangles.Add(ids);
                    localSurfaces.Add(fi < surfaces.Count ? surfaces[fi] : -1);
                }
                (closed ? partition.Shells : partition.Sheets).Add(new ShellData { Coords = localCoords, Triangles = localTriangles, Surfaces = localSurfaces });
            }
            return partition;
        }

        // Match forward faces to backward faces across a non-manifold edge, pairing as
        // many as possible when the two sides differ in count (the extra faces stay
        // unpaired and end up in a skipped defect component). The preferred pairing keeps
        // normals least parallel first (the actual crease of each body) and breaks ties in
        // favour of same-facing coplanar triangles so coincident contact faces stay with
        // their own bodies. Returns an array indexed like forward with the matched index
        // into backward, or -1 when a face is left unpaired. Exact for up to 6 faces on
        // the larger side; larger multiplicities fall back to greedy matching.
        private static int[] BestNonManifoldPairing(List<int> forward, List<int> backward, double[][] normals)
        {
            int nf = forward.Count, nb = backward.Count;
            if (nf == 0 || nb == 0) return null;
            bool forwardLarge = nf >= nb;
            int large = forwardLarge ? nf : nb;
            int small = forwardLarge ? nb : nf;
            if (large > 6)
            {
                var greedy = new int[nf];
                for (int i = 0; i < nf; i++) greedy[i] = -1;
                var taken = new bool[nb];
                for (int li = 0; li < large; li++)
                {
                    int best = -1;
                    double bestAbs = double.MaxValue, bestDot = double.NegativeInfinity;
                    for (int si = 0; si < small; si++)
                    {
                        if (forwardLarge ? taken[si] : taken[li]) continue;
                        double c = forwardLarge
                            ? Dot(normals[forward[li]], normals[backward[si]])
                            : Dot(normals[forward[si]], normals[backward[li]]);
                        double abs = Math.Abs(c);
                        if (best < 0 || abs < bestAbs - 1e-9 || (Math.Abs(abs - bestAbs) <= 1e-9 && c > bestDot))
                        {
                            best = si;
                            bestAbs = abs;
                            bestDot = c;
                        }
                    }
                    if (best < 0) continue;
                    if (forwardLarge) { greedy[li] = best; taken[best] = true; }
                    else { greedy[best] = li; taken[li] = true; }
                }
                return greedy;
            }
            var chosen = new int[small];
            var used = new bool[large];
            int[] bestMap = null;
            double bestAbsSum = double.MaxValue, bestDotSum = double.NegativeInfinity;
            SearchNonManifoldPairing(0, forward, backward, forwardLarge, normals, chosen, used,
                ref bestMap, ref bestAbsSum, ref bestDotSum);
            return bestMap;
        }

        private static void SearchNonManifoldPairing(int si, List<int> forward, List<int> backward,
            bool forwardLarge, double[][] normals, int[] chosen, bool[] used,
            ref int[] bestMap, ref double bestAbsSum, ref double bestDotSum)
        {
            int large = used.Length;
            int small = chosen.Length;
            if (si == small)
            {
                double absSum = 0, dotSum = 0;
                for (int i = 0; i < small; i++)
                {
                    double c = forwardLarge
                        ? Dot(normals[forward[chosen[i]]], normals[backward[i]])
                        : Dot(normals[forward[i]], normals[backward[chosen[i]]]);
                    absSum += Math.Abs(c);
                    dotSum += c;
                }
                if (bestMap == null || absSum < bestAbsSum - 1e-9 ||
                    (Math.Abs(absSum - bestAbsSum) <= 1e-9 && dotSum > bestDotSum + 1e-12))
                {
                    var map = new int[forward.Count];
                    for (int i = 0; i < map.Length; i++) map[i] = -1;
                    for (int i = 0; i < small; i++)
                    {
                        if (forwardLarge) map[chosen[i]] = i;
                        else map[i] = chosen[i];
                    }
                    bestMap = map;
                    bestAbsSum = absSum;
                    bestDotSum = dotSum;
                }
                return;
            }
            for (int li = 0; li < large; li++)
            {
                if (used[li]) continue;
                used[li] = true;
                chosen[si] = li;
                SearchNonManifoldPairing(si + 1, forward, backward, forwardLarge, normals, chosen, used,
                    ref bestMap, ref bestAbsSum, ref bestDotSum);
                used[li] = false;
            }
        }

        private static void FitPlane(List<int> vertexIds, List<double[]> coords, double[] seedNormal,
            out double[] normal, out double[] origin, out double maxResidual)
        {
            double[] centroid = new double[3];
            foreach (int id in vertexIds)
                for (int k = 0; k < 3; k++) centroid[k] += coords[id][k];
            for (int k = 0; k < 3; k++) centroid[k] /= Math.Max(1, vertexIds.Count);
            double[] n0 = seedNormal;
            double l0 = Length(n0);
            if (!(l0 > 1e-12)) { normal = new[] { 0.0, 0.0, 1.0 }; origin = centroid; maxResidual = 0; return; }
            n0 = Scale(n0, 1.0 / l0);
            double[] u = Ortho(n0);
            double[] v = Cross(n0, u);
            // Least squares z = a*x + b*y + c in this local frame.
            double sxx = 0, sxy = 0, syy = 0, sx = 0, sy = 0, sz = 0, sxz = 0, syz = 0;
            int count = vertexIds.Count;
            foreach (int id in vertexIds)
            {
                double[] d = Sub(coords[id], centroid);
                double x = Dot(d, u), y = Dot(d, v), z = Dot(d, n0);
                sxx += x * x; sxy += x * y; syy += y * y;
                sx += x; sy += y; sz += z;
                sxz += x * z; syz += y * z;
            }
            // Solve 3x3 system (normal equations).
            double[,] m = {
                { sxx, sxy, sx, sxz },
                { sxy, syy, sy, syz },
                { sx, sy, count, sz }
            };
            bool solved = true;
            for (int col = 0; col < 3 && solved; col++)
            {
                int pivot = col;
                for (int row = col + 1; row < 3; row++)
                    if (Math.Abs(m[row, col]) > Math.Abs(m[pivot, col])) pivot = row;
                if (Math.Abs(m[pivot, col]) < 1e-12) { solved = false; break; }
                if (pivot != col)
                    for (int k = col; k < 4; k++) { double t = m[col, k]; m[col, k] = m[pivot, k]; m[pivot, k] = t; }
                for (int row = 0; row < 3; row++)
                {
                    if (row == col) continue;
                    double factor = m[row, col] / m[col, col];
                    for (int k = col; k < 4; k++) m[row, k] -= factor * m[col, k];
                }
            }
            double a = 0, b = 0;
            if (solved)
            {
                a = m[0, 3] / m[0, 0];
                b = m[1, 3] / m[1, 1];
            }
            double[] fitNormal = Sub(Sub(n0, Scale(u, a)), Scale(v, b));
            double fitLength = Length(fitNormal);
            if (!(fitLength > 1e-12)) fitNormal = n0; else fitNormal = Scale(fitNormal, 1.0 / fitLength);
            double minS = double.MaxValue, maxS = double.MinValue;
            foreach (int id in vertexIds)
            {
                double s = Dot(Sub(coords[id], centroid), fitNormal);
                if (s < minS) minS = s;
                if (s > maxS) maxS = s;
            }
            double mid = (minS + maxS) * 0.5;
            normal = fitNormal;
            origin = new[]
            {
                centroid[0] + fitNormal[0] * mid,
                centroid[1] + fitNormal[1] * mid,
                centroid[2] + fitNormal[2] * mid
            };
            maxResidual = (maxS - minS) * 0.5;
        }

        // Tries to build simple, correctly oriented loops for one planar face group.
        // Returns false when the boundary self-touches or the loop roles are inconsistent.
        private static bool TryBuildPlanarLoops(List<int> memberFaces, List<FaceRec> faces,
            int[] opposite, List<double[]> coords, double[] normal, double[] origin, out List<Loop> ordered)
        {
            ordered = null;
            if (memberFaces.Count == 0) return false;
            try
            {
                List<Loop> loops = ExtractLoops(memberFaces, faces, opposite, coords, normal);
                if (loops.Count == 0) return false;
                int outerIndex = -1;
                double outerArea = 0;
                var areas = new double[loops.Count];
                for (int i = 0; i < loops.Count; i++)
                {
                    double area = SignedArea(loops[i], coords, origin, normal);
                    areas[i] = area;
                    if (area > outerArea) { outerArea = area; outerIndex = i; }
                }
                if (outerIndex < 0 || !(outerArea > 1e-9)) return false;
                for (int i = 0; i < loops.Count; i++)
                    if (i != outerIndex && !(areas[i] < 0)) return false;
                // A merged domain can fold two nearly parallel sheets (closer than
                // PlaneToleranceMm) into one face: the loop stays topologically simple but
                // crosses itself once projected onto the fitted plane. STEP readers repair
                // such a wire by inventing intersection vertices, which breaks the shell
                // orientation; reject it here so the domain gets split along the step.
                if (PlanarLoopsCross(loops, coords, normal)) return false;
                loops[outerIndex].IsOuter = true;
                ordered = new List<Loop>(loops.Count);
                ordered.Add(loops[outerIndex]);
                for (int i = 0; i < loops.Count; i++) if (i != outerIndex) ordered.Add(loops[i]);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        // True when two non-adjacent boundary edges of the loops cross once projected onto
        // the face plane. Shared endpoints are allowed (a pinch vertex), interior crossings
        // are not: STEP readers cannot build a valid wire from them.
        private static bool PlanarLoopsCross(List<Loop> loops, List<double[]> coords, double[] normal)
        {
            double[] u = Ortho(normal);
            double[] v = Cross(normal, u);
            int total = 0;
            foreach (Loop loop in loops) total += loop.Edges.Count;
            if (total < 4) return false;
            var ax = new double[total];
            var ay = new double[total];
            var bx = new double[total];
            var by = new double[total];
            var va = new int[total];
            var vb = new int[total];
            var minx = new double[total];
            var maxx = new double[total];
            var miny = new double[total];
            var maxy = new double[total];
            int s = 0;
            foreach (Loop loop in loops)
            {
                foreach (HalfEdge edge in loop.Edges)
                {
                    double[] pa = coords[edge.A], pb = coords[edge.B];
                    double px = Dot(pa, u), py = Dot(pa, v);
                    double qx = Dot(pb, u), qy = Dot(pb, v);
                    ax[s] = px; ay[s] = py; bx[s] = qx; by[s] = qy;
                    va[s] = edge.A; vb[s] = edge.B;
                    minx[s] = Math.Min(px, qx); maxx[s] = Math.Max(px, qx);
                    miny[s] = Math.Min(py, qy); maxy[s] = Math.Max(py, qy);
                    s++;
                }
            }
            var order = new int[total];
            for (int i = 0; i < total; i++) order[i] = i;
            Array.Sort(order, (p, q) => minx[p].CompareTo(minx[q]));
            for (int oi = 0; oi < total; oi++)
            {
                int i = order[oi];
                for (int oj = oi + 1; oj < total; oj++)
                {
                    int j = order[oj];
                    if (minx[j] > maxx[i]) break;
                    if (maxy[j] < miny[i] || miny[j] > maxy[i]) continue;
                    if (va[i] == va[j] || va[i] == vb[j] || vb[i] == va[j] || vb[i] == vb[j]) continue;
                    double ix = bx[i] - ax[i], iy = by[i] - ay[i];
                    double jx = bx[j] - ax[j], jy = by[j] - ay[j];
                    double o1 = ix * (ay[j] - ay[i]) - iy * (ax[j] - ax[i]);
                    double o2 = ix * (by[j] - ay[i]) - iy * (bx[j] - ax[i]);
                    double o3 = jx * (ay[i] - ay[j]) - jy * (ax[i] - ax[j]);
                    double o4 = jx * (by[i] - ay[j]) - jy * (bx[i] - ax[j]);
                    if (o1 * o2 < 0 && o3 * o4 < 0) return true;
                }
            }
            return false;
        }

        // Partition one merged planar domain into the fewest planar pieces (greedy growth)
        // whose boundaries stay simple. Pieces share cut edges, so both sides of every cut
        // still reference one EDGE_CURVE and the shell stays closed.
        private static bool SplitPlanarDomain(Domain domain, int di, List<Domain> domains, int[] faceDomain,
            List<FaceRec> faces, List<double[]> coords, int[] opposite, Action<string> log, string partName)
        {
            List<int> members = new List<int>(domain.Faces);
            if (members.Count < 2) return false;
            // Grow rim-adjacent faces first: keeping a cylinder rim loop inside one piece
            // preserves it for later analytic-circle promotion instead of cutting across it.
            var protectedFaces = new HashSet<int>();
            foreach (int f in members)
            {
                for (int k = 0; k < 3; k++)
                {
                    int g = opposite[f * 3 + k];
                    if (g >= 0 && faceDomain[g] >= 0 && domains[faceDomain[g]].IsCylinder)
                    {
                        protectedFaces.Add(f);
                        break;
                    }
                }
            }
            if (protectedFaces.Count > 0 && protectedFaces.Count < members.Count)
            {
                var ordered = new List<int>(members.Count);
                foreach (int f in members) if (protectedFaces.Contains(f)) ordered.Add(f);
                foreach (int f in members) if (!protectedFaces.Contains(f)) ordered.Add(f);
                members = ordered;
            }
            var remaining = new HashSet<int>(members);
            var groups = new List<List<int>>();
            while (remaining.Count > 0)
            {
                int seed = -1;
                foreach (int f in members)
                    if (remaining.Contains(f)) { seed = f; break; }
                if (seed < 0) break;
                var group = new List<int> { seed };
                remaining.Remove(seed);
                bool grew = true;
                while (grew)
                {
                    grew = false;
                    foreach (int f in members)
                    {
                        if (!remaining.Contains(f)) continue;
                        bool adjacent = false;
                        for (int k = 0; k < 3; k++)
                        {
                            int g = opposite[f * 3 + k];
                            if (g >= 0 && group.Contains(g)) { adjacent = true; break; }
                        }
                        if (!adjacent) continue;
                        group.Add(f);
                        List<Loop> probe;
                        if (TryBuildPlanarLoops(group, faces, opposite, coords, domain.Normal, domain.Origin, out probe))
                        {
                            remaining.Remove(f);
                            grew = true;
                        }
                        else
                        {
                            group.RemoveAt(group.Count - 1);
                        }
                    }
                }
                groups.Add(group);
            }
            if (groups.Count <= 1 && groups[0].Count == members.Count) return false;
            var pieces = new List<Domain>(groups.Count);
            for (int gi = 0; gi < groups.Count; gi++)
            {
                // Refit the plane on each piece: when the split separates two parallel
                // sheets the parent plane sits between them and would leave the piece's
                // boundary off its own face plane.
                var pieceVertices = new List<int>();
                var pieceSeen = new HashSet<int>();
                double[] sumNormal = new double[3];
                foreach (int f in groups[gi])
                {
                    FaceRec face = faces[f];
                    for (int k = 0; k < 3; k++) sumNormal[k] += face.Normal[k] * face.Area;
                    foreach (int id in new[] { face.A, face.B, face.C })
                        if (pieceSeen.Add(id)) pieceVertices.Add(id);
                }
                double nLength = Length(sumNormal);
                double[] pieceSeed = nLength > 1e-12
                    ? new[] { sumNormal[0] / nLength, sumNormal[1] / nLength, sumNormal[2] / nLength }
                    : domain.Normal;
                double[] pieceNormal, pieceOrigin;
                double pieceResidual;
                FitPlane(pieceVertices, coords, pieceSeed, out pieceNormal, out pieceOrigin, out pieceResidual);
                var piece = new Domain { IsCylinder = false, Normal = pieceNormal, Origin = pieceOrigin };
                piece.Faces.AddRange(groups[gi]);
                pieces.Add(piece);
            }
            domains[di] = pieces[0];
            foreach (int f in groups[0]) faceDomain[f] = di;
            for (int gi = 1; gi < pieces.Count; gi++)
            {
                int index = domains.Count;
                domains.Add(pieces[gi]);
                foreach (int f in groups[gi]) faceDomain[f] = index;
            }
            if (log != null)
                log("[STP 线面] " + (partName ?? "?") + "：平面域拆分 " + members.Count + " 面 → " +
                    pieces.Count + " 个平面域");
            return true;
        }

        // Replace one merged planar domain with per-triangle planar faces. Each triangle
        // is trivially a single outer loop, and shared mesh edges still match through the
        // global edge table, so the solid topology stays closed.
        private static void DemotePlanarDomain(Domain domain, int domainIndex, List<Domain> domains,
            int[] faceDomain, List<FaceRec> faces, List<double[]> coords)
        {
            var members = new List<int>(domain.Faces);
            for (int i = 0; i < members.Count; i++)
            {
                int f = members[i];
                FaceRec face = faces[f];
                var single = new Domain
                {
                    IsCylinder = false,
                    Normal = face.Normal,
                    Origin = new[] { coords[face.A][0], coords[face.A][1], coords[face.A][2] }
                };
                single.Faces.Add(f);
                if (i == 0)
                {
                    domains[domainIndex] = single;
                    faceDomain[f] = domainIndex;
                }
                else
                {
                    faceDomain[f] = domains.Count;
                    domains.Add(single);
                }
            }
        }

        // Pulls loops of boundary half-edges for one domain from its face windings.
        // The next edge at each vertex is a fixed permutation: for planar domains the
        // smallest counter-clockwise turn keeps the interior on the left; a non-simple
        // loop (a self-touching pinch) is rejected by the caller so that domain alone
        // falls back to single-triangle faces.
        private static List<Loop> ExtractLoops(List<int> memberFaces, List<FaceRec> faces,
            int[] opposite, List<double[]> coords, double[] normal)
        {
            var member = new HashSet<int>(memberFaces);
            var boundary = new List<HalfEdge>();
            foreach (int fi in memberFaces)
            {
                FaceRec face = faces[fi];
                int[] ids = { face.A, face.B, face.C };
                for (int k = 0; k < 3; k++)
                {
                    int g = opposite[fi * 3 + k];
                    if (member.Contains(g)) continue;
                    boundary.Add(new HalfEdge { A = ids[k], B = ids[(k + 1) % 3] });
                }
            }
            var byStart = new Dictionary<int, List<int>>();
            for (int i = 0; i < boundary.Count; i++)
            {
                List<int> list;
                if (!byStart.TryGetValue(boundary[i].A, out list)) byStart.Add(boundary[i].A, list = new List<int>());
                list.Add(i);
            }
            var next = new int[boundary.Count];
            for (int i = 0; i < boundary.Count; i++)
            {
                List<int> candidates;
                if (!byStart.TryGetValue(boundary[i].B, out candidates))
                    throw new InvalidDataException("STP 线面：边界环未闭合");
                if (candidates.Count == 1) { next[i] = candidates[0]; continue; }
                if (normal == null) throw new InvalidDataException("STP 线面：边界环在顶点处分支");
                next[i] = ChooseBranchExit(boundary[i], boundary, candidates, coords, normal);
            }
            var used = new bool[boundary.Count];
            var loops = new List<Loop>();
            for (int start = 0; start < boundary.Count; start++)
            {
                if (used[start]) continue;
                var loop = new Loop();
                int current = start;
                while (true)
                {
                    if (used[current]) throw new InvalidDataException("STP 线面：边界环重复经过同一半边");
                    used[current] = true;
                    loop.Edges.Add(boundary[current]);
                    current = next[current];
                    if (current == start) break;
                }
                if (normal != null)
                {
                    var vertices = new HashSet<int>();
                    var pairs = new HashSet<long>(CylinderEdgeComparer.Instance);
                    foreach (HalfEdge edge in loop.Edges)
                    {
                        if (edge.A == edge.B)
                            throw new InvalidDataException("STP 线面：平面域边界环含零长度边");
                        double[] pa = coords[edge.A], pb = coords[edge.B];
                        double dx = pa[0] - pb[0], dy = pa[1] - pb[1], dz = pa[2] - pb[2];
                        if (dx * dx + dy * dy + dz * dz <= 1e-18)
                            throw new InvalidDataException("STP 线面：平面域边界环含零长度边");
                        long lo = edge.A < edge.B ? edge.A : edge.B;
                        long hi = edge.A < edge.B ? edge.B : edge.A;
                        if (!pairs.Add((lo << 32) | (uint)hi))
                            throw new InvalidDataException("STP 线面：平面域边界环重复使用顶点对");
                        if (!vertices.Add(edge.A))
                            throw new InvalidDataException("STP 线面：平面域边界环重复经过顶点");
                    }
                }
                loops.Add(loop);
            }
            return loops;
        }

        private static int ChooseBranchExit(HalfEdge incoming, List<HalfEdge> boundary, List<int> candidates,
            List<double[]> coords, double[] normal)
        {
            double[] inVector = Sub(coords[incoming.B], coords[incoming.A]);
            inVector = Sub(inVector, Scale(normal, Dot(inVector, normal)));
            double inLength = Length(inVector);
            if (!(inLength > 1e-12)) return candidates[0];
            double[] inDir = Scale(inVector, 1.0 / inLength);
            int best = candidates[0];
            double bestAngle = double.MaxValue;
            foreach (int candidate in candidates)
            {
                HalfEdge edge = boundary[candidate];
                double[] outVector = Sub(coords[edge.B], coords[edge.A]);
                outVector = Sub(outVector, Scale(normal, Dot(outVector, normal)));
                double outLength = Length(outVector);
                if (!(outLength > 1e-12)) continue;
                double[] outDir = Scale(outVector, 1.0 / outLength);
                double angle = Math.Atan2(Dot(Cross(inDir, outDir), normal), Dot(inDir, outDir));
                if (angle < -1e-9) angle += 2.0 * Math.PI;
                if (angle < bestAngle)
                {
                    bestAngle = angle;
                    best = candidate;
                }
            }
            return best;
        }

        private static void BuildCylinderLoops(Domain domain, List<Loop> loops, List<double[]> coords,
            StepLineFaceOptions options, List<FaceRec> faces)
        {
            if (loops.Count != 2)
                throw new InvalidDataException("STP 线面：圆柱壁边界环数量为 " + loops.Count + "（只支持上下两个完整轮缘）");
            ResolvedCylinder cylinder = domain.Cylinder;
            Loop rimA = null, rimB = null;
            foreach (Loop loop in loops)
            {
                double min = double.MaxValue, max = double.MinValue;
                foreach (HalfEdge edge in loop.Edges)
                {
                    double axial = Dot(Sub(coords[edge.A], cylinder.Origin), cylinder.Axis);
                    if (axial < min) min = axial;
                    if (axial > max) max = axial;
                    double[] relative = Sub(coords[edge.A], cylinder.Origin);
                    double[] radial = Sub(relative, Scale(cylinder.Axis, Dot(relative, cylinder.Axis)));
                    if (Math.Abs(Length(radial) - cylinder.Radius) > options.CylinderToleranceMm)
                        throw new InvalidDataException("STP 线面：圆柱壁轮缘顶点偏离解析圆柱面");
                }
                if (min >= -options.RimToleranceMm && max <= options.RimToleranceMm)
                {
                    if (rimA != null) throw new InvalidDataException("STP 线面：圆柱壁含重复底轮缘");
                    rimA = loop;
                }
                else if (Math.Abs(min - cylinder.Height) <= options.RimToleranceMm && Math.Abs(max - cylinder.Height) <= options.RimToleranceMm)
                {
                    if (rimB != null) throw new InvalidDataException("STP 线面：圆柱壁含重复顶轮缘");
                    rimB = loop;
                }
                else
                    throw new InvalidDataException("STP 线面：圆柱壁边界环不在上下轮缘平面");
            }
            if (rimA == null || rimB == null) throw new InvalidDataException("STP 线面：圆柱壁缺少上下轮缘之一");
            ValidateRimWinding(rimA, coords, cylinder);
            ValidateRimWinding(rimB, coords, cylinder);

            // Deterministic seam: start at the first bottom rim vertex; pick the top rim
            // vertex that lies on the same generatrix. When the two rims were tessellated
            // differently, the wall is kept for analytic rim resampling instead of being
            // rejected: promotion then synthesizes exact seam vertices on both circles.
            int seamBottom = rimA.Edges[0].A;
            double[] relB = Sub(coords[seamBottom], cylinder.Origin);
            double[] radialB = Sub(relB, Scale(cylinder.Axis, Dot(relB, cylinder.Axis)));
            double radialLength = Length(radialB);
            if (!(radialLength > 1e-9)) throw new InvalidDataException("STP 线面：圆柱接缝点位于轴线上");
            double[] refDir = new[] { radialB[0] / radialLength, radialB[1] / radialLength, radialB[2] / radialLength };
            double[] tangent = Cross(cylinder.Axis, refDir);
            int seamTop = -1;
            double best = double.MaxValue;
            foreach (HalfEdge edge in rimB.Edges)
            {
                double[] rel = Sub(coords[edge.A], cylinder.Origin);
                double[] radial = Sub(rel, Scale(cylinder.Axis, Dot(rel, cylinder.Axis)));
                double offset = Length(Sub(radial, Scale(refDir, Dot(radial, refDir))));
                double angle = Math.Abs(Math.Atan2(Dot(radial, tangent), Dot(radial, refDir)));
                double score = angle;
                if (score < best && offset <= options.RimToleranceMm + cylinder.Radius * 1e-3)
                {
                    best = score;
                    seamTop = edge.A;
                }
            }
            if (seamTop < 0) seamTop = rimB.Edges[0].A;

            RimRotate(rimA, seamBottom);
            RimRotate(rimB, seamTop);
            bool aligned = rimB.Edges.Count == rimA.Edges.Count;
            if (aligned)
            {
                double angularTolerance = Math.Max(options.RimToleranceMm, 0.01) * 2.0;
                for (int i = 0; i < rimA.Edges.Count; i++)
                {
                    // The two rim cycles wind in opposite angular directions, so index i on
                    // one rim pairs with index (N - i) on the other.
                    int paired = (rimA.Edges.Count - i) % rimA.Edges.Count;
                    double[] ringA = RadialVector(coords[rimA.Edges[i].A], cylinder);
                    double[] ringB = RadialVector(coords[rimB.Edges[paired].A], cylinder);
                    if (Length(Sub(ringA, ringB)) > angularTolerance) { aligned = false; break; }
                }
            }
            domain.ResampleRims = !aligned;

            domain.RimA = rimA;
            domain.RimB = rimB;
            domain.SeamBottom = seamBottom;
            domain.SeamTop = seamTop;
            var combined = new Loop { IsOuter = true };
            combined.Edges.AddRange(rimA.Edges);
            combined.Edges.Add(new HalfEdge { A = seamBottom, B = seamTop });
            combined.Edges.AddRange(rimB.Edges);
            combined.Edges.Add(new HalfEdge { A = seamTop, B = seamBottom });
            domain.Loops.Clear();
            domain.Loops.Add(combined);
            domain.RefDirection = refDir;

            // Face normal relative to the natural cylindrical surface normal (radially out).
            double vote = 0;
            foreach (int fi in domain.Faces)
            {
                FaceRec face = faces[fi];
                double[] relative = Sub(face.Centroid, cylinder.Origin);
                double[] radial = Sub(relative, Scale(cylinder.Axis, Dot(relative, cylinder.Axis)));
                double length = Length(radial);
                if (!(length > 1e-9)) continue;
                vote += Dot(face.Normal, new[] { radial[0] / length, radial[1] / length, radial[2] / length }) * face.Area;
            }
            domain.SameSense = vote > 0;
        }

        private static double[] RadialVector(double[] point, ResolvedCylinder cylinder)
        {
            double[] relative = Sub(point, cylinder.Origin);
            return Sub(relative, Scale(cylinder.Axis, Dot(relative, cylinder.Axis)));
        }

        // A rim loop must encircle the axis exactly once; a pinched or non-simple ring would
        // wrap the cylinder face in parameter space and trim the solid incorrectly.
        private static void ValidateRimWinding(Loop loop, List<double[]> coords, ResolvedCylinder cylinder)
        {
            double turns = 0;
            foreach (HalfEdge edge in loop.Edges)
            {
                double[] a = RadialVector(coords[edge.A], cylinder);
                double[] b = RadialVector(coords[edge.B], cylinder);
                turns += Math.Atan2(Dot(Cross(a, b), cylinder.Axis), Dot(a, b));
            }
            turns /= 2.0 * Math.PI;
            if (Math.Abs(Math.Abs(turns) - 1.0) > 0.1)
                throw new InvalidDataException("STP 线面：圆柱轮缘边界不是简单整圆（绕行 " +
                    turns.ToString("F2", CultureInfo.InvariantCulture) + " 圈）");
        }

        private static double[] RadialFrom(double[] point, double[] origin, double[] axis)
        {
            double[] relative = Sub(point, origin);
            return Sub(relative, Scale(axis, Dot(relative, axis)));
        }

        private static int LoopWindingSign(Loop loop, List<double[]> coords, double[] origin, double[] axis)
        {
            double turns = 0;
            foreach (HalfEdge edge in loop.Edges)
            {
                double[] a = RadialFrom(coords[edge.A], origin, axis);
                double[] b = RadialFrom(coords[edge.B], origin, axis);
                turns += Math.Atan2(Dot(Cross(a, b), axis), Dot(a, b));
            }
            turns /= 2.0 * Math.PI;
            return Math.Abs(turns) < 0.5 || Math.Abs(turns) > 1.5 ? 0 : (turns > 0 ? 1 : -1);
        }

        // P2: promote cylinder rims to exact analytic circle edges. A rim may be a full
        // circle or split into arcs across several planar caps, and its two rims may have
        // different tessellation (resampled onto the analytic circles with synthesized
        // seam vertices). The planar cap loops are rewritten in place to share the edges.
        private sealed class RimRun
        {
            public Loop Loop;
            public int Start;
            public int Count;
            public bool FullCycle;
            public readonly List<HalfEdge> CapEdges = new List<HalfEdge>();
        }

        private sealed class RimArc
        {
            public double Theta;
            public int CapStart, CapEnd, CapDir;
        }

        private sealed class RimPlan
        {
            public readonly List<RimRun> Runs = new List<RimRun>();
            public readonly List<RimArc> Arcs = new List<RimArc>();
            public readonly Dictionary<long, CircleSpec> Circles = new Dictionary<long, CircleSpec>(CylinderEdgeComparer.Instance);
            public List<HalfEdge> WallEdges;
        }

        private static void PromoteCylinderRims(List<Domain> domains, List<double[]> coords,
            StepLineFaceOptions options, Dictionary<long, CircleSpec> circles, Action<string> log, string partName,
            List<FaceRec> faces, int[] opposite, int[] faceDomain)
        {
            if (!options.PromoteCylinderRims) return;
            var faceByEdge = new Dictionary<long, int>(faces.Count * 3, CylinderEdgeComparer.Instance);
            for (int fi = 0; fi < faces.Count; fi++)
            {
                FaceRec face = faces[fi];
                int[] ids = { face.A, face.B, face.C };
                for (int k = 0; k < 3; k++) faceByEdge[DirectedKey(ids[k], ids[(k + 1) % 3])] = fi;
            }
            int promoted = 0;
            for (int di = 0; di < domains.Count; di++)
            {
                Domain domain = domains[di];
                if (!domain.IsCylinder || domain.Consumed || domain.RimA == null || domain.RimB == null || domain.Loops.Count != 1) continue;
                List<HalfEdge> loopEdges;
                if (domain.ResampleRims)
                {
                    if (TryPromoteCylinderArcs(domain, di, domains, coords, options, circles, out loopEdges))
                    {
                        domain.Loops[0].Edges.Clear();
                        domain.Loops[0].Edges.AddRange(loopEdges);
                        promoted++;
                    }
                    else
                        DemoteAfterResampleFailure(domain, di, domains, faceDomain, faces, opposite, coords, log, partName);
                    continue;
                }
                bool handled = TryPromoteAlignedCylinder(domain, di, domains, coords, options, circles, out loopEdges);
                if (handled)
                {
                    domain.Loops[0].Edges.Clear();
                    domain.Loops[0].Edges.AddRange(loopEdges);
                }
                // A rim sitting on a chamfer/fillet band has no planar cap loop to match:
                // rebuild that band as one analytic conical face bounded by two circles.
                bool coneA = RimInLoopAsChords(domain, true) && TryConvertChamferRim(domain, di, true, domains, coords, faces, faceByEdge,
                    faceDomain, opposite, circles, options, log, partName);
                bool coneB = RimInLoopAsChords(domain, false) && TryConvertChamferRim(domain, di, false, domains, coords, faces, faceByEdge,
                    faceDomain, opposite, circles, options, log, partName);
                if (handled || coneA || coneB) promoted++;
            }
            if (promoted != 0 && log != null)
                log("[STP 线面] " + (partName ?? "?") + "：圆柱轮缘提升为精确 CIRCLE 边 " + promoted + " 根圆柱");
        }

        private static bool RimInLoopAsChords(Domain domain, bool rimA)
        {
            Loop rim = rimA ? domain.RimA : domain.RimB;
            if (rim == null || rim.Edges.Count == 0 || domain.Loops.Count == 0) return false;
            HalfEdge first = rim.Edges[0];
            foreach (HalfEdge edge in domain.Loops[0].Edges)
                if (edge.CircleDir == 0 && edge.A == first.A && edge.B == first.B) return true;
            return false;
        }

        // Rebuild a chamfer/fillet band (planar strips between a cylinder rim and a planar
        // cap loop) as one CONICAL_SURFACE face with two exact circle loops. The strip
        // domains are consumed; the cylinder rim and the cap loop share the new circles.
        private static bool TryConvertChamferRim(Domain cylDomain, int di, bool rimA, List<Domain> domains,
            List<double[]> coords, List<FaceRec> faces, Dictionary<long, int> faceByEdge, int[] faceDomain,
            int[] opposite, Dictionary<long, CircleSpec> circles, StepLineFaceOptions options,
            Action<string> log, string partName)
        {
            bool Fail(string reason)
            {
                return false;
            }
            if (!RimInLoopAsChords(cylDomain, rimA)) return Fail("r1");
            Loop rim = rimA ? cylDomain.RimA : cylDomain.RimB;
            ResolvedCylinder cylinder = cylDomain.Cylinder;
            int rimCount = rim.Edges.Count;
            var stripSet = new HashSet<int>();
            var stripOrder = new List<int>();
            foreach (HalfEdge edge in rim.Edges)
            {
                int gf;
                if (!faceByEdge.TryGetValue(DirectedKey(edge.B, edge.A), out gf)) return Fail("r2");
                int dStrip = faceDomain[gf];
                if (dStrip < 0 || dStrip == di) return Fail("r3");
                Domain sd = domains[dStrip];
                if (sd.IsCylinder || sd.IsCone || sd.Consumed || sd.Faces.Count == 0) return Fail("r4");
                if (stripSet.Add(dStrip)) stripOrder.Add(dStrip);
            }
            if (stripOrder.Count < 3 || stripOrder.Count > rimCount)
            {
                string detail = "";
                foreach (int d in stripOrder)
                {
                    Domain sd0 = domains[d];
                    double[] sn0 = sd0.Normal;
                    detail += " [d" + d + " f" + sd0.Faces.Count + " n" + (sn0 == null ? "?" : (sn0[0].ToString("F2") + "," + sn0[1].ToString("F2") + "," + sn0[2].ToString("F2"))) + "]";
                }
                return Fail("r5(" + stripOrder.Count + "/" + rimCount + ")" + detail);
            }

            var edgeUses = new Dictionary<long, int>(CylinderEdgeComparer.Instance);
            var firstDirected = new Dictionary<long, HalfEdge>(CylinderEdgeComparer.Instance);
            foreach (int d in stripOrder)
            {
                foreach (int f in domains[d].Faces)
                {
                    FaceRec face = faces[f];
                    int[] ids = { face.A, face.B, face.C };
                    for (int k = 0; k < 3; k++)
                    {
                        int a = ids[k], b = ids[(k + 1) % 3];
                        long key = UndirectedKey(a, b);
                        int uses;
                        edgeUses.TryGetValue(key, out uses);
                        edgeUses[key] = uses + 1;
                        if (uses == 0) firstDirected[key] = new HalfEdge { A = a, B = b };
                    }
                }
            }
            var rimKeys = new HashSet<long>(CylinderEdgeComparer.Instance);
            foreach (HalfEdge edge in rim.Edges) rimKeys.Add(UndirectedKey(edge.A, edge.B));
            var outerKeys = new HashSet<long>(CylinderEdgeComparer.Instance);
            int outerCount = 0, rimBoundaryCount = 0;
            foreach (KeyValuePair<long, int> pair in edgeUses)
            {
                if (pair.Value != 1 && pair.Value != 2) return Fail("r6");
                if (pair.Value != 1) continue;
                if (rimKeys.Contains(pair.Key)) { rimBoundaryCount++; continue; }
                outerKeys.Add(pair.Key);
                outerCount++;
            }
            if (rimBoundaryCount != rimKeys.Count || outerCount < 3) return Fail("r7");

            Loop outerLoop = null;
            for (int dj = 0; dj < domains.Count; dj++)
            {
                if (dj == di || stripSet.Contains(dj) || domains[dj].IsCylinder || domains[dj].IsCone || domains[dj].Consumed) continue;
                foreach (Loop loop in domains[dj].Loops)
                {
                    if (loop.Edges.Count != outerCount) continue;
                    bool match = true;
                    foreach (HalfEdge edge in loop.Edges)
                        if (!outerKeys.Contains(UndirectedKey(edge.A, edge.B))) { match = false; break; }
                    if (!match) continue;
                    if (outerLoop != null) return Fail("r8");
                    outerLoop = loop;
                }
            }
            if (outerLoop == null) return Fail("r9(outer=" + outerCount + ")");

            double[] axis = cylinder.Axis;
            double[] innerCenter = rimA
                ? cylinder.Origin
                : new[]
                {
                    cylinder.Origin[0] + axis[0] * cylinder.Height,
                    cylinder.Origin[1] + axis[1] * cylinder.Height,
                    cylinder.Origin[2] + axis[2] * cylinder.Height
                };
            double tInner = rimA ? 0 : cylinder.Height;
            double tMin = double.MaxValue, tMax = double.MinValue, rSum = 0;
            foreach (HalfEdge edge in outerLoop.Edges)
            {
                double[] rel = Sub(coords[edge.A], cylinder.Origin);
                double axial = Dot(rel, axis);
                double[] radial = Sub(rel, Scale(axis, axial));
                if (axial < tMin) tMin = axial;
                if (axial > tMax) tMax = axial;
                rSum += Length(radial);
            }
            int outerVertices = outerLoop.Edges.Count;
            double tOuter = (tMin + tMax) * 0.5;
            if (tMax - tMin > options.RimCircleToleranceMm) return Fail("r10");
            if (Math.Abs(tOuter - tInner) < 1e-3) return Fail("r11");
            double rOuter = rSum / outerVertices;
            double slope = (rOuter - cylinder.Radius) / (tOuter - tInner);
            if (Math.Abs(slope) < 1e-4) return Fail("r12");
            foreach (HalfEdge edge in outerLoop.Edges)
            {
                double[] rel = Sub(coords[edge.A], cylinder.Origin);
                double axial = Dot(rel, axis);
                double[] radial = Sub(rel, Scale(axis, axial));
                if (Math.Abs(Length(radial) - rOuter) > options.RimCircleToleranceMm) return Fail("r13");
            }
            foreach (int d in stripOrder)
            {
                foreach (int f in domains[d].Faces)
                {
                    FaceRec face = faces[f];
                    foreach (int id in new[] { face.A, face.B, face.C })
                    {
                        double[] rel = Sub(coords[id], cylinder.Origin);
                        double axial = Dot(rel, axis);
                        double[] radial = Sub(rel, Scale(axis, axial));
                        double expected = cylinder.Radius + slope * (axial - tInner);
                        if (Math.Abs(Length(radial) - expected) > options.RimCircleToleranceMm) return Fail("r14");
                    }
                }
            }
            int rimSign = LoopWindingSign(rim, coords, cylinder.Origin, axis);
            int outerSign = LoopWindingSign(outerLoop, coords, cylinder.Origin, axis);
            if (rimSign == 0 || outerSign == 0) return Fail("r15");
            int seamVertex = rimA ? cylDomain.SeamBottom : cylDomain.SeamTop;
            double[] radialSeam = RadialFrom(coords[seamVertex], innerCenter, axis);
            double radialLength = Length(radialSeam);
            if (!(radialLength > 1e-9)) return Fail("r16");
            double[] seamDir = new[]
            {
                radialSeam[0] / radialLength, radialSeam[1] / radialLength, radialSeam[2] / radialLength
            };
            long innerKey = UndirectedKey(seamVertex, seamVertex) | CircleKeyBit;
            if (circles.ContainsKey(innerKey)) return Fail("r17");

            // Locate the chord rim run inside the cylinder loop (replaced atomically).
            var cylLoop = cylDomain.Loops[0];
            HalfEdge firstRim = rim.Edges[0];
            int runStart = -1;
            for (int i = 0; i < cylLoop.Edges.Count; i++)
            {
                HalfEdge e = cylLoop.Edges[i];
                if (e.CircleDir == 0 && e.A == firstRim.A && e.B == firstRim.B) { runStart = i; break; }
            }
            if (runStart < 0 || runStart + rimCount > cylLoop.Edges.Count) return Fail("r18");
            for (int t = 0; t < rimCount; t++)
            {
                HalfEdge e = cylLoop.Edges[runStart + t];
                HalfEdge r = rim.Edges[t];
                if (e.CircleDir != 0 || e.A != r.A || e.B != r.B) return Fail("r19");
            }

            // Cone placement and orientation vote (strip faces are still intact here).
            double[] outerCenter = new[]
            {
                cylinder.Origin[0] + axis[0] * tOuter,
                cylinder.Origin[1] + axis[1] * tOuter,
                cylinder.Origin[2] + axis[2] * tOuter
            };
            // Place the cone origin at the small-radius rim; the axis points towards the
            // larger rim so the radius grows along +v (positive semi-angle convention).
            bool outerIsSmall = rOuter < cylinder.Radius;
            double[] smallCenter = outerIsSmall ? outerCenter : innerCenter;
            double[] largeCenter = outerIsSmall ? innerCenter : outerCenter;
            double rSmall = outerIsSmall ? rOuter : cylinder.Radius;
            double rLarge = outerIsSmall ? cylinder.Radius : rOuter;
            double[] coneAxisVec = Sub(largeCenter, smallCenter);
            double coneHeight = Length(coneAxisVec);
            if (!(coneHeight > 1e-6)) return Fail("cone height degenerate");
            double[] coneAxis = Scale(coneAxisVec, 1.0 / coneHeight);
            double[] coneOrigin = smallCenter;
            double semiAngle = Math.Atan2(rLarge - rSmall, coneHeight);
            double[] coneRef = RadialFrom(seamDir, new double[3], coneAxis);
            double refLength = Length(coneRef);
            if (!(refLength > 1e-9)) return Fail("r20");
            coneRef = Scale(coneRef, 1.0 / refLength);
            double cosA = Math.Cos(semiAngle), sinA = Math.Sin(semiAngle);
            double vote = 0;
            foreach (int d in stripOrder)
            {
                foreach (int f in domains[d].Faces)
                {
                    FaceRec face = faces[f];
                    double[] rel = Sub(face.Centroid, coneOrigin);
                    double v2 = Dot(rel, coneAxis);
                    double[] radial2 = Sub(rel, Scale(coneAxis, v2));
                    double rl = Length(radial2);
                    if (!(rl > 1e-9)) continue;
                    radial2 = Scale(radial2, 1.0 / rl);
                    double[] natural = Sub(Scale(radial2, cosA), Scale(coneAxis, sinA));
                    vote += Dot(face.Normal, natural) * face.Area;
                }
            }
            bool sameSense = vote > 0;

            uint? finish = domains[stripOrder[0]].Rgba;
            if (stripOrder.Exists(index => domains[index].Rgba != finish)) return false;
            // Commit: synthetic outer seam vertex, circles, cone domain, consumed strips.
            int outerVertex = coords.Count;
            coords.Add(new[]
            {
                outerCenter[0] + seamDir[0] * rOuter,
                outerCenter[1] + seamDir[1] * rOuter,
                outerCenter[2] + seamDir[2] * rOuter
            });
            long outerKey = UndirectedKey(outerVertex, outerVertex) | CircleKeyBit;
            if (circles.ContainsKey(outerKey)) return Fail("r21");
            circles.Add(innerKey, new CircleSpec
            {
                Center = innerCenter,
                Axis = axis,
                Ref = seamDir,
                Radius = cylinder.Radius,
                StartVertex = seamVertex,
                EndVertex = seamVertex
            });
            circles.Add(outerKey, new CircleSpec
            {
                Center = outerCenter,
                Axis = axis,
                Ref = seamDir,
                Radius = rOuter,
                StartVertex = outerVertex,
                EndVertex = outerVertex
            });
            foreach (int d in stripOrder)
            {
                domains[d].Consumed = true;
                domains[d].Loops.Clear();
                domains[d].Faces.Clear();
            }
            outerLoop.Edges.Clear();
            outerLoop.Edges.Add(new HalfEdge { A = outerVertex, B = outerVertex, CircleDir = outerSign });
            var rebuilt = new List<HalfEdge>(cylLoop.Edges.Count - rimCount + 1);
            for (int i = 0; i < cylLoop.Edges.Count; i++)
            {
                if (i == runStart)
                {
                    rebuilt.Add(new HalfEdge { A = seamVertex, B = seamVertex, CircleDir = rimSign });
                    i += rimCount - 1;
                    continue;
                }
                rebuilt.Add(cylLoop.Edges[i]);
            }
            cylLoop.Edges.Clear();
            cylLoop.Edges.AddRange(rebuilt);

            var coneDomain = new Domain
            {
                Rgba = finish,
                IsCone = true,
                Cone = new ConeSpec
                {
                    Origin = coneOrigin,
                    Axis = coneAxis,
                    Ref = coneRef,
                    Radius = rSmall,
                    SemiAngle = semiAngle,
                    SameSense = sameSense
                }
            };
            var coneLoop = new Loop { IsOuter = true };
            coneLoop.Edges.Add(new HalfEdge { A = seamVertex, B = seamVertex, CircleDir = -rimSign });
            coneLoop.Edges.Add(new HalfEdge { A = seamVertex, B = outerVertex });
            coneLoop.Edges.Add(new HalfEdge { A = outerVertex, B = outerVertex, CircleDir = -outerSign });
            coneLoop.Edges.Add(new HalfEdge { A = outerVertex, B = seamVertex });
            coneDomain.Loops.Add(coneLoop);
            domains.Add(coneDomain);
            if (log != null) log("[STP 线面] " + (partName ?? "?") + "：圆柱倒角带重建为 CONICAL_SURFACE");
            return true;
        }

        private static Loop FindMatchingPlanarLoop(Loop rim, int cylinderIndex, List<Domain> domains)
        {
            int count = rim.Edges.Count;
            var keys = new HashSet<long>(CylinderEdgeComparer.Instance);
            foreach (HalfEdge edge in rim.Edges) keys.Add(UndirectedKey(edge.A, edge.B));
            if (keys.Count != count) return null;
            Loop found = null;
            for (int dj = 0; dj < domains.Count; dj++)
            {
                if (dj == cylinderIndex || domains[dj].IsCylinder) continue;
                foreach (Loop loop in domains[dj].Loops)
                {
                    if (loop.Edges.Count != count) continue;
                    bool match = true;
                    foreach (HalfEdge edge in loop.Edges)
                        if (!keys.Contains(UndirectedKey(edge.A, edge.B))) { match = false; break; }
                    if (!match) continue;
                    if (found != null) return null;
                    found = loop;
                }
            }
            return found;
        }

        private static bool TryPromoteAlignedCylinder(Domain domain, int di, List<Domain> domains,
            List<double[]> coords, StepLineFaceOptions options, Dictionary<long, CircleSpec> circles,
            out List<HalfEdge> loopEdges)
        {
            loopEdges = null;
            ResolvedCylinder cylinder = domain.Cylinder;
            int dirA, dirB;
            bool okA = TryPromoteAlignedRim(domain, di, true, domains, coords, options, circles, out dirA);
            bool okB = TryPromoteAlignedRim(domain, di, false, domains, coords, options, circles, out dirB);
            if (!okA && !okB) return false;
            loopEdges = new List<HalfEdge>();
            if (okA) loopEdges.Add(new HalfEdge { A = domain.SeamBottom, B = domain.SeamBottom, CircleDir = dirA });
            else loopEdges.AddRange(domain.RimA.Edges);
            loopEdges.Add(new HalfEdge { A = domain.SeamBottom, B = domain.SeamTop });
            if (okB) loopEdges.Add(new HalfEdge { A = domain.SeamTop, B = domain.SeamTop, CircleDir = dirB });
            else loopEdges.AddRange(domain.RimB.Edges);
            loopEdges.Add(new HalfEdge { A = domain.SeamTop, B = domain.SeamBottom });
            return true;
        }

        private static bool TryPromoteAlignedRim(Domain domain, int di, bool rimA, List<Domain> domains,
            List<double[]> coords, StepLineFaceOptions options, Dictionary<long, CircleSpec> circles, out int cylinderDir)
        {
            cylinderDir = 0;
            Loop rim = rimA ? domain.RimA : domain.RimB;
            int seamVertex = rimA ? domain.SeamBottom : domain.SeamTop;
            ResolvedCylinder cylinder = domain.Cylinder;
            if (rim == null || rim.Edges.Count < 3) return false;
            double[] center = rimA
                ? cylinder.Origin
                : new[]
                {
                    cylinder.Origin[0] + cylinder.Axis[0] * cylinder.Height,
                    cylinder.Origin[1] + cylinder.Axis[1] * cylinder.Height,
                    cylinder.Origin[2] + cylinder.Axis[2] * cylinder.Height
                };
            double planeAxial = rimA ? 0 : cylinder.Height;
            foreach (HalfEdge edge in rim.Edges)
            {
                double[] relative = Sub(coords[edge.A], cylinder.Origin);
                double axial = Dot(relative, cylinder.Axis);
                double[] radial = Sub(relative, Scale(cylinder.Axis, axial));
                if (Math.Abs(axial - planeAxial) > options.RimCircleToleranceMm) return false;
                if (Math.Abs(Length(radial) - cylinder.Radius) > options.RimCircleToleranceMm) return false;
            }
            Loop target = FindMatchingPlanarLoop(rim, di, domains);
            if (target == null) return false;
            int rimSign = LoopWindingSign(rim, coords, cylinder.Origin, cylinder.Axis);
            int capSign = LoopWindingSign(target, coords, cylinder.Origin, cylinder.Axis);
            if (rimSign == 0 || capSign == 0 || rimSign == capSign) return false;
            double[] radialAtSeam = RadialFrom(coords[seamVertex], center, cylinder.Axis);
            double radialLength = Length(radialAtSeam);
            if (!(radialLength > 1e-9)) return false;
            double[] refDir = new[]
            {
                radialAtSeam[0] / radialLength, radialAtSeam[1] / radialLength, radialAtSeam[2] / radialLength
            };
            long key = UndirectedKey(seamVertex, seamVertex) | CircleKeyBit;
            if (circles.ContainsKey(key)) return false;
            circles.Add(key, new CircleSpec
            {
                Center = center,
                Axis = cylinder.Axis,
                Ref = refDir,
                Radius = cylinder.Radius,
                StartVertex = seamVertex,
                EndVertex = seamVertex
            });
            target.Edges.Clear();
            target.Edges.Add(new HalfEdge { A = seamVertex, B = seamVertex, CircleDir = capSign });
            cylinderDir = rimSign;
            return true;
        }

        private static bool TryPromoteCylinderArcs(Domain domain, int di, List<Domain> domains,
            List<double[]> coords, StepLineFaceOptions options, Dictionary<long, CircleSpec> circles,
            out List<HalfEdge> loopEdges)
        {
            loopEdges = null;
            ResolvedCylinder cylinder = domain.Cylinder;
            for (int side = 0; side < 2; side++)
            {
                Loop rim = side == 0 ? domain.RimA : domain.RimB;
                if (rim == null || rim.Edges.Count == 0) return false;
                double planeAxial = side == 0 ? 0 : cylinder.Height;
                foreach (HalfEdge edge in rim.Edges)
                {
                    double[] relative = Sub(coords[edge.A], cylinder.Origin);
                    double axial = Dot(relative, cylinder.Axis);
                    double[] radial = Sub(relative, Scale(cylinder.Axis, axial));
                    if (Math.Abs(axial - planeAxial) > options.CylinderToleranceMm) return false;
                    if (Math.Abs(Length(radial) - cylinder.Radius) > options.RimCircleToleranceMm) return false;
                }
            }
            double[] centerA = cylinder.Origin;
            double[] centerB = new[]
            {
                centerA[0] + cylinder.Axis[0] * cylinder.Height,
                centerA[1] + cylinder.Axis[1] * cylinder.Height,
                centerA[2] + cylinder.Axis[2] * cylinder.Height
            };
            // Pick the seam at the middle of the largest angular gap between rim vertices,
            // so it falls strictly inside an arc on both rims and never collides with a vertex.
            double[] seamDir;
            if (!ChooseSeamDirection(domain, coords, cylinder, out seamDir)) return false;
            int seamVertexA = coords.Count;
            coords.Add(new[]
            {
                centerA[0] + seamDir[0] * cylinder.Radius,
                centerA[1] + seamDir[1] * cylinder.Radius,
                centerA[2] + seamDir[2] * cylinder.Radius
            });
            int seamVertexB = coords.Count;
            coords.Add(new[]
            {
                centerB[0] + seamDir[0] * cylinder.Radius,
                centerB[1] + seamDir[1] * cylinder.Radius,
                centerB[2] + seamDir[2] * cylinder.Radius
            });
            RimPlan planA, planB;
            if (!TryPlanRim(domain.RimA, di, domains, coords, cylinder, centerA, seamDir, seamVertexA, out planA)) return false;
            if (!TryPlanRim(domain.RimB, di, domains, coords, cylinder, centerB, seamDir, seamVertexB, out planB)) return false;
            foreach (KeyValuePair<long, CircleSpec> pair in planA.Circles)
                if (circles.ContainsKey(pair.Key) || planB.Circles.ContainsKey(pair.Key)) return false;
            foreach (KeyValuePair<long, CircleSpec> pair in planB.Circles)
                if (circles.ContainsKey(pair.Key)) return false;
            ApplyRimPlan(planA);
            ApplyRimPlan(planB);
            foreach (KeyValuePair<long, CircleSpec> pair in planA.Circles) circles[pair.Key] = pair.Value;
            foreach (KeyValuePair<long, CircleSpec> pair in planB.Circles) circles[pair.Key] = pair.Value;
            loopEdges = new List<HalfEdge>();
            loopEdges.AddRange(planA.WallEdges);
            loopEdges.Add(new HalfEdge { A = seamVertexA, B = seamVertexB });
            loopEdges.AddRange(planB.WallEdges);
            loopEdges.Add(new HalfEdge { A = seamVertexB, B = seamVertexA });
            domain.RefDirection = seamDir;
            return true;
        }

        private static bool ChooseSeamDirection(Domain domain, List<double[]> coords,
            ResolvedCylinder cylinder, out double[] seamDir)
        {
            seamDir = null;
            double[] axis = cylinder.Axis;
            double[] e1 = Math.Abs(axis[0]) < 0.8 ? new[] { 1.0, 0.0, 0.0 } : new[] { 0.0, 1.0, 0.0 };
            e1 = Cross(axis, e1);
            double l1 = Length(e1);
            if (!(l1 > 1e-9)) return false;
            e1 = Scale(e1, 1.0 / l1);
            double[] e2 = Cross(axis, e1);
            var angles = new List<double>();
            foreach (Loop rim in new[] { domain.RimA, domain.RimB })
            {
                foreach (HalfEdge edge in rim.Edges)
                {
                    double[] radial = RadialFrom(coords[edge.A], cylinder.Origin, axis);
                    if (!(Length(radial) > 1e-9)) continue;
                    angles.Add(Math.Atan2(Dot(radial, e2), Dot(radial, e1)));
                }
            }
            if (angles.Count == 0) return false;
            angles.Sort();
            double bestGap = -1, bestMid = 0;
            for (int i = 0; i < angles.Count; i++)
            {
                double a = angles[i];
                double b = i + 1 < angles.Count ? angles[i + 1] : angles[0] + 2.0 * Math.PI;
                double gap = b - a;
                if (gap > bestGap) { bestGap = gap; bestMid = a + gap * 0.5; }
            }
            seamDir = new[]
            {
                e1[0] * Math.Cos(bestMid) + e2[0] * Math.Sin(bestMid),
                e1[1] * Math.Cos(bestMid) + e2[1] * Math.Sin(bestMid),
                e1[2] * Math.Cos(bestMid) + e2[2] * Math.Sin(bestMid)
            };
            return true;
        }

        private static bool TryPlanRim(Loop rim, int cylinderIndex, List<Domain> domains, List<double[]> coords,
            ResolvedCylinder cylinder, double[] center, double[] seamDir, int seamVertex, out RimPlan plan)
        {
            plan = new RimPlan();
            int rimCount = rim.Edges.Count;
            var rimKeys = new HashSet<long>(CylinderEdgeComparer.Instance);
            foreach (HalfEdge edge in rim.Edges)
                if (!rimKeys.Add(UndirectedKey(edge.A, edge.B))) return false;
            if (rimKeys.Count != rimCount) return false;

            var coveredKeys = new HashSet<long>(CylinderEdgeComparer.Instance);
            int coveredEdges = 0;
            for (int dj = 0; dj < domains.Count; dj++)
            {
                if (dj == cylinderIndex || domains[dj].IsCylinder) continue;
                foreach (Loop loop in domains[dj].Loops)
                {
                    int n = loop.Edges.Count;
                    if (n == 0) continue;
                    var isRim = new bool[n];
                    int count = 0;
                    for (int i = 0; i < n; i++)
                    {
                        isRim[i] = rimKeys.Contains(UndirectedKey(loop.Edges[i].A, loop.Edges[i].B));
                        if (isRim[i]) count++;
                    }
                    if (count == 0) continue;
                    var runs = new List<RimRun>();
                    if (count == n)
                    {
                        runs.Add(new RimRun { Loop = loop, Start = 0, Count = n, FullCycle = true });
                    }
                    else
                    {
                        for (int i = 0; i < n; i++)
                        {
                            int prev = (i - 1 + n) % n;
                            if (!isRim[i] || isRim[prev]) continue;
                            int length = 0;
                            while (length < n && isRim[(i + length) % n]) length++;
                            runs.Add(new RimRun { Loop = loop, Start = i, Count = length });
                        }
                    }
                    foreach (RimRun run in runs)
                    {
                        for (int t = 0; t < run.Count; t++)
                        {
                            HalfEdge edge = loop.Edges[(run.Start + t) % n];
                            if (!coveredKeys.Add(UndirectedKey(edge.A, edge.B))) return false;
                        }
                        coveredEdges += run.Count;
                        plan.Runs.Add(run);
                    }
                }
            }
            if (coveredEdges != rimCount || coveredKeys.Count != rimCount || !coveredKeys.SetEquals(rimKeys)) return false;

            double[] axis = cylinder.Axis;
            double[] e2 = Cross(axis, seamDir);
            foreach (RimRun run in plan.Runs)
            {
                Loop loop = run.Loop;
                int n = loop.Edges.Count;
                var verts = new List<int>(run.Count + 1);
                var chain = new List<HalfEdge>(run.Count);
                for (int t = 0; t < run.Count; t++) chain.Add(loop.Edges[(run.Start + t) % n]);
                verts.Add(chain[0].A);
                foreach (HalfEdge edge in chain)
                {
                    if (verts[verts.Count - 1] != edge.A) return false;
                    verts.Add(edge.B);
                }
                if (run.FullCycle && verts[verts.Count - 1] != verts[0]) return false;
                var sweep = new double[verts.Count];
                for (int i = 1; i < verts.Count; i++)
                {
                    double[] a = RadialFrom(coords[verts[i - 1]], center, axis);
                    double[] b = RadialFrom(coords[verts[i]], center, axis);
                    sweep[i] = sweep[i - 1] + Math.Atan2(Dot(Cross(a, b), axis), Dot(a, b));
                }
                double total = sweep[verts.Count - 1];
                if (!(Math.Abs(total) > 1e-7)) return false;
                if (run.FullCycle)
                {
                    if (Math.Abs(Math.Abs(total) - 2.0 * Math.PI) > 0.2) return false;
                    if (!AddRimArc(plan, run, seamVertex, seamVertex, total, center, axis, seamDir, e2, cylinder, coords))
                        return false;
                    continue;
                }
                if (Math.Abs(total) > 2.0 * Math.PI + 0.2) return false;
                var breakVertex = new List<int> { verts[0] };
                var breakSweep = new List<double> { 0.0 };
                int seamIndex = -1;
                for (int i = 1; i < verts.Count - 1; i++)
                    if (verts[i] == seamVertex) { seamIndex = i; break; }
                if (seamIndex >= 0)
                {
                    breakVertex.Add(seamVertex);
                    breakSweep.Add(sweep[seamIndex]);
                }
                else
                {
                    double[] r0 = RadialFrom(coords[verts[0]], center, axis);
                    double r0Length = Length(r0);
                    if (!(r0Length > 1e-9)) return false;
                    r0 = Scale(r0, 1.0 / r0Length);
                    double ds = Math.Atan2(Dot(Cross(r0, seamDir), axis), Dot(r0, seamDir));
                    double tSeam = double.NaN;
                    for (int k = -1; k <= 1; k++)
                    {
                        double t = ds + k * 2.0 * Math.PI;
                        if (total > 0 ? (t > 1e-5 && t < total - 1e-5) : (t < -1e-5 && t > total + 1e-5))
                        {
                            tSeam = t;
                            break;
                        }
                    }
                    if (!double.IsNaN(tSeam))
                    {
                        breakVertex.Add(seamVertex);
                        breakSweep.Add(tSeam);
                    }
                }
                breakVertex.Add(verts[verts.Count - 1]);
                breakSweep.Add(total);
                for (int i = 0; i + 1 < breakVertex.Count; i++)
                {
                    double segSweep = breakSweep[i + 1] - breakSweep[i];
                    if (Math.Abs(segSweep) < 1e-7) return false;
                    if (!AddRimArc(plan, run, breakVertex[i], breakVertex[i + 1], segSweep,
                            center, axis, seamDir, e2, cylinder, coords)) return false;
                }
            }
            if (plan.Arcs.Count == 0) return false;
            plan.WallEdges = OrderWallEdges(plan.Arcs, seamVertex);
            return plan.WallEdges != null;
        }

        private static bool AddRimArc(RimPlan plan, RimRun run, int capStart, int capEnd, double sweep,
            double[] center, double[] axis, double[] seamDir, double[] e2, ResolvedCylinder cylinder, List<double[]> coords)
        {
            int capDir = sweep > 0 ? 1 : -1;
            int canonicalStart = capDir > 0 ? capStart : capEnd;
            int canonicalEnd = capDir > 0 ? capEnd : capStart;
            double[] radialStart = RadialFrom(coords[canonicalStart], center, axis);
            double radialLength = Length(radialStart);
            if (!(radialLength > 1e-9)) return false;
            radialStart = Scale(radialStart, 1.0 / radialLength);
            double[] radialCapStart = RadialFrom(coords[capStart], center, axis);
            double capStartLength = Length(radialCapStart);
            if (!(capStartLength > 1e-9)) return false;
            radialCapStart = Scale(radialCapStart, 1.0 / capStartLength);
            long key = UndirectedKey(capStart, capEnd) | CircleKeyBit;
            if (plan.Circles.ContainsKey(key)) return false;
            // Ordering uses the cap-traversal start direction so arcs chain in cap order.
            double theta = Math.Atan2(Dot(radialCapStart, e2), Dot(radialCapStart, seamDir));
            if (theta < -1e-7) theta += 2.0 * Math.PI;
            plan.Circles.Add(key, new CircleSpec
            {
                Center = center,
                Axis = axis,
                Ref = radialStart,
                Radius = cylinder.Radius,
                StartVertex = canonicalStart,
                EndVertex = canonicalEnd
            });
            plan.Arcs.Add(new RimArc { Theta = theta, CapStart = capStart, CapEnd = capEnd, CapDir = capDir });
            run.CapEdges.Add(new HalfEdge { A = capStart, B = capEnd, CircleDir = capDir });
            return true;
        }

        private static List<HalfEdge> OrderWallEdges(List<RimArc> arcs, int seamVertex)
        {
            var ordered = new List<RimArc>(arcs);
            ordered.Sort((a, b) => a.Theta.CompareTo(b.Theta));
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1) ordered.Reverse();
                var edges = new List<HalfEdge>(ordered.Count);
                foreach (RimArc arc in ordered)
                    edges.Add(new HalfEdge { A = arc.CapEnd, B = arc.CapStart, CircleDir = -arc.CapDir });
                bool closed = edges.Count > 0;
                for (int i = 0; i < edges.Count; i++)
                {
                    if (edges[i].B != edges[(i + 1) % edges.Count].A) { closed = false; break; }
                }
                if (!closed) continue;
                int seamIndex = -1;
                for (int i = 0; i < edges.Count; i++)
                {
                    if (edges[i].A != seamVertex) continue;
                    if (seamIndex >= 0) { seamIndex = -2; break; }
                    seamIndex = i;
                }
                if (seamIndex < 0) continue;
                var rotated = new List<HalfEdge>(edges.Count);
                for (int i = 0; i < edges.Count; i++) rotated.Add(edges[(seamIndex + i) % edges.Count]);
                if (rotated[rotated.Count - 1].B != seamVertex) continue;
                return rotated;
            }
            return null;
        }

        private static void ApplyRimPlan(RimPlan plan)
        {
            var loopOrder = new List<Loop>();
            var loopGroups = new List<List<RimRun>>();
            foreach (RimRun run in plan.Runs)
            {
                int index = loopOrder.IndexOf(run.Loop);
                if (index < 0)
                {
                    index = loopOrder.Count;
                    loopOrder.Add(run.Loop);
                    loopGroups.Add(new List<RimRun>());
                }
                loopGroups[index].Add(run);
            }
            for (int g = 0; g < loopOrder.Count; g++)
            {
                Loop loop = loopOrder[g];
                var runs = loopGroups[g];
                var original = new List<HalfEdge>(loop.Edges);
                int n = original.Count;
                RimRun full = null;
                foreach (RimRun run in runs) if (run.FullCycle && run.Count == n) { full = run; break; }
                if (full != null)
                {
                    loop.Edges.Clear();
                    loop.Edges.AddRange(full.CapEdges);
                    continue;
                }
                // Rotate to an edge outside any run so wrapped runs are visited at their start.
                var covered = new bool[n];
                foreach (RimRun run in runs)
                    for (int t = 0; t < run.Count; t++) covered[(run.Start + t) % n] = true;
                int baseIndex = 0;
                for (int i = 0; i < n; i++) if (!covered[i]) { baseIndex = i; break; }
                var rebuilt = new List<HalfEdge>(n);
                int pos = 0;
                while (pos < n)
                {
                    int idx = (baseIndex + pos) % n;
                    RimRun start = null;
                    foreach (RimRun run in runs)
                        if (run.Start == idx) { start = run; break; }
                    if (start != null)
                    {
                        rebuilt.AddRange(start.CapEdges);
                        pos += start.Count;
                    }
                    else
                    {
                        rebuilt.Add(original[idx]);
                        pos++;
                    }
                }
                loop.Edges.Clear();
                loop.Edges.AddRange(rebuilt);
            }
        }

        private static void DemoteAfterResampleFailure(Domain domain, int di, List<Domain> domains, int[] faceDomain,
            List<FaceRec> faces, int[] opposite, List<double[]> coords, Action<string> log, string partName)
        {
            int before = domains.Count;
            DemotePlanarDomain(domain, di, domains, faceDomain, faces, coords);
            for (int k = di; k < domains.Count; k++)
            {
                if (k != di && k < before) continue;
                Domain piece = domains[k];
                if (piece.Loops.Count != 0) continue;
                List<Loop> loops = ExtractLoops(piece.Faces, faces, opposite, coords, piece.Normal);
                if (loops.Count > 0) loops[0].IsOuter = true;
                piece.Loops.AddRange(loops);
            }
            if (log != null)
                log("[STP 线面] " + (partName ?? "?") + "：圆柱壁降级为单三角面（轮缘无法解析重采样）");
        }

        private static bool TryPromoteRim(Domain cylinderDomain, int cylinderIndex, bool rimA,
            List<Domain> domains, List<double[]> coords, StepLineFaceOptions options,
            Dictionary<int, CircleSpec> circles, out int cylinderDir)
        {
            cylinderDir = 0;
            Loop rim = rimA ? cylinderDomain.RimA : cylinderDomain.RimB;
            int seamVertex = rimA ? cylinderDomain.SeamBottom : cylinderDomain.SeamTop;
            ResolvedCylinder cylinder = cylinderDomain.Cylinder;
            if (rim == null || rim.Edges.Count < 3) return false;
            double[] center = rimA
                ? cylinder.Origin
                : new[]
                {
                    cylinder.Origin[0] + cylinder.Axis[0] * cylinder.Height,
                    cylinder.Origin[1] + cylinder.Axis[1] * cylinder.Height,
                    cylinder.Origin[2] + cylinder.Axis[2] * cylinder.Height
                };
            double planeAxial = rimA ? 0 : cylinder.Height;
            foreach (HalfEdge edge in rim.Edges)
            {
                double[] relative = Sub(coords[edge.A], cylinder.Origin);
                double axial = Dot(relative, cylinder.Axis);
                double[] radial = Sub(relative, Scale(cylinder.Axis, axial));
                if (Math.Abs(axial - planeAxial) > options.RimCircleToleranceMm) return false;
                if (Math.Abs(Length(radial) - cylinder.Radius) > options.RimCircleToleranceMm) return false;
            }
            int rimCount = rim.Edges.Count;
            var rimKeys = new HashSet<long>(CylinderEdgeComparer.Instance);
            foreach (HalfEdge edge in rim.Edges) rimKeys.Add(UndirectedKey(edge.A, edge.B));
            if (rimKeys.Count != rimCount) return false;
            Loop target = null;
            for (int dj = 0; dj < domains.Count; dj++)
            {
                if (dj == cylinderIndex || domains[dj].IsCylinder) continue;
                foreach (Loop loop in domains[dj].Loops)
                {
                    if (loop.Edges.Count != rimCount) continue;
                    bool match = true;
                    foreach (HalfEdge edge in loop.Edges)
                        if (!rimKeys.Contains(UndirectedKey(edge.A, edge.B))) { match = false; break; }
                    if (!match) continue;
                    if (target != null) return false;
                    target = loop;
                }
            }
            if (target == null) return false;
            int rimSign = LoopWindingSign(rim, coords, cylinder.Origin, cylinder.Axis);
            int capSign = LoopWindingSign(target, coords, cylinder.Origin, cylinder.Axis);
            if (rimSign == 0 || capSign == 0 || rimSign == capSign) return false;
            double[] radialAtSeam = RadialFrom(coords[seamVertex], center, cylinder.Axis);
            double radialLength = Length(radialAtSeam);
            if (!(radialLength > 1e-9)) return false;
            double[] refDir = new[]
            {
                radialAtSeam[0] / radialLength, radialAtSeam[1] / radialLength, radialAtSeam[2] / radialLength
            };
            if (circles.ContainsKey(seamVertex)) return false;
            circles.Add(seamVertex, new CircleSpec { Center = center, Axis = cylinder.Axis, Ref = refDir, Radius = cylinder.Radius });
            target.Edges.Clear();
            target.Edges.Add(new HalfEdge { A = seamVertex, B = seamVertex, CircleDir = capSign });
            cylinderDir = rimSign;
            return true;
        }

        private static void RimRotate(Loop loop, int startVertex)
        {
            for (int i = 0; i < loop.Edges.Count; i++)
            {
                if (loop.Edges[i].A != startVertex) continue;
                if (i == 0) return;
                var rotated = new List<HalfEdge>(loop.Edges.Count);
                for (int k = 0; k < loop.Edges.Count; k++) rotated.Add(loop.Edges[(i + k) % loop.Edges.Count]);
                loop.Edges.Clear();
                loop.Edges.AddRange(rotated);
                return;
            }
            throw new InvalidDataException("STP 线面：轮缘环未找到接缝顶点");
        }

        private static double SignedArea(Loop loop, List<double[]> coords, double[] origin, double[] normal)
        {
            double sum = 0;
            foreach (HalfEdge edge in loop.Edges)
            {
                double[] a = Sub(coords[edge.A], origin);
                double[] b = Sub(coords[edge.B], origin);
                sum += Dot(Cross(a, b), normal);
            }
            return sum * 0.5;
        }

        private static bool TryCanonicalize(StepLineFacePart part, double snapTolerance,
            out List<double[]> coords, out List<int[]> triangles, out List<int> surfaces, out int filledHoles, out string error)
        {
            coords = new List<double[]>();
            triangles = new List<int[]>();
            surfaces = new List<int>();
            filledHoles = 0;
            error = null;
            if (part.Vertices == null || part.Triangles == null || part.Triangles.Count == 0)
            {
                error = "没有三角面";
                return false;
            }
            var map = new Dictionary<VertexKey, int>();
            var raw = new List<double[]>();
            var rawTriangles = new List<int[]>(part.Triangles.Count);
            var rawSurfaces = new List<int>(part.Triangles.Count);
            for (int fi = 0; fi < part.Triangles.Count; fi++)
            {
                int[] t = part.Triangles[fi];
                if (t == null || t.Length != 3) { error = "三角面索引必须为 3 个"; return false; }
                var ids = new int[3];
                for (int k = 0; k < 3; k++)
                {
                    if (t[k] < 0 || t[k] >= part.Vertices.Count) { error = "三角面顶点索引越界"; return false; }
                    float[] p = part.Vertices[t[k]];
                    if (p == null || p.Length != 3) { error = "顶点坐标必须为 XYZ"; return false; }
                    if (float.IsNaN(p[0]) || float.IsInfinity(p[0]) || float.IsNaN(p[1]) || float.IsInfinity(p[1]) ||
                        float.IsNaN(p[2]) || float.IsInfinity(p[2])) { error = "顶点坐标非有限"; return false; }
                    var key = new VertexKey(p[0], p[1], p[2]);
                    int id;
                    if (!map.TryGetValue(key, out id))
                    {
                        id = raw.Count;
                        map.Add(key, id);
                        raw.Add(new double[] { p[0], p[1], p[2] });
                    }
                    ids[k] = id;
                }
                rawTriangles.Add(ids);
                rawSurfaces.Add(part.TriangleSurface != null && fi < part.TriangleSurface.Count ? part.TriangleSurface[fi] : -1);
            }

            // Collapse only triangle edges shorter than the snap tolerance. Those are
            // float32 duplicates of one boundary point that otherwise leave micro edges and
            // needle slivers in the boundary loops; separate sheets that merely pass close
            // to each other keep their own vertices because they share no such edge.
            var parent = new int[raw.Count];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;
            if (snapTolerance > 0)
            {
                double toleranceSquared = snapTolerance * snapTolerance;
                for (int fi = 0; fi < rawTriangles.Count; fi++)
                {
                    int[] t = rawTriangles[fi];
                    for (int k = 0; k < 3; k++)
                    {
                        int a = t[k], b = t[(k + 1) % 3];
                        if (a == b) continue;
                        double[] pa = raw[a], pb = raw[b];
                        double dx = pa[0] - pb[0], dy = pa[1] - pb[1], dz = pa[2] - pb[2];
                        if (dx * dx + dy * dy + dz * dz <= toleranceSquared) JoinDomains(parent, a, b);
                    }
                }
            }
            var remap = new int[raw.Count];
            for (int i = 0; i < remap.Length; i++) remap[i] = -1;
            for (int i = 0; i < raw.Count; i++)
            {
                int root = FindRoot(parent, i);
                int id = remap[root];
                if (id < 0)
                {
                    id = coords.Count;
                    remap[root] = id;
                    coords.Add(raw[root]);
                }
                remap[i] = id;
            }

            var seenTriangles = new HashSet<TriangleKey>();
            for (int fi = 0; fi < rawTriangles.Count; fi++)
            {
                int[] t = rawTriangles[fi];
                int a = remap[t[0]], b = remap[t[1]], c = remap[t[2]];
                if (a == b || b == c || a == c) continue;
                // Coincident duplicate triangles with the same winding carry no extra
                // boundary; drop them so shared edges stay two-face manifold.
                int minIndex = 0;
                int[] ids = { a, b, c };
                if (ids[1] < ids[minIndex]) minIndex = 1;
                if (ids[2] < ids[minIndex]) minIndex = 2;
                var triangleKey = new TriangleKey(ids[minIndex], ids[(minIndex + 1) % 3], ids[(minIndex + 2) % 3]);
                if (!seenTriangles.Add(triangleKey)) continue;
                triangles.Add(ids);
                surfaces.Add(rawSurfaces[fi]);
            }
            if (triangles.Count == 0) { error = "没有非退化三角面"; return false; }
            RepairOppositePairs(triangles, surfaces);
            if (triangles.Count == 0) { error = "没有非退化三角面"; return false; }
            RepairTeeJunctions(coords, triangles, surfaces);
            filledHoles = FillTinyHoles(coords, triangles, surfaces);
            return true;
        }

        // Tessellated CAD leaves needle triangles whose off-line vertex sits on the
        // opposite edge: a T-junction filler with an undefined normal. Emitted as a face
        // it collapses into a degenerate wire that STEP readers reject. Drop the filler
        // and split the triangle on the other side of the long edge at that vertex, so
        // the surface stays closed and both sides share the subdivided edge. Coordinates
        // never move; the repair is bounded by the needle height.
        //
        // Candidates are collected once and applied against an incrementally updated
        // directed-edge table: every fix is O(1) and every filler is handled at most
        // once, so a 50k-triangle shell stays in the millisecond range. A fix is skipped
        // whenever the surrounding topology has changed (its neighbour was already split
        // or removed) or would turn the shared edge non-manifold.
        private const double TeeJunctionHeightMm = 0.02;
        private const double TeeJunctionMarginMm = 0.05;

        private static int RepairTeeJunctions(List<double[]> coords, List<int[]> triangles, List<int> surfaces)
        {
            int count = triangles.Count;
            if (count < 2) return 0;
            double heightSquared = TeeJunctionHeightMm * TeeJunctionHeightMm;
            var directed = new Dictionary<long, int>(count * 3, CylinderEdgeComparer.Instance);
            for (int fi = 0; fi < count; fi++)
            {
                int[] t = triangles[fi];
                for (int k = 0; k < 3; k++)
                {
                    long key = DirectedKey(t[k], t[(k + 1) % 3]);
                    if (directed.ContainsKey(key)) return 0;
                    directed.Add(key, fi);
                }
            }

            var candidates = new List<int[]>();
            for (int fi = 0; fi < count; fi++)
            {
                int[] t = triangles[fi];
                for (int k = 0; k < 3; k++)
                {
                    int a = t[k], b = t[(k + 1) % 3], c = t[(k + 2) % 3];
                    double[] pa = coords[a], pb = coords[b], pc = coords[c];
                    double abx = pb[0] - pa[0], aby = pb[1] - pa[1], abz = pb[2] - pa[2];
                    double lengthSquared = abx * abx + aby * aby + abz * abz;
                    if (!(lengthSquared > 1e-18)) continue;
                    double ab = Math.Sqrt(lengthSquared);
                    double ax = pc[0] - pa[0], ay = pc[1] - pa[1], az = pc[2] - pa[2];
                    double param = (ax * abx + ay * aby + az * abz) / lengthSquared;
                    double along = param * ab;
                    if (along < TeeJunctionMarginMm || ab - along < TeeJunctionMarginMm) continue;
                    double hx = ax - abx * param, hy = ay - aby * param, hz = az - abz * param;
                    if (hx * hx + hy * hy + hz * hz > heightSquared) continue;
                    int nb;
                    if (!directed.TryGetValue(DirectedKey(b, a), out nb) || nb == fi) continue;
                    int[] nt = triangles[nb];
                    int x = -1;
                    for (int m = 0; m < 3; m++)
                        if (nt[m] == b && nt[(m + 1) % 3] == a) { x = nt[(m + 2) % 3]; break; }
                    if (x < 0 || x == c) continue;
                    // Only split a healthy neighbour; two stacked needles are left alone
                    // so the repair cannot cycle.
                    double[] px = coords[x];
                    double nx = px[0] - pa[0], ny = px[1] - pa[1], nz = px[2] - pa[2];
                    double neighborParam = (nx * abx + ny * aby + nz * abz) / lengthSquared;
                    double nhx = nx - abx * neighborParam, nhy = ny - aby * neighborParam, nhz = nz - abz * neighborParam;
                    if (nhx * nhx + nhy * nhy + nhz * nhz <= heightSquared) continue;
                    if (CrossLengthSquared(coords[c], coords[b], coords[x]) <= 1e-24) continue;
                    if (CrossLengthSquared(coords[a], coords[c], coords[x]) <= 1e-24) continue;
                    candidates.Add(new[] { fi, nb, a, b, c, x });
                    break;
                }
            }
            if (candidates.Count == 0) return 0;

            var removed = new bool[count];
            int fixes = 0;
            foreach (int[] candidate in candidates)
            {
                int fi = candidate[0], nb = candidate[1], a = candidate[2], b = candidate[3], c = candidate[4], x = candidate[5];
                if (removed[fi] || removed[nb]) continue;
                if (!HasDirectedCycle(triangles[fi], a, b, c)) continue;
                if (!HasDirectedCycle(triangles[nb], b, a, x)) continue;
                int owner;
                if (!directed.TryGetValue(DirectedKey(a, b), out owner) || owner != fi) continue;
                if (!directed.TryGetValue(DirectedKey(b, c), out owner) || owner != fi) continue;
                if (!directed.TryGetValue(DirectedKey(c, a), out owner) || owner != fi) continue;
                if (!directed.TryGetValue(DirectedKey(b, a), out owner) || owner != nb) continue;
                if (!directed.TryGetValue(DirectedKey(a, x), out owner) || owner != nb) continue;
                if (!directed.TryGetValue(DirectedKey(x, b), out owner) || owner != nb) continue;
                // The split introduces the diagonal c-x; it must not already exist in
                // either direction or the two new faces would duplicate that edge.
                if (directed.ContainsKey(DirectedKey(c, x)) || directed.ContainsKey(DirectedKey(x, c))) continue;

                int added = triangles.Count;
                int surface = nb < surfaces.Count ? surfaces[nb] : -1;
                triangles[nb] = new[] { b, c, x };
                triangles.Add(new[] { c, a, x });
                surfaces.Add(surface);
                removed[fi] = true;
                directed.Remove(DirectedKey(a, b));
                directed.Remove(DirectedKey(b, a));
                directed[DirectedKey(b, c)] = nb;
                directed[DirectedKey(x, b)] = nb;
                directed[DirectedKey(c, x)] = nb;
                directed[DirectedKey(c, a)] = added;
                directed[DirectedKey(a, x)] = added;
                directed[DirectedKey(x, c)] = added;
                fixes++;
            }
            if (fixes == 0) return 0;

            var keptTriangles = new List<int[]>(triangles.Count - fixes);
            var keptSurfaces = new List<int>(triangles.Count - fixes);
            for (int fi = 0; fi < triangles.Count; fi++)
            {
                if (fi < count && removed[fi]) continue;
                keptTriangles.Add(triangles[fi]);
                keptSurfaces.Add(fi < surfaces.Count ? surfaces[fi] : -1);
            }
            triangles.Clear();
            triangles.AddRange(keptTriangles);
            surfaces.Clear();
            surfaces.AddRange(keptSurfaces);
            return fixes;
        }

        private static bool HasDirectedCycle(int[] triangle, int a, int b, int c)
        {
            for (int k = 0; k < 3; k++)
                if (triangle[k] == a && triangle[(k + 1) % 3] == b && triangle[(k + 2) % 3] == c) return true;
            return false;
        }

        private static double CrossLengthSquared(double[] a, double[] b, double[] c)
        {
            double ux = b[0] - a[0], uy = b[1] - a[1], uz = b[2] - a[2];
            double vx = c[0] - a[0], vy = c[1] - a[1], vz = c[2] - a[2];
            double cx = uy * vz - uz * vy, cy = uz * vx - ux * vz, cz = ux * vy - uy * vx;
            return cx * cx + cy * cy + cz * cz;
        }

        // Tessellated CAD sometimes loses a single needle triangle, leaving a three-edge
        // hole whose area is far below any real feature size. Close such holes by adding
        // the missing triangle (reverse winding of the boundary loop). Larger triangular
        // gaps are real openings and stay open so their component is reported as skipped.
        private const double TinyHoleAreaMm2 = 0.01;

        private static int FillTinyHoles(List<double[]> coords, List<int[]> triangles, List<int> surfaces)
        {
            int count = triangles.Count;
            if (count == 0) return 0;
            var uses = new Dictionary<long, int>(count * 3, CylinderEdgeComparer.Instance);
            for (int fi = 0; fi < count; fi++)
            {
                int[] t = triangles[fi];
                for (int k = 0; k < 3; k++)
                {
                    long key = DirectedKey(t[k], t[(k + 1) % 3]);
                    int value;
                    uses.TryGetValue(key, out value);
                    uses[key] = value + 1;
                }
            }
            var next = new Dictionary<int, List<int>>();
            for (int fi = 0; fi < count; fi++)
            {
                int[] t = triangles[fi];
                for (int k = 0; k < 3; k++)
                {
                    int a = t[k], b = t[(k + 1) % 3];
                    int reverseUses;
                    if (uses.TryGetValue(DirectedKey(b, a), out reverseUses) && reverseUses > 0) continue;
                    List<int> targets;
                    if (!next.TryGetValue(a, out targets)) next.Add(a, targets = new List<int>());
                    targets.Add(b);
                }
            }
            if (next.Count == 0) return 0;
            var consumed = new HashSet<long>(CylinderEdgeComparer.Instance);
            var added = new List<int[]>();
            foreach (KeyValuePair<int, List<int>> start in next)
            {
                if (start.Value.Count != 1) continue;
                int v0 = start.Key, v1 = start.Value[0];
                long e0 = DirectedKey(v0, v1);
                if (consumed.Contains(e0)) continue;
                if (v0 == v1) continue;
                List<int> second;
                if (!next.TryGetValue(v1, out second) || second.Count != 1) continue;
                int v2 = second[0];
                if (v2 == v0 || v2 == v1) continue;
                long e1 = DirectedKey(v1, v2);
                List<int> third;
                if (!next.TryGetValue(v2, out third) || third.Count != 1 || third[0] != v0) continue;
                if (consumed.Contains(e1)) continue;
                double[] p0 = coords[v0], p1 = coords[v1], p2 = coords[v2];
                double area = Length(Cross(Sub(p1, p0), Sub(p2, p0))) * 0.5;
                if (!(area > 1e-12) || area > TinyHoleAreaMm2) continue;
                consumed.Add(e0);
                consumed.Add(e1);
                consumed.Add(DirectedKey(v2, v0));
                added.Add(new[] { v0, v2, v1 });
            }
            if (added.Count == 0) return 0;
            foreach (int[] triangle in added)
            {
                triangles.Add(triangle);
                surfaces.Add(-1);
            }
            return added.Count;
        }

        // Coincident triangles with opposite winding (double-sided fins and zero-thickness
        // patches from tessellated CAD) create edges used twice in the same direction, so
        // they cannot be split into manifold shells. Decide per pair which side belongs to
        // the surrounding surface by comparing how each twin's edges line up with the
        // directed edges of faces outside all twin pairs: keep the better aligned twin and
        // drop the other. Keep one copy of a two-sided sheet even when the scores tie.
        private static void RepairOppositePairs(List<int[]> triangles, List<int> surfaces)
        {
            int count = triangles.Count;
            if (count == 0) return;
            var lookup = new Dictionary<TriangleKey, int>(count);
            for (int fi = 0; fi < count; fi++)
                lookup[CanonicalKey(triangles[fi], false)] = fi;
            var pairFaces = new bool[count];
            var pairs = new List<int[]>();
            for (int fi = 0; fi < count; fi++)
            {
                if (pairFaces[fi]) continue;
                int twin;
                if (!lookup.TryGetValue(CanonicalKey(triangles[fi], true), out twin)) continue;
                if (twin == fi || pairFaces[twin]) continue;
                pairFaces[fi] = true;
                pairFaces[twin] = true;
                pairs.Add(new[] { fi, twin });
            }
            if (pairs.Count == 0) return;
            var outside = new Dictionary<long, int>(count * 3, CylinderEdgeComparer.Instance);
            for (int fi = 0; fi < count; fi++)
            {
                if (pairFaces[fi]) continue;
                int[] t = triangles[fi];
                for (int k = 0; k < 3; k++)
                {
                    long key = DirectedKey(t[k], t[(k + 1) % 3]);
                    int uses;
                    outside.TryGetValue(key, out uses);
                    outside[key] = uses + 1;
                }
            }
            var drop = new bool[count];
            foreach (int[] pair in pairs)
            {
                int sa = TwinScore(triangles[pair[0]], outside);
                int sb = TwinScore(triangles[pair[1]], outside);
                drop[sa >= sb ? pair[1] : pair[0]] = true;
            }
            int write = 0;
            int surfaceCount = surfaces.Count;
            for (int fi = 0; fi < count; fi++)
            {
                if (drop[fi]) continue;
                if (write != fi)
                {
                    triangles[write] = triangles[fi];
                    if (fi < surfaceCount) surfaces[write] = surfaces[fi];
                }
                write++;
            }
            triangles.RemoveRange(write, count - write);
            if (write < surfaceCount) surfaces.RemoveRange(write, surfaceCount - write);
        }

        private static TriangleKey CanonicalKey(int[] triangle, bool reversed)
        {
            int a = triangle[0], b = reversed ? triangle[2] : triangle[1], c = reversed ? triangle[1] : triangle[2];
            int min = 0;
            if (b < a && b <= c) min = 1;
            else if (c < a && c <= b) min = 2;
            if (min == 1) { int t = a; a = b; b = c; c = t; }
            else if (min == 2) { int t = c; c = b; b = a; a = t; }
            return new TriangleKey(a, b, c);
        }

        // +1 per edge whose reverse is used by an outside face and whose own direction is
        // not, -1 for the opposite conflict, 0 when unused or balanced.
        private static int TwinScore(int[] triangle, Dictionary<long, int> outside)
        {
            int score = 0;
            for (int k = 0; k < 3; k++)
            {
                int a = triangle[k], b = triangle[(k + 1) % 3];
                int same, opposite;
                outside.TryGetValue(DirectedKey(a, b), out same);
                outside.TryGetValue(DirectedKey(b, a), out opposite);
                if (opposite > 0 && same == 0) score++;
                else if (same > 0 && opposite == 0) score--;
            }
            return score;
        }

        private static bool BuildOpposite(List<double[]> coords, List<int[]> triangles, out int[] opposite, out string error)
        {
            error = null;
            opposite = new int[triangles.Count * 3];
            var directed = new Dictionary<long, int>(triangles.Count * 3, CylinderEdgeComparer.Instance);
            for (int fi = 0; fi < triangles.Count; fi++)
            {
                int[] t = triangles[fi];
                double[] p0 = coords[t[0]], p1 = coords[t[1]], p2 = coords[t[2]];
                double area = Length(Cross(Sub(p1, p0), Sub(p2, p0))) * 0.5;
                if (!(area > 1e-12)) { error = "存在零面积三角面"; return false; }
                for (int k = 0; k < 3; k++)
                {
                    long key = DirectedKey(t[k], t[(k + 1) % 3]);
                    if (directed.ContainsKey(key)) { error = "非流形有向边（重复面或绕序冲突）"; return false; }
                    directed.Add(key, fi);
                }
            }
            for (int fi = 0; fi < triangles.Count; fi++)
            {
                int[] t = triangles[fi];
                for (int k = 0; k < 3; k++)
                {
                    int other;
                    if (!directed.TryGetValue(DirectedKey(t[(k + 1) % 3], t[k]), out other))
                    {
                        error = "网格存在开放边（需要封闭实体）";
                        return false;
                    }
                    opposite[fi * 3 + k] = other;
                }
            }
            return true;
        }

        // Reverse every triangle of a connected shell whose signed volume is negative.
        private static bool OrientComponentsOutward(List<int[]> triangles, List<double[]> coords, int[] opposite)
        {
            int count = triangles.Count;
            var seen = new bool[count];
            var queue = new Queue<int>();
            bool flippedAny = false;
            for (int seed = 0; seed < count; seed++)
            {
                if (seen[seed]) continue;
                var component = new List<int>();
                seen[seed] = true;
                queue.Enqueue(seed);
                while (queue.Count > 0)
                {
                    int f = queue.Dequeue();
                    component.Add(f);
                    for (int k = 0; k < 3; k++)
                    {
                        int g = opposite[f * 3 + k];
                        if (!seen[g]) { seen[g] = true; queue.Enqueue(g); }
                    }
                }
                int[] first = triangles[component[0]];
                double[] origin = coords[first[0]];
                double volume = 0;
                foreach (int f in component)
                {
                    int[] t = triangles[f];
                    double[] p0 = coords[t[0]], p1 = coords[t[1]], p2 = coords[t[2]];
                    volume += Dot(Sub(p0, origin), Cross(Sub(p1, origin), Sub(p2, origin))) / 6.0;
                }
                if (volume < 0)
                {
                    foreach (int f in component)
                    {
                        int[] t = triangles[f];
                        int swap = t[1]; t[1] = t[2]; t[2] = swap;
                    }
                    flippedAny = true;
                }
            }
            return flippedAny;
        }

        private static bool OnCylinder(double[] point, ResolvedCylinder cylinder, double tolerance)
        {
            double[] relative = Sub(point, cylinder.Origin);
            double axial = Dot(relative, cylinder.Axis);
            if (axial < -tolerance || axial > cylinder.Height + tolerance) return false;
            double[] radial = Sub(relative, Scale(cylinder.Axis, axial));
            return Math.Abs(Length(radial) - cylinder.Radius) <= tolerance;
        }

        private static long DirectedKey(int a, int b)
        {
            return ((long)a << 32) | (uint)b;
        }

        private const long CircleKeyBit = long.MinValue;

        private static long UndirectedKey(int a, int b)
        {
            return a < b ? (((long)a << 32) | (uint)b) : (((long)b << 32) | (uint)a);
        }

        // A circle arc can span the same two vertices as a straight cut edge; keep the
        // circle namespace separate so both edges remain distinct entities.
        private static long EdgeLookupKey(HalfEdge edge)
        {
            long key = UndirectedKey(edge.A, edge.B);
            return edge.CircleDir != 0 ? key | CircleKeyBit : key;
        }

        private static int FindRoot(int[] parent, int index)
        {
            while (parent[index] != index)
            {
                parent[index] = parent[parent[index]];
                index = parent[index];
            }
            return index;
        }

        private static void JoinDomains(int[] parent, int a, int b)
        {
            int ra = FindRoot(parent, a), rb = FindRoot(parent, b);
            if (ra != rb) parent[ra] = rb;
        }

        private static double[] Ortho(double[] normal)
        {
            double[] candidate = Math.Abs(normal[0]) < 0.8 ? new[] { 1.0, 0.0, 0.0 } : new[] { 0.0, 1.0, 0.0 };
            double[] axis = Cross(normal, candidate);
            double length = Length(axis);
            if (!(length > 1e-9))
            {
                axis = Cross(normal, new[] { 0.0, 0.0, 1.0 });
                length = Length(axis);
            }
            return new[] { axis[0] / length, axis[1] / length, axis[2] / length };
        }

        private static double[] Sub(double[] a, double[] b)
        {
            return new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
        }

        private static double[] Cross(double[] a, double[] b)
        {
            return new[]
            {
                a[1] * b[2] - a[2] * b[1],
                a[2] * b[0] - a[0] * b[2],
                a[0] * b[1] - a[1] * b[0]
            };
        }

        private static double Dot(double[] a, double[] b)
        {
            return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        }

        private static double[] Scale(double[] a, double factor)
        {
            return new[] { a[0] * factor, a[1] * factor, a[2] * factor };
        }

        private static double Length(double[] a)
        {
            return Math.Sqrt(Dot(a, a));
        }

        private static string Coord(double value, StepLineFaceOptions options)
        {
            return Number(value, options.CoordinateDecimals);
        }

        private static string Dir(double value, StepLineFaceOptions options)
        {
            return Number(value, options.DirectionDecimals);
        }

        private static string Number(double value, int decimals)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) throw new InvalidDataException("STEP 数值非有限");
            double rounded = Math.Round(value, decimals, MidpointRounding.AwayFromZero);
            if (rounded == 0) rounded = 0;
            string text = rounded.ToString("0." + new string('#', decimals), CultureInfo.InvariantCulture);
            if (text.IndexOf('.') < 0) text += ".";
            if (text == "-0.") text = "0.";
            return text;
        }

        private static string Text(string value)
        {
            if (value == null) value = "";
            bool ascii = true;
            foreach (char c in value) if (c < 32 || c > 126) { ascii = false; break; }
            if (ascii) return "'" + value.Replace("'", "''") + "'";
            var builder = new StringBuilder("'\\X2\\");
            foreach (char c in value) builder.Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            builder.Append("\\X0\\'");
            return builder.ToString();
        }
    }
}
