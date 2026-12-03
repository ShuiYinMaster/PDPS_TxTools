using System;
using System.Collections.Generic;
using System.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed class FencePlacement : IDisposable
    {
        internal const double PointTolerance = 0.05;
        private const string GateAxisFrame = "围栏方向（X 轴）";
        private TxPlacementManipulator _manipulator;
        private readonly TxDocument _document;
        private readonly long _generation = SceneUndoScope.DocumentGeneration;
        private readonly Action<string> _status, _log;
        private readonly Action<FencePanelEdit> _edited;
        private readonly List<Panel> _panels, _selected;
        private readonly List<TxSolid> _movingPosts, _movingLeaves;
        private Dictionary<TxSolid, TxTransformation> _accepted;
        private bool _disposed, _applying, _gateFrameAdded;

        internal sealed class Panel
        {
            internal FencePanelEdit Edit;
            internal TxSolid StartPost, EndPost;
            internal bool IsSelected, StartMoves, EndMoves;
        }

        private sealed class Change
        {
            internal TxSolid Part;
            internal TxTransformation After;
            internal TxVector Scale;
            internal bool AppliedScale;
        }

        internal FencePlacement(TxDocument document, FencePanelEdit selected, bool wholeRow,
            Action<string> status, Action<FencePanelEdit> edited, Action<string> log)
        {
            _document = document;
            _status = status;
            _edited = edited;
            _log = log;
            List<TxSolid> solids = FencePanelEdit.Owned<TxSolid>(selected.Owner);
            var posts = ReadPosts(solids);
            var panels = ReadTopology(FencePanelEdit.InResource(selected, log), posts);
            _selected = wholeRow ? StraightRow(panels) : new List<Panel> { panels[0] };
            var movedPostIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (Panel panel in _selected)
            {
                panel.IsSelected = true;
                if (panel.StartPost != null) movedPostIds.Add(panel.StartPost.Id);
                if (panel.EndPost != null) movedPostIds.Add(panel.EndPost.Id);
            }
            foreach (Panel panel in panels)
            {
                panel.StartMoves = panel.StartPost != null && movedPostIds.Contains(panel.StartPost.Id);
                panel.EndMoves = panel.EndPost != null && movedPostIds.Contains(panel.EndPost.Id);
            }
            _panels = panels.Where(panel => panel.IsSelected || panel.StartMoves || panel.EndMoves).ToList();
            _movingPosts = posts.Where(post => movedPostIds.Contains(post.Key.Id)).Select(post => post.Key).ToList();
            foreach (var post in posts.Where(item => movedPostIds.Contains(item.Key.Id)))
            {
                var plate = FindBaseplate(solids, post.Value);
                if (plate != null && !_movingPosts.Any(item => item.Id == plate.Id)) _movingPosts.Add(plate);
            }
            _movingLeaves = _selected.SelectMany(panel => panel.Edit.Solids).ToList();
            _accepted = Capture();
        }

        internal void Show()
        {
            FencePanelEdit selected = _selected[0].Edit;
            selected.Owner.SetModelingScope();
            _manipulator = new TxPlacementManipulator();
            var movingObjects = new TxObjectList<ITxObject>();
            foreach (TxSolid part in _movingLeaves) movingObjects.Add(part);
            _manipulator.ManipulatorMoved += OnMoved;
            _manipulator.Show(new TxPlacementManipulatorParameters(movingObjects) { EnableDimOtherObjects = false });
            if (selected.IsDoubleGate)
            {
                try
                {
                    var axis = Direction(selected.Hinge, selected.Latch);
                    _manipulator.AddReferenceFrame(GateAxisFrame, FenceGeometryBuilder.BoxTransform(selected.Center, axis, new TxVector(0, 0, 1)));
                    _gateFrameAdded = true;
                    _manipulator.SelectReferenceFrame(GateAxisFrame);
                    _manipulator.SelectedElement = TxPlacementManipulatorElement.X_AXIS;
                    _status($"拖动沿围栏的 X 轴手柄，或输入 X 位移。相接的 {_panels.Count - 1} 片围栏会自动调整。");
                    return;
                }
                catch (Exception ex) { _log?.Invoke("[双开门] 无法切换操纵器参考系：" + ex.Message); }
            }
            _status($"已启动原生操纵器 · {_selected.Count} 片同行 · {_panels.Count - _selected.Count} 片联动。拖动手柄或在 PS 对话框输入位移。");
        }

        internal bool IsVisible => !_disposed && _manipulator?.IsVisible == true;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_manipulator == null) return;
            _manipulator.ManipulatorMoved -= OnMoved;
            if (!_manipulator.IsVisible) return;
            try { if (_gateFrameAdded) _manipulator.RemoveReferenceFrame(GateAxisFrame); }
            finally { _manipulator.Hide(); }
        }

        private Dictionary<TxSolid, TxTransformation> Capture() => _panels.SelectMany(panel => panel.Edit.Solids)
            .Concat(_movingPosts).Distinct().ToDictionary(solid => solid, solid => new TxTransformation(solid.AbsoluteLocation));

        private void OnMoved(object sender, TxPlacementManipulator_ManipulatorMovedEventArgs e)
        {
            if (_disposed || _applying) return;
            _applying = true;
            try
            {
                if (_generation != SceneUndoScope.DocumentGeneration || !Equals(_document, TxApplication.ActiveDocument))
                    throw new InvalidOperationException("工程已切换，请重新选择围栏。");
                using (var undo = SceneUndoScope.Begin(_document, "移动围栏并调整相邻段"))
                {
                    undo.EnsureDocument();
                    Apply(e);
                }
                e.Handled = true;
                TxVector center = _selected[0].Edit.Center;
                _status($"回读底边中心  X {center.X:F1}   Y {center.Y:F1}   Z {center.Z:F1} mm · 已调整 {_panels.Count - _selected.Count} 片相邻围栏");
                foreach (Panel panel in _panels) _edited(panel.Edit);
                TxApplication.RefreshDisplay();
            }
            catch (Exception ex)
            {
                _status("未接受本次移动。" + ex.Message);
                _log?.Invoke("[围栏移动] ERR " + ex);
            }
            finally { _applying = false; }
        }

        private void Apply(TxPlacementManipulator_ManipulatorMovedEventArgs args)
        {
            TxSolid reference = _movingLeaves[0];
            TxTransformation before = _accepted[reference];
            var observed = new TxTransformation(reference.AbsoluteLocation);
            bool hostMoved = !SamePose(observed, before);
            var changes = new List<Change>();
            var endpoints = _panels.Select(panel => new { Panel = panel, A = panel.Edit.Hinge, B = panel.Edit.Latch }).ToList();
            bool wrote = false;
            try
            {
                TxTransformation world = hostMoved ? Multiply(observed, before.Inverse) : NativeDelta(args);
                ValidateMotion(world, _selected[0].Edit);
                if (!hostMoved) reference.AbsoluteLocation = Multiply(world, before);

                // 使用 PS 接受后的绝对位姿作为整次联动的依据，包括 SDK 自身的步进和吸附。
                world = Multiply(reference.AbsoluteLocation, before.Inverse);
                ValidateMotion(world, _selected[0].Edit);
                if (SamePose(reference.AbsoluteLocation, before)) return;
                foreach (TxSolid post in _movingPosts)
                {
                    var target = Multiply(world, _accepted[post]);
                    post.AbsoluteLocation = target;
                    if (!AppliedPose(post.AbsoluteLocation, target)) throw new InvalidOperationException("PS 未接受部件的位置：" + post.Name);
                }

                foreach (var item in endpoints)
                {
                    Panel panel = item.Panel;
                    if (panel.IsSelected)
                    {
                        foreach (TxSolid part in panel.Edit.Solids) changes.Add(Rigid(part, world));
                        continue;
                    }
                    var fit = FitEndpoints(panel, item.A, item.B);
                    AddAdjusted(changes, panel.Edit, item.A, item.B, fit.Start, fit.End);
                }

                ApplyChanges(changes);

                // 第二次回读让相邻片的位置记录和实际共用立柱一致。
                foreach (var item in endpoints)
                {
                    Panel panel = item.Panel;
                    wrote = true;
                    if (panel.IsSelected) panel.Edit.StoreEndpoints(world.Transform(item.A), world.Transform(item.B));
                    else
                    {
                        var fit = FitEndpoints(panel, item.A, item.B);
                        panel.Edit.StoreEndpoints(fit.Start, fit.End);
                    }
                }
                _accepted = Capture();
            }
            catch
            {
                RestoreChanges(changes);
                if (wrote)
                    foreach (var item in endpoints) TryRestore(() => item.Panel.Edit.StoreEndpoints(item.A, item.B));
                throw;
            }
        }

        internal static void ResizeGate(TxDocument document, FencePanelEdit gate, double clearWidth, Action<string> log)
        {
            using (var placement = new FencePlacement(document, gate, false, null, null, log))
                placement.ResizeGate(clearWidth);
        }

        private void ResizeGate(double clearWidth)
        {
            Panel gate = _selected[0];
            var span = new FenceDoubleGate.Span(gate.Edit.Hinge, gate.Edit.Latch, gate.Edit.Data.JambWidth);
            if (Math.Abs(clearWidth - span.ClearWidth) <= PointTolerance) return;
            FenceDoubleGate.CheckWidth(clearWidth, gate.Edit.Data.JambWidth);
            if (gate.StartPost == null || gate.EndPost == null)
                throw new InvalidOperationException("双开门缺少两侧支撑立柱，请重新拾取完整门组。");

            double offset = (clearWidth - span.ClearWidth) / 2;
            TxVector start = FenceDoubleGate.Along(span.Start, span.Axis, -offset);
            TxVector end = FenceDoubleGate.Along(span.End, span.Axis, offset);
            var posts = ReadPosts(_movingPosts);
            var leftPlate = FindBaseplate(_movingPosts, posts.First(p => p.Key.Id == gate.StartPost.Id).Value);
            var rightPlate = FindBaseplate(_movingPosts, posts.First(p => p.Key.Id == gate.EndPost.Id).Value);
            var endpoints = _panels.Select(panel => new { Panel = panel, A = panel.Edit.Hinge, B = panel.Edit.Latch }).ToList();
            var changes = new List<Change>();
            bool wrote = false;
            try
            {
                Shift(gate.StartPost, span.Axis, -offset);
                Shift(gate.EndPost, span.Axis, offset);
                Shift(leftPlate, span.Axis, -offset);
                Shift(rightPlate, span.Axis, offset);
                var fits = endpoints.Select(item => item.Panel == gate ? (Start: start, End: end) : FitEndpoints(item.Panel, item.A, item.B)).ToList();
                for (int i = 0; i < endpoints.Count; i++)
                {
                    var item = endpoints[i];
                    AddAdjusted(changes, item.Panel.Edit, item.A, item.B, fits[i].Start, fits[i].End);
                }
                ApplyChanges(changes);
                wrote = true;
                for (int i = 0; i < endpoints.Count; i++) endpoints[i].Panel.Edit.StoreEndpoints(fits[i].Start, fits[i].End);
            }
            catch
            {
                RestoreChanges(changes);
                if (wrote)
                    foreach (var item in endpoints) TryRestore(() => item.Panel.Edit.StoreEndpoints(item.A, item.B));
                throw;
            }
        }

        private void Shift(TxSolid part, TxVector axis, double distance)
        {
            if (part == null) return;
            var target = new TxTransformation(_accepted[part]);
            target.Translation = FenceDoubleGate.Along(target.Translation, axis, distance);
            part.AbsoluteLocation = target;
            if (!AppliedPose(part.AbsoluteLocation, target)) throw new InvalidOperationException("PS 未接受部件的位置：" + part.Name);
        }

        private static void ApplyChanges(List<Change> changes)
        {
            foreach (Change change in changes)
            {
                if (change.Scale != null)
                {
                    change.Part.Scale(new TxScaleData(change.Scale));
                    change.AppliedScale = true;
                }
                if (!SamePose(change.Part.AbsoluteLocation, change.After)) change.Part.AbsoluteLocation = change.After;
                if (!AppliedPose(change.Part.AbsoluteLocation, change.After))
                    throw new InvalidOperationException("PS 未接受部件的位置：" + change.Part.Name);
            }
        }

        private void RestoreChanges(List<Change> changes)
        {
            foreach (Change change in changes.AsEnumerable().Reverse())
                if (change.AppliedScale) TryRestore(() => change.Part.Scale(new TxScaleData(new TxVector(
                    1 / change.Scale.X, 1 / change.Scale.Y, 1 / change.Scale.Z))));
            foreach (var original in _accepted)
                TryRestore(() => { if (!SamePose(original.Key.AbsoluteLocation, original.Value)) original.Key.AbsoluteLocation = original.Value; });
        }

        private void TryRestore(Action restore)
        {
            try { restore(); }
            catch (Exception ex) { _log?.Invoke("[围栏移动] ERR 恢复未完成，可使用 PS 撤销。" + ex.Message); }
        }

        private Change Rigid(TxSolid part, TxTransformation world) => new Change
        { Part = part, After = Multiply(world, _accepted[part]) };

        private (TxVector Start, TxVector End) FitEndpoints(Panel panel, TxVector start, TxVector end)
        {
            TxVector a = panel.StartPost?.AbsoluteLocation.Translation ?? start;
            TxVector b = panel.EndPost?.AbsoluteLocation.Translation ?? end;
            if (FencePanelEdit.Length(a, b) <= PointTolerance)
                throw new InvalidOperationException("移动会使相邻围栏的支撑点重合。");
            TxVector along = Direction(a, b);
            double aGap = panel.StartPost == null ? 0 : FencePanelEdit.Length(start, OriginalPost(panel.StartPost));
            double bGap = panel.EndPost == null ? 0 : FencePanelEdit.Length(end, OriginalPost(panel.EndPost));
            if (aGap + bGap >= FencePanelEdit.Length(a, b))
                throw new InvalidOperationException("两个支撑点之间的距离不足以保留网片间隙。");
            return (new TxVector(a.X + along.X * aGap, a.Y + along.Y * aGap, start.Z),
                    new TxVector(b.X - along.X * bGap, b.Y - along.Y * bGap, end.Z));
        }

        private TxVector OriginalPost(TxSolid post) => _accepted.TryGetValue(post, out TxTransformation pose)
            ? pose.Translation : post.AbsoluteLocation.Translation;

        private void AddAdjusted(List<Change> changes, FencePanelEdit edit, TxVector oldA, TxVector oldB, TxVector newA, TxVector newB)
        {
            TxVector oldAlong = Direction(oldA, oldB), along = Direction(newA, newB);
            if (Dot(oldAlong, along) <= 0) throw new InvalidOperationException("移动会使相邻围栏两端交叉。");
            if (edit.IsDoubleGate)
            {
                var oldSpan = new FenceDoubleGate.Span(oldA, oldB, edit.Data.JambWidth);
                var span = new FenceDoubleGate.Span(newA, newB, edit.Data.JambWidth);
                FenceDoubleGate.CheckWidth(span.ClearWidth, edit.Data.JambWidth);
                foreach (var part in edit.Solids.Where(solid => FencePanelEdit.HasRole(solid, FenceDoubleGate.Frame)))
                {
                    double shift = FencePanelEdit.HasRole(part, FenceDoubleGate.RightJamb) ? span.Width - oldSpan.Width : 0;
                    double ratio = FencePanelEdit.HasRole(part, FenceDoubleGate.Header) ? span.Width / oldSpan.Width : 1;
                    AddChange(changes, part, oldA, oldAlong, newA, along, shift, ratio);
                }
                AddSpanChanges(changes, edit, FenceDoubleGate.LeftLeaf, edit.Data.JambWidth, oldSpan.LeftHinge,
                    oldSpan.LeafAxis(false, edit.Data.IsOpen), oldSpan.LeafWidth, span.LeftHinge,
                    span.LeafAxis(false, edit.Data.IsOpen), span.LeafWidth);
                AddSpanChanges(changes, edit, FenceDoubleGate.RightLeaf, edit.Data.JambWidth, oldSpan.RightHinge,
                    oldSpan.LeafAxis(true, edit.Data.IsOpen), oldSpan.LeafWidth, span.RightHinge,
                    span.LeafAxis(true, edit.Data.IsOpen), span.LeafWidth);
                return;
            }
            TxSolid bottom = edit.Solids.SingleOrDefault(item => FencePanelEdit.HasRole(item, "FenceFrameBottom"));
            TxSolid left = edit.Solids.SingleOrDefault(item => FencePanelEdit.HasRole(item, "FenceFrameLeft"));
            if (bottom == null || left == null) throw new InvalidOperationException("相邻网片缺少边框，无法联动调整。");
            double frame = 2 * (_accepted[left].Translation.Z - _accepted[bottom].Translation.Z);
            double oldWidth = FencePanelEdit.Length(oldA, oldB), width = FencePanelEdit.Length(newA, newB);
            if (frame <= 0 || width <= 2 * frame + 1 || oldWidth <= 2 * frame + 1)
                throw new InvalidOperationException("移动会使相邻网片过窄，或其边框尺寸无法读取。");

            if (edit.Data.IsGate && edit.Data.IsOpen) { oldAlong = Left(oldAlong); along = Left(along); }
            AddSpanChanges(changes, edit, "Fence", frame, oldA, oldAlong, oldWidth, newA, along, width);
        }

        private void AddSpanChanges(List<Change> changes, FencePanelEdit edit, string prefix, double frame,
            TxVector oldA, TxVector oldAlong, double oldWidth, TxVector newA, TxVector along, double width)
        {
            foreach (TxSolid part in edit.Solids)
            {
                if (!FencePanelEdit.HasRole(part, prefix)) continue;
                string role = part.Name.Substring(prefix.Length);
                if (role.StartsWith("Gate", StringComparison.Ordinal)) role = role.Substring(4);
                double shift = 0;
                double ratio = 1;
                if (role.StartsWith("FrameBottom", StringComparison.Ordinal) || role.StartsWith("FrameTop", StringComparison.Ordinal)) ratio = width / oldWidth;
                else if (role.StartsWith("Mesh", StringComparison.Ordinal))
                {
                    shift = (width - oldWidth) / 2;
                    ratio = (width - 2 * frame) / (oldWidth - 2 * frame);
                }
                else if (role.StartsWith("FrameRight", StringComparison.Ordinal) || role.StartsWith("Handle", StringComparison.Ordinal)) shift = width - oldWidth;
                else if (!role.StartsWith("FrameLeft", StringComparison.Ordinal) && !role.StartsWith("Hinge", StringComparison.Ordinal))
                    throw new InvalidOperationException("相邻网片包含无法识别的部件：" + part.Name);
                AddChange(changes, part, oldA, oldAlong, newA, along, shift, ratio);
            }
        }

        private void AddChange(List<Change> changes, TxSolid part, TxVector oldA, TxVector oldAlong, TxVector newA,
            TxVector along, double shift, double ratio)
        {
            TxTransformation previous = _accepted[part];
            TxVector offset = Subtract(previous.Translation, oldA), normal = Left(along);
            double u = Dot(offset, oldAlong) + shift, v = Dot(offset, Left(oldAlong));
            var next = Multiply(RotateFrom(oldAlong, along), previous);
            next.Translation = new TxVector(newA.X + u * along.X + v * normal.X, newA.Y + u * along.Y + v * normal.Y, newA.Z + offset.Z);
            changes.Add(new Change { Part = part, After = next,
                Scale = Math.Abs(ratio - 1) < 1e-7 ? null : WidthScale(previous, oldAlong, ratio) });
        }

        private static TxVector WidthScale(TxTransformation shape, TxVector widthDirection, double ratio)
        {
            var local = shape.Inverse;
            var axis = Subtract(local.Transform(widthDirection), local.Transform(new TxVector(0, 0, 0)));
            if (Math.Abs(axis.X) > 0.999) return new TxVector(ratio, 1, 1);
            if (Math.Abs(axis.Y) > 0.999) return new TxVector(1, ratio, 1);
            if (Math.Abs(axis.Z) > 0.999) return new TxVector(1, 1, ratio);
            throw new InvalidOperationException("相邻网片的几何轴与宽度方向不一致，无法安全调整。");
        }

        private static TxSolid FindPost(IEnumerable<KeyValuePair<TxSolid, TxVector>> posts, TxVector edge, TxVector other)
        {
            TxVector outward = Direction(other, edge);
            var matches = posts.Select(post => new { Post = post, Delta = Subtract(post.Value, edge) })
                .Where(row => row.Delta.Z <= PointTolerance && row.Delta.Z >= -1050 &&
                    Math.Abs(Dot(row.Delta, Left(outward))) <= 0.5)
                .Select(row => new { row.Post, Along = Dot(row.Delta, outward) })
                .Where(row => row.Along >= -PointTolerance && row.Along <= 350.05)
                .OrderBy(row => row.Along).Take(2).ToList();
            if (matches.Count == 0 || matches.Count == 2 && matches[1].Along - matches[0].Along <= PointTolerance) return null;
            return matches[0].Post.Key;
        }

        internal static List<KeyValuePair<TxSolid, TxVector>> ReadPosts(IEnumerable<TxSolid> solids)
        {
            var posts = new List<KeyValuePair<TxSolid, TxVector>>();
            foreach (TxSolid solid in solids.Where(item => FencePanelEdit.HasRole(item, "FencePost")))
                if (FencePanelEdit.TryPost(solid, out _, out TxVector ground)) posts.Add(new KeyValuePair<TxSolid, TxVector>(solid, ground));
            return posts;
        }

        internal static List<Panel> ReadTopology(IEnumerable<FencePanelEdit> panels, List<KeyValuePair<TxSolid, TxVector>> posts)
        {
            TxSolid Support(string id, TxVector edge, TxVector other) =>
                posts.FirstOrDefault(post => post.Key.Id == id).Key ?? FindPost(posts, edge, other);
            return panels.Select(edit => new Panel { Edit = edit,
                StartPost = Support(edit.Data.StartSupportId, edit.Hinge, edit.Latch),
                EndPost = Support(edit.Data.EndSupportId, edit.Latch, edit.Hinge) }).ToList();
        }

        internal static TxSolid FindBaseplate(IEnumerable<TxSolid> solids, TxVector ground)
        {
            var matches = solids.Where(item => FencePanelEdit.HasRole(item, "FenceBaseplate")).Where(plate =>
            {
                TxVector point = plate.AbsoluteLocation.Translation;
                return FencePanelEdit.Length(point, ground) <= PointTolerance && ground.Z - point.Z >= -PointTolerance && ground.Z - point.Z <= 50.05;
            }).Take(2).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private static List<Panel> StraightRow(List<Panel> panels)
        {
            Panel first = panels[0];
            var row = new List<Panel> { first };
            TxVector axis = Direction(first.Edit.Hinge, first.Edit.Latch);
            for (int i = 0; i < row.Count; i++)
            {
                Panel current = row[i];
                foreach (Panel candidate in panels)
                {
                    if (row.Contains(candidate) || Math.Abs(candidate.Edit.Hinge.Z - first.Edit.Hinge.Z) > PointTolerance ||
                        Math.Abs(Dot(axis, Direction(candidate.Edit.Hinge, candidate.Edit.Latch))) < 0.99999) continue;
                    if (Shared(current.StartPost, current.Edit.Hinge, candidate.EndPost, candidate.Edit.Latch, current.Edit.Latch, candidate.Edit.Hinge) ||
                        Shared(current.StartPost, current.Edit.Hinge, candidate.StartPost, candidate.Edit.Hinge, current.Edit.Latch, candidate.Edit.Latch) ||
                        Shared(current.EndPost, current.Edit.Latch, candidate.StartPost, candidate.Edit.Hinge, current.Edit.Hinge, candidate.Edit.Latch) ||
                        Shared(current.EndPost, current.Edit.Latch, candidate.EndPost, candidate.Edit.Latch, current.Edit.Hinge, candidate.Edit.Hinge))
                        row.Add(candidate);
                }
            }
            return row;
        }

        private static bool Shared(TxSolid a, TxVector aEdge, TxSolid b, TxVector bEdge, TxVector aOther, TxVector bOther) =>
            (a != null && b != null ? a.Id == b.Id : Near(aEdge, bEdge)) &&
            Dot(Direction(aOther, aEdge), Direction(bOther, bEdge)) < -0.99999;

        private static TxTransformation NativeDelta(TxPlacementManipulator_ManipulatorMovedEventArgs args)
        {
            TxTransformation delta = args.DeltaTransformation;
            if (delta == null) throw new InvalidOperationException("PS 未返回移动量。");
            TxTransformation frame = args.ReferenceFrame;
            if (frame == null) return delta;
            try { return Multiply(Multiply(frame, delta), frame.Inverse); }
            catch (NullReferenceException) { return delta; } // SDK 以空参考系表示世界坐标。
        }

        private static void RequireHorizontal(TxTransformation pose)
        {
            TxVector position = pose.Translation;
            TxVector up = Subtract(pose.Transform(new TxVector(0, 0, 1)), position);
            if (Math.Abs(position.Z) > PointTolerance || Math.Abs(up.X) > 1e-5 || Math.Abs(up.Y) > 1e-5 || Math.Abs(up.Z - 1) > 1e-5)
                throw new InvalidOperationException("围栏须保持标高与竖直方向，请使用 XY 移动或绕 Z 轴旋转。");
        }

        private static void ValidateMotion(TxTransformation pose, FencePanelEdit panel)
        {
            RequireHorizontal(pose);
            if (!panel.IsDoubleGate) return;
            TxVector shift = pose.Translation, along = Direction(panel.Hinge, panel.Latch);
            var rotated = Subtract(pose.Transform(along), shift);
            if (Math.Abs(Dot(shift, Left(along))) > PointTolerance || !SamePosition(along, rotated))
                throw new InvalidOperationException("请沿围栏方向左右平移双开门。");
        }

        private static bool SamePose(TxTransformation a, TxTransformation b) => SamePosition(a.Translation, b.Translation) &&
            SamePosition(a.Transform(new TxVector(1000, 0, 0)), b.Transform(new TxVector(1000, 0, 0))) &&
            SamePosition(a.Transform(new TxVector(0, 0, 1000)), b.Transform(new TxVector(0, 0, 1000)));

        private static bool SamePosition(TxVector a, TxVector b) => FencePanelEdit.Length(a, b) <= 1e-5 && Math.Abs(a.Z - b.Z) <= 1e-5;

        private static bool AppliedPose(TxTransformation read, TxTransformation target) => Near(read.Translation, target.Translation) &&
            Near(read.Transform(new TxVector(1000, 0, 0)), target.Transform(new TxVector(1000, 0, 0))) &&
            Near(read.Transform(new TxVector(0, 0, 1000)), target.Transform(new TxVector(0, 0, 1000)));

        private static TxTransformation RotateFrom(TxVector from, TxVector to)
        {
            double c = Dot(from, to), s = from.X * to.Y - from.Y * to.X;
            return new TxTransformation(c, -s, 0, 0, s, c, 0, 0, 0, 0, 1, 0);
        }

        private static TxTransformation Multiply(TxTransformation a, TxTransformation b) => TxTransformation.Multiply(a, b);
        private static TxVector Direction(TxVector a, TxVector b) { double n = FencePanelEdit.Length(a, b); return new TxVector((b.X - a.X) / n, (b.Y - a.Y) / n, 0); }
        private static TxVector Left(TxVector a) => new TxVector(-a.Y, a.X, 0);
        private static double Dot(TxVector a, TxVector b) => a.X * b.X + a.Y * b.Y;
        private static TxVector Subtract(TxVector a, TxVector b) => new TxVector(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        private static bool Near(TxVector a, TxVector b) => FencePanelEdit.Length(a, b) <= PointTolerance && Math.Abs(a.Z - b.Z) <= PointTolerance;
    }
}
