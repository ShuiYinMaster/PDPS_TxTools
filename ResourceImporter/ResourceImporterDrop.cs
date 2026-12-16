using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.ResourceImporter
{
    /// <summary>
    /// 将 Process Simulate 和 Process Designer 主窗口的模型拖放接到各自的资源导入窗体。
    ///
    /// 分工：
    ///   - 认哪些文件归插件（.jt/.cojt/.catpart/.cgr/.step/.stp/.3dxml/CATProduct）；
    ///     别的（例如 .psz 工程包）不接管，原样留给宿主自己的拖放处理。
    ///   - 导入窗体已经开着且没在跑批次时，直接追加到现有列表，不新开窗口；
    ///     否则新建一个已预填文件的导入窗体。
    ///
    /// 挂接时机：ResourceImporterCommand 的实例构造（PS 构建 ribbon 时就会执行）与每次 Execute。
    /// 但构造那一刻 PS 主窗口通常还没创建（PS 先建 ribbon、后显示框架窗口），
    /// 所以拿不到 HWND 时会在 UI 线程排一个 400ms 的定时器持续重试，
    /// 直到窗口就绪并挂上为止；挂在别的窗口或点按钮打开窗体都只是补充入口。
    /// </summary>
    internal static class ResourceImporterDrop
    {
        // ole32 把 hwnd ↔ IDropTarget 的关联存成窗口属性（名字取自 ole32.dll 里的宽字符串）。
        // 该属性非空 = 宿主的拖放走 OLE 路线，此时 WM_DROPFILES 永远不会来，
        // 挂上去只会白忙一场，还会给窗口加上无意义的 ACCEPTFILES 样式。
        private const string OleDropTargetProperty = "OleDropTargetInterface";

        private static WindowFileDropBridge _bridge;
        private static Action<string[]> _designerReceiver;

        internal static void EnsureDesigner(Action<string[]> receiver)
        {
            _designerReceiver = receiver;
            Ensure();
        }
        private static ResourceImporterForm _open;
        private static string _lastFailure;
        // 主窗口在命令实例构造时往往还没创建（PS 先建 ribbon 再显示框架窗口），
        // 所以第一次拿不到 HWND 很正常，必须持续重试到就绪为止。
        private static System.Windows.Forms.Timer _retry;
        private static int _attempts;
        private static bool _decided;          // 路线已判定（挂上或确认走 OLE），不再重试
        private const int RetryMilliseconds = 400;
        private const int RetryLimit = 200;    // 约 80 秒，足够覆盖大工程加载

        /// <summary>让主窗口接受拖放。可重复调用；主窗口没就绪时会自己排重试。</summary>
        internal static void Ensure()
        {
            if (_decided)
            {
                // 已定案：要么挂上了，要么确认宿主走 OLE（再试也没用）。
                StopRetry();
                return;
            }
            if (TryAttach())
            {
                StopRetry();
                return;
            }
            StartRetry();
        }

        /// <summary>记录一次命令实例构造，用于区分「构造函数没跑」和「跑了但窗口没就绪」。</summary>
        internal static void NoteCommandCreated()
        {
            TraceDrop("命令实例已创建（构造函数），当前主窗口=0x" +
                FindHostWindow().ToInt64().ToString("X"));
        }

        private static bool TryAttach()
        {
            try
            {
                var host = FindHostWindow();
                if (host == IntPtr.Zero) return false;   // 主窗口还没建好，等下一次

                // 先判定路线：宿主已有 OLE 放置目标时不挂，等走 OLE 分流方案。
                var oleTarget = GetProp(host, OleDropTargetProperty);
                if (oleTarget != IntPtr.Zero)
                {
                    _lastFailure = "宿主已在主窗口登记 OLE 放置目标（" + OleDropTargetProperty +
                        " = 0x" + oleTarget.ToInt64().ToString("X") + "），WM_DROPFILES 路线不适用。";
                    _decided = true;
                    TraceDrop("跳过挂接：" + _lastFailure);
                    return true;   // 已定案，停止重试
                }

                _bridge = WindowFileDropBridge.Attach(host, Claim, Deliver, Report);
                if (_designerReceiver != null) _bridge.EnableHostDrops();
                _bridge.Trace = TraceDrop;
                _lastFailure = null;
                _decided = true;
                TraceDrop("已挂接：host=0x" + host.ToInt64().ToString("X") +
                    "，宿主原本 ACCEPTFILES=" + _bridge.HostAcceptedFiles +
                    "，第 " + (_attempts + 1) + " 次尝试");
                return true;
            }
            catch (Exception error)
            {
                // 拖放挂不上不能连累命令本身：记下原因，继续重试。
                _lastFailure = error.GetBaseException().Message;
                if (_attempts == 0) TraceDrop("挂接失败（将在后台重试）：" + _lastFailure);
                return false;
            }
        }

        private static void StartRetry()
        {
            if (_retry != null || _decided) return;
            try
            {
                var timer = new System.Windows.Forms.Timer { Interval = RetryMilliseconds };
                timer.Tick += (s, e) =>
                {
                    _attempts++;
                    if (_attempts > RetryLimit)
                    {
                        StopRetry();
                        TraceDrop("放弃等待主窗口：重试 " + RetryLimit + " 次仍未就绪");
                        return;
                    }
                    if (TryAttach()) StopRetry();
                };
                _retry = timer;
                timer.Start();
                TraceDrop("主窗口尚未就绪，已开始后台等待（每 " + RetryMilliseconds + "ms 一次）");
            }
            catch (Exception error)
            {
                // 非 UI 线程创建 WinForms 定时器会失败；此时只能靠 Execute 再试一次。
                TraceDrop("重试定时器启动失败（可能不在 UI 线程）：" + error.GetBaseException().Message);
            }
        }

        private static void StopRetry()
        {
            var timer = _retry;
            _retry = null;
            if (timer == null) return;
            try { timer.Stop(); timer.Dispose(); }
            catch { }
        }

        /// <summary>卸载时调用（宿主退出或插件被禁用）。</summary>
        internal static void Shutdown()
        {
            StopRetry();
            _decided = false;
            _designerReceiver = null;
            if (_bridge == null) return;
            _bridge.Dispose();
            _bridge = null;
        }

        internal static string LastFailure { get { return _lastFailure; } }

        /// <summary>
        /// 拖放诊断轨迹。与 settings.json 同目录，单行一条、超过 256KB 自动清空。
        /// 只记事实（路线判定、消息从哪条通道来、认领还是放行），不参与任何逻辑判断。
        /// </summary>
        internal static string TracePath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TxTools", "ResourceImporter", "drop.log");
            }
        }

        private static void TraceDrop(string message)
        {
            try
            {
                string path = TracePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 256 * 1024) File.WriteAllText(path, string.Empty);
                File.AppendAllText(path,
                    DateTime.Now.ToString("MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // 宿主原生认识的容器格式。批次里只要混进一个，整批都交给它：
        // 用户拖工程包过来是想打开工程，我们抢过来会让他打不开。
        private static readonly string[] HostContainers = { ".psz", ".psb", ".psq" };

        private static bool Claim(string[] paths)
        {
            if (paths == null || paths.Length == 0) return false;
            string first = Path.GetFileName(paths[0]);
            for (int index = 0; index < paths.Length; index++)
            {
                string extension = Path.GetExtension(paths[index]);
                if (HostContainers.Any(format => string.Equals(format, extension, StringComparison.OrdinalIgnoreCase)))
                {
                    TraceDrop("认领判定：" + paths.Length + " 个文件（首个 " + first + "）→ 放行给宿主，批次含工程容器 " + extension);
                    return false;
                }
            }
            // 只要有一个文件是导入器认识的格式就接管整批；其余类型在 Deliver 里再过滤。
            bool take = paths.Any(ResourceConversion.Supports);
            TraceDrop("认领判定：" + paths.Length + " 个文件（首个 " + first + "）→ " + (take ? "接管" : "放行给宿主"));
            return take;
        }

        private static void Deliver(string[] paths)
        {
            var files = paths
                .Where(File.Exists)
                .Where(ResourceConversion.Supports)
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (files.Length == 0)
            {
                TraceDrop("交付：过滤后没有可用文件，忽略");
                return;
            }

            // 两套命令可能由同一个程序集注册，不能用命令的构造顺序推断当前平台。
            Route(files, TxApplication.PlatformType, _designerReceiver, DeliverOffline);
        }

        private static void Route(string[] files, TxPlatformType platform, Action<string[]> designer, Action<string[]> offline)
        {
            if (platform == TxPlatformType.EmServer && designer != null)
            {
                designer(files);
                return;
            }

            if (platform == TxPlatformType.Offline || platform == TxPlatformType.TeamcenterOffline) offline(files);
            else MessageBox.Show("请在 PD on eMServer 或 PS 离线工程中加载对应的资源导入命令。",
                "资源导入", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void DeliverOffline(string[] files)
        {
            if (_open != null && !_open.IsDisposed)
            {
                _open.AcceptDropped(files);
                if (_open.WindowState == FormWindowState.Minimized)
                    _open.WindowState = FormWindowState.Normal;
                _open.Activate();
                TraceDrop("交付：" + files.Length + " 个文件追加到已打开的导入窗口");
                return;
            }

            ResourceImportSession session;
            try
            {
                // 构造时校验「已打开离线工程 + 物理根树」，不满足会抛带说明的异常。
                session = new ResourceImportSession();
            }
            catch (Exception error)
            {
                string reason = error.GetBaseException().Message;
                TraceDrop("交付失败（无可用工程）：" + reason);
                MessageBox.Show(reason, "资源导入",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            ShowOffline(new ResourceImporterForm(session, files));
            TraceDrop("交付：" + files.Length + " 个文件，已新建导入窗口");
        }

        internal static void ShowOffline(ResourceImporterForm form)
        {
            form.FormClosed += (s, e) => { if (ReferenceEquals(_open, form)) _open = null; };
            _open = form;
            form.Show();
            form.Activate();
        }

        private static void Report(string message)
        {
            _lastFailure = message;
            TraceDrop("错误：" + message);
        }

        /// <summary>
        /// 宿主主窗口。插件跑在宿主进程内，正常情况 MainWindowHandle 直接可用；
        /// 极早期或宿主屏蔽了该属性时，退回「本进程里面积最大的可见顶层窗口」。
        /// </summary>
        private static IntPtr FindHostWindow()
        {
            try
            {
                var handle = Process.GetCurrentProcess().MainWindowHandle;
                if (handle != IntPtr.Zero) return handle;
            }
            catch { }

            var pid = GetCurrentProcessId();
            IntPtr best = IntPtr.Zero;
            long bestArea = 0;
            EnumWindows((hwnd, parameter) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out uint owner);
                if (owner != pid) return true;
                if (GetWindowTextLength(hwnd) == 0) return true;   // 跳过工具窗、隐藏面板
                if (!GetWindowRect(hwnd, out NativeRect rect)) return true;
                long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                if (area <= bestArea) return true;
                bestArea = area;
                best = hwnd;
                return true;
            }, IntPtr.Zero);
            return best;
        }

        private delegate bool EnumWindowProc(IntPtr hwnd, IntPtr parameter);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowProc callback, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetProp(IntPtr hwnd, string name);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();
    }
}
