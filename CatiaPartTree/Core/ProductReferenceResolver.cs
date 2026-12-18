using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TxTools.CatiaPartTree.Conversion;

namespace TxTools.CatiaPartTree.Core
{
    // One resolver per import. Keep the on-disk lookup separate from the
    // assembly tree: instances can share a source in a different directory.
    internal sealed class ProductReferenceResolver
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        private readonly string root;
        private readonly CancellationToken cancel;
        private readonly Dictionary<string, string> resolved = new Dictionary<string, string>(Paths);
        private readonly Dictionary<string, Dictionary<string, List<string>>> trees =
            new Dictionary<string, Dictionary<string, List<string>>>(Paths);

        internal ProductReferenceResolver(string product, CancellationToken token)
        {
            root = Path.GetDirectoryName(product);
            cancel = token;
        }

        internal string Locate(string product, string original, string stored, string identity)
        {
            cancel.ThrowIfCancellationRequested();
            string directory = Path.GetDirectoryName(product);
            string key = product + "\0" + stored + "\0" + identity;
            if (resolved.TryGetValue(key, out string path)) return path;

            string name = stored.Substring(stored.LastIndexOf('\\') + 1);
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("CATProduct 引用文件名无效：" + stored);

            // The saved absolute path or a path relative to the owning product
            // takes precedence, including parent directories and other drives.
            path = Existing(directory, stored);
            if (path == null && !string.IsNullOrEmpty(original))
            {
                int slash = original.LastIndexOf('\\');
                if (slash >= 0 && stored.StartsWith(original.Substring(0, slash + 1), StringComparison.OrdinalIgnoreCase))
                    path = Existing(directory, stored.Substring(slash + 1));
            }
            if (path == null) path = Existing(directory, name);
            if (path == null) path = Search(directory, name, stored, identity);
            if (path == null && !Paths.Equals(root, directory))
                path = Existing(root, name) ?? Search(root, name, stored, identity);
            if (path == null)
                throw new FileNotFoundException(Path.GetFileName(product) + " 找不到引用：" + stored +
                    "。已检查原路径、当前装配目录和子目录。", stored);
            resolved.Add(key, path);
            return path;
        }

        private static string Existing(string directory, string stored)
        {
            try
            {
                // A preview must not open device paths, alternate streams or
                // initiate an unsolicited connection to an unrelated UNC share.
                if (stored.StartsWith(@"\\?\", StringComparison.Ordinal) || stored.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                    (stored.Length > 1 && stored[1] == ':' && (stored.Length < 3 || stored[2] != '\\'))) return null;
                string file = Path.GetFullPath(Path.Combine(directory, stored));
                if (file.StartsWith(@"\\", StringComparison.Ordinal) &&
                    !Paths.Equals(Path.GetPathRoot(directory), Path.GetPathRoot(file))) return null;
                if (file.IndexOf(':', 2) >= 0 || !File.Exists(file)) return null;
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return null;
                CrossEnvIO.TransferPaths.CheckParents(Path.GetDirectoryName(file));
                return file;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is NotSupportedException) { return null; }
        }

        private string Search(string directory, string name, string stored, string identity)
        {
            if (!trees.TryGetValue(directory, out var index))
                trees.Add(directory, index = Index(directory));
            if (!index.TryGetValue(name, out var paths)) return null;
            if (paths.Count == 1) return paths[0];

            // A copied document may retain its ID. Prefer the longest saved
            // directory suffix only after ruling out distinct document IDs.
            var choices = paths;
            if (identity != null)
            {
                var matches = new List<string>();
                foreach (string path in paths)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (CfvContainer.HasProductIdentity(path, identity)) matches.Add(path);
                }
                if (matches.Count > 0) choices = matches;
            }
            string[] saved = stored.Split('\\');
            int best = -1;
            string selected = null;
            foreach (string path in choices)
            {
                var local = path.Split('\\');
                int n = 0;
                while (n < saved.Length && n < local.Length && Paths.Equals(saved[saved.Length - n - 1], local[local.Length - n - 1])) n++;
                if (n > best) { selected = path; best = n; }
                else if (n == best) selected = null;
            }
            if (selected != null) return selected;
            throw new InvalidDataException("找到多个同名引用，无法唯一确定 " + stored + "。候选文件：" +
                string.Join("、", choices.Take(3)));
        }

        private Dictionary<string, List<string>> Index(string directory)
        {
            var index = new Dictionary<string, List<string>>(Paths);
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(directory));
            while (pending.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                var folder = pending.Pop();
                try
                {
                    if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var item in folder.EnumerateFileSystemInfos())
                    {
                        cancel.ThrowIfCancellationRequested();
                        if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (item is DirectoryInfo child) { pending.Push(child); continue; }
                        string ext = item.Extension;
                        if (!Paths.Equals(ext, ".CATPart") && !Paths.Equals(ext, ".CATProduct") && !Paths.Equals(ext, ".cgr")) continue;
                        if (!index.TryGetValue(item.Name, out var matches)) index.Add(item.Name, matches = new List<string>());
                        matches.Add(item.FullName);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException) { }
            }
            return index;
        }
    }
}
