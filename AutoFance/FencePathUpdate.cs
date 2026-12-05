using System;
using System.Collections.Generic;
using System.Linq;
using Tecnomatix.Engineering;

namespace TxTools.FenceBuilder
{
    internal sealed class FenceSceneBaseline
    {
        internal readonly List<TxSolid> Solids;
        internal readonly List<KeyValuePair<TxSolid, TxVector>> Posts;
        internal readonly List<FencePanelEdit> Panels;
        internal readonly List<FencePlacement.Panel> Topology;
        private readonly HashSet<string> _members;

        internal FenceSceneBaseline(TxComponent owner, List<TxSolid> solids, Action<string> log)
        {
            Solids = solids;
            Posts = FencePlacement.ReadPosts(solids);
            Panels = FencePanelEdit.InResource(owner, log);
            Topology = FencePlacement.ReadTopology(Panels, Posts);
            _members = MemberIds(solids);
        }

        private static HashSet<string> MemberIds(IEnumerable<TxSolid> solids) => new HashSet<string>(solids
            .Where(part => FencePanelEdit.HasRole(part, "Fence")).Select(part => part.Id), StringComparer.Ordinal);

        internal bool IsCurrent(List<TxSolid> solids) => _members.SetEquals(MemberIds(solids)) &&
            Posts.All(pair => FencePanelEdit.TryPost(pair.Key, out _, out TxVector point) &&
                FencePanelEdit.Length(pair.Value, point) <= 0.005 && Math.Abs(pair.Value.Z - point.Z) <= 0.005) &&
            Panels.All(panel => !panel.SceneBaselineChanged());
    }

    internal sealed class FencePathUpdate
    {
        private const double Tolerance = FencePlacement.PointTolerance;
        internal readonly FenceLayout Added;
        internal readonly List<TxSolid> Removed = new List<TxSolid>();
        internal readonly List<TxGroup> Groups;

        internal FencePathUpdate(TxComponent owner, FenceDesign original, FenceLayout next,
            FenceParameters parameters, IEnumerable<TxSolid> anchors, Action<string> log, FenceSceneBaseline scene = null)
        {
            var previous = original == null ? new FenceLayout { GroundZ = next.GroundZ } : Layout(original);
            var previousParameters = original?.Parameters ?? parameters;
            var addedPosts = next.Posts.ToList();
            var addedPanels = next.Panels.ToList();
            var removedPosts = Difference(previous.Posts, addedPosts, (a, b) => SamePost(a, b, previousParameters, parameters));
            var removedPanels = Difference(previous.Panels, addedPanels, (a, b) => SamePanel(a, b, previousParameters, parameters));

            scene = scene ?? new FenceSceneBaseline(owner, FencePanelEdit.Owned<TxSolid>(owner), log);
            var solids = scene.Solids;
            var posts = scene.Posts;
            var panels = scene.Panels;
            var removedPanelParts = new HashSet<string>(StringComparer.Ordinal);
            var groups = new List<TxGroup>();
            foreach (var panel in removedPanels)
            {
                var old = Edges(panel, previous.GroundZ, previousParameters);
                var matches = panels.Where(edit => !edit.Data.IsGate && Near(edit.Hinge, old.Start) && Near(edit.Latch, old.End) &&
                    Math.Abs(edit.Data.Height - previousParameters.MeshHeight) <= Tolerance).Take(2).ToList();
                if (matches.Count != 1 || matches[0].Solids.Any(part => removedPanelParts.Contains(part.Id)))
                    throw new InvalidOperationException("此次路径修改涉及已移动、删除或改为门的网片。请在「编辑围栏」中直接调整该区段。");
                var match = matches[0];
                removedPanelParts.UnionWith(match.Solids.Select(part => part.Id));
                Removed.AddRange(match.Solids);
                if (match.Group != null) groups.Add(match.Group);
            }

            var retainedPanels = panels.Where(edit => !edit.Solids.Any(part => removedPanelParts.Contains(part.Id))).ToList();
            var retainedTopology = FencePlacement.ReadTopology(retainedPanels, posts);
            var removedPostIds = new HashSet<string>(StringComparer.Ordinal);
            var anchorIds = new HashSet<string>(anchors.Select(post => post.Id), StringComparer.Ordinal);
            foreach (var post in removedPosts)
            {
                var point = Ground(post, previous.GroundZ);
                var matches = posts.Where(candidate => Near(candidate.Value, point)).Take(2).ToList();
                if (matches.Count != 1 || !removedPostIds.Add(matches[0].Key.Id))
                    throw new InvalidOperationException("无法唯一识别路径原有的立柱，请在「编辑围栏」中检查该区段。");
                var actual = matches[0].Key;
                bool replacement = addedPosts.Any(nextPost => Near(Ground(nextPost, next.GroundZ), point));
                if (anchorIds.Contains(actual.Id))
                {
                    addedPosts.RemoveAll(nextPost => Near(Ground(nextPost, next.GroundZ), point));
                    removedPostIds.Remove(actual.Id);
                    continue;
                }
                if (retainedTopology.Any(panel => panel.StartPost?.Id == actual.Id || panel.EndPost?.Id == actual.Id))
                {
                    if (!replacement)
                        throw new InvalidOperationException("此次路径修改会移除仍在使用的共用立柱，请先在「编辑围栏」中调整相接的围栏。");
                    if (!SamePostDimensions(previousParameters, parameters))
                        throw new InvalidOperationException("此次参数修改会变更仍在使用的共用立柱，请先调整相接的围栏。");
                    addedPosts.RemoveAll(nextPost => Near(Ground(nextPost, next.GroundZ), point));
                    removedPostIds.Remove(actual.Id);
                    continue;
                }
                Removed.Add(actual);
                var plate = FencePlacement.FindBaseplate(solids, point);
                if (plate != null) Removed.Add(plate);
            }

            addedPosts.RemoveAll(post => posts.Any(actual => !removedPostIds.Contains(actual.Key.Id) && Near(actual.Value, Ground(post, next.GroundZ))));
            var sharedPosts = posts.Where(post => !removedPostIds.Contains(post.Key.Id)).Select(post => post.Value).ToList();
            foreach (var anchor in anchors)
                if (FencePanelEdit.TryPost(anchor, out _, out var ground)) sharedPosts.Add(ground);
            addedPosts.RemoveAll(post =>
            {
                var ground = Ground(post, next.GroundZ);
                if (sharedPosts.Any(existing => Near(existing, ground))) return true;
                sharedPosts.Add(ground);
                return false;
            });
            foreach (var panel in addedPanels)
            {
                if (!new[] { panel.LeftPostCenter, panel.RightPostCenter }.All(center => sharedPosts.Any(post =>
                    Near(post, new TxVector(center.X, center.Y, next.GroundZ)))))
                    throw new InvalidOperationException("新路径所需的共用立柱已移动或删除，请从当前立柱位置续画。");
            }
            var newEdges = addedPanels.Select(panel => Edges(panel, next.GroundZ, parameters)).ToList();
            var retainedEdges = retainedPanels.Select(panel => (Start: panel.Hinge, End: panel.Latch)).ToList();
            for (int i = 0; i < newEdges.Count; i++)
            {
                var span = newEdges[i];
                if (retainedEdges.Any(edge => Overlap(span, edge)) ||
                    newEdges.Take(i).Any(other => Overlap(span, other)))
                    throw new InvalidOperationException("新路径与现有网片或门重叠，请调整草稿后再更新。");
            }

            if (Removed.Any(part => !part.CanBeDeleted)) throw new InvalidOperationException("路径涉及锁定的围栏部件，无法更新。");
            Groups = groups.Concat(FencePanelEdit.Owned<TxGroup>(owner).Where(group => FencePanelEdit.HasRole(group, "Post_") &&
                Removed.Any(part => FencePanelEdit.HasRole(part, "FencePost") && FencePanelEdit.GroupContains(group, part))))
                .GroupBy(group => group.Id).Select(matches => matches.First()).ToList();
            Added = new FenceLayout { GroundZ = next.GroundZ, Posts = addedPosts, Panels = addedPanels };
        }

        internal static bool MatchesOriginal(FenceSceneBaseline scene, FenceDesign design)
        {
            var layout = Layout(design);
            if (layout.Panels.Count != scene.Panels.Count || scene.Panels.Any(panel => panel.Data.IsGate)) return false;
            var liveEdges = scene.Panels.Select(panel => (Start: panel.Hinge, End: panel.Latch, Height: panel.Data.Height)).ToList();
            foreach (var placement in layout.Panels)
            {
                var edge = Edges(placement, layout.GroundZ, design.Parameters);
                if (liveEdges.Count(panel => Near(panel.Start, edge.Start) && Near(panel.End, edge.End) &&
                    Math.Abs(panel.Height - design.Parameters.MeshHeight) <= Tolerance) != 1) return false;
                if (!new[] { placement.LeftPostCenter, placement.RightPostCenter }
                    .All(center => scene.Posts.Any(post => Near(post.Value, new TxVector(center.X, center.Y, layout.GroundZ)))))
                    return false;
            }
            return true;
        }

        private static FenceLayout Layout(FenceDesign design)
        {
            double z = design.Paths[0].Nodes[0].Z;
            var chains = design.Paths.Select(path =>
            {
                var chain = FenceDesign.CreateChain(path.Nodes, z, path.IsClosed);
                chain.ReuseStartPost = !string.IsNullOrEmpty(path.StartPostId);
                return chain;
            }).ToList();
            return FenceLayoutPlanner.PlanDrawing(chains, z, design.Parameters, null);
        }

        private static List<T> Difference<T>(List<T> before, List<T> added, Func<T, T, bool> same)
        {
            var removed = new List<T>();
            foreach (T part in before)
            {
                int i = added.FindIndex(candidate => same(part, candidate));
                if (i < 0) removed.Add(part);
                else added.RemoveAt(i);
            }
            return removed;
        }

        private static bool SamePostDimensions(FenceParameters a, FenceParameters b) =>
            a.PostWidth == b.PostWidth && a.PostThickness == b.PostThickness && a.MeshHeight == b.MeshHeight &&
            a.GroundClearance == b.GroundClearance && a.PostTopMargin == b.PostTopMargin && a.BaseplateMode == b.BaseplateMode &&
            a.BaseplateThickness == b.BaseplateThickness && a.BaseplateLength == b.BaseplateLength && a.BaseplateWidth == b.BaseplateWidth;

        private static bool SamePost(PostPlacement a, PostPlacement b, FenceParameters pa, FenceParameters pb) =>
            Near(a.CenterXY, b.CenterXY) && Near(a.DirAlong, b.DirAlong) && SamePostDimensions(pa, pb) &&
            pa.PostColor.ToArgb() == pb.PostColor.ToArgb() && pa.BaseplateColor.ToArgb() == pb.BaseplateColor.ToArgb();

        private static bool SamePanel(MeshPanelPlacement a, MeshPanelPlacement b, FenceParameters pa, FenceParameters pb) =>
            Near(a.LeftPostCenter, b.LeftPostCenter) && Near(a.RightPostCenter, b.RightPostCenter) &&
            Math.Abs(a.ActualWidth - b.ActualWidth) <= Tolerance && pa.MeshHeight == pb.MeshHeight && pa.GroundClearance == pb.GroundClearance &&
            pa.MeshThickness == pb.MeshThickness && Math.Max(pa.MeshFrameWidth, pa.MeshFrameThickness) == Math.Max(pb.MeshFrameWidth, pb.MeshFrameThickness) &&
            pa.PostWidth / 2 + pa.PostGap == pb.PostWidth / 2 + pb.PostGap &&
            pa.FrameColor.ToArgb() == pb.FrameColor.ToArgb() && pa.MeshColor.ToArgb() == pb.MeshColor.ToArgb();

        private static TxVector Ground(PostPlacement post, double z) => new TxVector(post.CenterXY.X, post.CenterXY.Y, z);

        private static (TxVector Start, TxVector End) Edges(MeshPanelPlacement panel, double z, FenceParameters parameters)
        {
            var along = panel.DirAlong;
            double clearance = parameters.PostWidth / 2 + parameters.PostGap;
            var post = panel.LeftPostCenter;
            var start = new TxVector(post.X + along.X * clearance, post.Y + along.Y * clearance, z + parameters.GroundClearance);
            return (start, FenceDoubleGate.Along(start, along, panel.ActualWidth));
        }

        internal static bool Near(TxVector a, TxVector b) => FencePanelEdit.Length(a, b) <= Tolerance && Math.Abs(a.Z - b.Z) <= Tolerance;

        private static bool Overlap((TxVector Start, TxVector End) a, (TxVector Start, TxVector End) b)
        {
            if (Math.Abs(a.Start.Z - b.Start.Z) > Tolerance) return false;
            double length = FencePanelEdit.Length(a.Start, a.End);
            double x = (a.End.X - a.Start.X) / length, y = (a.End.Y - a.Start.Y) / length;
            double Across(TxVector p) => x * (p.Y - a.Start.Y) - y * (p.X - a.Start.X);
            if (Math.Abs(Across(b.Start)) > Tolerance || Math.Abs(Across(b.End)) > Tolerance) return false;
            double start = x * (b.Start.X - a.Start.X) + y * (b.Start.Y - a.Start.Y);
            double end = x * (b.End.X - a.Start.X) + y * (b.End.Y - a.Start.Y);
            return Math.Min(length, Math.Max(start, end)) - Math.Max(0, Math.Min(start, end)) > Tolerance;
        }
    }
}
