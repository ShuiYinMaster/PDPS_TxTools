using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes.Graphics;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed class FencePanelData
    {
        public Guid Id;
        public FencePathNode Hinge;
        public FencePathNode Latch;
        public double Height;
        public bool IsGate;
        public bool IsOpen;
        /// <summary>单开门的铰链位于网片终点（Latch）端时为 true，此时把手在起点端。</summary>
        public bool HingeRight;
        public double JambWidth;
        public bool MarkRed;
        public int FrameArgb;
        public int MeshArgb;
        public string StartSupportId;
        public string EndSupportId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Guid? CornerNeighbourId;
        public string OwnerId;
        public string GroupId;
        public string[] MemberIds;
    }

    internal sealed class FencePanelEdit
    {
        private const string Key = "TxTools.FencePanel";
        private const string PostKey = "TxTools.FencePost";
        private static readonly Color GateRed = Color.FromArgb(210, 30, 40);
        private static readonly TxGraphicsSingleObjectPickParameters PostPick = new TxGraphicsSingleObjectPickParameters();
        private static readonly Regex PanelName = new Regex(@"^Panel_(?:\d+_\d+(?:[ _#-]\d+)?|AutoCorner_[0-9A-F]+|Split_[0-9a-f]+_[12]|Edit_[0-9a-f]+)$", RegexOptions.CultureInvariant);
        private static readonly Regex GeneratedResourceName = new Regex(@"^Fence_\d{8}_\d{6}(?:[ _#-]\d+)?$", RegexOptions.CultureInvariant);
        private const string FenceResourceKey = "TxTools.FenceResource";
        internal TxComponent Owner { get; private set; }
        internal TxGroup Group { get; private set; }
        internal List<TxSolid> Solids { get; private set; }
        internal FencePanelData Data { get; private set; }
        internal TxVector Hinge => OwnerPose(Owner).Transform(Data.Hinge.Point());
        internal TxVector Latch => OwnerPose(Owner).Transform(Data.Latch.Point());
        internal TxVector Center => new TxVector((Hinge.X + Latch.X) / 2, (Hinge.Y + Latch.Y) / 2, Hinge.Z);
        internal bool IsDoubleGate => Data.JambWidth > 0;
        internal double GateWidth => Length(Hinge, Latch) - 2 * Data.JambWidth;
        /// <summary>单开门转轴所在端：默认起点（左开），HingeRight 时为终点（右开）。</summary>
        internal TxVector GateHinge => Data.HingeRight ? Latch : Hinge;

        internal static TxComponent ComponentOf(ITxObject item)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            for (var current = item; current != null; current = current.Collection)
            {
                if (!string.IsNullOrEmpty(current.Id) && !visited.Add(current.Id)) break;
                if (current is TxComponent component) return component;
            }
            return null;
        }

        internal static TxComponent ResolveOwner(ITxObject item) => ResolveOwner(item, null);

        private static TxComponent ResolveOwner(ITxObject item, FencePanelData data)
        {
            var owner = ReadOptional(() => ComponentOf(item));
            if (owner != null || item == null) return owner;
            data = data ?? Read(item);
            if (data != null && (item.Id == data.GroupId || data.MemberIds?.Contains(item.Id) == true))
                owner = FindById(data.OwnerId) as TxComponent;
            if (owner != null) return owner;
            if (item is TxSolid part && IsDoubleGatePart(part))
            {
                var scenePart = FindById(item.Id);
                return ReadOptional(() => ComponentOf(scenePart));
            }
            if (!(item is TxGroup group) || !HasRole(group, "DoubleGate")) return null;
            var owners = Members<TxSolid>(group, false).Concat(Members<TxSolid>(group, true))
                .Select(member => ResolveOwner(member)).Where(component => component != null)
                .GroupBy(component => component.Id).Select(items => items.First()).Take(2).ToList();
            return owners.Count == 1 ? owners[0] : null;
        }

        internal static bool InModeling(TxComponent owner) =>
            ReadOptional(() => owner != null && owner.IsValid() && owner.IsOpenForModeling ? owner : null) != null;

        internal static bool CanEnterModeling(TxComponent owner) =>
            ReadOptional(() => owner != null && owner.IsValid() && owner.CanOpenForModeling ? owner : null) != null;

        internal static bool IsFenceResource(TxComponent owner) =>
            Attribute(owner, FenceResourceKey) != null || ReadOptional(() => FenceDesign.ReadSource(owner)) != null ||
            GeneratedResourceName.IsMatch(owner.Name ?? "") || Owned<TxSolid>(owner).Any(IsCandidate);

        internal static void RegisterResource(TxComponent owner) => owner.SetAttribute(new TxStringAttribute(FenceResourceKey, "1"));

        internal static void RequireModeling(TxComponent owner)
        {
            if (!InModeling(owner)) throw new InvalidOperationException("请先对所选围栏进入建模，再继续编辑。");
        }

        internal static void SetEditingScope(TxComponent owner)
        {
            RequireModeling(owner);
            if (TxApplication.ActiveDocument?.CurrentModelingWorkingSpace?.Id != owner.Id)
            {
                owner.SetModelingScope();
                RequireModeling(owner);
            }
        }

        private static TxStringAttribute Attribute(ITxObject item, string key) =>
            ReadOptional(() => item?.GetAttribute(key) as TxStringAttribute);

        private static FencePanelData Read(ITxObject item)
        {
            var attribute = Attribute(item, Key);
            string value = ReadOptional(() => attribute?.Value);
            return string.IsNullOrWhiteSpace(value) ? null : JsonConvert.DeserializeObject<FencePanelData>(value);
        }

        internal static bool IsCandidate(ITxObject item) => IsPanelCandidate(item) ||
            item is TxSolid && (HasRole(item, "FencePost") || HasRole(item, "FenceBaseplate")) || item is TxGroup && HasRole(item, "Post_");

        internal static bool IsPanelCandidate(ITxObject item) => item is TxGroup &&
            (PanelName.IsMatch(item.Name ?? string.Empty) || HasRole(item, "DoubleGate") || HasRole(item, "Panel_AutoCorner_") || Attribute(item, Key) != null) || item is TxSolid &&
            (HasRole(item, "FenceFrame") || HasRole(item, "FenceMesh") || HasRole(item, "FenceGate") || Attribute(item, Key) != null);

        internal static bool HasRole(ITxObject item, string name) => item.Name?.StartsWith(name, StringComparison.Ordinal) == true;

        private static T ReadOptional<T>(Func<T> read) where T : class
        {
            try { return read(); }
            catch (Exception ex) when (ex is NullReferenceException || ex is TxNotImplementedException || ex is TxInvalidObjectException)
            {
                System.Diagnostics.Trace.WriteLine("[围栏编辑] SDK 读取不可用：" + ex);
                return null;
            }
        }

        private static bool Same(ITxObject a, ITxObject b) => a != null && b != null &&
            (ReferenceEquals(a, b) || !string.IsNullOrEmpty(a.Id) && a.Id == b.Id);

        private static TxTransformation OwnerPose(TxComponent owner)
        {
            var pose = ReadOptional(() =>
            {
                var world = owner.AbsoluteLocation;
                return Finite(world.Translation) ? world : null;
            });
            if (pose != null) return pose;
            var relative = ReadOptional(() => owner.LocationRelativeToWorkingFrame);
            var frame = ReadOptional(() => TxApplication.ActiveDocument?.WorkingFrame);
            if (relative != null && frame != null)
                pose = ReadOptional(() => TxTransformation.Multiply(frame, relative));
            return pose ?? throw new InvalidOperationException("PS 无法读取网片所属资源的坐标，请在当前工程中重新拾取。");
        }

        private static TxObjectList Descendants(ITxObjectCollection collection, Type type, bool recursive)
        {
            var filter = new TxTypeFilter(type);
            return ReadOptional(() => recursive ? collection.GetAllDescendants(filter) : collection.GetDirectDescendants(filter));
        }

        private static IEnumerable<T> Members<T>(ITxObjectCollection collection, bool recursive) where T : class, ITxObject
        {
            var results = Descendants(collection, typeof(T), recursive);
            if (results == null || results.Count == 0) yield break;
            foreach (ITxObject item in results)
                if (item is T match) yield return match;
        }

        internal static List<T> Owned<T>(TxComponent owner) where T : class, ITxObject =>
            Members<T>(owner, false).Concat(Members<T>(owner, true))
                .Where(item => Same(ReadOptional(() => ComponentOf(item)), owner))
                .GroupBy(item => item.Id).Select(items => items.First()).ToList();

        internal static void Register(TxComponent owner, TxGroup group, List<TxSolid> solids, MeshPanelPlacement placement,
            FenceLayout layout, FenceParameters parameters)
        {
            if (solids.Count < 4) return;
            double clearance = parameters.PostWidth / 2 + parameters.PostGap;
            TxVector along = placement.DirAlong;
            double z = layout.GroundZ + parameters.GroundClearance;
            var a = new TxVector(placement.LeftPostCenter.X + clearance * along.X, placement.LeftPostCenter.Y + clearance * along.Y, z);
            var b = new TxVector(a.X + along.X * placement.ActualWidth, a.Y + along.Y * placement.ActualWidth, z);
            Register(owner, group, solids, a, b, new FencePanelData { Height = parameters.MeshHeight });
        }

        internal static FencePanelEdit Register(TxComponent owner, TxGroup group, List<TxSolid> solids,
            TxVector start, TxVector end, FencePanelData data)
        {
            if (data.Id == Guid.Empty) data.Id = Guid.NewGuid();
            var panel = new FencePanelEdit { Owner = owner, Group = group, Solids = solids, Data = data };
            panel.StoreEndpoints(start, end);
            return panel;
        }

        internal static FencePanelEdit Resolve(ITxObject item)
        {
            FencePanelData data = Read(item);
            TxComponent owner = ResolveOwner(item, data);
            if (owner == null) throw new InvalidOperationException("请选择单片围栏的组、边框或薄板。");
            var group = item as TxGroup;
            var pickedSolid = item as TxSolid;
            if (group == null && pickedSolid == null) throw new InvalidOperationException("请拾取单片围栏或其组。");
            if (data?.JambWidth > 0 || HasRole(item, "DoubleGate") || HasRole(item, FenceDoubleGate.Frame) ||
                HasRole(item, FenceDoubleGate.LeftLeaf) || HasRole(item, FenceDoubleGate.RightLeaf))
                return ResolveDoubleGate(item, owner, data);
            if (group != null && data != null && data.OwnerId == owner.Id && data.MemberIds?.Length > 0)
            {
                var memberData = Read(FindById(data.MemberIds[0]));
                if (memberData?.Id == data.Id) data = memberData;
            }

            var solids = ReadRecordedSolids(item, owner, data);
            if (solids == null && data != null)
                solids = Owned<TxSolid>(owner).Where(solid => Read(solid)?.Id == data.Id).ToList();

            if (group == null && data?.GroupId != null && data.OwnerId == owner.Id)
            {
                var recordedGroup = FindById(data.GroupId) as TxGroup;
                if (Same(ReadOptional(() => ComponentOf(recordedGroup)), owner) &&
                    (Read(recordedGroup)?.Id == data.Id || Complete(solids, data)))
                    group = recordedGroup;
            }

            // 已标记的网片可直接按部件记录编辑，SDK 对分组的查询失败也能选片。
            if (!Complete(solids, data))
            {
                if (group == null)
                {
                    var groups = Owned<TxGroup>(owner).Where(candidate => PanelName.IsMatch(candidate.Name ?? string.Empty)
                        && GroupContains(candidate, pickedSolid)).Take(2).ToList();
                    if (groups.Count > 1) throw new InvalidOperationException("该实体属于多个围栏组，请在资源树中选取单片网片组。");
                    group = groups.SingleOrDefault();
                }
                if (group != null)
                {
                    solids = ReadGroupSolids(owner, group);
                    var tagged = solids.Where(solid => HasRole(solid, "FenceFrameBottom") ||
                        HasRole(solid, FenceDoubleGate.Header)).Select(Read).Where(record => record != null).Take(2).ToList();
                    if (tagged.Count == 1 && tagged[0].OwnerId == owner.Id && tagged[0].GroupId == group.Id)
                        data = tagged[0];
                    else data = Read(group) ?? data ?? Read(solids.FirstOrDefault());
                    // PS 可拒绝把五金添加到视图组，门的完整成员由实体记录提供。
                    solids = ReadRecordedSolids(item, owner, data) ?? solids;
                }
            }
            if (!Complete(solids, data) && pickedSolid != null && data == null)
            {
                // 旧版在组成员写入失败时会留下分散实体，仅在几何位置能唯一匹配时恢复。
                solids = RecoverUngrouped(owner, pickedSolid);
                group = null; // 没有完整的 SDK 成员记录，保留场景中的原组。
            }

            if (!Complete(solids, data) ||
                pickedSolid != null && !solids.Any(solid => Same(solid, pickedSolid)))
                throw new InvalidOperationException("没有找到完整且唯一的单片围栏。请在资源树中选择该片的 Panel 组，或拾取完整网片的边框。");
            if (data == null)
            {
                if ((group != null && !PanelName.IsMatch(group.Name ?? string.Empty)) ||
                    solids.Any(s => !HasRole(s, "FenceFrame") && !HasRole(s, "FenceMesh")))
                    throw new InvalidOperationException("该对象没有可识别的围栏网片数据。");
                data = new FencePanelData { Id = Guid.NewGuid() };
            }
            else if (solids.Any(solid => Read(solid)?.Id != data.Id))
                throw new InvalidOperationException("围栏组的成员与网片记录不一致。");
            if (data.Id == Guid.Empty)
                throw new InvalidOperationException("该片围栏的尺寸记录无效。");
            var result = new FencePanelEdit { Owner = owner, Group = group, Solids = solids, Data = data };
            var (hinge, latch, height) = result.ReadSceneBaseline();
            if (!Finite(hinge) || !Finite(latch) || !FenceDesign.IsFinite(height) || height <= 0 ||
                Math.Abs(hinge.Z - latch.Z) > 0.01 || Length(hinge, latch) < 1)
                throw new InvalidOperationException("只支持同一标高的完整网片。");
            // 撤销可能只恢复实体位置。读基线只更新本次编辑的数据，不写入场景属性。
            result.SetLocalEndpoints(hinge, latch);
            result.Data.Height = height;
            return result;
        }

        private static FencePanelEdit ResolveDoubleGate(ITxObject item, TxComponent owner, FencePanelData data)
        {
            var group = item as TxGroup ?? FindById(data?.GroupId) as TxGroup;
            bool FromOwner(FencePanelData record) => record != null && record.Id != Guid.Empty && record.OwnerId == owner.Id &&
                (record.IsGate || record.JambWidth > 0);
            bool ContainsPicked(FencePanelData record) => item is TxGroup ? record.GroupId == item.Id : record.MemberIds?.Contains(item.Id) == true;

            // ID 列表和物理分组可以独立恢复门的关联。部分实体无属性时仍能使用其几何。
            List<TxSolid> ReadGateSolids(FencePanelData record)
            {
                if (!FromOwner(record) || record.MemberIds == null || record.MemberIds.Distinct().Count() != FenceDoubleGate.PartCount)
                    return null;
                var parts = record.MemberIds.Select(id => item.Id == id ? item as TxSolid : FindById(id) as TxSolid).ToList();
                return parts.All(part => part != null && part.IsValid() &&
                    (ReadOptional(() => ComponentOf(part)) is TxComponent component ? Same(component, owner) : true) &&
                    (Read(part) is FencePanelData member ? member.Id == record.Id : true)) &&
                    FenceDoubleGate.HasCompleteGeometry(parts) ? parts : null;
            }

            var solids = FromOwner(data) && ContainsPicked(data) ? ReadGateSolids(data) : null;
            if (solids == null)
            {
                var records = GateAnchors(owner).Select(Read)
                    .Where(record => FromOwner(record) && ContainsPicked(record)).GroupBy(record => record.Id)
                    .Select(recordsForGate => recordsForGate.First()).Take(2).ToList();
                if (records.Count == 1)
                {
                    data = records[0];
                    group = group ?? FindById(data.GroupId) as TxGroup;
                    solids = ReadGateSolids(data);
                }
                if (solids == null && FromOwner(data))
                {
                    // 某些 SDK 表示只能从资源树枚举，ID 查询不能取回所有实体。
                    var members = GateMembers<TxSolid>(owner, IsDoubleGatePart)
                        .Where(part => Read(part)?.Id == data.Id).ToList();
                    if ((item is TxGroup ? ContainsPicked(data) : members.Any(part => Same(part, item))) &&
                        FenceDoubleGate.HasCompleteGeometry(members))
                        solids = members;
                }
                if (solids == null && item is TxSolid picked && (group == null || !GroupContains(group, picked)))
                {
                    var candidates = GateGroups(owner).Where(candidate =>
                        GroupContains(candidate, picked)).Take(2).ToList();
                    group = candidates.Count == 1 ? candidates[0] : null;
                }
                if (solids == null && group != null)
                {
                    var members = ReadGroupSolids(owner, group, allowMissingOwner: true);
                    if ((item is TxGroup || members.Any(part => Same(part, item))) && FenceDoubleGate.HasCompleteGeometry(members))
                    {
                        var header = members.Single(part => HasRole(part, FenceDoubleGate.Header));
                        data = new[] { Read(header), Read(group), data }.FirstOrDefault(FromOwner);
                        if (members.Select(Read).All(record => record == null || (data != null && record.Id == data.Id)))
                            solids = members;
                    }
                }
            }
            if (solids == null)
                throw new InvalidOperationException("双开门部件记录不完整。请选择资源树中的 DoubleGate 组，或拾取门框。");
            if (group != null && (!HasRole(group, "DoubleGate") ||
                ReadOptional(() => ComponentOf(group)) is TxComponent groupOwner && !Same(groupOwner, owner)))
                group = null;
            var result = new FencePanelEdit { Owner = owner, Group = group, Solids = solids,
                Data = data ?? new FencePanelData { Id = Guid.NewGuid() } };
            var (start, end, height, jamb, isOpen) = result.ReadDoubleGateGeometry();
            result.SetLocalEndpoints(start, end);
            result.Data.IsGate = true;
            result.Data.IsOpen = isOpen;
            result.Data.Height = height;
            result.Data.JambWidth = jamb;
            if (data == null)
            {
                result.Data.FrameArgb = PartArgb(solids.First(part => HasRole(part, FenceDoubleGate.Header)), Color.DarkGray);
                result.Data.MeshArgb = PartArgb(solids.First(part => HasRole(part, FenceDoubleGate.LeftLeaf + "Mesh")), Color.DarkGray);
            }
            return result;
        }

        private static int PartArgb(TxSolid part, Color fallback)
        {
            var color = ReadOptional(() => part.Color);
            return color == null ? fallback.ToArgb() : Color.FromArgb(color.Red, color.Green, color.Blue).ToArgb();
        }

        private static ITxObject FindById(string id) => string.IsNullOrEmpty(id) ? null :
            ReadOptional(() => TxApplication.ActiveDocument?.GetObjectById(id));

        private static bool Complete(List<TxSolid> solids, FencePanelData data)
        {
            if (data?.JambWidth > 0) return solids?.Count == FenceDoubleGate.PartCount;
            int hardware = data?.IsGate == true ? 3 : 0;
            return solids != null && solids.Count >= 4 + hardware && solids.Count <= 5 + hardware;
        }

        private static List<TxSolid> ReadRecordedSolids(ITxObject picked, TxComponent owner, FencePanelData data)
        {
            if (data?.MemberIds == null || data.OwnerId != owner.Id || data.MemberIds.Distinct().Count() != data.MemberIds.Length)
                return null;
            var solids = data.MemberIds.Select(id => FindById(id) as TxSolid).ToList();
            return solids.All(solid => solid != null && Read(solid)?.Id == data.Id &&
                (ReadOptional(() => ComponentOf(solid)) is TxComponent component ? Same(component, owner) : true))
                && (picked is TxGroup ? picked.Id == data.GroupId : solids.Any(solid => Same(solid, picked))) ? solids : null;
        }

        internal static bool GroupContains(TxGroup group, TxSolid solid)
        {
            try { if (group.Contains(solid)) return true; }
            catch (Exception ex) when (ex is NullReferenceException || ex is TxNotImplementedException || ex is TxInvalidObjectException)
            { System.Diagnostics.Trace.WriteLine("[围栏编辑] SDK 无法检查组成员：" + ex); }
            return Members<TxSolid>(group, false).Any(member => Same(member, solid)) ||
                Members<TxSolid>(group, true).Any(member => Same(member, solid));
        }

        private static List<TxSolid> ReadGroupSolids(TxComponent owner, TxGroup group, bool allowMissingOwner = false)
        {
            bool OwnedByResource(ITxObject member)
            {
                var component = ReadOptional(() => ComponentOf(member));
                return Same(component, owner) || allowMissingOwner && component == null;
            }
            var members = (Descendants(group, typeof(ITxObject), false) ?? Descendants(group, typeof(ITxObject), true))?
                .Cast<ITxObject>().Where(member => member != null).ToList();
            if (members != null && members.Any(member => !(member is TxSolid) || !OwnedByResource(member)))
                throw new InvalidOperationException("围栏组含有其它对象，无法安全编辑。");
            if (members?.Count > 0) return members.OfType<TxSolid>().ToList();

            var solids = Members<TxSolid>(group, false).Concat(Members<TxSolid>(group, true)).Where(OwnedByResource)
                .GroupBy(member => member.Id).Select(items => items.First()).ToList();
            return solids.Count >= 4 ? solids : Owned<TxSolid>(owner).Where(solid => GroupContains(group, solid)).ToList();
        }

        private static List<TxSolid> RecoverUngrouped(TxComponent owner, TxSolid picked)
        {
            const double positionTolerance = 0.25;
            var geometry = Owned<TxSolid>(owner).Where(solid =>
                    (HasRole(solid, "FenceMesh") || HasRole(solid, "FenceFrame")) && Read(solid) == null)
                .Select(solid => new { Solid = solid, Point = ReadOptional(() => solid.AbsoluteLocation.Translation) })
                .Where(entry => Finite(entry.Point)).ToList();
            var mesh = geometry.Where(entry => HasRole(entry.Solid, "FenceMesh") &&
                (!HasRole(picked, "FenceMesh") || Same(entry.Solid, picked))).ToList();
            var bottom = geometry.Where(entry => HasRole(entry.Solid, "FenceFrameBottom")).ToList();
            var top = geometry.Where(entry => HasRole(entry.Solid, "FenceFrameTop")).ToList();
            var left = geometry.Where(entry => HasRole(entry.Solid, "FenceFrameLeft")).ToList();
            var right = geometry.Where(entry => HasRole(entry.Solid, "FenceFrameRight")).ToList();
            List<TxSolid> found = null;
            foreach (var sheet in mesh)
            foreach (var lower in bottom)
            {
                if (sheet.Point.Z <= lower.Point.Z) continue;
                var uppers = top.Where(entry => Length(entry.Point, lower.Point) <= positionTolerance &&
                    Math.Abs(entry.Point.Z + lower.Point.Z - 2 * sheet.Point.Z) <= positionTolerance).Take(2).ToList();
                if (uppers.Count != 1) continue;

                foreach (var side in left)
                {
                    double radius = side.Point.Z - lower.Point.Z;
                    double distance = Length(side.Point, lower.Point);
                    if (radius < 1 || side.Point.Z >= sheet.Point.Z || Math.Abs(distance - radius) > positionTolerance) continue;
                    double dx = (side.Point.X - lower.Point.X) / distance, dy = (side.Point.Y - lower.Point.Y) / distance;
                    double sx = sheet.Point.X - lower.Point.X, sy = sheet.Point.Y - lower.Point.Y;
                    double halfWidth = sx * dx + sy * dy;
                    // 薄板的创建基点可沿法线偏半个板厚，沿网片长度方向仍在正中。
                    if (halfWidth <= 2 * radius || Math.Abs(sx * dy - sy * dx) > 10.25) continue;
                    double span = 2 * halfWidth - radius;
                    var end = new TxVector(lower.Point.X + dx * span, lower.Point.Y + dy * span, side.Point.Z);
                    var ends = right.Where(entry => Length(entry.Point, end) <= positionTolerance &&
                        Math.Abs(entry.Point.Z - end.Z) <= positionTolerance).Take(2).ToList();
                    if (ends.Count != 1) continue;

                    var candidate = new List<TxSolid> { lower.Solid, uppers[0].Solid, side.Solid, ends[0].Solid, sheet.Solid };
                    if (!candidate.Any(solid => Same(solid, picked))) continue;
                    if (found != null) return null;
                    found = candidate;
                }
            }
            return found;
        }

        private static TxVector ReadRail(IEnumerable<TxSolid> solids, string name)
        {
            var rail = solids.SingleOrDefault(solid => HasRole(solid, name));
            if (rail == null) throw new InvalidOperationException("围栏缺少边框：" + name);
            var position = ReadOptional(() => rail.AbsoluteLocation.Translation);
            if (!Finite(position)) throw new InvalidOperationException("PS 无法读取该网片边框的位置：" + rail.Name);
            return position;
        }

        private static (TxVector Start, TxVector End, double Height) ReadPanelRails(List<TxSolid> solids, string prefix = "Fence")
        {
            TxVector bottom = ReadRail(solids, prefix + "FrameBottom"), top = ReadRail(solids, prefix + "FrameTop");
            TxVector left = ReadRail(solids, prefix + "FrameLeft"), right = ReadRail(solids, prefix + "FrameRight");
            double frame = 2 * (left.Z - bottom.Z), length = Length(left, right);
            if (frame <= 0 || length <= 0 || top.Z <= bottom.Z)
                throw new InvalidOperationException("无法从围栏边框恢复网片尺寸。");
            double z = bottom.Z - frame / 2;
            var end = new TxVector(right.X + (right.X - left.X) * frame / (2 * length),
                right.Y + (right.Y - left.Y) * frame / (2 * length), z);
            return (new TxVector(bottom.X, bottom.Y, z), end, top.Z - bottom.Z + frame);
        }

        private (TxVector Start, TxVector End, double Height, double Jamb, bool IsOpen) ReadDoubleGateGeometry()
        {
            TxVector header = ReadRail(Solids, FenceDoubleGate.Header);
            TxVector left = ReadRail(Solids, FenceDoubleGate.LeftJamb);
            TxVector right = ReadRail(Solids, FenceDoubleGate.RightJamb);
            double span = Length(left, right);
            if (span < 1) throw new InvalidOperationException("无法从双开门门框恢复门洞宽度。");
            var axis = new TxVector((right.X - left.X) / span, (right.Y - left.Y) / span, 0);
            double jamb = 2 * ((left.X - header.X) * axis.X + (left.Y - header.Y) * axis.Y);
            var leafA = ReadPanelRails(Solids, FenceDoubleGate.LeftLeaf);
            var leafB = ReadPanelRails(Solids, FenceDoubleGate.RightLeaf);
            double z = leafA.Start.Z, height = header.Z - z + jamb / 2;
            if (!FenceDesign.IsFinite(jamb) || jamb <= 0 || jamb >= span || !FenceDesign.IsFinite(height) ||
                height <= jamb || Math.Abs(z - leafB.Start.Z) > 0.01)
                throw new InvalidOperationException("双开门门框与门扇的尺寸记录不一致。");

            double Direction((TxVector Start, TxVector End, double Height) leaf) =>
                ((leaf.End.X - leaf.Start.X) * axis.X + (leaf.End.Y - leaf.Start.Y) * axis.Y) / Length(leaf.Start, leaf.End);
            double a = Direction(leafA), b = Direction(leafB);
            bool isOpen = Math.Abs(a) < 0.01 && Math.Abs(b) < 0.01;
            if (!isOpen && !(a > 0.99 && b < -0.99)) isOpen = Data.IsOpen;
            return (new TxVector(left.X - axis.X * jamb / 2, left.Y - axis.Y * jamb / 2, z),
                new TxVector(right.X + axis.X * jamb / 2, right.Y + axis.Y * jamb / 2, z), height, jamb, isOpen);
        }

        internal (TxVector Start, TxVector End, double Height) ReadSceneBaseline()
        {
            if (IsDoubleGate)
            {
                var (a, b, meshHeight, _, _) = ReadDoubleGateGeometry();
                return (a, b, meshHeight);
            }
            var (start, end, height) = ReadPanelRails(Solids);
            if (Data.IsGate && Data.IsOpen)
            {
                // 开门后按铰链端反向旋转回关门位置：左开门端点固定，右开门终点固定。
                if (Data.HingeRight) start = QuarterTurn(end, 1).Transform(start);
                else end = QuarterTurn(start, -1).Transform(end);
            }
            return (start, end, height);
        }

        internal bool SceneBaselineChanged()
        {
            const double tolerance = 0.005;
            if (Solids.Any(solid => !solid.IsValid())) return true;
            if (IsDoubleGate)
            {
                var gate = ReadDoubleGateGeometry();
                return Offset(gate.Start, Hinge) || Offset(gate.End, Latch) || Math.Abs(gate.Height - Data.Height) > tolerance ||
                    Math.Abs(gate.Jamb - Data.JambWidth) > tolerance || gate.IsOpen != Data.IsOpen;
            }
            var (start, end, height) = ReadSceneBaseline();
            return Offset(start, Hinge) || Offset(end, Latch) || Math.Abs(height - Data.Height) > tolerance;

            bool Offset(TxVector a, TxVector b) => Length(a, b) > tolerance || Math.Abs(a.Z - b.Z) > tolerance;
        }

        internal TxVector ReadSceneCenter()
        {
            var (a, b, _) = ReadSceneBaseline();
            return new TxVector((a.X + b.X) / 2, (a.Y + b.Y) / 2, a.Z);
        }

        internal static bool TryPost(ITxObject item, out TxSolid post, out TxVector point,
            IReadOnlyList<TxSolid> ownerParts = null)
        {
            post = item as TxSolid;
            point = null;
            List<TxSolid> members = null;
            if (item is TxGroup group && HasRole(group, "Post_"))
            {
                members = Members<TxSolid>(group, false).Concat(Members<TxSolid>(group, true))
                    .GroupBy(member => member.Id).Select(parts => parts.First()).ToList();
                post = members.FirstOrDefault(s => HasRole(s, "FencePost"));
            }
            else if (post != null && HasRole(post, "FenceBaseplate"))
            {
                var owner = ResolveOwner(post);
                var plate = post;
                var bottom = ReadOptional(() => plate.AbsoluteLocation.Translation);
                if (owner == null || !Finite(bottom)) return false;
                var nearby = Owned<TxSolid>(owner).Where(part => HasRole(part, "FencePost")).Where(part =>
                {
                    var location = ReadOptional(() => part.AbsoluteLocation.Translation);
                    return Finite(location) && Length(location, bottom) <= 0.05 &&
                        location.Z >= bottom.Z - 0.05 && location.Z <= bottom.Z + 50.05;
                }).Take(2).ToList();
                if (nearby.Count != 1) return false;
                post = nearby[0];
                members = new List<TxSolid> { post, plate };
            }
            if (post == null || !HasRole(post, "FencePost")) return false;
            var postOwner = ResolveOwner(post);
            if (postOwner == null) return false;
            var center = post.AbsoluteLocation.Translation;
            double offset = 0;
            if (Attribute(post, PostKey) is TxStringAttribute attribute)
                double.TryParse(attribute.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out offset);
            else
            {
                var baseplate = members?.FirstOrDefault(s => HasRole(s, "FenceBaseplate")) ??
                    FencePlacement.FindBaseplate(ownerParts ?? Owned<TxSolid>(postOwner), center);
                if (baseplate != null) offset = center.Z - baseplate.AbsoluteLocation.Translation.Z;
            }
            point = new TxVector(center.X, center.Y, center.Z - offset);
            return Finite(point);
        }

        internal static void RegisterPost(TxSolid post, double groundZ)
        {
            double offset = post.AbsoluteLocation.Translation.Z - groundZ;
            post.SetAttribute(new TxStringAttribute(PostKey, offset.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
        }

        internal static TxVector PickPost(TxGraphicViewer viewer, Point pixel, out TxSolid post)
        {
            post = null;
            try
            {
                var hit = viewer.PickSingleObject(pixel.X, pixel.Y, PostPick);
                return hit != null && hit.IsValid && TryPost(hit.Object, out post, out TxVector center) ? center : null;
            }
            catch { return null; }
        }

        internal static List<FencePanelEdit> InResource(FencePanelEdit selected, Action<string> log) => InResource(selected.Owner, log, selected);

        private static IEnumerable<T> GateMembers<T>(TxComponent owner, Func<T, bool> isGatePart) where T : class, ITxObject =>
            Members<T>(owner, false).Concat(Members<T>(owner, true)).Where(isGatePart)
                .Where(item => Same(ResolveOwner(item), owner))
                .GroupBy(item => item.Id).Select(items => items.First());

        private static IEnumerable<TxSolid> GateAnchors(TxComponent owner) =>
            GateMembers<TxSolid>(owner, item => HasRole(item, FenceDoubleGate.Header) ||
                HasRole(item, FenceDoubleGate.LeftLeaf + "FrameBottom") || HasRole(item, FenceDoubleGate.RightLeaf + "FrameBottom"));

        private static IEnumerable<TxGroup> GateGroups(TxComponent owner) =>
            GateMembers<TxGroup>(owner, item => HasRole(item, "DoubleGate"));

        private static bool IsDoubleGatePart(TxSolid part) => HasRole(part, FenceDoubleGate.Frame) ||
            HasRole(part, FenceDoubleGate.LeftLeaf) || HasRole(part, FenceDoubleGate.RightLeaf);

        internal static List<FencePanelEdit> InResource(TxComponent owner, Action<string> log, FencePanelEdit selected = null)
            => ReadResourcePanels(owner, log, selected == null ? Enumerable.Empty<FencePanelEdit>() : new[] { selected });

        internal static List<FencePanelEdit> ReadResourcePanels(TxComponent owner, Action<string> log, IEnumerable<FencePanelEdit> selected)
        {
            var panels = selected.ToList();
            var known = new HashSet<string>(panels.SelectMany(panel => panel.Solids).Select(item => item.Id), StringComparer.Ordinal);
            var anchors = Owned<TxSolid>(owner).Where(item => HasRole(item, "FenceFrameBottom")).Cast<ITxObject>()
                .Concat(GateAnchors(owner)).Concat(GateGroups(owner));
            foreach (var anchor in anchors)
            {
                if (known.Contains(anchor.Id)) continue;
                FencePanelEdit panel;
                try { panel = Resolve(anchor); }
                catch (Exception ex) { log?.Invoke("[围栏基线] 无法识别 " + anchor.Name + "：" + ex.Message); continue; }
                if (!Same(panel.Owner, owner)) continue;
                if (panel.Solids.Any(part => known.Contains(part.Id))) continue;
                panels.Add(panel);
                known.UnionWith(panel.Solids.Select(part => part.Id));
                if (panel.Group != null) known.Add(panel.Group.Id);
            }
            return panels;
        }

        internal static List<TxSolid> UnresolvedPanelParts(IEnumerable<TxSolid> solids, IEnumerable<FencePanelEdit> panels)
        {
            var known = new HashSet<string>(panels.SelectMany(panel => panel.Solids).Select(part => part.Id), StringComparer.Ordinal);
            return solids.Where(part => !known.Contains(part.Id) && IsPanelCandidate(part)).ToList();
        }

        internal void StoreEndpoints(TxVector hinge, TxVector latch)
        {
            SetLocalEndpoints(hinge, latch);
            Write();
        }

        private void SetLocalEndpoints(TxVector hinge, TxVector latch)
        {
            TxTransformation inverse = OwnerPose(Owner).Inverse;
            Data.Hinge = new FencePathNode(Guid.Empty, inverse.Transform(hinge));
            Data.Latch = new FencePathNode(Guid.Empty, inverse.Transform(latch));
        }

        internal void StoreEndpoints(TxVector hinge, TxVector latch, string startSupport, string endSupport)
        {
            Data.StartSupportId = startSupport;
            Data.EndSupportId = endSupport;
            StoreEndpoints(hinge, latch);
        }

        internal void ToggleGate(Action<string> log)
        {
            if (!Data.IsGate) throw new InvalidOperationException("请先将网片转为安全门。");
            if (IsDoubleGate)
            {
                var span = new FenceDoubleGate.Span(Hinge, Latch, Data.JambWidth);
                int turn = Data.IsOpen ? -1 : 1;
                var left = QuarterTurn(span.LeftHinge, turn);
                var right = QuarterTurn(span.RightHinge, -turn);
                ApplyPose(part => HasRole(part, FenceDoubleGate.LeftLeaf) ? left : HasRole(part, FenceDoubleGate.RightLeaf) ? right : null,
                    () => Data.IsOpen = !Data.IsOpen, log);
                return;
            }
            TxVector pivot = GateHinge;
            int swing = Data.IsOpen ? -1 : 1;
            // 右开门绕另一端点开启，转向与左开门相反才能开向围栏同一侧。
            if (Data.HingeRight) swing = -swing;
            var rotation = QuarterTurn(pivot, swing);
            ApplyPose(_ => rotation, () => Data.IsOpen = !Data.IsOpen, log);
        }

        private static TxTransformation QuarterTurn(TxVector pivot, int sign) =>
            new TxTransformation(0, -sign, 0, pivot.X + sign * pivot.Y, sign, 0, 0, pivot.Y - sign * pivot.X, 0, 0, 1, 0);

        private void ApplyPose(Func<TxSolid, TxTransformation> change, Action update, Action<string> log)
        {
            var before = Solids.Select(solid => new TxTransformation(solid.AbsoluteLocation)).ToList();
            string saved = JsonConvert.SerializeObject(Data);
            try
            {
                for (int i = 0; i < Solids.Count; i++)
                {
                    TxTransformation rotation = change(Solids[i]);
                    if (rotation != null) Solids[i].AbsoluteLocation = TxTransformation.Multiply(rotation, before[i]);
                }
                update();
                Write();
            }
            catch
            {
                Data = JsonConvert.DeserializeObject<FencePanelData>(saved);
                try
                {
                    for (int i = 0; i < Solids.Count; i++) Solids[i].AbsoluteLocation = before[i];
                    Write();
                }
                catch (Exception ex) { log?.Invoke("[围栏编辑] 恢复几何失败，可在 PS 中撤销。" + ex.Message); }
                throw;
            }
        }

        internal void MakeGate(bool hingeRight, Action<string> log)
        {
            if (Data.IsGate) return;
            TxVector a = Hinge, b = Latch;
            TxVector pivot = hingeRight ? b : a, handleEnd = hingeRight ? a : b;
            double width = Length(a, b);
            double fitting = Math.Min(45, width / 5);
            var batch = new TxTools.Common.SceneCreationBatch();
            var hardware = new List<TxSolid>();
            bool writing = false;
            try
            {
                double dx = (handleEnd.X - pivot.X) / width, dy = (handleEnd.Y - pivot.Y) / width;
                var along = new TxVector(dx, dy, 0);
                AddHardware("FenceGateHinge", new TxVector(pivot.X, pivot.Y, pivot.Z + Data.Height * 0.23), along, fitting, log, batch, hardware);
                AddHardware("FenceGateHinge", new TxVector(pivot.X, pivot.Y, pivot.Z + Data.Height * 0.72), along, fitting, log, batch, hardware);
                AddHardware("FenceGateHandle", new TxVector(handleEnd.X - dx * fitting, handleEnd.Y - dy * fitting,
                    handleEnd.Z + Data.Height * 0.52), along, fitting, log, batch, hardware);
                if (Group != null)
                {
                    try
                    {
                        var members = new TxObjectList();
                        foreach (var solid in hardware) members.Add(solid);
                        Group.AddObjects(members);
                    }
                    catch (Exception ex) { log?.Invoke("[围栏编辑] PS 无法把门五金加入视图组，使用实体记录：" + ex.Message); }
                }
                Solids.AddRange(hardware);
                Data.FrameArgb = PartArgb(Solids.First(solid => HasRole(solid, "FenceFrameBottom")), Color.DarkGray);
                var sheet = Solids.FirstOrDefault(solid => HasRole(solid, "FenceMesh"));
                if (sheet != null) Data.MeshArgb = PartArgb(sheet, Color.DarkGray);
                Data.IsGate = true;
                Data.HingeRight = hingeRight;
                writing = true;
                Write();
            }
            catch
            {
                Data.IsGate = false;
                Data.HingeRight = false;
                foreach (var solid in hardware) Solids.Remove(solid);
                try { batch.RemoveCreated(log); if (writing) Write(); }
                catch (Exception ex) { log?.Invoke("[围栏编辑] 清理门部件失败，可在 PS 中撤销。" + ex.Message); }
                throw;
            }
            try { SetGateRed(true, log); }
            catch (Exception ex) { log?.Invoke("[围栏编辑] 门已转换，PS 未能标红：" + ex.Message); }
        }

        /// <summary>切换单开门铰链端：把铰链和把手镜像到门的另一端，需在关门状态下执行。</summary>
        internal void SetHingeSide(bool hingeRight, Action<string> log)
        {
            if (!Data.IsGate) throw new InvalidOperationException("请先选择安全门。");
            if (IsDoubleGate) throw new InvalidOperationException("双开门的两扇门方向固定，请用左右移动调整位置。");
            if (Data.HingeRight == hingeRight) return;
            if (Data.IsOpen) throw new InvalidOperationException("请先把门关回围栏，再切换左开与右开。");

            TxVector a = Hinge, b = Latch;
            var before = Solids.Select(solid => new TxTransformation(solid.AbsoluteLocation)).ToList();
            var moved = new List<int>();
            bool writing = false;
            try
            {
                for (int i = 0; i < Solids.Count; i++)
                {
                    if (!HasRole(Solids[i], "FenceGateHinge") && !HasRole(Solids[i], "FenceGateHandle")) continue;
                    TxVector point = before[i].Translation;
                    var pose = new TxTransformation(before[i]);
                    pose.Translation = new TxVector(a.X + b.X - point.X, a.Y + b.Y - point.Y, point.Z);
                    Solids[i].AbsoluteLocation = pose;
                    moved.Add(i);
                }
                Data.HingeRight = hingeRight;
                writing = true;
                Write();
            }
            catch
            {
                Data.HingeRight = !hingeRight;
                foreach (int i in moved)
                    try { Solids[i].AbsoluteLocation = before[i]; }
                    catch (Exception ex) { log?.Invoke("[围栏编辑] 无法恢复门五金位置，可在 PS 中撤销。" + ex.Message); }
                if (writing)
                    try { Write(); }
                    catch (Exception ex) { log?.Invoke("[围栏编辑] 无法恢复门的开向记录，可在 PS 中撤销。" + ex.Message); }
                throw;
            }
        }

        internal void SetGateRed(bool markRed, Action<string> log)
        {
            if (!Data.IsGate) throw new InvalidOperationException("请先选择安全门。");
            if (Data.MarkRed == markRed) return;
            if (!markRed && !IsDoubleGate) throw new InvalidOperationException("单开门使用红色标记。");

            var original = Solids.Select(solid => ReadOptional(() => solid.Color)).ToList();
            bool wasRed = Data.MarkRed;
            int painted = 0;
            bool writing = false;
            try
            {
                foreach (var solid in Solids)
                {
                    bool mesh = HasRole(solid, FenceDoubleGate.LeftLeaf + "Mesh") || HasRole(solid, FenceDoubleGate.RightLeaf + "Mesh");
                    var color = markRed ? GateRed : Color.FromArgb(mesh ? Data.MeshArgb : Data.FrameArgb);
                    painted++;
                    if (!AppearanceHelper.TrySetColor(solid, color, log))
                        throw new InvalidOperationException("PS 无法设置门的颜色：" + solid.Name);
                }
                Data.MarkRed = markRed;
                writing = true;
                Write();
            }
            catch
            {
                Data.MarkRed = wasRed;
                for (int i = 0; i < painted; i++)
                {
                    try
                    {
                        if (original[i] == null) throw new InvalidOperationException("PS 未返回原颜色。");
                        Solids[i].Color = original[i];
                    }
                    catch (Exception ex) { log?.Invoke("[围栏编辑] 无法恢复部件颜色，可在 PS 中撤销。" + ex.Message); }
                }
                if (writing)
                    try { Write(); }
                    catch (Exception ex) { log?.Invoke("[围栏编辑] 无法恢复门的颜色记录，可在 PS 中撤销。" + ex.Message); }
                throw;
            }
        }

        private void AddHardware(string name, TxVector location, TxVector along, double size, Action<string> log,
            TxTools.Common.SceneCreationBatch batch, List<TxSolid> hardware)
        {
            var solid = FenceGeometryBuilder.CreateBoxCore(Owner, name, location, new TxVector(0, 0, 1), size, size * 2, size * 2, log, along);
            if (solid == null) throw new InvalidOperationException("创建安全门部件失败。");
            batch.Add(solid);
            hardware.Add(solid);
            AppearanceHelper.TrySetColor(solid, Color.DimGray, log);
        }

        internal static int DeleteSelection(IReadOnlyList<FencePanelEdit> panels, Action<string> log, Action changed,
            bool removeEndPosts = false, TxSolid requiredPost = null)
        {
            var resources = panels.GroupBy(panel => panel.Owner.Id).ToList();
            foreach (var resource in resources) RequireModeling(resource.First().Owner);
            var parts = new HashSet<string>(StringComparer.Ordinal);
            var shared = new Dictionary<string, List<TxSolid>>(StringComparer.Ordinal);
            foreach (var resource in resources)
            {
                SceneUndoScope.EnsureActiveDocument();
                var owner = resource.First().Owner;
                SetEditingScope(owner);
                foreach (TxSolid solid in resource.SelectMany(panel => panel.Solids))
                {
                    if (!solid.IsValid() || !solid.CanBeDeleted)
                        throw new InvalidOperationException($"资源「{owner.Name}」内有失效或锁定的部件，无法删除所选围栏。");
                    if (!parts.Add(solid.Id))
                        throw new InvalidOperationException("所选围栏包含重叠的部件记录，请重新拾取网片或门。");
                }
                var supportParts = UnusedSupports(resource.ToList(), owner, removeEndPosts, log);
                if (requiredPost != null && !supportParts.Any(part => part.Id == requiredPost.Id))
                    throw new InvalidOperationException("无法确认中间柱在合并后失去全部连接，已保留原网片。");
                shared.Add(owner.Id, supportParts);
                foreach (TxSolid solid in supportParts)
                {
                    if (!solid.IsValid() || !solid.CanBeDeleted)
                        throw new InvalidOperationException($"资源「{owner.Name}」内有失效或锁定的共用立柱，无法删除所选围栏。");
                    if (!parts.Add(solid.Id))
                        throw new InvalidOperationException("所选围栏包含重叠的部件记录，请重新拾取网片或门。");
                }
            }

            int removed = 0, completed = 0, postsRemoved = 0;
            try
            {
                foreach (var resource in resources)
                {
                    SceneUndoScope.EnsureActiveDocument();
                    var owner = resource.First().Owner;
                    SetEditingScope(owner);
                    foreach (var panel in resource)
                    {
                        foreach (TxSolid solid in panel.Solids)
                        {
                            SceneUndoScope.EnsureActiveDocument();
                            solid.Delete();
                            removed++;
                        }
                        completed++;
                        RemoveEmptyGroup(panel.Group, log);
                    }
                    var groups = Owned<TxGroup>(owner).Where(group => group.IsValid() && HasRole(group, "Post_")).ToList();
                    foreach (TxSolid solid in shared[owner.Id])
                    {
                        SceneUndoScope.EnsureActiveDocument();
                        var hosting = groups.Where(group => group.IsValid() && GroupContains(group, solid)).ToList();
                        bool post = HasRole(solid, "FencePost");
                        solid.Delete();
                        removed++;
                        if (post) postsRemoved++;
                        foreach (var group in hosting) RemoveEmptyGroup(group, log);
                    }
                }
            }
            catch (Exception ex) when (removed > 0)
            {
                throw new InvalidOperationException($"删除中断，已完整删除 {completed}/{panels.Count} 项（共 {removed} 个部件）。可在 PS 中按 Ctrl+Z 撤销此次删除。", ex);
            }
            finally { if (removed > 0) changed?.Invoke(); }
            return postsRemoved;
        }

        private static List<TxSolid> UnusedSupports(IReadOnlyList<FencePanelEdit> selection, TxComponent owner,
            bool removeEndPosts, Action<string> log)
        {
            var result = new List<TxSolid>();
            if (selection.Count < 2 && !removeEndPosts) return result;
            var solids = Owned<TxSolid>(owner);
            var posts = FencePlacement.ReadPosts(solids);
            if (posts.Count == 0) return result;
            var chosen = new HashSet<FencePanelEdit>(selection);
            var all = ReadResourcePanels(owner, log, selection);
            var unresolved = UnresolvedPanelParts(solids, all);
            var topology = FencePlacement.ReadTopology(all, posts);
            var remaining = topology.Where(panel => !chosen.Contains(panel.Edit)).ToList();
            var deleted = topology.Where(panel => chosen.Contains(panel.Edit)).ToList();
            var unused = posts.Where(post => deleted.Count(panel => FencePlacement.Touches(panel, post.Key)) >= (removeEndPosts ? 1 : 2) &&
                !remaining.Any(panel => FencePlacement.MayTouch(panel, post)) &&
                !FencePlacement.MayTouchUnresolved(unresolved, post.Value)).ToList();
            var retained = posts.Except(unused).ToList();
            result.AddRange(unused.Select(post => post.Key));
            foreach (var post in unused)
            {
                TxSolid plate = FencePlacement.FindBaseplate(solids, post.Value);
                if (plate != null && !result.Any(part => part.Id == plate.Id) &&
                    !retained.Any(other => FencePlacement.IsBaseplateAt(plate, other.Value)))
                    result.Add(plate);
            }
            return result;
        }

        internal static void RemoveEmptyGroup(TxGroup group, Action<string> log)
        {
            try
            {
                if (group != null && group.IsValid() && group.CanBeDeleted && Descendants(group, typeof(ITxObject), false)?.Count == 0)
                    group.Delete();
            }
            catch (Exception ex) { log?.Invoke("[围栏编辑] 无法清理空组：" + ex.Message); }
        }

        internal void DrawPreview(FenceViewport.EditPreview preview, TxVector start, TxVector end, double height)
        {
            if (IsDoubleGate)
            {
                var span = new FenceDoubleGate.Span(start, end, Data.JambWidth);
                double frame = Data.JambWidth;
                var jamb = Solids.First(part => HasRole(part, FenceDoubleGate.LeftJamb));
                double ground = jamb.AbsoluteLocation.Translation.Z;
                double jambHeight = start.Z + height - frame - ground;
                preview.Box(new TxVector(start.X, start.Y, ground), span.Axis, frame, frame, jambHeight);
                preview.Box(FenceDoubleGate.Along(new TxVector(end.X, end.Y, ground), span.Axis, -frame),
                    span.Axis, frame, frame, jambHeight);
                preview.Box(new TxVector(start.X, start.Y, start.Z + height - frame), span.Axis, span.Width, frame, frame);
                double leafHeight = height - frame - FenceDoubleGate.HingeGap;
                preview.Face(span.LeftHinge, FenceDoubleGate.Along(span.LeftHinge, span.LeafAxis(false, Data.IsOpen), span.LeafWidth), leafHeight);
                preview.Face(span.RightHinge, FenceDoubleGate.Along(span.RightHinge, span.LeafAxis(true, Data.IsOpen), span.LeafWidth), leafHeight);
                return;
            }
            if (Data.IsOpen && Data.HingeRight) start = QuarterTurn(end, -1).Transform(start);
            else if (Data.IsOpen) end = QuarterTurn(start, 1).Transform(end);
            preview.Face(start, end, height);
        }

        internal TxManipulator Highlight(TxPhysicalRoot root, bool? hingeAtEnd = null, bool linked = false, bool anchor = false)
        {
            TxVector a = Hinge, b = Latch;
            var preview = root.CreateManipulator(new TxManipulatorCreationData("围栏选片", new TxTransformation()));
            try
            {
                if (anchor)
                    new FenceViewport.EditPreview(preview).Marker(Center, FenceViewport.EditPreview.Fixed, 30);
                if (hingeAtEnd.HasValue)
                {
                    TxVector hinge = hingeAtEnd.Value ? b : a;
                    preview.AddElement(new TxManipulatorSphereElementData(new TxTransformation { Translation = hinge }, 25)
                    { Color = new TxColor(246, 171, 46), Pickable = false });
                }
                void Outline(TxVector start, TxVector end, double height)
                {
                    var up = new TxVector(0, 0, height);
                    var corners = new[] { start, end, Add(end, up), Add(start, up), start };
                    var color = linked ? new TxColor(108, 146, 165) : new TxColor(30, 205, 245);
                    for (int i = 1; i < corners.Length; i++)
                        preview.AddElement(new TxManipulatorLineElementData(new TxTransformation(), corners[i - 1], corners[i])
                        { Color = color, Pickable = false, AlwaysOnTop = true });
                }
                if (Data.IsOpen && IsDoubleGate)
                {
                    var span = new FenceDoubleGate.Span(a, b, Data.JambWidth);
                    TxVector normal = span.LeafAxis(false, true);
                    Outline(span.LeftHinge, FenceDoubleGate.Along(span.LeftHinge, normal, span.LeafWidth), Data.Height - Data.JambWidth - FenceDoubleGate.HingeGap);
                    Outline(span.RightHinge, FenceDoubleGate.Along(span.RightHinge, normal, span.LeafWidth), Data.Height - Data.JambWidth - FenceDoubleGate.HingeGap);
                }
                else
                {
                    if (Data.IsOpen && Data.HingeRight) a = QuarterTurn(b, -1).Transform(a);
                    else if (Data.IsOpen) b = QuarterTurn(a, 1).Transform(b);
                    Outline(a, b, Data.Height);
                }
                preview.Display();
                return preview;
            }
            catch { preview.Delete(); throw; }
        }

        private void Write()
        {
            Data.OwnerId = Owner.Id;
            Data.GroupId = Group?.Id;
            Data.MemberIds = Solids.Select(solid => solid.Id).ToArray();
            string json = JsonConvert.SerializeObject(Data);
            foreach (var solid in Solids) solid.SetAttribute(new TxStringAttribute(Key, json));
            if (Group != null)
            {
                try { Group.SetAttribute(new TxStringAttribute(Key, json)); }
                catch (Exception ex)
                { System.Diagnostics.Trace.WriteLine("[围栏编辑] 组不可写，已保存记录到网片实体：" + ex); }
            }
        }

        internal static double Length(TxVector a, TxVector b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
        private static TxVector Add(TxVector a, TxVector b) => new TxVector(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        private static bool Finite(TxVector point) => point != null && FenceDesign.IsFinite(point.X) &&
            FenceDesign.IsFinite(point.Y) && FenceDesign.IsFinite(point.Z);
    }
}
