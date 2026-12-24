using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Media.Media3D;
using Tecnomatix.Engineering;

namespace TxTools.TxRender
{
    internal sealed partial class RenderPanel
    {
        // Retain rigid transforms, never full contact masks, JSON, or PS objects.
        private sealed class Sample
        {
            internal int Id, Pairs, First = -1, Second = -1;
            internal DateTime Stamp;
            internal double? Seconds;
            internal Matrix3D[] Poses;
            private int[] changed;
            internal long Bytes => 256L + 144L*Poses.Length + 4L*(changed?.Length ?? 0);
            internal List<double[]> Welds;
            internal bool Estimated, Incomplete, Break, Discrete;

            // Every sparse sample is independently seekable. Never build a chain of frame deltas.
            internal void Compact(Matrix3D[] basis)
            {
                if (Poses.Length < 64) return;
                var indices = new List<int>();
                if (!ReferenceEquals(Poses,basis))
                    for (int i=0;i<Poses.Length;i++)
                        if (Poses[i]!=basis[i])
                        {
                            indices.Add(i);
                            if (indices.Count>Poses.Length/2) return;
                        }
                changed = indices.ToArray();
                var sparse = new Matrix3D[changed.Length];
                for (int i=0;i<changed.Length;i++) sparse[i]=Poses[changed[i]];
                Poses=sparse;
            }

            internal Sample Restore(Matrix3D[] basis)
            {
                if (changed == null) return this;
                var copy = (Sample)MemberwiseClone();
                copy.Poses=(Matrix3D[])basis.Clone();
                for (int i=0;i<changed.Length;i++) copy.Poses[changed[i]]=Poses[i];
                copy.changed=null;
                return copy;
            }
        }

        private readonly LinkedList<Sample> history = new LinkedList<Sample>();
        private Matrix3D[] basisPoses;
        private long historyBytes;
        private Sample seeking;
        private int historySequence;
        private bool continuous = true, breakPath = true, resetTrack = true;

        private double? SimulationTime()
        {
            try
            {
                double t = (observedPlayer ?? TxApplication.ActiveDocument.SimulationPlayer).CurrentTime;
                return double.IsNaN(t) || double.IsInfinity(t) ? (double?)null : t;
            }
            catch (Exception) { return null; }
        }

        private void ResetTrack()
        {
            history.Clear();
            basisPoses=null;
            historyBytes=0;
            seeking = null;
            resetTrack = breakPath = true;
        }

        private void AppendSamples(IEnumerable<Sample> samples)
        {
            var rows = new List<object>();
            foreach (var s in samples)
            {
                s.Id = ++historySequence;
                if (basisPoses == null)
                {
                    basisPoses=s.Poses;
                    historyBytes=144L*basisPoses.Length;
                }
                else
                {
                    // Keep the newest snapshot dense for the next continuous check.
                    var last=history.Last.Value;
                    historyBytes-=last.Bytes;
                    last.Compact(basisPoses);
                    historyBytes+=last.Bytes;
                }
                history.AddLast(s);
                historyBytes+=s.Bytes;
                while (history.Count > 2 && (history.Count > 1800 || historyBytes > 128L*1024*1024))
                {
                    historyBytes-=history.First.Value.Bytes;
                    history.RemoveFirst();
                }
                rows.Add(new { id=s.Id, time=s.Seconds, pairs=s.Pairs, a=s.First, b=s.Second,
                    estimated=s.Estimated, incomplete=s.Incomplete, cut=s.Break, welds=s.Welds });
            }
            Send(new { type="track", reset=resetTrack, first=history.First.Value.Id, rows, continuous });
            resetTrack = false;
        }

        private bool HandleTimeline(string message)
        {
            if (!message.StartsWith("timeline:",StringComparison.Ordinal)) return false;
            string action = message.Substring(9);
            if (current == null || current.Scope != scope || Pending || requested != null || reread)
            {
                Send(new { type="trackError", text="请等待场景更新或报告导出完成。" });
                return true;
            }
            if (action == "on" || action == "off")
            {
                continuous = action == "on";
                contactJob?.Cancel();
                breakPath = true;
                return true;
            }
            if (action == "clear")
            {
                contactJob?.Cancel();
                ResetTrack();
                var mark = new Sample { Stamp=current.Sampled, Seconds=current.Seconds, Poses=displayed,
                    Estimated=current.Estimated, Pairs=current.Pairs.Length, Break=true };
                MarkNewPair(mark,current.Pairs,null);
                AppendSamples(new[] { mark });
                return true;
            }
            if (action == "live")
            {
                seeking = null;
                paused = false;
                gapJob?.Cancel();
                contactJob?.Cancel();
                breakPath = true;
                Send(new { type="pause", paused });
            }
            else
            {
                var target = int.TryParse(action,out int id) ? history.FirstOrDefault(s=>s.Id==id) : null;
                if (target == null)
                {
                    Send(new { type="trackError", text="此帧已移出历史范围，请重新选择。" });
                    return true;
                }
                seeking = target.Restore(basisPoses);
                paused = true;
                gapJob?.Cancel();
                contactJob?.Cancel();
                Send(new { type="pause", paused, replay=true });
            }
            if (!busy) RefreshScene();
            return true;
        }

        private static void MarkNewPair(Sample row, IEnumerable<SurfaceMesh.ContactPair> pairs,
            HashSet<(int,int)> seen)
        {
            foreach (var p in pairs)
            {
                if (seen != null && !seen.Add((p.First,p.Second))) continue;
                if (row.First < 0) { row.First=p.First; row.Second=p.Second; }
            }
        }

        private static List<Sample> InspectInterval(SurfaceMesh[] meshes, Sample previous, Sample next,
            Snapshot prior, Snapshot frame, CancellationToken token, bool sweep)
        {
            var rows = new List<Sample>();
            var seen = new HashSet<(int,int)>();
            if (!next.Break && prior != null)
                foreach (var p in prior.Pairs) seen.Add((p.First,p.Second));
            next.Discrete=!next.Break && (!sweep || previous==null || !(next.Seconds>previous.Seconds));
            if (sweep && !next.Break && previous != null && next.Seconds > previous.Seconds)
            {
                var result = SurfaceMesh.Sweep(meshes,previous.Poses,next.Poses,prior.Pairs,frame.Scope,token);
                next.Incomplete = result.Incomplete;
                int checks = 0;
                foreach (double t in result.Times.Distinct().OrderBy(x=>x))
                {
                    token.ThrowIfCancellationRequested();
                    if (++checks > 8) { next.Incomplete=true; break; }
                    var poses = SurfaceMesh.Between(previous.Poses,next.Poses,t);
                    var pairs = new List<SurfaceMesh.ContactPair>();
                    SurfaceMesh.Contacts(meshes,poses,token,pairs,scope:frame.Scope,
                        previous:previous.Poses,previousPairs:prior.Pairs);
                    var row = new Sample { Stamp=next.Stamp, Estimated=true, Poses=poses, Pairs=pairs.Count,
                        Seconds=previous.Seconds+(next.Seconds-previous.Seconds)*t };
                    MarkNewPair(row,pairs,seen);
                    if (row.First >= 0) rows.Add(row);
                    else if (pairs.Count == 0) next.Incomplete=true;
                }
            }
            next.Pairs = frame.Pairs.Length;
            MarkNewPair(next,frame.Pairs,seen);
            rows.Add(next);
            return rows;
        }
    }
}
