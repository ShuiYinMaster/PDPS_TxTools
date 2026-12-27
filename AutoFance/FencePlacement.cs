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
        private const double MaxSupportInset = 350.05;
        private const string GateAxisFrame = "围栏方向（X 轴）";
        private TxPlacementManipulator _manipulator;
        private readonly TxDocument _document;
        private readonly TxComponent _owner;
        private readonly TxSolid _movingPost;
        private readonly long _generation = SceneUndoScope.DocumentGeneration;
        private readonly Action<string> _status, _log;
        private readonly Action<FencePanelEdit> _edited;
        private Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> _trackCorners;
        private readonly List<Panel> _panels, _selected, _topology;
        private readonly List<TxSolid> _movingPosts, _movingLeaves;
        private Dictionary<TxSolid, TxTransformation> _accepted;
        private TxTransformation _lastMotion = new TxTransformation();
        private TxVector _offsetOrigin;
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

        internal sealed class Constraint : InvalidOperationException
        {
            internal readonly TxVector[] Points;
            internal Constraint(string message, params TxVector[] points) : base(message) { Points = points; }
        }

        private static double LimitFromSection(double parallel, double length, double minimum)
        {
            if (parallel >= 0) return double.PositiveInfinity;
            double turnLimit = -length * length / parallel;
            double discriminant = minimum * minimum - (length * length - parallel * parallel);
            return discriminant > 0 ? Math.Max(0, Math.Min(turnLimit, -parallel - Math.Sqrt(discriminant))) : turnLimit;
        }

        private double MinimumSpan(FencePanelEdit edit)
        {
            if (edit.IsDoubleGate)
                return FenceDoubleGate.MinimumClearWidth(edit.Data.JambWidth, edit.Data.Kind) + 2 * edit.Data.JambWidth;
            var bottom = edit.Solids.First(part => FencePanelEdit.HasRole(part, "FenceFrameBottom"));
            var left = edit.Solids.First(part => FencePanelEdit.HasRole(part, "FenceFrameLeft"));
            double frameMinimum = 4 * (_accepted[left].Translation.Z - _accepted[bottom].Translation.Z) + 1.01;
            if (!edit.Data.IsGate) return frameMinimum;
            var handle = edit.Solids.FirstOrDefault(part => FencePanelEdit.HasRole(part, "FenceGateHandle"));
            if (handle == null) return frameMinimum;
            var axis = Direction(edit.Hinge, edit.Latch);
            if (edit.Data.IsOpen) axis = FencePanelEdit.Rotation(new TxVector(), edit.Data.HingeRight ? -edit.CurrentAngle : edit.CurrentAngle).Transform(axis);
            TxVector hinge = edit.Data.HingeRight ? edit.Latch : edit.Hinge;
            double handleInset = edit.GateWidth - Math.Abs(Dot(Subtract(_accepted[handle].Translation, hinge), axis));
            return Math.Max(frameMinimum, 2 * handleInset + 1.01);
        }

        private (double Distance, FencePanelEdit Panel) TravelLimit(IEnumerable<Panel> panels, TxSolid post, TxVector direction,
            bool keepCorner = false)
        {
            double limit = double.PositiveInfinity;
            FencePanelEdit limiting = null;
            if (post == null) return (limit, limiting);
            foreach (var panel in panels.Where(item => Touches(item, post)))
            {
                var edit = panel.Edit;
                bool atStart = Id(panel.StartPost) == post.Id;
                TxSolid opposite = atStart ? panel.EndPost : panel.StartPost;
                TxVector far = opposite == null ? (atStart ? edit.Latch : edit.Hinge) : OriginalPost(opposite);
                TxVector near = OriginalPost(post);
                TxVector delta = Subtract(near, far);
                double length = FencePanelEdit.Length(near, far);
                if (length <= PointTolerance) return (0, edit);
                double along = Dot(delta, direction);
                double min = Math.Min(length, MinimumSpan(edit) + Math.Max(0, length - FencePanelEdit.Length(edit.Hinge, edit.Latch)));
                double bound = keepCorner && Math.Abs(along / length) < 0.99999 ? 0 : LimitFromSection(along, length, min);
                if (bound >= limit) continue;
                limit = bound;
                limiting = edit;
            }
            return (limit, limiting);
        }

        private void CheckPostTravel(TxVector shift, FenceViewport.EditPreview preview)
        {
            double length = FencePanelEdit.Length(new TxVector(), shift);
            if (length <= GateSettingTolerance) return;
            var limit = TravelLimit(_panels, _movingPost, Scaled(shift, 1 / length));
            if (limit.Panel != null && length > limit.Distance + GateSettingTolerance)
                throw new Constraint($"该方向最多可移动 {limit.Distance:F2} mm，受{DescribeWidthPanel(limit.Panel)}限制。",
                    limit.Panel.Hinge, limit.Panel.Latch);
            if (limit.Panel != null && preview != null) preview.Note = $"该方向最多可移动 {limit.Distance:F2} mm";
        }

        private (double Left, double Right, double MinWidth, double MaxWidth, bool FixedStart, bool FixedEnd) GateLimits()
        {
            var gate = _selected[0];
            var neighbours = _panels.Where(item => item != gate).ToList();
            var axis = Direction(gate.Edit.Hinge, gate.Edit.Latch);
            var back = Scaled(axis, -1);
            var leftOut = TravelLimit(neighbours, gate.StartPost, back, true);
            var leftIn = TravelLimit(neighbours, gate.StartPost, axis, true);
            var rightOut = TravelLimit(neighbours, gate.EndPost, axis, true);
            var rightIn = TravelLimit(neighbours, gate.EndPost, back, true);
            bool fixedStart = leftOut.Distance <= PointTolerance && leftIn.Distance <= PointTolerance;
            bool fixedEnd = rightOut.Distance <= PointTolerance && rightIn.Distance <= PointTolerance;
            double width = gate.Edit.GateWidth;
            double minWidth = MinimumSpan(gate.Edit) - (gate.Edit.IsDoubleGate ? 2 * gate.Edit.Data.JambWidth : 0);
            if (fixedStart && fixedEnd) minWidth = width;
            double inward = fixedStart ? (fixedEnd ? 0 : rightIn.Distance) :
                (fixedEnd ? leftIn.Distance : 2 * Math.Min(leftIn.Distance, rightIn.Distance));
            double outward = fixedStart ? (fixedEnd ? 0 : rightOut.Distance) :
                (fixedEnd ? leftOut.Distance : 2 * Math.Min(leftOut.Distance, rightOut.Distance));
            // 专属接片可收回，移动余量与改宽余量分开计算。
            bool retractStart = _corners.Any(c => c.GateEnd && c.AtStart && c.Bridge != null);
            bool retractEnd = _corners.Any(c => c.GateEnd && !c.AtStart && c.Bridge != null);
            return (retractStart ? rightIn.Distance : Math.Min(leftOut.Distance, rightIn.Distance),
                retractEnd ? leftIn.Distance : Math.Min(leftIn.Distance, rightOut.Distance),
                Math.Min(width, Math.Max(minWidth, width - inward)), width + outward, fixedStart, fixedEnd);
        }

        internal static string ReadGateLimits(TxDocument document, FencePanelEdit gate)
        {
            using (var placement = new FencePlacement(document, gate, false, null, null, null))
            {
                placement.InitializeGateEnds(new FenceParameters());
                return placement.GateLimitsText();
            }
        }

        private string GateLimitsText()
        {
            var limits = GateLimits();
            string Distance(double value) => double.IsPositiveInfinity(value) ? "无相邻限制" : $"{value:F2} mm";
            string position = limits.FixedStart && limits.FixedEnd ? " · 两端固定" :
                limits.FixedStart ? " · 首端固定" : limits.FixedEnd ? " · 末端固定" : "";
            return $"向首端 {Distance(limits.Left)} / 末端 {Distance(limits.Right)}\n" +
                $"门宽 {limits.MinWidth:F2} mm–{Distance(limits.MaxWidth)}{position}";
        }

        private void CheckGateTravel(TxVector shift)
        {
            var selected = _selected[0];
            var gate = selected.Edit;
            if (gate.IsDoubleGate && (selected.StartPost == null || selected.EndPost == null))
                throw new InvalidOperationException("组合门缺少两侧支撑立柱，请重新拾取完整门组。");
            if (selected.StartPost != null && selected.StartPost.Id == selected.EndPost?.Id)
                throw new InvalidOperationException("无法区分门两侧的支撑立柱。");
            double distance = Dot(shift, Direction(gate.Hinge, gate.Latch));
            var limits = GateLimits();
            if (distance < -limits.Left - GateSettingTolerance || distance > limits.Right + GateSettingTolerance)
                throw new Constraint("门的目标位置超出两侧余量。\n" + GateLimitsText(), gate.Hinge, gate.Latch);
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
            _owner = first.Owner;
            List<TxSolid> solids = FencePanelEdit.Owned<TxSolid>(_owner);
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

        internal FencePlacement(TxDocument document, TxSolid post, Action<string> status,
            Action<FencePanelEdit> edited, Action<string> log)
        {
            _document = document;
            _owner = FencePanelEdit.ResolveOwner(post);
            _movingPost = post;
            _status = status;
            _edited = edited;
            _log = log;
            FencePanelEdit.RequireModeling(_owner);
            var solids = FencePanelEdit.Owned<TxSolid>(_owner);
            var posts = ReadPosts(solids);
            var current = posts.FirstOrDefault(item => item.Key.Id == post.Id);
            if (current.Key == null) throw new InvalidOperationException("请重新拾取有效的立柱。");
            var known = FencePanelEdit.InResource(_owner, log);
            var unresolved = FencePanelEdit.UnresolvedPanelParts(solids, known);
            _topology = ReadTopology(known, posts);
            _panels = _topology.Where(panel => Touches(panel, post)).ToList();
            if (MayTouchUnresolved(unresolved, current.Value) ||
                _topology.Any(panel => MayTouch(panel, current) && !Touches(panel, post)))
                throw new InvalidOperationException("立柱附近有无法确认连接的网片，请检查后再移动。");
            _selected = new List<Panel>();
            _movingLeaves = new List<TxSolid> { post };
            _movingPosts = new List<TxSolid> { post };
            var plate = FindBaseplate(solids, current.Value);
            if (plate != null) _movingPosts.Add(plate);
            _accepted = Capture();
        }

        internal void Show(FenceParameters cornerStyle = null,
            Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> trackCorners = null)
        {
            FencePanelEdit.SetEditingScope(_owner);
            _offsetOrigin = OffsetPoint;
            _trackCorners = trackCorners;
            if (MovesGate) InitializeGateEnds(cornerStyle ?? new FenceParameters());
            else if (_movingPost == null && cornerStyle != null) InitializeCorners(_topology, cornerStyle);
            if (SnapEnabled && !MovesGate) PrepareSnaps();
            _applying = true;
            try { ShowManipulator(); }
            finally { _applying = false; }
            _status((_movingPost == null ? $"移动 {_selected.Count} 片 · 联动 {_panels.Count - _selected.Count} 片。"
                    : $"移动立柱 · 联动 {_panels.Count} 片。可沿世界 XY 平移。") +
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
        internal event Action OffsetChanged;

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
                FencePanelEdit.SetEditingScope(_owner);
                // SDK 此时可能已移动选中实体。立柱和相邻网片只能由本联动操作修改。
                if (ChangedSinceAccepted(_accepted.Where(item => !_movingLeaves.Contains(item.Key))))
                {
                    NeedsBaselineReload = true;
                    _restartRequired = true;
                    return;
                }
                using (var undo = SceneUndoScope.Begin(_document, _movingPost == null ? "移动围栏并调整相邻段" : "移动立柱并调整相邻段"))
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

        private TxVector OffsetPoint => _movingPost == null ? _selected[0].Edit.Center : _accepted[_movingPost].Translation;

        internal (double X, double Y) ReadOffset(bool fenceAxes)
        {
            var delta = Subtract(OffsetPoint, _offsetOrigin);
            if (_movingPost != null || !fenceAxes && !MovesGate) return (delta.X, delta.Y);
            var panel = _selected[0].Edit;
            var axis = Direction(panel.Hinge, panel.Latch);
            return (Dot(delta, axis), MovesGate ? 0 : Dot(delta, Left(axis)));
        }

        internal void TranslateToOffset(double x, double y, bool fenceAxes)
        {
            if (_applying || !IsVisible) throw new InvalidOperationException("请重新启动围栏移动后再输入位移。");
            if (_generation != SceneUndoScope.DocumentGeneration || !Equals(_document, TxApplication.ActiveDocument))
                throw new InvalidOperationException("工程已切换，请重新选择围栏。");
            var shift = OffsetTranslation(x, y, fenceAxes);
            if (shift.X == 0 && shift.Y == 0) return;

            var handles = _manipulator;
            _applying = true;
            try
            {
                FencePanelEdit.SetEditingScope(_owner);
                if (handles != null) CloseManipulator();
                if (ChangedSinceAccepted(_accepted))
                {
                    NeedsBaselineReload = _restartRequired = true;
                    throw new InvalidOperationException("围栏已在场景中变更，请重新选择后再移动。");
                }
                using (var undo = SceneUndoScope.Begin(_document, _movingPost == null ? "精确移动围栏并调整相邻段" : "精确移动立柱"))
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

        internal void PreviewOffset(double x, double y, bool fenceAxes, FenceViewport.EditPreview preview)
        {
            Apply(null, new TxTransformation { Translation = OffsetTranslation(x, y, fenceAxes) }, preview);
        }

        private TxVector OffsetTranslation(double x, double y, bool fenceAxes)
        {
            var current = ReadOffset(fenceAxes);
            double dx = x - current.X, dy = y - current.Y;
            if (x == Math.Round(current.X, 2) || Math.Abs(dx) < GateSettingTolerance) dx = 0;
            if (y == Math.Round(current.Y, 2) || Math.Abs(dy) < GateSettingTolerance) dy = 0;
            return _movingPost == null ? TranslationVector(_selected[0].Edit, dx, dy, fenceAxes) : new TxVector(dx, dy, 0);
        }

        private void ReportMovement()
        {
            OffsetChanged?.Invoke();
            TxVector center;
            if (_movingPost == null) center = _selected[0].Edit.Center;
            else if (!FencePanelEdit.TryPost(_movingPost, out _, out center)) center = _movingPost.AbsoluteLocation.Translation;
            int corners = _corners.Count(corner => corner.Bridge != null);
            _status((_snapNote == null ? "" : "吸附 · " + _snapNote + " · ") + MotionText() +
                (corners > 0 ? $" · 已补接 {corners} 处" : $" · 已调整 {_panels.Count - _selected.Count} 片相邻围栏") +
                (MovesGate ? "\n" + GateLimitsText() :
                    $"\n{(_movingPost == null ? "底边中心" : "柱脚中心")}  X {center.X:F2}   Y {center.Y:F2}   Z {center.Z:F2} mm") +
                (_numericOnly ? "\n可继续输入位移，视口手柄暂不可用。" : ""));
            if (_panels.Count == 0) _edited(null);
            foreach (var panel in _panels) _edited(panel.Edit);
            try { TxApplication.RefreshDisplay(); }
            catch (Exception ex) { _log?.Invoke("[围栏移动] 场景刷新失败：" + ex.Message); }
        }

        private void Apply(TxPlacementManipulator_ManipulatorMovedEventArgs args, TxTransformation requested = null,
            FenceViewport.EditPreview preview = null)
        {
            TxSolid reference = _movingLeaves[0];
            TxTransformation before = _accepted[reference];
            var observed = new TxTransformation(reference.AbsoluteLocation);
            bool hostMoved = !SamePose(observed, before);
            var changes = new List<Change>();
            var endpoints = _panels.Select(panel => new { Panel = panel, A = panel.Edit.Hinge, B = panel.Edit.Latch,
                Start = panel.Edit.Data.StartSupportId, End = panel.Edit.Data.EndSupportId,
                panel.Edit.Data.StartOrigin, panel.Edit.Data.EndOrigin }).ToList();
            var written = new HashSet<Panel>();
            var batch = new SceneCreationBatch();
            bool removed = false;
            if (preview == null) _lastMotion = new TxTransformation();
            double tolerance = requested == null ? PointTolerance : GateSettingTolerance;
            try
            {
                TxTransformation world = requested ?? (hostMoved ? Multiply(observed, before.Inverse) : NativeDelta(args));
                ValidateSelectionMotion(world);
                if (requested == null) world = SnapTranslation(world);
                else if (preview == null) { _snapRemainder = new TxVector(); _snapNote = null; }
                TxTransformation actual = Multiply(world, before);
                if (preview == null)
                {
                    if (requested != null || !hostMoved || !SamePose(actual, observed)) reference.AbsoluteLocation = actual;
                    // 以 PS 回读为准，保留操纵器的步进和吸附。
                    actual = reference.AbsoluteLocation;
                    if (requested != null && !AppliedPose(actual, Multiply(requested, before), GateSettingTolerance))
                        throw new InvalidOperationException("PS 回读的位移与输入值不一致。");
                    world = Multiply(actual, before.Inverse);
                    ValidateSelectionMotion(world);
                    _lastMotion = world;
                }
                if (SamePose(actual, before))
                {
                    if (hostMoved)
                        foreach (var part in _movingLeaves) part.AbsoluteLocation = _accepted[part];
                    return;
                }
                if (_movingPost != null) CheckPostTravel(world.Translation, preview);
                else if (MovesGate)
                {
                    CheckGateTravel(world.Translation);
                    if (preview != null) preview.Note = GateLimitsText();
                }
                var proposed = new Dictionary<string, TxVector>(StringComparer.Ordinal);
                foreach (TxSolid post in _movingPosts)
                {
                    var target = Multiply(world, _accepted[post]);
                    proposed[post.Id] = target.Translation;
                    changes.Add(new Change { Part = post, After = target });
                }

                var plans = _corners.Select(corner => PlanCorner(corner, proposed[corner.MovingPost.Id])).ToList();
                var removing = plans.Where(plan => plan.RemovesBridge).ToList();
                CheckCornerRemoval(removing);
                // 偏移不足时折点不建立，相邻网片按拉伸处理，与关闭【侧移自动补节点】一致。
                var neighbours = plans.Where(plan => !plan.Corner.GateEnd && (plan.Connect || plan.RemovesBridge))
                    .ToDictionary(plan => plan.Corner.Neighbour);
                var retiring = new HashSet<Panel>(removing.SelectMany(plan => plan.Corner.Sections).Select(s => s.Panel));
                var bridges = plans.SelectMany(plan => plan.Sections).Where(s => s.Panel != null).ToDictionary(s => s.Panel);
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
                    else if (retiring.Contains(panel)) continue;
                    else if (bridges.TryGetValue(panel, out FillSection bridge))
                    {
                        PlanCornerParts(bridge, changes);
                        fit = (bridge.Start, bridge.End);
                    }
                    else fit = FitEndpoints(panel, item.A, item.B, proposed);
                    PlanAdjustment(changes, panel.Edit, item.A, item.B, fit.Start, fit.End, bridges.ContainsKey(panel));
                    targets.Add(panel, (fit.Start, fit.End));
                }

                var newCorners = plans.Where(plan => plan.BuildsBridge).ToList();
                if (preview != null)
                {
                    DrawSupports(preview, changes, _accepted);
                    foreach (var item in targets)
                        item.Key.Edit.DrawPreview(preview, item.Value.A, item.Value.B, item.Key.Edit.Data.Height);
                    foreach (var plan in newCorners)
                    foreach (var section in plan.Sections)
                    {
                        preview.Post(new TxVector(section.Node.X, section.Node.Y, plan.Corner.Ground),
                            section == plan.Sections[0] ? plan.Corner.Axis : Direction(section.Start, section.End),
                            plan.Corner.Style, FenceViewport.EditPreview.Added);
                        preview.Panel(section.Start, section.End, plan.Corner.Style, FenceViewport.EditPreview.Added);
                    }
                    foreach (var section in removing.SelectMany(plan => plan.Corner.Sections))
                    {
                        var bridge = section.Panel.Edit;
                        preview.Face(bridge.Hinge, bridge.Latch, bridge.Data.Height, FenceViewport.EditPreview.Removed);
                        preview.Marker(section.Node, FenceViewport.EditPreview.Removed);
                    }
                    if (newCorners.Count + removing.Count > 0)
                        preview.Note = "紫色移动 · 绿色新增 · 橙红移除";
                    return;
                }
                foreach (var plan in newCorners) BuildCorner(plan, batch);
                ApplyChanges(changes, tolerance);
                foreach (var item in targets)
                    VerifyPanelEndpoints(item.Key.Edit, item.Value.A, item.Value.B);

                foreach (var item in endpoints)
                {
                    Panel panel = item.Panel;
                    if (!targets.TryGetValue(panel, out var fit)) continue;
                    written.Add(panel);
                    string start = item.Start, end = item.End;
                    FencePathNode startOrigin = null, endOrigin = null;
                    foreach (var plan in plans.Where(p => p.Corner.Neighbour == panel))
                    {
                        var corner = plan.Corner;
                        if (!corner.GateEnd)
                        {
                            string support = (plan.Post ?? corner.MovingPost).Id;
                            if (corner.AtStart) start = support;
                            else end = support;
                        }
                        if (plan.Connect) continue;
                        var offset = Subtract(proposed[corner.MovingPost.Id], corner.Origin);
                        if (Math.Abs(Dot(offset, corner.GateEnd ? corner.Axis : Left(corner.Axis))) <= PointTolerance) continue;
                        if (corner.AtStart) startOrigin = panel.Edit.LocalOrigin(corner.Origin);
                        else endOrigin = panel.Edit.LocalOrigin(corner.Origin);
                    }
                    panel.Edit.StoreEndpoints(fit.A, fit.B, start, end, startOrigin, endOrigin);
                }

                var remaining = _panels.Where(panel => !retiring.Contains(panel))
                    .Concat(newCorners.SelectMany(plan => plan.Sections).Select(s => s.Panel));
                var accepted = Capture(remaining, plans.SelectMany(plan => plan.Sections).SelectMany(s => s.Supports));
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
                if (preview != null) throw;
                _snapRemainder = new TxVector();
                _snapNote = null;
                if (removed)
                {
                    _restartRequired = true;
                    throw new InvalidOperationException("收回折点时只移除了一部分部件，请在 PS 中撤销此次移动后重新选择。", ex);
                }
                RestoreChanges(changes);
                foreach (var item in endpoints.Where(item => written.Contains(item.Panel)))
                    TryRestore(() => item.Panel.Edit.StoreEndpoints(item.A, item.B, item.Start, item.End, item.StartOrigin, item.EndOrigin));
                if (batch.Count > 0) TryRestore(() => batch.RemoveCreated(_log));
                throw;
            }
        }

        internal static double ResizePanelHeight(FencePanelEdit panel, double height, bool keepTop, Action<string> log,
            FenceViewport.EditPreview preview = null, double? clearance = null, Stack<Action> rollback = null)
        {
            if (panel.Data.IsGate) throw new InvalidOperationException("高度调整只适用于普通网片。");
            TxSolid Rail(string role) => panel.Solids.SingleOrDefault(part => FencePanelEdit.HasRole(part, role))
                ?? throw new InvalidOperationException("网片边框不完整，无法调整高度。");
            TxSolid bottom = Rail("FenceFrameBottom"), top = Rail("FenceFrameTop");
            TxSolid left = Rail("FenceFrameLeft"), right = Rail("FenceFrameRight");
            TxSolid mesh = panel.Solids.SingleOrDefault(part => FencePanelEdit.HasRole(part, "FenceMesh"));
            if (panel.Solids.Count != (mesh == null ? 4 : 5))
                throw new InvalidOperationException("网片包含无法识别的部件，无法调整高度。");

            var before = panel.ReadSceneBaseline();
            var originals = panel.Solids.ToDictionary(part => part, part => new TxTransformation(part.AbsoluteLocation));
            double frame = 2 * (originals[left].Translation.Z - originals[bottom].Translation.Z);
            double innerHeight = before.Height - 2 * frame, targetInner = height - 2 * frame;
            if (!FenceDesign.IsFinite(frame) || !FenceDesign.IsFinite(innerHeight) || frame <= 0 || innerHeight <= 1)
                throw new InvalidOperationException("网片当前的边框尺寸无效，无法调整高度。");
            if (!FenceDesign.IsFinite(targetInner) || targetInner <= 1)
                throw new InvalidOperationException($"网片高度须大于 {2 * frame + 1:F2} mm，以保留上下边框及其中间的空间。");

            double difference = height - before.Height;
            var parts = FencePanelEdit.Owned<TxSolid>(panel.Owner);
            var posts = ReadPosts(parts);
            var support = ReadTopology(new[] { panel }, posts).Single();
            double moveBottom = keepTop ? -difference : 0;
            if (clearance.HasValue)
            {
                var bases = posts.Where(p => Touches(support, p.Key)).Select(p => p.Value.Z).ToList();
                if (bases.Count == 0 || bases.Max() - bases.Min() > PointTolerance)
                    throw new InvalidOperationException("网片需要可识别且同标高的支撑柱才能调整离地间隙。");
                moveBottom = bases[0] + clearance.Value - before.Start.Z;
            }
            double moveTop = moveBottom + difference;
            if (Math.Abs(moveBottom) <= GateSettingTolerance && Math.Abs(moveTop) <= GateSettingTolerance) return before.Height;
            double ratio = targetInner / innerHeight;
            var up = new TxVector(0, 0, 1);
            var changes = new List<Change>();
            void Add(TxSolid part, double shift, TxVector scale = null)
            {
                var target = new TxTransformation(originals[part]);
                var point = target.Translation;
                target.Translation = new TxVector(point.X, point.Y, point.Z + shift);
                changes.Add(new Change { Part = part, After = target, Scale = scale });
            }
            if (moveBottom != 0) Add(bottom, moveBottom);
            if (moveTop != 0) Add(top, moveTop);
            foreach (TxSolid part in new[] { left, right, mesh }.Where(part => part != null))
                Add(part, part == mesh ? (moveBottom + moveTop) / 2 : moveBottom,
                    difference == 0 ? null : AxisScale(originals[part], up, ratio) ??
                    throw new InvalidOperationException("网片部件的几何轴与高度方向不一致：" + part.Name));

            var postHeights = new List<(TxSolid Part, double Base, double Top)>();
            if (moveTop != 0)
            {
                var known = FencePanelEdit.InResource(panel, log);
                var neighbours = ReadTopology(known.Where(item => !ReferenceEquals(item, panel)), posts);
                var unresolved = FencePanelEdit.UnresolvedPanelParts(parts, known);
                foreach (var post in posts.Where(item => Touches(support, item.Key)))
                {
                    if (MayTouchUnresolved(unresolved, post.Value))
                    {
                        log?.Invoke("[围栏编辑] 立柱附近有未识别的网片，已保留柱高：" + post.Key.Name);
                        continue;
                    }
                    double adjacentTop = neighbours.Where(item => MayTouch(item, post))
                        .Select(item => PanelTop(item.Edit)).DefaultIfEmpty(double.NegativeInfinity).Max();
                    var bounds = ReadSolidBounds(post.Key);
                    double oldPanelTop = before.Start.Z + before.Height;
                    double margin = Math.Max(0, bounds.Upper.Z - Math.Max(oldPanelTop, adjacentTop));
                    double targetTop = Math.Max(Math.Max(oldPanelTop + moveTop, adjacentTop) + margin, bounds.Lower.Z + 1);
                    if (moveTop < 0) targetTop = Math.Min(targetTop, bounds.Upper.Z);
                    if (Math.Abs(targetTop - bounds.Upper.Z) <= GateSettingTolerance) continue;
                    originals.Add(post.Key, new TxTransformation(post.Key.AbsoluteLocation));
                    changes.Add(PlanPostHeight(post.Key, originals[post.Key], bounds.Lower.Z, bounds.Upper.Z, targetTop));
                    postHeights.Add((post.Key, bounds.Lower.Z, targetTop));
                }
            }
            string startId = panel.Data.StartSupportId, endId = panel.Data.EndSupportId;
            var originA = panel.Data.StartOrigin;
            var originB = panel.Data.EndOrigin;
            var expectedStart = new TxVector(before.Start.X, before.Start.Y, before.Start.Z + moveBottom);
            var expectedEnd = new TxVector(before.End.X, before.End.Y, before.End.Z + moveBottom);
            if (preview != null)
            {
                DrawSupports(preview, changes, originals);
                panel.DrawPreview(preview, expectedStart, expectedEnd, height);
                return height;
            }
            bool writing = false;
            SceneUndoScope.EnsureActiveDocument();
            try
            {
                ApplyChanges(changes, GateSettingTolerance);
                var after = panel.ReadSceneBaseline();
                if (Math.Abs(after.Height - height) > GateSettingTolerance ||
                    !Near(after.Start, expectedStart, GateSettingTolerance) || !Near(after.End, expectedEnd, GateSettingTolerance))
                    throw new InvalidOperationException("PS 回读的网片高度或标高与目标不一致。");
                double innerBottom = after.Start.Z + frame, innerTop = after.Start.Z + after.Height - frame;
                foreach (var part in new[] { left, right, mesh }.Where(part => part != null))
                    VerifyVerticalBounds(part, innerBottom, innerTop);
                foreach (var post in postHeights) VerifyVerticalBounds(post.Part, post.Base, post.Top);
                writing = true;
                panel.Data.Height = after.Height;
                panel.StoreEndpoints(after.Start, after.End, support.StartPost?.Id ?? startId, support.EndPost?.Id ?? endId);
                rollback?.Push(() =>
                {
                    FencePanelEdit.SetEditingScope(panel.Owner);
                    RestoreChanges(changes, originals, log);
                    panel.Data.Height = before.Height;
                    panel.StoreEndpoints(before.Start, before.End, startId, endId, originA, originB);
                });
                return after.Height;
            }
            catch
            {
                SceneUndoScope.EnsureActiveDocument();
                RestoreChanges(changes, originals, log);
                if (writing)
                {
                    panel.Data.Height = before.Height;
                    TryRestore(() => panel.StoreEndpoints(before.Start, before.End, startId, endId, originA, originB), log);
                }
                throw;
            }
        }

        internal static void ResizeGate(TxDocument document, FencePanelEdit gate, double clearWidth, Action<string> log,
            FenceViewport.EditPreview preview = null)
        {
            using (var placement = new FencePlacement(document, gate, false, null, null, log))
                placement.AdjustGate(clearWidth, 0, preview);
        }

        internal static void MoveGateAlongFence(TxDocument document, FencePanelEdit gate, double distance, Action<string> log,
            FenceViewport.EditPreview preview = null, FenceParameters defaults = null,
            Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> track = null)
        {
            using (var placement = new FencePlacement(document, gate, false, null, null, log))
            {
                placement._trackCorners = track;
                placement.InitializeGateEnds(defaults ?? new FenceParameters());
                placement.Apply(null, new TxTransformation { Translation = TranslationVector(gate, distance, 0, true) }, preview);
            }
        }

        /// <summary>键盘微调：按给定世界位移整体平移所选网片，并联动相邻网片与共用立柱。</summary>
        internal static void MoveBy(TxDocument document, IReadOnlyList<FencePanelEdit> selected, TxVector shift, Action<string> log,
            FenceParameters cornerStyle = null, Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> trackCorners = null,
            FenceViewport.EditPreview preview = null)
        {
            var placements = ForSelection(document, selected, log);
            if (cornerStyle != null && placements.Count == 1)
            {
                using (var placement = placements[0])
                {
                    if (preview == null) FencePanelEdit.SetEditingScope(placement._owner);
                    placement._trackCorners = trackCorners;
                    placement.InitializeCorners(placement._topology, cornerStyle);
                    placement.Apply(null, new TxTransformation { Translation = shift }, preview);
                }
                return;
            }
            var batches = placements.Select(placement => placement.Prepare(placement._selected
                .Select(panel => new Target { Panel = panel, Start = Sum(panel.Edit.Hinge, shift), End = Sum(panel.Edit.Latch, shift) })
                .ToList())).ToList();
            if (preview == null) ApplyBatch(batches);
            else DrawBatches(preview, batches);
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

        /// <summary>显示相对移动起点的累计位移，以及最近一次接受的转角。</summary>
        private string MotionText()
        {
            TxVector delta = Subtract(OffsetPoint, _offsetOrigin);
            string distance = $"世界累计 ΔX {delta.X:+0.00;-0.00;0}   ΔY {delta.Y:+0.00;-0.00;0} mm";
            if (_movingPost != null) return distance;
            TxVector origin = _lastMotion.Transform(new TxVector(0, 0, 0));
            TxVector axis = Subtract(_lastMotion.Transform(new TxVector(1000, 0, 0)), origin);
            double angle = Math.Atan2(axis.Y, axis.X) * 180 / Math.PI;
            return $"{distance}   转角 {angle:+0.0;-0.0;0}°";
        }

        private void AdjustGate(double width, double distance, FenceViewport.EditPreview preview)
        {
            Panel gate = _selected[0];
            if (!gate.Edit.Data.IsGate) throw new InvalidOperationException("请先选取安全门。");
            if (!FenceDesign.IsFinite(width) || width <= 0 || !FenceDesign.IsFinite(distance))
                throw new InvalidOperationException("请输入有效的门宽或位移。");
            double widthChange = width - gate.Edit.GateWidth;
            if (Math.Abs(widthChange) < 1e-5 && Math.Abs(distance) < 1e-5) return;
            if (gate.Edit.IsDoubleGate)
            {
                FenceDoubleGate.CheckWidth(width, gate.Edit.Data.JambWidth, gate.Edit.Data.Kind);
                if (gate.StartPost == null || gate.EndPost == null)
                    throw new InvalidOperationException("组合门缺少两侧支撑立柱，请重新拾取完整门组。");
            }
            if (gate.StartPost != null && gate.StartPost.Id == gate.EndPost?.Id)
                throw new InvalidOperationException("无法区分门两侧的支撑立柱。");

            TxVector oldStart = gate.Edit.Hinge, oldEnd = gate.Edit.Latch;
            TxVector axis = Direction(oldStart, oldEnd);
            var limits = GateLimits();
            if (width < limits.MinWidth - GateSettingTolerance || width > limits.MaxWidth + GateSettingTolerance)
                throw new Constraint("目标门宽超出两侧余量。\n" + GateLimitsText(), oldStart, oldEnd);
            CheckGateTravel(Scaled(axis, distance));
            double startShift = distance - (limits.FixedStart ? 0 : limits.FixedEnd ? widthChange : widthChange / 2);
            double endShift = startShift + widthChange;
            if (preview != null)
            {
                preview.Note = GateLimitsText();
                if (limits.FixedStart) preview.Marker(oldStart, FenceViewport.EditPreview.Fixed);
                if (limits.FixedEnd) preview.Marker(oldEnd, FenceViewport.EditPreview.Fixed);
            }
            TxVector start = FenceDoubleGate.Along(oldStart, axis, startShift);
            TxVector end = FenceDoubleGate.Along(oldEnd, axis, endShift);
            var batches = new List<Batch> { Prepare(new[] { new Target { Panel = gate, Start = start, End = end } }) };
            if (preview == null) ApplyBatch(batches);
            else DrawBatches(preview, batches);
        }

        private static void DrawSupports(FenceViewport.EditPreview preview, IEnumerable<Change> changes,
            IReadOnlyDictionary<TxSolid, TxTransformation> originals)
        {
            foreach (var change in changes.Where(change => FencePanelEdit.HasRole(change.Part, "FencePost") ||
                FencePanelEdit.HasRole(change.Part, "FenceBaseplate")))
            {
                var (low, high) = ReadSolidBounds(change.Part);
                preview.Support(originals[change.Part], change.After, low, high, change.Scale);
            }
        }

        private static void VerifyPanelEndpoints(FencePanelEdit panel, TxVector start, TxVector end)
        {
            var actual = panel.ReadSceneBaseline();
            if (!Near(actual.Start, start) || !Near(actual.End, end))
                throw new InvalidOperationException("PS 回读的网片或门端点偏离设置目标。");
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

        private void RestoreChanges(List<Change> changes) => RestoreChanges(changes, _accepted, _log);

        private static void RestoreChanges(List<Change> changes, IReadOnlyDictionary<TxSolid, TxTransformation> originals, Action<string> log)
        {
            foreach (Change change in changes.AsEnumerable().Reverse())
                if (change.AppliedScale) TryRestore(() => change.Part.Scale(new TxScaleData(new TxVector(
                    1 / change.Scale.X, 1 / change.Scale.Y, 1 / change.Scale.Z))), log);
            foreach (var original in originals)
                TryRestore(() => { if (!SamePose(original.Key.AbsoluteLocation, original.Value)) original.Key.AbsoluteLocation = original.Value; }, log);
        }

        private void TryRestore(Action restore) => TryRestore(restore, _log);

        private static void TryRestore(Action restore, Action<string> log)
        {
            try { restore(); }
            catch (Exception ex) { log?.Invoke("[围栏编辑] ERR 恢复未完成，可使用 PS 撤销。" + ex.Message); }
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
                throw new Constraint($"{DescribeWidthPanel(panel.Edit)} 的两个支撑点将重合。", start, end);
            TxVector along = Direction(a, b);
            double aGap = panel.StartPost == null ? 0 : FencePanelEdit.Length(start, OriginalPost(panel.StartPost));
            double bGap = panel.EndPost == null ? 0 : FencePanelEdit.Length(end, OriginalPost(panel.EndPost));
            if (aGap + bGap >= FencePanelEdit.Length(a, b))
                throw new Constraint($"{DescribeWidthPanel(panel.Edit)} 的两个支撑点间距不足以保留立柱间隙。", start, end);
            return (new TxVector(a.X + along.X * aGap, a.Y + along.Y * aGap, start.Z),
                    new TxVector(b.X - along.X * bGap, b.Y - along.Y * bGap, end.Z));
        }

        private TxVector OriginalPost(TxSolid post) => _accepted.TryGetValue(post, out TxTransformation pose)
            ? pose.Translation : post.AbsoluteLocation.Translation;

        private void PlanAdjustment(List<Change> changes, FencePanelEdit edit, TxVector oldA, TxVector oldB, TxVector newA, TxVector newB,
            bool allowReverse = false)
        {
            try { AddAdjusted(changes, edit, oldA, oldB, newA, newB, allowReverse); }
            catch (InvalidOperationException ex)
            {
                throw new Constraint($"{DescribeWidthPanel(edit)}：{ex.Message}", oldA, oldB);
            }
        }

        private void AddAdjusted(List<Change> changes, FencePanelEdit edit, TxVector oldA, TxVector oldB, TxVector newA, TxVector newB,
            bool allowReverse = false)
        {
            TxVector oldAlong = Direction(oldA, oldB), along = Direction(newA, newB);
            if (!allowReverse && Dot(oldAlong, along) <= 0) throw new InvalidOperationException("移动会使相邻围栏两端交叉。");
            if (edit.IsDoubleGate)
            {
                var oldSpan = new FenceDoubleGate.Span(oldA, oldB, edit.Data.JambWidth);
                var span = new FenceDoubleGate.Span(newA, newB, edit.Data.JambWidth);
                FenceDoubleGate.CheckWidth(span.ClearWidth, edit.Data.JambWidth, edit.Data.Kind);
                foreach (var part in edit.Solids.Where(solid => FencePanelEdit.HasRole(solid, FenceDoubleGate.Frame)))
                {
                    bool track = FencePanelEdit.HasRole(part, FenceDoubleGate.Track);
                    bool atEnd = FencePanelEdit.HasRole(part, FenceDoubleGate.RightJamb) ||
                        FencePanelEdit.HasRole(part, FenceDoubleGate.RightBracket);
                    double shift = (span.Width - oldSpan.Width) * (track ? FenceDoubleGate.TrackFactor(edit.Data.Kind) : atEnd ? 1 : 0);
                    double ratio = track || FencePanelEdit.HasRole(part, FenceDoubleGate.Header) ? span.Width / oldSpan.Width : 1;
                    AddChange(changes, part, oldA, oldAlong, newA, along, shift, ratio);
                }
                for (int i = 0; i < FenceDoubleGate.LeafCount(edit.Data.Kind); i++)
                {
                    var from = oldSpan.Pose(edit.Data.Kind, i, edit.CurrentAngle);
                    var to = span.Pose(edit.Data.Kind, i, edit.CurrentAngle);
                    AddSpanChanges(changes, edit, FenceDoubleGate.Prefix(i), edit.Data.JambWidth,
                        from.Start, from.Axis, from.Width, to.Start, to.Axis, to.Width);
                }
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
                    var rotation = FencePanelEdit.Rotation(new TxVector(), edit.Data.HingeRight ? -edit.CurrentAngle : edit.CurrentAngle);
                    oldAlong = rotation.Transform(oldAlong);
                    along = rotation.Transform(along);
                    if (edit.Data.HingeRight)
                    {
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
                else if (role.StartsWith("Roller", StringComparison.Ordinal))
                    shift = Dot(Subtract(_accepted[part].Translation, oldA), oldAlong) * (width / oldWidth - 1);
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
                Scale = Math.Abs(ratio - 1) < 1e-7 ? null : AxisScale(previous, oldAlong, ratio) ??
                    throw new InvalidOperationException("相邻网片的几何轴与宽度方向不一致，无法安全调整。") });
        }

        private static TxVector AxisScale(TxTransformation shape, TxVector direction, double ratio)
        {
            var local = shape.Inverse;
            var axis = Subtract(local.Transform(direction), local.Transform(new TxVector(0, 0, 0)));
            if (Math.Abs(axis.X) > 0.999) return new TxVector(ratio, 1, 1);
            if (Math.Abs(axis.Y) > 0.999) return new TxVector(1, ratio, 1);
            if (Math.Abs(axis.Z) > 0.999) return new TxVector(1, 1, ratio);
            return null;
        }

        private static double SupportInset(TxVector point, TxVector edge, TxVector outward)
        {
            var delta = Subtract(point, edge);
            double along = Dot(delta, outward);
            return Math.Abs(Dot(delta, Left(outward))) <= 0.5 && along >= -PointTolerance && along <= MaxSupportInset
                ? along : double.NaN;
        }

        private static bool SupportAtElevation(TxVector point, TxVector edge) =>
            point.Z - edge.Z <= PointTolerance && point.Z - edge.Z >= -1050;

        private static TxSolid FindPost(IEnumerable<KeyValuePair<TxSolid, TxVector>> posts, TxVector edge, TxVector other, string recordedId)
        {
            TxVector outward = Direction(other, edge);
            var matches = posts.Select(post => new { Post = post, Along = SupportInset(post.Value, edge, outward) })
                .Where(row => !double.IsNaN(row.Along))
                .OrderBy(row => row.Along).ToList();
            // 改高后的底边可能超出按标高自动匹配的范围，保留水平位置吻合的已记录立柱。
            var recorded = matches.FirstOrDefault(row => row.Post.Key.Id == recordedId && !SupportAtElevation(row.Post.Value, edge));
            if (recorded != null) return recorded.Post.Key;
            matches.RemoveAll(row => !SupportAtElevation(row.Post.Value, edge));
            if (matches.Count == 0) return null;
            var nearest = matches.TakeWhile(row => row.Along - matches[0].Along <= PointTolerance).ToList();
            return nearest.Count == 1 ? nearest[0].Post.Key :
                nearest.FirstOrDefault(row => row.Post.Key.Id == recordedId)?.Post.Key;
        }

        internal static bool MayTouch(Panel panel, KeyValuePair<TxSolid, TxVector> post)
        {
            bool Possible(TxSolid matched, TxVector edge, TxVector other, string id) =>
                (id == post.Key.Id || matched == null && SupportAtElevation(post.Value, edge)) &&
                !double.IsNaN(SupportInset(post.Value, edge, Direction(other, edge)));

            return Touches(panel, post.Key) ||
                Possible(panel.StartPost, panel.Edit.Hinge, panel.Edit.Latch, panel.Edit.Data.StartSupportId) ||
                Possible(panel.EndPost, panel.Edit.Latch, panel.Edit.Hinge, panel.Edit.Data.EndSupportId);
        }

        internal static bool MayTouchUnresolved(IEnumerable<TxSolid> parts, TxVector point)
        {
            foreach (var part in parts)
            {
                try
                {
                    var (low, high) = ReadSolidBounds(part);
                    if (point.X >= low.X - MaxSupportInset && point.X <= high.X + MaxSupportInset &&
                        point.Y >= low.Y - MaxSupportInset && point.Y <= high.Y + MaxSupportInset) return true;
                }
                catch { return true; }
            }
            return false;
        }

        internal static List<KeyValuePair<TxSolid, TxVector>> ReadPosts(IEnumerable<TxSolid> solids)
        {
            var parts = solids as IReadOnlyList<TxSolid> ?? solids.ToList();
            var posts = new List<KeyValuePair<TxSolid, TxVector>>();
            foreach (TxSolid solid in parts.Where(item => FencePanelEdit.HasRole(item, "FencePost")))
                if (FencePanelEdit.TryPost(solid, out _, out TxVector ground, parts))
                    posts.Add(new KeyValuePair<TxSolid, TxVector>(solid, ground));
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
            var matches = solids.Where(plate => FencePanelEdit.HasRole(plate, "FenceBaseplate") &&
                IsBaseplateAt(plate, ground)).Take(2).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        internal static bool IsBaseplateAt(TxSolid plate, TxVector ground)
        {
            TxVector point = plate.AbsoluteLocation.Translation;
            return FencePanelEdit.Length(point, ground) <= PointTolerance &&
                ground.Z - point.Z >= -PointTolerance && ground.Z - point.Z <= 50.05;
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
                    if (row.Contains(candidate) ||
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

        private void ValidateSelectionMotion(TxTransformation pose)
        {
            if (_movingPost == null)
            {
                ValidateMotion(pose, _selected[0].Edit);
                return;
            }
            TxVector shift = pose.Translation;
            if (!FenceDesign.IsFinite(shift.X) || !FenceDesign.IsFinite(shift.Y) ||
                !SamePose(pose, new TxTransformation { Translation = new TxVector(shift.X, shift.Y, 0) }))
                throw new InvalidOperationException("立柱移动请使用世界 X 或 Y 轴平移。");
        }

        private static void ValidateMotion(TxTransformation pose, FencePanelEdit panel)
        {
            RequireHorizontal(pose);
            if (!panel.Data.IsGate) return;
            TxVector shift = pose.Translation, along = Direction(panel.Hinge, panel.Latch);
            var rotated = Subtract(pose.Transform(along), shift);
            if (Math.Abs(Dot(shift, Left(along))) > PointTolerance || !SamePosition(along, rotated))
                throw new InvalidOperationException("请沿围栏方向左右平移安全门。");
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
