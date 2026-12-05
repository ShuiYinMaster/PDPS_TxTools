using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace TxTools.MechArena
{
    internal enum ViewportSample
    {
        Active,
        LostFocus,
        Escaped
    }

    internal sealed class MechArenaViewportInput : IDisposable
    {
        private const int GetMessageHook = 3;
        private const uint RootWindow = 2;
        private const int MouseTravel = 180;

        private readonly ReticleWindow _reticle = new ReticleWindow();
        private readonly uint _process = GetCurrentProcessId();
        private readonly HookCallback _onMessage;
        private readonly Dictionary<uint, IntPtr> _hooks = new Dictionary<uint, IntPtr>();
        private IntPtr _viewerHost;
        private Point _viewerOriginOffset;
        private Point _previousCenter;
        private NativeRect? _originalClip;
        private NativeRect? _appliedClip;
        private bool _showReticle;
        private volatile bool _inputReserved;
        private volatile bool _waitForLeftRelease;
        private volatile bool _waitForEscapeRelease;
        private int _firePressed;
        private int _escapePressed;

        public MechArenaViewportInput() { _onMessage = FilterMessage; }

        public bool Captured { get; private set; }
        public bool BlocksViewerMouse => _inputReserved && HostHasForeground();

        public void Reserve(Point viewerPixel)
        {
            var pointer = Cursor.Position;
            var hit = WindowFromPoint(pointer);
            uint hitThread = GetWindowThreadProcessId(hit, out uint hitProcess);
            var host = GetAncestor(hit, RootWindow);
            var origin = new Point();
            if (hitThread == 0 || hitProcess != _process || host == IntPtr.Zero || !ClientToScreen(host, ref origin))
                throw new InvalidOperationException("无法定位 Process Simulate 的 3D 视口。");

            _viewerHost = host;
            _viewerOriginOffset = new Point(pointer.X - viewerPixel.X - origin.X,
                pointer.Y - viewerPixel.Y - origin.Y);
            _waitForLeftRelease = true;
            _waitForEscapeRelease = IsDown(Keys.Escape);
            Interlocked.Exchange(ref _firePressed, 0);
            Interlocked.Exchange(ref _escapePressed, 0);

            // Native PS dispatch does not necessarily run through WinForms IMessageFilter.
            InstallHook(GetCurrentThreadId());
            InstallHook(hitThread);
            InstallHook(GetWindowThreadProcessId(host, out _));
            _inputReserved = true;
        }

        public bool TryGetCenter(Point aimPixel, out Point center)
        {
            center = new Point();
            if (_viewerHost == IntPtr.Zero || !IsWindowVisible(_viewerHost) || IsIconic(_viewerHost) ||
                !ClientToScreen(_viewerHost, ref center))
                return false;
            center.Offset(_viewerOriginOffset);
            center.Offset(aimPixel);
            return true;
        }

        public bool Capture(Point aimPixel, bool showReticle)
        {
            if (!_inputReserved || !HostHasForeground() || !TryGetCenter(aimPixel, out var center))
                return false;
            uint centerThread = GetWindowThreadProcessId(WindowFromPoint(center), out uint owner);
            if (centerThread == 0 || owner != _process) return false;
            InstallHook(centerThread);
            _waitForLeftRelease = IsDown(Keys.LButton);
            Interlocked.Exchange(ref _firePressed, 0);
            _showReticle = showReticle;
            _previousCenter = center;
            ConfinePointer(center);
            Cursor.Position = center;
            Cursor.Hide();
            Captured = true;
            if (_showReticle) _reticle.CenterAt(center);
            return true;
        }

        public ViewportSample Sample(Point aimPixel, out int dx, out int dy)
        {
            dx = 0;
            dy = 0;
            if (!HostHasForeground() || !TryGetCenter(aimPixel, out var center))
                return ViewportSample.LostFocus;

            bool escapeDown = IsDown(Keys.Escape);
            if (!escapeDown) _waitForEscapeRelease = false;
            if (Volatile.Read(ref _escapePressed) != 0 || (escapeDown && !_waitForEscapeRelease))
                return ViewportSample.Escaped;

            if (_waitForLeftRelease && !IsDown(Keys.LButton)) _waitForLeftRelease = false;
            var pointer = Cursor.Position;
            if (center == _previousCenter)
            {
                dx = pointer.X - center.X;
                dy = pointer.Y - center.Y;
            }
            else
            {
                ConfinePointer(center);
                _previousCenter = center;
            }
            if (pointer != center) Cursor.Position = center;
            if (_showReticle) _reticle.CenterAt(center);
            return ViewportSample.Active;
        }

        public void PressFire()
        {
            if (!_waitForLeftRelease) Interlocked.Exchange(ref _firePressed, 1);
        }

        public void ReleaseFire() => _waitForLeftRelease = false;

        public bool ReadFire()
        {
            bool pressed = Interlocked.Exchange(ref _firePressed, 0) != 0;
            return pressed || (!_waitForLeftRelease && IsDown(Keys.LButton)) || IsDown(Keys.Space);
        }

        private IntPtr FilterMessage(int code, IntPtr remove, IntPtr messagePointer)
        {
            if (code == 0 && remove == (IntPtr)1 && messagePointer != IntPtr.Zero && _inputReserved)
            {
                uint message = unchecked((uint)Marshal.ReadInt32(messagePointer, IntPtr.Size));
                bool mouse = IsMouseMessage(message);
                bool key = message == 0x0100 || message == 0x0101;
                if ((mouse || key) && HostHasForeground())
                {
                    if (mouse)
                    {
                        if (message == 0x0201 || message == 0x0203) PressFire(); // left down/double-click
                        else if (message == 0x0202) ReleaseFire(); // left up
                        Marshal.WriteInt32(messagePointer, IntPtr.Size, 0); // WM_NULL
                    }
                    else if (ConsumeKey(messagePointer, message))
                    {
                        Marshal.WriteInt32(messagePointer, IntPtr.Size, 0);
                    }
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, remove, messagePointer);
        }

        private static bool IsMouseMessage(uint message) =>
            (message >= 0x0200 && message <= 0x020E) || // client move, buttons, wheel
            (message >= 0x00A0 && message <= 0x00AD) || // non-client move and buttons
            (message >= 0x02A0 && message <= 0x02A3) || message == 0x007B; // hover/leave and context menu

        private bool ConsumeKey(IntPtr messagePointer, uint message)
        {
            var header = Marshal.PtrToStructure<MessageHeader>(messagePointer);
            switch ((Keys)header.WParam.ToUInt32())
            {
                case Keys.Escape:
                    if (message == 0x0101) _waitForEscapeRelease = false;
                    else if (!_waitForEscapeRelease) Interlocked.Exchange(ref _escapePressed, 1);
                    return true;
                case Keys.W:
                case Keys.A:
                case Keys.S:
                case Keys.D:
                case Keys.Space:
                    return true;
                default:
                    return false;
            }
        }

        private bool HostHasForeground()
        {
            var foreground = GetForegroundWindow();
            return foreground != IntPtr.Zero &&
                GetWindowThreadProcessId(foreground, out uint process) != 0 && process == _process;
        }

        private void InstallHook(uint thread)
        {
            if (thread == 0 || _hooks.ContainsKey(thread)) return;
            var hook = SetWindowsHookEx(GetMessageHook, _onMessage, IntPtr.Zero, thread);
            if (hook == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法接管 3D 视口的鼠标输入。");
            _hooks.Add(thread, hook);
        }

        private void ConfinePointer(Point center)
        {
            if (!_originalClip.HasValue && GetClipCursor(out var previous))
                _originalClip = previous;
            if (!_originalClip.HasValue || !GetWindowRect(_viewerHost, out var hostBounds)) return;

            var travel = new Rectangle(center.X - MouseTravel, center.Y - MouseTravel, 2 * MouseTravel + 1, 2 * MouseTravel + 1);
            var bounds = Rectangle.Intersect(travel, hostBounds.Bounds);
            if (!bounds.Contains(center)) return;
            var clip = new NativeRect(bounds);
            if (ClipCursor(ref clip)) _appliedClip = clip;
        }

        public void Release()
        {
            _inputReserved = false;
            if (_appliedClip.HasValue && _originalClip.HasValue &&
                GetClipCursor(out var current) && current.Bounds == _appliedClip.Value.Bounds)
            {
                var original = _originalClip.Value;
                if (original.Bounds == SystemInformation.VirtualScreen) ClearClipCursor(IntPtr.Zero);
                else ClipCursor(ref original);
            }
            _appliedClip = null;
            _originalClip = null;

            foreach (var hook in _hooks.Values) UnhookWindowsHookEx(hook);
            _hooks.Clear();
            _viewerHost = IntPtr.Zero;
            if (!Captured) return;
            Captured = false;
            Cursor.Show();
            _reticle.Hide();
        }

        public void Dispose()
        {
            Release();
            _reticle.Dispose();
        }

        public static bool IsDown(Keys key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct MessageHeader
        {
            public IntPtr Window;
            public uint Message;
            public UIntPtr WParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            private int _left, _top, _right, _bottom;
            public NativeRect(Rectangle bounds)
            {
                _left = bounds.Left;
                _top = bounds.Top;
                _right = bounds.Right;
                _bottom = bounds.Bottom;
            }
            public Rectangle Bounds => Rectangle.FromLTRB(_left, _top, _right, _bottom);
        }

        private delegate IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int type, HookCallback callback, IntPtr module, uint thread);
        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr window, ref Point point);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
        [DllImport("user32.dll")]
        private static extern bool GetClipCursor(out NativeRect clip);
        [DllImport("user32.dll")]
        private static extern bool ClipCursor(ref NativeRect clip);
        [DllImport("user32.dll", EntryPoint = "ClipCursor")]
        private static extern bool ClearClipCursor(IntPtr clip);

        private sealed class ReticleWindow : Form
        {
            private static readonly Color ClearColor = Color.Magenta;

            public ReticleWindow()
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                ShowInTaskbar = false;
                TopMost = true;
                Size = new Size(25, 25);
                BackColor = ClearColor;
                TransparencyKey = ClearColor;
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var parameters = base.CreateParams;
                    parameters.ExStyle |= 0x00000020 | 0x08000000 | 0x00000080; // transparent, no activate, tool window
                    return parameters;
                }
            }

            protected override void WndProc(ref Message message)
            {
                if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
                {
                    message.Result = new IntPtr(3); // MA_NOACTIVATE
                    return;
                }
                if (message.Msg == 0x0084) // WM_NCHITTEST
                {
                    message.Result = new IntPtr(-1); // HTTRANSPARENT
                    return;
                }
                base.WndProc(ref message);
            }

            public void CenterAt(Point screenPoint)
            {
                var location = new Point(screenPoint.X - Width / 2, screenPoint.Y - Height / 2);
                if (Location != location) Location = location;
                if (!Visible) Show();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                DrawReticle(e.Graphics, Color.Black, 3);
                DrawReticle(e.Graphics, Color.FromArgb(165, 252, 222), 1);
            }

            private static void DrawReticle(Graphics graphics, Color color, float width)
            {
                using (var pen = new Pen(color, width))
                {
                    graphics.DrawLine(pen, 3, 12, 8, 12);
                    graphics.DrawLine(pen, 16, 12, 21, 12);
                    graphics.DrawLine(pen, 12, 3, 12, 8);
                    graphics.DrawLine(pen, 12, 16, 12, 21);
                    graphics.DrawRectangle(pen, 12, 12, 1, 1);
                }
            }
        }
    }
}
