using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;
using TxTools.ExportByColor;
using TxTools.OpenResourceFolder;

namespace TxTools.ResourceLibrary
{
    internal sealed class CaptureForm : PickAwareTxForm
    {
        private static readonly Size Design = new Size(550, 265);
        private readonly TxDocument _document = TxApplication.ActiveDocument;
        private readonly long _generation = SceneUndoScope.DocumentGeneration;
        private readonly TxObjEditBoxCtrl _pick = new TxObjEditBoxCtrl { Dock = DockStyle.Top, ListenToPick = true };
        private bool _scaled;
        internal bool Saved { get; private set; }

        internal CaptureForm(string destination)
        {
            FormUiKit.InitStandardForm(this, "资源入库 · 保存独立 JT", Design, new Size(480, 250), sizable: true);
            SemiModal = false;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 1, RowCount = 4 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label { AutoSize = true, Text = $"在「{_document.CurrentStudy.Name}」中选取一个已保存的设备或组件。" });
            layout.Controls.Add(_pick);
            PickFocus.Wire(_pick);
            var info = new Label { Dock = DockStyle.Fill, AutoEllipsis = true,
                Text = "仅复制磁盘中的主 JT，不含工程原型、外部依赖和未保存的修改。\n个人资源库：" + destination };
            layout.Controls.Add(info);
            var save = FormUiKit.MkFuncButton("保存到个人库", FormUiKit.Theme.BtnPrimary);
            save.Anchor = AnchorStyles.Right;
            save.Click += async (sender, args) =>
            {
                try
                {
                    if (_generation != SceneUndoScope.DocumentGeneration || !Equals(_document, TxApplication.ActiveDocument))
                        throw new InvalidOperationException("工程已切换，请重新打开入库窗口。");
                    var obj = _pick.Object as ITxObject;
                    if (obj == null || !obj.IsValid()) throw new InvalidOperationException("请先在当前工程拾取一个有效组件。");
                    string path = OpenResourceFolderCmd.TryResolveStoragePath(obj);
                    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) throw new IOException("找不到组件的已保存库文件。");
                    var source = JtDirectBridge.ResolveFile(path);
                    var target = Path.Combine(destination, Path.GetFileName(source));
                    save.Enabled = false;
                    await Task.Run(() => File.Copy(source, target, false));
                    if (IsDisposed) return;
                    Saved = true;
                    Close();
                }
                catch (Exception ex)
                {
                    if (IsDisposed) return;
                    info.Text = ex.GetBaseException().Message;
                    save.Enabled = true;
                }
            };
            layout.Controls.Add(save);
            FormClosing += (s, e) => { if (!Saved && !save.Enabled && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
            Controls.Add(layout);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, Design);
        }
    }
}
