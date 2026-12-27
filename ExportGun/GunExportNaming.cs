using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace TxTools.ExportGun
{
    internal static class GunExportNaming
    {
        internal static string NextGeometryName(string requestedName, string fallback, ISet<string> usedNames, bool preserveOperationName = false)
        {
            string stem = string.IsNullOrWhiteSpace(requestedName) ? fallback : requestedName.Trim();
            if (string.IsNullOrWhiteSpace(stem)) stem = "Item";
            stem = Regex.Replace(stem, preserveOperationName ? @"[\x00-\x1f]" : @"[/\\:*?""<>|\x00-\x1f]", "_");
            int maxLength = preserveOperationName ? int.MaxValue : 80;
            string first = stem.Substring(0, Math.Min(stem.Length, maxLength));
            if (usedNames.Add(first)) return first;
            for (int sequence = 2; sequence < int.MaxValue; sequence++)
            {
                string suffix = "_" + sequence.ToString("D3", CultureInfo.InvariantCulture);
                string candidate = stem.Substring(0, Math.Min(stem.Length, maxLength - suffix.Length)) + suffix;
                if (usedNames.Add(candidate)) return candidate;
            }
            throw new InvalidOperationException("几何名称序号已超出范围。");
        }

        internal static string NextXmlPath(string directory, string operation, DateTime batchTime, ref int sequence)
        {
            string stem = Regex.Replace(operation ?? "", @"[/\\:*?""<>|\x00-\x1f]", "_").Trim().TrimEnd('.');
            if (stem.Length == 0) stem = "操作";
            if (stem.Length > 80) stem = stem.Substring(0, char.IsHighSurrogate(stem[79]) ? 79 : 80);
            string prefix = stem + "_" + batchTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_";
            string path;
            do
            {
                path = Path.Combine(directory, prefix + (++sequence).ToString("D3", CultureInfo.InvariantCulture) + ".3dxml");
            } while (File.Exists(path) || Directory.Exists(path));
            return path;
        }

        internal static string NextOperationName(string operationName, DateTime exportedAt, ISet<string> usedNames)
        {
            string stem = string.IsNullOrWhiteSpace(operationName) ? "Operation" : operationName.Trim();
            stem = Regex.Replace(stem, @"[/\\:*?""<>|\x00-\x1f]", "_");
            string date = exportedAt.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string marker = "-" + date + "-";
            int largest = 0;
            foreach (string name in usedNames)
            {
                if (string.IsNullOrEmpty(name)) continue;
                int at = name.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                int sequence;
                if (at < 0 || !int.TryParse(name.Substring(at + marker.Length), NumberStyles.None,
                    CultureInfo.InvariantCulture, out sequence) || sequence < 1) continue;
                string suffix = marker + sequence.ToString("D3", CultureInfo.InvariantCulture);
                string prefix = stem.Substring(0, Math.Min(stem.Length, 80 - suffix.Length));
                if (string.Equals(name.Substring(0, at), prefix, StringComparison.OrdinalIgnoreCase))
                    largest = Math.Max(largest, sequence);
            }
            while (largest < int.MaxValue)
            {
                string suffix = marker + (++largest).ToString("D3", CultureInfo.InvariantCulture);
                string candidate = stem.Substring(0, Math.Min(stem.Length, 80 - suffix.Length)) + suffix;
                if (usedNames.Add(candidate)) return candidate;
            }
            throw new InvalidOperationException("操作导出序号已超出范围。");
        }
    }
}
