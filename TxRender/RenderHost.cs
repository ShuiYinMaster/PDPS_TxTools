using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.TxRender
{
    internal sealed class ResourcePicker : PickAwareTxForm
    {
        private readonly Size design = new Size(460, 370);
        private readonly TxDocument document = TxApplication.ActiveDocument;
        private readonly long generation = SceneUndoScope.DocumentGeneration;
        private readonly TxObjGridCtrl grid = new TxObjGridCtrl
        {
            Dock = DockStyle.Fill, Font = FormUiKit.BaseFont, ListenToPick = true,
            EnableMultipleSelection = true, EnableRecurringObjects = false
        };
        private bool scaled;

        internal ResourcePicker(Action<List<ITxObject>> read)
        {
            SemiModal = false;
            FormUiKit.InitStandardForm(this, "TxRender · 资源输入", design, new Size(410, 350), sizable: true);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var hint = new Label { AutoSize = true, Font = FormUiKit.BaseFont,
                Text = "在当前 PS 工程中选取资源或复合资源，再点「读取模型」。\n场景已有资源时新选取的资源追加到当前输入，已包含的资源不重复加载。\n复合资源自动识别机器人、工具和设备，按子资源检查。" };
            layout.Controls.Add(hint, 0, 0);
            layout.Controls.Add(grid, 0, 1);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            var confirm = FormUiKit.MkBtn("读取模型", FormUiKit.Theme.BtnPrimary, 108, 30);
            var clear = FormUiKit.MkBtn("清空", FormUiKit.Theme.BtnSecondary, 72, 30);
            actions.Controls.Add(confirm);
            actions.Controls.Add(clear);
            layout.Controls.Add(actions, 0, 2);
            Controls.Add(layout);
            PickFocus.Wire(grid, confirm);
            clear.Click += (s,e) => { grid.Objects = new TxObjectList(); PickFocus.Activate(grid); };
            confirm.Click += (s,e) =>
            {
                try
                {
                    if (generation != SceneUndoScope.DocumentGeneration || !Equals(document, TxApplication.ActiveDocument))
                        throw new InvalidOperationException("工程已切换，请重新打开资源输入。");
                    var selected = new List<ITxObject>();
                    for (int i = 0; i < grid.Count; i++)
                        if (grid.GetObject(i) is ITxObject item) selected.Add(item);
                    read(selected);
                    Close();
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "TxRender"); }
            };
            Shown += (s,e) =>
            {
                grid.Objects = TxApplication.ActiveSelection.GetItems() ?? new TxObjectList();
                PickFocus.Activate(grid);
            };
            DpiChanged += (s,e) => FitGrid();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref scaled, design);
            FitGrid();
        }

        private void FitGrid()
        {
            double scale = Math.Max(1, DeviceDpi / 96.0);
            int height = (int)Math.Ceiling(32 * scale + 5 * Math.Max(27 * scale, grid.Font.Height + 10 * scale));
            grid.MinimumSize = new Size(0, height);
            MinimumSize = new Size((int)(410 * scale), height + (int)(180 * scale));
        }
    }

    internal sealed class RenderForm : TxForm
    {
        private readonly Size design = new Size(1180, 760);
        private bool scaled;

        internal RenderForm()
        {
            FormUiKit.InitStandardForm(this, "TxRender  ·  渲染器", design, new Size(720, 500));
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
        public string Description => "TxRender 渲染器：" + TxRenderCommand.Summary;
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
