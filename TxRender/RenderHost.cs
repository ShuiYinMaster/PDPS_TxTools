using System;
using System.Drawing;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.TxRender
{
    internal sealed class RenderForm : TxForm
    {
        private readonly Size design = new Size(1180, 760);
        private bool scaled;

        internal RenderForm()
        {
            FormUiKit.InitStandardForm(this, "TxRender  ·  三维干涉视窗", design, new Size(720, 500));
            SemiModal = false;
            Controls.Add(new RenderPanel());
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref scaled, design);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
        }
    }

    /// <summary>Single-instance PS docking host. The ribbon falls back to RenderForm without registration.</summary>
    public sealed class TxRenderDockViewer : TxViewerUserControl, ITxViewerControl,
        ITxDockingViewerControl, ITxViewerNotifyMessageHandling
    {
        internal const string Id = "TxRenderDockViewer";
        private RenderPanel content;
        public string ViewerName => Id;
        public string Description => "TxRender 三维干涉视窗";
        public ITxViewerMenusCollection Menus => null;
        public bool CanAutoHide => true;
        public event TxViewerControl_MenuDisplayRequestedEventHandler MenuDisplayRequested { add { } remove { } }
        public bool ShoulHandleKeyDownMessage() => ContainsFocus;
        public TxRenderDockViewer() { Size = new Size(940, 700); }
        public void AfterSlide(bool slideOut) { }

        public void Initialize()
        {
            if (IsDisposed || Disposing || (content != null && !content.IsDisposed)) return;
            content = new RenderPanel();
            Controls.Add(content);
        }

        public void Uninitialize()
        {
            var old = content;
            content = null;
            old?.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Uninitialize();
            base.Dispose(disposing);
        }
    }
}
