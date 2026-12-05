using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.MechArena
{
    public sealed class MechArenaEngine : IDisposable
    {
        public const int StepMilliseconds = 50;
        public const int ENEMY_MAX_HP = 100;
        public const int BOSS_MEMBER_HP = 200;

        private const double EyeHeight = 1700;
        private const int ShotIntervalSteps = 4;
        private const int ProjectileLifetimeSteps = 80;
        private const int ProjectileSubsteps = 3;
        private const double ProjectileStep = 100;
        private const double ProjectileHitboxSize = 120;
        private const int ProjectileDamage = 15;
        private const double UpdateRange = 15000;
        private const double LookSensitivity = 0.0035;
        private const double PitchLimit = Math.PI * 0.47;

        private readonly Dictionary<string, EnemyRobotAgent> _enemiesById = new Dictionary<string, EnemyRobotAgent>();
        private readonly Dictionary<string, ProjectileEntity> _activeShots = new Dictionary<string, ProjectileEntity>();
        private readonly Stack<ProjectileEntity> _shotPool = new Stack<ProjectileEntity>();
        private readonly List<ProjectileEntity> _shots = new List<ProjectileEntity>();
        private readonly HashSet<EnemyRobotAgent> _playerContacts = new HashSet<EnemyRobotAgent>();
        private readonly Dictionary<ProjectileEntity, EnemyRobotAgent> _shotContacts = new Dictionary<ProjectileEntity, EnemyRobotAgent>();
        private TxDocument _document;
        private long _documentGeneration;
        private MechArenaCollisionService _collision;
        private MechArenaCamera _camera;
        private double _yaw;
        private double _pitch;
        private int _step;
        private int _nextShotStep;
        private int _aliveEnemies;

        public PlayerEntity Player { get; private set; }
        public List<EnemyRobotAgent> Enemies { get; } = new List<EnemyRobotAgent>();
        public BossFormation Boss { get; } = new BossFormation();
        public int Score { get; private set; }
        public double Time => _step * StepMilliseconds / 1000.0;
        public bool IsTour { get; private set; }
        public bool GameOver => !IsTour && Player.Health == 0;
        public bool Victory => !IsTour && _aliveEnemies == 0;
        public int ProjectileCount => _shots.Count;
        public TxGraphicViewer Viewer => _camera.Viewer;
        public TxVector AimPoint => Offset(EyePosition, AimDirection, 3000);
        public bool IsCurrentStudy => _documentGeneration == SceneUndoScope.DocumentGeneration &&
            Equals(_document, TxApplication.ActiveDocument);

        public void Initialize(bool tour = false)
        {
            _document = TxApplication.ActiveDocument ?? throw new InvalidOperationException("请先打开工程。");
            _documentGeneration = SceneUndoScope.DocumentGeneration;
            _camera = new MechArenaCamera();
            IsTour = tour;
            if (tour)
            {
                var start = _camera.GetTourStart(out _yaw);
                Player = new PlayerEntity(start.X, start.Y);
                return;
            }

            foreach (ITxObject obj in _document.PhysicalRoot.GetAllDescendants(new TxTypeFilter(typeof(TxRobot))))
            {
                if (!(obj is TxRobot robot)) continue;
                var visibility = robot.Visibility;
                if (visibility == TxDisplayableObjectVisibility.None ||
                    visibility == TxDisplayableObjectVisibility.CannotBeDisplayed) continue;
                var enemy = new EnemyRobotAgent { Robot = robot, Health = ENEMY_MAX_HP };
                enemy.Init();
                Enemies.Add(enemy);
                _enemiesById.Add(robot.Id, enemy);
            }
            _aliveEnemies = Enemies.Count;
            if (_aliveEnemies == 0) throw new InvalidOperationException("当前工程中没有可见的机器人。");

            var nearest = Enemies.OrderBy(enemy => enemy.BasePos.X * enemy.BasePos.X +
                enemy.BasePos.Y * enemy.BasePos.Y).First().BasePos;
            _yaw = Math.Atan2(nearest.Y, nearest.X);
            Player = new PlayerEntity
            {
                Body = MechArenaGeometry.CreateCollisionBox(GameName("Player"),
                    PlayerEntity.HitboxWidth, PlayerEntity.HitboxWidth, PlayerEntity.HitboxHeight)
            };
            Player.Apply();
            _collision = new MechArenaCollisionService(_document.CollisionRoot);
            var targetList = new TxObjectList();
            foreach (var enemy in Enemies) targetList.Add(enemy.Robot);
            _collision.Initialize(Player.Body, targetList);
            try { _collision.Query((first, second) => { }); }
            finally { Player.Body.Blank(); }
            UsePerspective();
            UpdateCamera();
            TxApplication.RefreshDisplay();
        }

        public void Turn(int dx, int dy)
        {
            _yaw = Math.IEEERemainder(_yaw - dx * LookSensitivity, 2 * Math.PI);
            _pitch = Math.Max(-PitchLimit, Math.Min(PitchLimit, _pitch - dy * LookSensitivity));
        }

        public void UpdateCamera() => _camera.Look(EyePosition, AimPoint);
        public void UsePerspective() => _camera.UsePerspective();

        private TxVector EyePosition => new TxVector(Player.Position.X, Player.Position.Y, EyeHeight);
        private TxVector AimDirection => new TxVector(Math.Cos(_yaw) * Math.Cos(_pitch),
            Math.Sin(_yaw) * Math.Cos(_pitch), Math.Sin(_pitch));

        internal static TxVector Offset(TxVector origin, TxVector direction, double distance) =>
            new TxVector(origin.X + direction.X * distance, origin.Y + direction.Y * distance,
                origin.Z + direction.Z * distance);

        public void Update(bool forward, bool back, bool left, bool right, bool fire)
        {
            int along = (forward ? 1 : 0) - (back ? 1 : 0);
            int across = (right ? 1 : 0) - (left ? 1 : 0);
            Player.Move(along, across, _yaw);
            if (IsTour) return;
            _step++;

            Boss.TryActivate(Enemies);
            var position = Player.Position;
            foreach (var enemy in Enemies)
            {
                if (enemy.Health <= 0) continue;
                double dx = enemy.BasePos.X - position.X;
                double dy = enemy.BasePos.Y - position.Y;
                double dz = enemy.BasePos.Z - position.Z;
                bool outside = dx * dx + dy * dy + dz * dz > UpdateRange * UpdateRange;
                if (!outside) enemy.UpdateAttack(Time, position, Boss.Active);
                else if (!enemy.WasOutOfViewport) enemy.RestoreOriginalPose();
                enemy.WasOutOfViewport = outside;
            }

            ProjectileEntity newShot = null;
            if (fire && _step >= _nextShotStep)
            {
                newShot = Fire();
                _nextShotStep = _step + ShotIntervalSteps;
            }

            bool checkPlayer = Enemies.Any(enemy => enemy.Health > 0 && enemy.State == EnemyRobotAgent.AttackState.Strike);
            for (int sample = 0; sample < ProjectileSubsteps; sample++)
            {
                bool playerSample = checkPlayer && sample == 0;
                if (!playerSample && _shots.Count == 0) break;
                foreach (var shot in _shots)
                {
                    // Sample the spawn point as well as the path ahead of it.
                    if (sample == 0 && shot == newShot) continue;
                    shot.Advance(ProjectileStep);
                }
                CheckInterference(playerSample);
                if (Victory || GameOver) break;
            }

            for (int i = _shots.Count - 1; i >= 0; i--)
                if (_step >= _shots[i].ExpiryStep) RecycleShot(i);
            if (_shots.Count > 0)
            {
                var root = _document.PhysicalRoot;
                var eye = EyePosition;
                foreach (var shot in _shots) shot.UpdateTracer(root, eye);
            }
            Boss.UpdateBoss();
        }

        private ProjectileEntity Fire()
        {
            var shot = _shotPool.Count == 0
                ? new ProjectileEntity(MechArenaGeometry.CreateCollisionBox(GameName("Bullet"),
                    ProjectileHitboxSize, ProjectileHitboxSize, ProjectileHitboxSize))
                : _shotPool.Pop();
            _shots.Add(shot);
            shot.Launch(EyePosition, AimDirection, _step + ProjectileLifetimeSteps);
            _activeShots.Add(shot.Collider.Id, shot);
            _collision.AddProjectile(shot.Collider);
            return shot;
        }

        private void RecycleShot(int index)
        {
            var shot = _shots[index];
            _collision.RemoveProjectile(shot.Collider);
            _activeShots.Remove(shot.Collider.Id);
            shot.Blank();
            _shotPool.Push(shot);
            _shots.RemoveAt(index);
        }

        private void CheckInterference(bool checkPlayer)
        {
            _shotContacts.Clear();
            _playerContacts.Clear();
            string playerId = Player.Body.Id;
            // The collision query can ignore blanked objects. Expose the player probe
            // only for this synchronous query and hide it before the viewport refresh.
            if (checkPlayer) Player.Body.Display();
            try
            {
                _collision.Query((first, second) =>
                {
                    var enemy = ResolveEnemy(second);
                    var actor = first;
                    if (enemy == null)
                    {
                        enemy = ResolveEnemy(first);
                        actor = second;
                    }
                    if (enemy == null || enemy.Health == 0) return;

                    for (var current = actor; current != null; current = current.Collection as ITxObject)
                    {
                        string id = current.Id;
                        if (id == playerId)
                        {
                            if (checkPlayer && enemy.State == EnemyRobotAgent.AttackState.Strike)
                                _playerContacts.Add(enemy);
                            break;
                        }
                        if (_activeShots.TryGetValue(id, out var shot))
                        {
                            if (!_shotContacts.TryGetValue(shot, out var previous) ||
                                string.CompareOrdinal(enemy.Robot.Id, previous.Robot.Id) < 0)
                                _shotContacts[shot] = enemy;
                            break;
                        }
                    }
                });
            }
            finally
            {
                if (checkPlayer) Player.Body.Blank();
            }

            if (checkPlayer)
                Player.Health = Math.Max(0, Player.Health - _playerContacts.Count * (Boss.Active ? 8 : 4));

            for (int i = _shots.Count - 1; i >= 0; i--)
            {
                if (!_shotContacts.TryGetValue(_shots[i], out var enemy)) continue;
                RecycleShot(i);
                if (enemy.Health == 0) continue;
                enemy.Health = Math.Max(0, enemy.Health - ProjectileDamage);
                Score += 10;
                if (enemy.Health == 0)
                {
                    _aliveEnemies--;
                    _collision.RemoveEnemy(enemy.Robot);
                    enemy.OnKilled();
                    Score += 100;
                }
            }
        }

        private EnemyRobotAgent ResolveEnemy(ITxObject obj)
        {
            for (var current = obj; current != null; current = current.Collection as ITxObject)
                if (_enemiesById.TryGetValue(current.Id, out var enemy)) return enemy;
            return null;
        }

        public void Dispose() => Dispose(beforeModeChange: false);

        internal void Dispose(bool beforeModeChange)
        {
            if (_document == null) return;
            // The host raises StudyModeChanging before replacing scene objects, even though
            // the document generation counter has already advanced.
            bool canRestore = beforeModeChange ? Equals(_document, TxApplication.ActiveDocument) : IsCurrentStudy;
            if (canRestore)
            {
                try { _collision?.Dispose(); } catch { }
                try { Player?.Body?.Delete(); } catch { }
                foreach (var shot in _shots.Concat(_shotPool))
                    try { shot.Dispose(); } catch { }
                if (_step > 0)
                    foreach (var enemy in Enemies)
                    {
                        try { enemy.RestoreOriginalPose(); } catch { }
                        try { enemy.RestoreOriginalLocation(); } catch { }
                        try { enemy.RestoreVisibility(); } catch { }
                    }
                try { _camera?.Restore(); } catch { }
                try { TxApplication.RefreshDisplay(); } catch { }
            }
            else
            {
                _collision?.ReleaseQuery();
            }
            _shots.Clear();
            _shotPool.Clear();
            _activeShots.Clear();
            _document = null;
        }

        private static string GameName(string kind) => "MechArena_" + kind + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
    }

    public sealed class PlayerEntity
    {
        internal const double HitboxWidth = 760;
        internal const double HitboxHeight = 1450;

        public TxComponent Body { get; internal set; }
        public TxVector Position { get; private set; }
        public int Health { get; internal set; } = 100;

        public PlayerEntity() : this(0, 0) { }

        internal PlayerEntity(double x, double y)
        {
            Position = new TxVector(x, y, HitboxHeight / 2);
        }

        public void Move(int forward, int right, double yaw)
        {
            if (forward == 0 && right == 0) return;
            double speed = 150 / Math.Sqrt(forward * forward + right * right);
            double dx = (forward * Math.Cos(yaw) + right * Math.Sin(yaw)) * speed;
            double dy = (forward * Math.Sin(yaw) - right * Math.Cos(yaw)) * speed;
            Position = new TxVector(Position.X + dx, Position.Y + dy, Position.Z);
            Apply();
        }

        public void Apply()
        {
            if (Body != null) Body.AbsoluteLocation = new TxTransformation { Translation = Position };
        }
    }

    internal sealed class ProjectileEntity : IDisposable
    {
        private const double TracerRadius = 5;
        private const double TracerNearDistance = 1300;

        public TxComponent Collider { get; }
        public int ExpiryStep { get; private set; }

        private TxVector _position;
        private TxVector _direction;
        private TxManipulator _tracer;
        private bool _tracerVisible;

        public ProjectileEntity(TxComponent collider) { Collider = collider; }

        public void Launch(TxVector eye, TxVector direction, int expiryStep)
        {
            _position = eye;
            _direction = direction;
            ExpiryStep = expiryStep;
            Advance(60);
            Collider.Display();
        }

        public void Advance(double distance)
        {
            _position = MechArenaEngine.Offset(_position, _direction, distance);
            Collider.AbsoluteLocation = new TxTransformation { Translation = _position };
        }

        public void UpdateTracer(TxPhysicalRoot root, TxVector eye)
        {
            double dx = _position.X - eye.X;
            double dy = _position.Y - eye.Y;
            double dz = _position.Z - eye.Z;
            if (dx * dx + dy * dy + dz * dz < TracerNearDistance * TracerNearDistance)
            {
                HideTracer();
                return;
            }

            var location = new TxTransformation { Translation = _position };
            if (_tracer == null)
            {
                var data = new TxManipulatorCreationData(Collider.Name + "_Tracer", location);
                data.InsertElementData(new TxManipulatorSphereElementData(new TxTransformation(), TracerRadius)
                {
                    Color = new TxColor(160, 126, 92),
                    Pickable = false,
                    Emphasizable = false,
                    Unzoomable = false,
                    AlwaysOnTop = false
                });
                _tracer = root.CreateManipulator(data);
            }
            else
            {
                _tracer.AbsoluteLocation = location;
            }

            if (_tracerVisible) return;
            _tracer.Display();
            _tracerVisible = true;
        }

        public void Blank()
        {
            HideTracer();
            Collider.Blank();
        }

        private void HideTracer()
        {
            if (!_tracerVisible) return;
            _tracer.Blank();
            _tracerVisible = false;
        }

        public void Dispose()
        {
            try { _tracer?.Delete(); }
            finally { Collider.Delete(); }
        }
    }

    public class EnemyRobotAgent
    {
        public enum AttackState { Track, WindUp, Strike, Recover }

        public TxRobot Robot;
        public int Health;
        public double PhaseOffset;
        public AttackState State { get; private set; } = AttackState.Track;

        // 显示用名字（Form 里的血量列表要用）
        public string RobotName
        {
            get { try { return Robot?.Name ?? "?"; } catch { return "?"; } }
        }


        // 内部
        private double[] _baseJoints;
        private int _jointCount;
        private TxVector _basePos;
        private TxVector _originalBasePos;                 // 恢复位置用
        private double _stateStartTime;
        private double[] _stateStartJoints;
        private double[] _stateTargetJoints;
        private TxVector _lockedTarget;
        private double _cooldownUntil;
        private bool _wasOutOfViewport;                    // 上一次是否在视口外
        private static readonly Random _rnd = new Random();

        // ---------- 移动候选梯队（本体 → 逐级父容器） ----------
        // 直接写 Robot.AbsoluteLocation 在部分场景无效（机器人被挂载/锁定），
        // 此时改为移动其所在容器（Equipment）。策略：
        //   候选0 = 机器人本体；候选1..n = 沿父链向上的每一级 ITxLocatableObject。
        //   首次移动做"写后读回"验证——机器人绝对位置没真动就升级到上一级候选，
        //   验证通过后锁定该候选，后续不再验证。
        private readonly List<ITxLocatableObject> _moveCandidates = new List<ITxLocatableObject>();
        private readonly List<TxTransformation> _moveOriginalLocs = new List<TxTransformation>();
        private int _moveIdx;
        private bool _moveVerified;

        /// <summary>机器人基座世界坐标（供视口裁剪用）</summary>
        public TxVector BasePos { get { return _basePos; } }

        /// <summary>上一次是否在视口外（供视口裁剪状态切换用）</summary>
        public bool WasOutOfViewport
        {
            get { return _wasOutOfViewport; }
            set { _wasOutOfViewport = value; }
        }

        // 攻击时间
        private const double STRIKE_RANGE = 3500;
        private const double COOLDOWN_TIME = 1.5;
        private const double WINDUP_TIME = 0.4;
        private const double STRIKE_TIME = 0.25;
        private const double RECOVER_TIME = 0.5;

        // 移动参数
        private const double PURSUE_RANGE = 8000;         // 追击范围（超过不动）
        private const double KEEP_DISTANCE = 2200;         // 保持距离
        private const double MOVE_SPEED = 60;           // mm/tick ≈ 1.2 m/s

        // =====================================================================
        public void Init()
        {
            PhaseOffset = _rnd.NextDouble() * Math.PI * 2;

            // 读取关节：主路径 TxRobot.Joints 强类型（IkSolver.cs 已验证），
            // 回退 TxPoseData.JointValues（CollisionWorld 已验证）
            try
            {
                var joints = Robot.Joints;
                if (joints != null && joints.Count > 0)
                {
                    _jointCount = joints.Count;
                    _baseJoints = new double[_jointCount];
                    for (int i = 0; i < _jointCount; i++)
                    {
                        try { dynamic j = joints[i]; _baseJoints[i] = (double)j.CurrentValue; }
                        catch { _baseJoints[i] = 0.0; }
                    }
                }
                else throw new Exception("Joints 为空");
            }
            catch
            {
                try
                {
                    TxPoseData pose = Robot.CurrentPose;
                    ArrayList jv = pose.JointValues;
                    if (jv != null && jv.Count > 0)
                    {
                        _jointCount = jv.Count;
                        _baseJoints = new double[_jointCount];
                        for (int i = 0; i < _jointCount; i++)
                            _baseJoints[i] = Convert.ToDouble(jv[i]);
                    }
                    else throw new Exception("JointValues 为空");
                }
                catch
                {
                    _jointCount = 0;
                    _baseJoints = new double[0];
                }
            }

            try { _basePos = Robot.AbsoluteLocation.Translation; }
            catch { _basePos = new TxVector(0, 0, 0); }
            _originalBasePos = _basePos;

            BuildMoveCandidates();
        }

        // =====================================================================
        //  移动候选梯队构建 / 移动 / 恢复
        // =====================================================================
        private void BuildMoveCandidates()
        {
            _moveCandidates.Clear();
            _moveOriginalLocs.Clear();
            _moveIdx = 0;
            _moveVerified = false;

            // 候选0：机器人本体
            AddMoveCandidate(Robot as ITxLocatableObject);

            // 候选1..n：逐级父容器（到 PhysicalRoot 为止）
            try
            {
                ITxObject root = null;
                try { root = TxApplication.ActiveDocument.PhysicalRoot; } catch { }

                ITxObject cur = Robot;
                for (int guard = 0; guard < 8; guard++)
                {
                    ITxObject parent = GetParentObject(cur);
                    if (parent == null) break;
                    if (parent is TxPhysicalRoot) break;
                    if (root != null && ReferenceEquals(parent, root)) break;

                    AddMoveCandidate(parent as ITxLocatableObject);
                    cur = parent;
                }
            }
            catch { }
        }

        private void AddMoveCandidate(ITxLocatableObject obj)
        {
            if (obj == null) return;
            TxTransformation original = null;
            try { original = obj.AbsoluteLocation; } catch { }
            if (original == null) return;
            _moveCandidates.Add(obj);
            _moveOriginalLocs.Add(original);
        }

        /// <summary>取父对象：先试 Collection（PS 对象树标准父链），再试 Parent。</summary>
        private static ITxObject GetParentObject(ITxObject obj)
        {
            if (obj == null) return null;
            try
            {
                var p = ((dynamic)obj).Collection as ITxObject;
                if (p != null && !ReferenceEquals(p, obj)) return p;
            }
            catch { }
            try
            {
                var p = ((dynamic)obj).Parent as ITxObject;
                if (p != null && !ReferenceEquals(p, obj)) return p;
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 把机器人移动到 newPos（世界坐标）。
        /// 对当前候选施加平移增量；未验证时"写后读回"检查机器人绝对位置是否真动了，
        /// 没动则升级到上一级容器候选重试。
        /// </summary>
        private bool TryMoveRobotTo(TxVector newPos)
        {
            if (_moveCandidates.Count == 0) return false;

            TxVector before;
            try { before = Robot.AbsoluteLocation.Translation; }
            catch { before = _basePos; }

            double wdx = newPos.X - before.X;
            double wdy = newPos.Y - before.Y;
            double wdz = newPos.Z - before.Z;
            double wantDist = Math.Sqrt(wdx * wdx + wdy * wdy + wdz * wdz);
            if (wantDist < 0.01) return true;   // 已在目标位置

            while (_moveIdx < _moveCandidates.Count)
            {
                var target = _moveCandidates[_moveIdx];
                bool wrote = false;
                try
                {
                    var loc = target.AbsoluteLocation;
                    var t = loc.Translation;
                    loc.Translation = new TxVector(t.X + wdx, t.Y + wdy, t.Z + wdz);
                    target.AbsoluteLocation = loc;
                    wrote = true;
                }
                catch { }

                if (wrote)
                {
                    if (_moveVerified) return true;

                    // 首次验证：机器人绝对位置是否真的动了
                    TxVector after;
                    try { after = Robot.AbsoluteLocation.Translation; }
                    catch { after = before; }
                    double moved = Dist3(after, before);
                    if (moved > Math.Max(1.0, wantDist * 0.2))
                    {
                        _moveVerified = true;   // 该候选有效，锁定
                        return true;
                    }
                }

                // 该候选无效（写失败或写了没动）→ 升级到上一级容器
                _moveIdx++;
            }
            return false;   // 所有候选都失效
        }

        private static double Dist3(TxVector a, TxVector b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private readonly List<ITxDisplayableObject> _visibleBeforeDefeat = new List<ITxDisplayableObject>();

        public void OnKilled()
        {
            RestoreOriginalPose();
            var display = (ITxDisplayableObject)Robot;
            if (display.Visibility == TxDisplayableObjectVisibility.Partial)
            {
                foreach (ITxObject descendant in Robot.GetAllDescendants(new TxTypeFilter(typeof(ITxDisplayableObject))))
                    if (descendant is ITxDisplayableObject part && part.Visibility == TxDisplayableObjectVisibility.All)
                        _visibleBeforeDefeat.Add(part);
            }
            else if (display.Visibility == TxDisplayableObjectVisibility.All)
            {
                _visibleBeforeDefeat.Add(display);
            }
            display.Blank();
        }

        public void RestoreVisibility()
        {
            foreach (var part in _visibleBeforeDefeat) part.Display();
            _visibleBeforeDefeat.Clear();
        }

        // =====================================================================
        //  Update
        // =====================================================================
        public void UpdateAttack(double time, TxVector playerPos, bool bossMode)
        {
            if (_jointCount == 0 || Health <= 0) return;

            double dx = playerPos.X - _basePos.X;
            double dy = playerPos.Y - _basePos.Y;
            double dz = playerPos.Z - _basePos.Z;
            double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            double j1Target = Math.Atan2(dy, dx);

            double strikeRange = STRIKE_RANGE * (bossMode ? 1.35 : 1.0);
            double windUpDur = WINDUP_TIME * (bossMode ? 0.7 : 1.0);
            double strikeDur = STRIKE_TIME * (bossMode ? 0.7 : 1.0);
            double recoverDur = RECOVER_TIME * (bossMode ? 0.7 : 1.0);
            double cooldown = COOLDOWN_TIME * (bossMode ? 0.5 : 1.0);

            double sTime = time - _stateStartTime;

            switch (State)
            {
                case AttackState.Track:
                    // 追击 —— 攻击时不动，只有 Track 移动
                    UpdateBodyMovement(playerPos, bossMode);
                    MechArenaRobotHelper.SetJointValues(Robot, ComputeTrackPose(j1Target, time));
                    if (dist < strikeRange && time >= _cooldownUntil)
                        EnterWindUp(time, playerPos);
                    break;

                case AttackState.WindUp:
                    {
                        double t = Math.Min(1.0, sTime / windUpDur);
                        double e = EaseInQuad(t);
                        MechArenaRobotHelper.SetJointValues(Robot,
                            InterpolateJoints(_stateStartJoints, _stateTargetJoints, e));
                        if (t >= 1.0) EnterStrike(time);
                        break;
                    }

                case AttackState.Strike:
                    {
                        double t = Math.Min(1.0, sTime / strikeDur);
                        double e = EaseOutCubic(t);
                        MechArenaRobotHelper.SetJointValues(Robot,
                            InterpolateJoints(_stateStartJoints, _stateTargetJoints, e));
                        if (t >= 1.0) EnterRecover(time);
                        break;
                    }

                case AttackState.Recover:
                    {
                        double t = Math.Min(1.0, sTime / recoverDur);
                        double e = EaseInOutQuad(t);
                        MechArenaRobotHelper.SetJointValues(Robot,
                            InterpolateJoints(_stateStartJoints, _baseJoints, e));
                        if (t >= 1.0)
                        {
                            State = AttackState.Track;
                            _stateStartTime = time;
                            _cooldownUntil = time + cooldown;
                        }
                        break;
                    }
            }
        }

        // =====================================================================
        //  机器人本体移动 —— 追击玩家（Track 状态）
        // =====================================================================
        private void UpdateBodyMovement(TxVector playerPos, bool bossMode)
        {
            double dx = playerPos.X - _basePos.X;
            double dy = playerPos.Y - _basePos.Y;
            double planarDist = Math.Sqrt(dx * dx + dy * dy);

            if (planarDist > PURSUE_RANGE) return;         // 玩家太远，站桩
            if (planarDist < KEEP_DISTANCE) return;        // 太近，交给攻击

            double moveSpeed = MOVE_SPEED * (bossMode ? 1.6 : 1.0);
            double step = Math.Min(moveSpeed, planarDist - KEEP_DISTANCE);
            double vx = dx / planarDist * step;
            double vy = dy / planarDist * step;

            var newPos = new TxVector(_basePos.X + vx, _basePos.Y + vy, _basePos.Z);

            // 通过候选梯队移动（本体失效自动改移父容器）
            if (TryMoveRobotTo(newPos))
            {
                // 以读回的真实位置为准更新 _basePos
                try { _basePos = Robot.AbsoluteLocation.Translation; }
                catch { _basePos = newPos; }
            }
        }

        // ---------- 状态转换 ----------
        private void EnterWindUp(double time, TxVector playerPos)
        {
            _lockedTarget = playerPos;
            State = AttackState.WindUp;
            _stateStartTime = time;
            _stateStartJoints = ReadCurrentJoints();
            _stateTargetJoints = ComputeWindUpPose(_lockedTarget);
        }

        private void EnterStrike(double time)
        {
            State = AttackState.Strike;
            _stateStartTime = time;
            _stateStartJoints = ReadCurrentJoints();
            _stateTargetJoints = ComputeStrikePose(_lockedTarget);
        }

        private void EnterRecover(double time)
        {
            State = AttackState.Recover;
            _stateStartTime = time;
            _stateStartJoints = ReadCurrentJoints();
        }

        private double[] ReadCurrentJoints()
        {
            var v = new double[_jointCount];
            Array.Copy(_baseJoints, v, _jointCount);
            try
            {
                // 主路径：强类型 Robot.Joints
                var joints = Robot.Joints;
                if (joints != null)
                {
                    int n = Math.Min(_jointCount, joints.Count);
                    for (int i = 0; i < n; i++)
                    {
                        try { dynamic j = joints[i]; v[i] = (double)j.CurrentValue; } catch { }
                    }
                    return v;
                }
            }
            catch { }
            try
            {
                // 回退：Robot.CurrentPose.JointValues
                ArrayList jv = Robot.CurrentPose.JointValues;
                if (jv != null)
                {
                    int n = Math.Min(_jointCount, jv.Count);
                    for (int i = 0; i < n; i++)
                        v[i] = Convert.ToDouble(jv[i]);
                }
            }
            catch { }
            return v;
        }

        // ---------- 姿态计算 ----------
        private double[] ComputeTrackPose(double j1Target, double time)
        {
            var cur = ReadCurrentJoints();
            var v = new double[_jointCount];
            Array.Copy(_baseJoints, v, _jointCount);

            if (_jointCount > 0)
            {
                double diff = j1Target - cur[0];
                while (diff > Math.PI) diff -= 2 * Math.PI;
                while (diff < -Math.PI) diff += 2 * Math.PI;
                const double maxRate = 0.08;
                v[0] = cur[0] + Math.Sign(diff) * Math.Min(Math.Abs(diff), maxRate);
            }

            for (int i = 1; i < _jointCount; i++)
            {
                v[i] = _baseJoints[i] + Math.Sin(time * 1.2 + PhaseOffset + i * 0.7) * (Math.PI / 24);
            }
            return v;
        }

        private double[] ComputeWindUpPose(TxVector playerPos)
        {
            var above = new TxVector(
                _basePos.X + (playerPos.X - _basePos.X) * 0.5,
                _basePos.Y + (playerPos.Y - _basePos.Y) * 0.5,
                _basePos.Z + 2500);
            var ik = TrySolveIK(above);
            if (ik != null) return ik;

            double dx = playerPos.X - _basePos.X;
            double dy = playerPos.Y - _basePos.Y;
            double j1 = Math.Atan2(dy, dx);
            var v = (double[])_baseJoints.Clone();
            if (_jointCount > 0) v[0] = j1;
            if (_jointCount > 1) v[1] = _baseJoints[1] - Math.PI / 3;
            if (_jointCount > 2) v[2] = _baseJoints[2] + Math.PI / 3;
            if (_jointCount > 4) v[4] = _baseJoints[4] - Math.PI / 4;
            return v;
        }

        private double[] ComputeStrikePose(TxVector playerPos)
        {
            var ik = TrySolveIK(playerPos);
            if (ik != null) return ik;

            double dx = playerPos.X - _basePos.X;
            double dy = playerPos.Y - _basePos.Y;
            double dz = playerPos.Z - _basePos.Z;
            double planar = Math.Sqrt(dx * dx + dy * dy);
            double j1 = Math.Atan2(dy, dx);
            double pitch = Math.Atan2(-dz, planar);
            var v = (double[])_baseJoints.Clone();
            if (_jointCount > 0) v[0] = j1;
            if (_jointCount > 1) v[1] = _baseJoints[1] + Math.PI / 4 + pitch * 0.3;
            if (_jointCount > 2) v[2] = _baseJoints[2] - Math.PI / 3;
            if (_jointCount > 4) v[4] = _baseJoints[4] + Math.PI / 4 + pitch * 0.5;
            return v;
        }

        private double[] TrySolveIK(TxVector targetPos)
        {
            try
            {
                var target = new TxTransformation();
                target.Translation = targetPos;

                var invData = new TxRobotInverseData();
                invData.Destination = target;
                invData.InverseType = TxRobotInverseData.TxInverseType.InverseFullReach;

                ArrayList solutions = Robot.CalcInverseSolutions(invData);
                if (solutions == null || solutions.Count == 0) return null;

                // 取第一个解（参考 IkSolver / CollisionWorld：TxPoseData.JointValues = ArrayList）
                var pose = solutions[0] as TxPoseData;
                if (pose == null) return null;

                ArrayList jv = pose.JointValues;
                if (jv == null || jv.Count == 0) return null;

                var r = new double[_jointCount];
                Array.Copy(_baseJoints, r, _jointCount);
                int lim = Math.Min(_jointCount, jv.Count);
                for (int i = 0; i < lim; i++)
                    r[i] = Convert.ToDouble(jv[i]);
                return r;
            }
            catch { }
            return null;
        }

        public void RestoreOriginalPose()
        {
            if (_jointCount == 0) return;
            MechArenaRobotHelper.SetJointValues(Robot, _baseJoints);
        }

        /// <summary>
        /// 恢复所有移动候选（本体 + 各级父容器）到 Init 时缓存的原始位姿。
        /// 没被动过的候选恢复等于无操作，安全。
        /// </summary>
        public void RestoreOriginalLocation()
        {
            int n = Math.Min(_moveCandidates.Count, _moveOriginalLocs.Count);
            for (int i = 0; i < n; i++)
            {
                try { _moveCandidates[i].AbsoluteLocation = _moveOriginalLocs[i]; }
                catch { }
            }
            _basePos = _originalBasePos;
        }

        private static double[] InterpolateJoints(double[] a, double[] b, double t)
        {
            int n = Math.Min(a.Length, b.Length);
            var r = new double[n];
            for (int i = 0; i < n; i++) r[i] = a[i] + (b[i] - a[i]) * t;
            return r;
        }

        private static double EaseInQuad(double t) => t * t;
        private static double EaseOutCubic(double t) { double u = 1 - t; return 1 - u * u * u; }
        private static double EaseInOutQuad(double t) => t < 0.5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2;
    }

    // =========================================================================
    //  Boss 阵型
    // =========================================================================
    public class BossFormation
    {
        public bool Active { get; private set; }
        public readonly List<EnemyRobotAgent> Members = new List<EnemyRobotAgent>();

        public void TryActivate(List<EnemyRobotAgent> pool)
        {
            if (Active) return;
            var alive = pool.Where(x => x.Health > 0).ToList();
            if (alive.Count < 3) return;

            Members.Clear();
            Members.AddRange(alive.Take(3));
            Active = true;

            for (int i = 0; i < Members.Count; i++)
            {
                var m = Members[i];
                m.Health = Math.Max(m.Health, MechArenaEngine.BOSS_MEMBER_HP);
                m.PhaseOffset = i * (Math.PI * 2.0 / 3.0);
            }
        }

        public void UpdateBoss()
        {
            if (!Active) return;
            if (Members.All(m => m.Health <= 0)) Active = false;
        }
    }
}
