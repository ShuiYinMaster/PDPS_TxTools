using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.FootingPlanExport
{
    // 截面轮廓取 JT 的流程（2402 反编译核查结果）：
    //
    //   1. 建立临时截平面并激活，让图形视图生成轮廓。
    //   2. TxGraphicSectioningUtilsEx.GetPrimaryComponent(图形视图, 截平面)
    //        -> TxGraphicSectioningUtilsImpl.GetPrimaryComponent(viewerId, sectionImpl)
    //        取回的正是 DnSectionCommands.CUiSecSaveContourAsComponentCmd 内部使用的那一个组件
    //        （TxGraphicViewer 本身是 TxViewerControl 并实现 ITxGraphicSectioning）。
    //   3. TxDocumentEx.SaveCollectionToJtAssembly -> appApproxCollectionExportToJT
    //        把该组件按指定路径写成 JT（PS 自身“导出到 Vis”与截面保存都用这个导出器）。
    //   4. 回退：ITxStorable.StorageObject -> TxLocalStorage.SaveComponent / TxLibraryStorage.FullPath。
    //
    // 不执行 DnSectionCommands.CUiSecSaveContourAsComponentCmd：该命令最后一步是
    // ComponentOperations.CopyComponentToLibrary（原生交互命令），必然弹出
    // “Save Component As” 窗口。这里直接取组件，因此整条链路无窗口、无人工确认。
    //
    // 注：TxPhysicalRoot.CreateSectionCut（apiSectionComponentCreateSectionCutAsLocalComponent）
    // 在 2402 直接抛 SEHException，PS 自身命令也不使用它，已弃用。
    internal static class PsSectionService
    {
        private const string SectionNamePrefix = "FootingPlane_";
        private static bool _sceneUncertain;

        static PsSectionService()
        {
            // TxTools.dll 位于 DotNetCommands\TxTools 子目录，默认探测路径不一定包含
            // PS 的 eMPower 目录，这里按 Tecnomatix.Engineering 的安装位置补解析。
            AppDomain.CurrentDomain.AssemblyResolve += ResolvePsAssembly;
        }

        private static Assembly ResolvePsAssembly(object sender, ResolveEventArgs args)
        {
            try
            {
                string requested = new AssemblyName(args.Name).Name;
                if (!string.Equals(requested, "EngineeringInternalExtension", StringComparison.OrdinalIgnoreCase)) return null;
                foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string name;
                    try { name = loaded.GetName().Name; } catch (Exception) { continue; }
                    if (string.Equals(name, requested, StringComparison.OrdinalIgnoreCase)) return loaded;
                }
                string directory = Path.GetDirectoryName(typeof(TxApplication).Assembly.Location);
                if (string.IsNullOrEmpty(directory)) return null;
                string candidate = Path.Combine(directory, requested + ".dll");
                return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
            }
            catch (Exception) { return null; }
        }

        internal static string Export(TxDocument document, double height, CacheSession cache,
                                      CancellationToken token, Action<int, string> progress)
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                throw new InvalidOperationException("截面 SDK 必须在 PS 主线程调用。");
            if (_sceneUncertain) throw new InvalidOperationException("上次临时对象清理未完成，请检查工程并重启 PS 后重试。");
            if (document == null || document != TxApplication.ActiveDocument) throw new InvalidOperationException("当前工程已改变。");
            if (double.IsNaN(height) || double.IsInfinity(height)) throw new ArgumentException("Z 距离必须是有限数值。");
            var viewer = TxApplication.ViewersManager.GraphicViewer;
            if (viewer == null) throw new InvalidOperationException("没有活动的图形视图。");
            token.ThrowIfCancellationRequested();

            progress(5, "读取场景范围");
            TxBoundingBox sceneBox = RequirePlaneCrossesScene(document, height);
            cache.PlaneToleranceMm = PlaneTolerance(sceneBox);
            cache.Trace("平面容差 " + cache.PlaneToleranceMm.ToString("0.######", CultureInfo.InvariantCulture) + " mm");

            string sectionName = AsciiName(SectionNamePrefix, cache.RunId);
            double centerX = 0, centerY = 0, sizeX = 10000, sizeY = 10000;
            if (sceneBox != null)
            {
                centerX = (sceneBox.Lower.X + sceneBox.Higher.X) / 2;
                centerY = (sceneBox.Lower.Y + sceneBox.Higher.Y) / 2;
                sizeX = PlaneSize(sceneBox.Higher.X - sceneBox.Lower.X);
                sizeY = PlaneSize(sceneBox.Higher.Y - sceneBox.Lower.Y);
            }
            var location = new TxTransformation();
            location.Translation = new TxVector(centerX, centerY, height);

            string sectionId = null;
            string jt = null;
            Exception failure = null;
            var cleanupErrors = new List<string>();
            var oldSections = new List<ITxSection>();
            foreach (ITxObject obj in document.PhysicalRoot.GetAllDescendants(new TxTypeFilter(typeof(ITxSection))))
            {
                var existing = obj as ITxSection;
                if (existing != null && existing.Active) oldSections.Add(existing);
            }
            bool oldContours = viewer.ShowContours, oldClip = viewer.Clip, oldCut = viewer.Cut;
            var undo = SceneUndoScope.Begin(document, "导出地脚图");
            try
            {
                token.ThrowIfCancellationRequested(); undo.EnsureDocument();
                progress(12, "生成截面轮廓");
                token.ThrowIfCancellationRequested();
                // 只让本次的截平面贡献轮廓；原有截平面在 finally 恢复。
                foreach (var existing in oldSections) existing.Active = false;
                var section = document.PhysicalRoot.CreateSection(new TxSectionCreationData(sectionName, location, new TxVector(sizeX, sizeY, 1)));
                if (section == null) throw new IOException("PS 没有返回截平面。");
                sectionId = section.Id;
                section.Active = true;

                token.ThrowIfCancellationRequested(); undo.EnsureDocument();
                ITxComponent cut = WaitPrimaryComponent(viewer, section, token, cache);
                if (cut == null) throw new ContourUnavailableException(ContourUnavailableMessage(document, height));
                cache.Trace("取得截面组件 " + SafeId(cut));

                token.ThrowIfCancellationRequested(); undo.EnsureDocument();
                progress(26, "导出截面 JT");
                jt = ProduceJt(cut, cache, token, progress);
                token.ThrowIfCancellationRequested(); undo.EnsureDocument();
                progress(40, "截面 JT 已就绪");
            }
            catch (OperationCanceledException error) { failure = error; }
            catch (ContourOutputNotFoundException error) { failure = error; }
            catch (Exception error) { failure = new IOException("生成截面 JT 失败：" + Describe(error), error); }
            finally
            {
                cache.Trace("恢复 PS 场景");
                try { undo.EnsureDocument(); DeleteOwned(document, sectionId, sectionName); }
                catch (Exception error) { cleanupErrors.Add("移除临时截平面：" + error.Message); }
                foreach (var existing in oldSections)
                    try { undo.EnsureDocument(); existing.Active = true; }
                    catch (Exception error) { cleanupErrors.Add("恢复原截平面：" + error.Message); }
                try
                {
                    undo.EnsureDocument();
                    viewer.ShowContours = oldContours;
                    viewer.Clip = oldClip;
                    viewer.Cut = oldCut;
                    if (oldContours) viewer.UpdateContours();
                }
                catch (Exception error) { cleanupErrors.Add("恢复截面显示：" + error.Message); }
                try { undo.Dispose(); }
                catch (Exception error) { cleanupErrors.Add("结束撤销分组：" + error.Message); }
                cache.SceneDetached = cleanupErrors.Count == 0;
                _sceneUncertain |= cleanupErrors.Count != 0;
                cache.Trace(cache.SceneDetached ? "PS 场景已恢复" : "PS 场景恢复异常");
            }

            if (failure != null)
            {
                if (failure is OperationCanceledException) throw failure;
                if (cleanupErrors.Count > 0)
                    throw new IOException(failure.Message + "\n临时对象清理未完成，缓存已保留：\n" + string.Join("\n", cleanupErrors), failure);
                throw failure;
            }
            if (cleanupErrors.Count > 0)
                throw new IOException("截面缓存已生成，但临时对象清理未完成，缓存已保留：\n" + string.Join("\n", cleanupErrors));
            return jt;
        }

        // 图形视图的轮廓由渲染侧生成，同步 SDK 链不会等它；按两种 Clip 状态各刷新一次，
        // 直接轮询截面组件本身，而不是原生命令的 enabler。
        private static ITxComponent WaitPrimaryComponent(TxGraphicViewer viewer, ITxSection section,
                                                         CancellationToken token, CacheSession cache)
        {
            bool[] clipModes = { true, false };
            for (int index = 0; index < clipModes.Length; index++)
            {
                viewer.Clip = clipModes[index];
                viewer.Cut = false;
                viewer.ShowContours = true;
                try { viewer.UpdateContours(); }
                catch (Exception) { }
                try { TxApplication.RefreshDisplay(); }
                catch (Exception) { }

                var watch = Stopwatch.StartNew();
                int round = 0, timeoutMs = index == 0 ? 4000 : 2500;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    ITxComponent cut = TryGetPrimaryComponent(viewer, section);
                    if (cut != null) return cut;
                    if (watch.ElapsedMilliseconds >= timeoutMs) break;
                    if (round % 8 == 0)
                    {
                        try { viewer.UpdateContours(); TxApplication.RefreshDisplay(); }
                        catch (Exception) { }
                    }
                    round++;
                    Application.DoEvents();
                    Thread.Sleep(25);
                }
                cache.Trace("Clip=" + (clipModes[index] ? "开" : "关") + " 未取到截面组件");
            }
            return null;
        }

        // 单独成方法并禁止内联：内部程序集缺失或原生调用抛 SEH 时，调用方仍能继续处理。
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ITxComponent TryGetPrimaryComponent(TxGraphicViewer viewer, ITxSection section)
        {
            try { return EngineeringInternalExtension.TxGraphicSectioningUtilsEx.GetPrimaryComponent(viewer, section); }
            catch (Exception) { return null; }
        }

        // 近似几何导出：与 PS 自身的截面保存写出的 JT 同源（appApproxCollectionExportToJT）。
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryApproximationExport(ITxComponent cut, string target, out string error)
        {
            error = null;
            try
            {
                // 与 PS 自身的 ExportToVis 调用保持一致：只改格式、版本与语言，
                // 其余开关沿用原生默认值。显式关掉精确几何：转换器只认近似折线。
                var exportData = new EngineeringInternalExtension.TxJtExportDataEx(target);
                exportData.TargetJtFormat = EngineeringInternalExtension.TxJtExportDataEx.TxJtFormatEx.Monolithic;
                exportData.TargetJtVersion = EngineeringInternalExtension.DataTypes.TxJtVersionDataEx.TxJtVersionEx.JtVersion106;
                exportData.ShouldIncludeExactGeometry = false;
                exportData.LanguageAbbreviation = "ENU";
                var nodes = new TxObjectList();
                nodes.Add((ITxObject)cut);
                new EngineeringInternalExtension.TxDocumentEx().SaveCollectionToJtAssembly(nodes, exportData);
                return true;
            }
            catch (Exception error2)
            {
                error = Describe(error2);
                return false;
            }
        }

        // 本地组件保存：公共 SDK，TxLocalStorage.SaveComponent 返回 JT 全路径。
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryLocalSave(ITxComponent cut, out string source, out string error)
        {
            source = null;
            error = null;
            try
            {
                var storable = cut as ITxStorable;
                if (storable == null) { error = "截面组件不支持存储。"; return false; }
                TxStorage storage = storable.StorageObject;
                var local = storage as TxLocalStorage;
                if (local != null) { source = local.SaveComponent(); return !string.IsNullOrEmpty(source); }
                var library = storage as TxLibraryStorage;
                if (library != null) { source = library.FullPath; return !string.IsNullOrEmpty(source); }
                error = "未知存储类型：" + (storage == null ? "null" : storage.GetType().FullName);
                return false;
            }
            catch (Exception error2)
            {
                error = Describe(error2);
                return false;
            }
        }

        private static string ProduceJt(ITxComponent cut, CacheSession cache, CancellationToken token,
                                        Action<int, string> progress)
        {
            token.ThrowIfCancellationRequested();
            string target = cache.BeginStaging();
            cache.Trace("写出近似 JT " + target);
            string exportError = null;
            bool exported;
            try { exported = TryApproximationExport(cut, target, out exportError); }
            catch (Exception error) { exported = false; exportError = Describe(error); }
            if (exported)
            {
                string staged;
                if (cache.TryCompleteStaging(out staged)) { cache.Trace("近似 JT 已写出"); return staged; }
                exportError = "写出的文件不是有效 JT。";
            }
            cache.Trace("近似导出不可用：" + exportError);
            cache.DiscardStaging();

            token.ThrowIfCancellationRequested();
            progress(34, "保存截面组件 JT");
            string source = null, saveError = null;
            bool saved;
            try { saved = TryLocalSave(cut, out source, out saveError); }
            catch (Exception error) { saved = false; saveError = Describe(error); }
            if (saved)
            {
                cache.Trace("本地保存返回 " + source);
                return cache.StageStoredJt(source);
            }
            cache.Trace("本地保存不可用：" + saveError);
            throw new ContourOutputNotFoundException(
                "无法生成截面 JT。\n近似几何导出：" + exportError + "\n截面组件保存：" + saveError +
                "\n截面组件已取得，但两种无窗导出都没有产物。");
        }

        private static string SafeId(ITxComponent component)
        {
            try { return component.Id; }
            catch (Exception) { return "?"; }
        }

        // 原生失败的文本经常只有一句 “External component has thrown an exception.”，
        // 这里补上 HRESULT 与内层异常，便于定位是哪种原生故障。
        private static string Describe(Exception error)
        {
            var external = error as System.Runtime.InteropServices.ExternalException;
            string text = error.GetType().Name;
            if (external != null) text += "(0x" + external.ErrorCode.ToString("X8") + ")";
            if (!string.IsNullOrEmpty(error.Message)) text += "：" + error.Message;
            if (error.InnerException != null) text += " <- " + error.InnerException.GetType().Name + "：" + error.InnerException.Message;
            return text;
        }

        private static string AsciiName(string prefix, string runId)
        {
            string name = prefix + runId;
            foreach (char c in name)
                if (c > 0x7F) throw new InvalidOperationException("导出对象名称必须是 ASCII：" + name);
            return name;
        }

        private static string Fmt(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        // 平面必须穿过可见几何，否则不会产生轮廓，报错比等到最后更清楚。
        private static TxBoundingBox RequirePlaneCrossesScene(TxDocument document, double height)
        {
            var box = TryVisibleBox(document);
            if (box == null) return null;
            double low = box.Lower.Z, high = box.Higher.Z;
            if (height >= low && height <= high) return box;
            throw new ContourUnavailableException("Z " + Fmt(height) + " mm 不在场景可见范围 " + Fmt(low) + " ~ " + Fmt(high) +
                " mm 内，截平面不会切到任何零件。请调整距离后重试。");
        }

        // JT 顶点按 float32 存储，20 m 尺度的工程即使确实共面也会有约 0.002 mm 的高度抖动。
        // 容差只随坐标量级增长，取 2.5 倍 float32 相对精度，并保留 0.01 mm 下限。
        private static double PlaneTolerance(TxBoundingBox box)
        {
            double magnitude = 0;
            if (box != null && box.Lower != null && box.Higher != null)
                magnitude = Math.Max(Math.Max(Math.Abs(box.Lower.X), Math.Abs(box.Higher.X)),
                            Math.Max(Math.Max(Math.Abs(box.Lower.Y), Math.Abs(box.Higher.Y)),
                                Math.Max(Math.Abs(box.Lower.Z), Math.Abs(box.Higher.Z))));
            if (double.IsNaN(magnitude) || double.IsInfinity(magnitude)) return 0.01;
            return Math.Max(0.01, magnitude * 2.5e-7);
        }

        // 截平面需要覆盖整个模型，取 1.5 倍余量并限制在 1 m ~ 1000 m 之间。
        private static double PlaneSize(double extent)
        {
            if (double.IsNaN(extent) || double.IsInfinity(extent)) return 10000;
            return Math.Min(1000000, Math.Max(1000, extent * 1.5 + 1000));
        }

        private static TxBoundingBox TryVisibleBox(TxDocument document)
        {
            try
            {
                var calculator = new TxBoundingBoxCalculator();
                calculator.AddObject(document.PhysicalRoot);
                var box = calculator.CalculateVisibleObjectsBoundingBox();
                if (box == null || box.IsEmpty) return null;
                if (!Finite(box.Lower) || !Finite(box.Higher)) return null;
                return box;
            }
            catch (Exception) { return null; }
        }

        private static bool Finite(TxVector value)
            => value != null && !double.IsNaN(value.X) && !double.IsNaN(value.Y) && !double.IsNaN(value.Z) &&
               !double.IsInfinity(value.X) && !double.IsInfinity(value.Y) && !double.IsInfinity(value.Z);

        private static int CountCrossingComponents(TxDocument document, double height)
        {
            try
            {
                int count = 0, budget = 2000;
                foreach (ITxObject obj in document.PhysicalRoot.GetAllDescendants(new TxTypeFilter(typeof(ITxComponent))))
                {
                    if (--budget < 0) break;
                    var calculator = new TxBoundingBoxCalculator();
                    calculator.AddObject(obj);
                    var box = calculator.CalculateBoundingBox();
                    if (box == null || box.IsEmpty) continue;
                    if (box.Lower.Z <= height && box.Higher.Z >= height) count++;
                }
                return count;
            }
            catch (Exception) { return -1; }
        }

        private static string ContourUnavailableMessage(TxDocument document, double height)
        {
            string message = "Z " + Fmt(height) + " mm 处没有生成截面轮廓。";
            var box = TryVisibleBox(document);
            if (box != null) message += "\n场景可见 Z 范围：" + Fmt(box.Lower.Z) + " ~ " + Fmt(box.Higher.Z) + " mm。";
            int crossing = CountCrossingComponents(document, height);
            if (crossing < 0) message += "\n无法统计穿过该高度的组件。";
            else if (crossing == 0) message += "\n穿过该高度的组件：0 个。请把 Z 距离改到零件的实际高度上。";
            else message += "\n穿过该高度的组件：" + crossing + " 个；轮廓没有出现在图形视图里，请取消隐藏模型后重试。";
            return message;
        }

        private static void DeleteOwned(TxDocument document, string id, string uniqueName)
        {
            if (id != null && document.DoesObjectExist(id)) document.GetObjectById(id).Delete();
            if (id == null)
            {
                foreach (ITxObject item in document.GetObjectsByName(uniqueName))
                    if (item.Name == uniqueName) item.Delete();
                if (document.GetObjectsByName(uniqueName).Count != 0)
                    throw new IOException("临时对象仍在场景中：" + uniqueName);
            }
            if (id != null && document.DoesObjectExist(id))
                throw new IOException("临时对象仍在场景中：" + uniqueName);
        }
    }

    internal sealed class ContourOutputNotFoundException : IOException
    {
        internal ContourOutputNotFoundException(string message) : base(message) { }
    }

    // 高度或可见性导致截不到几何：可恢复，主窗口会给出可直接照做的提示。
    internal sealed class ContourUnavailableException : InvalidOperationException
    {
        internal ContourUnavailableException(string message) : base(message) { }
    }
}
