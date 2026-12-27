using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using TxTools.Agent.Core;

namespace TxTools.ThemeTuner
{
    /// <summary>一条可清理的缓存/临时项目；在「清理缓存」对话框中展示，由用户勾选后才删除。</summary>
    internal sealed class CacheItem
    {
        internal string Category;
        internal string Name;
        internal string FullPath;
        internal long Bytes;
        internal DateTime ModifiedUtc;
        internal bool InUse;
        internal bool IsDirectory;
    }

    internal sealed class CacheClearResult
    {
        internal int Removed;
        internal long RemovedBytes;
        internal int Skipped;
        internal readonly List<string> Failed = new List<string>();
    }

    /// <summary>
    /// 扫描各插件留下的缓存与临时目录，不按时间或固定白名单预先过滤；全部列给用户勾选后再清理。
    /// 删除前重新检查重解析点，避免顺着链接删到目录之外。
    /// </summary>
    internal sealed class ConversionCache
    {
        // %TEMP% 下直接以「前缀 + Guid」命名的转换暂存目录。
        private static readonly string[] TempPrefixes =
            { "TxTools-STEP-", "TxTools-CGR-", "TxTools-COJT-", "TxTools_JT_CGR_", "TxTools-Jt3dxml-" };

        internal static List<CacheItem> Scan()
        {
            var items = new List<CacheItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ScanTempScratch(items, seen);
            ScanFootingCache(items, seen);
            ScanTxToolsTemp(items, seen);
            ScanDesktopPet(items, seen);
            ScanLocalData(items, seen);
            return items;
        }

        /// <summary>%TEMP%\TxTools-STEP-|CGR-|COJT-|JT_CGR_|Jt3dxml-&lt;Guid&gt; 转换暂存目录。</summary>
        private static void ScanTempScratch(List<CacheItem> items, HashSet<string> seen)
        {
            foreach (string dir in SafeGetDirectories(Path.GetTempPath(), "TxTools*"))
            {
                string name = Path.GetFileName(dir);
                foreach (string prefix in TempPrefixes)
                {
                    if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (Guid.TryParseExact(name.Substring(prefix.Length), "N", out _)) TryAdd(items, seen, "转换暂存", name, dir);
                    break;
                }
            }
        }

        /// <summary>%TEMP%\TxToolsCache：FootingPlanExport 逐次运行缓存及其它缓存目录。</summary>
        private static void ScanFootingCache(List<CacheItem> items, HashSet<string> seen)
        {
            foreach (string top in SafeGetDirectories(Path.Combine(Path.GetTempPath(), "TxToolsCache")))
            {
                if (string.Equals(Path.GetFileName(top), "FootingPlanExport", StringComparison.Ordinal))
                {
                    foreach (string run in SafeGetEntries(top))
                        TryAdd(items, seen, "截面导出缓存", Path.GetFileName(run), run);
                }
                else
                {
                    TryAdd(items, seen, "缓存", Path.GetFileName(top), top);
                }
            }
        }

        /// <summary>%TEMP%\TxTools（TxToolsTemp.RootPath）下各插件留下的全部子项；按 PID 分目录的配置逐进程列出。</summary>
        private static void ScanTxToolsTemp(List<CacheItem> items, HashSet<string> seen)
        {
            string root = ResolveTxToolsTempRoot();
            if (!Directory.Exists(root)) return;
            foreach (string plugin in SafeGetDirectories(root))
            {
                string pluginName = Path.GetFileName(plugin);
                foreach (string child in SafeGetEntries(plugin))
                {
                    string childName = Path.GetFileName(child);
                    if (Directory.Exists(child) && IsPidContainer(child))
                    {
                        foreach (string pidDir in SafeGetDirectories(child))
                        {
                            string pidName = Path.GetFileName(pidDir);
                            int pid = ParsePid(pidName);
                            TryAdd(items, seen, "插件临时", pluginName + "\\" + childName + "\\" + pidName, pidDir,
                                pid > 0 && IsProcessAlive(pid));
                        }
                        continue;
                    }
                    bool inUse = false;
                    if (string.Equals(pluginName, "Instances", StringComparison.Ordinal) && !Directory.Exists(child))
                    {
                        int pid = ParsePid(Path.GetFileNameWithoutExtension(childName));
                        inUse = pid > 0 && IsProcessAlive(pid);
                    }
                    TryAdd(items, seen, "插件临时", pluginName + "\\" + childName, child, inUse);
                }
            }
        }

        /// <summary>%TEMP%\TxAgentDesktopPet 下按 Windows 会话分的桌宠会话目录。</summary>
        private static void ScanDesktopPet(List<CacheItem> items, HashSet<string> seen)
        {
            foreach (string session in SafeGetDirectories(Path.Combine(Path.GetTempPath(), "TxAgentDesktopPet")))
                TryAdd(items, seen, "桌宠临时", "TxAgentDesktopPet\\" + Path.GetFileName(session), session);
        }

        /// <summary>%LOCALAPPDATA%\TxTools 下各插件 WebView2 配置及其它可清理目录；设置文件不列入。</summary>
        private static void ScanLocalData(List<CacheItem> items, HashSet<string> seen)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(local))
            {
                foreach (string profile in SafeGetDirectories(Path.Combine(local, "TxTools", "WebView2")))
                    TryAdd(items, seen, "WebView2 数据", Path.GetFileName(profile) + "（含登录与站点数据）", profile);
                AddNamedDirectory(items, seen, "WebView2 数据", "ResourceLibrary（含收藏与站点数据）",
                    Path.Combine(local, "TxTools", "ResourceLibrary", "WebView2"));
                AddNamedDirectory(items, seen, "还原点", "RestorePoints（AI 修改前自动快照）", Path.Combine(local, "TxTools", "RestorePoints"));
                AddNamedDirectory(items, seen, "日志", "Logs（诊断日志）", Path.Combine(local, "TxTools", "Logs"));
                AddNamedDirectory(items, seen, "代码备份", "CodeBackups", Path.Combine(local, "TxTools", "CodeBackups"));
                AddNamedDirectory(items, seen, "CGR 输出", "Cgr（可能被 CATIA 引用）", Path.Combine(local, "TxTools", "Cgr"));
            }
            AddNamedDirectory(items, seen, "CGR 输出", "TxCgr（可能被 CATIA 引用）", Path.Combine(Path.GetTempPath(), "TxCgr"));
            string profileRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profileRoot))
                AddNamedDirectory(items, seen, "CGR 输出", ".txcgr（可能被 CATIA 引用）", Path.Combine(profileRoot, ".txcgr"));
        }

        /// <summary>删除用户勾选的项目；删除前校验重解析点并重新计量。失败项计入 Skipped/Failed。</summary>
        internal static CacheClearResult Clear(IEnumerable<CacheItem> items)
        {
            var result = new CacheClearResult();
            if (items == null) return result;
            foreach (CacheItem item in items)
            {
                if (item == null || string.IsNullOrEmpty(item.FullPath)) continue;
                try
                {
                    bool isDirectory = Directory.Exists(item.FullPath);
                    if (!isDirectory && !File.Exists(item.FullPath))
                    {
                        result.Skipped++;
                        result.Failed.Add(item.Name + "（已不存在）");
                        continue;
                    }
                    if (!TryMeasure(item.FullPath, isDirectory, out long bytes))
                    {
                        result.Skipped++;
                        result.Failed.Add(item.Name + "（包含链接、无权限或无法访问）");
                        continue;
                    }
                    if (isDirectory) Directory.Delete(item.FullPath, true);
                    else File.Delete(item.FullPath);
                    result.Removed++;
                    result.RemovedBytes += bytes;
                }
                catch (IOException)
                {
                    result.Skipped++;
                    result.Failed.Add(item.Name + "（被占用或正在使用）");
                }
                catch (UnauthorizedAccessException)
                {
                    result.Skipped++;
                    result.Failed.Add(item.Name + "（无权限）");
                }
            }
            return result;
        }

        internal static string FormatSize(long bytes)
        {
            if (bytes >= 1073741824L) return (bytes / 1073741824d).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1048576L) return (bytes / 1048576d).ToString("0.##", CultureInfo.InvariantCulture) + " MB";
            if (bytes >= 1024L) return (bytes / 1024d).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        }

        private static void AddNamedDirectory(List<CacheItem> items, HashSet<string> seen, string category, string name, string path)
        {
            if (Directory.Exists(path)) TryAdd(items, seen, category, name, path);
        }

        private static void TryAdd(List<CacheItem> items, HashSet<string> seen, string category, string name, string path, bool inUse = false)
        {
            if (string.IsNullOrEmpty(path) || seen.Contains(path)) return;
            bool isDirectory = Directory.Exists(path);
            if (!isDirectory && !File.Exists(path)) return;
            if (!TryMeasure(path, isDirectory, out long bytes)) return;
            DateTime modified;
            try
            {
                modified = isDirectory ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path);
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            seen.Add(path);
            items.Add(new CacheItem
            {
                Category = category,
                Name = name,
                FullPath = path,
                Bytes = bytes,
                ModifiedUtc = modified,
                InUse = inUse,
                IsDirectory = isDirectory
            });
        }

        /// <summary>递归计量目录/文件大小；遇到重解析点或无法访问时返回 false，不纳入可清理清单。</summary>
        private static bool TryMeasure(string path, bool isDirectory, out long bytes)
        {
            bytes = 0;
            if (!isDirectory)
            {
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                    bytes = info.Length;
                    return true;
                }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }
            var pending = new Stack<string>();
            pending.Push(path);
            try
            {
                while (pending.Count > 0)
                {
                    string current = pending.Pop();
                    FileAttributes attributes = File.GetAttributes(current);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        foreach (string child in Directory.GetFileSystemEntries(current)) pending.Push(child);
                    }
                    else
                    {
                        bytes += new FileInfo(current).Length;
                    }
                }
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static bool IsPidContainer(string directory)
        {
            string[] entries = SafeGetEntries(directory);
            if (entries.Length == 0) return false;
            foreach (string entry in entries)
                if (!Directory.Exists(entry) || ParsePid(Path.GetFileName(entry)) <= 0) return false;
            return true;
        }

        private static string[] SafeGetDirectories(string parent, string pattern = "*")
        {
            try { return Directory.Exists(parent) ? Directory.GetDirectories(parent, pattern) : new string[0]; }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        private static string[] SafeGetEntries(string parent)
        {
            try { return Directory.Exists(parent) ? Directory.GetFileSystemEntries(parent) : new string[0]; }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        private static string ResolveTxToolsTempRoot()
        {
            try { return TxToolsTemp.RootPath; }
            catch { return Path.Combine(Path.GetTempPath(), "TxTools"); }
        }

        private static int ParsePid(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 10) return 0;
            foreach (char c in name)
                if (c < '0' || c > '9') return 0;
            return int.TryParse(name, out int pid) && pid > 0 ? pid : 0;
        }

        private static bool IsProcessAlive(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                    return !process.HasExited;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (Exception) { return true; }
        }
    }
}
