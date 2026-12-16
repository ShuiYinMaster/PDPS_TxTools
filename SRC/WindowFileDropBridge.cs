using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TxTools.Common
{
    /// <summary>
    /// 在宿主进程已有的窗口上接收「从资源管理器拖进来的文件」。
    ///
    /// 只做一件事：用线程消息钩子（WH_GETMESSAGE）在消息分发前截住 WM_DROPFILES。
    /// 实测依据（PS 2402）：ole32 对「没有 IDropTarget、但带 WS_EX_ACCEPTFILES」的窗口
    /// 做桥接时是 PostMessage 投递，消息会进目标线程的消息队列，
    /// 因此钩子能在 DispatchMessage 之前拿到并把 message 改写成 WM_NULL，
    /// 窗口过程根本不会收到它。
    ///
    /// 早先的实现还额外用 SetWindowLongPtr 替换了宿主窗口过程，用来兜「SendMessage 直投」
    /// 的情况。实测日志显示那条通道命中 0 次，而替换窗口过程会干扰 MFC 对自身窗口状态的
    /// 判断（主窗口标题更新异常即由此而来），所以整条通道已移除——
    /// 不碰宿主的窗口过程，是这里最重要的约束。
    ///
    /// 交付时机：拖放会话在 WM_DROPFILES 处理完才真正结束，所以路径先入队，
    /// 由一个短周期定时器在下一轮消息里统一打开窗体，不在消息处理里做重活。
    /// </summary>
    internal sealed class WindowFileDropBridge : IDisposable
    {
        private const int WmDropFiles = 0x0233;
        private const int WhGetMessage = 3;
        private const int PmRemove = 1;
        private const int GwlExStyle = -20;
        private const int WsExAcceptFiles = 0x00000010;
        private const uint MaxDropFiles = 512;
        private const int FlushMilliseconds = 60;

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        private readonly IntPtr _host;
        private readonly Func<string[], bool> _claim;
        private readonly Action<string[]> _deliver;
        private readonly Action<string> _reportError;
        private readonly Queue<string[]> _pending = new Queue<string[]>();
        private readonly object _gate = new object();
        private readonly Dictionary<uint, IntPtr> _hooks = new Dictionary<uint, IntPtr>();
        // 委托必须由字段持有，否则 GC 回收后钩子回调会跳到已释放的地址。
        private readonly HookProc _hookProc;
        // 定时器在挂接线程（宿主 UI 线程）创建，Tick 也回到该线程，交付因此是线程安全的。
        private readonly System.Windows.Forms.Timer _flush;

        private bool _hostAcceptedFiles;
        private bool _disposed;

        private WindowFileDropBridge(IntPtr host, Func<string[], bool> claim,
            Action<string[]> deliver, Action<string> reportError)
        {
            _host = host;
            _claim = claim;
            _deliver = deliver;
            _reportError = reportError;
            _hookProc = OnThreadMessage;
            _flush = new System.Windows.Forms.Timer { Interval = FlushMilliseconds };
            _flush.Tick += (s, e) => { _flush.Stop(); FlushPending(); };
        }

        /// <summary>
        /// 挂到 host 所在线程上。claim 判断这批路径要不要归插件（false 表示放行给宿主），
        /// deliver 在下一轮消息里执行。
        /// 不修改宿主的窗口过程，也不改动它的窗口样式。
        /// </summary>
        internal static WindowFileDropBridge Attach(IntPtr host, Func<string[], bool> claim,
            Action<string[]> deliver, Action<string> reportError)
        {
            if (host == IntPtr.Zero || !IsWindow(host))
                throw new ArgumentException("宿主窗口句柄无效。", nameof(host));
            if (claim == null) throw new ArgumentNullException(nameof(claim));
            if (deliver == null) throw new ArgumentNullException(nameof(deliver));

            var bridge = new WindowFileDropBridge(host, claim, deliver, reportError ?? (_ => { }));
            try { bridge.Install(); }
            catch
            {
                bridge.Dispose();
                throw;
            }
            return bridge;
        }

        internal bool IsAttached { get { return _hooks.Count > 0; } }

        /// <summary>宿主窗口原本就接受文件（带 WS_EX_ACCEPTFILES）。只读观测，不改它。</summary>
        internal bool HostAcceptedFiles { get { return _hostAcceptedFiles; } }

        /// <summary>诊断输出（可为空）。只记录消息从哪条通道来，不参与任何判断。</summary>
        internal Action<string> Trace { get; set; }

        private void Install()
        {
            // 记录宿主原始状态，离线版沿用原有设置。
            _hostAcceptedFiles = (GetWindowLong(_host, GwlExStyle) & WsExAcceptFiles) != 0;

            // 钩子只装在宿主窗口所属线程上：WM_DROPFILES 是投给该窗口的，
            // 也只会出现在那条线程的消息队列里。
            InstallHook(GetWindowThreadProcessId(_host, out _));
            if (_hooks.Count == 0)
                throw new InvalidOperationException("无法在宿主窗口线程安装消息钩子，已放弃挂接。");
        }

        private void InstallHook(uint thread)
        {
            if (thread == 0 || _hooks.ContainsKey(thread)) return;
            var hook = SetWindowsHookEx(WhGetMessage, _hookProc, IntPtr.Zero, thread);
            if (hook != IntPtr.Zero) _hooks.Add(thread, hook);
        }

        private bool _enabledByBridge;

        internal void EnableHostDrops()
        {
            if (_disposed || _enabledByBridge || _hostAcceptedFiles) return;
            DragAcceptFiles(_host, true);
            _enabledByBridge = true;
        }

        [DllImport("shell32.dll")]
        private static extern void DragAcceptFiles(IntPtr hwnd, bool accept);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_enabledByBridge && IsWindow(_host)) DragAcceptFiles(_host, false);

            foreach (var hook in _hooks.Values) UnhookWindowsHookEx(hook);
            _hooks.Clear();

            try { _flush.Stop(); _flush.Dispose(); }
            catch { }

            lock (_gate) _pending.Clear();
        }

        /// <summary>
        /// 在消息被 GetMessage 取出、DispatchMessage 之前看到它。
        /// 只处理 WM_DROPFILES，且只处理本进程窗口的那一条。
        /// </summary>
        private IntPtr OnThreadMessage(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && wParam == (IntPtr)PmRemove && lParam != IntPtr.Zero && !_disposed)
            {
                // MSG { HWND hwnd; UINT message; WPARAM wParam; LPARAM lParam; ... }
                // message 在 hwnd 之后，x64 下受对齐影响，偏移正是 IntPtr.Size。
                uint message = unchecked((uint)Marshal.ReadInt32(lParam, IntPtr.Size));
                if (message == WmDropFiles)
                {
                    var hwnd = Marshal.ReadIntPtr(lParam, 0);
                    var hdrop = Marshal.ReadIntPtr(lParam, IntPtr.Size * 2);
                    if (Trace != null) Trace("消息钩子通道看到 WM_DROPFILES，hwnd=0x" +
                        hwnd.ToInt64().ToString("X") + "，hdrop=0x" + hdrop.ToInt64().ToString("X"));
                    // 只处理本进程的窗口：别的进程的 HDROP 我们读不到也不该动。
                    GetWindowThreadProcessId(hwnd, out uint owner);
                    // 只接收当前主框架及其子窗口，独立插件窗口保留自己的拖放语义。
                    if (owner == GetCurrentProcessId() && (hwnd == _host || IsChild(_host, hwnd)) && TryTake(hdrop))
                    {
                        // 改写成 WM_NULL，DispatchMessage 之后等于什么也没发生。
                        Marshal.WriteInt32(lParam, IntPtr.Size, 0);
                    }
                }
            }
            // 该参数在 Win32 文档里被忽略，传当前钩子与 NULL 等价。
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        /// <summary>
        /// 读取 HDROP 并决定是否接管。返回 true 表示这批文件归插件：
        /// 路径已入队、HDROP 已释放，调用方要把原消息丢掉。
        /// 返回 false 表示放行，此时 HDROP 没有被释放，宿主照常处理。
        /// </summary>
        private bool TryTake(IntPtr hdrop)
        {
            if (hdrop == IntPtr.Zero || _disposed) return false;

            string[] paths;
            try { paths = ReadDrop(hdrop); }
            catch (Exception error)
            {
                _reportError("读取拖放文件失败。" + error.GetBaseException().Message);
                return false;
            }
            if (paths.Length == 0) return false;

            bool take;
            try { take = _claim(paths); }
            catch (Exception error)
            {
                _reportError("判断拖放文件失败。" + error.GetBaseException().Message);
                return false;
            }
            if (!take) return false;

            // 接管即由我们释放：宿主不会再收到这条消息，没有人会替我们 DragFinish。
            DragFinish(hdrop);
            lock (_gate) _pending.Enqueue(paths);
            ScheduleFlush();
            return true;
        }

        /// <summary>拖放会话这时还没收尾，等下一轮消息再打开窗体。</summary>
        private void ScheduleFlush()
        {
            try
            {
                _flush.Stop();
                _flush.Start();
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException)
            {
                // 定时器属于别的线程时无法启动；退化为同步交付，至少不丢文件。
                FlushPending();
            }
        }

        private void FlushPending()
        {
            if (_disposed) return;
            var batches = new List<string[]>();
            lock (_gate)
            {
                while (_pending.Count > 0) batches.Add(_pending.Dequeue());
            }
            foreach (var paths in batches)
            {
                try { _deliver(paths); }
                catch (Exception error)
                {
                    _reportError("打开资源导入失败。" + error.GetBaseException().Message);
                }
            }
        }

        /// <summary>
        /// 从 HDROP 里取出文件全路径。DragQueryFile 只是读，释放要单独 DragFinish。
        /// 缓冲区按 DragQueryFile 返回的长度精确申请，路径里带中文不会截断。
        /// </summary>
        private static string[] ReadDrop(IntPtr hdrop)
        {
            uint count = DragQueryFile(hdrop, 0xFFFFFFFF, null, 0);
            if (count == 0 || count > MaxDropFiles) return Array.Empty<string>();

            var paths = new List<string>((int)count);
            for (uint index = 0; index < count; index++)
            {
                uint length = DragQueryFile(hdrop, index, null, 0);
                if (length == 0 || length > 32767) continue;
                var buffer = new System.Text.StringBuilder((int)length + 1);
                if (DragQueryFile(hdrop, index, buffer, length + 1) == 0) continue;
                paths.Add(buffer.ToString());
            }
            return paths.ToArray();
        }

        // ── P/Invoke ──

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr parent, IntPtr child);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWindowsHookEx(int type, HookProc callback, IntPtr module, uint thread);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint DragQueryFile(IntPtr hdrop, uint index, System.Text.StringBuilder file, uint length);

        [DllImport("shell32.dll")]
        private static extern void DragFinish(IntPtr hdrop);
    }
}
