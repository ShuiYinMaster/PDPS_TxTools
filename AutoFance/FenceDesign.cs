using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Tecnomatix.Engineering;

namespace TxTools.FenceBuilder
{
    internal sealed class FencePathNode
    {
        public Guid Id;
        public double X;
        public double Y;
        public double Z;

        internal FencePathNode() { }

        internal FencePathNode(Guid id, TxVector point)
        {
            Id = id;
            X = point.X;
            Y = point.Y;
            Z = point.Z;
        }

        internal TxVector Point() => new TxVector(X, Y, Z);
    }

    internal sealed class FencePath
    {
        public List<FencePathNode> Nodes = new List<FencePathNode>();
        public bool IsClosed;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string StartPostId;
        internal TxSolid StartPost;
        internal readonly Dictionary<Guid, TxSolid> PickedPosts = new Dictionary<Guid, TxSolid>();

        internal bool CanBuild => Nodes.Count >= (IsClosed ? 3 : 2);
    }

    internal sealed class FenceDesign
    {
        private const int CurrentVersion = 2;
        private const string AttributeName = "TxTools.FenceDesign";

        public int Version;
        public List<FencePath> Paths;
        [JsonProperty("Nodes", NullValueHandling = NullValueHandling.Ignore)]
        private List<FencePathNode> LegacyNodes { get; set; }
        [JsonProperty("IsClosed", DefaultValueHandling = DefaultValueHandling.Ignore)]
        private bool LegacyIsClosed { get; set; }
        public FenceParameters Parameters;
        internal TxComponent Owner { get; private set; }
        internal string Source { get; private set; }
        internal TxTransformation OwnerPose { get; private set; }

        internal static string ReadSource(TxComponent owner) => (owner.GetAttribute(AttributeName) as TxStringAttribute)?.Value;

        internal static BaseSegmentChain CreateChain(IReadOnlyList<FencePathNode> nodes, double groundZ,
            bool closed, TxVector candidate = null)
        {
            var chain = new BaseSegmentChain { FeatureName = "绘制路径", GroundZ = groundZ, IsClosed = closed };
            for (int i = 1; i < nodes.Count; i++)
                AddSegment(chain, nodes[i - 1].Point(), nodes[i].Point());
            if (closed && nodes.Count >= 3)
                AddSegment(chain, nodes[nodes.Count - 1].Point(), nodes[0].Point());
            else if (candidate != null && nodes.Count > 0)
                AddSegment(chain, nodes[nodes.Count - 1].Point(), candidate);
            return chain;
        }

        private static void AddSegment(BaseSegmentChain chain, TxVector start, TxVector end)
        {
            chain.Segments.Add(new BaseSegment { Start = start, End = end, SegmentIndexInFeature = chain.Segments.Count });
        }

        internal static void Save(TxComponent owner, IReadOnlyList<FencePath> worldPaths, FenceParameters parameters)
        {
            var toLocal = owner.AbsoluteLocation.Inverse;
            var design = new FenceDesign
            {
                Version = CurrentVersion,
                Paths = new List<FencePath>(worldPaths.Count),
                Parameters = parameters
            };
            foreach (FencePath path in worldPaths)
            {
                if (!path.CanBuild) continue;
                var localPath = new FencePath { IsClosed = path.IsClosed, StartPostId = path.StartPost?.Id ?? path.StartPostId };
                foreach (FencePathNode node in path.Nodes)
                    localPath.Nodes.Add(new FencePathNode(node.Id, toLocal.Transform(node.Point())));
                design.Paths.Add(localPath);
            }
            owner.SetAttribute(new TxStringAttribute(AttributeName, JsonConvert.SerializeObject(design)));
        }

        internal static FenceDesign Load(ITxObject selection)
        {
            for (ITxObject obj = selection; obj != null; obj = obj.Collection)
            {
                if (!(obj is TxComponent owner) || !(obj.GetAttribute(AttributeName) is TxStringAttribute attribute))
                    continue;

                string source = attribute.Value;
                var design = JsonConvert.DeserializeObject<FenceDesign>(source);
                if (design == null || (design.Version != 1 && design.Version != CurrentVersion) || design.Parameters == null)
                    throw new InvalidOperationException("该资源的围栏路径数据无效或版本不受支持。");
                if (design.Version == 1)
                    design.Paths = new List<FencePath> { new FencePath { Nodes = design.LegacyNodes, IsClosed = design.LegacyIsClosed } };
                if (design.Paths == null || design.Paths.Count == 0)
                    throw new InvalidOperationException("该资源没有可载入的围栏路径。");

                var toWorld = owner.AbsoluteLocation;
                design.Owner = owner;
                design.Source = source;
                design.OwnerPose = new TxTransformation(toWorld);
                var ids = new HashSet<Guid>();
                double? groundZ = null;
                foreach (FencePath path in design.Paths)
                {
                    if (path == null || path.Nodes == null || !path.CanBuild)
                        throw new InvalidOperationException("该资源包含不完整的围栏路径。");
                    if (!string.IsNullOrEmpty(path.StartPostId))
                        path.StartPost = TxApplication.ActiveDocument.GetObjectById(path.StartPostId) as TxSolid;
                    for (int i = 0; i < path.Nodes.Count; i++)
                    {
                        FencePathNode node = path.Nodes[i];
                        if (node == null || node.Id == Guid.Empty || !ids.Add(node.Id))
                            throw new InvalidOperationException("围栏路径节点标识无效。");
                        TxVector point = toWorld.Transform(node.Point());
                        if (!IsFinite(point.X) || !IsFinite(point.Y) || !IsFinite(point.Z))
                            throw new InvalidOperationException("围栏路径包含无效坐标。");
                        if (!groundZ.HasValue) groundZ = point.Z;
                        if (Math.Abs(point.Z - groundZ.Value) > 0.01)
                            throw new InvalidOperationException("此版本仅支持同一标高的水平围栏路径。");
                        path.Nodes[i] = new FencePathNode(node.Id, new TxVector(point.X, point.Y, groundZ.Value));
                    }
                }

                TxVector origin = toWorld.Transform(new TxVector(0, 0, 0));
                TxVector up = toWorld.Transform(new TxVector(0, 0, 1));
                if (Math.Abs(up.X - origin.X) > 1e-6 || Math.Abs(up.Y - origin.Y) > 1e-6 ||
                    Math.Abs(up.Z - origin.Z - 1) > 1e-6)
                    throw new InvalidOperationException("此版本仅支持保持竖直方向的围栏资源。");

                return design;
            }
            throw new InvalidOperationException("请选择通过交互绘制生成的围栏资源或其几何。");
        }

        internal static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
