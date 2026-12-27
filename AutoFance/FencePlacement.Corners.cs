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
        private sealed class FillSection
        {
            internal Panel Panel;
            internal TxSolid Post, Plate;
            internal TxGroup Group;
            internal TxVector Node, Start, End;
            internal IEnumerable<TxSolid> Supports => new[] { Post, Plate }.Where(p => p != null);
        }

        private sealed class Corner
        {
            internal List<FillSection> Sections = new List<FillSection>();
            internal Panel Neighbour;
            internal Panel Bridge => Sections.LastOrDefault()?.Panel;
            internal TxSolid Post => Sections.FirstOrDefault()?.Post;
            internal TxSolid FixedPost, MovingPost;
            internal bool AtStart, GateEnd;
            internal TxVector Origin, Axis;
            internal double FixedGap, MovingGap, Ground;
            internal FenceParameters Style;
        }

        private sealed class CornerPlan
        {
            internal Corner Corner;
            internal bool Connect;
            internal TxVector Node, Near, Far, BridgeStart, BridgeEnd;
            internal TxSolid Post => Sections.FirstOrDefault()?.Post;
            internal readonly List<ITxObject> Created = new List<ITxObject>();
            internal List<FillSection> Sections = new List<FillSection>();
            internal bool RemovesBridge => Corner.Bridge != null && Sections.Count != Corner.Sections.Count;
            internal bool BuildsBridge => Connect && Sections.Count != Corner.Sections.Count;
        }

        private readonly List<Corner> _corners = new List<Corner>();
        private bool _restartRequired;

        private List<FillSection> ReadSections(Panel last, IReadOnlyList<Panel> topology,
            List<TxSolid> parts, List<TxGroup> groups)
        {
            var data = last.Edit.Data;
            var panels = data.FillRun.HasValue
                ? topology.Where(p => p.Edit.Data.FillRun == data.FillRun).OrderBy(p => p.Edit.Data.FillIndex).ToList()
                : new List<Panel> { last };
            if (panels.LastOrDefault() != last || data.FillRun.HasValue && panels.Count != data.FillCount)
                throw new InvalidOperationException("自动补片已拆分或缺失，请检查连接。");
            var sections = new List<FillSection>();
            for (int i = 0; i < panels.Count; i++)
            {
                var panel = panels[i];
                var post = panel.StartPost;
                var record = panel.Edit.Data;
                if (post == null || panel.EndPost == null || record.IsGate || record.CornerNeighbourId != data.CornerNeighbourId ||
                    record.FillIndex != i || record.FillCount != data.FillCount ||
                    record.StartSupportId != post.Id || record.EndSupportId != panel.EndPost.Id ||
                    !FencePanelEdit.TryPost(post, out _, out TxVector ground) ||
                    i > 0 && (Id(panels[i - 1].EndPost) != post.Id || topology.Count(p => Touches(p, post)) != 2))
                    throw new InvalidOperationException("自动补片立柱已改动或连接其他支路，无法自动调整。");
                sections.Add(new FillSection { Panel = panel, Post = post, Node = ground, Plate = FindBaseplate(parts, ground),
                    Group = groups.FirstOrDefault(g => FencePanelEdit.HasRole(g, "Post_AutoCorner_") && FencePanelEdit.GroupContains(g, post)) });
            }
            return sections;
        }

        private void IncludeSections()
        {
            foreach (var section in _corners.SelectMany(c => c.Sections))
                if (!_panels.Contains(section.Panel)) _panels.Add(section.Panel);
            _accepted = Capture();
        }

        private void InitializeCorners(IReadOnlyList<Panel> topology, FenceParameters defaults)
        {
            if (_selected.Any(panel => panel.Edit.Data.IsGate || panel.Edit.Data.CornerNeighbourId.HasValue)) return;
            var owner = _selected[0].Edit.Owner;
            try { if (FenceDesign.ReadSource(owner) != null) defaults = FenceDesign.Load(owner).Parameters; }
            catch (Exception ex) { _log?.Invoke("[围栏补节点] 无法载入原资源参数，沿用当前参数：" + ex.Message); }
            var parts = FencePanelEdit.Owned<TxSolid>(owner);
            var groups = FencePanelEdit.Owned<TxGroup>(owner);
            var affected = _panels.Where(panel => !panel.IsSelected && !panel.Edit.Data.IsGate && panel.StartMoves != panel.EndMoves).ToList();

            foreach (Panel connection in affected)
            {
                TxSolid moving = connection.StartMoves ? connection.StartPost : connection.EndPost;
                if (moving == null || affected.Count(other => Id(other.StartMoves ? other.StartPost : other.EndPost) == moving.Id) > 1)
                    continue;

                Panel bridge = null, neighbour = connection;
                var sections = new List<FillSection>();
                TxSolid anchor = moving;
                if (connection.Edit.Data.CornerNeighbourId.HasValue)
                {
                    // 自动接片始终由新增折点指向被移动的原立柱。
                    if (connection.StartMoves || connection.StartPost == null) continue;
                    bridge = connection;
                    sections = ReadSections(bridge, topology, parts, groups);
                    anchor = sections[0].Post;
                    var connected = topology.Where(panel => panel != sections[0].Panel && Touches(panel, anchor)).Take(2).ToList();
                    if (connected.Count != 1 || connected[0].IsSelected || connected[0].Edit.Data.IsGate) continue;
                    neighbour = connected[0];
                    if (neighbour.Edit.Data.Id != connection.Edit.Data.CornerNeighbourId) continue;
                }

                bool atStart = Id(neighbour.StartPost) == anchor.Id;
                TxSolid fixedPost = atStart ? neighbour.EndPost : neighbour.StartPost;
                if ((!atStart && Id(neighbour.EndPost) != anchor.Id) || fixedPost == null || Id(fixedPost) == anchor.Id ||
                    _movingPosts.Any(post => post.Id == fixedPost.Id)) continue;
                if (!FencePanelEdit.TryPost(anchor, out _, out TxVector origin) ||
                    !FencePanelEdit.TryPost(fixedPost, out _, out TxVector fixedGround) ||
                    Math.Abs(fixedGround.Z - origin.Z) > PointTolerance || FencePanelEdit.Length(fixedGround, origin) < 1) continue;

                var axis = Direction(fixedGround, origin);
                TxVector near = atStart ? neighbour.Edit.Hinge : neighbour.Edit.Latch;
                TxVector far = atStart ? neighbour.Edit.Latch : neighbour.Edit.Hinge;
                if (Dot(Direction(far, near), axis) < 0.99999) continue;
                double movingGap = FencePanelEdit.Length(near, origin);
                // 方向键每次都会重建移动会话，沿用上次尚未达到补片宽度时的参考线。
                var saved = neighbour.Edit.MoveOrigin(atStart);
                if (bridge == null && saved != null && FencePanelEdit.Length(fixedGround, saved) > PointTolerance &&
                    Dot(Direction(fixedGround, saved), axis) > 0)
                {
                    axis = Direction(fixedGround, saved);
                    origin = saved;
                }
                var movingPlate = FencePanelEdit.TryPost(moving, out _, out TxVector movingGround) ? FindBaseplate(_movingPosts, movingGround) : null;
                var style = ReadPanelStyle(neighbour.Edit, fixedPost, movingPlate, origin.Z, defaults, _log);
                var corner = new Corner { Neighbour = neighbour, Sections = sections, AtStart = atStart, Origin = origin, Axis = axis,
                    MovingPost = moving, FixedPost = fixedPost, FixedGap = FencePanelEdit.Length(far, fixedGround),
                    MovingGap = movingGap, Ground = origin.Z, Style = style };
                _corners.Add(corner);
            }
            // 一片网片的两个端点分属不同分支时，保留现有联动。
            var shared = new HashSet<Panel>(_corners.GroupBy(corner => corner.Neighbour)
                .Where(group => group.Count() > 1).Select(group => group.Key));
            _corners.RemoveAll(corner => shared.Contains(corner.Neighbour));
            _panels.AddRange(_corners.Select(corner => corner.Neighbour).Where(panel => !_panels.Contains(panel)).ToList());
            IncludeSections();
        }

        private static string Id(TxSolid part) => part?.Id;
        internal static bool Touches(Panel panel, TxSolid post) => Id(panel.StartPost) == post.Id || Id(panel.EndPost) == post.Id;

        private static FenceParameters ReadPanelStyle(FencePanelEdit panel, TxSolid sourcePost, TxSolid plate, double ground,
            FenceParameters defaults, Action<string> log)
        {
            var style = defaults.Copy();
            var bottom = panel.Solids.First(s => FencePanelEdit.HasRole(s, "FenceFrameBottom"));
            var left = panel.Solids.First(s => FencePanelEdit.HasRole(s, "FenceFrameLeft"));
            var mesh = panel.Solids.FirstOrDefault(s => FencePanelEdit.HasRole(s, "FenceMesh"));
            double frame = 2 * (left.AbsoluteLocation.Translation.Z - bottom.AbsoluteLocation.Translation.Z);
            if (!FenceDesign.IsFinite(frame) || frame <= 0) throw new InvalidOperationException("无法读取连接网片的边框尺寸。");
            style.MeshFrameWidth = style.MeshFrameThickness = frame;
            style.MeshHeight = panel.Data.Height;
            style.GroundClearance = panel.Hinge.Z - ground;
            style.BaseplateMode = plate != null ? BaseplateMode.WithBaseplate : BaseplateMode.None;
            style.PostColor = PartColor(sourcePost, style.PostColor, log);
            style.FrameColor = PartColor(bottom, style.FrameColor, log);
            style.MeshColor = PartColor(mesh, style.MeshColor, log);
            style.BaseplateColor = PartColor(plate, style.BaseplateColor, log);
            if (mesh != null)
            {
                double thickness = Math.Abs(2 * Dot(Subtract(mesh.AbsoluteLocation.Translation, panel.Center), Left(Direction(panel.Hinge, panel.Latch))));
                if (thickness > 0.01 && thickness <= 20) style.MeshThickness = thickness;
            }
            return style;
        }

        private static Color PartColor(TxSolid solid, Color fallback, Action<string> log)
        {
            if (solid == null) return fallback;
            try
            {
                var color = solid.Color;
                return color == null ? fallback : Color.FromArgb(color.Red, color.Green, color.Blue);
            }
            catch (Exception ex) { log?.Invoke("[围栏编辑] 无法读取颜色：" + ex.Message); return fallback; }
        }

        // 门向内移动时，在空端原柱位补柱。已生成的接片随门伸缩，反向越过原位时收回。
        private void InitializeGateEnds(FenceParameters defaults)
        {
            var gate = _selected[0];
            var edit = gate.Edit;
            var parts = FencePanelEdit.Owned<TxSolid>(_owner);
            var groups = FencePanelEdit.Owned<TxGroup>(_owner);
            var unresolved = FencePanelEdit.UnresolvedPanelParts(parts, _topology.Select(p => p.Edit).ToList());
            var style = defaults.Copy();
            try { style = ResourceStyle(_owner, defaults).Copy(); }
            catch (Exception ex) { _log?.Invoke("[门端补片] 无法读取原参数，沿用当前参数：" + ex.Message); }
            style.MeshHeight = edit.Data.Height;
            if (edit.IsDoubleGate) style.MeshFrameWidth = style.MeshFrameThickness = edit.Data.JambWidth;
            if (edit.Data.FrameArgb != 0) style.FrameColor = Color.FromArgb(edit.Data.FrameArgb);
            if (edit.Data.MeshArgb != 0) style.MeshColor = Color.FromArgb(edit.Data.MeshArgb);
            foreach (bool first in new[] { true, false })
            {
                var post = first ? gate.StartPost : gate.EndPost;
                if (post == null || !FencePanelEdit.TryPost(post, out _, out TxVector ground)) continue;
                if (MayTouchUnresolved(unresolved, ground))
                    throw new Constraint("门边立柱附近有无法识别的围栏部件，请先检查连接。", ground);
                var support = new KeyValuePair<TxSolid, TxVector>(post, ground);
                var adjacent = _topology.Where(p => p != gate && MayTouch(p, support)).ToList();
                if (adjacent.Any(p => !Touches(p, post)))
                    throw new Constraint("门边立柱的支撑关系不明确，请检查相邻网片。", ground);
                if (adjacent.Count > 1) continue;
                var bridge = adjacent.SingleOrDefault();
                var edge = first ? edit.Hinge : edit.Latch;
                var axis = Direction(edge, first ? edit.Latch : edit.Hinge);
                var saved = edit.MoveOrigin(first);
                var origin = saved != null && Math.Abs(Dot(Subtract(ground, saved), Left(axis))) < PointTolerance
                    ? saved : ground;
                TxSolid anchor = null;
                var sections = new List<FillSection>();
                if (bridge != null)
                {
                    if (bridge.Edit.Data.CornerNeighbourId != edit.Data.Id || bridge.Edit.Data.IsGate ||
                        Id(bridge.EndPost) != post.Id || bridge.Edit.Data.GateFillPostId == null) continue;
                    sections = ReadSections(bridge, _topology, parts, groups);
                    anchor = sections[0].Post;
                    origin = sections[0].Node;
                    if (bridge.Edit.Data.GateFillPostId != anchor.Id || Dot(Direction(origin, ground), axis) < 0.99999 ||
                        _topology.Any(p => p != sections[0].Panel && Touches(p, anchor))) continue;
                }
                var plate = FindBaseplate(parts, ground);
                var local = style.Copy();
                local.GroundClearance = edge.Z - ground.Z;
                local.BaseplateMode = plate == null ? BaseplateMode.None : BaseplateMode.WithBaseplate;
                local.PostColor = PartColor(post, local.PostColor, _log);
                local.BaseplateColor = PartColor(plate, local.BaseplateColor, _log);
                _corners.Add(new Corner { GateEnd = true, Sections = sections, AtStart = first, Neighbour = gate, MovingPost = post,
                    MovingGap = FencePanelEdit.Length(edge, ground), Axis = axis, Origin = origin, Ground = ground.Z,
                    Style = local });
            }
            IncludeSections();
        }

        private static CornerPlan PlanGateEnd(Corner c, TxVector moved)
        {
            var plan = new CornerPlan { Corner = c, Node = c.Origin };
            double inset = c.Style.PostWidth / 2 + c.Style.PostGap;
            double gap = Math.Max(c.MovingGap, inset);
            double distance = Dot(Subtract(moved, c.Origin), c.Axis);
            if (distance + 1e-6 < inset + gap + FenceLayoutPlanner.MinimumDrawnPanelWidth(c.Style)) return plan;
            double z = c.Ground + c.Style.GroundClearance;
            plan.Connect = true;
            plan.BridgeStart = FenceDoubleGate.Along(new TxVector(c.Origin.X, c.Origin.Y, z), c.Axis, inset);
            plan.BridgeEnd = FenceDoubleGate.Along(new TxVector(moved.X, moved.Y, z), c.Axis, -gap);
            return plan;
        }

        internal static (int Count, double Width) SplitFill(double length, FenceParameters style)
        {
            double gap = style.PostWidth + 2 * style.PostGap;
            double min = FenceLayoutPlanner.MinimumDrawnPanelWidth(style);
            double nominal = style.MeshNominalWidth;
            if (!FenceDesign.IsFinite(nominal) || nominal < min || length + 1e-6 < min)
                throw new InvalidOperationException("请检查标称网片宽度和补片间距。");
            int count = checked((int)Math.Ceiling((length + gap - 1e-6) / (nominal + gap)));
            double width = (length - (count - 1) * gap) / count;
            if (width + 1e-6 < min) throw new InvalidOperationException("补片分段后净宽不足，请调整标称宽度或立柱间距。");
            return (count, width);
        }

        private static CornerPlan PlanCorner(Corner c, TxVector moved)
        {
            var plan = c.GateEnd ? PlanGateEnd(c, moved) : PlanSide(c, moved, c.FixedPost.AbsoluteLocation.Translation);
            if (!plan.Connect) return plan;
            var spans = FillSpans(plan.BridgeStart, plan.BridgeEnd, c.Style).ToList();
            for (int i = 0; i < spans.Count; i++)
            {
                var old = spans.Count == c.Sections.Count ? c.Sections[i] : null;
                plan.Sections.Add(new FillSection { Start = spans[i].Start, End = spans[i].End,
                    Node = i == 0 ? plan.Node : spans[i - 1].NextPost,
                    Panel = old?.Panel, Post = old?.Post, Plate = old?.Plate, Group = old?.Group });
            }
            return plan;
        }

        private static CornerPlan PlanSide(Corner c, TxVector moved, TxVector fixedPoint)
        {
            TxVector node = FenceDoubleGate.Along(c.Origin, c.Axis, Dot(Subtract(moved, c.Origin), c.Axis));
            double transverse = FencePanelEdit.Length(node, moved);
            double newPostGap = c.Style.PostWidth / 2 + c.Style.PostGap;
            double jointGap = Math.Max(c.MovingGap, c.Style.PostThickness / 2 + c.Style.PostGap);
            double minPanel = FenceLayoutPlanner.MinimumDrawnPanelWidth(c.Style);
            double minimum = newPostGap + jointGap + minPanel;
            bool connect = transverse + 1e-6 >= minimum;
            // 小步拖动先联动原片，持续以初始轴投影，跨过阈值后在任一侧补接。
            TxVector shared = connect ? node : moved;
            TxVector delta = Subtract(shared, fixedPoint);
            double nearGap = connect ? Math.Max(newPostGap, c.MovingGap) : c.MovingGap;
            if (Dot(delta, c.Axis) <= 0 || FencePanelEdit.Length(shared, fixedPoint) - c.FixedGap - nearGap < minPanel)
                throw new InvalidOperationException("移动后相邻段太短，无法保留网片和折点立柱。");

            double z = c.Ground + c.Style.GroundClearance;
            TxVector AtPanelHeight(TxVector point) => new TxVector(point.X, point.Y, z);
            TxVector along = connect ? c.Axis : Direction(fixedPoint, shared);
            var plan = new CornerPlan { Corner = c, Connect = connect, Node = node,
                Far = FenceDoubleGate.Along(AtPanelHeight(fixedPoint), along, c.FixedGap),
                Near = FenceDoubleGate.Along(AtPanelHeight(shared), along, -nearGap) };
            if (connect)
            {
                TxVector across = Direction(node, moved);
                plan.BridgeStart = FenceDoubleGate.Along(AtPanelHeight(node), across, newPostGap);
                plan.BridgeEnd = FenceDoubleGate.Along(AtPanelHeight(moved), across, -jointGap);
            }
            return plan;
        }

        private void BuildCorner(CornerPlan plan, SceneCreationBatch batch)
        {
            var corner = plan.Corner;
            var owner = corner.Neighbour.Edit.Owner;
            var style = corner.Style;
            void Record(TxSolid part) { batch.Add(part); plan.Created.Add(part); }
            TxGroup Group(string name, List<TxSolid> members)
            {
                var result = FenceGeometryBuilder.TryCreateGroup(owner, name, members, _log) as TxGroup;
                if (result != null) { batch.AddNewContainer(result); plan.Created.Add(result); }
                return result;
            }

            var axis = Direction(plan.BridgeStart, plan.BridgeEnd);
            foreach (var section in plan.Sections)
            {
                var posts = new BuildResult();
                try
                {
                    FenceGeometryBuilder.BuildOnePost(owner, new PostPlacement { CenterXY = section.Node,
                        DirAlong = section == plan.Sections[0] ? corner.Axis : axis }, style,
                        new FenceLayout { GroundZ = corner.Ground }, posts, _log, true);
                }
                finally { foreach (var part in posts.CreatedSolids) Record(part); }
                if (posts.PostCount != 1 || posts.BaseplateCount != (style.BaseplateMode == BaseplateMode.WithBaseplate ? 1 : 0))
                    throw new InvalidOperationException("自动补建的折点立柱不完整。");
                section.Post = posts.CreatedSolids[0];
                section.Plate = posts.CreatedSolids.Skip(1).FirstOrDefault();
                FencePanelEdit.RegisterPost(section.Post, corner.Ground);
                section.Group = Group("Post_AutoCorner_" + section.Post.Id.GetHashCode().ToString("X8"), posts.CreatedSolids);
            }
            var run = Guid.NewGuid();
            for (int i = 0; i < plan.Sections.Count; i++)
            {
                var section = plan.Sections[i];
                bool last = i == plan.Sections.Count - 1;
                var endPost = last ? corner.MovingPost : plan.Sections[i + 1].Post;
                var mesh = new BuildResult();
                FenceGeometryBuilder.BuildPanelGeometry(owner, section.Start, axis, Left(axis),
                    FencePanelEdit.Length(section.Start, section.End), style, mesh, _log, true, registered: Record);
                if (mesh.CreatedSolids.Count != 5) throw new InvalidOperationException("自动补建的连接网片不完整。");
                var panel = FencePanelEdit.Register(owner, Group("Panel_AutoCorner_" + section.Post.Id.GetHashCode().ToString("X8"), mesh.CreatedSolids),
                    mesh.CreatedSolids, section.Start, section.End, new FencePanelData { Height = style.MeshHeight,
                        StartSupportId = section.Post.Id, EndSupportId = endPost.Id, FillRun = run, FillIndex = i,
                        FillCount = plan.Sections.Count, GateFillPostId = corner.GateEnd ? plan.Post.Id : null,
                        CornerNeighbourId = corner.Neighbour.Edit.Data.Id });
                section.Panel = new Panel { Edit = panel, StartPost = section.Post, EndPost = endPost, EndMoves = last };
            }
        }

        private void PlanCornerParts(FillSection plan, List<Change> changes)
        {
            TxVector move = Subtract(plan.Node, plan.Post.AbsoluteLocation.Translation);
            foreach (var part in plan.Supports)
            {
                var pose = new TxTransformation(_accepted[part]);
                var point = pose.Translation;
                pose.Translation = new TxVector(point.X + move.X, point.Y + move.Y, point.Z);
                changes.Add(new Change { Part = part, After = pose });
            }
        }

        private static IEnumerable<TxSolid> CornerParts(Corner corner) =>
            corner.Sections.SelectMany(section => section.Supports);

        private void CommitCorners(IEnumerable<CornerPlan> plans)
        {
            foreach (var plan in plans)
            {
                Corner corner = plan.Corner;
                if (plan.RemovesBridge)
                    foreach (var section in corner.Sections) _panels.Remove(section.Panel);
                if (plan.BuildsBridge) _panels.AddRange(plan.Sections.Select(section => section.Panel));
                corner.Sections = plan.Sections;
                if (corner.GateEnd) continue;
                if (corner.AtStart) corner.Neighbour.StartPost = plan.Post ?? corner.MovingPost;
                else corner.Neighbour.EndPost = plan.Post ?? corner.MovingPost;
            }
        }

        private static IEnumerable<TxSolid> PartsToRemove(CornerPlan plan) =>
            plan.Corner.Sections.SelectMany(section => section.Panel.Edit.Solids).Concat(CornerParts(plan.Corner));

        private void CheckCornerRemoval(List<CornerPlan> removing)
        {
            if (removing.Count == 0) return;
            var solids = FencePanelEdit.Owned<TxSolid>(_owner);
            var posts = ReadPosts(solids);
            var panels = FencePanelEdit.InResource(_owner, _log);
            var unresolved = FencePanelEdit.UnresolvedPanelParts(solids, panels);
            var topology = ReadTopology(panels, posts);
            foreach (var plan in removing)
            {
                var corner = plan.Corner;
                var allowed = new HashSet<string>(corner.Sections.Select(s => s.Panel.Edit.Solids[0].Id));
                if (corner.GateEnd && corner.Bridge.Edit.Data.GateFillPostId != corner.Post.Id)
                    throw new Constraint("门端接片外柱已改变，无法收回。", corner.Origin);
                foreach (var section in corner.Sections)
                {
                    var fold = posts.FirstOrDefault(item => item.Key.Id == section.Post.Id);
                    bool allowNeighbour = !corner.GateEnd && section == corner.Sections[0];
                    if (fold.Key == null || MayTouchUnresolved(unresolved, fold.Value) ||
                        topology.Any(panel => MayTouch(panel, fold) && !panel.Edit.Solids.Any(part =>
                            allowed.Contains(part.Id) || allowNeighbour && part.Id == corner.Neighbour.Edit.Solids[0].Id)))
                        throw new Constraint("补片立柱已连接其他围栏，须保留立柱和接片。", section.Node);
                }
                if (PartsToRemove(plan).Any(part => !part.CanBeDeleted))
                    throw new Constraint("折点的接片、立柱或底板已锁定，无法自动收回。", corner.Origin);
            }
        }

        private void RemoveCornerGroups(Corner corner)
        {
            foreach (var section in corner.Sections)
            {
                FencePanelEdit.RemoveEmptyGroup(section.Panel.Edit.Group, _log);
                FencePanelEdit.RemoveEmptyGroup(section.Group, _log);
            }
        }
    }
}
