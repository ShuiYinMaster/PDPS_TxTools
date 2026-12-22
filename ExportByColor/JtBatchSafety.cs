using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace TxTools.ExportByColor
{
    internal static class JtBatchSafety
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            internal uint Length, Load;
            internal ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
                TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        internal static long AvailableMiB()
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
            if (!GlobalMemoryStatusEx(ref status)) return 2048;
            ulong available = Math.Min(status.AvailablePhysical, Math.Min(status.AvailablePageFile, status.AvailableVirtual));
            return (long)(available >> 20);
        }

        // Admission estimates, not hard limits: JT compression and mesh density vary.
        // Account for both the decoder process and the expanded mesh/topology workspace.
        internal const long NativeMeshMiB = 512;

        internal static long EstimateMiB(string path)
        {
            try { return 192 + (new FileInfo(path).Length >> 14); } // 64 MiB per MiB of JT
            catch (IOException) { return 512; }
            catch (UnauthorizedAccessException) { return 512; }
        }

        internal static long FreeBudgetMiB(long budget, long reserved)
        {
            // Don't double-count memory already consumed by active jobs. Keep headroom for PS/CATIA.
            return reserved == 0 ? long.MaxValue : Math.Min(budget - reserved, AvailableMiB() * 3 / 4);
        }

        // Stop at a backing resource, but never at a prototype container. Identity,
        // not backing-file path, distinguishes independently placed instances.
        internal static List<T> Expand<T>(IEnumerable<T> roots, Func<T, string> key,
            Func<T, bool> container, Func<T, bool> hasBacking, Func<T, IEnumerable<T>> children,
            Action<T, Exception> onError = null, CancellationToken cancellation = default) where T : class
        {
            var result = new List<T>();
            var seen = new HashSet<string>();
            var todo = new Stack<T>();
            foreach (var root in roots) if (root != null) todo.Push(root);
            while (todo.Count != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                var node = todo.Pop();
                if (node == null || !seen.Add(key(node))) continue;
                try
                {
                    if (!container(node) && hasBacking(node)) { result.Add(node); continue; }
                    bool added = false;
                    foreach (var child in children(node))
                        if (child != null && key(child) != key(node)) { todo.Push(child); added = true; }
                    // Keep an unresolved leaf so its error is counted without dropping
                    // healthy siblings. Empty prototypes must also produce a diagnostic.
                    if (!added) result.Add(node);
                }
                catch (Exception ex)
                {
                    result.Add(node);
                    if (onError != null) onError(node, ex);
                }
            }
            result.Reverse();
            return result;
        }

        internal static T TakeCompleted<T>(List<T> pending, Func<T, Task> task, CancellationToken cancellation = default)
        {
            if (pending.Count == 0) throw new InvalidOperationException("Empty JT batch");
            var tasks = new Task[pending.Count];
            for (int i = 0; i < tasks.Length; i++) tasks[i] = task(pending[i]);
            // Await only the wrapper, so a faulted/cancelled resource is returned
            // to the per-resource error handler instead of faulting the batch.
            int index = Task.WaitAny(tasks, cancellation);
            var item = pending[index]; pending.RemoveAt(index); return item;
        }
    }
}
