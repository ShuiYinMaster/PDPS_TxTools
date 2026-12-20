using System;
using System.IO;
using System.IO.Compression;
using Tecnomatix.Engineering;

namespace TxTools.PostHub
{
    internal sealed class PostHubPackage
    {
        internal string CojtPath;
        internal string JtName;
        internal string DisplayName;
    }

    /// <summary>
    /// PostHub 下载的机器人包解压到 PS 系统库的 Robots 目录，得到可直接插入的 .cojt。
    /// 兼容两种压缩包结构：包内已带 .cojt 目录，或只含平铺的 TuneData.xml / .jt / 几何文件。
    /// </summary>
    internal static class PostHubPackages
    {
        internal static void ValidateDownload(string zipPath)
        {
            using (var input = File.OpenRead(zipPath))
            {
                if (input.Length == 0)
                    throw new InvalidDataException("下载内容为空，请重试。");
                // 站点可能将 HTML 或 JSON 错误响应也保存为 .zip，不能只看文件名或 MIME。
                if (input.ReadByte() != 'P' || input.ReadByte() != 'K'
                    || input.ReadByte() != 3 || input.ReadByte() != 4)
                    throw new InvalidDataException("返回的内容不是模型 ZIP，请检查登录状态和下载权限。");
                input.Position = 0;
                using (var archive = new ZipArchive(input, ZipArchiveMode.Read))
                {
                    if (archive.Entries.Count == 0)
                        throw new InvalidDataException("模型压缩包为空，请重新下载。");
                }
            }
        }

        internal static PostHubPackage Extract(string zipPath)
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
                throw new FileNotFoundException("下载的模型包不存在：" + zipPath, zipPath);

            string libraryRoot = TxApplication.SystemRootDirectory;
            if (string.IsNullOrWhiteSpace(libraryRoot))
                throw new InvalidOperationException("无法取得 Process Simulate 系统库根目录。");

            string robotRoot = Path.Combine(libraryRoot, "Robots");
            Directory.CreateDirectory(robotRoot);

            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                string jtName = FindJtName(archive);
                if (string.IsNullOrEmpty(jtName))
                    throw new InvalidDataException("下载的压缩包中没有 .jt 模型文件：" + Path.GetFileName(zipPath));

                string cojtFolder = null;
                string cojtKey = null;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string fullName = Normalize(entry.FullName);
                    string folderName;
                    string key = FindCojtKey(fullName, out folderName);
                    if (key == null) continue;
                    if (cojtKey == null || key.Length < cojtKey.Length)
                    {
                        cojtKey = key;
                        cojtFolder = folderName;
                    }
                }

                string cojtPath;
                if (cojtKey != null)
                {
                    cojtPath = Path.Combine(robotRoot, SafeName(cojtFolder));
                    Directory.CreateDirectory(cojtPath);
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string fullName = Normalize(entry.FullName);
                        if (!fullName.StartsWith(cojtKey, StringComparison.OrdinalIgnoreCase)) continue;

                        string relative = fullName.Substring(cojtKey.Length);
                        bool isDirectory = fullName.EndsWith("/", StringComparison.Ordinal)
                            || string.IsNullOrEmpty(entry.Name);
                        if (relative.Length == 0)
                        {
                            if (isDirectory) continue;
                            continue;
                        }

                        string destination = Path.Combine(cojtPath,
                            relative.Replace('/', Path.DirectorySeparatorChar));
                        if (!IsInside(cojtPath, destination)) continue;
                        if (isDirectory)
                        {
                            Directory.CreateDirectory(destination);
                            continue;
                        }

                        string parent = Path.GetDirectoryName(destination);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        entry.ExtractToFile(destination, true);
                    }
                }
                else
                {
                    cojtPath = Path.Combine(robotRoot,
                        SafeName(Path.GetFileNameWithoutExtension(jtName)) + ".cojt");
                    Directory.CreateDirectory(cojtPath);
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        if (IsJunk(entry.FullName)) continue;
                        string fileName = Path.GetFileName(entry.Name);
                        if (string.IsNullOrEmpty(fileName)) continue;
                        string destination = Path.Combine(cojtPath, fileName);
                        if (!IsInside(cojtPath, destination)) continue;
                        entry.ExtractToFile(destination, true);
                    }
                }

                if (!Directory.Exists(cojtPath))
                    throw new DirectoryNotFoundException("解压后未找到 COJT 目录：" + cojtPath);

                string modelName = Path.GetFileNameWithoutExtension(jtName);
                if (string.IsNullOrWhiteSpace(modelName))
                    modelName = Path.GetFileNameWithoutExtension(cojtPath);
                if (string.IsNullOrWhiteSpace(modelName))
                    modelName = Path.GetFileName(cojtPath);

                return new PostHubPackage
                {
                    CojtPath = cojtPath,
                    JtName = modelName,
                    DisplayName = Path.GetFileName(cojtPath)
                };
            }
        }

        private static string FindJtName(ZipArchive archive)
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                if (IsJunk(entry.FullName)) continue;
                if (entry.Name.EndsWith(".jt", StringComparison.OrdinalIgnoreCase))
                    return entry.Name;
            }
            return null;
        }

        private static string FindCojtKey(string fullName, out string folderName)
        {
            folderName = null;
            if (string.IsNullOrEmpty(fullName)) return null;
            string[] segments = fullName.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            string prefix = "";
            for (int i = 0; i < segments.Length; i++)
            {
                prefix += segments[i] + "/";
                if (segments[i].EndsWith(".cojt", StringComparison.OrdinalIgnoreCase))
                {
                    folderName = segments[i];
                    return prefix;
                }
            }
            return null;
        }

        private static string Normalize(string value)
        {
            return string.IsNullOrEmpty(value) ? string.Empty : value.Replace('\\', '/');
        }

        private static bool IsJunk(string fullName)
        {
            string normalized = Normalize(fullName);
            return normalized.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)
                || normalized.IndexOf("/__MACOSX/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string SafeName(string name)
        {
            string value = Path.GetFileName((name ?? string.Empty).Trim());
            if (string.IsNullOrWhiteSpace(value)) value = "PostHubRobot";
            foreach (char invalid in Path.GetInvalidFileNameChars())
                value = value.Replace(invalid, '_');
            return value;
        }

        private static bool IsInside(string root, string path)
        {
            string rootFull = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string pathFull = Path.GetFullPath(path);
            return pathFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase);
        }
    }
}
