// TxTools.ToolsHub / ToolsHubCommand.cs
// “小工具集合”独立命令入口。注册与 Agent 一致的 PS 内置可停靠 Viewer 后优先使用停靠窗口；
// 未注册的环境保留独立窗口入口，不修改或猜测 PS 配置。

using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using TxTools.Agent.Core;
using TxTools.Agent.UI;
using TxTools.ToolsHub.UI;

namespace TxTools.ToolsHub
{
    public sealed class ToolsHubCommand : TxButtonCommand
    {
        public override string Bitmap => "image.Small.ToolsHub.bmp";
        public override string LargeBitmap => "image.ToolsHub.png";
        public override string Name => "小工具集合";
        public override string Category => "TxTools";
        public override string Description => "离线小工具与配方集合：选取对象、填写参数并直接执行，不消耗模型额度";

        private static ToolsHubForm _form;
        private static ToolsHubControl _content;

        public override void Execute(object cmdParams)
        {
            // 在 PS 主线程捕获 SynchronizationContext，供配方执行后台线程把 PS 调用路由回主线程。
            var psCtx = SynchronizationContext.Current ?? new SynchronizationContext();
            PsContext.CaptureFromMainThread();
            PsContext.Current = new PsContext(psCtx);

            // 独立窗口已打开 → 前置激活，不重复创建。
            if (_form != null && !_form.IsDisposed)
            {
                if (_form.WindowState == FormWindowState.Minimized)
                    _form.WindowState = FormWindowState.Normal;
                _form.BringToFront();
                _form.Activate();
                _form.Focus();
                return;
            }

            // Viewer 已在目标机器注册时交给 PS 创建/激活，支持拖拽停靠和自动隐藏。
            var manager = TxApplication.ViewersManager;
            if (manager.IsViewer(ToolsHubDockViewer.RegisteredName))
            {
                if (!manager.IsNonOpenWithViewer(ToolsHubDockViewer.RegisteredName))
                    throw new InvalidOperationException("ToolsHubDockViewer 必须注册为单实例 Viewer。");
                var viewer = manager.ShowViewer(ToolsHubDockViewer.RegisteredName);
                var dockViewer = viewer.GetViewerControl() as ToolsHubDockViewer;
                if (dockViewer == null)
                    throw new InvalidOperationException("ToolsHubDockViewer 的注册类应为 TxTools.ToolsHub.UI.ToolsHubDockViewer。");
                dockViewer.EnsureContent();
                dockViewer.Focus();
                return;
            }

            var content = CreateViewerContent();
            if (content == null) return;
            try
            {
                _form = new ToolsHubForm(content);
                _form.Name = _form.GetType().FullName;
                _form.FormClosed += (s, e) => { _form = null; };
                IWin32Window owner = TryGetPsMainWindow();
                if (owner != null) _form.Show(owner);
                else _form.Show();
            }
            catch
            {
                _form?.Dispose();
                _form = null;
                content.Dispose();
                throw;
            }
            try { TxApplication.StatusBarMessage = "小工具集合已启动（独立窗口；当前环境未注册停靠 Viewer）"; } catch { }
        }

        /// <summary>供命令入口和 PS 恢复布局时的 Viewer.Initialize 共用。仅在 PS UI 线程调用。</summary>
        internal static ToolsHubControl CreateViewerContent()
        {
            if (_content != null && !_content.IsDisposed) return null;
            PsContext.CaptureFromMainThread();
            var content = new ToolsHubControl();
            _content = content;
            content.Disposed += (s, e) =>
            {
                if (ReferenceEquals(_content, content)) _content = null;
            };
            return content;
        }

        /// <summary>供桌宠、快捷配方等入口直接打开小工具集合。</summary>
        public static void Open()
        {
            new ToolsHubCommand().Execute(null);
        }

        private static IWin32Window TryGetPsMainWindow()
        {
            // 反射容忍 SDK 版本差异（与 Agent 入口一致）。
            try
            {
                var t = typeof(TxApplication);
                var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;

                var mainForm = t.GetProperty("MainForm", flags);
                if (mainForm != null)
                {
                    var w = mainForm.GetValue(null, null) as IWin32Window;
                    if (w != null) return w;
                }

                var handleProp = t.GetProperty("MainScreenHandle", flags);
                if (handleProp != null)
                {
                    var v = handleProp.GetValue(null, null);
                    if (v is IntPtr) return new Win32Window((IntPtr)v);
                }
            }
            catch { }
            return null;
        }

        private sealed class Win32Window : IWin32Window
        {
            public Win32Window(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; private set; }
        }
    }
}
