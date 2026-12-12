using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TxTools.FootingPlanExport
{
    // No SDK calls: file ownership, atomic final save and success-only cleanup.
    internal sealed class CacheSession
    {
        internal const string CacheRelativeRoot = "TxToolsCache\\FootingPlanExport";
        internal string Root { get; }
        // 缓存根：%TEMP%\TxToolsCache\FootingPlanExport，本次运行目录是它的子目录。
        internal string CacheRoot => Path.Combine(Root, CacheRelativeRoot);
        internal string RunId { get; }
        internal string RunDirectory { get; }
        internal string PlannedCojtPath => Path.Combine(RunDirectory, "FootingPlan_" + RunId + ".cojt");
        // 另存为对话框只能填纯文件名，这里给出本次唯一的 cojt 文件名；
        // 实际落盘目录取自对话框本身，可能是缓存目录，也可能是 PS 记住的上次目录。
        internal string SectionCojtPath => Path.Combine(RunDirectory, "Contour_" + RunId + ".cojt");
        internal static CacheSession CreateTemporary() => new CacheSession(Path.GetTempPath());
        internal string DxfPath => Path.Combine(RunDirectory, "FootingPlan.dxf");
        /// <summary>平面性判定容差（mm），按本次场景坐标尺度算出，传给转换器。</summary>
        internal double PlaneToleranceMm = 0.001;
        internal string CojtPath { get; private set; }
        internal string SavedPath { get; private set; }
        internal bool SceneDetached { get; set; }
        private string MarkerPath => Path.Combine(RunDirectory, ".footing-export-owner");
        private string _savedHash;

        internal CacheSession(string cacheRoot)
        {
            if (string.IsNullOrWhiteSpace(cacheRoot) || !Directory.Exists(cacheRoot))
                throw new IOException("系统临时目录无效，无法创建 COJT 缓存。");
            Root = Path.GetFullPath(cacheRoot);
            RunId = Guid.NewGuid().ToString("N");
            RunDirectory = Path.GetFullPath(Path.Combine(Root, CacheRelativeRoot, RunId));
            CheckContained(RunDirectory, Root);
            var ancestor = RunDirectory;
            while (!Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor);
            CheckNoLinks(ancestor, Root);
            Directory.CreateDirectory(RunDirectory);
            CheckNoLinks(RunDirectory, Root);
            File.WriteAllText(MarkerPath, RunId, Encoding.ASCII);
        }

        internal void SetCojtPath(string path)
        {
            var full = Path.GetFullPath(path);
            CheckContained(full, RunDirectory);
            if (!full.EndsWith(".cojt", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(full))
                throw new IOException("SDK 没有生成有效的 COJT 缓存目录：" + full);
            CheckNoLinks(full, RunDirectory);
            CojtPath = full;
        }

        // 截面 JT 直接写在本目录，避免先写临时位置再复制。
        internal string BeginStaging()
        {
            VerifyOwner();
            CheckContained(PlannedCojtPath, RunDirectory);
            if (!Directory.Exists(PlannedCojtPath)) Directory.CreateDirectory(PlannedCojtPath);
            CheckNoLinks(PlannedCojtPath, Root);
            return Path.Combine(PlannedCojtPath, "FootingPlan.jt");
        }

        internal bool TryCompleteStaging(out string jt)
        {
            jt = null;
            try
            {
                string file = Path.Combine(PlannedCojtPath, "FootingPlan.jt");
                if (!File.Exists(file)) return false;
                using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    if (!HasJtHeader(input)) return false;
                SetCojtPath(PlannedCojtPath);
                jt = FindJt();
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        // 只在本次运行目录内清理自己创建的空/半成品缓存目录。
        internal void DiscardStaging()
        {
            VerifyOwner();
            CojtPath = null;
            if (!Directory.Exists(PlannedCojtPath)) return;
            CheckNoLinks(PlannedCojtPath, RunDirectory);
            foreach (string file in Directory.GetFiles(PlannedCojtPath)) CheckNoLinks(file, RunDirectory);
            Directory.Delete(PlannedCojtPath, true);
        }

        // A visualization-only .cojt staging directory, not a library resource.
        // The JT bytes are serialized by PS's native contour component itself.
        internal string StageLocalJt(string source)
        {
            VerifyOwner();
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(source)) throw new IOException("SDK 未返回有效的本地截面 JT 文件：" + source);
            CheckContained(PlannedCojtPath, RunDirectory);
            Directory.CreateDirectory(PlannedCojtPath);
            CheckNoLinks(PlannedCojtPath, Root);
            string target = Path.Combine(PlannedCojtPath, "FootingPlan.jt");
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!HasJtHeader(input))
                    throw new IOException("SDK 本地保存结果不是有效的 JT 文件。");
                input.Position = 0;
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)) input.CopyTo(output);
                if (new FileInfo(target).Length != input.Length) throw new IOException("截面 JT 缓存复制不完整。");
            }
            SetCojtPath(PlannedCojtPath);
            return FindJt();
        }

        internal string StageStoredJt(string path)
        {
            if (File.Exists(path)) return StageLocalJt(path);
            if (!Directory.Exists(path)) throw new IOException("原生截面组件存储不存在：" + path);
            string jt = FindJtFile(path);
            if (jt == null) throw new IOException("截面 cojt 里没有找到 JT 文件：" + path);
            return StageLocalJt(jt);
        }

        // Prefer readable JT at the shallowest directory level. A file that
        // PS has opened for writing stays ineligible until the writer is closed.
        internal static string FindJtFile(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
            var pending = new Queue<string>();
            pending.Enqueue(directory);
            while (pending.Count != 0)
            {
                var current = pending.Dequeue();
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var file in Directory.GetFiles(current, "*.jt").OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                        if (IsReadableJt(file)) return file;
                    foreach (var child in Directory.GetDirectories(current)) pending.Enqueue(child);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }

        internal static bool IsReadableJt(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    return HasJtHeader(input);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool HasJtHeader(Stream input)
        {
            var header = new byte[80];
            return input.Read(header, 0, header.Length) == header.Length &&
                Encoding.ASCII.GetString(header).StartsWith("Version ", StringComparison.Ordinal);
        }

        // 原生命令写 cojt 是先建目录后写文件，必须等到顶层 JT 真正落盘。
        internal bool TryGetSectionCojt(out string directory)
        {
            directory = null;
            try
            {
                if (IsCojtReady(SectionCojtPath)) { directory = SectionCojtPath; return true; }
                foreach (var candidate in Directory.GetDirectories(RunDirectory, "*.cojt", SearchOption.TopDirectoryOnly))
                {
                    if (string.Equals(candidate, PlannedCojtPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!IsCojtReady(candidate)) continue;
                    directory = candidate;
                    return true;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }

        internal static bool IsCojtReady(string directory) => FindJtFile(directory) != null;

        internal void Trace(string step)
        {
            try
            {
                File.AppendAllText(Path.Combine(RunDirectory, "export-progress.log"),
                    DateTimeOffset.Now.ToString("O") + " " + step + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static string FindExactCojt(string fileName, IEnumerable<string> roots, CancellationToken token)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Queue<(string Path, int Depth)>();
            foreach (string root in roots)
                if (!string.IsNullOrWhiteSpace(root)) pending.Enqueue((root, 0));
            int remaining = 8192;
            while (pending.Count != 0 && remaining-- > 0)
            {
                token.ThrowIfCancellationRequested();
                var current = pending.Dequeue();
                if (!visited.Add(current.Path)) continue;
                try
                {
                    if ((File.GetAttributes(current.Path) & FileAttributes.ReparsePoint) != 0) continue;
                    string candidate = Path.Combine(current.Path, fileName);
                    if (IsCojtReady(candidate)) return candidate;
                    if (current.Depth >= 3) continue;
                    foreach (string child in Directory.EnumerateDirectories(current.Path))
                    {
                        if (pending.Count >= remaining) break;
                        pending.Enqueue((child, current.Depth + 1));
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }

        internal string FindJt()
        {
            if (CojtPath == null) throw new IOException("尚未生成 COJT。");
            CheckNoLinks(CojtPath, RunDirectory);
            var files = Directory.GetFiles(CojtPath, "*", SearchOption.TopDirectoryOnly)
                .Where(p => p.EndsWith(".jt", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (files.Length != 1) throw new IOException("COJT 需要唯一的顶层 JT 文件，实际为 " + files.Length + " 个。");
            CheckNoLinks(files[0], RunDirectory);
            return files[0];
        }

        // Used only by failure diagnostics. Prefer the exact staged JT that
        // was passed to the converter; otherwise inspect this run's cache.
        internal string GetInspectionJtPath()
        {
            if (!string.IsNullOrEmpty(CojtPath) && Directory.Exists(CojtPath))
            {
                string jt = FindJtFile(CojtPath);
                if (jt != null && File.Exists(jt)) return jt;
            }
            return FindJtFile(RunDirectory);
        }

        internal void SaveDxf(string destination)
        {
            VerifyOwner();
            var full = Path.GetFullPath(destination);
            if (!full.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase)) throw new IOException("保存文件必须使用 .dxf 扩展名。");
            var cacheRoot = Path.Combine(Root, CacheRelativeRoot);
            if (IsContained(full, cacheRoot) || string.Equals(full, DxfPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择缓存目录以外的 DXF 保存位置。");
            if (!File.Exists(DxfPath) || new FileInfo(DxfPath).Length == 0) throw new IOException("转换后的 DXF 不存在或为空。");
            var parent = Path.GetDirectoryName(full);
            if (!Directory.Exists(parent)) throw new IOException("保存目录不存在。");
            if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不能覆盖符号链接文件。");
            var pending = Path.Combine(parent, ".footing-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.Copy(DxfPath, pending, false);
                var hash = Hash(DxfPath);
                if (hash != Hash(pending)) throw new IOException("DXF 复制校验失败。");
                if (File.Exists(full)) File.Replace(pending, full, null); else File.Move(pending, full);
                if (hash != Hash(full)) throw new IOException("DXF 保存后校验失败，已保留缓存。");
                SavedPath = full;
                _savedHash = hash;
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }

        internal void CleanupAfterSave()
        {
            VerifyOwner();
            if (!SceneDetached) throw new IOException("临时截面仍可能引用 COJT，缓存已保留。");
            if (SavedPath == null || !File.Exists(SavedPath) || Hash(SavedPath) != _savedHash)
                throw new IOException("尚未成功保存 DXF，缓存已保留。");
            CheckContained(RunDirectory, Path.Combine(Root, CacheRelativeRoot));
            // Validate every descendant before issuing recursive deletion.
            var pending = new System.Collections.Generic.Stack<string>();
            pending.Push(RunDirectory);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                CheckNoLinks(directory, Root);
                foreach (var file in Directory.GetFiles(directory)) CheckNoLinks(file, Root);
                foreach (var child in Directory.GetDirectories(directory)) pending.Push(child);
            }
            Directory.Delete(RunDirectory, true);
        }

        private void VerifyOwner()
        {
            CheckContained(RunDirectory, Path.Combine(Root, CacheRelativeRoot));
            CheckNoLinks(RunDirectory, Root);
            CheckNoLinks(MarkerPath, Root);
            if (!File.Exists(MarkerPath) || File.ReadAllText(MarkerPath, Encoding.ASCII) != RunId)
                throw new IOException("缓存所有权校验失败。");
        }

        private static string Hash(string file)
        {
            using (var sha = SHA256.Create()) using (var stream = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(stream));
        }
        private static bool IsContained(string path, string root) => Path.GetFullPath(path).StartsWith(
            Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        private static void CheckContained(string path, string root)
        { if (!IsContained(path, root)) throw new IOException("缓存路径越界：" + path); }
        private static void CheckNoLinks(string path, string root)
        {
            var current = Path.GetFullPath(path);
            var stop = Path.GetFullPath(root).TrimEnd('\\', '/');
            if (!string.Equals(current.TrimEnd('\\', '/'), stop, StringComparison.OrdinalIgnoreCase) && !IsContained(current, root))
                throw new IOException("缓存路径越界：" + current);
            while (true)
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("缓存路径不能包含链接：" + current);
                if (string.Equals(current.TrimEnd('\\', '/'), stop, StringComparison.OrdinalIgnoreCase)) break;
                current = Path.GetDirectoryName(current);
                if (current == null) throw new IOException("无法校验缓存路径。");
            }
        }
    }
}
