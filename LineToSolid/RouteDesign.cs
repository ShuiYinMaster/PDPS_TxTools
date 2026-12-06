using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Tecnomatix.Engineering;

namespace TxTools.LineToSolid
{
    internal sealed class RoutePartDesign
    {
        public List<RoutePath> Paths;
        public List<string> SolidIds;
        public string GroupId;
        public bool LockElevation;
    }

    internal sealed class RouteDesign
    {
        private const int CurrentVersion = 2;
        private const string AttributeName = "TxTools.LineToSolid.Route";

        public int Version;
        public RouteOptions Options;
        public RoutePartDesign Tray, Pipes;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] private List<RoutePath> Paths { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] private List<string> SolidIds { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] private string TrayGroupId { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] private string PipeGroupId { get; set; }

        internal TxComponent Owner { get; private set; }
        private string Source { get; set; }
        private TxTransformation _loadedPose;

        internal static RouteDesign Load(ITxObject selection, TxDocument document)
        {
            for (var obj = selection; obj != null; obj = obj.Collection)
            {
                if (!(obj is TxComponent owner) || !(Read(owner) is string source)) continue;
                var design = JsonConvert.DeserializeObject<RouteDesign>(source);
                if (design == null || (design.Version != 1 && design.Version != CurrentVersion) || design.Options == null)
                    throw new InvalidOperationException("该资源保存的线槽、水管数据无效或版本不受支持。");
                design.Options.Validate();
                design.Owner = owner;
                design.Source = source;
                design._loadedPose = new TxTransformation(owner.AbsoluteLocation);
                if (design.Version == 1) design.MigrateLegacy(document);
                design.Validate();
                return design;
            }
            throw new InvalidOperationException("请选择带有已保存路径的线槽、水管资源或其实体。旧版资源可从原始基线重新生成。");
        }

        internal RoutePartDesign Part(RouteMode mode) => mode == RouteMode.Tray ? Tray : Pipes;

        internal List<RoutePath> GetWorldPaths(RouteMode mode) => Map(Part(mode).Paths, _loadedPose);

        internal RouteOptions EditOptions(RouteMode mode, IReadOnlyList<RoutePath> paths)
        {
            var options = Options.Copy();
            double firstZ = paths[0].Nodes[0].Z;
            options.LockedZ = Part(mode).LockElevation && paths.All(path => path.Nodes.All(node => Math.Abs(node.Z - firstZ) < 1e-5))
                ? (double?)firstZ : null;
            return options;
        }

        internal RouteMode ModeForSelection(ITxObject picked)
        {
            for (var obj = picked; obj != null && !Equals(obj, Owner); obj = obj.Collection)
                if (Pipes != null && (obj.Id == Pipes.GroupId || Pipes.SolidIds.Contains(obj.Id))) return RouteMode.Pipes;
            return Tray != null ? RouteMode.Tray : RouteMode.Pipes;
        }

        private void MigrateLegacy(TxDocument document)
        {
            if (Paths == null || SolidIds == null || SolidIds.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("该资源保存的旧版路径数据不完整。");
            var trays = new List<string>();
            var pipes = new List<string>();
            if (Options.Mode == RouteMode.Both)
            {
                var trayGroup = ResolveGroup(document, TrayGroupId);
                var pipeGroup = ResolveGroup(document, PipeGroupId);
                foreach (string id in SolidIds.Distinct(StringComparer.Ordinal))
                {
                    var obj = document.GetObjectById(id);
                    if (obj == null) continue;
                    if (!(obj is TxSolid solid))
                        throw new InvalidOperationException("旧版资源包含无效的生成实体记录。");
                    RouteMode mode = ClassifyLegacySolid(Membership(trayGroup, solid), Membership(pipeGroup, solid), solid.Name);
                    (mode == RouteMode.Tray ? trays : pipes).Add(id);
                }
            }
            else (Options.Mode == RouteMode.Tray ? trays : pipes).AddRange(SolidIds);

            if (Options.Mode != RouteMode.Pipes)
                Tray = CreatePart(Paths, trays, TrayGroupId, false);
            if (Options.Mode != RouteMode.Tray)
                Pipes = CreatePart(Paths, pipes, PipeGroupId, false);
        }

        internal static RouteMode ClassifyLegacySolid(bool inTrayGroup, bool inPipeGroup, string name)
        {
            if (inTrayGroup != inPipeGroup) return inTrayGroup ? RouteMode.Tray : RouteMode.Pipes;
            if (!inTrayGroup && !string.IsNullOrEmpty(name))
            {
                if (name.StartsWith("Tray_", StringComparison.Ordinal)) return RouteMode.Tray;
                if (name.StartsWith("Pipe_", StringComparison.Ordinal)) return RouteMode.Pipes;
            }
            throw new InvalidOperationException("无法识别旧版实体属于线槽还是水管，请检查资源分组。");
        }

        private static bool Membership(TxGroup group, TxSolid solid) =>
            group != null && (Equals(group, solid.Collection) || group.Contains(solid));

        private void Validate()
        {
            if ((Tray != null) != (Options.Mode != RouteMode.Pipes) ||
                (Pipes != null) != (Options.Mode != RouteMode.Tray))
                throw new InvalidOperationException("资源中的线槽、水管记录与生成内容不一致。");
            ValidatePart(Tray);
            ValidatePart(Pipes);
            if (Tray != null && Pipes != null &&
                ((!string.IsNullOrEmpty(Tray.GroupId) && Tray.GroupId == Pipes.GroupId) ||
                 Tray.SolidIds.Intersect(Pipes.SolidIds, StringComparer.Ordinal).Any()))
                throw new InvalidOperationException("同一分组或实体同时属于线槽和水管。");
        }

        private static void ValidatePart(RoutePartDesign part)
        {
            if (part == null) return;
            if (part.Paths == null || part.Paths.Count == 0 || part.SolidIds == null ||
                part.SolidIds.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("资源中的路线或实体记录不完整。");
            foreach (var path in part.Paths)
            {
                if (path == null) throw new InvalidOperationException("保存的路径为空。");
                path.Validate();
            }
        }

        internal static RoutePartDesign CreatePart(List<RoutePath> localPaths, IEnumerable<string> solidIds, string groupId, bool lockElevation)
        {
            if (localPaths.Any(path => path?.Nodes == null))
                throw new InvalidOperationException("保存的路径为空。");
            return new RoutePartDesign
            {
                Paths = localPaths.Select(path => new RoutePath { Nodes = path.Nodes.ToList(), Closed = path.Closed }).ToList(),
                SolidIds = solidIds.Distinct(StringComparer.Ordinal).ToList(),
                GroupId = groupId,
                LockElevation = lockElevation
            };
        }

        internal static RouteDesign NewDesign(RouteOptions options, RoutePartDesign tray, RoutePartDesign pipes) =>
            new RouteDesign { Version = CurrentVersion, Options = options.Copy(), Tray = tray, Pipes = pipes };

        internal RouteDesign ReplacePart(RouteOptions options, RoutePartDesign part)
        {
            var settings = new RouteOptions
            {
                Mode = Options.Mode,
                Tray = options.Mode == RouteMode.Tray ? options.Tray : Options.Tray,
                Pipes = options.Mode == RouteMode.Pipes ? options.Pipes : Options.Pipes,
                Sagitta = Options.Sagitta, Snap = options.Snap, Orthogonal = options.Orthogonal, Snap45 = options.Snap45
            };
            return options.Mode == RouteMode.Tray ? NewDesign(settings, part, Pipes) : NewDesign(settings, Tray, part);
        }

        internal void Save(TxComponent owner)
        {
            Validate();
            var pose = new TxTransformation(owner.AbsoluteLocation);
            string source = JsonConvert.SerializeObject(this);
            Write(owner, source);
            Owner = owner;
            Source = source;
            _loadedPose = pose;
        }

        internal TxGroup GetOriginalGroup(TxDocument document, RouteMode mode) => ResolveGroup(document, Part(mode)?.GroupId);

        private TxGroup ResolveGroup(TxDocument document, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            ITxObject obj = document.GetObjectById(id);
            if (obj == null) return null;
            if (!(obj is TxGroup group) || !Equals(group.Collection, Owner))
                throw new InvalidOperationException("原有分组的归属已改变，请检查资源后重新载入。");
            return group;
        }

        internal IReadOnlyList<TxSolid> GetOriginalSolids(TxDocument document, RouteMode mode, TxGroup group)
        {
            var solids = new List<TxSolid>();
            foreach (string id in Part(mode).SolidIds.Distinct(StringComparer.Ordinal))
            {
                ITxObject obj = document.GetObjectById(id);
                if (obj == null) continue;
                if (!(obj is TxSolid solid) || (!Equals(solid.Collection, Owner) && !Membership(group, solid)))
                    throw new InvalidOperationException("原有实体的归属已改变，请检查资源后重新载入。");
                solids.Add(solid);
            }
            return solids;
        }

        internal void EnsureCurrent()
        {
            if (!Owner.IsValid() || Read(Owner) != Source)
                throw new InvalidOperationException("资源的路径数据已变化，请重新载入再编辑。");
            var pose = Owner.AbsoluteLocation;
            foreach (var probe in new[] { new TxVector(), new TxVector(1000, 0, 0),
                         new TxVector(0, 1000, 0), new TxVector(0, 0, 1000) })
            {
                var difference = RouteVectors.Point(pose.Transform(probe)) - RouteVectors.Point(_loadedPose.Transform(probe));
                if (difference.Length > 0.001)
                    throw new InvalidOperationException("资源已移动，请重新载入再编辑。");
            }
        }

        internal void RestoreSource() => Write(Owner, Source);

        private static string Read(TxComponent owner) => (owner.GetAttribute(AttributeName) as TxStringAttribute)?.Value;
        private static void Write(TxComponent owner, string source) => owner.SetAttribute(new TxStringAttribute(AttributeName, source));

        internal static List<RoutePath> Map(IEnumerable<RoutePath> paths, TxTransformation transform)
        {
            var result = new List<RoutePath>();
            foreach (var path in paths)
            {
                var mapped = new RoutePath
                {
                    Closed = path.Closed,
                    Nodes = path.Nodes.Select(node => RouteVectors.Point(transform.Transform(RouteVectors.Vector(node)))).ToList()
                };
                mapped.Validate();
                result.Add(mapped);
            }
            return result;
        }
    }

    internal static class RouteVectors
    {
        internal static TxVector Vector(RoutePoint point) => new TxVector(point.X, point.Y, point.Z);
        internal static RoutePoint Point(TxVector vector) => new RoutePoint(vector.X, vector.Y, vector.Z);
    }
}
