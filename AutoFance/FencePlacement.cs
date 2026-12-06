using System;
using System.Collections.Generic;
using System.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed partial class FencePlacement : IDisposable
    {
        internal const double PointTolerance = 0.05;
        private const double GateSettingTolerance = 0.005;
        private const string GateAxisFrame = "围栏方向（X 轴）";
        private TxPlacementManipulator _manipulator;
        private readonly TxDocument _document;
        private readonly long _generation = SceneUndoScope.DocumentGeneration;
        private readonly Action<string> _status, _log;
        private readonly Action<FencePanelEdit> _edited;
        private Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> _trackCorners;
        private readonly List<Panel> _panels, _selected, _topology;
        private readonly List<TxSolid> _movingPosts, _movingLeaves;
        private Dictionary<TxSolid, TxTransformation> _accepted;
        private TxTransformation _lastMotion = new TxTransformation();
        private bool _disposed, _applying, _gateFrameAdded, _numericOnly;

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
            : this(document, new[] { selected }, wholeRow, status, edited, log) { }

        internal FencePlacement(TxDocument document, IReadOnlyList<FencePanelEdit> selection, bool wholeRow,
            Action<string> status, Action<FencePanelEdit> edited, Action<string> log)
        {
            _document = document;
            _status = status;
            _edited = edited;
            _log = log;
            FencePanelEdit first = selection[0];
            List<TxSolid> solids = FencePanelEdit.Owned<TxSolid>(first.Owner);
            var posts = ReadPosts(solids);
            var picked = new HashSet<string>(selection.SelectMany(panel => panel.Solids).Select(part => part.Id));
            var candidates = FencePanelEdit.InResource(first, log).Where(panel => panel.Solids.All(part => !picked.Contains(part.Id)));
            var panels = ReadTopology(selection.Concat(candidates), posts);
            _topology = panels;
            _selected = wholeRow ? StraightRow(panels) : panels.Take(selection.Count).ToList();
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

        internal void Show(FenceParameters cornerStyle = null,
            Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> trackCorners = null)
        {
            FencePanelEdit.SetEditingScope(_selected[0].Edit.Owner);
            _trackCorners = trackCorners;
            if (cornerStyle != null) InitializeCorners(_topology, cornerStyle);
            _applying = true;
            try { ShowManipulator(); }
            finally { _applying = false; }
            _status($"移动 {_selected.Count} 片 · 联动 {_panels.Count - _selected.Count} 片。" +
                (MovesGate ? "安全门沿围栏方向移动。" : "") +
                (_numericOnly ? "视口手柄暂不可用，可在右侧输入位移。" : "可拖动手柄，或在右侧输入位移。"));
        }

        private void ShowManipulator(TxPlacementManipulator existing = null)
        {
            try
            {
                OpenManipulator(existing);
                _numericOnly = false;
            }
            catch (Exception ex)
            {
                _numericOnly = true;
                _log?.Invoke("[围栏移动] 无法显示视口操纵器，可继续数值移动：" + ex.Message);
                try { CloseManipulator(); }
                catch (Exception close) { _log?.Invoke("[围栏移动] 无法关闭视口操纵器：" + close.Message); }
            }
        }

        private void OpenManipulator(TxPlacementManipulator existing)
        {
            _manipulator = existing ?? new TxPlacementManipulator();
            var movingObjects = new TxObjectList<ITxObject>();
            foreach (TxSolid part in _movingLeaves) movingObjects.Add(part);
            _manipulator.ManipulatorMoved += OnMoved;
            _manipulator.Show(new TxPlacementManipulatorParameters(movingObjects) { EnableDimOtherObjects = false });
            if (!MovesGate) return;
            try
            {
                var selected = _selected[0].Edit;
                var axis = Direction(selected.Hinge, selected.Latch);
                _manipulator.AddReferenceFrame(GateAxisFrame, FenceGeometryBuilder.BoxTransform(selected.Center, axis, new TxVector(0, 0, 1)));
                _gateFrameAdded = true;
                _manipulator.SelectReferenceFrame(GateAxisFrame);
                _manipulator.SelectedElement = TxPlacementManipulatorElement.X_AXIS;
            }
            catch (Exception ex) { _log?.Invoke("[围栏移动] 无法切换门的操纵器参考系：" + ex.Message); }
        }

        internal bool MovesGate => _selected.Count == 1 && _selected[0].Edit.Data.IsGate;
        internal IEnumerable<FencePanelEdit> MovingPanels => _selected.Select(panel => panel.Edit);
        internal IEnumerable<FencePanelEdit> LinkedPanels => _panels.Where(panel => !panel.IsSelected).Select(panel => panel.Edit);
        internal bool IsApplying => _applying;
        internal bool IsVisible => !_disposed && !_restartRequired && (_numericOnly || _manipulator?.IsVisible == true);
        internal bool NeedsBaselineReload { get; private set; }

        internal bool SceneChanged() => !_applying && ChangedSinceAccepted(_accepted);

        private static bool ChangedSinceAccepted(IEnumerable<KeyValuePair<TxSolid, TxTransformation>> snapshot) =>
            snapshot.Any(item => !item.Key.IsValid() || !AppliedPose(item.Key.AbsoluteLocation, item.Value, GateSettingTolerance));

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CloseManipulator();
        }

        private void CloseManipulator()
        {
            var manipulator = _manipulator;
            if (manipulator == null) return;
            _manipulator = null;
            manipulator.ManipulatorMoved -= OnMoved;
            bool removeGateFrame = _gateFrameAdded;
            _gateFrameAdded = false;
            if (!manipulator.IsVisible) return;
            try { if (removeGateFrame) manipulator.RemoveReferenceFrame(GateAxisFrame); }
            finally { manipulator.Hide(); }
        }

        private Dictionary<TxSolid, TxTransformation> Capture() => Capture(_panels, _corners.SelectMany(CornerParts));

        private Dictionary<TxSolid, TxTransformation> Capture(IEnumerable<Panel> panels, IEnumerable<TxSolid> cornerParts) =>
            panels.SelectMany(panel => panel.Edit.Solids).Concat(_movingPosts).Concat(cornerParts).Distinct()
                .ToDictionary(solid => solid, solid => new TxTransformation(solid.AbsoluteLocation));

        private void OnMoved(object sender, TxPlacementManipulator_ManipulatorMovedEventArgs e)
        {
            if (_disposed || _applying || _restartRequired) return;
            _applying = true;
            try
            {
                if (_generation != SceneUndoScope.DocumentGeneration || !Equals(_document, TxApplication.ActiveDocument))
                    throw new InvalidOperationException("工程已切换，请重新选择围栏。");
                FencePanelEdit.SetEditingScope(_selected[0].Edit.Owner);
                // SDK 此时可能已移动选中实体。立柱和相邻网片只能由本联动操作修改。
                if (ChangedSinceAccepted(_accepted.Where(item => !_movingLeaves.Contains(item.Key))))
                {
                    NeedsBaselineReload = true;
                    _restartRequired = true;
                    return;
                }
                using (var undo = SceneUndoScope.Begin(_document, "移动围栏并调整相邻段"))
                {
                    undo.EnsureDocument();
                    Apply(e);
                }
                e.Handled = true;
                ReportMovement();
            }
            catch (Exception ex)
            {
                // 场景已回退到上一次接受的状态，本次事件按已处理提交，避免 PS 只移动选中实体造成错位。
                e.Handled = true;
                _status("未接受本次移动。" + ex.Message);
                _log?.Invoke("[围栏移动] ERR " + ex);
            }
            finally { _applying = false; }
        }

        internal void Translate(double x, double y, bool fenceAxes)
        {
            if (_applying || !IsVisible) throw new InvalidOperationException("请重新启动围栏移动后再输入位移。");
            if (_generation != SceneUndoScope.DocumentGeneration || !Equals(_document, TxApplication.ActiveDocument))
                throw new InvalidOperationException("工程已切换，请重新选择围栏。");
            var shift = TranslationVector(_selected[0].Edit, x, y, fenceAxes);
            if (Math.Abs(x) < GateSettingTolerance && Math.Abs(y) < GateSettingTolerance) return;

            var handles = _manipulator;
            _applying = true;
            try
            {
                FencePanelEdit.SetEditingScope(_selected[0].Edit.Owner);
                if (handles != null) CloseManipulator();
                if (ChangedSinceAccepted(_accepted))
                {
                    NeedsBaselineReload = _restartRequired = true;
                    throw new InvalidOperationException("围栏已在场景中变更，请重新选择后再移动。");
                }
                using (var undo = SceneUndoScope.Begin(_document, "精确移动围栏并调整相邻段"))
                {
                    undo.EnsureDocument();
                    Apply(null, new TxTransformation { Translation = shift });
                }
            }
            finally
            {
                // 原生操纵器重新跟随已接受的位置，保留当前整排范围和接片状态。
                if (handles != null && _manipulator == null && !_disposed && !_restartRequired &&
                    _generation == SceneUndoScope.DocumentGeneration && Equals(_document, TxApplication.ActiveDocument))
                    ShowManipulator(handles);
                _applying = false;
            }
            ReportMovement();
        }

        private void ReportMovement()
        {
            var center = _selected[0].Edit.Center;
            int corners = _corners.Count(corner => corner.Bridge != null);
            _status(MotionText() +
                (corners > 0 ? $" · 已补接 {corners} 处折点" : $" · 已调整 {_panels.Count - _selected.Count} 片相邻围栏") +
                $"\n底边中心  X {center.X:F2}   Y {center.Y:F2}   Z {center.Z:F2} mm" +
                (_numericOnly ? "\n可继续输入位移，视口手柄暂不可用。" : ""));
            foreach (var panel in _panels) _edited(panel.Edit);
            try { TxApplication.RefreshDisplay(); }
            catch (Exception ex) { _log?.Invoke("[围栏移动] 场景刷新失败：" + ex.Message); }
        }

        private void Apply(TxPlacementManipulator_ManipulatorMovedEventArgs args, TxTransformation requested = null)
        {
            TxSolid reference = _movingLeaves[0];
            TxTransformation before = _accepted[reference];
            var observed = new TxTransformation(reference.AbsoluteLocation);
            bool hostMoved = !SamePose(observed, before);
            var changes = new List<Change>();
            var endpoints = _panels.Select(panel => new { Panel = panel, A = panel.Edit.Hinge, B = panel.Edit.Latch,
                Start = panel.Edit.Data.StartSupportId, End = panel.Edit.Data.EndSupportId }).ToList();
            var written = new HashSet<Panel>();
            var batch = new SceneCreationBatch();
            bool removed = false;
            _lastMotion = new TxTransformation();
            double tolerance = requested == null ? PointTolerance : GateSettingTolerance;
            try
            {
                TxTransformation world = requested ?? (hostMoved ? Multiply(observed, before.Inverse) : NativeDelta(args));
                ValidateMotion(world, _selected[0].Edit);
                if (requested != null || !hostMoved) reference.AbsoluteLocation = Multiply(world, before);

                // 使用 PS 接受后的绝对位姿作为整次联动的依据，包括 SDK 自身的步进和吸附。
                TxTransformation actual = reference.AbsoluteLocation;
                if (requested != null && !AppliedPose(actual, Multiply(requested, before), GateSettingTolerance))
                    throw new InvalidOperationException("PS 回读的位移与输入值不一致。");
                world = Multiply(actual, before.Inverse);
                ValidateMotion(world, _selected[0].Edit);
                _lastMotion = world;
                if (SamePose(actual, before)) return;
                foreach (TxSolid post in _movingPosts)
                {
                    var target = Multiply(world, _accepted[post]);
                    post.AbsoluteLocation = target;
                    if (!AppliedPose(post.AbsoluteLocation, target, tolerance))
                        throw new InvalidOperationException("PS 未接受部件的位置：" + post.Name);
                }

                var plans = _corners.Select(PlanCorner).ToList();
                var removing = plans.Where(plan => plan.RemovesBridge).ToList();
                if (removing.SelectMany(PartsToRemove).Any(part => !part.CanBeDeleted))
                    throw new InvalidOperationException("自动补接段有锁定的部件，无法收回折点。");
                // 偏移不足时折点不建立，相邻网片按拉伸处理，与关闭【侧移自动补节点】一致。
                var neighbours = plans.Where(plan => plan.Connect || plan.RemovesBridge)
                    .ToDictionary(plan => plan.Corner.Neighbour);
                var bridges = plans.Where(plan => plan.Corner.Bridge != null).ToDictionary(plan => plan.Corner.Bridge);
                var targets = new Dictionary<Panel, (TxVector A, TxVector B)>();
                foreach (var item in endpoints)
                {
                    Panel panel = item.Panel;
                    if (panel.IsSelected)
                    {
                        foreach (TxSolid part in panel.Edit.Solids) changes.Add(Rigid(part, world));
                        targets.Add(panel, (world.Transform(item.A), world.Transform(item.B)));
                        continue;
                    }
                    (TxVector Start, TxVector End) fit;
                    if (neighbours.TryGetValue(panel, out CornerPlan neighbour))
                        fit = neighbour.Corner.AtStart ? (neighbour.Near, neighbour.Far) : (neighbour.Far, neighbour.Near);
                    else if (bridges.TryGetValue(panel, out CornerPlan bridge))
                    {
                        if (!bridge.Connect) continue;
                        PlanCornerParts(bridge, changes);
                        fit = (bridge.BridgeStart, bridge.BridgeEnd);
                    }
                    else fit = FitEndpoints(panel, item.A, item.B);
                    AddAdjusted(changes, panel.Edit, item.A, item.B, fit.Start, fit.End, bridges.ContainsKey(panel));
                    targets.Add(panel, (fit.Start, fit.End));
                }

                foreach (var plan in plans.Where(plan => plan.Connect && plan.Bridge == null)) BuildCorner(plan, batch);
                ApplyChanges(changes, tolerance);

                foreach (var item in endpoints)
                {
                    Panel panel = item.Panel;
                    if (!targets.TryGetValue(panel, out var fit)) continue;
                    written.Add(panel);
                    if (neighbours.TryGetValue(panel, out CornerPlan corner))
                    {
                        // 折点收回后由被移动立柱重新支撑，避免记录即将删除的折点立柱。
                        string support = ((corner.Connect ? corner.Post : null) ?? corner.Corner.MovingPost).Id;
                        panel.Edit.StoreEndpoints(fit.A, fit.B, corner.Corner.AtStart ? support : item.Start,
                            corner.Corner.AtStart ? item.End : support);
                    }
                    else panel.Edit.StoreEndpoints(fit.A, fit.B);
                }

                var remaining = _panels.Where(panel => !bridges.TryGetValue(panel, out CornerPlan plan) || plan.Connect)
                    .Concat(plans.Where(plan => plan.Connect && plan.Corner.Bridge == null).Select(plan => plan.Bridge));
                var accepted = Capture(remaining, plans.Where(plan => !plan.RemovesBridge)
                    .SelectMany(plan => new[] { plan.Post, plan.Plate }).Where(part => part != null));
                foreach (var plan in removing)
                {
                    foreach (var part in PartsToRemove(plan))
                    {
                        SceneUndoScope.EnsureActiveDocument();
                        part.Delete();
                        removed = true;
                    }
                    RemoveCornerGroups(plan.Corner);
                }
                CommitCorners(plans);
                _accepted = accepted;
                foreach (var plan in plans.Where(plan => plan.Created.Count > 0))
                    try { _trackCorners?.Invoke(plan.Corner.Neighbour.Edit.Solids)?.Invoke(plan.Created); }
                    catch (Exception ex) { _log?.Invoke("[围栏补节点] 无法登记到生成批次：" + ex.Message); }
            }
            catch (Exception ex)
            {
                if (removed)
                {
                    _restartRequired = true;
                    throw new InvalidOperationException("收回折点时只移除了一部分部件，请在 PS 中撤销此次移动后重新选择。", ex);
                }
                RestoreChanges(changes);
                foreach (var item in endpoints.Where(item => written.Contains(item.Panel)))
                    TryRestore(() => item.Panel.Edit.StoreEndpoints(item.A, item.B, item.Start, item.End));
                if (batch.Count > 0) TryRestore(() => batch.RemoveCreated(_log));
                throw;
            }
        }

        internal static void ResizeGate(TxDocument document, FencePanelEdit gate, double clearWidth, Action<string> log)
        {
            using (var placement = new FencePlacement(document, gate, false, null, null, log))
                placement.AdjustGate(clearWidth, 0);
        }

        internal static void MoveGateAlongFence(TxDocument document, FencePanelEdit gate, double distance, Action<string> log)
        {
            using (var placement = new FencePlacement(document, gate, false, null, null, log))
                placement.AdjustGate(gate.GateWidth, distance);
        }

        /// <summary>键盘微调：按给定世界位移整体平移所选网片，并联动相邻网片与共用立柱。</summary>
        internal static void MoveBy(TxDocument document, IReadOnlyList<FencePanelEdit> selected, TxVector shift, Action<string> log,
            FenceParameters cornerStyle = null, Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> trackCorners = null)
        {
            var placements = ForSelection(document, selected, log);
            if (cornerStyle != null && placements.Count == 1)
            {
                using (var placement = placements[0])
                {
                    FencePanelEdit.SetEditingScope(placement._selected[0].Edit.Owner);
                    placement._trackCorners = trackCorners;
                    placement.InitializeCorners(placement._topology, cornerStyle);
                    placement.Apply(null, new TxTransformation { Translation = shift });
                }
                return;
            }
            ApplyBatch(placements.Select(placement => placement.Prepare(placement._selected
                .Select(panel => new Target { Panel = panel, Start = Sum(panel.Edit.Hinge, shift), End = Sum(panel.Edit.Latch, shift) })
                .ToList())).ToList());
        }

        /// <summary>把世界或围栏坐标中的平移量换算成世界 XY 位移。</summary>
        internal static TxVector TranslationVector(FencePanelEdit panel, double x, double y, bool fenceAxes)
        {
            if (!FenceDesign.IsFinite(x) || !FenceDesign.IsFinite(y)) throw new InvalidOperationException("请输入有效的位移。");
            if (panel.Data.IsGate && y != 0) throw new InvalidOperationException("安全门只能沿围栏移动。");
            if (!fenceAxes && !panel.Data.IsGate) return new TxVector(x, y, 0);
            var axis = Direction(panel.Hinge, panel.Latch);
            return new TxVector(axis.X * x - axis.Y * y, axis.Y * x + axis.X * y, 0);
        }

        /// <summary>本次位移相对上一次接受位置的位移与转角，供状态栏实时显示。</summary>
        private string MotionText()
        {
            TxVector delta = _lastMotion.Translation;
            TxVector origin = _lastMotion.Transform(new TxVector(0, 0, 0));
            TxVector axis = Subtract(_lastMotion.Transform(new TxVector(1000, 0, 0)), origin);
            double angle = Math.Atan2(axis.Y, axis.X) * 180 / Math.PI;
            return $"世界 ΔX {delta.X:+0.00;-0.00;0}   ΔY {delta.Y:+0.00;-0.00;0} mm   转角 {angle:+0.0;-0.0;0}°";
        }

        private void AdjustGate(double width, double distance)
        {
            Panel gate = _selected[0];
            if (!gate.Edit.Data.IsGate) throw new InvalidOperationException("请先选取安全门。");
            if (!FenceDesign.IsFinite(width) || width <= 0 || !FenceDesign.IsFinite(distance))
                throw new InvalidOperationException("请输入有效的门宽或位移。");
            double widthChange = width - gate.Edit.GateWidth;
            if (Math.Abs(widthChange) < 1e-5 && Math.Abs(distance) < 1e-5) return;
            if (gate.Edit.IsDoubleGate)
            {
                FenceDoubleGate.CheckWidth(width, gate.Edit.Data.JambWidth);
                if (gate.StartPost == null || gate.EndPost == null)
                    throw new InvalidOperationException("双开门缺少两侧支撑立柱，请重新拾取完整门组。");
            }
            if (gate.StartPost != null && gate.StartPost.Id == gate.EndPost?.Id)
                throw new InvalidOperationException("无法区分门两侧的支撑立柱。");

            TxVector oldStart = gate.Edit.Hinge, oldEnd = gate.Edit.Latch;
            TxVector axis = Direction(oldStart, oldEnd);
            double startShift = distance - widthChange / 2, endShift = distance + widthChange / 2;
            TxVector start = FenceDoubleGate.Along(oldStart, axis, startShift);
            TxVector end = FenceDoubleGate.Along(oldEnd, axis, endShift);
            var posts = ReadPosts(_movingPosts);
            TxSolid Baseplate(TxSolid post) => post == null ? null : FindBaseplate(_movingPosts, posts.First(p => p.Key.Id == post.Id).Value);
            var leftPlate = Baseplate(gate.StartPost);
            var rightPlate = Baseplate(gate.EndPost);
            var endpoints = _panels.Select(panel => new { Panel = panel, A = panel.Edit.Hinge, B = panel.Edit.Latch }).ToList();
            var changes = new List<Change>();
            if (Math.Abs(widthChange) < 1e-5)
            {
                var move = new TxTransformation { Translation = Subtract(start, oldStart) };
                changes.AddRange(gate.Edit.Solids.Select(part => Rigid(part, move)));
            }
            else AddAdjusted(changes, gate.Edit, oldStart, oldEnd, start, end);
            bool wrote = false;
            try
            {
                Shift(gate.StartPost, axis, startShift);
                Shift(gate.EndPost, axis, endShift);
                Shift(leftPlate, axis, startShift);
                Shift(rightPlate, axis, endShift);
                var fits = endpoints.Select(item => item.Panel == gate ? (Start: start, End: end) : FitEndpoints(item.Panel, item.A, item.B)).ToList();
                for (int i = 0; i < endpoints.Count; i++)
                {
                    var item = endpoints[i];
                    if (item.Panel != gate) AddAdjusted(changes, item.Panel.Edit, item.A, item.B, fits[i].Start, fits[i].End);
                }
                ApplyChanges(changes, GateSettingTolerance);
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
            if (part == null || Math.Abs(distance) < 1e-5) return;
            var target = new TxTransformation(_accepted[part]);
            target.Translation = FenceDoubleGate.Along(target.Translation, axis, distance);
            part.AbsoluteLocation = target;
            if (!AppliedPose(part.AbsoluteLocation, target, GateSettingTolerance)) throw new InvalidOperationException("PS 未接受部件的位置：" + part.Name);
        }

        private static void ApplyChanges(List<Change> changes, double tolerance = PointTolerance)
        {
            foreach (Change change in changes)
            {
                if (change.Scale != null)
                {
                    change.Part.Scale(new TxScaleData(change.Scale));
                    change.AppliedScale = true;
                }
                if (!SamePose(change.Part.AbsoluteLocation, change.After)) change.Part.AbsoluteLocation = change.After;
                if (!AppliedPose(change.Part.AbsoluteLocation, change.After, tolerance))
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

        private (TxVector Start, TxVector End) FitEndpoints(Panel panel, TxVector start, TxVector end,
            IReadOnlyDictionary<string, TxVector> proposed = null)
        {
            TxVector PostPosition(TxSolid post, TxVector edge)
            {
                if (post == null) return edge;
                return proposed != null && proposed.TryGetValue(post.Id, out var point) ? point : post.AbsoluteLocation.Translation;
            }
            TxVector a = PostPosition(panel.StartPost, start);
            TxVector b = PostPosition(panel.EndPost, end);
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

        private void AddAdjusted(List<Change> changes, FencePanelEdit edit, TxVector oldA, TxVector oldB, TxVector newA, TxVector newB,
            bool allowReverse = false)
        {
            TxVector oldAlong = Direction(oldA, oldB), along = Direction(newA, newB);
            if (!allowReverse && Dot(oldAlong, along) <= 0) throw new InvalidOperationException("移动会使相邻围栏两端交叉。");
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

            if (edit.Data.IsGate)
            {
                if (edit.Data.IsOpen)
                {
                    oldAlong = Left(oldAlong);
                    along = Left(along);
                    if (edit.Data.HingeRight)
                    {
                        oldAlong = Scaled(oldAlong, -1);
                        along = Scaled(along, -1);
                        oldA = FenceDoubleGate.Along(oldB, oldAlong, -oldWidth);
                        newA = FenceDoubleGate.Along(newB, along, -width);
                    }
                }
                var handle = edit.Solids.SingleOrDefault(part => FencePanelEdit.HasRole(part, "FenceGateHandle"));
                if (handle == null) throw new InvalidOperationException("单开门缺少可识别的把手。");
                double handleOffset = Dot(Subtract(_accepted[handle].Translation, oldA), oldAlong);
                double inset = edit.Data.HingeRight ? handleOffset : oldWidth - handleOffset;
                if (width <= 2 * inset + 1) throw new InvalidOperationException("门宽不足以容纳现有铰链和把手。");
            }
            AddSpanChanges(changes, edit, "Fence", frame, oldA, oldAlong, oldWidth, newA, along, width,
                edit.Data.IsGate && edit.Data.HingeRight);
        }

        private void AddSpanChanges(List<Change> changes, FencePanelEdit edit, string prefix, double frame,
            TxVector oldA, TxVector oldAlong, double oldWidth, TxVector newA, TxVector along, double width, bool hingeRight = false)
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
                else if (role.StartsWith("FrameRight", StringComparison.Ordinal)) shift = width - oldWidth;
                else if (role.StartsWith("Handle", StringComparison.Ordinal)) shift = hingeRight ? 0 : width - oldWidth;
                else if (role.StartsWith("Hinge", StringComparison.Ordinal)) shift = hingeRight ? width - oldWidth : 0;
                else if (!role.StartsWith("FrameLeft", StringComparison.Ordinal))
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

        private static TxSolid FindPost(IEnumerable<KeyValuePair<TxSolid, TxVector>> posts, TxVector edge, TxVector other, string recordedId)
        {
            TxVector outward = Direction(other, edge);
            var matches = posts.Select(post => new { Post = post, Delta = Subtract(post.Value, edge) })
                .Where(row => row.Delta.Z <= PointTolerance && row.Delta.Z >= -1050 &&
                    Math.Abs(Dot(row.Delta, Left(outward))) <= 0.5)
                .Select(row => new { row.Post, Along = Dot(row.Delta, outward) })
                .Where(row => row.Along >= -PointTolerance && row.Along <= 350.05)
                .OrderBy(row => row.Along).ToList();
            if (matches.Count == 0) return null;
            var nearest = matches.TakeWhile(row => row.Along - matches[0].Along <= PointTolerance).ToList();
            return nearest.Count == 1 ? nearest[0].Post.Key :
                nearest.FirstOrDefault(row => row.Post.Key.Id == recordedId)?.Post.Key;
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
            return panels.Select(edit => new Panel { Edit = edit,
                StartPost = FindPost(posts, edit.Hinge, edit.Latch, edit.Data.StartSupportId),
                EndPost = FindPost(posts, edit.Latch, edit.Hinge, edit.Data.EndSupportId) }).ToList();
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

        private static bool AppliedPose(TxTransformation read, TxTransformation target, double tolerance = PointTolerance) =>
            Near(read.Translation, target.Translation, tolerance) &&
            Near(read.Transform(new TxVector(1000, 0, 0)), target.Transform(new TxVector(1000, 0, 0)), tolerance) &&
            Near(read.Transform(new TxVector(0, 0, 1000)), target.Transform(new TxVector(0, 0, 1000)), tolerance);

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
        private static bool Near(TxVector a, TxVector b, double tolerance = PointTolerance) =>
            FencePanelEdit.Length(a, b) <= tolerance && Math.Abs(a.Z - b.Z) <= tolerance;
    }
}
