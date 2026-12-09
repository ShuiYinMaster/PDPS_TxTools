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
        internal static FencePanelEdit FillPostGap(TxSolid first, TxSolid second, FenceParameters defaults,
            Action<string> log, out List<ITxObject> created)
        {
            var owner = FencePanelEdit.ResolveOwner(first);
            if (owner == null || FencePanelEdit.ResolveOwner(second)?.Id != owner.Id || first.Id == second.Id)
                throw new InvalidOperationException("请选择同一个围栏资源的两根不同立柱。");
            FencePanelEdit.SetEditingScope(owner);
            if (!FencePanelEdit.TryPost(first, out _, out var a) || !FencePanelEdit.TryPost(second, out _, out var b))
                throw new InvalidOperationException("请重新拾取两根有效立柱。");
            double span = FencePanelEdit.Length(a, b);
            if (Math.Abs(a.Z - b.Z) > PointTolerance || span <= PointTolerance)
                throw new InvalidOperationException("两根立柱必须处在同一标高且中心不能重合。");

            var axis = Direction(a, b);
            var normal = Left(axis);
            var posts = ReadPosts(FencePanelEdit.Owned<TxSolid>(owner));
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
            var left = ReadPostEdge(first, axis);
            var right = ReadPostEdge(second, axis);
            double startInset = left.HalfSpan + style.PostGap, endInset = right.HalfSpan + style.PostGap;
            double z = a.Z + style.GroundClearance;
            style.MeshHeight = Math.Min(style.MeshHeight, Math.Min(left.Top, right.Top) - z);
            if (span - startInset - endInset < FenceLayoutPlanner.MinimumDrawnPanelWidth(style))
                throw new InvalidOperationException("两柱之间的净距不足以安装一片网片。");
            var start = FenceDoubleGate.Along(new TxVector(a.X, a.Y, z), axis, startInset);
            var end = FenceDoubleGate.Along(new TxVector(b.X, b.Y, z), axis, -endInset);
            if (panels.Any(panel => PanelCrossesGap(panel, start, end, style.MeshHeight)))
                throw new InvalidOperationException("两柱之间已有网片或门。请选择另一处空段，或先删除该部件。");
            return BuildEditedPanel(owner, start, end, style, first.Id, second.Id, null, log, out created);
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
            if (box == null || box.IsEmpty)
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
                DrawChanges(preview, changes, originals);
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
            Action<string> log, out List<ITxObject> created)
        {
            if (!gate.Data.IsGate) throw new InvalidOperationException("请选择要恢复的单开门或双开门。");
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
                Id(support.EndPost) ?? gate.Data.EndSupportId, gate, log, out created);
        }

        private static FenceParameters ResourceStyle(TxComponent owner, FenceParameters defaults) =>
            FenceDesign.ReadSource(owner) == null ? defaults : FenceDesign.Load(owner).Parameters;

        private static FencePanelEdit BuildEditedPanel(TxComponent owner, TxVector start, TxVector end, FenceParameters style,
            string startSupport, string endSupport, FencePanelEdit replaced, Action<string> log, out List<ITxObject> created)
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
                    registered: part => { batch.Add(part); parts.Add(part); });
                if (build.CreatedSolids.Count != 5) throw new InvalidOperationException("网片实体未完整生成。");
                var name = "Panel_Edit_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var group = FenceGeometryBuilder.TryCreateGroup(owner, name, build.CreatedSolids, log) as TxGroup;
                if (group != null) { batch.AddNewContainer(group); parts.Add(group); }
                var panel = FencePanelEdit.Register(owner, group, build.CreatedSolids, start, end,
                    new FencePanelData { Id = replaced?.Data.Id ?? Guid.Empty, Height = style.MeshHeight,
                        StartSupportId = startSupport, EndSupportId = endSupport, CornerNeighbourId = replaced?.Data.CornerNeighbourId });
                if (replaced != null) FencePanelEdit.DeleteSelection(new[] { replaced }, log, () => removed = true);
                return panel;
            }
            catch (Exception ex)
            {
                if (removed) throw new InvalidOperationException("原门只移除了一部分，可在 PS 中按 Ctrl+Z 撤销。", ex);
                if (batch.Count > 0 && !batch.RemoveCreated(log))
                    throw new InvalidOperationException("新网片未完全清理，可在 PS 中按 Ctrl+Z 撤销。", ex);
                throw;
            }
        }

        internal static List<FencePanelEdit> InsertPost(FencePanelEdit panel, double distance,
            FenceParameters defaults, Action<string> log, Action<IEnumerable<ITxObject>> track, FenceViewport.EditPreview preview = null)
        {
            if (panel.Data.IsGate) throw new InvalidOperationException("请选择一片普通网片插入立柱。");
            if (panel.Solids.Any(part => !part.IsValid() || !part.CanBeDeleted))
                throw new InvalidOperationException("这片网片含有锁定或失效的部件，无法拆分。");

            var owner = panel.Owner;
            var solids = FencePanelEdit.Owned<TxSolid>(owner);
            var posts = ReadPosts(solids);
            var support = ReadTopology(new[] { panel }, posts).Single();
            TxSolid reference = support.StartPost ?? support.EndPost;
            if (FenceDesign.ReadSource(owner) != null) defaults = FenceDesign.Load(owner).Parameters;
            TxVector a = panel.Hinge, b = panel.Latch, direction = Direction(a, b);
            TxVector referenceGround = reference == null ? null : posts.Single(post => post.Key.Id == reference.Id).Value;
            double groundZ = referenceGround?.Z ?? a.Z - defaults.GroundClearance;
            TxSolid plate = referenceGround == null ? null : FindBaseplate(solids, referenceGround);
            var style = ReadPanelStyle(panel, reference, plate, groundZ, defaults, log);
            if (reference == null) style.BaseplateMode = defaults.BaseplateMode;
            double gap = style.PostWidth / 2 + style.PostGap;
            double span = FencePanelEdit.Length(a, b);
            double minimum = gap + FenceLayoutPlanner.MinimumDrawnPanelWidth(style);
            if (!FenceDesign.IsFinite(distance) || distance < minimum - 1e-6 || distance > span - minimum + 1e-6)
                throw new InvalidOperationException(span < 2 * minimum
                    ? $"网片太窄，至少需要 {2 * minimum:F1} mm 才能插入立柱并拆成两片。"
                    : $"请输入距首端 {minimum:F1} 至 {span - minimum:F1} mm 的位置，两片都需留足边框空间。");

            var center = FenceDoubleGate.Along(new TxVector(a.X, a.Y, groundZ), direction, distance);
            var existing = posts.Where(row => Near(row.Value, center)).Take(2).ToList();
            if (existing.Count > 1) throw new InvalidOperationException("节点附近有多根重合立柱，请先检查场景。");
            TxSolid node = existing.Count == 1 ? existing[0].Key : null;
            TxVector leftEnd = FenceDoubleGate.Along(a, direction, distance - gap);
            TxVector rightStart = FenceDoubleGate.Along(a, direction, distance + gap);
            if (preview != null)
            {
                if (node == null) preview.Post(center, direction, style);
                preview.Panel(a, leftEnd, style);
                preview.Panel(rightStart, b, style);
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
                    FencePanelEdit.Length(start, end), style, half, log, true, registered: Record);
                if (half.CreatedSolids.Count != 5) throw new InvalidOperationException("拆分后的网片实体未完整生成。");
                result.Add(FencePanelEdit.Register(owner, Group("Panel_Split_" + tag + "_" + suffix, half.CreatedSolids),
                    half.CreatedSolids, start, end, new FencePanelData { Height = panel.Data.Height,
                        StartSupportId = Id(startPost), EndSupportId = Id(endPost) }));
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
                BuildHalf("1", a, leftEnd, support.StartPost, node);
                BuildHalf("2", rightStart, b, node, support.EndPost);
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
