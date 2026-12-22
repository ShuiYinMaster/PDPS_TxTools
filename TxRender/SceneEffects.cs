using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tecnomatix.Engineering;

namespace TxTools.TxRender
{
    internal sealed partial class RenderPanel
    {
        private CancellationTokenSource gapJob, reachJob;

        private void StopEffects()
        {
            DetachWeldEvents();
            gapJob?.Cancel();
            reachJob?.Cancel();
        }

        private bool HandleEffects(string message)
        {
            if (message == "weld:on" || message == "weld:off")
            {
                automaticWelds = message == "weld:on";
                ClearWeldCycles();
                return true;
            }
            if (message == "reach:off") { reachJob?.Cancel(); return true; }
            if (message == "gap:0") { gapJob?.Cancel(); return true; }
            if (current == null) return false;
            if (message.StartsWith("reach:on",StringComparison.Ordinal))
            {
                SampleReach(message.Length>9 ? message.Substring(9) : null);
                return true;
            }
            if (!message.StartsWith("gap:", StringComparison.Ordinal)) return false;
            if (current.Scope != scope)
            {
                Send(new { type = "gapError", text = "干涉集切换中，请稍后重试。" });
                return true;
            }
            if (int.TryParse(message.Substring(4), out int range) && (range == 2 || range == 5 || range == 10))
            {
                paused = true;
                Send(new { type = "pause", paused });
                MeasureGaps(range);
            }
            return true;
        }

        private async void MeasureGaps(int range)
        {
            gapJob?.Cancel();
            var job = gapJob = new CancellationTokenSource();
            var token = job.Token;
            try
            {
                scene.CheckDocument();
                var meshes = scene.Meshes.ToArray();
                var poses = displayed;
                var filter = current.Scope;
                int number = current.Number;
                var field = new SurfaceMesh.Clearance(scene.FaceCount, range);
                var result = await Task.Run(() => {
                    SurfaceMesh.Contacts(meshes, poses, token, null, field, filter);
                    token.ThrowIfCancellationRequested();
                    return Convert.ToBase64String(field.Values);
                }, token);
                token.ThrowIfCancellationRequested();
                scene.CheckDocument();
                Send(new { type = "gap", range, values = result, number });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) Send(new { type = "gapError", text = ex.Message }); }
            finally { if (gapJob == job) gapJob = null; job.Dispose(); }
        }

        // Low-discrepancy samples in native joint units. No writes to CurrentPose.
        private static double Halton(int i, int radix)
        {
            double sum = 0, weight = 1;
            while (i > 0)
            {
                weight /= radix;
                sum += weight * (i % radix);
                i /= radix;
            }
            return sum;
        }

        private async void SampleReach(string id)
        {
            reachJob?.Cancel();
            var job = reachJob = new CancellationTokenSource();
            var token = job.Token;
            try
            {
                scene.CheckDocument();
                var robot = scene.Robots.FirstOrDefault(r=>string.IsNullOrEmpty(id) || r.Id==id);
                if (robot == null) throw new InvalidOperationException("未找到机器人，请读取包含机器人的复合资源。");
                var joints = robot.DrivingJoints.Cast<TxJoint>().ToArray();
                var primes = new[] {2,3,5,7,11,13,17,19,23,29,31,37};
                if (joints.Length < 1 || joints.Length > primes.Length || robot.CurrentPose.JointValues.Count != joints.Length)
                    throw new InvalidOperationException("无法映射机器人驱动轴。");
                var lo = joints.Select(j => j.LowerSoftLimit).ToArray();
                var hi = joints.Select(j => j.UpperSoftLimit).ToArray();
                for (int j = 0; j < joints.Length; j++)
                    if (!(hi[j] >= lo[j]) || double.IsInfinity(hi[j]-lo[j]))
                        throw new InvalidOperationException("关节软限位无效：" + joints[j].Name);
                var origin = robot.AbsoluteLocation;
                var points = new List<double>();
                var clock = Stopwatch.StartNew();
                const int count = 6144;
                for (int i = 1; i <= count; i++)
                {
                    if (clock.ElapsedMilliseconds >= 6)
                    {
                        await Task.Delay(12, token);
                        token.ThrowIfCancellationRequested();
                        scene.CheckDocument();
                        clock.Restart();
                    }
                    var values = new ArrayList(joints.Length);
                    for (int j = 0; j < joints.Length; j++)
                        values.Add(lo[j] + (hi[j]-lo[j])*Halton(i, primes[j]));
                    var tcp = robot.GetTCPFByPoseData(new TxPoseData { JointValues = values });
                    if (tcp == null) continue;
                    double x = tcp[0,3], y = tcp[1,3], z = tcp[2,3];
                    if (double.IsNaN(x+y+z) || double.IsInfinity(x+y+z)) continue;
                    points.Add(x); points.Add(y); points.Add(z);
                }
                if (points.Count == 0) throw new InvalidOperationException("未获得有效 TCP 采样点。");
                var end = robot.AbsoluteLocation;
                for (int i=0;i<3;i++) for (int j=0;j<4;j++)
                    if (Math.Abs(origin[i,j]-end[i,j]) > 1e-6)
                        throw new InvalidOperationException("采样期间机器人基座移动，请在基座静止时重试。");
                Send(new { type = "reach", name = robot.Name, points });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) Send(new { type = "reachError", text = ex.Message }); }
            finally { if (reachJob == job) reachJob = null; job.Dispose(); }
        }
    }
}
