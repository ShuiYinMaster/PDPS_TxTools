using System;
using System.Collections.Generic;
using System.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal enum FenceArrangementAxis { X, Y }
    internal enum FenceSpacingBasis { Centers, OutsideEdges }

    internal sealed partial class FencePlacement
    {
        private sealed class Target
        {
            internal Panel Panel;
            internal TxVector Start, End;
        }

        private sealed class Batch
        {
            internal FencePlacement Placement;
            internal readonly List<Change> Changes = new List<Change>();
            internal readonly List<(FencePanelEdit Edit, TxVector Start, TxVector End, TxVector BeforeStart, TxVector BeforeEnd)> Endpoints =
                new List<(FencePanelEdit, TxVector, TxVector, TxVector, TxVector)>();
            internal int Written;
        }

        internal static void SetPanelWidths(TxDocument document, IReadOnlyList<FencePanelEdit> selected, double width, Action<string> log,
            FenceViewport.EditPreview preview = null)
        {
            if (!FenceDesign.IsFinite(width) || width <= 0) throw new InvalidOperationException("请输入大于零的网片宽度。");
            var placements = ForSelection(document, selected, log);
            var batches = placements.Select(placement => placement.Prepare(placement.PlanWidths(width, preview))).ToList();
            if (preview == null) ApplyBatch(batches);
            else DrawBatches(preview, batches);
        }

        internal static IReadOnlyList<double> ArrangePanels(TxDocument document, IReadOnlyList<FencePanelEdit> selected,
            FenceArrangementAxis direction, double? gap, FenceSpacingBasis basis, Action<string> log, FenceViewport.EditPreview preview = null)
        {
            if (selected.Count < 2) throw new InvalidOperationException("请至少选取两片独立网片。");
            if (gap.HasValue && (!FenceDesign.IsFinite(gap.Value) || gap.Value < 0))
                throw new InvalidOperationException("请输入大于或等于零的间距。");

            var placements = ForSelection(document, selected, log);
            FencePanelEdit first = selected[0];
            bool alongX = direction == FenceArrangementAxis.X;
            bool edgeSpacing = gap.HasValue && basis == FenceSpacingBasis.OutsideEdges;
            double Along(TxVector point) => alongX ? point.X : point.Y;
            double Across(TxVector point) => alongX ? point.Y : point.X;
            (double Min, double Max) Bounds(TxObjectList objects)
            {
                // 与排列坐标使用同一个世界坐标系，避免把旋转包围盒的坐标当作世界轴。
                var bounds = new TxBoundingBoxCalculator(objects) { Orientation = new TxTransformation() }.CalculateBoundingBox();
                if (bounds == null || bounds.IsEmpty || !FenceDesign.IsFinite(Along(bounds.Lower)) ||
                    !FenceDesign.IsFinite(Along(bounds.Higher)) || Along(bounds.Lower) > Along(bounds.Higher))
                    throw new InvalidOperationException("无法读取围栏与支撑的世界坐标外缘。");
                return (Along(bounds.Lower), Along(bounds.Higher));
            }
            var segments = placements.SelectMany(placement => placement._selected.Select(panel =>
            {
                var objects = new TxObjectList();
                foreach (var part in panel.Edit.Solids.Concat(placement.IndependentSupports(panel))) objects.Add(part);
                var bounds = Bounds(objects);
                TxVector center = panel.Edit.Center;
                return new { Placement = placement, Panel = panel, Objects = objects, Along = Along(center), Across = Across(center),
                    bounds.Min, bounds.Max };
            })).OrderBy(item => item.Along).ToList();

            int anchor = segments.FindIndex(item => ReferenceEquals(item.Panel.Edit, first));
            var offsets = new double[segments.Count];
            if (edgeSpacing)
            {
                for (int i = anchor + 1; i < segments.Count; i++)
                    offsets[i] = segments[i - 1].Max + offsets[i - 1] + gap.Value - segments[i].Min;
                for (int i = anchor - 1; i >= 0; i--)
                    offsets[i] = segments[i + 1].Min + offsets[i + 1] - gap.Value - segments[i].Max;
            }
            else if (gap.HasValue)
            {
                for (int i = 0; i < segments.Count; i++)
                    offsets[i] = segments[anchor].Along + (i - anchor) * gap.Value - segments[i].Along;
            }
            if (!edgeSpacing)
            {
                var intervals = segments.Select((item, i) => (Min: item.Min + offsets[i], Max: item.Max + offsets[i], Edit: item.Panel.Edit))
                    .OrderBy(item => item.Min).ToList();
                var rightmost = intervals[0];
                foreach (var interval in intervals.Skip(1))
                {
                    if (interval.Min < rightmost.Max - GateSettingTolerance)
                        throw new Constraint(gap.HasValue
                            ? $"该中心距会使围栏或底板重叠，受{DescribeWidthPanel(interval.Edit)}限制。可增大中心距或选用外缘净距。"
                            : $"对齐后围栏或底板重叠，受{DescribeWidthPanel(interval.Edit)}限制。请设置间距。",
                            rightmost.Edit.Center, interval.Edit.Center);
                    if (interval.Max > rightmost.Max) rightmost = interval;
                }
            }

            var targets = segments.Select((item, i) =>
            {
                double acrossShift = segments[anchor].Across - item.Across;
                var shift = alongX ? new TxVector(offsets[i], acrossShift, 0) : new TxVector(acrossShift, offsets[i], 0);
                return (item.Placement, Target: new Target { Panel = item.Panel,
                    Start = Sum(item.Panel.Edit.Hinge, shift), End = Sum(item.Panel.Edit.Latch, shift) });
            });
            var batches = targets.GroupBy(item => item.Placement).Select(group =>
                group.Key.Prepare(group.Select(item => item.Target).ToList())).ToList();
            if (preview != null)
            {
                preview.Marker(first.Center, FenceViewport.EditPreview.Fixed);
                preview.Note = "黄色标记为固定基准网片";
                DrawBatches(preview, batches);
                return Array.Empty<double>();
            }
            var measured = new List<double>();
            ApplyBatch(batches, () =>
            {
                var readback = segments.Select(item => item.Panel.Edit.ReadSceneCenter()).ToList();
                if (readback.Where((point, i) => Math.Abs(Across(point) - segments[anchor].Across) > PointTolerance ||
                    Math.Abs(Along(point) - segments[i].Along - offsets[i]) > PointTolerance).Any())
                    throw new InvalidOperationException("PS 回读的网片中心与目标位置不一致，本次布置已回退。");
                if (!gap.HasValue) return;

                var spans = edgeSpacing ? segments.Select(item => Bounds(item.Objects)).ToList() :
                    readback.Select(point => (Min: Along(point), Max: Along(point))).ToList();
                for (int i = 1; i < spans.Count; i++) measured.Add(spans[i].Min - spans[i - 1].Max);
                if (measured.Any(value => Math.Abs(value - gap.Value) > PointTolerance))
                    throw new InvalidOperationException("PS 回读的相邻间距与设置值不一致，本次布置已回退。");
            });
            return measured;
        }

        private static List<FencePlacement> ForSelection(TxDocument document, IReadOnlyList<FencePanelEdit> selected, Action<string> log)
        {
            if (selected.Count == 0 || selected.Any(panel => panel.Data.IsGate))
                throw new InvalidOperationException("请选取普通围栏网片。门的宽度和位置可单独调整。");
            return selected.GroupBy(panel => panel.Owner.Id).Select(group =>
                new FencePlacement(document, group.ToList(), false, null, null, log)).ToList();
        }

        private IEnumerable<TxSolid> IndependentSupports(Panel panel)
        {
            if (panel.StartPost == null || panel.EndPost == null || panel.StartPost.Id == panel.EndPost.Id ||
                _panels.Any(other => other != panel && new[] { other.StartPost?.Id, other.EndPost?.Id }
                    .Any(id => id == panel.StartPost.Id || id == panel.EndPost.Id)))
                throw new Constraint($"{DescribeWidthPanel(panel.Edit)} 缺少独立的两端立柱或存在共用柱。请选择可独立排布的网片。",
                    panel.Edit.Hinge, panel.Edit.Latch);

            foreach (var post in new[] { panel.StartPost, panel.EndPost })
            {
                yield return post;
                if (FencePanelEdit.TryPost(post, out _, out TxVector ground))
                {
                    TxSolid plate = FindBaseplate(_movingPosts, ground);
                    if (plate != null) yield return plate;
                }
            }
        }

        private List<Target> PlanWidths(double width, FenceViewport.EditPreview preview)
        {
            // 沿共柱关系传递网片宽度变化；有转角接入时以该立柱为固定点。
            var edges = _selected.Select((panel, i) =>
            {
                TxVector a = panel.Edit.Hinge, b = panel.Edit.Latch;
                double minimum = MinimumSpan(panel.Edit);
                if (width < minimum)
                    throw new Constraint($"{DescribeWidthPanel(panel.Edit)} 的净宽至少为 {minimum:F2} mm。", a, b);
                return (Panel: panel, A: a, B: b, From: panel.StartPost?.Id ?? "\u0000A" + i,
                    To: panel.EndPost?.Id ?? "\u0000B" + i, Change: Scaled(Direction(a, b), width - FencePanelEdit.Length(a, b)));
            }).ToList();
            var neighbours = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            void AddEdge(string node, int i)
            {
                if (!neighbours.TryGetValue(node, out var attached)) neighbours.Add(node, attached = new List<int>());
                attached.Add(i);
            }
            for (int i = 0; i < edges.Count; i++) { AddEdge(edges[i].From, i); AddEdge(edges[i].To, i); }

            var fixedCorners = new HashSet<string>(StringComparer.Ordinal);
            var outside = _panels.Where(panel => !panel.IsSelected).ToList();
            foreach (var edge in edges)
            {
                TxVector axis = Direction(edge.A, edge.B);
                foreach (var side in outside)
                {
                    if (!side.Edit.Data.IsGate && Math.Abs(Dot(axis, Direction(side.Edit.Hinge, side.Edit.Latch))) >= 0.99999) continue;
                    if (Id(side.StartPost) == edge.From || Id(side.EndPost) == edge.From) fixedCorners.Add(edge.From);
                    if (Id(side.StartPost) == edge.To || Id(side.EndPost) == edge.To) fixedCorners.Add(edge.To);
                }
            }
            if (preview != null && fixedCorners.Count > 0)
            {
                foreach (var post in _movingPosts.Where(part => fixedCorners.Contains(part.Id)))
                    preview.Marker(post.AbsoluteLocation.Translation, FenceViewport.EditPreview.Fixed);
                preview.Note = "黄色标记为共用的固定端";
                if (edges.Count == 1)
                {
                    var edge = edges[0];
                    double current = edge.Panel.Edit.GateWidth;
                    bool startFixed = fixedCorners.Contains(edge.From), endFixed = fixedCorners.Contains(edge.To);
                    if (startFixed && endFixed) preview.Note += $" · 可用净宽 {current:F2} mm";
                    else
                    {
                        TxSolid free = startFixed ? edge.Panel.EndPost : edge.Panel.StartPost;
                        TxVector inward = startFixed ? Direction(edge.B, edge.A) : Direction(edge.A, edge.B);
                        double min = Math.Max(MinimumSpan(edge.Panel.Edit), current - TravelLimit(outside, free, inward).Distance);
                        double max = current + TravelLimit(outside, free, Scaled(inward, -1)).Distance;
                        preview.Note += double.IsPositiveInfinity(max) ? $" · 最小净宽 {min:F2} mm" : $" · 净宽范围 {min:F2}–{max:F2} mm";
                    }
                }
            }

            var pending = new HashSet<int>(Enumerable.Range(0, edges.Count));
            var targets = new List<Target>();
            while (pending.Count > 0)
            {
                string root = edges[pending.First()].From;
                var shifts = new Dictionary<string, TxVector>(StringComparer.Ordinal) { [root] = new TxVector() };
                var queue = new Queue<string>();
                var component = new List<int>();
                queue.Enqueue(root);
                while (queue.Count > 0)
                {
                    string node = queue.Dequeue();
                    foreach (int i in neighbours[node])
                    {
                        if (!pending.Remove(i)) continue;
                        component.Add(i);
                        var edge = edges[i];
                        bool forward = edge.From == node;
                        string other = forward ? edge.To : edge.From;
                        TxVector shift = Sum(shifts[node], Scaled(edge.Change, forward ? 1 : -1));
                        if (shifts.TryGetValue(other, out var existing))
                        {
                            if (!Near(existing, shift, GateSettingTolerance))
                                throw new Constraint($"所选网片形成闭环，{DescribeWidthPanel(edge.Panel.Edit)} 的共用立柱无法满足目标宽度。请分段调整。", edge.A, edge.B);
                        }
                        else { shifts.Add(other, shift); queue.Enqueue(other); }
                    }
                }
                var cornerShifts = shifts.Where(pair => fixedCorners.Contains(pair.Key)).ToList();
                TxVector centerShift = cornerShifts.FirstOrDefault().Value ??
                    new TxVector(component.Average(i => (shifts[edges[i].From].X + shifts[edges[i].To].X) / 2),
                        component.Average(i => (shifts[edges[i].From].Y + shifts[edges[i].To].Y) / 2), 0);
                var conflict = cornerShifts.FirstOrDefault(pair => !Near(pair.Value, centerShift, GateSettingTolerance));
                if (conflict.Key != null)
                {
                    var edge = edges[component.First(i => edges[i].From == conflict.Key || edges[i].To == conflict.Key)];
                    var points = _movingPosts.Where(post => cornerShifts.Any(pair => pair.Key == post.Id))
                        .Select(post => post.AbsoluteLocation.Translation).ToArray();
                    string scope = component.Count == 1 ? $"当前可用净宽 {edge.Panel.Edit.GateWidth:F2} mm。" : "请分段调整或把相邻网片一并选中。";
                    throw new Constraint($"{DescribeWidthPanel(edge.Panel.Edit)} 的共用固定端限制了此次改宽。{scope}", points);
                }
                foreach (int i in component)
                {
                    var edge = edges[i];
                    targets.Add(new Target { Panel = edge.Panel, Start = Sum(edge.A, Subtract(shifts[edge.From], centerShift)),
                        End = Sum(edge.B, Subtract(shifts[edge.To], centerShift)) });
                }
            }
            return targets;
        }

        private static string DescribeWidthPanel(FencePanelEdit panel)
        {
            var center = panel.Center;
            return $"「{panel.Owner.Name}」内中心 X {center.X:F0}、Y {center.Y:F0} 的网片";
        }

        private Batch Prepare(IReadOnlyList<Target> targets)
        {
            var batch = new Batch { Placement = this };
            var proposed = new Dictionary<string, TxVector>(StringComparer.Ordinal);
            void MovePart(TxSolid part, TxVector shift)
            {
                TxVector point = Sum(_accepted[part].Translation, shift);
                if (proposed.TryGetValue(part.Id, out var already))
                {
                    if (!Near(point, already, GateSettingTolerance)) throw new InvalidOperationException("共用立柱存在冲突的目标位置。");
                    return;
                }
                proposed.Add(part.Id, point);
                if (SamePosition(_accepted[part].Translation, point)) return;
                var pose = new TxTransformation(_accepted[part]) { Translation = point };
                batch.Changes.Add(new Change { Part = part, After = pose });
            }
            void MoveSupport(TxSolid post, TxVector oldPoint, TxVector newPoint)
            {
                if (post == null) return;
                TxVector shift = Subtract(newPoint, oldPoint);
                MovePart(post, shift);
                if (FencePanelEdit.TryPost(post, out _, out TxVector ground))
                {
                    TxSolid plate = FindBaseplate(_movingPosts, ground);
                    if (plate != null) MovePart(plate, shift);
                }
            }
            foreach (var target in targets)
            {
                MoveSupport(target.Panel.StartPost, target.Panel.Edit.Hinge, target.Start);
                MoveSupport(target.Panel.EndPost, target.Panel.Edit.Latch, target.End);
            }

            var locations = targets.ToDictionary(target => target.Panel);
            foreach (Panel panel in _panels)
            {
                TxVector a = panel.Edit.Hinge, b = panel.Edit.Latch;
                var fit = locations.TryGetValue(panel, out var target) ? (Start: target.Start, End: target.End) : FitEndpoints(panel, a, b, proposed);
                if (SamePosition(a, fit.Start) && SamePosition(b, fit.End)) continue;
                TxVector shift = Subtract(fit.Start, a);
                if (panel.Edit.Data.IsGate && SamePosition(shift, Subtract(fit.End, b)))
                {
                    var world = new TxTransformation { Translation = shift };
                    batch.Changes.AddRange(panel.Edit.Solids.Select(part => Rigid(part, world)));
                }
                else PlanAdjustment(batch.Changes, panel.Edit, a, b, fit.Start, fit.End);
                batch.Endpoints.Add((panel.Edit, fit.Start, fit.End, a, b));
            }
            return batch;
        }

        private static void DrawBatches(FenceViewport.EditPreview preview, IEnumerable<Batch> batches)
        {
            foreach (var batch in batches)
            {
                DrawSupports(preview, batch.Changes, batch.Placement._accepted);
                foreach (var item in batch.Endpoints) item.Edit.DrawPreview(preview, item.Start, item.End, item.Edit.Data.Height);
            }
        }

        private static void ApplyBatch(List<Batch> batches, Action verify = null)
        {
            foreach (var batch in batches) FencePanelEdit.RequireModeling(batch.Placement._selected[0].Edit.Owner);
            var started = new List<Batch>();
            try
            {
                foreach (var batch in batches.Where(item => item.Changes.Count > 0))
                {
                    SceneUndoScope.EnsureActiveDocument();
                    FencePanelEdit.SetEditingScope(batch.Placement._selected[0].Edit.Owner);
                    started.Add(batch);
                    ApplyChanges(batch.Changes, GateSettingTolerance);
                    foreach (var item in batch.Endpoints)
                        VerifyPanelEndpoints(item.Edit, item.Start, item.End);
                    foreach (var item in batch.Endpoints)
                    {
                        batch.Written++;
                        item.Edit.StoreEndpoints(item.Start, item.End);
                    }
                }
                verify?.Invoke();
            }
            catch
            {
                for (int i = started.Count - 1; i >= 0; i--)
                {
                    Batch batch = started[i];
                    batch.Placement.TryRestore(() =>
                    {
                        SceneUndoScope.EnsureActiveDocument();
                        FencePanelEdit.SetEditingScope(batch.Placement._selected[0].Edit.Owner);
                        batch.Placement.RestoreChanges(batch.Changes);
                        foreach (var item in batch.Endpoints.Take(batch.Written))
                            batch.Placement.TryRestore(() => item.Edit.StoreEndpoints(item.BeforeStart, item.BeforeEnd));
                    });
                }
                throw;
            }
        }

        private static TxVector Scaled(TxVector v, double scale) => new TxVector(v.X * scale, v.Y * scale, v.Z * scale);
        private static TxVector Sum(TxVector a, TxVector b) => new TxVector(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    }
}
