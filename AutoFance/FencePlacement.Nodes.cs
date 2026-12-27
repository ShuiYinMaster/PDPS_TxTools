using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed partial class FencePlacement
    {
        internal sealed class GapPlan
        {
            internal TxComponent Owner;
            internal TxVector Start, End;
            internal FenceParameters Style;
            internal (int Count, double Width) Split => SplitFill(FencePanelEdit.Length(Start, End), Style);
            internal string Summary => $"{Split.Count} 片 × {Split.Width:F2} mm · 高 {Style.MeshHeight:F2} · 底边 Z {Start.Z:F2} mm";
        }

        internal static GapPlan PlanPostGap(TxSolid first, TxSolid second, FenceParameters defaults, Action<string> log)
        {
            var owner = FencePanelEdit.ResolveOwner(first);
            if (owner == null || FencePanelEdit.ResolveOwner(second)?.Id != owner.Id || first.Id == second.Id)
                throw new InvalidOperationException("请选择同一个围栏资源的两根不同立柱。");
            if (!FencePanelEdit.TryPost(first, out _, out var a) || !FencePanelEdit.TryPost(second, out _, out var b))
                throw new InvalidOperationException("请重新拾取两根有效立柱。");
            double span = FencePanelEdit.Length(a, b);
            if (Math.Abs(a.Z - b.Z) > PointTolerance)
                throw new InvalidOperationException($"两柱柱脚标高不同（Z {a.Z:F2} / {b.Z:F2} mm）。请选择同标高的立柱。");
            if (span <= PointTolerance) throw new InvalidOperationException("两柱中心重合，无法补网片。");

            var axis = Direction(a, b);
            var normal = Left(axis);
            var solids = FencePanelEdit.Owned<TxSolid>(owner);
            var posts = ReadPosts(solids);
            if (posts.Any(post =>
            {
                if (post.Key.Id == first.Id || post.Key.Id == second.Id || Math.Abs(post.Value.Z - a.Z) > PointTolerance) return false;
                var offset = Subtract(post.Value, a);
                double along = Dot(offset, axis);
                return along > PointTolerance && along < span - PointTolerance && Math.Abs(Dot(offset, normal)) <= PointTolerance;
            }))
                throw new InvalidOperationException("两柱之间另有立柱。请选择空段两端相邻的立柱。");

            var panels = FencePanelEdit.InResource(owner, log);
            var neighbour = ReadTopology(panels, posts).Where(panel => !panel.Edit.Data.IsGate &&
                (Touches(panel, first) || Touches(panel, second))).Select(panel => panel.Edit)
                .OrderByDescending(panel => Math.Abs(Dot(axis, Direction(panel.Hinge, panel.Latch)))).FirstOrDefault();
            var parameters = ResourceStyle(owner, defaults);
            var style = neighbour == null ? parameters.Copy() : ReadPanelStyle(neighbour, null, null, a.Z, parameters, log);
            style.BaseplateMode = FindBaseplate(solids, a) == null ? BaseplateMode.None : BaseplateMode.WithBaseplate;
            style.PostColor = PartColor(first, parameters.PostColor, log);
            var left = ReadPostEdge(first, axis);
            var right = ReadPostEdge(second, axis);
            double startInset = left.HalfSpan + style.PostGap, endInset = right.HalfSpan + style.PostGap;
            double z = a.Z + style.GroundClearance;
            style.MeshHeight = Math.Min(style.MeshHeight, Math.Min(left.Top, right.Top) - z);
            double width = span - startInset - endInset;
            double minWidth = FenceLayoutPlanner.MinimumDrawnPanelWidth(style);
            double minHeight = 2 * Math.Max(style.MeshFrameWidth, style.MeshFrameThickness) + 1;
            if (width < minWidth)
                throw new InvalidOperationException($"两柱净宽 {width:F2} mm，网片至少需要 {minWidth:F2} mm。");
            if (style.MeshHeight <= minHeight)
                throw new InvalidOperationException($"较矮立柱允许的高度为 {style.MeshHeight:F2} mm，网片需要大于 {minHeight:F2} mm。");
            var start = FenceDoubleGate.Along(new TxVector(a.X, a.Y, z), axis, startInset);
            var end = FenceDoubleGate.Along(new TxVector(b.X, b.Y, z), axis, -endInset);
            if (panels.Any(panel => PanelCrossesGap(panel, start, end, style.MeshHeight)))
                throw new InvalidOperationException("两柱之间已有网片或门。请选择另一处空段，或先删除该部件。");
            var unresolved = FencePanelEdit.UnresolvedPanelParts(solids, panels);
            if (unresolved.Any(part => BoundsCrossGap(part, start, end, style.MeshHeight)))
                throw new InvalidOperationException("空段内有未识别的围栏部件，请先检查该区段。");
            SplitFill(width, style);
            return new GapPlan { Owner = owner, Start = start, End = end, Style = style };
        }

        private static bool BoundsCrossGap(TxSolid part, TxVector start, TxVector end, double height)
        {
            var (low, high) = ReadSolidBounds(part);
            if (high.Z <= start.Z + PointTolerance || low.Z >= start.Z + height - PointTolerance) return false;
            double enter = 0, leave = 1;
            bool Clip(double from, double to, double lower, double upper)
            {
                double delta = to - from;
                if (Math.Abs(delta) <= 1e-8) return from >= lower && from <= upper;
                double a = (lower - from) / delta, b = (upper - from) / delta;
                enter = Math.Max(enter, Math.Min(a, b));
                leave = Math.Min(leave, Math.Max(a, b));
                return enter <= leave;
            }
            return Clip(start.X, end.X, low.X, high.X) && Clip(start.Y, end.Y, low.Y, high.Y);
        }

        internal static IEnumerable<(TxVector Start, TxVector End, TxVector NextPost)> FillSpans(
            TxVector a, TxVector b, FenceParameters style)
        {
            var (count, width) = SplitFill(FencePanelEdit.Length(a, b), style);
            var axis = Direction(a, b);
            double gap = style.PostWidth + 2 * style.PostGap;
            for (int i = 0; i < count; i++)
            {
                var start = FenceDoubleGate.Along(a, axis, i * (width + gap));
                var end = FenceDoubleGate.Along(start, axis, width);
                yield return (start, end, i + 1 == count ? null : FenceDoubleGate.Along(end, axis, gap / 2));
            }
        }

        internal static void PreviewFill(TxVector a, TxVector b, FenceParameters style, FenceViewport.EditPreview preview)
        {
            var axis = Direction(a, b);
            foreach (var section in FillSpans(a, b, style))
            {
                preview.Panel(section.Start, section.End, style, FenceViewport.EditPreview.Added);
                var node = section.NextPost;
                if (node != null) preview.Post(new TxVector(node.X, node.Y, node.Z - style.GroundClearance),
                    axis, style, FenceViewport.EditPreview.Added);
            }
        }

        internal static List<FencePanelEdit> BuildFill(TxComponent owner, TxVector a, TxVector b, FenceParameters style,
            TxSolid first, TxSolid last, SceneCreationBatch batch, List<ITxObject> created, Action<string> log)
        {
            var result = new List<FencePanelEdit>();
            var axis = Direction(a, b);
            void Record(TxSolid part) { batch.Add(part); created.Add(part); }
            TxGroup Group(string prefix, List<TxSolid> members)
            {
                var group = FenceGeometryBuilder.TryCreateGroup(owner, prefix + Guid.NewGuid().ToString("N"), members, log) as TxGroup;
                if (group != null) { batch.AddNewContainer(group); created.Add(group); }
                return group;
            }
            foreach (var section in FillSpans(a, b, style))
            {
                SceneUndoScope.EnsureActiveDocument();
                var support = last;
                if (section.NextPost != null)
                {
                    var posts = new BuildResult();
                    double ground = a.Z - style.GroundClearance;
                    try
                    {
                        FenceGeometryBuilder.BuildOnePost(owner, new PostPlacement { CenterXY = section.NextPost, DirAlong = axis },
                            style, new FenceLayout { GroundZ = ground }, posts, log, true);
                    }
                    finally { foreach (var part in posts.CreatedSolids) Record(part); }
                    if (posts.PostCount != 1 || posts.BaseplateCount != (style.BaseplateMode == BaseplateMode.WithBaseplate ? 1 : 0))
                        throw new InvalidOperationException("补片中间立柱或底板未完整生成。");
                    support = posts.CreatedSolids[0];
                    FencePanelEdit.RegisterPost(support, ground);
                    Group("Post_Edit_", posts.CreatedSolids);
                }
                var mesh = new BuildResult();
                FenceGeometryBuilder.BuildPanelGeometry(owner, section.Start, axis, Left(axis),
                    FencePanelEdit.Length(section.Start, section.End), style, mesh, log, true, registered: Record);
                if (mesh.CreatedSolids.Count != 5) throw new InvalidOperationException("围栏补片未完整生成。");
                var panel = FencePanelEdit.Register(owner, Group("Panel_Edit_", mesh.CreatedSolids), mesh.CreatedSolids,
                    section.Start, section.End, new FencePanelData { Height = style.MeshHeight, StartSupportId = first.Id, EndSupportId = support.Id });
                VerifyPanelEndpoints(panel, section.Start, section.End);
                result.Add(panel);
                first = support;
            }
            return result;
        }

        internal static List<FencePanelEdit> FillPostGap(TxSolid first, TxSolid second, FenceParameters defaults,
            Action<string> log, out List<ITxObject> created)
        {
            var plan = PlanPostGap(first, second, defaults, log);
            FencePanelEdit.SetEditingScope(plan.Owner);
            var batch = new SceneCreationBatch();
            created = new List<ITxObject>();
            try { return BuildFill(plan.Owner, plan.Start, plan.End, plan.Style, first, second, batch, created, log); }
            catch { batch.RemoveCreated(log); throw; }
        }

        private static (double HalfSpan, double Top) ReadPostEdge(TxSolid post, TxVector axis)
        {
            var (low, high) = ReadSolidBounds(post);
            double half = (Math.Abs(axis.X) * (high.X - low.X) + Math.Abs(axis.Y) * (high.Y - low.Y)) / 2;
            if (half <= 0) throw new InvalidOperationException("立柱截面无效：" + post.Name);
            return (half, high.Z);
        }

        private static (TxVector Lower, TxVector Upper) ReadSolidBounds(TxSolid part)
        {
            var objects = new TxObjectList();
            objects.Add(part);
            var box = new TxBoundingBoxCalculator(objects) { Orientation = new TxTransformation() }.CalculateBoundingBox();
            if (box == null || box.IsEmpty || box.Lower == null || box.Higher == null)
                throw new InvalidOperationException("PS 无法读取部件尺寸：" + part.Name);
            var low = box.Lower;
            var high = box.Higher;
            if (!FenceDesign.IsFinite(low.X) || !FenceDesign.IsFinite(low.Y) || !FenceDesign.IsFinite(low.Z) ||
                !FenceDesign.IsFinite(high.X) || !FenceDesign.IsFinite(high.Y) || !FenceDesign.IsFinite(high.Z))
                throw new InvalidOperationException("PS 回读的部件尺寸无效：" + part.Name);
            return (low, high);
        }

        private static double PanelTop(FencePanelEdit panel) => Math.Max(panel.Hinge.Z, panel.Latch.Z) + panel.Data.Height;

        internal static double ReadPostHeight(TxSolid post)
        {
            var (low, high) = ReadSolidBounds(post);
            return high.Z - low.Z;
        }

        private static Change PlanPostHeight(TxSolid post, TxTransformation before, double bottom, double top, double targetTop)
        {
            double height = targetTop - bottom;
            if (!FenceDesign.IsFinite(height) || height < 1 || top - bottom < 1)
                throw new InvalidOperationException("立柱高度至少为 1 mm。");
            double ratio = height / (top - bottom);
            var origin = before.Translation;
            return new Change
            {
                Part = post,
                Scale = AxisScale(before, new TxVector(0, 0, 1), ratio) ??
                    throw new InvalidOperationException("立柱的几何轴与世界 Z 轴不一致，无法调整高度。"),
                After = new TxTransformation(before)
                {
                    Translation = new TxVector(origin.X, origin.Y, bottom + (origin.Z - bottom) * ratio)
                }
            };
        }

        private static void VerifyVerticalBounds(TxSolid part, double bottom, double top)
        {
            var (low, high) = ReadSolidBounds(part);
            if (Math.Abs(low.Z - bottom) > PointTolerance || Math.Abs(high.Z - top) > PointTolerance)
                throw new InvalidOperationException("PS 回读的部件高度与目标不一致：" + part.Name);
        }

        internal static double ResizePostHeight(TxSolid post, double height, Action<string> log, FenceViewport.EditPreview preview = null)
        {
            if (!FenceDesign.IsFinite(height) || height < 1)
                throw new InvalidOperationException("立柱高度至少为 1 mm。");
            var owner = FencePanelEdit.ResolveOwner(post);
            if (preview == null) FencePanelEdit.SetEditingScope(owner);
            var solids = FencePanelEdit.Owned<TxSolid>(owner);
            if (!FencePanelEdit.TryPost(post, out _, out TxVector ground, solids))
                throw new InvalidOperationException("请重新拾取有效的立柱。");
            var (low, high) = ReadSolidBounds(post);
            if (Math.Abs(height - (high.Z - low.Z)) <= GateSettingTolerance) return high.Z - low.Z;
            double top = low.Z + height;
            if (top < high.Z)
            {
                var known = FencePanelEdit.InResource(owner, log);
                if (MayTouchUnresolved(FencePanelEdit.UnresolvedPanelParts(solids, known), ground))
                    throw new InvalidOperationException("立柱附近有无法识别的网片，请检查后再缩短立柱。");
                var item = new KeyValuePair<TxSolid, TxVector>(post, ground);
                var attached = ReadTopology(known, ReadPosts(solids)).Where(panel => MayTouch(panel, item)).ToList();
                double minimum = attached.Select(panel => PanelTop(panel.Edit) - low.Z).DefaultIfEmpty(1).Max();
                if (height < minimum - GateSettingTolerance)
                    throw new InvalidOperationException($"该立柱连接的网片要求柱高至少为 {Math.Ceiling(minimum * 100) / 100:F2} mm。");
            }
            var originals = new Dictionary<TxSolid, TxTransformation> { [post] = new TxTransformation(post.AbsoluteLocation) };
            var changes = new List<Change> { PlanPostHeight(post, originals[post], low.Z, high.Z, top) };
            if (preview != null)
            {
                DrawSupports(preview, changes, originals);
                return height;
            }
            SceneUndoScope.EnsureActiveDocument();
            try
            {
                ApplyChanges(changes, GateSettingTolerance);
                VerifyVerticalBounds(post, low.Z, top);
                return ReadPostHeight(post);
            }
            catch
            {
                SceneUndoScope.EnsureActiveDocument();
                RestoreChanges(changes, originals, log);
                throw;
            }
        }

        private static bool PanelCrossesGap(FencePanelEdit panel, TxVector start, TxVector end, double height)
        {
            var a = panel.Hinge;
            var b = panel.Latch;
            if (a.Z + panel.Data.Height <= start.Z + PointTolerance || start.Z + height <= a.Z + PointTolerance) return false;
            var axis = Direction(start, end);
            var normal = Left(axis);
            var from = Subtract(a, start);
            var to = Subtract(b, start);
            double width = FencePanelEdit.Length(start, end);
            double y1 = Dot(from, normal), y2 = Dot(to, normal);
            double x1 = Dot(from, axis), x2 = Dot(to, axis);
            if (Math.Abs(y1) <= PointTolerance && Math.Abs(y2) <= PointTolerance)
                return Math.Min(x1, x2) < width - PointTolerance && Math.Max(x1, x2) > PointTolerance;
            if (y1 * y2 > 0) return false;
            double x = x1 + (x2 - x1) * y1 / (y1 - y2);
            return x > PointTolerance && x < width - PointTolerance;
        }

        internal static FencePanelEdit RestoreGatePanel(FencePanelEdit gate, FenceParameters defaults,
            Action<string> log, out List<ITxObject> created, bool? singleHinge = null)
        {
            if (!gate.Data.IsGate) throw new InvalidOperationException("请选择要恢复的安全门。");
            if (gate.Solids.Any(part => !part.IsValid() || !part.CanBeDeleted))
                throw new InvalidOperationException("门含有锁定或失效的部件，无法恢复为网片。");
            var owner = gate.Owner;
            FencePanelEdit.SetEditingScope(owner);
            var parameters = ResourceStyle(owner, defaults);
            var style = gate.IsDoubleGate ? parameters.Copy() :
                ReadPanelStyle(gate, null, null, gate.Hinge.Z - parameters.GroundClearance, parameters, log);
            style.MeshHeight = gate.Data.Height;
            if (gate.IsDoubleGate) style.MeshFrameWidth = style.MeshFrameThickness = gate.Data.JambWidth;
            if (gate.Data.IsOpen) style.MeshThickness = parameters.MeshThickness;
            style.FrameColor = gate.Data.FrameArgb == 0 ? parameters.FrameColor : Color.FromArgb(gate.Data.FrameArgb);
            style.MeshColor = gate.Data.MeshArgb == 0 ? parameters.MeshColor : Color.FromArgb(gate.Data.MeshArgb);
            var support = ReadTopology(new[] { gate }, ReadPosts(FencePanelEdit.Owned<TxSolid>(owner))).Single();
            return BuildEditedPanel(owner, gate.Hinge, gate.Latch, style, Id(support.StartPost) ?? gate.Data.StartSupportId,
                Id(support.EndPost) ?? gate.Data.EndSupportId, new[] { gate }, true, log, out created, singleHinge: singleHinge);
        }

        private static FenceParameters ResourceStyle(TxComponent owner, FenceParameters defaults) =>
            FenceDesign.ReadSource(owner) == null ? defaults : FenceDesign.Load(owner).Parameters;

        private static FencePanelEdit BuildEditedPanel(TxComponent owner, TxVector start, TxVector end, FenceParameters style,
            string startSupport, string endSupport, IReadOnlyList<FencePanelEdit> replaced, bool buildMesh,
            Action<string> log, out List<ITxObject> created, TxSolid removePost = null, bool? singleHinge = null)
        {
            double width = FencePanelEdit.Length(start, end);
            if (width < FenceLayoutPlanner.MinimumDrawnPanelWidth(style) ||
                style.MeshHeight <= 2 * Math.Max(style.MeshFrameWidth, style.MeshFrameThickness) + 1)
                throw new InvalidOperationException("当前净宽或高度不足以容纳网片的边框。");
            var batch = new SceneCreationBatch();
            var parts = new List<ITxObject>();
            created = parts;
            bool removed = false;
            try
            {
                SceneUndoScope.EnsureActiveDocument();
                var axis = Direction(start, end);
                var build = new BuildResult();
                FenceGeometryBuilder.BuildPanelGeometry(owner, start, axis, Left(axis), width, style, build, log, true,
                    registered: part => { batch.Add(part); parts.Add(part); }, buildMesh: buildMesh);
                if (build.CreatedSolids.Count != (buildMesh ? 5 : 4)) throw new InvalidOperationException("网片实体未完整生成。");
                var name = "Panel_Edit_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var group = FenceGeometryBuilder.TryCreateGroup(owner, name, build.CreatedSolids, log) as TxGroup;
                if (group != null) { batch.AddNewContainer(group); parts.Add(group); }
                var original = replaced.Count == 1 ? replaced[0] : null;
                var panel = FencePanelEdit.Register(owner, group, build.CreatedSolids, start, end,
                    new FencePanelData { Id = original?.Data.Id ?? Guid.Empty, Height = style.MeshHeight,
                        StartSupportId = startSupport, EndSupportId = endSupport, CornerNeighbourId = original?.Data.CornerNeighbourId });
                VerifyPanelEndpoints(panel, start, end);
                if (singleHinge.HasValue)
                {
                    var initial = new HashSet<string>(panel.Solids.Select(s => s.Id));
                    panel.MakeGate(singleHinge.Value, log);
                    foreach (var part in panel.Solids.Where(s => !initial.Contains(s.Id))) { batch.Add(part); parts.Add(part); }
                }
                if (replaced.Count != 0) FencePanelEdit.DeleteSelection(replaced, log, () => removed = true, requiredPost: removePost);
                return panel;
            }
            catch (Exception ex)
            {
                if (removed) throw new InvalidOperationException("原围栏部件未完整移除，可在 PS 中按 Ctrl+Z 撤销。", ex);
                if (batch.Count > 0 && !batch.RemoveCreated(log))
                    throw new InvalidOperationException("新网片未完全清理，可在 PS 中按 Ctrl+Z 撤销。", ex);
                throw;
            }
        }

        internal sealed class PostInsertion
        {
            internal TxVector Start, End, Axis;
            internal TxSolid StartPost, EndPost;
            internal List<KeyValuePair<TxSolid, TxVector>> Posts;
            internal FenceParameters Style;
            internal double Ground, Inset, Span;
            internal bool HasMesh;
            internal double Minimum => Math.Ceiling((Inset + FenceLayoutPlanner.MinimumDrawnPanelWidth(Style)) * 100 - 1e-6) / 100;
            internal double Maximum => Math.Floor((Span - Inset - FenceLayoutPlanner.MinimumDrawnPanelWidth(Style)) * 100 + 1e-6) / 100;
            internal bool CanSplit => Minimum <= Maximum;
            internal string RangeMessage => CanSplit
                ? $"可插范围 {Minimum:F2}–{Maximum:F2} mm"
                : $"当前净宽 {Span:F2} mm，拆成两片至少需 {2 * Minimum:F2} mm。请先加宽网片。";
        }

        internal static PostInsertion PlanPostInsertion(FencePanelEdit panel, FenceParameters defaults, Action<string> log)
        {
            if (panel.Data.IsGate) throw new InvalidOperationException("请选择一片普通网片插入立柱。");
            var owner = panel.Owner;
            var solids = FencePanelEdit.Owned<TxSolid>(owner);
            var posts = ReadPosts(solids);
            var support = ReadTopology(new[] { panel }, posts).Single();
            FenceDesign design = null;
            try { if (FenceDesign.ReadSource(owner) != null) design = FenceDesign.Load(owner); }
            catch (Exception ex) { log?.Invoke("[围栏编辑] 无法读取原围栏参数，沿用当前参数：" + ex.Message); }
            if (design != null) defaults = design.Parameters;
            TxVector a = panel.Hinge, b = panel.Latch;
            // 抬高旧网片下沿后，柱脚与下沿的高度差可能超过旧版匹配范围。
            TxSolid NearbyStandingPost(TxVector end, TxVector other)
            {
                var outward = Direction(other, end);
                var candidates = posts.Where(row => !double.IsNaN(SupportInset(row.Value, end, outward)) &&
                    row.Value.Z <= end.Z + PointTolerance && ReadSolidBounds(row.Key).Upper.Z >= end.Z - PointTolerance).Take(2).ToList();
                return candidates.Count == 1 ? candidates[0].Key : null;
            }
            var startPost = support.StartPost ?? NearbyStandingPost(a, b);
            var endPost = support.EndPost ?? NearbyStandingPost(b, a);
            TxSolid reference = startPost ?? endPost;
            TxVector referenceGround = reference == null ? null : posts.Single(post => post.Key.Id == reference.Id).Value;
            double groundZ = referenceGround?.Z ?? design?.Paths.FirstOrDefault()?.Nodes.FirstOrDefault()?.Z ?? a.Z - defaults.GroundClearance;
            TxSolid plate = referenceGround == null ? null : FindBaseplate(solids, referenceGround);
            var style = ReadPanelStyle(panel, reference, plate, groundZ, defaults, log);
            if (reference == null) style.BaseplateMode = defaults.BaseplateMode;
            if (plate != null)
            {
                try
                {
                    var (low, high) = ReadSolidBounds(plate);
                    if (high.Z > low.Z) style.BaseplateThickness = high.Z - low.Z;
                }
                catch (Exception ex) { log?.Invoke("[围栏拆分] 无法读取底板厚度，沿用围栏参数：" + ex.Message); }
            }
            return new PostInsertion
            {
                Start = a, End = b, Axis = Direction(a, b), StartPost = startPost, EndPost = endPost, Posts = posts,
                Ground = groundZ, Style = style, Inset = style.PostWidth / 2 + style.PostGap, Span = FencePanelEdit.Length(a, b),
                HasMesh = panel.Solids.Any(part => FencePanelEdit.HasRole(part, "FenceMesh"))
            };
        }

        internal static List<FencePanelEdit> InsertPost(FencePanelEdit panel, double distance,
            FenceParameters defaults, Action<string> log, Action<IEnumerable<ITxObject>> track, FenceViewport.EditPreview preview = null)
        {
            var owner = panel.Owner;
            if (preview == null) FencePanelEdit.SetEditingScope(owner);
            if (panel.Solids.Any(part => !part.IsValid() || !part.CanBeDeleted))
                throw new InvalidOperationException("这片网片含有锁定或失效的部件，无法拆分。");
            var plan = PlanPostInsertion(panel, defaults, log);
            if (!plan.CanSplit || !FenceDesign.IsFinite(distance) || distance < plan.Minimum || distance > plan.Maximum)
                throw new InvalidOperationException(plan.RangeMessage);
            var (a, b, direction, style, groundZ) = (plan.Start, plan.End, plan.Axis, plan.Style, plan.Ground);
            var center = FenceDoubleGate.Along(new TxVector(a.X, a.Y, groundZ), direction, distance);
            var existing = plan.Posts.Where(row => Near(row.Value, center)).Take(2).ToList();
            if (existing.Count > 1) throw new InvalidOperationException("节点附近有多根重合立柱，请先检查场景。");
            TxSolid node = existing.Count == 1 ? existing[0].Key : null;
            if (node != null && ReadSolidBounds(node).Upper.Z < a.Z + style.MeshHeight - PointTolerance)
                throw new InvalidOperationException("此位置已有立柱，高度不足以连接网片。请先调高立柱或换一个位置。");
            TxVector leftEnd = FenceDoubleGate.Along(a, direction, distance - plan.Inset);
            TxVector rightStart = FenceDoubleGate.Along(a, direction, distance + plan.Inset);
            if (preview != null)
            {
                if (node == null) preview.Post(center, direction, style);
                preview.Face(a, leftEnd, style.MeshHeight);
                preview.Face(rightStart, b, style.MeshHeight);
                return new List<FencePanelEdit>();
            }
            var batch = new SceneCreationBatch();
            var created = new List<ITxObject>();
            var result = new List<FencePanelEdit>();
            string tag = Guid.NewGuid().ToString("N").Substring(0, 8);
            bool removed = false;
            void Record(TxSolid part) { batch.Add(part); created.Add(part); }
            TxGroup Group(string name, List<TxSolid> members)
            {
                var group = FenceGeometryBuilder.TryCreateGroup(owner, name, members, log) as TxGroup;
                if (group != null) { batch.AddNewContainer(group); created.Add(group); }
                return group;
            }
            void BuildHalf(string suffix, TxVector start, TxVector end, TxSolid startPost, TxSolid endPost)
            {
                var half = new BuildResult();
                FenceGeometryBuilder.BuildPanelGeometry(owner, start, direction, Left(direction),
                    FencePanelEdit.Length(start, end), style, half, log, true, registered: Record, buildMesh: plan.HasMesh);
                if (half.CreatedSolids.Count != (plan.HasMesh ? 5 : 4)) throw new InvalidOperationException("拆分后的网片实体未完整生成。");
                var split = FencePanelEdit.Register(owner, Group("Panel_Split_" + tag + "_" + suffix, half.CreatedSolids),
                    half.CreatedSolids, start, end, new FencePanelData { Height = panel.Data.Height,
                        StartSupportId = Id(startPost), EndSupportId = Id(endPost) });
                VerifyPanelEndpoints(split, start, end);
                result.Add(split);
            }
            try
            {
                SceneUndoScope.EnsureActiveDocument();
                FencePanelEdit.SetEditingScope(owner);
                if (node == null)
                {
                    var build = new BuildResult();
                    try
                    {
                        FenceGeometryBuilder.BuildOnePost(owner, new PostPlacement { CenterXY = center, DirAlong = direction },
                            style, new FenceLayout { GroundZ = groundZ }, build, log, true);
                    }
                    finally { foreach (var part in build.CreatedSolids) Record(part); }
                    if (build.PostCount != 1 || build.BaseplateCount != (style.BaseplateMode == BaseplateMode.WithBaseplate ? 1 : 0))
                        throw new InvalidOperationException("插入的立柱或底板未完整生成。");
                    node = build.CreatedSolids[0];
                    FencePanelEdit.RegisterPost(node, groundZ);
                    Group("Post_Split_" + tag, build.CreatedSolids);
                }
                BuildHalf("1", a, leftEnd, plan.StartPost, node);
                BuildHalf("2", rightStart, b, node, plan.EndPost);
                FencePanelEdit.DeleteSelection(new[] { panel }, log, () => removed = true);
            }
            catch (Exception ex)
            {
                if (removed) throw new InvalidOperationException("原网片只移除了一部分，可在 PS 中按 Ctrl+Z 撤销本次拆分。", ex);
                if (batch.Count > 0 && !batch.RemoveCreated(log))
                    throw new InvalidOperationException("拆分部件未完全清理，可在 PS 中按 Ctrl+Z 撤销本次拆分。", ex);
                throw;
            }
            finally
            {
                if (removed)
                    try { track?.Invoke(created); }
                    catch (Exception ex) { log?.Invoke("[围栏编辑] 无法登记拆分部件：" + ex.Message); }
            }
            return result;
        }

        internal sealed class PostAdjustment
        {
            internal TxSolid Post;
            internal FencePanelEdit A, B;
            internal string Coordinate;
        }

        internal sealed class MergePlan
        {
            internal TxComponent Owner;
            internal TxSolid Post, Plate, StartPost, EndPost;
            internal FencePanelEdit[] Pieces;
            internal TxVector Start, End;
            internal FenceParameters Style;
            internal bool HasMesh;
        }

        internal static MergePlan PlanMerge(TxSolid post, FenceParameters defaults, Action<string> log)
        {
            var owner = FencePanelEdit.ResolveOwner(post);
            if (owner == null || !FencePanelEdit.TryPost(post, out _, out var point))
                throw new InvalidOperationException("请拾取要移除的中间立柱。");
            var solids = FencePanelEdit.Owned<TxSolid>(owner);
            var all = FencePanelEdit.InResource(owner, log);
            var support = new KeyValuePair<TxSolid, TxVector>(post, point);
            var neighbours = ReadTopology(all, ReadPosts(solids)).Where(panel => MayTouch(panel, support)).ToList();
            if (neighbours.Count != 2 || neighbours.Any(panel => panel.Edit.Data.IsGate || !Touches(panel, post)) ||
                MayTouchUnresolved(FencePanelEdit.UnresolvedPanelParts(solids, all), point))
                throw new InvalidOperationException("合并需要两片可确认连接的普通网片。立柱若还连着门或其他分支，请保留该柱。");
            var first = neighbours[0];
            var second = neighbours[1];
            TxVector Far(Panel panel) => Id(panel.StartPost) == post.Id ? panel.Edit.Latch : panel.Edit.Hinge;
            TxSolid FarPost(Panel panel) => Id(panel.StartPost) == post.Id ? panel.EndPost : panel.StartPost;
            TxVector start = Far(first), end = Far(second);
            var axis = Direction(start, end);
            if (Math.Abs(axis.X) >= Math.Abs(axis.Y) ? axis.X < 0 : axis.Y < 0)
            {
                (first, second) = (second, first);
                (start, end) = (end, start);
            }
            FencePanelEdit a = first.Edit, b = second.Edit;
            if (a.Data.CornerNeighbourId.HasValue || b.Data.CornerNeighbourId.HasValue)
                throw new InvalidOperationException("自动折点接片由移动工具回收。请将相应围栏移回原轴线。");
            TxVector toStart = Direction(point, start), toEnd = Direction(point, end);
            if (!FenceDesign.IsFinite(Dot(toStart, toEnd)) || Dot(toStart, toEnd) > -0.999999999 ||
                Math.Abs(Dot(Subtract(end, point), Left(toStart))) > PointTolerance)
                throw new InvalidOperationException("只有共线且分居立柱两侧的网片可以合并。");
            if (Math.Abs(start.Z - end.Z) > PointTolerance || Math.Abs(a.Data.Height - b.Data.Height) > PointTolerance)
                throw new InvalidOperationException($"两片网片的底边标高或高度不同（Z {start.Z:F2} / {end.Z:F2}，高 {a.Data.Height:F2} / {b.Data.Height:F2} mm）。请先统一尺寸。");
            var style = ReadPanelStyle(a, null, null, point.Z, ResourceStyle(owner, defaults), log);
            var other = ReadPanelStyle(b, null, null, point.Z, style, log);
            bool hasMesh = a.Solids.Any(p => FencePanelEdit.HasRole(p, "FenceMesh"));
            if (hasMesh != b.Solids.Any(p => FencePanelEdit.HasRole(p, "FenceMesh")) ||
                Math.Abs(style.MeshFrameWidth - other.MeshFrameWidth) > PointTolerance ||
                (hasMesh && Math.Abs(style.MeshThickness - other.MeshThickness) > PointTolerance))
                throw new InvalidOperationException("两片的边框或网片结构不同，无法用同一截面合并。");
            if (all.Any(panel => panel != a && panel != b && PanelCrossesGap(panel, start, end, style.MeshHeight)))
                throw new InvalidOperationException("合并后的区段会穿过其他网片或门。");
            return new MergePlan
            {
                Owner = owner, Post = post, Plate = FindBaseplate(solids, point), Start = start, End = end,
                Pieces = new[] { a, b }, Style = style, HasMesh = hasMesh, StartPost = FarPost(first), EndPost = FarPost(second)
            };
        }

        internal static FencePanelEdit MergePanels(TxSolid post, FenceParameters defaults, Action<string> log,
            Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> track)
        {
            var plan = PlanMerge(post, defaults, log);
            FencePanelEdit.SetEditingScope(plan.Owner);
            var originals = plan.Pieces.SelectMany(panel => panel.Solids)
                .Concat(new[] { plan.Post, plan.Plate }.Where(part => part != null)).ToList();
            if (originals.Any(part => !part.IsValid() || !part.CanBeDeleted))
                throw new InvalidOperationException("合并范围内有锁定的网片、立柱或底板。请先解锁。");
            var record = track?.Invoke(originals);
            var result = BuildEditedPanel(plan.Owner, plan.Start, plan.End, plan.Style, Id(plan.StartPost), Id(plan.EndPost),
                plan.Pieces, plan.HasMesh, log, out var created, removePost: plan.Post);
            record?.Invoke(created);
            return result;
        }

        internal static PostAdjustment ReadPostAdjustment(TxSolid post, Action<string> log)
        {
            var owner = FencePanelEdit.ComponentOf(post);
            if (owner == null || !FencePanelEdit.TryPost(post, out _, out TxVector point)) return null;
            var topology = ReadTopology(FencePanelEdit.InResource(owner, log), ReadPosts(FencePanelEdit.Owned<TxSolid>(owner)));
            var adjacent = topology.Where(panel => Touches(panel, post)).Take(3).Select(panel => panel.Edit).ToList();
            if (adjacent.Count != 2 || adjacent.Any(panel => panel.Data.IsGate)) return null;
            var towardA = Direction(point, adjacent[0].Center);
            var towardB = Direction(point, adjacent[1].Center);
            double alignment = Dot(towardA, towardB);
            if (!FenceDesign.IsFinite(alignment) || alignment > -0.999999999) return null;
            bool byX = Math.Abs(towardA.X) >= Math.Abs(towardA.Y);
            double Project(TxVector p) => byX ? p.X : p.Y;
            var ordered = adjacent.OrderBy(panel => Project(panel.Center)).ToList();
            return new PostAdjustment { Post = post, A = ordered[0], B = ordered[1], Coordinate = byX ? "X" : "Y" };
        }

        internal static void MovePostToWidth(TxDocument document, PostAdjustment edit, double widthA, Action<string> log,
            FenceViewport.EditPreview preview = null)
        {
            double delta = widthA - edit.A.GateWidth;
            if (!FenceDesign.IsFinite(widthA) || widthA <= 0 || edit.B.GateWidth - delta <= 0)
                throw new InvalidOperationException("所填宽度必须让两侧网片都有足够的净宽。");
            var shift = Scaled(Direction(edit.A.Center, edit.B.Center), delta);
            MovePostBy(document, edit.Post, shift, log, preview);
        }

        internal static TxVector MovePostBy(TxDocument document, TxSolid post, TxVector shift, Action<string> log,
            FenceViewport.EditPreview preview = null)
        {
            using (var placement = new FencePlacement(document, post, null, null, log))
            {
                if (preview == null) FencePanelEdit.SetEditingScope(placement._owner);
                placement.Apply(null, new TxTransformation { Translation = shift }, preview);
                return placement._lastMotion.Translation;
            }
        }
    }
}
