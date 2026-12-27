using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Newtonsoft.Json;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed partial class FencePlacement
    {
        internal static IEnumerable<double> ReadClearances(IEnumerable<FencePanelEdit> panels)
        {
            foreach (var group in panels.GroupBy(p => p.Owner.Id))
            {
                var posts = ReadPosts(FencePanelEdit.Owned<TxSolid>(group.First().Owner));
                var bases = posts.ToDictionary(p => p.Key.Id, p => p.Value.Z);
                foreach (var panel in ReadTopology(group, posts))
                {
                    var post = panel.StartPost ?? panel.EndPost;
                    if (post == null) throw new InvalidOperationException("未找到网片支撑柱。");
                    yield return panel.Edit.Hinge.Z - bases[post.Id];
                }
            }
        }

        internal static void ApplyDimensions(IReadOnlyList<FencePanelEdit> panels, double? height, bool keepTop,
            double? clearance, Action<string> log, FenceViewport.EditPreview preview = null)
        {
            var rollback = new Stack<Action>();
            try
            {
                foreach (var panel in panels)
                {
                    if (preview == null) FencePanelEdit.SetEditingScope(panel.Owner);
                    ResizePanelHeight(panel, height ?? panel.Data.Height, keepTop, log, preview, clearance, rollback);
                }
            }
            catch
            {
                while (rollback.Count > 0) TryRestore(rollback.Pop(), log);
                throw;
            }
        }

        internal static void PaintPanels(IEnumerable<FencePanelEdit> panels, Color color, Action<string> log)
        {
            var originals = new Dictionary<TxSolid, TxColor>();
            try
            {
                foreach (var panel in panels)
                {
                    if (panel.Data.IsGate) throw new InvalidOperationException("请选择普通网片。");
                    FencePanelEdit.SetEditingScope(panel.Owner);
                    foreach (var part in panel.Solids)
                    {
                        originals.Add(part, part.Color);
                        if (!AppearanceHelper.TrySetColor(part, color, log))
                            throw new InvalidOperationException("设置颜色失败：" + part.Name);
                    }
                }
            }
            catch
            {
                foreach (var pair in originals)
                    TryRestore(() => { if (pair.Value == null) pair.Key.RestoreColor(); else pair.Key.Color = pair.Value; }, log);
                throw;
            }
        }

        // 复制一组网片或门，共用端柱只复制一次。与场景中的立柱准确重合时复用。
        internal static List<FencePanelEdit> Duplicate(List<FencePanelEdit> panels, TxVector delta,
            Action<string> log, out List<ITxObject> created)
        {
            if (panels.Count == 0 || panels.Any(p => p.Owner.Id != panels[0].Owner.Id) ||
                !FenceDesign.IsFinite(delta.X) || !FenceDesign.IsFinite(delta.Y) || LengthXY(delta) <= PointTolerance)
                throw new InvalidOperationException("请选择同一资源的网片或门，并指定非零位移。");
            var owner = panels[0].Owner;
            FencePanelEdit.SetEditingScope(owner);
            var parts = FencePanelEdit.Owned<TxSolid>(owner);
            var posts = ReadPosts(parts);
            var topology = ReadTopology(panels, posts);
            var existing = FencePanelEdit.InResource(owner, log);
            var reuse = new Dictionary<string, TxSolid>();
            var source = new TxObjectList();
            var supports = new Dictionary<string, TxSolid>();
            foreach (var panel in topology)
            {
                var a = Sum(panel.Edit.Hinge, delta);
                var b = Sum(panel.Edit.Latch, delta);
                if (existing.Any(p => Near(p.Hinge, a) && Near(p.Latch, b) || Near(p.Hinge, b) && Near(p.Latch, a)))
                    throw new InvalidOperationException("目标位置已有相同区段。");
                foreach (var solid in panel.Edit.Solids) source.Add(solid);
                foreach (var post in new[] { panel.StartPost, panel.EndPost })
                {
                    if (post == null) throw new InvalidOperationException("复制前请检查两侧支撑立柱。");
                    if (supports.ContainsKey(post.Id)) continue;
                    supports.Add(post.Id, post);
                    var ground = posts.First(p => p.Key.Id == post.Id).Value;
                    var matches = posts.Where(p => Near(p.Value, Sum(ground, delta))).ToList();
                    if (matches.Count > 1) throw new InvalidOperationException("目标位置存在重叠立柱。");
                    if (matches.Count == 1) { reuse.Add(post.Id, matches[0].Key); continue; }
                    source.Add(post);
                    var plate = FindBaseplate(parts, ground);
                    if (plate != null) source.Add(plate);
                }
            }
            if (!owner.CanPasteList(source)) throw new InvalidOperationException("当前建模范围不允许复制所选实体。");
            var batch = new SceneCreationBatch();
            var copies = new List<ITxObject>();
            created = copies;
            var result = new List<FencePanelEdit>();
            try
            {
                SceneUndoScope.EnsureActiveDocument();
                owner.Paste(source, out var map);
                var oldIds = new HashSet<string>(parts.Select(p => p.Id));
                var added = map.Values.OfType<TxSolid>().Where(s => !oldIds.Contains(s.Id)).Distinct().ToList();
                foreach (var part in added) { batch.Add(part); copies.Add(part); }
                TxSolid Copy(TxSolid part) => map[part] is TxSolid copy && added.Contains(copy) ? copy :
                    throw new InvalidOperationException("PS 未返回完整的复制映射。");
                TxSolid Support(TxSolid part) => reuse.TryGetValue(part.Id, out var post) ? post : Copy(part);
                TxGroup Group(string prefix, List<TxSolid> members)
                {
                    var group = FenceGeometryBuilder.TryCreateGroup(owner, prefix + Guid.NewGuid().ToString("N"), members, log) as TxGroup;
                    if (group != null) { batch.AddNewContainer(group); copies.Add(group); }
                    return group;
                }
                foreach (TxSolid part in source)
                {
                    var pose = new TxTransformation(part.AbsoluteLocation);
                    pose.Translation = Sum(pose.Translation, delta);
                    var copy = Copy(part);
                    copy.AbsoluteLocation = pose;
                    if (!AppliedPose(copy.AbsoluteLocation, pose)) throw new InvalidOperationException("副本位置校验失败。");
                }
                foreach (var post in supports.Values.Where(p => !reuse.ContainsKey(p.Id)))
                {
                    var ground = posts.First(p => p.Key.Id == post.Id).Value;
                    var plate = FindBaseplate(parts, ground);
                    var members = new List<TxSolid> { Copy(post) };
                    if (plate != null) members.Add(Copy(plate));
                    FencePanelEdit.RegisterPost(members[0], ground.Z);
                    Group("Post_Copy_", members);
                }
                foreach (var panel in topology)
                {
                    var edit = panel.Edit;
                    var data = JsonConvert.DeserializeObject<FencePanelData>(JsonConvert.SerializeObject(edit.Data));
                    data.Id = Guid.NewGuid();
                    data.StartSupportId = Support(panel.StartPost).Id;
                    data.EndSupportId = Support(panel.EndPost).Id;
                    data.CornerNeighbourId = data.FillRun = null;
                    data.FillIndex = data.FillCount = 0;
                    data.GateFillPostId = null;
                    data.StartOrigin = data.EndOrigin = null;
                    var solids = edit.Solids.Select(Copy).ToList();
                    var group = Group(edit.IsDoubleGate ? "DoubleGate_" : "Panel_Edit_", solids);
                    var copy = FencePanelEdit.Register(owner, group, solids, Sum(edit.Hinge, delta), Sum(edit.Latch, delta), data);
                    VerifyPanelEndpoints(copy, copy.Hinge, copy.Latch);
                    result.Add(copy);
                }
                return result;
            }
            catch { batch.RemoveCreated(log); throw; }
        }

        private static double LengthXY(TxVector v) => Math.Sqrt(v.X * v.X + v.Y * v.Y);

        private readonly List<TxVector> _snapPoints = new List<TxVector>();
        private readonly List<(TxVector Point, TxVector Axis)> _snapLines = new List<(TxVector, TxVector)>();
        private TxVector _snapRemainder = new TxVector();
        private string _snapNote;
        internal bool SnapEnabled;

        private void PrepareSnaps()
        {
            var moving = new HashSet<string>(_movingPosts.Select(p => p.Id));
            foreach (var section in _corners.SelectMany(c => c.Sections)) moving.Add(section.Post.Id);
            foreach (var post in ReadPosts(FencePanelEdit.Owned<TxSolid>(_owner)))
                if (!moving.Contains(post.Key.Id)) _snapPoints.Add(post.Key.AbsoluteLocation.Translation);
            foreach (var panel in _topology.Except(_panels))
                _snapLines.Add((panel.Edit.Hinge, Direction(panel.Edit.Hinge, panel.Edit.Latch)));
        }

        internal static TxVector SnapOffset(TxVector source, IEnumerable<TxVector> points,
            IEnumerable<(TxVector Point, TxVector Axis)> lines, double tolerance, out string note)
        {
            note = null;
            var correction = new TxVector();
            double best = tolerance;
            foreach (var point in points)
            {
                double x = point.X - source.X, y = point.Y - source.Y;
                if (Math.Abs(point.Z - source.Z) > PointTolerance) continue;
                if (Math.Abs(x) > 1e-6 && Math.Abs(x) < best && Math.Abs(y) > tolerance)
                { correction = new TxVector(x, 0, 0); best = Math.Abs(x); note = "立柱 X 对齐"; }
                if (Math.Abs(y) > 1e-6 && Math.Abs(y) < best && Math.Abs(x) > tolerance)
                { correction = new TxVector(0, y, 0); best = Math.Abs(y); note = "立柱 Y 对齐"; }
            }
            foreach (var line in lines)
            {
                var normal = Left(line.Axis);
                double gap = Dot(Subtract(line.Point, source), normal);
                if (Math.Abs(gap) < 1e-6 || Math.Abs(gap) >= best) continue;
                correction = Scaled(normal, gap);
                best = Math.Abs(gap);
                note = "围栏延长线";
            }
            return correction;
        }

        private TxTransformation SnapTranslation(TxTransformation motion)
        {
            _snapNote = null;
            if (!SnapEnabled || MovesGate || (FenceEditWorkspace.ViewerModifiers() & System.Windows.Forms.Keys.Shift) != 0 ||
                !SamePose(motion, new TxTransformation { Translation = motion.Translation }))
            {
                _snapRemainder = new TxVector();
                return motion;
            }
            var raw = Sum(motion.Translation, _snapRemainder);
            var correction = new TxVector();
            double best = 15;
            foreach (var post in _movingPosts.Where(p => FencePanelEdit.HasRole(p, "FencePost")))
            {
                var target = Sum(_accepted[post].Translation, raw);
                var shift = SnapOffset(target, _snapPoints, _snapLines, 15, out string label);
                if (label == null || LengthXY(shift) >= best) continue;
                best = LengthXY(shift);
                correction = shift;
                _snapNote = label;
            }
            _snapRemainder = Scaled(correction, -1);
            return new TxTransformation { Translation = Sum(raw, correction) };
        }
    }
}
