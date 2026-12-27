using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal enum GateKind { Double, Sliding, Triple, Folding, SlideLeft, SlideRight }

    internal sealed class FenceDoubleGate
    {
        internal const string Frame = "FenceGateFrame";
        internal const string Header = Frame + "Header";
        internal const string LeftJamb = Frame + "Left";
        internal const string RightJamb = Frame + "Right";
        internal const string Track = Frame + "Track";
        internal const string LeftBracket = Frame + "BracketA";
        internal const string RightBracket = Frame + "BracketB";
        internal const string LeftLeaf = "FenceGateLeafA";
        internal const string RightLeaf = "FenceGateLeafB";
        private readonly GateKind _kind;
        internal static readonly string[] Names = { "双开门", "双向移门", "三开门（2+1）", "四扇折叠门", "单向移门·左开", "单向移门·右开" };
        internal static bool SingleSlide(GateKind kind) => kind == GateKind.SlideLeft || kind == GateKind.SlideRight;
        internal static bool Slides(GateKind kind) => kind == GateKind.Sliding || SingleSlide(kind);
        internal static double TrackFactor(GateKind kind) => kind == GateKind.SlideLeft ? -1 : kind == GateKind.SlideRight ? 0 : -0.5;
        internal static int LeafCount(GateKind kind) => SingleSlide(kind) ? 1 : kind == GateKind.Folding ? 4 : kind == GateKind.Triple ? 3 : 2;
        internal static int PartCount(GateKind kind) => 3 + 8 * LeafCount(kind) + (Slides(kind) ? 3 : 0);
        internal static string Prefix(int index) => "FenceGateLeaf" + (char)('A' + index);
        internal static GateKind DetectKind(IEnumerable<TxSolid> parts)
        {
            if (parts.Any(p => FencePanelEdit.HasRole(p, Track + "Left"))) return GateKind.SlideLeft;
            if (parts.Any(p => FencePanelEdit.HasRole(p, Track + "Right"))) return GateKind.SlideRight;
            if (parts.Any(p => FencePanelEdit.HasRole(p, Prefix(3)))) return GateKind.Folding;
            if (parts.Any(p => FencePanelEdit.HasRole(p, Prefix(2)))) return GateKind.Triple;
            return parts.Any(p => FencePanelEdit.HasRole(p, LeftLeaf + "Roller")) ? GateKind.Sliding : GateKind.Double;
        }
        internal const double HingeGap = 4;
        private const double MeetingGap = 12;
        private const double Tolerance = FencePlacement.PointTolerance;
        private static readonly TxVector Up = new TxVector(0, 0, 1);

        internal static bool HasCompleteGeometry(IReadOnlyCollection<TxSolid> parts)
        {
            if (parts == null) return false;
            var kind = DetectKind(parts);
            if (parts.Count != PartCount(kind)) return false;
            bool Has(string role, int count = 1) => parts.Count(part => FencePanelEdit.HasRole(part, role)) == count;
            if (Slides(kind) && (!Has(Track) || !Has(LeftBracket) || !Has(RightBracket))) return false;
            if (!Has(Header) || !Has(LeftJamb) || !Has(RightJamb)) return false;
            foreach (string leaf in Enumerable.Range(0, LeafCount(kind)).Select(Prefix))
            {
                if (!new[] { "FrameBottom", "FrameTop", "FrameLeft", "FrameRight", "Mesh", "Handle" }
                    .All(role => Has(leaf + role)) || !Has(leaf + (Slides(kind) ? "Roller" : "Hinge"), 2)) return false;
            }
            return true;
        }

        internal sealed class Span
        {
            internal readonly TxVector Start, End, Axis;
            internal readonly double Width, ClearWidth, Jamb;
            internal readonly TxVector LeftHinge, RightHinge;

            internal Span(TxVector start, TxVector end, double jamb)
            {
                Start = start;
                End = end;
                Width = FencePanelEdit.Length(start, end);
                Axis = new TxVector((end.X - start.X) / Width, (end.Y - start.Y) / Width, 0);
                ClearWidth = Width - 2 * jamb;
                Jamb = jamb;
                LeftHinge = Along(start, Axis, jamb + HingeGap);
                RightHinge = Along(end, Axis, -jamb - HingeGap);
            }

            internal double TrackOffset => 2 * Jamb + MeetingGap;
            internal TxVector TrackStart(double height, GateKind kind) =>
                Elevated(Along(Along(Start, Axis, Width * TrackFactor(kind)), Normal(Axis), TrackOffset), height - Jamb);

            // A、B 从两侧向内，C、D 分别接在 A、B 的自由端。
            internal (TxVector Start, TxVector Axis, double Width) Leaf(GateKind kind, int index, bool open) =>
                Pose(kind, index, open ? 90 : 0);

            // 平移用 0..90 表示行程，折叠副扇相对围栏反向转动。
            internal (TxVector Start, TxVector Axis, double Width) Pose(GateKind kind, int index, double degrees)
            {
                int count = LeafCount(kind);
                double width = (ClearWidth - 2 * HingeGap - (count - 1) * MeetingGap) / count;
                bool right = index % 2 == 1 || kind == GateKind.SlideRight;
                var start = right ? RightHinge : LeftHinge;
                var inward = right ? Along(new TxVector(), Axis, -1) : Axis;
                var normal = Normal(Axis);
                if (Slides(kind))
                {
                    // 移门与围栏错层，开门后两扇完全让出门洞。
                    start = Along(start, normal, TrackOffset);
                    start = Along(start, inward, -(width + Jamb + HingeGap) * degrees / 90);
                    return (start, inward, width);
                }
                double angle = degrees * Math.PI / 180, cos = Math.Cos(angle), sin = Math.Sin(angle);
                TxVector AxisAt(double y) => new TxVector(inward.X * cos + normal.X * y, inward.Y * cos + normal.Y * y, 0);
                var primary = AxisAt(sin);
                if (index < 2) return (start, primary, width);
                var fold = Along(Along(start, primary, width), inward, MeetingGap + 2 * Jamb * sin * sin);
                return (fold, AxisAt(-sin), width);
            }
        }

        private readonly List<FencePanelEdit> _source;
        private readonly List<TxSolid> _interior;
        private readonly TxSolid _startPost, _endPost;
        private readonly FenceParameters _style;
        private readonly Span _interval;
        private readonly double _frameSize, _ground;

        internal int PanelCount => _source.Count;
        internal double MaxClearWidth => _interval.ClearWidth;
        internal double MinClearWidth => MinimumClearWidth(_frameSize, _kind);
        internal IEnumerable<ITxObject> ReplacedObjects => _source.SelectMany(panel => panel.Solids).Concat(_interior);
        private TxComponent Owner => _source[0].Owner;

        internal FenceDoubleGate(IEnumerable<ITxObject> picked, Action<string> log, GateKind kind = GateKind.Double)
        {
            _kind = kind;
            _source = picked.Select(FencePanelEdit.Resolve).GroupBy(Identity).Select(group => group.First()).ToList();
            if (_source.Count < 1 || _source.Any(panel => panel.Data.IsGate && _source.Count != 1 || panel.Owner.Id != Owner.Id))
                throw new InvalidOperationException("请在当前工程的同一围栏资源内，选取一片或多片普通网片。");
            FencePanelEdit first = _source[0];
            if (first.Data.IsOpen) throw new InvalidOperationException("请先关门，再更换门型。");
            _frameSize = first.IsDoubleGate ? first.Data.JambWidth : ReadFrame(first);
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
            CheckWidth(_interval.ClearWidth, _frameSize, kind);
            _ground = posts.First(post => post.Key.Id == _startPost.Id).Value.Z;
            if (Math.Abs(posts.First(post => post.Key.Id == _endPost.Id).Value.Z - _ground) > Tolerance)
                throw new InvalidOperationException("门框两侧的支撑立柱须处于同一地面标高。");
            _style = FenceDesign.ReadSource(Owner) == null ? new FenceParameters() : FenceDesign.Load(Owner).Parameters.Copy();
            _style.MeshFrameWidth = _style.MeshFrameThickness = _frameSize;
            _style.MeshHeight = first.Data.Height;
            _style.GroundClearance = _interval.Start.Z - _ground;
            if (_style.MeshHeight <= 3 * _frameSize + HingeGap + 1) throw new InvalidOperationException("选取网片的高度不足以安装门框。");
            _style.FrameColor = ReadColor(first, "FenceFrameBottom", _style.FrameColor, log);
            _style.MeshColor = ReadColor(first, "FenceMesh", _style.MeshColor, log);
            if (first.Data.IsGate)
            {
                if (first.Data.FrameArgb != 0) _style.FrameColor = Color.FromArgb(first.Data.FrameArgb);
                if (first.Data.MeshArgb != 0) _style.MeshColor = Color.FromArgb(first.Data.MeshArgb);
            }
        }

        private (Span Door, double Remaining, double PostGap) PlanSpan(double clearWidth)
        {
            if (Math.Abs(clearWidth - MaxClearWidth) <= Tolerance) clearWidth = MaxClearWidth;
            CheckWidth(clearWidth, _frameSize, _kind);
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
            if (Slides(_kind))
                preview.Box(span.TrackStart(_style.MeshHeight, _kind), axis, span.Width * 2, frame, frame, color);
            var leaf = _style.Copy();
            leaf.MeshHeight -= frame + HingeGap;
            for (int i = 0; i < LeafCount(_kind); i++)
            {
                var pose = span.Leaf(_kind, i, false);
                preview.Panel(pose.Start, Along(pose.Start, pose.Axis, pose.Width), leaf, color);
            }
            if (remaining <= 0) return;
            preview.Box(Along(Ground(span.Start), axis, -postGap - frame / 2), axis, frame, frame, height + frame);
            preview.Box(Along(Ground(span.End), axis, postGap - frame / 2), axis, frame, frame, height + frame);
            FencePlacement.PreviewFill(_interval.Start, Along(span.Start, axis, -2 * postGap), _style, preview);
            FencePlacement.PreviewFill(Along(span.End, axis, 2 * postGap), _interval.End, _style, preview);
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
                    FencePlacement.BuildFill(Owner, _interval.Start, Along(span.Start, span.Axis, -2 * postGap), _style, _startPost, start, batch, replacements, log);
                    FencePlacement.BuildFill(Owner, Along(span.End, span.Axis, 2 * postGap), _interval.End, _style, end, _endPost, batch, replacements, log);
                }

                var solids = new List<TxSolid>();
                void RecordGate(TxSolid solid) { Record(solid); solids.Add(solid); }
                BuildFrame(span, RecordGate, log);
                for (int i = 0; i < LeafCount(_kind); i++) BuildLeaf(span, i, RecordGate, log);
                if (solids.Count != PartCount(_kind)) throw new InvalidOperationException("门体几何未完整生成。");
                var group = Group("DoubleGate", solids, batch, replacements, log);
                gate = FencePanelEdit.Register(Owner, group, solids, span.Start, span.End,
                    new FencePanelData { IsGate = true, Kind = _kind,
                        Id = _source.Count == 1 && _source[0].Data.IsGate ? _source[0].Data.Id : Guid.NewGuid(),
                        OpenAngle = Math.Min(_source[0].Data.OpenAngle, LeafCount(_kind) > 2 ? 90 : 180), JambWidth = _frameSize, Height = _style.MeshHeight,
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
            if (Slides(_kind))
            {
                AddBox(Track + (_kind == GateKind.SlideLeft ? "Left" : _kind == GateKind.SlideRight ? "Right" : ""), Elevated(span.TrackStart(_style.MeshHeight, _kind), frame / 2), span.Axis, Normal(span.Axis),
                    frame, frame, span.Width * 2, record, log);
                foreach (bool atEnd in new[] { false, true })
                {
                    var edge = Along(span.Start, span.Axis, atEnd ? span.Width - frame / 2 : frame / 2);
                    var mount = Elevated(Along(edge, Normal(span.Axis), frame / 2), _style.MeshHeight - frame / 2);
                    AddBox(atEnd ? RightBracket : LeftBracket, mount, Normal(span.Axis), span.Axis,
                        frame, frame, span.TrackOffset - frame, record, log);
                }
            }
        }

        private void BuildLeaf(Span span, int index, Action<TxSolid> record, Action<string> log)
        {
            string prefix = Prefix(index);
            var (start, axis, width) = span.Leaf(_kind, index, false);
            var style = _style.Copy();
            style.MeshHeight -= _frameSize + HingeGap;
            var result = new BuildResult();
            FenceGeometryBuilder.BuildPanelGeometry(Owner, start, axis, Normal(axis), width, style, result, log, true, prefix, record);
            double fitting = Math.Min(28, _frameSize / 2);
            if (Slides(_kind))
            {
                foreach (double fraction in new[] { 0.15, 0.85 })
                    AddBox(prefix + "Roller", Elevated(Along(start, axis, width * fraction), style.MeshHeight),
                        Up, axis, fitting, fitting, fitting, record, log);
            }
            else
            {
                foreach (double h in new[] { 0.23, 0.72 })
                    AddBox(prefix + "Hinge", Elevated(start, style.MeshHeight * h), Up, axis, fitting + 2 * HingeGap, fitting, fitting * 2, record, log);
            }
            AddBox(prefix + "Handle", Elevated(Along(start, axis, width - _frameSize * 0.55), style.MeshHeight * 0.52),
                Up, axis, fitting, _frameSize + 2 * fitting, fitting * 3, record, log);
        }

        private TxSolid BuildSupport(TxVector edge, TxVector axis, Action<TxSolid> record, Action<string> log)
        {
            var ground = new TxVector(edge.X, edge.Y, _ground);
            var post = AddBox("FencePost", ground, Up, axis, _frameSize, _frameSize, edge.Z - _ground + _style.MeshHeight, record, log);
            FencePanelEdit.RegisterPost(post, _ground);
            return post;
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
            if (solid == null) throw new InvalidOperationException("无法创建组合门部件：" + name);
            record(solid);
            AppearanceHelper.TrySetColor(solid, _style.FrameColor, log);
            return solid;
        }

        internal static double MinimumClearWidth(double frameSize, GateKind kind) =>
            LeafCount(kind) * (2 * frameSize + 2) + 2 * HingeGap + (LeafCount(kind) - 1) * MeetingGap;

        internal static void CheckWidth(double clearWidth, double frameSize, GateKind kind)
        {
            double minimum = MinimumClearWidth(frameSize, kind);
            if (!FenceDesign.IsFinite(clearWidth) || clearWidth < minimum - 1e-6)
                throw new InvalidOperationException($"门净宽至少需要 {minimum:F2} mm，才能容纳{LeafCount(kind)}片门扇及间隙。");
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
            catch (Exception ex) { log?.Invoke("[组合门] 无法读取源网片颜色：" + ex.Message); return fallback; }
        }
    }
}
