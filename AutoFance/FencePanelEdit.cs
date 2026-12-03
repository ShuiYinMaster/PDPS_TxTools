using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes.Graphics;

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
        public double JambWidth;
        public bool MarkRed;
        public int FrameArgb;
        public int MeshArgb;
        public string StartSupportId;
        public string EndSupportId;
        public string OwnerId;
        public string GroupId;
        public string[] MemberIds;
    }

    internal sealed class FencePanelEdit
    {
        private const string Key = "TxTools.FencePanel";
        private const string PostKey = "TxTools.FencePost";
        private static readonly TxGraphicsSingleObjectPickParameters PostPick = new TxGraphicsSingleObjectPickParameters();
        private static readonly Regex PanelName = new Regex(@"^Panel_\d+_\d+(?:[ _#-]\d+)?$", RegexOptions.CultureInvariant);
        internal TxComponent Owner { get; private set; }
        internal TxGroup Group { get; private set; }
        internal List<TxSolid> Solids { get; private set; }
        internal FencePanelData Data { get; private set; }
        internal TxVector Hinge => OwnerPose(Owner).Transform(Data.Hinge.Point());
        internal TxVector Latch => OwnerPose(Owner).Transform(Data.Latch.Point());
        internal TxVector Center => new TxVector((Hinge.X + Latch.X) / 2, (Hinge.Y + Latch.Y) / 2, Hinge.Z);
        internal bool IsDoubleGate => Data.JambWidth > 0;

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
            (PanelName.IsMatch(item.Name ?? string.Empty) || HasRole(item, "DoubleGate") || Attribute(item, Key) != null) || item is TxSolid &&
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
            data.Id = Guid.NewGuid();
            var panel = new FencePanelEdit { Owner = owner, Group = group, Solids = solids, Data = data };
            panel.StoreEndpoints(start, end);
            return panel;
        }

        internal static FencePanelEdit Resolve(ITxObject item)
        {
            FencePanelData data = Read(item);
            TxComponent owner = ReadOptional(() => ComponentOf(item));
            if (owner == null && data != null && (item.Id == data.GroupId || data.MemberIds?.Contains(item.Id) == true))
                owner = FindById(data.OwnerId) as TxComponent;
            if (owner == null) throw new InvalidOperationException("请选择单片围栏的组、边框或薄板。");
            var group = item as TxGroup;
            var pickedSolid = item as TxSolid;
            if (group == null && pickedSolid == null) throw new InvalidOperationException("请拾取单片围栏或其组。");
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
                if (Same(ReadOptional(() => ComponentOf(recordedGroup)), owner) && Read(recordedGroup)?.Id == data.Id)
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
                    data = Read(group) ?? data ?? Read(solids.FirstOrDefault());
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
                data = RecoverLegacy(owner, solids);
            }
            else if (solids.Any(solid => Read(solid)?.Id != data.Id))
                throw new InvalidOperationException("围栏组的成员与网片记录不一致。");
            if (data.Id == Guid.Empty || data.Hinge == null || data.Latch == null || !FenceDesign.IsFinite(data.Height) || data.Height <= 0)
                throw new InvalidOperationException("该片围栏的尺寸记录无效。");
            var result = new FencePanelEdit { Owner = owner, Group = group, Solids = solids, Data = data };
            TxVector hinge = result.Hinge, latch = result.Latch;
            if (!Finite(hinge) || !Finite(latch) || Math.Abs(hinge.Z - latch.Z) > 0.01 || Length(hinge, latch) < 1)
                throw new InvalidOperationException("只支持同一标高的完整网片。");
            return result;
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

        private static List<TxSolid> ReadGroupSolids(TxComponent owner, TxGroup group)
        {
            var members = (Descendants(group, typeof(ITxObject), false) ?? Descendants(group, typeof(ITxObject), true))?
                .Cast<ITxObject>().Where(member => member != null).ToList();
            if (members != null && members.Any(member => !(member is TxSolid) || !Same(ReadOptional(() => ComponentOf(member)), owner)))
                throw new InvalidOperationException("围栏组含有其它对象，无法安全编辑。");
            if (members?.Count > 0) return members.OfType<TxSolid>().ToList();

            var solids = Members<TxSolid>(group, false).Concat(Members<TxSolid>(group, true))
                .Where(member => Same(ReadOptional(() => ComponentOf(member)), owner))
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

        private static FencePanelData RecoverLegacy(TxComponent owner, List<TxSolid> solids)
        {
            TxVector Rail(string name)
            {
                var rail = solids.SingleOrDefault(solid => HasRole(solid, name));
                if (rail == null) throw new InvalidOperationException("旧围栏缺少可识别的边框。");
                var position = ReadOptional(() => rail.AbsoluteLocation.Translation);
                if (!Finite(position)) throw new InvalidOperationException("PS 无法读取该网片边框的位置：" + rail.Name);
                return position;
            }
            TxVector bottom = Rail("FenceFrameBottom"), top = Rail("FenceFrameTop");
            TxVector left = Rail("FenceFrameLeft"), right = Rail("FenceFrameRight");
            double frame = 2 * (left.Z - bottom.Z), length = Length(left, right);
            if (frame <= 0 || length <= 0 || top.Z <= bottom.Z)
                throw new InvalidOperationException("无法从旧围栏边框恢复网片尺寸。");
            double z = bottom.Z - frame / 2;
            var end = new TxVector(right.X + (right.X - left.X) * frame / (2 * length),
                right.Y + (right.Y - left.Y) * frame / (2 * length), z);
            var inverse = OwnerPose(owner).Inverse;
            return new FencePanelData { Id = Guid.NewGuid(), Height = top.Z - bottom.Z + frame,
                Hinge = new FencePathNode(Guid.Empty, inverse.Transform(new TxVector(bottom.X, bottom.Y, z))),
                Latch = new FencePathNode(Guid.Empty, inverse.Transform(end)) };
        }

        internal static bool TryPost(ITxObject item, out TxSolid post, out TxVector point)
        {
            post = item as TxSolid;
            point = null;
            List<TxSolid> members = null;
            if (item is TxGroup group && HasRole(group, "Post_"))
            {
                members = Members<TxSolid>(group, false).ToList();
                post = members.FirstOrDefault(s => HasRole(s, "FencePost"));
            }
            if (post == null || !HasRole(post, "FencePost") || ComponentOf(post) == null) return false;
            var center = post.AbsoluteLocation.Translation;
            double offset = 0;
            if (Attribute(post, PostKey) is TxStringAttribute attribute)
                double.TryParse(attribute.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out offset);
            else if (members?.FirstOrDefault(s => HasRole(s, "FenceBaseplate")) is TxSolid baseplate)
                offset = center.Z - baseplate.AbsoluteLocation.Translation.Z;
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

        internal static List<FencePanelEdit> InResource(TxComponent owner, Action<string> log, FencePanelEdit selected = null)
        {
            var panels = new List<FencePanelEdit>();
            var known = new HashSet<string>(StringComparer.Ordinal);
            if (selected != null)
            {
                panels.Add(selected);
                known.UnionWith(selected.Solids.Select(item => item.Id));
            }
            foreach (TxSolid solid in Owned<TxSolid>(owner).Where(item => HasRole(item, "FenceFrameBottom") ||
                HasRole(item, FenceDoubleGate.Header)))
            {
                if (known.Contains(solid.Id)) continue;
                FencePanelEdit panel;
                try { panel = Resolve(solid); }
                catch (Exception ex) { log?.Invoke("[围栏移动] WARN 无法识别相邻候选网片：" + ex.Message); continue; }
                if (panel.Solids.Any(part => known.Contains(part.Id))) continue;
                panels.Add(panel);
                known.UnionWith(panel.Solids.Select(part => part.Id));
            }
            return panels;
        }

        internal void StoreEndpoints(TxVector hinge, TxVector latch)
        {
            TxTransformation inverse = OwnerPose(Owner).Inverse;
            Data.Hinge = new FencePathNode(Guid.Empty, inverse.Transform(hinge));
            Data.Latch = new FencePathNode(Guid.Empty, inverse.Transform(latch));
            Write();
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
            TxVector pivot = Hinge;
            var rotation = QuarterTurn(pivot, Data.IsOpen ? -1 : 1);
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

        internal void MakeGate(Action<string> log)
        {
            if (Data.IsGate) return;
            TxVector a = Hinge, b = Latch;
            double width = Length(a, b);
            double fitting = Math.Min(45, width / 5);
            var batch = new TxTools.Common.SceneCreationBatch();
            var hardware = new List<TxSolid>();
            try
            {
                double dx = (b.X - a.X) / width, dy = (b.Y - a.Y) / width;
                var along = new TxVector(dx, dy, 0);
                AddHardware("FenceGateHinge", new TxVector(a.X, a.Y, a.Z + Data.Height * 0.23), along, fitting, log, batch, hardware);
                AddHardware("FenceGateHinge", new TxVector(a.X, a.Y, a.Z + Data.Height * 0.72), along, fitting, log, batch, hardware);
                AddHardware("FenceGateHandle", new TxVector(b.X - dx * fitting, b.Y - dy * fitting, a.Z + Data.Height * 0.52),
                    along, fitting, log, batch, hardware);
                if (Group != null)
                {
                    var members = new TxObjectList();
                    foreach (var solid in hardware) members.Add(solid);
                    Group.AddObjects(members);
                }
                Solids.AddRange(hardware);
                Data.IsGate = true;
                Write();
            }
            catch
            {
                Data.IsGate = false;
                foreach (var solid in hardware) Solids.Remove(solid);
                try { batch.RemoveCreated(log); Write(); }
                catch (Exception ex) { log?.Invoke("[围栏编辑] 清理门部件失败，可在 PS 中撤销。" + ex.Message); }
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

        internal void Delete()
        {
            if (Solids.Any(solid => !solid.CanBeDeleted))
                throw new InvalidOperationException("该片围栏有锁定的部件，无法删除。");
            int removed = 0;
            try
            {
                foreach (TxSolid solid in Solids) { solid.Delete(); removed++; }
                if (Group != null && Group.IsValid() && Group.CanBeDeleted && Descendants(Group, typeof(ITxObject), false)?.Count == 0)
                    Group.Delete();
            }
            catch (Exception ex) when (removed > 0)
            {
                throw new InvalidOperationException($"已删除 {removed} 个部件，可在 PS 中撤销此次操作。", ex);
            }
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

        internal TxManipulator Highlight(TxPhysicalRoot root)
        {
            TxVector a = Hinge, b = Latch;
            var preview = root.CreateManipulator(new TxManipulatorCreationData("围栏选片", new TxTransformation()));
            try
            {
                void Outline(TxVector start, TxVector end, double height)
                {
                    var up = new TxVector(0, 0, height);
                    var corners = new[] { start, end, Add(end, up), Add(start, up), start };
                    var color = new TxColor(30, 205, 245);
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
                    if (Data.IsOpen) b = new TxVector(a.X - (b.Y - a.Y), a.Y + (b.X - a.X), a.Z);
                    Outline(a, b, Data.Height);
                }
                preview.Display();
                return preview;
            }
            catch { preview.Delete(); throw; }
        }

        internal void Write()
        {
            Data.OwnerId = Owner.Id;
            Data.GroupId = Group?.Id;
            Data.MemberIds = Solids.Select(solid => solid.Id).ToArray();
            string json = JsonConvert.SerializeObject(Data);
            foreach (var solid in Solids) solid.SetAttribute(new TxStringAttribute(Key, json));
            if (Group != null)
            {
                try { Group.SetAttribute(new TxStringAttribute(Key, json)); }
                catch (Exception ex) when (ex is NullReferenceException || ex is TxNotImplementedException)
                { System.Diagnostics.Trace.WriteLine("[围栏编辑] 组不可写，已保存记录到网片实体：" + ex); }
            }
        }

        internal static double Length(TxVector a, TxVector b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
        private static TxVector Add(TxVector a, TxVector b) => new TxVector(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        private static bool Finite(TxVector point) => point != null && FenceDesign.IsFinite(point.X) &&
            FenceDesign.IsFinite(point.Y) && FenceDesign.IsFinite(point.Z);
    }
}
