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
        private sealed class Corner
        {
            internal Panel Neighbour, Bridge;
            internal TxSolid FixedPost, MovingPost, Post, Plate;
            internal TxGroup Group;
            internal bool AtStart;
            internal TxVector Origin, Axis;
            internal double FixedGap, MovingGap, Ground;
            internal FenceParameters Style;
        }

        private sealed class CornerPlan
        {
            internal Corner Corner;
            internal bool Connect;
            internal TxVector Node, Near, Far, BridgeStart, BridgeEnd;
            internal Panel Bridge;
            internal TxSolid Post, Plate;
            internal TxGroup Group;
            internal readonly List<ITxObject> Created = new List<ITxObject>();
            internal bool RemovesBridge => !Connect && Corner.Bridge != null;
        }

        private readonly List<Corner> _corners = new List<Corner>();
        private bool _restartRequired;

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
                TxSolid anchor = moving;
                if (connection.Edit.Data.CornerNeighbourId.HasValue)
                {
                    // 自动接片始终由新增折点指向被移动的原立柱。
                    if (connection.StartMoves || connection.StartPost == null) continue;
                    bridge = connection;
                    anchor = connection.StartPost;
                    var connected = topology.Where(panel => panel != bridge && Touches(panel, anchor)).Take(2).ToList();
                    if (connected.Count != 1 || connected[0].IsSelected || connected[0].Edit.Data.IsGate) continue;
                    neighbour = connected[0];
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
                var movingPlate = FencePanelEdit.TryPost(moving, out _, out TxVector movingGround) ? FindBaseplate(_movingPosts, movingGround) : null;
                var style = ReadPanelStyle(neighbour.Edit, fixedPost, movingPlate, origin.Z, defaults, _log);
                var corner = new Corner { Neighbour = neighbour, Bridge = bridge, AtStart = atStart, Origin = origin, Axis = axis,
                    MovingPost = moving, FixedPost = fixedPost, FixedGap = FencePanelEdit.Length(far, fixedGround),
                    MovingGap = FencePanelEdit.Length(near, origin), Ground = origin.Z, Style = style };
                if (bridge != null)
                {
                    corner.Post = anchor;
                    corner.Plate = FindBaseplate(parts, origin);
                    corner.Group = groups.FirstOrDefault(group => FencePanelEdit.HasRole(group, "Post_AutoCorner_") && FencePanelEdit.GroupContains(group, anchor));
                }
                _corners.Add(corner);
            }
            // 一片网片的两个端点分属不同分支时，保留现有联动。
            var shared = new HashSet<Panel>(_corners.GroupBy(corner => corner.Neighbour)
                .Where(group => group.Count() > 1).Select(group => group.Key));
            _corners.RemoveAll(corner => shared.Contains(corner.Neighbour));
            _panels.AddRange(_corners.Select(corner => corner.Neighbour).Where(panel => !_panels.Contains(panel)).ToList());
            _accepted = Capture();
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

        /// <summary>相对所选网片法向的带符号横移量，正值在法向左侧。</summary>
        private CornerPlan PlanCorner(Corner c, TxVector moved)
        {
            TxVector fixedPoint = c.FixedPost.AbsoluteLocation.Translation;
            TxVector node = FenceDoubleGate.Along(c.Origin, c.Axis, Dot(Subtract(moved, c.Origin), c.Axis));
            double transverse = FencePanelEdit.Length(node, moved);
            double newPostGap = c.Style.PostWidth / 2 + c.Style.PostGap;
            double jointGap = Math.Max(c.MovingGap, c.Style.PostThickness / 2 + c.Style.PostGap);
            double minPanel = FenceLayoutPlanner.MinimumDrawnPanelWidth(c.Style);
            double minimum = newPostGap + jointGap + minPanel;
            bool connect = transverse >= minimum;
            if (!connect && transverse > PointTolerance)
                throw new InvalidOperationException($"横向偏移量 {transverse:F1} mm 不足以补接。正反两向均需至少 {minimum:F1} mm，以保持相邻网片原方向。");
            TxVector shared = connect ? node : moved;
            TxVector delta = Subtract(shared, fixedPoint);
            double nearGap = connect ? Math.Max(newPostGap, c.MovingGap) : c.MovingGap;
            if (Dot(delta, c.Axis) <= 0 || FencePanelEdit.Length(shared, fixedPoint) - c.FixedGap - nearGap < minPanel)
                throw new InvalidOperationException("移动后相邻段太短，无法保留网片和折点立柱。");

            double z = c.Neighbour.Edit.Hinge.Z;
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
                plan.Bridge = c.Bridge;
                plan.Post = c.Post;
                plan.Plate = c.Plate;
                plan.Group = c.Group;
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

            var posts = new BuildResult();
            try
            {
                FenceGeometryBuilder.BuildOnePost(owner, new PostPlacement { CenterXY = plan.Node, DirAlong = corner.Axis }, style,
                    new FenceLayout { GroundZ = corner.Ground }, posts, _log, true);
            }
            finally { foreach (var part in posts.CreatedSolids) Record(part); }
            if (posts.PostCount != 1 || posts.BaseplateCount != (style.BaseplateMode == BaseplateMode.WithBaseplate ? 1 : 0))
                throw new InvalidOperationException("自动补建的折点立柱不完整。");
            plan.Post = posts.CreatedSolids[0];
            plan.Plate = posts.CreatedSolids.Skip(1).FirstOrDefault();
            FencePanelEdit.RegisterPost(plan.Post, corner.Ground);
            plan.Group = Group("Post_AutoCorner_" + plan.Post.Id.GetHashCode().ToString("X8"), posts.CreatedSolids);

            TxVector axis = Direction(plan.BridgeStart, plan.BridgeEnd);
            var mesh = new BuildResult();
            FenceGeometryBuilder.BuildPanelGeometry(owner, plan.BridgeStart, axis, Left(axis),
                FencePanelEdit.Length(plan.BridgeStart, plan.BridgeEnd), style, mesh, _log, true, registered: Record);
            if (mesh.CreatedSolids.Count != 5) throw new InvalidOperationException("自动补建的连接网片不完整。");
            var panel = FencePanelEdit.Register(owner, Group("Panel_AutoCorner_" + plan.Post.Id.GetHashCode().ToString("X8"), mesh.CreatedSolids),
                mesh.CreatedSolids, plan.BridgeStart, plan.BridgeEnd, new FencePanelData { Height = style.MeshHeight,
                    StartSupportId = plan.Post.Id, EndSupportId = corner.MovingPost.Id, CornerNeighbourId = corner.Neighbour.Edit.Data.Id });
            plan.Bridge = new Panel { Edit = panel, StartPost = plan.Post, EndPost = corner.MovingPost, EndMoves = true };
        }

        private void PlanCornerParts(CornerPlan plan, List<Change> changes)
        {
            TxVector move = Subtract(plan.Node, plan.Post.AbsoluteLocation.Translation);
            foreach (var part in new[] { plan.Post, plan.Plate }.Where(part => part != null))
            {
                var pose = new TxTransformation(_accepted[part]);
                var point = pose.Translation;
                pose.Translation = new TxVector(point.X + move.X, point.Y + move.Y, point.Z);
                changes.Add(new Change { Part = part, After = pose });
            }
        }

        private static IEnumerable<TxSolid> CornerParts(Corner corner) =>
            new[] { corner.Post, corner.Plate }.Where(part => part != null);

        private void CommitCorners(IEnumerable<CornerPlan> plans)
        {
            foreach (var plan in plans)
            {
                Corner corner = plan.Corner;
                if (plan.RemovesBridge) _panels.Remove(corner.Bridge);
                if (plan.Connect && corner.Bridge == null) _panels.Add(plan.Bridge);
                corner.Bridge = plan.Bridge;
                corner.Post = plan.Post;
                corner.Plate = plan.Plate;
                corner.Group = plan.Group;
                if (corner.AtStart) corner.Neighbour.StartPost = plan.Post ?? corner.MovingPost;
                else corner.Neighbour.EndPost = plan.Post ?? corner.MovingPost;
            }
        }

        private static IEnumerable<TxSolid> PartsToRemove(CornerPlan plan) =>
            plan.Corner.Bridge.Edit.Solids.Concat(CornerParts(plan.Corner));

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
                var fold = posts.FirstOrDefault(item => item.Key.Id == corner.Post.Id);
                string bridgeId = corner.Bridge.Edit.Solids[0].Id, neighbourId = corner.Neighbour.Edit.Solids[0].Id;
                if (fold.Key == null || MayTouchUnresolved(unresolved, fold.Value) ||
                    topology.Any(panel => MayTouch(panel, fold) &&
                        !panel.Edit.Solids.Any(part => part.Id == bridgeId || part.Id == neighbourId)))
                    throw new Constraint("折点立柱已连接其他围栏，须保留立柱和接片。", corner.Origin);
                if (PartsToRemove(plan).Any(part => !part.CanBeDeleted))
                    throw new Constraint("折点的接片、立柱或底板已锁定，无法自动收回。", corner.Origin);
            }
        }

        private void RemoveCornerGroups(Corner corner)
        {
            FencePanelEdit.RemoveEmptyGroup(corner.Bridge.Edit.Group, _log);
            FencePanelEdit.RemoveEmptyGroup(corner.Group, _log);
        }
    }
}
