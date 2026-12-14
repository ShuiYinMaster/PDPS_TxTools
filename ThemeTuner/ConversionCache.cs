using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TxTools.ThemeTuner
{
    internal sealed class ConversionCache
    {
        private static readonly string[] Prefixes =
            { "TxTools-STEP-", "TxTools-CGR-", "TxTools-COJT-", "TxTools_JT_CGR_", "TxTools-Jt3dxml-" };
        private readonly DateTime _cutoff = DateTime.UtcNow.AddDays(-1);
        private readonly Dictionary<string, long> _entries = new Dictionary<string, long>();
        private int _skipped;

        internal int Count => _entries.Count;
        internal double Megabytes => _entries.Values.Sum() / 1048576d;
        internal string Summary => _skipped == 0 ? "" : $" 已跳过 {_skipped} 个无法访问、包含链接或已变化的目录。";

        internal static ConversionCache Scan()
        {
            var cache = new ConversionCache();
            foreach (var dir in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories("TxTools*"))
            {
                if (!Prefixes.Any(prefix => dir.Name.StartsWith(prefix, StringComparison.Ordinal)
                    && Guid.TryParseExact(dir.Name.Substring(prefix.Length), "N", out _))) continue;
                try
                {
                    if (dir.LastWriteTimeUtc < cache._cutoff)
                        cache._entries.Add(dir.FullName, cache.Measure(dir));
                }
                catch (IOException) { cache._skipped++; }
                catch (UnauthorizedAccessException) { cache._skipped++; }
            }
            return cache;
        }

        private long Measure(FileSystemInfo item)
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0 || item.LastWriteTimeUtc >= _cutoff)
                throw new IOException("缓存包含链接或近期修改。");
            if (item is FileInfo file) return file.Length;
            return ((DirectoryInfo)item).EnumerateFileSystemInfos().Sum(Measure);
        }

        internal int Clear()
        {
            int removed = 0;
            foreach (var entry in _entries)
            {
                try
                {
                    var dir = new DirectoryInfo(entry.Key);
                    if (Measure(dir) != entry.Value) { _skipped++; continue; }
                    dir.Delete(true);
                    removed++;
                }
                catch (IOException) { _skipped++; }
                catch (UnauthorizedAccessException) { _skipped++; }
            }
            return removed;
        }
    }
}
