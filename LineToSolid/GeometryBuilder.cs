using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;
using TxTools.Common;
using static TxTools.LineToSolid.RouteVectors;

namespace TxTools.LineToSolid
{
    internal sealed class GeometryPath
    {
        internal GeometryPath(List<LineSegment> segments, bool isClosed = false)
        {
            Segments = segments;
            IsClosed = isClosed;
        }

        internal List<LineSegment> Segments { get; }
        internal bool IsClosed { get; }

        internal RoutePath ToRoute()
        {
            var nodes = new List<RoutePoint> { Point(Segments[0].Start) };
            foreach (var segment in Segments) nodes.Add(Point(segment.End));
            bool closed = nodes.Count >= 4 &&
                (IsClosed || (nodes[0] - nodes[nodes.Count - 1]).Length < RoutePath.MinLength);
            if (closed) nodes.RemoveAt(nodes.Count - 1);
            return new RoutePath { Nodes = nodes, Closed = closed };
        }
    }

    public static class GeometryBuilder
    {
        public class BuildResult
        {
            public ITxObject CreatedPart { get; set; }
            public int SuccessCount { get; set; }
            public int FailCount { get; set; }
            public List<string> Messages { get; set; } = new List<string>();
            internal RouteDesign Design { get; set; }
        }

        public static BuildResult BuildForSegments(List<LineSegment> segments, GeometryParams parameters)
        {
            if (segments == null || segments.Count == 0 || parameters == null)
                return new BuildResult { Messages = { "没有可用路径或截面参数。" } };
            var paths = new List<RoutePath>();
            var chain = new List<LineSegment>();
            foreach (var segment in segments)
            {
                if (chain.Count > 0 && (Point(chain.Last().End) - Point(segment.Start)).Length >= RoutePath.MinLength)
                {
                    paths.Add(new GeometryPath(chain).ToRoute());
                    chain = new List<LineSegment>();
                }
                chain.Add(segment);
            }
            paths.Add(new GeometryPath(chain).ToRoute());
            var options = new RouteOptions();
            if (parameters.Section == CrossSectionType.Rectangle) options.Tray = parameters;
            else
            {
                options.Mode = RouteMode.Pipes;
                options.Pipes = parameters;
            }
            return Create(TxApplication.ActiveDocument, paths, options, new SceneCreationBatch(), null);
        }

        internal static BuildResult Create(TxDocument document, IReadOnlyList<RoutePath> paths, RouteOptions options,
            SceneCreationBatch batch, Action<string> log) => Build(document, paths, options, null, batch, log);

        internal static BuildResult Update(TxDocument document, IReadOnlyList<RoutePath> paths, RouteOptions options,
            RouteDesign target, SceneCreationBatch batch, Action<string> log)
        {
            if (target?.Owner == null || !Equals(document.GetObjectById(target.Owner.Id), target.Owner))
                throw new InvalidOperationException("原资源已不可用，请在当前工程重新拾取并载入。");
            return Build(document, paths, options, target, batch, log);
        }

        private static BuildResult Build(TxDocument document, IReadOnlyList<RoutePath> paths, RouteOptions options,
            RouteDesign editing, SceneCreationBatch batch, Action<string> log)
        {
            if (paths.Count == 0) throw new InvalidOperationException("请先确认至少一段路径。");
            if (editing != null && (options.Mode == RouteMode.Both || editing.Part(options.Mode) == null))
                throw new InvalidOperationException("请选择该资源中的线槽或水管作为更新对象。");
            if (options.LockedZ is double z && paths.Any(path => path.Nodes.Any(node => Math.Abs(node.Z - z) > 1e-5)))
                throw new InvalidOperationException("路线包含高于或低于固定 Z 的节点，请重新应用标高锁定。");
            RouteLayout layout = RouteLayout.Plan(paths, options);
            using (var undo = SceneUndoScope.Begin(document, editing == null ? "生成线槽、水管" : "更新线槽、水管"))
            {
                editing?.EnsureCurrent();
                TxGroup previousGroup = editing?.GetOriginalGroup(document, options.Mode);
                IReadOnlyList<TxSolid> previous = editing?.GetOriginalSolids(document, options.Mode, previousGroup)
                    ?? Array.Empty<TxSolid>();
                TxComponent owner = editing?.Owner;
                bool metadataWritten = false, removed = false;
                try
                {
                    undo.EnsureDocument();
                    if (editing == null)
                    {
                        string prefix = string.IsNullOrWhiteSpace(options.Prefix) ? "LTS_Route" : options.Prefix.Trim();
                        owner = document.PhysicalRoot.CreateResource(
                            new TxResourceCreationData($"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}")) as TxComponent;
                        if (owner == null) throw new InvalidOperationException("无法创建线槽、水管资源。");
                        batch.AddNewContainer(owner);
                    }
                    undo.EnsureDocument();
                    if (!owner.IsOpenForModeling || document.CurrentModelingWorkingSpace?.Id != owner.Id)
                    {
                        if (!owner.IsOpenForModeling && !owner.CanOpenForModeling)
                            throw new InvalidOperationException("该资源无法打开进行建模。");
                        owner.SetModelingScope();
                    }
                    undo.EnsureDocument();
                    if (editing != null && (!owner.IsOpenForModeling || document.CurrentModelingWorkingSpace?.Id != owner.Id))
                        throw new InvalidOperationException("无法将建模范围切换到原资源，更新已停止。");

                    string suffix = editing == null ? "" : "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    var trays = new TxObjectList();
                    var pipes = new TxObjectList();
                    CreateSolids(owner, layout, options, batch, suffix, trays, pipes);
                    TxGroup trayGroup = GroupSolids(owner, options.Mode == RouteMode.Tray ? previousGroup : null, "线槽", trays, batch);
                    TxGroup pipeGroup = GroupSolids(owner, options.Mode == RouteMode.Pipes ? previousGroup : null, "水管", pipes, batch);
                    undo.EnsureDocument();
                    editing?.EnsureCurrent();
                    var localPaths = RouteDesign.Map(paths, owner.AbsoluteLocation.Inverse);
                    bool lockElevation = options.LockedZ.HasValue;
                    var tray = trayGroup == null ? null : RouteDesign.CreatePart(localPaths, trays.Cast<ITxObject>().Select(solid => solid.Id), trayGroup.Id, lockElevation);
                    var pipe = pipeGroup == null ? null : RouteDesign.CreatePart(localPaths, pipes.Cast<ITxObject>().Select(solid => solid.Id), pipeGroup.Id, lockElevation);
                    RoutePartDesign replacement = tray ?? pipe;
                    var design = editing == null ? RouteDesign.NewDesign(options, tray, pipe) : editing.ReplacePart(options, replacement);
                    // Keep both sets of IDs recoverable until all replaced solids are removed.
                    var pending = previous.Count == 0 ? design : editing.ReplacePart(options,
                        RouteDesign.CreatePart(localPaths, replacement.SolidIds.Concat(previous.Select(solid => solid.Id)), replacement.GroupId, lockElevation));
                    pending.Save(owner);
                    metadataWritten = true;
                    foreach (var solid in previous)
                    {
                        undo.EnsureDocument();
                        solid.Delete();
                        removed = true;
                    }
                    if (previous.Count > 0)
                    {
                        undo.EnsureDocument();
                        design.Save(owner);
                    }
                    return new BuildResult
                    {
                        CreatedPart = owner, SuccessCount = trays.Count + pipes.Count, Design = design
                    };
                }
                catch (Exception ex)
                {
                    if (!removed)
                    {
                        bool recovered = false;
                        try
                        {
                            undo.EnsureDocument();
                            if (metadataWritten) editing?.RestoreSource();
                            recovered = batch.Count == 0 || batch.RemoveCreated(log);
                        }
                        catch (Exception cleanup) { log?.Invoke("[恢复] " + cleanup.Message); }
                        if (recovered) throw;
                    }
                    throw new InvalidOperationException("场景可能已部分修改，可在 PS 中撤销本次操作。 " + ex.Message, ex);
                }
            }
        }

        private static void CreateSolids(TxComponent owner, RouteLayout layout, RouteOptions options,
            SceneCreationBatch batch, string suffix, TxObjectList trays, TxObjectList pipes)
        {
            TxColor trayColor = RouteAppearance.Tray(options.Tray);
            for (int i = 0; i < layout.Trays.Count; i++)
            {
                var section = layout.Trays[i];
                string name = $"Tray_{i + 1:D4}{suffix}";
                Record(owner, CreateTray(owner, section, name, batch), name, trayColor, trays, batch);
            }
            double radius = options.Pipes.Diameter / 2;
            for (int i = 0; i < layout.Pipes.Count; i++)
            {
                var section = layout.Pipes[i];
                string name = $"Pipe_{section.PipeIndex + 1:D2}_{i + 1:D4}{suffix}";
                TxColor color = RouteAppearance.Pipe(section.PipeIndex);
                SceneUndoScope.EnsureActiveDocument();
                Record(owner, owner.CreateSolidCylinder(new TxCylinderCreationData(name,
                    Vector(section.Start), Vector(section.End), radius)), name, color, pipes, batch);
                if (section.Bend != null)
                    CreateBend(owner, section.Bend, radius, name + "_Bend", color, pipes, batch);
            }
        }

        private static TxGroup GroupSolids(TxComponent owner, TxGroup group, string name, TxObjectList solids, SceneCreationBatch batch)
        {
            if (solids.Count == 0) return null;
            SceneUndoScope.EnsureActiveDocument();
            if (group == null)
            {
                var names = new HashSet<string>(owner.GetDirectDescendants(new TxTypeFilter(typeof(TxGroup)))
                    .Cast<ITxObject>().Select(obj => obj.Name), StringComparer.OrdinalIgnoreCase);
                string title = name;
                for (int i = 2; names.Contains(title); i++) title = $"{name} ({i})";
                group = owner.CreateGroup(new TxGroupCreationData(title, owner.AbsoluteLocation));
                if (group == null) throw new InvalidOperationException($"无法创建「{name}」分组。");
                batch.AddNewContainer(group);
            }

            var members = solids.Cast<TxSolid>().ToList();
            var poses = members.Select(solid => new TxTransformation(solid.AbsoluteLocation)).ToList();
            SceneUndoScope.EnsureActiveDocument();
            group.AddObjects(solids);
            for (int i = 0; i < members.Count; i++)
            {
                SceneUndoScope.EnsureActiveDocument();
                var solid = members[i];
                if (!group.Contains(solid)) throw new InvalidOperationException($"无法将「{solid.Name}」加入「{name}」分组。");
                if (!poses[i].Equals(solid.AbsoluteLocation)) solid.AbsoluteLocation = poses[i];
            }
            return group;
        }

        private static TxSolid CreateTray(TxComponent owner, TraySection section, string name, SceneCreationBatch batch)
        {
            SceneUndoScope.EnsureActiveDocument();
            if (section.Base.Length == 1)
            {
                RoutePoint axis = section.VerticalEnd - section.Base[0];
                var location = new TxTransformation(Vector(section.Base[0]), Vector(axis.Unit()));
                return owner.CreateSolidBox(new TxBoxCreationData(name, location,
                    new TxVector(section.Width, section.Height, axis.Length), new TxVector()));
            }

            var outline = new ArrayList(section.ClosedLocalOutline().Select(Vector).ToArray());
            var profile = owner.CreatePolyline(new TxPolylineCreationData(name + "_Profile", outline));
            if (profile == null) throw new InvalidOperationException($"无法创建 {name} 的线槽截面。");
            batch.Add(profile);
            SceneUndoScope.EnsureActiveDocument();
            var solid = owner.CreateSolidByExtrude(new TxSolidByExtrudeCreationData(name, profile.AbsoluteLocation,
                profile, Vector(RoutePoint.Up), section.Height));
            if (solid == null) throw new InvalidOperationException($"无法拉伸「{name}」的线槽截面。");
            batch.Add(solid);
            SceneUndoScope.EnsureActiveDocument();
            // Translate the extruded local outline back to the section's world position.
            var pose = new TxTransformation(solid.AbsoluteLocation);
            pose.Translation = Vector(Point(pose.Translation) + section.Anchor);
            solid.AbsoluteLocation = pose;
            SceneUndoScope.EnsureActiveDocument();
            profile.Delete();
            return solid;
        }

        private static void CreateBend(TxComponent owner, PipeBend bend, double radius, string name, TxColor color,
            TxObjectList pipes, SceneCreationBatch batch)
        {
            SceneUndoScope.EnsureActiveDocument();
            var radial = bend.Start - bend.Center;
            var arc = owner.CreateArc(new TxArcCreationData(name + "_Guide")
            {
                Center = Vector(bend.Center), Normal = Vector(bend.Normal), StartVector = Vector(radial.Unit()),
                Radius = radial.Length, StartAngle = 0, EndAngle = bend.Angle
            });
            if (arc == null) throw new InvalidOperationException($"无法创建 {name} 的弧线。");
            batch.Add(arc);
            SceneUndoScope.EnsureActiveDocument();
            var circle = owner.CreateCircle(new TxCircleCreationData(name + "_Profile", Vector(bend.Start),
                Vector(bend.Tangent), radius));
            if (circle == null) throw new InvalidOperationException($"无法创建 {name} 的圆截面。");
            batch.Add(circle);
            SceneUndoScope.EnsureActiveDocument();
            var sweep = new TxSolidSweepCreationData(name, new TxTransformation(), arc,
                new[] { new TxSolidSweepCreationData.TxProfile(circle, Vector(bend.Start)) });
            Record(owner, owner.CreateSolidBySweep(sweep), name, color, pipes, batch);
            SceneUndoScope.EnsureActiveDocument();
            circle.Delete();
            arc.Delete();
        }

        private static void Record(TxComponent owner, TxSolid solid, string name, TxColor color, TxObjectList solids, SceneCreationBatch batch)
        {
            if (solid == null) throw new InvalidOperationException($"创建 {name} 失败。");
            batch.Add(solid);
            SceneUndoScope.EnsureActiveDocument();
            if (!Equals(solid.Collection, owner))
                throw new InvalidOperationException($"实体「{name}」未创建在指定资源内。");
            solid.Color = color;
            solids.Add(solid);
        }
    }
}
