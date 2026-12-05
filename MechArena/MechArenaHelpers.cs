using System;
using System.Collections;
using System.Drawing;
using System.Reflection;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;

namespace TxTools.MechArena
{
    internal static class MechArenaGeometry
    {
        public static TxComponent CreateCollisionBox(string name, double width, double depth, double height)
        {
            var root = TxApplication.ActiveDocument.PhysicalRoot;
            var resource = root.CreateResource(new TxResourceCreationData(name));
            try
            {
                var component = (TxComponent)resource;
                if (!component.CanOpenForModeling)
                    throw new InvalidOperationException("组件无法进入建模：" + name);
                component.SetModelingScope();
                try
                {
                    var origin = new TxTransformation { Translation = new TxVector(0, 0, -height / 2) };
                    var size = new TxVector(width, depth, height);
                    var solid = component.CreateSolidBox(new TxBoxCreationData(name, origin, size, new TxVector()));
                    solid.Transparency = 1;
                }
                finally
                {
                    var endModeling = component.GetType().GetMethod("EndModelingScope", BindingFlags.Public | BindingFlags.Instance);
                    endModeling?.Invoke(component, null);
                }
                return component;
            }
            catch
            {
                try { resource.Delete(); } catch { }
                throw;
            }
        }
    }

    public static class MechArenaRobotHelper
    {
        public static void SetJointValues(TxRobot robot, double[] values)
        {
            if (robot == null || values == null || values.Length == 0) return;

            // 优先：TxPoseData 路径（CollisionWorld.ApplyJoints 已验证，最可靠）
            if (TrySetViaPoseData(robot, values)) return;

            // 回退1：逐个关节写 CurrentValue（需拿到关节对象）
            IList joints = null;
            try { joints = robot.Joints; } catch { }
            if (joints == null)
            {
                try { joints = ((dynamic)robot).Joints as IList; } catch { }
            }
            if (joints != null && joints.Count > 0)
            {
                int n = Math.Min(values.Length, joints.Count);
                if (TrySetPerJoint(joints, values, n)) return;
            }

            // 回退2：dynamic CurrentJointValues = ArrayList
            TrySetViaArrayList(robot, values, values.Length);
        }

        private static bool TrySetPerJoint(IList joints, double[] values, int n)
        {
            try
            {
                for (int i = 0; i < n; i++)
                {
                    dynamic j = joints[i];
                    j.CurrentValue = values[i];
                }
                return true;
            }
            catch { return false; }
        }

        private static bool TrySetViaArrayList(TxRobot robot, double[] values, int n)
        {
            try
            {
                var arr = new ArrayList();
                for (int i = 0; i < n; i++) arr.Add(values[i]);
                dynamic r = robot;
                r.CurrentJointValues = arr;
                return true;
            }
            catch { return false; }
        }

        private static bool TrySetViaPoseData(TxRobot robot, double[] values)
        {
            try
            {
                var al = new ArrayList();
                foreach (double v in values) al.Add(v);
                var pd = new TxPoseData();
                pd.JointValues = al;
                robot.CurrentPose = pd;
                return true;
            }
            catch { }
            return false;
        }
    }


    internal sealed class MechArenaCamera
    {
        public TxGraphicViewer Viewer { get; }
        private readonly TxCamera _savedCamera;
        private readonly RectangleF _savedViewRectangle;
        private readonly bool _wasParallel;
        private readonly Action<TxGraphicViewer> _setPerspective;
        private readonly Action<TxGraphicViewer> _setParallel;
        private bool _changed;

        public MechArenaCamera()
        {
            Viewer = TxApplication.ViewersManager.GraphicViewer ??
                throw new InvalidOperationException("请先打开 Process Simulate 的主 3D 视口。");
            _savedCamera = Viewer.CurrentCamera ?? throw new InvalidOperationException("无法读取主 3D 视口的相机。");
            _savedViewRectangle = Viewer.ViewRectangle;
            _wasParallel = IsParallel(Viewer, _savedCamera);

            // PS 2402 publishes projection setters on its camera manager, whose type is
            // internal. Binding those setters avoids creating a view-camera study object.
            var managerType = typeof(TxViewCamera).Assembly.GetType(
                "Tecnomatix.Engineering.Utilities.TxViewCameraManager", throwOnError: true);
            var manager = managerType.GetProperty("The", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            _setPerspective = (Action<TxGraphicViewer>)managerType.GetMethod("SetPerspectiveProjection")
                .CreateDelegate(typeof(Action<TxGraphicViewer>), manager);
            _setParallel = (Action<TxGraphicViewer>)managerType.GetMethod("SetParallelProjection")
                .CreateDelegate(typeof(Action<TxGraphicViewer>), manager);
        }

        public void UsePerspective()
        {
            _changed = true;
            _setPerspective(Viewer);
        }

        public TxVector GetTourStart(out double yaw)
        {
            var target = _savedCamera.ReferencePoint;
            var eye = _savedCamera.Position;
            double dx = target.X - eye.X;
            double dy = target.Y - eye.Y;
            if (dx * dx + dy * dy < 1e-8)
            {
                dx = _savedCamera.UpVector.X;
                dy = _savedCamera.UpVector.Y;
            }
            yaw = Math.Atan2(dy, dx);
            return MechArenaEngine.Offset(target, new TxVector(Math.Cos(yaw), Math.Sin(yaw), 0), -2500);
        }

        public void Look(TxVector eye, TxVector target) =>
            Viewer.CurrentCamera = new TxCamera(target, eye, new TxVector(0, 0, 1));

        public void Restore()
        {
            if (!_changed || !Viewer.IsOpen) return;
            if (_wasParallel) _setParallel(Viewer);
            else _setPerspective(Viewer);
            Viewer.CurrentCamera = _savedCamera;
            if (_savedViewRectangle.Width > 0 && _savedViewRectangle.Height > 0)
                Viewer.ViewRectangle = _savedViewRectangle;
        }

        private static bool IsParallel(TxGraphicViewer viewer, TxCamera camera)
        {
            // Equal lateral offsets at two depths project to the same pixel in a parallel view.
            var eye = camera.Position;
            var target = camera.ReferencePoint;
            var direction = new TxVector(target.X - eye.X, target.Y - eye.Y, target.Z - eye.Z);
            var up = camera.UpVector;
            var right = new TxVector(direction.Y * up.Z - direction.Z * up.Y,
                direction.Z * up.X - direction.X * up.Z, direction.X * up.Y - direction.Y * up.X);
            double length = Math.Sqrt(right.X * right.X + right.Y * right.Y + right.Z * right.Z);
            if (length < 1e-8) return false;
            double distance = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y + direction.Z * direction.Z);
            var near = MechArenaEngine.Offset(target, right, distance / (8 * length));
            var far = MechArenaEngine.Offset(near, direction, 0.5);
            var nearPixel = viewer.PointScreenCoordinates(near);
            var farPixel = viewer.PointScreenCoordinates(far);
            return Math.Abs(nearPixel.X - farPixel.X) < 0.01 && Math.Abs(nearPixel.Y - farPixel.Y) < 0.01;
        }
    }

    internal sealed class MechArenaCollisionService : IDisposable
    {
        private readonly TxCollisionRoot _root;
        private readonly TxCollisionQueryParams _query;
        private readonly TxObjectList _actors = new TxObjectList();
        private TxObjectList _targets;
        private TxCollisionPair _pair;

        public MechArenaCollisionService(TxCollisionRoot root)
        {
            _root = root ?? throw new InvalidOperationException("当前工程没有干涉集。");
            _query = new TxCollisionQueryParams
            {
                Mode = TxCollisionQueryParams.TxCollisionQueryMode.All,
                ReportLevel = TxCollisionQueryParams.TxCollisionReportLevel.ComponentLevel,
                UseNearMiss = false,
                UseAllowedPenetration = false,
                UsePredefinedAllowedPairs = false,
                StopQueryAfterFirstCollision = false
            };
        }

        public void Initialize(TxComponent player, TxObjectList targets)
        {
            _actors.Add(player);
            _targets = targets;
            _pair = _root.CreateCollisionPair(new TxCollisionPairCreationData(
                "MechArena_" + Guid.NewGuid().ToString("N").Substring(0, 8), _actors, _targets));
            // Query this set's lists explicitly and keep it out of the host's automatic checks.
            _pair.Active = false;
        }

        public void AddProjectile(TxComponent projectile)
        {
            _actors.Add(projectile);
            _pair.FirstList = _actors;
        }

        public void RemoveProjectile(TxComponent projectile)
        {
            _actors.Remove(projectile);
            _pair.FirstList = _actors;
        }

        public void RemoveEnemy(TxRobot robot)
        {
            _targets.Remove(robot);
            if (_targets.Count > 0) _pair.SecondList = _targets;
        }

        public void Query(Action<ITxObject, ITxObject> report)
        {
            if (_targets.Count == 0) return;
            using (var result = _root.GetCollidingObjectsFromLists(_pair.FirstList, _pair.SecondList, _query))
            {
                if (result?.States == null)
                    throw new InvalidOperationException("Process Simulate 未返回干涉集查询结果。");
                foreach (TxCollisionState state in result.States)
                {
                    if (state.Type == TxCollisionState.TxCollisionStateType.Contact ||
                        state.Type == TxCollisionState.TxCollisionStateType.Collision)
                        report(state.FirstObject, state.SecondObject);
                }
            }
        }

        public void Dispose()
        {
            try { _pair?.Delete(); }
            finally { ReleaseQuery(); }
        }

        public void ReleaseQuery() => _query.Dispose();
    }
}
