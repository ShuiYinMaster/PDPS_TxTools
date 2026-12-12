using System;
using System.Globalization;
using System.IO;

namespace TxTools.FootingPlanExport
{
    // DXF 默认文件名：<文档名>_<yyyyMMdd>_<序号>.dxf。
    // 单独成类，便于在不启动 PS 的情况下回归命名与序号规则。
    internal static class DxfNaming
    {
        internal const string FallbackBase = "FootingPlan";

        // 去掉文件名非法字符；Windows 不允许的字符统一换成下划线，尾部点号会截断扩展名。
        internal static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return FallbackBase;
            char[] invalid = Path.GetInvalidFileNameChars();
            var builder = new System.Text.StringBuilder(name.Length);
            foreach (char c in name) builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            string result = builder.ToString().Trim().TrimEnd('.');
            return result.Length == 0 ? FallbackBase : result;
        }

        // 序号按目标目录里已有的同名文件递增，两位起；同一目录多次导出不会互相覆盖。
        internal static string DefaultFileName(string folder, string baseName, DateTime today)
        {
            string name = Sanitize(baseName);
            string prefix = name + "_" + today.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "_";
            int next = 1;
            try
            {
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                {
                    foreach (string file in Directory.EnumerateFiles(folder, prefix + "*.dxf"))
                    {
                        string stem = Path.GetFileNameWithoutExtension(file);
                        if (string.IsNullOrEmpty(stem) || !stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        int serial;
                        if (int.TryParse(stem.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out serial) && serial >= next)
                            next = serial + 1;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return prefix + next.ToString("00", CultureInfo.InvariantCulture) + ".dxf";
        }
    }
}
