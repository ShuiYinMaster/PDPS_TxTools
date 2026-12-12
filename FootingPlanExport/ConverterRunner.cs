using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TxTools.FootingPlanExport
{
    internal static class ConverterRunner
    {
        internal static string Executable => Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "FootingPlanExport", "converter", "JtToDxf.exe");

        // 部署核对用：日志里记下转换器的修改时间与大小，避免“只换了 DLL 没换转换器”这类问题。
        internal static string Signature
        {
            get
            {
                try
                {
                    var file = new FileInfo(Executable);
                    return file.Exists
                        ? file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " / " + file.Length + " B"
                        : "缺失";
                }
                catch (Exception) { return "不可读"; }
            }
        }

        internal static Task RunAsync(string jt, string dxf, CancellationToken token,
                                      IProgress<(int Percent, string Stage, string Count)> progress,
                                      double planeToleranceMm = 0)
            => RunExecutableAsync(Executable, jt, dxf, token, null, progress, planeToleranceMm);

        internal static async Task RunExecutableAsync(string executable, string jt, string dxf, CancellationToken token,
            IProgress<int> progress, IProgress<(int Percent, string Stage, string Count)> details = null,
            double planeToleranceMm = 0)
        {
            if (!File.Exists(executable)) throw new FileNotFoundException("缺少 JT→DXF 转换器，请完整安装插件包。", executable);
            // JT 顶点是 float32，平面性判定必须随坐标尺度放宽；显式传参后旧版转换器也不会误判。
            string arguments = Quote(jt) + " " + Quote(dxf) + " --progress";
            if (planeToleranceMm > 0 && !double.IsNaN(planeToleranceMm) && !double.IsInfinity(planeToleranceMm))
                arguments += " --plane-tolerance " + planeToleranceMm.ToString("0.######", CultureInfo.InvariantCulture);
            var start = new ProcessStartInfo(executable, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(executable)
            };
            using (var process = new Process { StartInfo = start })
            {
                token.ThrowIfCancellationRequested();
                if (!process.Start()) throw new IOException("无法启动 JT→DXF 转换器。");
                var stderr = process.StandardError.ReadToEndAsync();
                using (token.Register(() => { try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }))
                {
                    string line;
                    while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        const string prefix = "::progress::";
                        if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        var fields = line.Substring(prefix.Length).Split('|');
                        if (fields.Length < 2 || !int.TryParse(fields[0], out int percent) || percent < 0 || percent > 100)
                            continue;
                        string count = null;
                        if (fields.Length == 4 && int.TryParse(fields[2], out int completed) &&
                            int.TryParse(fields[3], out int total) && completed >= 0 && completed <= total)
                            count = completed + "/" + total;
                        progress?.Report(percent);
                        details?.Report((percent, fields[1], count));
                    }
                    await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);
                    var errors = await stderr.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (process.ExitCode != 0) throw new IOException("JT→DXF 转换失败：\n" + errors);
                }
            }
            if (!File.Exists(dxf) || new FileInfo(dxf).Length == 0) throw new IOException("转换器没有生成 DXF。");
        }

        // Windows CommandLineToArgvW quoting, including trailing backslashes.
        internal static string Quote(string value)
        {
            if (value == null || value.IndexOf('\0') >= 0) throw new ArgumentException("Invalid process argument");
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') result.Append('\\', slashes * 2 + 1); else result.Append('\\', slashes);
                result.Append(c); slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('"');
            return result.ToString();
        }
    }
}
