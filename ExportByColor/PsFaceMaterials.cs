using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Tecnomatix.Engineering;

namespace TxTools.ExportByColor
{
    internal static class PsFaceMaterials
    {
        internal const uint ModelGray = 0xffcccccc;
        private const int MaxElementCount = 5000000;
        private const string MeshVersion = "2402.5.0.1068";
        private const string BaseVersion = "2402.0.0.0890";
        private const BindingFlags DeclaredField = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        internal sealed class Snapshot
        {
            internal readonly uint[] Rgba;
            internal readonly bool[] ReverseWinding;
            internal readonly int PaletteTriangles;

            internal Snapshot(uint[] rgba, bool[] reverseWinding, int paletteTriangles)
            {
                Rgba = rgba;
                ReverseWinding = reverseWinding;
                PaletteTriangles = paletteTriangles;
            }
        }

        // Bind only the verified loaded DM implementation and matching runtime libraries.
        internal static bool SupportsRuntime()
        {
            if (!Environment.Is64BitProcess) return false;
            using var process = Process.GetCurrentProcess();
            if (!string.Equals(process.ProcessName, "Tune", StringComparison.OrdinalIgnoreCase)) return false;
            string root = Path.GetDirectoryName(process.MainModule.FileName);
            var expected = new Dictionary<string, (string Path, string Version)>(StringComparer.OrdinalIgnoreCase)
            {
                ["ApiBase.dll"] = ("ApiBase.dll", BaseVersion),
                ["ApiFuncGm.dll"] = (@"NewWorld\ApiFuncGm.dll", BaseVersion),
                ["ApiFuncApprox.dll"] = (@"DM\ApiFuncApprox.dll", MeshVersion),
                ["GfGraJt.dll"] = (@"DM\GfGraJt.dll", MeshVersion),
                ["Jt1022.dll"] = ("Jt1022.dll", "10.2.2.2"),
                ["dmtxutils.dll"] = ("dmtxutils.dll", "2402.2.0.1024")
            };
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProcessModule module in process.Modules)
            {
                if (!expected.TryGetValue(module.ModuleName, out var item)) continue;
                if (!matched.Add(module.ModuleName) ||
                    !string.Equals(Path.Combine(root, item.Path), module.FileName, StringComparison.OrdinalIgnoreCase) ||
                    module.FileVersionInfo.FileVersion != item.Version)
                    return false;
            }
            return expected.Count == matched.Count;
        }

        internal static unsafe Snapshot Read(ITxGeometry geometry, TxVector[] points,
            IEnumerable<int[]> triangles, CancellationToken cancellation)
        {
            var implField = FindField(geometry.GetType(), "_impl");
            var impl = implField?.GetValue(geometry);
            if (impl == null) return null;
            try
            {
                var idField = FindField(impl.GetType(), "_id");
                if (idField == null || !idField.FieldType.IsPointer ||
                    idField.FieldType.GetElementType().FullName != "ApiId")
                    return null;
                var id = (IntPtr)Pointer.Unbox(idField.GetValue(impl));
                if (id == IntPtr.Zero) return null;
                IntPtr gmObject = Geometry(id);
                if (gmObject == IntPtr.Zero) return null;
                IntPtr collector = Marshal.AllocHGlobal(512);
                try
                {
                    // Mesh collection, collect material, collect the occurrence-path table.
                    var options = new byte[12];
                    options[4] = 4;
                    options[6] = options[7] = 1;
                    MakeCollector(collector, gmObject, options);
                    try
                    {
                        return Collect(collector) ? ReadShapeMaterials(id, collector, points, triangles, cancellation) : null;
                    }
                    finally { DeleteCollector(collector); }
                }
                finally { Marshal.FreeHGlobal(collector); }
            }
            finally
            {
                GC.KeepAlive(impl);
                GC.KeepAlive(geometry);
            }
        }

        private static FieldInfo FindField(Type type, string name)
        {
            for (; type != null; type = type.BaseType)
            {
                var field = type.GetField(name, DeclaredField);
                if (field != null) return field;
            }
            return null;
        }

        private static Snapshot ReadShapeMaterials(IntPtr id, IntPtr collector, TxVector[] points,
            IEnumerable<int[]> triangles, CancellationToken cancellation)
        {
            int shapeCount = Count(collector);
            if (shapeCount <= 0 || shapeCount > MaxElementCount) return null;
            States(collector, out IntPtr shapes, out _, out IntPtr paths, out _);
            if (shapes == IntPtr.Zero || paths == IntPtr.Zero ||
                Marshal.ReadInt32(shapes, 8) != shapeCount || Marshal.ReadInt32(paths, 8) != shapeCount)
                throw new InvalidDataException("PS 形状或实例路径数量不匹配");
            IntPtr shapeData = Marshal.ReadIntPtr(shapes);
            IntPtr pathData = Marshal.ReadIntPtr(paths);
            if (shapeData == IntPtr.Zero || pathData == IntPtr.Zero)
                throw new InvalidDataException("PS 形状或路径表为空");

            IntPtr mesh = Marshal.AllocHGlobal(512);
            IntPtr stateStorage = Marshal.AllocHGlobal(IntPtr.Size);
            try
            {
                NewMesh(mesh);
                try
                {
                    if (!ReadMesh(id, 0, mesh, false)) return null;
                    int faceCount = Faces(mesh);
                    if (faceCount <= 0) return null;
                    uint[] rgba = ReadMeshColors(mesh, faceCount);
                    bool[] reverse = MatchTriangles(mesh, rgba.Length, points, triangles, cancellation);
                    int faceOffset = 0, paletteTriangles = 0;
                    IntPtr paletteType = PaletteType();
                    for (int i = 0; i < shapeCount; i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var shape = Marshal.ReadIntPtr(shapeData, i * IntPtr.Size);
                        if (shape == IntPtr.Zero) throw new InvalidDataException("PS 形状列表含空形状");
                        var topo = Topology(shape);
                        if (topo == IntPtr.Zero) continue;
                        uint count = AtomCount(topo);
                        if (count > rgba.Length - faceOffset)
                            throw new InvalidDataException("PS 形状的三角面跨度超出近似网格");
                        var palette = FindPalette(shape, paletteType);
                        if (count != 0 && palette != IntPtr.Zero && PaletteSize(palette) != 0)
                        {
                            ulong path = unchecked((ulong)Marshal.ReadInt64(pathData, i * sizeof(ulong)));
                            ApplyPalette(shape, topo, palette, path, count, rgba, faceOffset, stateStorage, cancellation);
                            paletteTriangles += (int)count;
                        }
                        faceOffset += (int)count;
                    }
                    if (faceOffset != rgba.Length)
                        throw new InvalidDataException("PS 形状三角面数与近似网格不一致");
                    // Zero alpha is an explicit material value, including on colored glass.
                    return new Snapshot(rgba, reverse, paletteTriangles);
                }
                finally { DeleteMesh(mesh); }
            }
            finally
            {
                Marshal.FreeHGlobal(stateStorage);
                Marshal.FreeHGlobal(mesh);
            }
        }

        private static IntPtr FindPalette(IntPtr shape, IntPtr paletteType)
        {
            uint attributes = NumAttributes(shape);
            if (attributes > MaxElementCount) throw new InvalidDataException("PS 形状属性数量异常");
            for (int i = 0; i < attributes; i++)
                if (GetAttribute(shape, i, out IntPtr attribute, out IntPtr qualifier) &&
                    attribute != IntPtr.Zero && qualifier == IntPtr.Zero && OfType(attribute, paletteType))
                    return attribute;
            return IntPtr.Zero;
        }

        private static void ApplyPalette(IntPtr shape, IntPtr topo, IntPtr palette, ulong path, uint count,
            uint[] rgba, int offset, IntPtr stateStorage, CancellationToken cancellation)
        {
            uint groups = PaletteSize(palette);
            if (groups != FaceGroups(topo))
                throw new InvalidDataException("PS 调色板的面组数与拓扑不匹配");
            var colorsBySlot = new Dictionary<uint, uint>();
            for (uint atom = 0; atom < count; atom++)
            {
                if ((atom & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                if (!FaceGroupOfAtom(topo, atom, out uint group) || group >= groups)
                    throw new InvalidDataException("PS 三角面的面组超出调色板范围");
                uint slot = PaletteAt(palette, group);
                if (!colorsBySlot.TryGetValue(slot, out uint color))
                    colorsBySlot.Add(slot, color = ResolveMaterial(shape, path, slot, stateStorage));
                int i = offset + (int)atom;
                // Approximation APIs may omit the palette's alpha. A mismatch
                // in alpha alone does not invalidate the triangle mapping.
                if (rgba[i] != ModelGray && ((rgba[i] ^ color) & 0xffffffu) != 0)
                    throw new InvalidDataException("PS 近似材质与调色板范围不匹配");
                if ((color >> 24) != 255 || (rgba[i] >> 24) == 255) rgba[i] = color;
            }
        }

        private static uint ResolveMaterial(IntPtr shape, ulong path, uint slot, IntPtr storage)
        {
            Marshal.WriteIntPtr(storage, IntPtr.Zero);
            if (NodeState(shape, storage, path, slot) != storage)
                throw new InvalidDataException("PS 调色板材质状态读取失败");
            try
            {
                var state = Marshal.ReadIntPtr(storage);
                var material = state == IntPtr.Zero ? IntPtr.Zero : NodeMaterial(state);
                var diffuse = material == IntPtr.Zero ? IntPtr.Zero : DiffuseColor(material);
                if (diffuse == IntPtr.Zero)
                    throw new InvalidDataException("PS 调色板包含不可读取的材质槽");
                var channels = new float[4];
                Marshal.Copy(diffuse, channels, 0, channels.Length);
                uint rgba = 0;
                for (int i = 0; i < channels.Length; i++)
                {
                    float value = channels[i];
                    if (float.IsNaN(value) || value < 0 || value > 1)
                        throw new InvalidDataException("PS 材质颜色越界");
                    rgba |= (uint)Math.Round(value * 255.0, MidpointRounding.AwayFromZero) << (8 * i);
                }
                return rgba;
            }
            finally { ReleaseNodeState(storage); }
        }

        private static uint[] ReadMeshColors(IntPtr mesh, int faceCount)
        {
            int count = Vector(MaterialIndices(mesh), sizeof(int), out var ids);
            int materialCount = Vector(Materials(mesh), 20, out var materials);
            if (count != faceCount || materialCount == 0)
                throw new InvalidDataException("PS 近似网格材质数无效");
            var table = new uint[materialCount];
            for (int i = 0; i < materialCount; i++)
                Diffuse(IntPtr.Add(materials, i * 20), out table[i]);
            var rgba = new uint[faceCount];
            for (int i = 0; i < rgba.Length; i++)
            {
                int index = Marshal.ReadInt32(ids, i * sizeof(int));
                if ((uint)index >= materialCount) throw new InvalidDataException("PS 三角面材质索引越界");
                rgba[i] = table[index];
            }
            return rgba;
        }

        private static bool[] MatchTriangles(IntPtr mesh, int faceCount, TxVector[] points,
            IEnumerable<int[]> triangles, CancellationToken cancellation)
        {
            int pointCount = Vector(Points(mesh), 3 * sizeof(float), out var positions);
            int indexCount = Vector(Indices(mesh), sizeof(int), out var indices);
            if (indexCount != checked(faceCount * 3) || pointCount == 0)
                throw new InvalidDataException("PS 近似网格三角面索引数无效");
            var nativePoints = new float[checked(pointCount * 3)];
            Marshal.Copy(positions, nativePoints, 0, nativePoints.Length);
            var nativeIndices = new int[indexCount];
            Marshal.Copy(indices, nativeIndices, 0, indexCount);
            var reverse = new bool[faceCount];

            int face = 0;
            foreach (var tri in triangles)
            {
                if ((face & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                if (face >= faceCount) throw new InvalidDataException("SDK 网格三角面多于 PS 原生网格");
                int i = 3 * face;
                int a = nativeIndices[i], b = nativeIndices[i + 1], c = nativeIndices[i + 2];
                if ((uint)a >= pointCount || (uint)b >= pointCount || (uint)c >= pointCount)
                    throw new InvalidDataException("PS 近似网格的顶点索引越界");
                var p0 = points[tri[0]];
                var p1 = points[tri[1]];
                var p2 = points[tri[2]];
                bool forward = (Near(p0, nativePoints, a) && Near(p1, nativePoints, b) && Near(p2, nativePoints, c)) ||
                               (Near(p0, nativePoints, b) && Near(p1, nativePoints, c) && Near(p2, nativePoints, a)) ||
                               (Near(p0, nativePoints, c) && Near(p1, nativePoints, a) && Near(p2, nativePoints, b));
                if (!forward)
                {
                    reverse[face] = (Near(p0, nativePoints, a) && Near(p1, nativePoints, c) && Near(p2, nativePoints, b)) ||
                                    (Near(p0, nativePoints, b) && Near(p1, nativePoints, a) && Near(p2, nativePoints, c)) ||
                                    (Near(p0, nativePoints, c) && Near(p1, nativePoints, b) && Near(p2, nativePoints, a));
                    if (!reverse[face]) throw new InvalidDataException("SDK 与 PS 原生网格的面顺序不同，首个差异面 " + face);
                }
                face++;
            }
            if (face != faceCount) throw new InvalidDataException("SDK 与 PS 原生网格的三角面数量不同");
            return reverse;
        }

        private static bool Near(TxVector point, float[] coordinates, int index)
        {
            int offset = 3 * index;
            const double tolerance = 0.0002; // mm, accommodates conversion to native float coordinates.
            return Math.Abs(point.X - coordinates[offset]) <= tolerance &&
                   Math.Abs(point.Y - coordinates[offset + 1]) <= tolerance &&
                   Math.Abs(point.Z - coordinates[offset + 2]) <= tolerance;
        }

        private static int Vector(IntPtr vector, int stride, out IntPtr first)
        {
            if (vector == IntPtr.Zero) throw new InvalidDataException("PS 近似网格的数组为空");
            first = Marshal.ReadIntPtr(vector);
            long start = first.ToInt64();
            long end = Marshal.ReadIntPtr(vector, 8).ToInt64();
            long capacity = Marshal.ReadIntPtr(vector, 16).ToInt64();
            if (start < 0 || end < start || capacity < end || (end - start) % stride != 0 ||
                (end - start) / stride > MaxElementCount)
                throw new InvalidDataException("PS 近似网格数组边界无效");
            return (int)((end - start) / stride);
        }

        [DllImport("ApiFuncGm.dll", EntryPoint="?apiIdToGmObj@@YAPEAVGmObj@@AEBVApiId@@@Z", ExactSpelling=true)]
        static extern IntPtr Geometry(IntPtr id);

        [DllImport("GfGraJt.dll", EntryPoint="??0GfGraJtModelShapesCollector@@QEAA@AEBVGmObj@@AEBVParameters@0@@Z", ExactSpelling=true)]
        static extern IntPtr MakeCollector(IntPtr p, IntPtr geom, [In] byte[] options);

        [DllImport("GfGraJt.dll", EntryPoint="??1GfGraJtModelShapesCollector@@QEAA@XZ", ExactSpelling=true)]
        static extern void DeleteCollector(IntPtr p);

        [DllImport("GfGraJt.dll", EntryPoint="?execute@GfGraJtModelShapesCollector@@QEAA_NXZ",ExactSpelling=true)]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool Collect(IntPtr p);

        [DllImport("GfGraJt.dll", EntryPoint="?count@GfGraJtModelShapesCollector@@QEBAHXZ",ExactSpelling=true)]
        static extern int Count(IntPtr p);

        [DllImport("GfGraJt.dll", EntryPoint="?getStates@GfGraJtModelShapesCollector@@QEBAXAEAPEBV?$SharedPtrVec@VJtShape@@@Jt@@AEAPEBV?$SharedPtrVec@VJtXform@@@3@AEAPEBV?$JtVec@_KV?$JtDefaultAllocator@_K@@@@AEAPEBV?$JtVec@V?$JtFixedVec@M$03@@V?$JtDefaultAllocator@V?$JtFixedVec@M$03@@@@@@@Z",ExactSpelling=true)]
        static extern void States(IntPtr p,out IntPtr shapes,out IntPtr xforms,out IntPtr paths,out IntPtr colors);

        [DllImport("dmtxutils.dll", EntryPoint="?getShapeConstTopoMesh@DmTxUtilsTopology@@SAPEBVJtTopoMesh@@PEBVJtNode@@@Z", ExactSpelling=true)]
        static extern IntPtr Topology(IntPtr shape);

        [DllImport("Jt1022.dll", EntryPoint="?numAtoms@JtTopoMesh@@QEBAIXZ", ExactSpelling=true)]
        static extern uint AtomCount(IntPtr mesh);

        [DllImport("Jt1022.dll",EntryPoint="?getAttribute@JtNode@@QEBA_NHAEAPEAVJtAttribute@@AEAPEAVJtPathQual@@@Z",ExactSpelling=true)]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool GetAttribute(IntPtr node,int index,out IntPtr attr,out IntPtr qualifier);

        [DllImport("Jt1022.dll",EntryPoint="?numAttributes@JtNode@@QEBAIXZ",ExactSpelling=true)]
        static extern uint NumAttributes(IntPtr shape);

        [DllImport("Jt1022.dll",EntryPoint="?isOfType@JtBase@@QEBA_NAEBVJtType@@@Z",ExactSpelling=true)]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool OfType(IntPtr instance,IntPtr type);

        [DllImport("Jt1022.dll",EntryPoint="?classTypeID@PaletteMap@Jt@@SAAEBVJtType@@XZ",ExactSpelling=true)]
        static extern IntPtr PaletteType();

        [DllImport("Jt1022.dll",EntryPoint="?paletteSize@PaletteMap@Jt@@QEBAIXZ",ExactSpelling=true)]
        static extern uint PaletteSize(IntPtr palette);

        [DllImport("Jt1022.dll",EntryPoint="?value@PaletteMap@Jt@@QEBAII@Z",ExactSpelling=true)]
        static extern uint PaletteAt(IntPtr palette,uint key);

        [DllImport("Jt1022.dll",EntryPoint="?numFaceGroups@JtTopoMesh@@QEBAIXZ",ExactSpelling=true)]
        static extern uint FaceGroups(IntPtr topo);

        [DllImport("Jt1022.dll",EntryPoint="?atomToFaceGroup@JtTopoMesh@@QEBA_NIAEAI@Z",ExactSpelling=true)]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool FaceGroupOfAtom(IntPtr topo,uint atom,out uint group);

        [DllImport("Jt1022.dll",EntryPoint="?state@JtNode@@QEBA?AV?$SharedPtr@VJtState@@U?$Deletor@VJtState@@@Jt@@@Jt@@_KI@Z",ExactSpelling=true)]
        static extern IntPtr NodeState(IntPtr shape,IntPtr result,ulong path,uint stateKey);

        [DllImport("Jt1022.dll",EntryPoint="??1?$SharedPtr@VJtState@@U?$Deletor@VJtState@@@Jt@@@Jt@@QEAA@XZ",ExactSpelling=true)]
        static extern void ReleaseNodeState(IntPtr result);

        [DllImport("Jt1022.dll",EntryPoint="?material@JtState@@QEBAPEBVMaterial@Jt@@XZ",ExactSpelling=true)]
        static extern IntPtr NodeMaterial(IntPtr state);

        [DllImport("Jt1022.dll",EntryPoint="?diffuseColor@Material@Jt@@QEBAAEBV?$JtFixedVec@M$03@@XZ",ExactSpelling=true)]
        static extern IntPtr DiffuseColor(IntPtr material);

        [DllImport("ApiBase.dll", EntryPoint="??0ApiApproxAndMaterialData@@QEAA@XZ", ExactSpelling=true)]
        static extern IntPtr NewMesh(IntPtr data);

        [DllImport("ApiBase.dll", EntryPoint="??1ApiApproxAndMaterialData@@QEAA@XZ", ExactSpelling=true)]
        static extern void DeleteMesh(IntPtr data);

        [DllImport("ApiFuncApprox.dll", EntryPoint="?apiApproxObjGetApproximationAndMaterial@@YA_NAEBVApiId@@HAEAVApiApproxAndMaterialData@@_N@Z", ExactSpelling=true)]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern bool ReadMesh(IntPtr id, int level, IntPtr data, [MarshalAs(UnmanagedType.I1)] bool lines);

        [DllImport("ApiBase.dll", EntryPoint="?numberOfFaces@ApiApproxAndMaterialData@@QEAAJXZ", ExactSpelling=true)]
        static extern int Faces(IntPtr data);

        [DllImport("ApiBase.dll", EntryPoint="?points@ApiApproxAndMaterialData@@QEBAAEBV?$vector@VRTVec3F@@V?$allocator@VRTVec3F@@@std@@@std@@XZ", ExactSpelling=true)]
        static extern IntPtr Points(IntPtr data);

        [DllImport("ApiBase.dll", EntryPoint="?indices@ApiApproxAndMaterialData@@QEAAAEBV?$vector@HV?$allocator@H@std@@@std@@XZ", ExactSpelling=true)]
        static extern IntPtr Indices(IntPtr data);

        [DllImport("ApiBase.dll", EntryPoint="?materialIndices@ApiApproxAndMaterialData@@QEBAAEBV?$vector@HV?$allocator@H@std@@@std@@XZ", ExactSpelling=true)]
        static extern IntPtr MaterialIndices(IntPtr data);

        [DllImport("ApiBase.dll", EntryPoint="?materials@ApiApproxAndMaterialData@@QEBAAEBV?$vector@VApiGraMaterial@@V?$allocator@VApiGraMaterial@@@std@@@std@@XZ", ExactSpelling=true)]
        static extern IntPtr Materials(IntPtr data);

        [DllImport("ApiBase.dll", EntryPoint="?getDiffuse@ApiGraMaterial@@QEBA?AVApiGraColor@@XZ", ExactSpelling=true)]
        static extern IntPtr Diffuse(IntPtr material, out uint rgba);
    }
}
