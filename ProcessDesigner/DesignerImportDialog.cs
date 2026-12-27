using System;
using System.Drawing;
using System.Windows.Forms;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;
using TxTools.Common.TreeWorkflow;

namespace TxTools.ProcessDesigner
{
    internal sealed class DesignerImportDialog : TxForm
    {
        private readonly DesignerImportPackage _package;
        private readonly DesignerImportSession _session;
        private readonly Label _status = WorkflowUi.Label("");
        private readonly Button _open, _check;
        internal DesignerImportDialog(DesignerImportPackage package, string systemRoot = null)
        {
            _package = package;
            _session = new DesignerImportSession(package, systemRoot);
            FormUiKit.InitStandardForm(this, "Process Designer · 导入" + TreeName, new Size(690, 380), new Size(560, 320));
            SemiModal = false;
            var buttons = WorkflowUi.Bar();
            _open = WorkflowUi.Button(buttons, package.Structure == null ? "导入到 " + LibraryName : "导入当前工程", () => Run(Import));
            _check = WorkflowUi.Button(buttons, "核对入库结果", () => Run(CheckImport));
            _check.Enabled = false;
            if (package.Warnings.Count != 0)
                WorkflowUi.Button(buttons, "转换提示", () => MessageBox.Show(this,
                    string.Join(Environment.NewLine, package.Warnings), Text, MessageBoxButtons.OK, MessageBoxIcon.Information));
            string counts = package.Structure == null ? package.Library.RootIds.Count + " 个焊点"
                : (package.Library?.RootIds.Count ?? 0) + " 个原型和 " + package.Structure.ObjectIds.Count + " 个结构节点";
            Controls.Add(WorkflowUi.Stack(
                WorkflowUi.Label("已准备 “" + package.Name + "”，包含 " + counts + "。" +
                    (package.MissingGeometry == 0 ? "" : "其中 " + package.MissingGeometry + " 个实例仅导入结构，可查看转换提示。")),
                WorkflowUi.Label(ImportDestination), buttons, _status));
        }

        private string TreeName => _package.Tree == DesignerTree.Part ? "零件树"
            : _package.Tree == DesignerTree.Resource ? "资源树" : "制造特征树";

        private string LibraryName => DesignerLibraryImport.LibraryName(_package.Tree);

        private string ImportDestination => _package.Tree == DesignerTree.Mfg
            ? "焊点将导入当前工程的 MfgLibrary。"
            : "原型导入 " + LibraryName + "，实例放在当前工程根节点下新建的" +
                (_package.Tree == DesignerTree.Part ? "复合零件中。" : "复合资源中。");

        private void Import()
        {
            _open.Enabled = _check.Enabled = false;
            UseWaitCursor = true;
            try
            {
                _session.Import();
                _status.Text = _session.Summary;
            }
            finally
            {
                UseWaitCursor = false;
                _open.Enabled = !_session.Complete;
                _check.Enabled = _session.SubmissionAttempted;
            }
        }

        private void CheckImport()
        {
            _session.CheckImport();
            _status.Text = _session.Summary;
            _open.Enabled = !_session.Complete;
        }

        private void Run(Action action)
        {
            try { action(); }
            catch (Exception error) { _status.Text = error.GetBaseException().Message; }
        }
    }
}
