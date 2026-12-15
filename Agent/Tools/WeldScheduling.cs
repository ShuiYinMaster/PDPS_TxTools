using System;
using System.Collections.Generic;
using System.Linq;
using TxTools.AutoPathPlanner;

namespace TxTools.Agent.Tools
{
    // No SDK calls. A blocked candidate is never made eligible just to balance the load.
    internal static class WeldScheduling
    {
        internal static bool PathPassed(PlanningReport result, int expected)
        {
            return expected > 0 && result != null && result.OperationCount == 1 &&
                result.PlaybackVerifiedOperations == 1 && result.FailedSegments == 0 &&
                result.FailedPathGroups == 0 && result.PreparedOnlyOperations == 0 && result.WeldCount == expected;
        }

        internal static int[] Balance(bool[,] eligible, int[] weights)
        {
            int count = weights.Length, machines = eligible.GetLength(1);
            if (machines == 0 || eligible.GetLength(0) != count || weights.Any(w => w <= 0))
                throw new ArgumentException("候选矩阵或工序点数无效。");
            var loads = new long[machines];
            var assignment = Enumerable.Repeat(-1, count).ToArray();
            var choices = Enumerable.Range(0, count).Select(i => Enumerable.Range(0, machines)
                .Where(j => eligible[i, j]).ToArray()).ToArray();
            foreach (int i in Enumerable.Range(0, count).OrderBy(i => choices[i].Length).ThenByDescending(i => weights[i]))
            {
                if (choices[i].Length == 0) continue;
                int selected = choices[i].OrderBy(j => loads[j]).First();
                loads[selected] += weights[i];
                assignment[i] = selected;
            }
            return assignment;
        }

        internal static int[] Order(double[,] cost, int first, int last, out double before, out double after)
        {
            int n = cost.GetLength(0);
            if (n < 2 || n > 300 || n != cost.GetLength(1) || first < 1 || last < 0 || first + last > n)
                throw new ArgumentException("排序要求 2..300 个点，锁定首点至少一个，首尾锁定不能重叠。");
            foreach (double c in cost)
                if (double.IsNaN(c) || double.IsInfinity(c) || c < 0) throw new ArgumentException("缺少有效关节节拍估算。");
            var original = Enumerable.Range(0, n).ToArray();
            double Sum(int[] path) => Enumerable.Range(1, n - 1).Sum(k => cost[path[k-1], path[k]]);
            before = Sum(original);
            var solver = new WeldOrderOptimizer(null) { LockFirst = first, LockLast = last };
            var best = solver.Solve(n, (i, j) => cost[i,j], null);
            // The plugin skips short free spans. A two/three-point span can still improve.
            if (n - first - last <= 3)
            {
                best = (int[])original.Clone();
                for (int i = first; i < n - last; i++)
                    for (int flip = 0; flip <= 1; flip++)
                    {
                        var candidate = (int[])original.Clone();
                        int value = candidate[i];
                        Array.Copy(candidate, first, candidate, first + 1, i - first);
                        candidate[first] = value;
                        if (flip != 0) Array.Reverse(candidate, first + 1, n - last - first - 1);
                        if (Sum(candidate) < Sum(best)) best = candidate;
                    }
            }
            if (!original.SequenceEqual(best.OrderBy(x => x)) ||
                !original.Take(first).SequenceEqual(best.Take(first)) ||
                !original.Skip(n-last).SequenceEqual(best.Skip(n-last)))
                throw new InvalidOperationException("优化结果未保持点集合或锁定范围。");
            after = Sum(best);
            if (before - after > 1e-6) return best;
            after = before;
            return original;
        }
    }
}
