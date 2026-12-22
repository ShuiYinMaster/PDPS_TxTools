using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media.Media3D;
using Tecnomatix.Engineering;

namespace TxTools.TxRender
{
    // Pose values follow the device's driving joint order. Ignore axes unchanged by OPEN/CLOSE.
    internal sealed class WeldClosure
    {
        private readonly double[] target, tolerance;

        internal WeldClosure(ArrayList close, ArrayList open, bool[] linear)
        {
            if (close == null || close.Count == 0 || close.Count != linear.Length)
                throw new InvalidOperationException("无法匹配闭合姿态与焊钳驱动轴。");
            target = new double[linear.Length];
            tolerance = new double[linear.Length];
            bool compareOpen = open != null && open.Count == close.Count;
            for (int i = 0; i < linear.Length; i++)
            {
                target[i] = Value(close[i]);
                double stroke = compareOpen ? Math.Abs(Value(open[i])-target[i]) : double.PositiveInfinity;
                if (stroke > 1e-8) tolerance[i] = Math.Min(linear[i] ? .05 : .0005, stroke*.01);
            }
            if (tolerance.All(t => t == 0)) throw new InvalidOperationException("焊钳开闭姿态没有可区分的驱动轴。");
        }

        private static double Value(object value)
        {
            if (value == null) throw new InvalidOperationException("焊钳关节值为空。");
            double v = Convert.ToDouble(value);
            if (double.IsNaN(v) || double.IsInfinity(v)) throw new InvalidOperationException("焊钳关节值无效。");
            return v;
        }

        internal bool Matches(ArrayList current)
        {
            if (current == null || current.Count != target.Length) return false;
            for (int i = 0; i < target.Length; i++)
                if (tolerance[i] > 0 && Math.Abs(Value(current[i])-target[i]) > tolerance[i]) return false;
            return true;
        }

        internal static WeldClosure Read(ITxDevice gun)
        {
            var poses = gun.PoseList?.OfType<TxPose>().ToArray() ?? Array.Empty<TxPose>();
            ArrayList Find(params string[] names)
            {
                foreach (string name in names)
                {
                    var pose = poses.FirstOrDefault(p => string.Equals(p.Name?.Trim(),name,StringComparison.OrdinalIgnoreCase));
                    if (pose != null) return pose.PoseData?.JointValues;
                }
                return null;
            }
            var close = Find("CLOSE","CLOSED","CLOSE_POS","CLOSEPOS","SHUT","闭合","关","合钳","闭钳");
            var open = Find("OPEN","OPENED","OPEN_POS","OPENPOS","开","张开","开钳");
            var joints = gun.DrivingJoints.Cast<TxJoint>().ToArray();
            // Only infer a zero close position for a single axis with an explicit OPEN and a zero end stop.
            if (close == null && joints.Length == 1 && open?.Count == 1)
            {
                double lo = joints[0].LowerSoftLimit, hi = joints[0].UpperSoftLimit, opened = Value(open[0]);
                if ((Math.Abs(lo)<1e-8 && opened>0 && opened<=hi) ||
                    (Math.Abs(hi)<1e-8 && opened<0 && opened>=lo)) close = new ArrayList { 0.0 };
            }
            return new WeldClosure(close,open,joints.Select(j => j.Type == TxJoint.TxJointType.Prismatic).ToArray());
        }
    }

    internal sealed partial class RenderPanel
    {
        private sealed class PendingWeld
        {
            internal TxWeldLocationOperation Operation;
            internal string Id;
            internal ITxDevice Gun;
            internal WeldClosure Closure;
            internal bool Fired;
        }

        private sealed class WeldFrame
        {
            internal Matrix3D[] Poses;
            internal DateTime Sampled;
            internal double? Seconds;
            internal readonly List<double[]> Points = new List<double[]>();
        }

        private TxSimulationPlayer observedPlayer;
        private readonly Dictionary<string,PendingWeld> pendingWelds = new Dictionary<string,PendingWeld>();
        private readonly Queue<WeldFrame> weldFrames = new Queue<WeldFrame>();
        private bool automaticWelds = true, backwards, warnedWeld;
        private int weldSession;

        private void AttachWeldEvents()
        {
            try
            {
                backwards = warnedWeld = false;
                observedPlayer = TxApplication.ActiveDocument.SimulationPlayer;
                observedPlayer.OperationReachedDestination += WeldArrived;
                observedPlayer.SignificantTimeReached += WeldTime;
                observedPlayer.OperationEndedProcessingLocation += WeldProcessed;
                observedPlayer.OperationEndedForward += WeldEnded;
                observedPlayer.SimulationStartedForward += WeldForward;
                observedPlayer.SimulationStartedBackward += WeldBackward;
                observedPlayer.SimulationStopped += WeldStopped;
                observedPlayer.SimulationCleared += WeldCleared;
            }
            catch (Exception)
            {
                DetachWeldEvents();
                Send(new { type = "notice", text = "未能监听焊钳闭合，仍可使用选面试焊。" });
            }
        }

        private void ClearWeldCycles()
        {
            pendingWelds.Clear();
            weldFrames.Clear();
        }

        private void DetachWeldEvents()
        {
            weldSession++;
            ClearWeldCycles();
            var player = observedPlayer;
            observedPlayer = null;
            if (player == null) return;
            void Remove(Action unsubscribe)
            {
                try { unsubscribe(); }
                catch (Exception) { /* The previous PS document may already have closed. */ }
            }
            Remove(() => player.OperationReachedDestination -= WeldArrived);
            Remove(() => player.SignificantTimeReached -= WeldTime);
            Remove(() => player.OperationEndedProcessingLocation -= WeldProcessed);
            Remove(() => player.OperationEndedForward -= WeldEnded);
            Remove(() => player.SimulationStartedForward -= WeldForward);
            Remove(() => player.SimulationStartedBackward -= WeldBackward);
            Remove(() => player.SimulationStopped -= WeldStopped);
            Remove(() => player.SimulationCleared -= WeldCleared);
        }

        private void OnWeldEvent(Action action)
        {
            int session = weldSession;
            void Run()
            {
                if (IsDisposed || Disposing || session != weldSession || observedPlayer == null) return;
                try { action(); }
                catch (Exception) { WarnMissingClosure(); }
            }
            if (!InvokeRequired) Run();
            else try { BeginInvoke(new Action(Run)); }
            catch (InvalidOperationException) { /* Closing. */ }
        }

        private void WarnMissingClosure()
        {
            if (warnedWeld || IsDisposed || Disposing) return;
            warnedWeld = true;
            try { Send(new { type = "notice", text = "部分焊点无法确认焊钳闭合，已跳过自动特效。请核对焊接操作的焊钳和 CLOSE 姿态。" }); }
            catch (InvalidOperationException) { /* Closing. */ }
        }

        private bool CanObserve => automaticWelds && !backwards && !paused && Visible && current != null;

        private static ITxDevice ResolveGun(TxWeldLocationOperation location)
        {
            var parent = location.ParentRoboticOperation;
            if (parent is ITxWeldOperation weld)
            {
                // Tool also covers older TCPF devices that PS does not classify as guns.
                if (weld.Tool is ITxDevice tool) return tool;
                if (weld.Gun is ITxDevice gun) return gun;
            }
            var axes = location.RobotExternalAxesData;
            var candidates = axes?.Select(a => a.Device).Where(d => d is ITxGun)
                .GroupBy(d => d.Id).Select(g => g.First()).ToArray();
            if (candidates?.Length > 0) return candidates.Length == 1 ? candidates[0] : null;
            if (parent?.Robot is TxRobot robot)
            {
                var mounted = robot.MountedTools.OfType<ITxDevice>().Where(d => d is ITxGun).ToArray();
                if (mounted.Length == 1) return mounted[0];
            }
            return null;
        }

        private void WeldArrived(object sender, TxSimulationPlayer_OperationReachedDestinationEventArgs args)
        {
            if (!(args.Operation is TxWeldLocationOperation location)) return;
            OnWeldEvent(() =>
            {
                if (!CanObserve) return;
                scene.CheckDocument();
                var gun = ResolveGun(location);
                if (gun == null) { WarnMissingClosure(); return; }
                string key = gun.Id;
                if (pendingWelds.TryGetValue(key,out var old) && old.Id == location.Id) return;
                pendingWelds.Remove(key);
                pendingWelds[key] = new PendingWeld { Operation = location, Id = location.Id, Gun = gun,
                    Closure = WeldClosure.Read(gun) };
            });
        }

        // Capture the closed geometry while it exists, even if the previous BVH pass is still running.
        private void PollWelds()
        {
            if (pendingWelds.Count == 0) return;
            if (!CanObserve) { ClearWeldCycles(); return; }
            WeldFrame capture = null;
            foreach (var weld in pendingWelds.Values)
            {
                if (weld.Fired) continue;
                try
                {
                    scene.CheckDocument();
                    if (!weld.Operation.IsValid() || !weld.Gun.IsValid())
                    {
                        weld.Fired = true;
                        WarnMissingClosure();
                        continue;
                    }
                    if (!weld.Closure.Matches(weld.Gun.CurrentPose?.JointValues)) continue;
                    var t = weld.Operation.WeldPoint?.AbsoluteLocation ?? weld.Operation.AbsoluteLocation;
                    if (t == null) continue;
                    var point = new[] { t[0,3], t[1,3], t[2,3] };
                    if (capture == null)
                    {
                        capture = new WeldFrame { Sampled = DateTime.Now, Seconds = SimulationTime(), Poses = scene.Poses() };
                        // Bound latency during accelerated playback. Never replay an old spark on a newer pose.
                        if (weldFrames.Count >= 3) weldFrames.Dequeue();
                        weldFrames.Enqueue(capture);
                    }
                    capture.Points.Add(point);
                    weld.Fired = true;
                }
                catch (Exception) { weld.Fired = true; WarnMissingClosure(); }
            }
        }

        private void FinishWeld(ITxOperation operation)
        {
            if (!(operation is TxWeldLocationOperation location)) return;
            OnWeldEvent(() =>
            {
                PollWelds();
                string id = location.Id;
                foreach (var key in pendingWelds.Where(p => p.Value.Id == id).Select(p => p.Key).ToArray())
                {
                    if (!pendingWelds[key].Fired) WarnMissingClosure();
                    pendingWelds.Remove(key);
                }
            });
        }

        private void WeldTime(object sender, TxSimulationPlayer_SignificantTimeReachedEventArgs e) => OnWeldEvent(PollWelds);
        private void WeldProcessed(object sender, TxSimulationPlayer_OperationEndedProcessingLocationEventArgs e) => FinishWeld(e.FinishedTarget);
        private void WeldEnded(object sender, TxSimulationPlayer_OperationEndedForwardEventArgs e) => FinishWeld(e.Operation);
        private void WeldForward(object sender, TxSimulationPlayer_SimulationStartedForwardEventArgs e) =>
            OnWeldEvent(() => { backwards = false; ClearWeldCycles(); });
        private void WeldBackward(object sender, TxSimulationPlayer_SimulationStartedBackwardEventArgs e) =>
            OnWeldEvent(() => { backwards = true; ClearWeldCycles(); });
        private void WeldStopped(object sender, TxSimulationPlayer_SimulationStoppedEventArgs e) => OnWeldEvent(ClearWeldCycles);
        private void WeldCleared(object sender, TxSimulationPlayer_SimulationClearedEventArgs e) => OnWeldEvent(ClearWeldCycles);
    }
}
