using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed class FenceEditForm : PickAwareTxForm
    {
        private static readonly Size DesignSize = new Size(560, 293);
        private readonly TxObjEditBoxCtrl _piece;
        private readonly CheckBox _wholeRow;
        private readonly Button _move, _delete, _gate, _swing, _extend;
        private readonly Button _convert;
        private readonly FlowLayoutPanel _gateOptions;
        private readonly NumericUpDown _gateWidth;
        private readonly CheckBox _redGate;
        private readonly Label _status;
        private readonly Action<TxSolid> _beginFromPost;
        private readonly Action<string> _log;
        private readonly Action<FencePanelEdit> _panelEdited;
        private readonly Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> _trackReplacement;
        private readonly TxDocument _document;
        private readonly long _generation;
        private bool _scaled;
        private int _pickRevision;
        private ITxObject _selectedPiece;
        private TxManipulator _highlight;
        private FencePlacement _placement;
        private FenceDoubleGateForm _doubleForm;
        private readonly Timer _placementTimer = new Timer { Interval = 180 };
        internal bool SceneEdited { get; private set; }

        internal FenceEditForm(Action<TxSolid> beginFromPost, Action<FencePanelEdit> panelEdited,
            Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> trackReplacement, Action<string> log)
        {
            _beginFromPost = beginFromPost;
            _panelEdited = panel => { SceneEdited = true; panelEdited(panel); };
            _trackReplacement = trackReplacement;
            _log = log;
            _document = TxApplication.ActiveDocument;
            _generation = SceneUndoScope.DocumentGeneration;
            FormUiKit.InitStandardForm(this, "编辑围栏", DesignSize, DesignSize);
            ShowInTaskbar = false;
            SemiModal = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(9) };
            Controls.Add(layout);
            Row(layout, new Label { Text = "在视口选择一片围栏的边框、薄板或立柱，也可在树中选择其组。", AutoSize = true });
            _piece = new TxObjEditBoxCtrl { Dock = DockStyle.Top, Height = 27, ListenToPick = true,
                PickLevel = TxPickLevel.Entity, AccessibleName = "围栏网片或立柱" };
            _piece.SetValidator(new PieceValidator(() =>
            {
                if (_extend == null) return;
                _pickRevision++;
                RefreshSelection(null);
                _status.Text = "请选择围栏网片的实体或立柱。整组资源和其它几何不可用于单片操作。";
            }));
            PickFocus.Wire(_piece);
            _piece.Picked += (s, e) => QueueSelection(e.Object);
            Row(layout, _piece);
            _status = new Label { Dock = DockStyle.Top, Height = 36 };
            Row(layout, _status);

            _wholeRow = new CheckBox { Text = "移动整排（沿当前网片的连续直线）", AutoSize = true };
            _wholeRow.CheckedChanged += (s, e) => UpdateMoveLabel();
            Row(layout, _wholeRow);

            var actions = new FlowLayoutPanel { Dock = DockStyle.Top, WrapContents = true, AutoSize = true };
            _move = ActionButton(actions, "移动网片", TogglePlacement);
            _delete = ActionButton(actions, "删除网片", () => Edit("删除围栏网片", panel => panel.Delete(), true));
            _gate = ActionButton(actions, "转为安全门", () => Edit("网片转为安全门", panel => panel.MakeGate(_log)));
            _swing = ActionButton(actions, "打开门", () => Edit("切换安全门开合", panel => panel.ToggleGate(_log)));
            _extend = ActionButton(actions, "从立柱续画", Extend);
            _convert = ActionButton(actions, "多选转双开门", OpenDoubleGateForm);
            ActionButton(actions, "完成编辑", Close);
            Row(layout, actions);

            _gateOptions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
            _gateOptions.Controls.Add(new Label { Text = "门净宽（mm）", AutoSize = true, Margin = new Padding(3, 6, 3, 0) });
            _gateWidth = FenceDoubleGateForm.WidthInput();
            _gateOptions.Controls.Add(_gateWidth);
            ActionButton(_gateOptions, "应用门宽", () => Edit("调整双开门净宽",
                panel => FencePlacement.ResizeGate(_document, panel, (double)_gateWidth.Value, _log)));
            _redGate = new CheckBox { Text = "门框和门扇标红", AutoSize = true, Margin = new Padding(9, 4, 3, 0) };
            _redGate.Click += (s, e) => Edit("更新双开门颜色", panel => FenceDoubleGate.SetRed(panel, _redGate.Checked, _log));
            _gateOptions.Controls.Add(_redGate);
            Row(layout, _gateOptions);
            _placementTimer.Tick += (s, e) =>
            {
                if (_placement != null && (!_placement.IsVisible || _generation != SceneUndoScope.DocumentGeneration ||
                    !Equals(_document, TxApplication.ActiveDocument))) StopPlacement();
            };
            RefreshSelection(null);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, DesignSize);
            var selection = TxApplication.ActiveSelection.GetItems();
            if (selection != null && selection.Count == 1 && FencePanelEdit.IsCandidate(selection[0]))
            {
                _piece.Object = selection[0];
                QueueSelection(selection[0]);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_doubleForm != null)
                {
                    var child = _doubleForm;
                    _doubleForm = null;
                    child.Close();
                }
                StopPlacement(false);
                _placementTimer.Dispose();
                ClearHighlight();
            }
            base.Dispose(disposing);
        }

        private void ClearHighlight()
        {
            if (_highlight == null) return;
            try { if (_highlight.IsValid()) _highlight.Delete(); }
            catch (Exception ex) { _log?.Invoke("[围栏编辑] WARN 清理选片轮廓失败：" + ex.Message); }
            finally { _highlight = null; }
        }

        private static void Row(TableLayoutPanel layout, Control control)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control, 0, layout.RowCount++);
        }

        private static Button ActionButton(FlowLayoutPanel actions, string title, Action action)
        {
            var button = new Button { Text = title, AutoSize = true };
            button.Click += (s, e) => action();
            actions.Controls.Add(button);
            return button;
        }

        private void EnsureDocument()
        {
            if (_document == null || !Equals(_document, TxApplication.ActiveDocument) || _generation != SceneUndoScope.DocumentGeneration)
                throw new InvalidOperationException("工程已切换，请关闭编辑窗后重新打开。");
        }

        private void QueueSelection(ITxObject picked)
        {
            if (IsDisposed || !IsHandleCreated) return;
            int revision = ++_pickRevision;
            SetActions(false);
            // Ui 的 Picked 回调发生在原生选择框提交对象之前。稍后从控件读取稳定对象。
            BeginInvoke((MethodInvoker)(() =>
            {
                if (IsDisposed || revision != _pickRevision) return;
                try { RefreshSelection(_piece.Object ?? picked); }
                catch (Exception ex) { SelectionFailed(picked, ex); }
            }));
        }

        private void SetActions(bool panel)
        {
            _move.Enabled = _delete.Enabled = _wholeRow.Enabled = panel;
            _gate.Enabled = _swing.Enabled = _extend.Enabled = false;
            _gateOptions.Visible = false;
            _convert.Enabled = _placement == null && _doubleForm == null;
            UpdateMoveLabel();
        }

        private void RefreshSelection(ITxObject selected)
        {
            if (_extend == null) return;
            ClearHighlight();
            _selectedPiece = null;
            if (selected == null)
            {
                SetActions(false);
                _status.Text = "选一片网片、一个门或一根立柱，或打开「多选转双开门」。";
                return;
            }
            try
            {
                EnsureDocument();
                if (FencePanelEdit.TryPost(selected, out TxSolid post, out _))
                {
                    _selectedPiece = selected;
                    SetActions(false);
                    _extend.Enabled = true;
                    _status.Text = "已选立柱 " + post.Name + "，可从其中心开始续画。";
                    return;
                }
                FencePanelEdit panel = FencePanelEdit.Resolve(selected);
                _selectedPiece = selected;
                TxVector center = panel.Center;
                string name = panel.IsDoubleGate ? "双开门" : panel.Data.IsGate ? "安全门" : "网片";
                string open = panel.Data.IsGate ? (panel.Data.IsOpen ? " · 已打开" : " · 已关闭") : string.Empty;
                double width = FencePanelEdit.Length(panel.Hinge, panel.Latch) - 2 * panel.Data.JambWidth;
                _status.Text = $"{name}{open} · {(panel.IsDoubleGate ? "净宽 " : "")}{width:F2} × {panel.Data.Height:F0} mm\n" +
                    $"底边中心  X {center.X:F1}   Y {center.Y:F1}   Z {center.Z:F1} mm";
                SetActions(true);
                _gate.Enabled = !panel.Data.IsGate;
                _swing.Enabled = panel.Data.IsGate;
                _swing.Text = panel.Data.IsOpen ? "关闭门" : "打开门";
                if (panel.IsDoubleGate)
                {
                    _wholeRow.Checked = _wholeRow.Enabled = false;
                    _gateWidth.Value = Math.Max(_gateWidth.Minimum, Math.Min(_gateWidth.Maximum, (decimal)Math.Round(width, 2)));
                    _redGate.Checked = panel.Data.MarkRed;
                    _gateOptions.Visible = true;
                }
                UpdateMoveLabel();
                try { _highlight = panel.Highlight(_document.PhysicalRoot); }
                catch (Exception ex) { _log?.Invoke("[围栏编辑] WARN 选片轮廓不可用：" + ex.Message); }
            }
            catch (Exception ex) { SelectionFailed(selected, ex); }
        }

        private void UpdateMoveLabel()
        {
            if (_move != null) _move.Text = _placement != null ? "结束移动" : _gateOptions?.Visible == true ? "左右移动门" : _wholeRow.Checked ? "移动整排" : "移动网片";
        }

        private void TogglePlacement()
        {
            if (_placement != null) { StopPlacement(); return; }
            try
            {
                EnsureDocument();
                FencePanelEdit panel = FencePanelEdit.Resolve(_selectedPiece);
                _pickRevision++;
                ClearHighlight();
                PickFocus.SetSuspended(_piece, true);
                _piece.Enabled = false;
                _placement = new FencePlacement(_document, panel, _wholeRow.Checked, message => _status.Text = message, _panelEdited, _log);
                SetActions(false);
                _placement.Show();
                UpdateMoveLabel();
                _move.Enabled = true;
                _placementTimer.Start();
            }
            catch (Exception ex)
            {
                StopPlacement();
                _status.Text = "启动原生移动失败。" + ex.Message;
                _log?.Invoke("[围栏移动] ERR " + ex);
            }
        }

        private void StopPlacement(bool restoreControls = true)
        {
            var placement = _placement;
            _placement = null;
            _placementTimer.Stop();
            try { placement?.Dispose(); }
            catch (Exception ex) { _log?.Invoke("[围栏移动] WARN 无法关闭操纵器：" + ex.Message); }
            if (!restoreControls) return;
            PickFocus.SetSuspended(_piece, false);
            _piece.Enabled = true;
            RefreshSelection(_selectedPiece);
        }

        private void OpenDoubleGateForm()
        {
            try
            {
                EnsureDocument();
                if (_doubleForm != null || _placement != null) return;
                var seed = new TxObjectList();
                foreach (ITxObject item in TxApplication.ActiveSelection.GetItems() ?? new TxObjectList())
                    if (FencePanelEdit.IsPanelCandidate(item)) seed.Add(item);
                var popup = new FenceDoubleGateForm(_document, seed, _log, _trackReplacement);
                _doubleForm = popup;
                _pickRevision++;
                ClearHighlight();
                PickFocus.SetSuspended(_piece, true);
                _piece.Enabled = false;
                SetActions(false);
                popup.FormClosed += (s, e) =>
                {
                    if (_doubleForm == null) return;
                    _doubleForm = null;
                    PickFocus.SetSuspended(_piece, false);
                    _piece.Enabled = true;
                    if (popup.Result != null)
                    {
                        _panelEdited(popup.Result);
                        _piece.Object = popup.Result.Solids[0];
                        RefreshSelection(_piece.Object);
                    }
                    else RefreshSelection(_selectedPiece);
                };
                popup.Show(this);
            }
            catch (Exception ex)
            {
                var popup = _doubleForm;
                _doubleForm = null;
                popup?.Dispose();
                PickFocus.SetSuspended(_piece, false);
                _piece.Enabled = true;
                RefreshSelection(_selectedPiece);
                _status.Text = ex.Message;
                _log?.Invoke("[双开门] ERR " + ex);
            }
        }

        private void SelectionFailed(ITxObject selected, Exception ex)
        {
            _selectedPiece = null;
            SetActions(false);
            _status.Text = ex is NullReferenceException ? "PS 暂时无法读取该网片。请试选它的边框或资源树中的 Panel 组，详情见日志。" : ex.Message;
            _log?.Invoke($"[围栏编辑] ERR 识别 {selected?.GetType().Name ?? "选择"}：{ex}");
        }

        private void Edit(string title, Action<FencePanelEdit> operation, bool removed = false)
        {
            try
            {
                EnsureDocument();
                FencePanelEdit panel = FencePanelEdit.Resolve(_selectedPiece);
                ClearHighlight();
                using (var undo = SceneUndoScope.Begin(_document, title))
                {
                    undo.EnsureDocument();
                    panel.Owner.SetModelingScope();
                    operation(panel);
                }
                TxApplication.RefreshDisplay();
                if (removed) _piece.Object = null;
                _panelEdited(removed ? null : panel);
                RefreshSelection(removed ? null : _selectedPiece);
                _status.Text += "  " + title + "已完成，可在 PS 中撤销。";
            }
            catch (Exception ex)
            {
                RefreshSelection(_selectedPiece);
                _status.Text = title + "失败。" + ex.Message;
                _log?.Invoke("[围栏编辑] ERR " + _status.Text);
            }
        }

        private void Extend()
        {
            try
            {
                EnsureDocument();
                if (!FencePanelEdit.TryPost(_selectedPiece, out TxSolid post, out _)) return;
                _beginFromPost(post);
                Close();
            }
            catch (Exception ex) { _status.Text = ex.Message; }
        }

        internal sealed class PieceValidator : ITxValidator
        {
            private readonly Action _invalid;
            private readonly bool _panelsOnly;
            public PieceValidator(Action invalid, bool panelsOnly = false) { _invalid = invalid; _panelsOnly = panelsOnly; }

            private bool Matches(ITxObject item) => _panelsOnly ? FencePanelEdit.IsPanelCandidate(item) : FencePanelEdit.IsCandidate(item);

            public bool IsValidObject(ITxObject obj, out string errorMessage)
            {
                errorMessage = "请选择围栏网片、边框或立柱。";
                if (obj == null || Matches(obj)) return true;
                _invalid?.Invoke();
                return false;
            }
            public bool IsValidText(string text, out string errorMessage)
            {
                errorMessage = "该名称没有唯一匹配的围栏对象，请从场景拾取。";
                return string.IsNullOrWhiteSpace(text) || GetObject(text) != null;
            }
            public ITxObject GetObject(string text)
            {
                if (string.IsNullOrWhiteSpace(text)) return null;
                var matches = TxApplication.ActiveDocument?.GetObjectsByName(text);
                if (matches == null) return null;
                ITxObject result = null;
                foreach (ITxObject obj in matches)
                {
                    if (!Matches(obj)) continue;
                    if (result != null) return null;
                    result = obj;
                }
                return result;
            }
            public string GetText(ITxObject obj) => obj?.Name ?? string.Empty;
        }
    }
}
