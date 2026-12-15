using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.AutoPathPlanner;
using TxTools.Common;
using TxTools.Common.TreeWorkflow;
using TxTools.RobotReachabilityChecker.Models;
using TxTools.RobotReachabilityChecker.Services;
using TxTools.WeldSpotAllocator;
using TxTools.WeldSpotGrouper;

namespace TxTools.Agent.Tools
{
    internal sealed class WeldWorkflow
    {
        private readonly TxDocument _doc;
        private readonly long _generation;
        private readonly WeldWorkflowRequest _request;
        private readonly CancellationToken _token;
        private readonly List<object> _state = new List<object>();
        private readonly List<string> _blockers = new List<string>();
        private readonly List<string> _notes = new List<string>();
        private readonly List<OpData> _ops = new List<OpData>();
        private readonly HashSet<string> _scopes = new HashSet<string>();
        private string _signature;
        internal readonly JObject Scope = new JObject();
        internal readonly JObject Details = new JObject();
        internal Func<JObject> Write;
        internal string Signature => _signature;

        internal WeldWorkflow(TxDocument document, long generation, WeldWorkflowRequest request, CancellationToken token)
        {
            _doc = document;
            _generation = generation;
            _request = request;
            _token = token;
        }

        internal void Check()
        {
            _token.ThrowIfCancellationRequested();
            if (_generation != SceneUndoScope.DocumentGeneration || !Equals(_doc, TxApplication.ActiveDocument))
                throw new InvalidOperationException("工程已切换，操作停止。");
        }

        private void Log(string message)
        {
            if (_notes.Count < 15) _notes.Add(message);
        }

        private T Get<T>(string id) where T : class, ITxObject
        {
            if (!(_doc.GetObjectById(id) is T item) || item.Id != id || !item.IsValid())
                throw new ArgumentException("无效的 " + typeof(T).Name + " ID：" + id);
            return item;
        }

        private OpData Read(string id, bool vias)
        {
            var op = Get<TxWeldOperation>(id);
            var data = SpotReader.ReadOneWeldOp(op, Log, false);
            if (data.Spots.Count == 0 || data.Ordered.Count != op.Count ||
                data.Spots.Any(s => s.TrajectoryMatrix == null))
                throw new InvalidOperationException(op.Name + " 存在未绑定、位姿不全或不支持的子项，或没有焊点。");
            if (!vias && data.Vias.Count > 0)
                throw new InvalidOperationException(op.Name + " 含过渡点，不能直接拆分、重排或重复规划。");
            _state.Add(new { op.Id, op.Name, parent = op.Collection?.Id, robot = op.Robot?.Id, tool = op.Tool?.Id,
                points = data.Ordered.Select(s => {
                    var loc = (ITxRoboticLocationOperation)s.LocOp;
                    return new { loc = s.LocOp.Id, s.Name, raw = s.Raw.Id, s.Matrix, s.TrajectoryMatrix,
                        frame = ToolFrameReader.ReadLocationToolFrame(s.LocOp)?.Id,
                        arrival = loc.RobotExternalAxesData?.Select(a => new { a.Joint.Id, a.JointValue }),
                        departure = loc.RobotDepartureExternalAxesData?.Select(a => new { a.Joint.Id, a.JointValue }) };
                }).ToArray() });
            return data;
        }

        internal void Prepare()
        {
            Check();
            Scope["mode"] = _request.Mode;
            Scope["operation_ids"] = new JArray(_request.Operations);
            foreach (string id in _request.Operations) _ops.Add(Read(id, _request.Mode == "audit" || _request.Mode == "collision_sets"));
            Scope["welds"] = _ops.Sum(o => o.SpotCount);
            switch (_request.Mode)
            {
                case "group": Group(); break;
                case "map": Map(); break;
                case "collision_sets": CollisionSets(); break;
                case "assign_path": case "assign": Assign(); break;
                case "audit": case "order": case "order_path": case "path": PlanMotion(); break;
                default: throw new InvalidOperationException("未知流程。");
            }
            if (_blockers.Count != 0) Write = null;
            Details["blocker_count"] = _blockers.Count;
            Details["blockers"] = new JArray(_blockers.Take(20));
            Details["notes"] = new JArray(_notes);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                _signature = Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(_state))));
        }

        private void CollisionSets()
        {
            var additions = new Dictionary<TxRobot, Tuple<List<ITxObject>, List<ITxObject>>>();
            var extra = CollisionSetService.CollectOperationAppearances(_ops.Select(o => o.Raw));
            var existing = new JObject();
            var counts = new JObject();
            foreach (var id in _request.Robots)
            {
                Check();
                var robot = Get<TxRobot>(id);
                if (CollisionSetService.TryFindExistingPairName(robot, out var name, Log))
                {
                    existing[id] = name;
                    continue;
                }
                CollisionSetService.PreviewMembers(robot, extra, out var checks, out var obstacles);
                if (checks.Count == 0 || obstacles.Count == 0) _blockers.Add(robot.Name + " 干涉集一侧为空。");
                additions.Add(robot, Tuple.Create(checks, obstacles));
                counts[id] = new JObject { ["check"] = checks.Count, ["obstacles"] = obstacles.Count };
                _state.Add(new { id, checks = checks.Select(o => o.Id).OrderBy(x => x),
                    obstacles = obstacles.Select(o => o.Id).OrderBy(x => x) });
            }
            Details["existing_unchanged"] = existing;
            Scope["create_pairs"] = counts;
            Scope["enable_global_collision_check"] = additions.Count > 0 && !_doc.CollisionRoot.CheckCollisions;
            if (additions.Count == 0) return;
            Write = () => {
                var created = new JObject();
                using (var undo = SceneUndoScope.Begin(_doc, "智能体创建缺失干涉集"))
                {
                    foreach (var pair in additions)
                    {
                        Check();
                        undo.EnsureDocument();
                        if (CollisionSetService.TryFindExistingPairName(pair.Key, out _, Log))
                            throw new InvalidOperationException("干涉集已变化，请重新预检。");
                        using (var service = CollisionSetService.CreateRobotVsWorld(pair.Key, null, extra, Log))
                        {
                            if (!service.MatchesNewPair(pair.Value.Item1, pair.Value.Item2) ||
                                !_doc.CollisionRoot.CheckCollisions ||
                                !CollisionSetService.TryFindExistingPairName(pair.Key, out var actual, Log))
                                throw new InvalidOperationException("新增干涉集的成员或启用状态复核失败。");
                            service.KeepPairOnDispose = true;
                            created[pair.Key.Id] = actual;
                        }
                    }
                }
                return new JObject { ["complete"] = true, ["created"] = created,
                    ["operation_ids"] = new JArray(_request.Operations), ["next"] = "重新预检规划，尚未执行路径检查。" };
            };
        }

        private void Group()
        {
            var target = Get<TxCompoundOperation>(_request.Target);
            StructureNode root = null;
            if (_request.Root != null)
            {
                root = StructureEngine.Read(Get<ITxObject>(_request.Root));
                var stations = new HashSet<string>(_request.Stations);
                foreach (var node in root.Walk()) node.IsOperation = stations.Remove(node.Source.Id);
                if (stations.Count != 0) throw new ArgumentException("工序节点不在指定零件分支中。");
                Scope["station_ids"] = new JArray(_request.Stations);
            }
            var plan = SequenceEngine.Plan(root, _ops.Select(o => o.Raw), target, root == null, false, Log);
            var active = plan.Entries.Where(e => e.Spots.Count > 0).ToList();
            _blockers.AddRange(plan.Blockers);
            if (plan.Mismatches.Count != 0) _blockers.Add("零件绑定签名不一致。");
            if (!plan.Locations.SetEquals(_ops.SelectMany(o => o.Spots).Select(s => s.LocOp.Id)))
                _blockers.Add("分序扫描与输入点位集合不一致。");
            if (!plan.HasChanges || active.Count == 0) _blockers.Add("没有需要写入的分序更改。");
            Scope["target_id"] = target.Id;
            Scope["groups"] = active.Count;
            Scope["create"] = active.Count(e => e.Existing == null);
            Scope["move"] = active.Sum(e => e.Spots.Count(s => s.LocOp.Collection?.Id != e.Existing?.Id));
            Scope["pending"] = plan.Pending.Count;
            Details["groups"] = JArray.FromObject(active.Take(50).Select(e => new { e.Name, existing = e.Existing?.Id,
                count = e.Spots.Count, sample = e.Spots.Take(5).Select(s => s.Name) }));
            Details["pending_sample"] = JArray.FromObject(plan.Pending.Take(10).Select(p => new { p.Key.Name, reason = p.Value }));
            _state.Add(new {
                structure = plan.Snapshot.OrderBy(x => x.Key.Id).Select(x => new { x.Key.Id, x.Value }),
                bindings = plan.Bindings.OrderBy(x => x.Key.LocOp.Id).Select(x => new { x.Key.LocOp.Id, x.Value }),
                groups = active.Select(e => new { e.Name, existing = e.Existing?.Id, spots = e.Spots.Select(s => s.LocOp.Id) })
            });
            Write = () => {
                string message = SequenceEngine.Apply(plan, Log);
                return JObject.FromObject(new { complete = plan.Execution.Completed, message, pending = plan.Pending.Count,
                    operation_ids = active.Select(e => e.Result.Id), plan.Execution.Created, plan.Execution.Moved, plan.Execution.Reordered });
            };
        }

        private void Map()
        {
            var references = _request.References.Select(id => Read(id, true)).ToList();
            var settings = new MatchSettings { ByName = _request.SameName, ByDistance = true, MaxDistMm = _request.Tolerance };
            var plan = SpotMatchEngine.Build(AllocMode.NewSpot, references, _ops, settings, FlipAxis.None,
                false, false, false, false, Log);
            _blockers.AddRange(plan.WriteBlockers);
            var targets = _ops.SelectMany(o => o.Spots).ToList();
            if (plan.TotalMatches != targets.Count || plan.TotalMatches != references.Sum(o => o.SpotCount))
                _blockers.Add("未实现完整一对一匹配，请检查点名、位置与容差。");
            var matches = plan.OpMatches.SelectMany(m => m.Matches).ToArray();
            foreach (var m in matches)
            {
                if (targets.Count(t => (!settings.ByName || settings.Names.Eq(m.Ref.Name, t.Name)) &&
                    Math.Abs(Math.Sqrt(SymmetryMath.Dist2(m.Ref.Position, t.Position)) - m.Dist) <= 1e-6) != 1)
                    _blockers.Add("匹配距离并列或无效：" + m.Ref.Name);
            }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in references)
            {
                var parent = op.Raw.Collection;
                string name = plan.GetMappedName(op);
                if (parent == null || !names.Add(parent.Id + "/" + name) ||
                    StructureEngine.Children(parent).Any(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)))
                    _blockers.Add("无法建立唯一副本：" + name);
            }
            Scope["reference_ids"] = new JArray(_request.References);
            Scope["matched"] = plan.TotalMatches;
            Scope["copy_only"] = true;
            Scope["same_name"] = _request.SameName;
            Scope["tolerance_mm"] = _request.Tolerance.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            Details["warnings"] = new JArray(plan.Warnings.Take(10));
            Details["largest_offsets"] = JArray.FromObject(matches.OrderByDescending(m => m.Dist).Take(12)
                .Select(m => new { reference = m.Ref.Name, target = m.Target.Name, distance_mm = m.Dist }));
            Details["copies"] = new JArray(references.Select(plan.GetMappedName));
            Details["note"] = "复制轨迹和目标点，不移动源点，不覆盖目标姿态或参数。副本必须重新检查可达性和干涉。";
            _state.Add(matches.Select(m => new { source = m.Ref.LocOp.Id, target = m.Target.LocOp.Id }));
            Write = () => {
                var report = SpotWriter.ApplyPlan(plan, true, Log);
                var ids = new List<string>();
                foreach (var mapping in plan.OpMatches)
                {
                    var copy = StructureEngine.Children(mapping.RefOp.Raw.Collection).OfType<TxWeldOperation>()
                        .SingleOrDefault(o => o.Name == plan.GetMappedName(mapping.RefOp));
                    if (copy == null) { report.Errors.Add("未找到轨迹副本：" + mapping.RefOp.Name); continue; }
                    var read = SpotReader.ReadOneWeldOp(copy, Log, false);
                    if (!read.Spots.Select(s => s.Raw.Id).SequenceEqual(mapping.Matches.Select(m => m.Target.Raw.Id)) ||
                        read.Vias.Count != mapping.RefOp.Vias.Count || read.Ordered.Count != copy.Count)
                        report.Errors.Add("副本焊点身份、顺序或过渡点数量复核失败：" + copy.Name);
                    ids.Add(copy.Id);
                }
                bool complete = report.Failed == 0 && report.Errors.Count == 0 && report.Copied == plan.TotalMatches;
                return JObject.FromObject(new { complete, copied = report.Copied, operation_ids = ids,
                    errors = report.Errors.Take(10), next = complete ? "audit" : "部分写入，请复查副本，必要时 Ctrl+Z。" });
            };
        }

        private sealed class Inspection
        {
            internal List<PathPointResult> Results;
            internal bool Clean;
            internal JObject Report;
        }

        private Inspection Inspect(OpData op, TxRobot robot)
        {
            Check();
            if (_scopes.Add(robot.Id))
            {
                var fingerprint = CollisionSetService.ScopeFingerprint(robot);
                _state.Add(new { robot.Id, fingerprint });
            }
            var original = CycleCost.ReadJoints(robot.CurrentPose);
            if (original == null) throw new InvalidOperationException("无法备份机器人关节状态：" + robot.Name);
            var results = ReachabilityChecker.Check(op.Raw, new CheckOptions {
                PlanningRobot = robot, ApplyLocationExternalAxes = true, ShowRecoveryDialog = false,
                JointMarginCheckEnabled = true, InterferenceEnabled = true, Cancellation = _token
            });
            Check();
            var current = CycleCost.ReadJoints(robot.CurrentPose);
            if (current == null || original.Length != current.Length ||
                !original.Zip(current, (a,b) => Math.Abs(a - b) <= 1e-5).All(ok => ok))
                throw new InvalidOperationException(robot.Name + " 关节姿态恢复复核失败，请检查当前工程。");
            var ids = new HashSet<string>(op.Ordered.Select(s => s.LocOp.Id));
            bool coverage = results.Count == op.Ordered.Count && results.All(r => ids.Remove((r.LocationRef as ITxObject)?.Id)) && ids.Count == 0;
            var issues = results.Where(r => r.Status != ReachabilityStatus.Reachable || r.CollisionState != CollisionCheckState.Clean).ToArray();
            bool clean = coverage && issues.Length == 0;
            return new Inspection { Results = results, Clean = clean, Report = JObject.FromObject(new {
                operation_id = op.Raw.Id, robot_id = robot.Id, robot = robot.Name, expected = op.Ordered.Count,
                checked_count = results.Count, coverage, clean,
                reachability = results.GroupBy(r => r.Status.ToString()).ToDictionary(g => g.Key, g => g.Count()),
                interference = results.GroupBy(r => r.CollisionState.ToString()).ToDictionary(g => g.Key, g => g.Count()),
                issue_count = issues.Length, sample = issues.Take(4).Select(r => new { point = r.PointName,
                    status = r.Status.ToString(), collision = r.CollisionState.ToString(), message = r.ErrorMessage })
            }) };
        }

        private void Assign()
        {
            var robots = _request.Robots.Select(Get<TxRobot>).ToArray();
            bool runPath = _request.Mode == "assign_path";
            var tests = new JArray();
            var options = new Inspection[_ops.Count, robots.Length];
            var eligible = new bool[_ops.Count, robots.Length];
            for (int i = 0; i < _ops.Count; i++)
            {
                var op = (TxWeldOperation)_ops[i].Raw;
                if (op.Robot != null) throw new InvalidOperationException(op.Name + " 已有关联机器人，不自动覆盖。");
                for (int j = 0; j < robots.Length; j++)
                {
                    var robot = robots[j];
                    if (op.Tool != null && !CollisionSetService.CollectMountedTools(robot).Any(t => t.Id == op.Tool.Id))
                    {
                        tests.Add(new JObject { ["operation_id"] = op.Id, ["robot_id"] = robot.Id, ["error"] = "操作工具未安装在该机器人上。" });
                        continue;
                    }
                    var test = Inspect(_ops[i], robot);
                    options[i,j] = test;
                    bool hasPair = !runPath || CollisionSetService.TryFindExistingPairName(robot, out _, Log);
                    eligible[i,j] = test.Clean && hasPair;
                    if (!hasPair) test.Report["error"] = "缺少路径规划干涉集。";
                    tests.Add(test.Report);
                }
            }
            var chosen = WeldScheduling.Balance(eligible, _ops.Select(o => o.SpotCount).ToArray());
            var assignment = new JObject();
            for (int i = 0; i < chosen.Length; i++)
            {
                if (chosen[i] < 0) _blockers.Add(_ops[i].Name + " 没有全点检查通过的候选机器人。");
                else assignment[_ops[i].Raw.Id] = robots[chosen[i]].Id;
            }
            Scope["assignment"] = assignment;
            Details["candidate_count"] = tests.Count;
            Details["checks"] = new JArray(tests.Take(24));
            Details["omitted_checks"] = Math.Max(0, tests.Count - 24);
            Details["load_welds"] = JObject.FromObject(robots.Select((r,j) => new {
                r.Id, load = _ops.Where((op,i) => chosen[i] == j).Sum(o => o.SpotCount)
            }).ToDictionary(x => x.Id, x => x.load));
            Details["note"] = "仅考虑本批工序，以点数均衡；不覆盖已分配工序。静态检查不等同整段验证。";
            var orders = new Dictionary<string,int[]>();
            if (runPath && _blockers.Count == 0)
            {
                var previews = new JArray();
                var pairs = new JObject();
                for (int i = 0; i < chosen.Length; i++)
                {
                    var robot = robots[chosen[i]];
                    var order = Optimize(_ops[i], robot, options[i, chosen[i]], previews);
                    if (order.Where((idx,k) => k != idx).Any()) orders.Add(_ops[i].Raw.Id, order);
                    if (!CollisionSetService.TryFindExistingPairName(robot, out var pair, Log))
                        throw new InvalidOperationException("干涉集已变化。");
                    pairs[_ops[i].Raw.Id] = pair;
                }
                DescribeMotion(orders, pairs, previews, true, true);
            }
            Write = () => {
                var verified = new JArray();
                using (var undo = SceneUndoScope.Begin(_doc, "智能体分配机器人"))
                {
                    for (int i = 0; i < chosen.Length; i++)
                    {
                        Check();
                        undo.EnsureDocument();
                        var op = (TxWeldOperation)_ops[i].Raw;
                        var robot = robots[chosen[i]];
                        var tool = op.Tool?.Id;
                        if (op.Robot != null) throw new InvalidOperationException("机器人关联已变化。");
                        op.Robot = robot;
                        if (op.Robot?.Id != robot.Id || op.Tool?.Id != tool)
                            throw new InvalidOperationException(op.Name + " 机器人或工具关联复核失败。");
                        var test = Inspect(_ops[i], robot);
                        if (!test.Clean) throw new InvalidOperationException(op.Name + " 分配后的可达性或静态干涉未通过。");
                        verified.Add(op.Id);
                    }
                    var result = runPath ? ExecuteMotion(orders, true) :
                        new JObject { ["complete"] = true, ["next"] = "order_path", ["operation_ids"] = new JArray(_request.Operations) };
                    result["verified_assignments"] = verified;
                    result["assignment"] = assignment;
                    return result;
                }
            };
        }

        private int[] Optimize(OpData op, TxRobot robot, Inspection test, JArray report)
        {
            int n = op.SpotCount;
            if (n == 1 && _request.First == 1 && _request.Last <= 1) return new[] { 0 };
            if (n < 2 || n > 300) throw new ArgumentException("焊序优化每个操作最多 300 点。");
            var poses = test.Results.ToDictionary(r => ((ITxObject)r.LocationRef).Id, r => r.PoseDataRef as TxPoseData);
            var states = op.Spots.Select(s => poses[s.LocOp.Id]).ToArray();
            var time = new CycleCost(robot, Log);
            var matrix = new double[n,n];
            for (int i = 0; i < n; i++)
            {
                Check();
                for (int j = 0; j < i; j++) matrix[i,j] = matrix[j,i] = time.PtpTime(states[i], states[j]);
            }
            int[] order = WeldScheduling.Order(matrix, _request.First, _request.Last, out double before, out double after);
            _state.Add(order);
            report.Add(JObject.FromObject(new { operation_id = op.Raw.Id, estimated_ptp_before_s = before,
                estimated_ptp_after_s = after, saved_s = before - after, changed = order.Where((k,i) => k != i).Count(),
                first_locations = order.Take(20).Select(i => op.Spots[i].LocOp.Id) }));
            return order;
        }

        private void PlanMotion()
        {
            bool audit = _request.Mode == "audit";
            bool optimize = _request.Mode == "order" || _request.Mode == "order_path";
            bool path = _request.Mode == "path" || _request.Mode == "order_path";
            var checks = new JArray();
            var previews = new JArray();
            var orders = new Dictionary<string,int[]>();
            var pairs = new JObject();
            foreach (var data in _ops)
            {
                var op = (TxWeldOperation)data.Raw;
                if (!(op.Robot is TxRobot robot))
                {
                    _blockers.Add(op.Name + " 无直接关联机器人，请先分配。");
                    continue;
                }
                var test = Inspect(data, robot);
                checks.Add(test.Report);
                if (!test.Clean)
                {
                    _blockers.Add(op.Name + " 未通过全点可达性与静态干涉检查。");
                    continue;
                }
                if (path)
                {
                    if (!CollisionSetService.TryFindExistingPairName(robot, out var pair, Log))
                        _blockers.Add(op.Name + " 无可用干涉集，请单独预检 collision_sets。");
                    else pairs[op.Id] = pair;
                }
                if (optimize)
                {
                    var order = Optimize(data, robot, test, previews);
                    if (order.Where((idx,i) => i != idx).Any()) orders.Add(op.Id, order);
                }
            }
            Details["checks"] = checks;
            Details["static_checks_passed"] = _blockers.Count == 0;
            if (audit) return;
            DescribeMotion(orders, pairs, previews, optimize, path);
            Write = () => ExecuteMotion(orders, path);
        }

        private void DescribeMotion(Dictionary<string,int[]> orders, JObject pairs, JArray previews, bool optimize, bool path)
        {
            if (optimize)
            {
                Scope["lock_first"] = _request.First;
                Scope["lock_last"] = _request.Last;
                Scope["reorder"] = new JArray(orders.Keys);
                Details["orders"] = previews;
                if (!path && orders.Count == 0) _blockers.Add("没有找到估算节拍更短的顺序。");
            }
            if (path)
            {
                Scope["collision_sets"] = pairs;
                Scope["insert_vias"] = true;
                Scope["write_external_axes"] = true;
            }
            Details["motion_note"] = "节拍仅为相邻点 PTP 估算，不含焊接和过渡时间。动态规划会写入配置、过渡点和外部轴，失败可保留部分结果。";
        }

        private JObject ExecuteMotion(Dictionary<string,int[]> orders, bool path)
        {
            var reports = new JArray();
            using (var undo = SceneUndoScope.Begin(_doc, "智能体焊序与路径规划"))
            {
                foreach (var op in _ops)
                {
                    Check();
                    undo.EnsureDocument();
                    var weld = (TxWeldOperation)op.Raw;
                    if (orders.TryGetValue(weld.Id, out var order))
                    {
                        var desired = order.Select(i => op.Spots[i].LocOp).ToArray();
                        for (int i = 1; i < desired.Length; i++)
                        {
                            Check();
                            if (weld.GetChildAt(i).Id == desired[i].Id) continue;
                            if (!weld.CanMoveChildAfter(desired[i], desired[i-1]))
                                throw new InvalidOperationException("无法移动点位 " + desired[i].Name);
                            weld.MoveChildAfter(desired[i], desired[i-1]);
                        }
                        if (weld.Count != desired.Length || desired.Where((s,i) => s.Id != weld.GetChildAt(i).Id).Any())
                            throw new InvalidOperationException("焊序回读不一致。");
                        if (!Inspect(op, (TxRobot)weld.Robot).Clean)
                            throw new InvalidOperationException("重排后静态复核未通过。");
                    }
                    if (!path) continue;
                    var planner = new WeldPathPlanner(Log) {
                        WeldOrderOptEnabled = false, DynamicCheckEnabled = true,
                        IsCancelled = () => _token.IsCancellationRequested ||
                            !Equals(_doc, TxApplication.ActiveDocument) || _generation != SceneUndoScope.DocumentGeneration
                    };
                    var result = planner.ExecuteForOperations(null, new List<ITxObject> { weld });
                    Check();
                    bool passed = WeldScheduling.PathPassed(result, op.SpotCount);
                    reports.Add(JObject.FromObject(new { operation_id = weld.Id, passed, result.InsertedViaCount,
                        result.PlaybackVerifiedOperations, result.FailedSegments, result.PreparedOnlyOperations,
                        result.VerifiedPathGroups, result.FailedPathGroups, result.CollisionQueries,
                        result.RrtInvocations, result.RrtSuccesses, warnings = result.Warnings.Take(8) }));
                    if (!passed)
                        return JObject.FromObject(new { complete = false, reports,
                            warning = "未通过整段验证，停止后续操作。可能保留已完成段和准备点，请检查，必要时 Ctrl+Z。" });
                }
            }
            return JObject.FromObject(new { complete = true, reordered = orders.Keys, dynamic_playback_verified = path,
                reports, operation_ids = _request.Operations });
        }
    }
}
