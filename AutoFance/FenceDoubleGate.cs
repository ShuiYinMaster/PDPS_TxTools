using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed class FenceDoubleGate
    {
        internal const string Frame = "FenceGateFrame";
        internal const string Header = Frame + "Header";
        internal const string LeftJamb = Frame + "Left";
        internal const string RightJamb = Frame + "Right";
        internal const string LeftLeaf = "FenceGateLeafA";
        internal const string RightLeaf = "FenceGateLeafB";
        internal const int PartCount = 19;
        internal const double HingeGap = 4;
        private const double MeetingGap = 12;
        private const double Tolerance = FencePlacement.PointTolerance;
        private static readonly TxVector Up = new TxVector(0, 0, 1);

        internal static bool HasCompleteGeometry(IReadOnlyCollection<TxSolid> parts)
        {
            if (parts == null || parts.Count != PartCount) return false;
            bool Has(string role, int count = 1) => parts.Count(part => FencePanelEdit.HasRole(part, role)) == count;
            if (!Has(Header) || !Has(LeftJamb) || !Has(RightJamb)) return false;
            foreach (string leaf in new[] { LeftLeaf, RightLeaf })
            {
                if (!new[] { "FrameBottom", "FrameTop", "FrameLeft", "FrameRight", "Mesh", "Handle" }
                    .All(role => Has(leaf + role)) || !Has(leaf + "Hinge", 2)) return false;
            }
            return true;
        }

        internal sealed class Span
        {
            internal readonly TxVector Start, End, Axis;
            internal readonly double Width, ClearWidth, LeafWidth;
            internal readonly TxVector LeftHinge, RightHinge;

            internal Span(TxVector start, TxVector end, double jamb)
            {
                Start = start;
                End = end;
                Width = FencePanelEdit.Length(start, end);
                Axis = new TxVector((end.X - start.X) / Width, (end.Y - start.Y) / Width, 0);
                ClearWidth = Width - 2 * jamb;
                LeafWidth = (ClearWidth - 2 * HingeGap - MeetingGap) / 2;
                LeftHinge = Along(start, Axis, jamb + HingeGap);
                RightHinge = Along(end, Axis, -jamb - HingeGap);
            }

            internal TxVector LeafAxis(bool right, bool open) => open ? Normal(Axis) : right ? Along(new TxVector(), Axis, -1) : Axis;
        }

        private readonly List<FencePanelEdit> _source;
        private readonly List<TxSolid> _interior;
        private readonly TxSolid _startPost, _endPost;
        private readonly FenceParameters _style;
        private readonly Span _interval;
        private readonly double _frameSize, _ground;

        internal int PanelCount => _source.Count;
        internal double MaxClearWidth => _interval.ClearWidth;
        internal double MinClearWidth => 2 * (2 * _frameSize + 2 + HingeGap) + MeetingGap;
        internal IEnumerable<ITxObject> ReplacedObjects => _source.SelectMany(panel => panel.Solids).Concat(_interior);
        private TxComponent Owner => _source[0].Owner;

        internal FenceDoubleGate(IEnumerable<ITxObject> picked, Action<string> log)
        {
            _source = picked.Select(FencePanelEdit.Resolve).GroupBy(Identity).Select(group => group.First()).ToList();
            if (_source.Count < 2 || _source.Any(panel => panel.Data.IsGate || panel.Owner.Id != Owner.Id))
                throw new InvalidOperationException("请在当前工程的同一围栏资源内，选取至少两片普通网片。");
            FencePanelEdit first = _source[0];
            _frameSize = ReadFrame(first);
            var axis = new Span(first.Hinge, first.Latch, _frameSize).Axis;
            var origin = first.Hinge;
            var parts = FencePanelEdit.Owned<TxSolid>(Owner);
            var posts = FencePlacement.ReadPosts(parts);
            var selectedIds = new HashSet<string>(_source.Select(Identity));
            var topology = FencePlacement.ReadTopology(_source.Concat(FencePanelEdit.InResource(first, log)
                .Where(panel => !selectedIds.Contains(Identity(panel)))), posts);
            var ordered = topology.Take(_source.Count).Select(panel =>
            {
                TxVector a = panel.Edit.Hinge, b = panel.Edit.Latch;
                if (new[] { a, b }.Any(p => Math.Abs(p.Z - origin.Z) > Tolerance || Math.Abs(Project(p, origin, Normal(axis))) > Tolerance) ||
                    Math.Abs(panel.Edit.Data.Height - first.Data.Height) > Tolerance)
                    throw new InvalidOperationException("请选择同一条直线、同一高度的连续网片。");
                return Project(a, origin, axis) < Project(b, origin, axis)
                    ? (A: a, B: b, Left: panel.StartPost, Right: panel.EndPost)
                    : (A: b, B: a, Left: panel.EndPost, Right: panel.StartPost);
            }).OrderBy(part => Project(part.A, origin, axis)).ToList();

            _startPost = ordered[0].Left;
            _endPost = ordered.Last().Right;
            _interior = new List<TxSolid>();
            for (int i = 0; i < ordered.Count; i++)
            {
                var part = ordered[i];
                if (part.Left == null || part.Right == null || part.Left.Id == part.Right.Id)
                    throw new InvalidOperationException("所选网片缺少可识别的两侧立柱。");
                if (i == 0) continue;
                var previous = ordered[i - 1];
                if (previous.Right.Id != part.Left.Id || Project(part.A, previous.B, axis) < -Tolerance)
                    throw new InvalidOperationException("所选网片之间有缺段或重叠，请沿同一排连续选取。");
                if (topology.Skip(_source.Count).Any(panel => panel.StartPost?.Id == part.Left.Id || panel.EndPost?.Id == part.Left.Id))
                    throw new InvalidOperationException("选取区段内部有支撑其他围栏的共用立柱。");
                _interior.Add(part.Left);
                var ground = posts.First(post => post.Key.Id == part.Left.Id).Value;
                var plate = FencePlacement.FindBaseplate(parts, ground);
                if (plate != null) _interior.Add(plate);
            }

            _interval = new Span(ordered[0].A, ordered.Last().B, _frameSize);
            CheckWidth(_interval.ClearWidth, _frameSize);
            _ground = posts.First(post => post.Key.Id == _startPost.Id).Value.Z;
            if (Math.Abs(posts.First(post => post.Key.Id == _endPost.Id).Value.Z - _ground) > Tolerance)
                throw new InvalidOperationException("门框两侧的支撑立柱须处于同一地面标高。");
            _style = new FenceParameters { MeshFrameWidth = _frameSize, MeshFrameThickness = _frameSize, MeshHeight = first.Data.Height };
            if (_style.MeshHeight <= 3 * _frameSize + HingeGap + 1) throw new InvalidOperationException("选取网片的高度不足以安装门框。");
            _style.FrameColor = ReadColor(first, "FenceFrameBottom", _style.FrameColor, log);
            _style.MeshColor = ReadColor(first, "FenceMesh", _style.MeshColor, log);
        }

        private (Span Door, double Remaining, double PostGap) PlanSpan(double clearWidth)
        {
            if (Math.Abs(clearWidth - MaxClearWidth) <= Tolerance) clearWidth = MaxClearWidth;
            CheckWidth(clearWidth, _frameSize);
            double remaining = (MaxClearWidth - clearWidth) / 2;
            double postGap = _frameSize / 2 + 5;
            if (remaining < 0 || remaining > 0 && remaining - 2 * postGap <= 2 * _frameSize + 1)
                throw new InvalidOperationException($"请使用全跨净宽 {MaxClearWidth:F2} mm，或减小净宽，为两侧补片和立柱留出空间。");
            return (new Span(Along(_interval.Start, _interval.Axis, remaining), Along(_interval.End, _interval.Axis, -remaining), _frameSize),
                remaining, postGap);
        }

        internal void Preview(double clearWidth, bool markRed, FenceViewport.EditPreview preview)
        {
            var (span, remaining, postGap) = PlanSpan(clearWidth);
            var axis = span.Axis;
            var color = markRed ? new TxColor(242, 68, 80) : null;
            double frame = _frameSize;
            double height = span.Start.Z - _ground + _style.MeshHeight - frame;
            TxVector Ground(TxVector edge) => new TxVector(edge.X, edge.Y, _ground);
            preview.Box(Ground(span.Start), axis, frame, frame, height, color);
            preview.Box(Along(Ground(span.End), axis, -frame), axis, frame, frame, height, color);
            preview.Box(Elevated(span.Start, _style.MeshHeight - frame), axis, span.Width, frame, frame, color);
            var leaf = _style.Copy();
            leaf.MeshHeight -= frame + HingeGap;
            preview.Panel(span.LeftHinge, Along(span.LeftHinge, axis, span.LeafWidth), leaf, color);
            preview.Panel(span.RightHinge, Along(span.RightHinge, axis, -span.LeafWidth), leaf, color);
            if (remaining <= 0) return;
            preview.Box(Along(Ground(span.Start), axis, -postGap - frame / 2), axis, frame, frame, height + frame);
            preview.Box(Along(Ground(span.End), axis, postGap - frame / 2), axis, frame, frame, height + frame);
            preview.Panel(_interval.Start, Along(span.Start, axis, -2 * postGap), _style);
            preview.Panel(Along(span.End, axis, 2 * postGap), _interval.End, _style);
        }

        internal FencePanelEdit Convert(double clearWidth, bool markRed, Action<string> log, out List<ITxObject> created)
        {
            var (span, remaining, postGap) = PlanSpan(clearWidth);

            var originals = ReplacedObjects.ToList();
            if (originals.Any(part => !part.CanBeDeleted)) throw new InvalidOperationException("选取区段有锁定的网片或立柱。");
            FencePanelEdit.SetEditingScope(Owner);
            var postGroups = _interior.Count == 0 ? new List<TxGroup>() : FencePanelEdit.Owned<TxGroup>(Owner)
                .Where(group => FencePanelEdit.HasRole(group, "Post_") && _interior.Any(solid => FencePanelEdit.GroupContains(group, solid))).ToList();

            var batch = new SceneCreationBatch();
            var replacements = new List<ITxObject>();
            created = replacements;
            void Record(TxSolid solid) { batch.Add(solid); replacements.Add(solid); }
            FencePanelEdit gate;
            try
            {
                TxSolid start = _startPost, end = _endPost;
                if (remaining > 0)
                {
                    start = BuildSupport(Along(span.Start, span.Axis, -postGap), span.Axis, Record, log);
                    end = BuildSupport(Along(span.End, span.Axis, postGap), span.Axis, Record, log);
                    BuildFiller(_interval.Start, Along(span.Start, span.Axis, -2 * postGap), _startPost, start, span.Axis, Record, batch, replacements, log);
                    BuildFiller(Along(span.End, span.Axis, 2 * postGap), _interval.End, end, _endPost, span.Axis, Record, batch, replacements, log);
                }

                var solids = new List<TxSolid>();
                void RecordGate(TxSolid solid) { Record(solid); solids.Add(solid); }
                BuildFrame(span, RecordGate, log);
                BuildLeaf(span, false, RecordGate, log);
                BuildLeaf(span, true, RecordGate, log);
                if (solids.Count != PartCount) throw new InvalidOperationException("双开门几何未完整生成。");
                var group = Group("DoubleGate", solids, batch, replacements, log);
                gate = FencePanelEdit.Register(Owner, group, solids, span.Start, span.End,
                    new FencePanelData { IsGate = true, JambWidth = _frameSize, Height = _style.MeshHeight,
                        FrameArgb = _style.FrameColor.ToArgb(), MeshArgb = _style.MeshColor.ToArgb(),
                        StartSupportId = start.Id, EndSupportId = end.Id });
                if (markRed) gate.SetGateRed(true, log);
            }
            catch
            {
                batch.RemoveCreated(log);
                throw;
            }

            int removed = 0;
            try
            {
                foreach (var panel in _source)
                {
                    SceneUndoScope.EnsureActiveDocument();
                    foreach (var solid in panel.Solids) { solid.Delete(); removed++; }
                    FencePanelEdit.RemoveEmptyGroup(panel.Group, log);
                }
                foreach (var solid in _interior)
                {
                    SceneUndoScope.EnsureActiveDocument();
                    solid.Delete();
                    removed++;
                }
                foreach (var group in postGroups) FencePanelEdit.RemoveEmptyGroup(group, log);
            }
            catch (Exception ex)
            {
                if (removed == 0) batch.RemoveCreated(log);
                throw new InvalidOperationException(removed == 0 ? "原区段无法替换。" : "原区段只移除了一部分，请在 PS 中撤销本次转换。", ex);
            }
            return gate;
        }

        private void BuildFrame(Span span, Action<TxSolid> record, Action<string> log)
        {
            double frame = _frameSize;
            double height = span.Start.Z - _ground + _style.MeshHeight - frame;
            var left = new TxVector(span.Start.X, span.Start.Y, _ground);
            var right = new TxVector(span.End.X, span.End.Y, _ground);
            AddBox(LeftJamb, Along(left, span.Axis, frame / 2), Up, span.Axis, frame, frame, height, record, log);
            AddBox(RightJamb, Along(right, span.Axis, -frame / 2), Up, span.Axis, frame, frame, height, record, log);
            AddBox(Header, Elevated(span.Start, _style.MeshHeight - frame / 2), span.Axis, Normal(span.Axis), frame, frame, span.Width, record, log);
        }

        private void BuildLeaf(Span span, bool right, Action<TxSolid> record, Action<string> log)
        {
            string prefix = right ? RightLeaf : LeftLeaf;
            var start = right ? span.RightHinge : span.LeftHinge;
            var axis = span.LeafAxis(right, false);
            var style = _style.Copy();
            style.MeshHeight -= _frameSize + HingeGap;
            var result = new BuildResult();
            FenceGeometryBuilder.BuildPanelGeometry(Owner, start, axis, Normal(axis), span.LeafWidth, style, result, log, true, prefix, record);
            double fitting = Math.Min(28, _frameSize / 2);
            foreach (double h in new[] { 0.23, 0.72 })
                AddBox(prefix + "Hinge", Elevated(start, style.MeshHeight * h), Up, axis, fitting + 2 * HingeGap, fitting, fitting * 2, record, log);
            AddBox(prefix + "Handle", Elevated(Along(start, axis, span.LeafWidth - _frameSize * 0.55), style.MeshHeight * 0.52),
                Up, axis, fitting, _frameSize + 2 * fitting, fitting * 3, record, log);
        }

        private TxSolid BuildSupport(TxVector edge, TxVector axis, Action<TxSolid> record, Action<string> log)
        {
            var ground = new TxVector(edge.X, edge.Y, _ground);
            var post = AddBox("FencePost", ground, Up, axis, _frameSize, _frameSize, edge.Z - _ground + _style.MeshHeight, record, log);
            FencePanelEdit.RegisterPost(post, _ground);
            return post;
        }

        private void BuildFiller(TxVector a, TxVector b, TxSolid startPost, TxSolid endPost, TxVector axis, Action<TxSolid> record,
            SceneCreationBatch batch, List<ITxObject> replacements, Action<string> log)
        {
            var result = new BuildResult();
            FenceGeometryBuilder.BuildPanelGeometry(Owner, a, axis, Normal(axis), FencePanelEdit.Length(a, b), _style, result, log, true, registered: record);
            if (result.CreatedSolids.Count != 5) throw new InvalidOperationException("门侧围栏补片未完整生成。");
            var group = Group("Panel_0_0", result.CreatedSolids, batch, replacements, log);
            FencePanelEdit.Register(Owner, group, result.CreatedSolids, a, b,
                new FencePanelData { Height = _style.MeshHeight, StartSupportId = startPost.Id, EndSupportId = endPost.Id });
        }

        private TxGroup Group(string name, List<TxSolid> solids, SceneCreationBatch batch, List<ITxObject> replacements, Action<string> log)
        {
            var names = new HashSet<string>(FencePanelEdit.Owned<TxGroup>(Owner).Select(group => group.Name), StringComparer.OrdinalIgnoreCase);
            string candidate = name;
            for (int i = 2; names.Contains(candidate); i++) candidate = name + "_" + i;
            var group = FenceGeometryBuilder.TryCreateGroup(Owner, candidate, solids, log) as TxGroup;
            if (group != null) { batch.AddNewContainer(group); replacements.Add(group); }
            return group;
        }

        private TxSolid AddBox(string name, TxVector position, TxVector axis, TxVector x, double width, double depth, double length,
            Action<TxSolid> record, Action<string> log)
        {
            var solid = FenceGeometryBuilder.CreateBoxCore(Owner, name, position, axis, width, depth, length, log, x);
            if (solid == null) throw new InvalidOperationException("无法创建双开门部件：" + name);
            record(solid);
            AppearanceHelper.TrySetColor(solid, _style.FrameColor, log);
            return solid;
        }

        internal static double MinimumClearWidth(double frameSize) => 2 * (2 * frameSize + 2 + HingeGap) + MeetingGap;

        internal static void CheckWidth(double clearWidth, double frameSize)
        {
            double minimum = MinimumClearWidth(frameSize);
            if (!FenceDesign.IsFinite(clearWidth) || clearWidth < minimum - 1e-6)
                throw new InvalidOperationException($"门净宽至少需要 {minimum:F2} mm，才能容纳两片门扇及间隙。");
        }

        internal static TxVector Along(TxVector point, TxVector axis, double length) => new TxVector(point.X + axis.X * length, point.Y + axis.Y * length, point.Z);
        private static TxVector Elevated(TxVector point, double height) => new TxVector(point.X, point.Y, point.Z + height);
        private static TxVector Normal(TxVector along) => new TxVector(-along.Y, along.X, 0);
        private static double Project(TxVector point, TxVector origin, TxVector axis) => (point.X - origin.X) * axis.X + (point.Y - origin.Y) * axis.Y;
        private static string Identity(FencePanelEdit panel) => panel.Solids.First(solid =>
            FencePanelEdit.HasRole(solid, "FenceFrameBottom") || FencePanelEdit.HasRole(solid, Header)).Id;

        private static double ReadFrame(FencePanelEdit panel)
        {
            double z = panel.Solids.Single(solid => FencePanelEdit.HasRole(solid, "FenceFrameBottom")).AbsoluteLocation.Translation.Z;
            double frame = 2 * (z - panel.Hinge.Z);
            if (!FenceDesign.IsFinite(frame) || frame <= 0) throw new InvalidOperationException("无法读取网片的边框尺寸。");
            return frame;
        }

        private static Color ReadColor(FencePanelEdit panel, string role, Color fallback, Action<string> log)
        {
            try
            {
                var solid = panel.Solids.FirstOrDefault(item => FencePanelEdit.HasRole(item, role));
                if (solid == null) return fallback;
                var color = solid.Color;
                return Color.FromArgb(color.Red, color.Green, color.Blue);
            }
            catch (Exception ex) { log?.Invoke("[双开门] 无法读取源网片颜色：" + ex.Message); return fallback; }
        }
    }
}
