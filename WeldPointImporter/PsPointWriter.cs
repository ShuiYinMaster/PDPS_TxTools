using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;
using TxTools.Common;

namespace TxTools.WeldPointImporter
{
    internal sealed class PointWriteResult
    {
        internal string OperationName, OperationId, Error;
        internal int Created, Updated, Skipped;
        internal bool SceneMayHaveChanged;
    }

    internal static class PsPointWriter
    {
        internal enum ConflictChoice { Cancel, RefreshAll, NewOnly }

        internal static PointWriteResult Create(TxDocument document, long generation, string operationName,
            IReadOnlyList<ImportPoint> points, bool createMfg, Func<int, int, ConflictChoice> choose)
        {
            VerifyDocument(document, generation);
            if (points.Count == 0 || string.IsNullOrWhiteSpace(operationName)) throw new ArgumentException("请填写操作名称并保留至少一个点。");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var point in points)
            {
                if (string.IsNullOrWhiteSpace(point.Name)) throw new InvalidOperationException("点列表含空名称。");
                if (!names.Add(point.Name)) throw new InvalidOperationException("待创建点存在同名 “" + point.Name + "”。请编辑名称或使用自定义编号。");
            }
            var existing = new Dictionary<string, TxWeldPoint>(StringComparer.OrdinalIgnoreCase);
            string ambiguous = null;
            if (createMfg)
                foreach (TxWeldPoint point in document.MfgRoot.GetAllDescendants(new TxTypeFilter(typeof(TxWeldPoint))))
                {
                    string name = point.Name;
                    if (!names.Contains(name)) continue;
                    if (existing.ContainsKey(name)) ambiguous = name;
                    else existing.Add(name, point);
                }

            int added = points.Count - existing.Count;
            var result = new PointWriteResult();
            if (existing.Count > 0)
            {
                var choice = choose(existing.Count, added);
                if (choice == ConflictChoice.Cancel) return null;
                VerifyDocument(document, generation);
                if (choice == ConflictChoice.NewOnly)
                {
                    result.Skipped = existing.Count;
                    if (added == 0) return result;
                }
                else if (ambiguous != null)
                    throw new InvalidOperationException("工程中有多个名为 “" + ambiguous + "” 的 MFG 焊点，无法唯一匹配。请先消除重名或仅导入新增焊点。");
            }
            var root = document.OperationRoot;
            if (added > 0)
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ITxObject op in root.GetDirectDescendants(new TxTypeFilter(typeof(ITxOperation)))) used.Add(op.Name);
                if (existing.Count == 0 && used.Contains(operationName))
                    throw new InvalidOperationException("操作树根节点已存在 “" + operationName + "”。请更改操作名称。");
                string baseName = operationName;
                for (int suffix = 2; used.Contains(operationName); suffix++) operationName = baseName + "_" + suffix;
            }
            var operationData = new TxWeldOperationCreationData(operationName);
            if (added > 0 && !root.CanCreateWeldOperation(operationData)) throw new InvalidOperationException("当前工程无法创建焊接操作，请确认研究处于可编辑状态。");
            string step = "创建焊接操作";
            try
            {
                using (var transaction = SceneUndoScope.Begin(document, "焊点提取"))
                {
                    transaction.EnsureDocument();
                    result.SceneMayHaveChanged = true;
                    var operation = added > 0 ? root.CreateWeldOperation(operationData) : null;
                    if (added > 0 && operation == null) throw new InvalidOperationException("SDK 未返回焊接操作。");
                    result.OperationName = operation?.Name;
                    result.OperationId = operation?.Id;
                    foreach (var point in points)
                    {
                        step = "创建焊点 “" + point.Name + "”";
                        transaction.EnsureDocument();
                        var position = new TxVector(point.X, point.Y, point.Z);
                        if (existing.TryGetValue(point.Name, out var match))
                        {
                            if (result.Skipped > 0) continue;
                            step = "刷新焊点 “" + point.Name + "”";
                            if (!string.Equals(match.Name, point.Name, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("焊点名称已改变，请重新导入。");
                            var transform = match.AbsoluteLocation;
                            transform.Translation = position;
                            match.AbsoluteLocation = transform;
                            foreach (TxWeldLocationOperation location in match.WeldLocationOperations)
                            {
                                var projected = location.ProjectedLocation;
                                if (projected == null) continue;
                                projected.Translation = position;
                                location.ProjectedLocation = projected;
                            }
                            result.Updated++;
                            continue;
                        }
                        using (var data = new TxWeldLocationOperationCreationData(point.Name))
                        {
                            if (createMfg)
                                data.WeldPointCreationData = TxMfgCreationDataFactory.CreateWeldPointCreationData(point.Name, position);
                            data.ProjectedLocation = new TxTransformation(position, TxTransformation.TxTransformationType.Translate);
                            if (!operation.CanCreateWeldLocationOperation(data)) throw new InvalidOperationException("PS 拒绝创建该点。");
                            var weld = operation.CreateWeldLocationOperation(data);
                            if (weld == null || (createMfg && weld.WeldPoint == null)) throw new InvalidOperationException("SDK 未返回完整焊点。");
                            result.Created++;
                        }
                    }
                    step = "结束撤销事务";
                }
            }
            catch (Exception ex) { result.Error = step + "失败。" + ex.Message; }
            return result;
        }

        internal static PointWriteResult CreateContinuous(TxDocument document, long generation, string sourceName,
            IReadOnlyList<ImportCurve> curves, TxContinuousRoboticOperation target, string folder)
        {
            VerifyDocument(document, generation);
            if (curves.Count == 0) throw new ArgumentException("请先读取至少一条 CATIA 直线或曲线。");
            bool teamcenter = TxApplication.PlatformType == TxPlatformType.Teamcenter;
            if (teamcenter && target == null) throw new InvalidOperationException("请在目标 PS 工程中拾取连续特征操作。");
            if (target != null && !Equals(document.GetObjectById(target.Id), target))
                throw new InvalidOperationException("请在当前 PS 工程重新拾取连续特征操作。");
            if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
                throw new DirectoryNotFoundException("JT 存放位置不可用。请重新选择文件夹。");

            var result = new PointWriteResult { OperationName = target?.Name ?? "制造特征树" };
            string step = "建立连续特征的源曲线";
            try
            {
                using (var transaction = SceneUndoScope.Begin(document, "创建连续特征"))
                {
                    transaction.EnsureDocument();
                    var physicalRoot = document.PhysicalRoot;
                    string componentName = physicalRoot.GetUniqueDisplayName(sourceName + "_源曲线");
                    result.SceneMayHaveChanged = true;
                    var component = physicalRoot.CreateLocalComponent(new TxLocalComponentCreationData(componentName, new TxTransformation()));
                    if (component == null) throw new InvalidOperationException("SDK 未返回源曲线容器。");
                    try
                    {
                        var mfgRoot = document.MfgRoot;
                        var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var curve in curves)
                        {
                            step = "创建连续特征 “" + curve.Name + "”";
                            transaction.EnsureDocument();
                            var name = mfgRoot.GetUniqueDisplayName(curve.Name);
                            string path = string.IsNullOrEmpty(folder) ? string.Empty : UniqueJtPath(folder, name, reservedPaths);
                            var data = teamcenter ? TxMfgCreationDataFactory.CreateTcSeamMfgFeatureCreationData(name, target)
                                : TxMfgCreationDataFactory.CreateSeamMfgFeatureCreationData(name);
                            var geometry = CreateGeometry(component, name, curve);
                            var seam = mfgRoot.CreateSeamMfgFeature(geometry, data, path);
                            if (seam == null) throw new InvalidOperationException("SDK 未返回连续制造特征。");
                            result.Created++;
                            if (target != null && !teamcenter)
                            {
                                step = "关联连续特征 “" + curve.Name + "”";
                                target.AssignMfgFeature(seam);
                            }
                        }
                    }
                    catch (Exception error) { result.Error = step + "失败。" + error.Message; }
                    try
                    {
                        transaction.EnsureDocument();
                        component.Delete();
                    }
                    catch (Exception error)
                    { result.Error = (result.Error == null ? "" : result.Error + " ") + "清理源曲线容器失败。" + error.Message; }
                    step = "结束撤销事务";
                }
            }
            catch (Exception ex) { result.Error = (result.Error == null ? "" : result.Error + " ") + step + "失败。" + ex.Message; }
            return result;
        }

        private static ITxObject CreateGeometry(ITxGeometryCreation component, string name, ImportCurve curve)
        {
            var points = curve.Vertices.Select(p => new TxVector(p[0], p[1], p[2])).ToArray();
            ITxObject geometry = curve.IsLine
                ? (ITxObject)component.CreateLine(new TxLineCreationData(name, new TxTransformation(), points[0], points[1]))
                : component.CreatePolyline(new TxPolylineCreationData(name, new ArrayList(points)));
            return geometry ?? throw new InvalidOperationException("SDK 未返回线几何。");
        }

        private static string UniqueJtPath(string folder, string name, HashSet<string> reserved)
        {
            var invalid = Path.GetInvalidFileNameChars();
            string stem = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim('.', ' ');
            if (stem.Length == 0) stem = "ContinuousFeature";
            string path = Path.Combine(folder, stem + ".jt");
            for (int suffix = 2; File.Exists(path) || !reserved.Add(path); suffix++)
                path = Path.Combine(folder, stem + "_" + suffix + ".jt");
            return path;
        }

        private static void VerifyDocument(TxDocument document, long generation)
        {
            if (document == null || !Equals(document, TxApplication.ActiveDocument) || generation != SceneUndoScope.DocumentGeneration)
                throw new InvalidOperationException("目标工程已切换或重载。请在目标工程重新打开焊点导入命令。");
        }
    }
}
