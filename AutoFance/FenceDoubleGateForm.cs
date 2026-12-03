using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed class FenceDoubleGateForm : PickAwareTxForm
    {
        private static readonly Size DesignSize = new Size(545, 355);
        private readonly TxObjGridCtrl _pieces;
        private readonly NumericUpDown _width;
        private readonly CheckBox _red;
        private readonly Button _convert;
        private readonly Label _status;
        private readonly TxDocument _document;
        private readonly long _generation = SceneUndoScope.DocumentGeneration;
        private readonly Action<string> _log;
        private readonly Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> _track;
        private readonly TxObjectList _seed;
        private bool _scaled, _queued, _converting;

        internal FencePanelEdit Result { get; private set; }

        internal FenceDoubleGateForm(TxDocument document, TxObjectList seed, Action<string> log,
            Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> track)
        {
            _document = document;
            _seed = seed;
            _log = log;
            _track = track;
            FormUiKit.InitStandardForm(this, "多选网片转双开门", DesignSize, DesignSize);
            ShowInTaskbar = false;
            SemiModal = false;
            var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(9),
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
            layout.Controls.Add(new Label { Text = "在当前工程的视口或树中，选取同一排连续的网片边框、薄板或组。", AutoSize = true });
            _pieces = new TxObjGridCtrl { Font = FormUiKit.BaseFont, Height = 167, MinimumSize = new Size(0, 167),
                ListenToPick = true, PickLevel = TxPickLevel.Entity, EnableMultipleSelection = true, EnableRecurringObjects = false,
                AccessibleName = "待转换的围栏网片" };
            _pieces.SetValidator(new FenceEditForm.PieceValidator(null, true));
            _pieces.ObjectInserted += (s, e) => QueuePreview();
            _pieces.RowDeleted += (s, e) => QueuePreview();
            _pieces.DataChanged += (s, e) => QueuePreview();
            PickFocus.Wire(_pieces);
            layout.Controls.Add(_pieces);

            var options = new FlowLayoutPanel { AutoSize = true };
            options.Controls.Add(new Label { Text = "门净宽（mm）", AutoSize = true, Margin = new Padding(3, 6, 3, 0) });
            _width = WidthInput();
            options.Controls.Add(_width);
            _red = new CheckBox { Text = "门框和门扇标红", AutoSize = true, Checked = true, Margin = new Padding(9, 4, 3, 0) };
            options.Controls.Add(_red);
            layout.Controls.Add(options);
            _status = new Label { Height = 42, Text = "至少选取两片普通网片。" };
            layout.Controls.Add(_status);
            _convert = new Button { Text = "转换为双开门", AutoSize = true, Enabled = false };
            _convert.Click += (s, e) => Convert();
            layout.Controls.Add(_convert);
            Controls.Add(layout);

            void FitPicker()
            {
                double scale = Math.Max(1, DeviceDpi / 96.0);
                int height = (int)Math.Ceiling(32 * scale + 5 * Math.Max(27 * scale, _pieces.Font.Height + 10 * scale));
                _pieces.MinimumSize = new Size(0, height);
                _pieces.Height = height;
                _pieces.Width = _status.Width = Math.Max(200, layout.ClientSize.Width - layout.Padding.Horizontal - 30);
            }
            layout.SizeChanged += (s, e) => FitPicker();
            DpiChanged += (s, e) => FitPicker();
            Shown += (s, e) => { FitPicker(); PickFocus.Activate(_pieces); };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, DesignSize);
            if (_seed != null) _pieces.Objects = _seed;
            QueuePreview();
        }

        internal static NumericUpDown WidthInput() => new NumericUpDown
            { Width = 102, Minimum = 0, Maximum = 10000000, DecimalPlaces = 2, Increment = 10 };

        private void QueuePreview()
        {
            if (_queued || !IsHandleCreated || IsDisposed) return;
            _queued = true;
            BeginInvoke((MethodInvoker)(() =>
            {
                _queued = false;
                if (IsDisposed) return;
                _width.Enabled = _red.Enabled = _convert.Enabled = false;
                try
                {
                    var plan = ReadPlan();
                    _width.Value = Math.Min(_width.Maximum, (decimal)Math.Round(plan.MaxClearWidth, 2));
                    _width.Enabled = _red.Enabled = _convert.Enabled = true;
                    _status.Text = $"{plan.PanelCount} 片连续网片 · 全跨净宽 {plan.MaxClearWidth:F2} mm · 最小门净宽 {plan.MinClearWidth:F2} mm。\n较窄的门会居中，并在两侧生成补片。";
                }
                catch (Exception ex) { _status.Text = ex.Message; }
            }));
        }

        private FenceDoubleGate ReadPlan()
        {
            EnsureDocument();
            var items = Enumerable.Range(0, _pieces.Count).Select(_pieces.GetObject).Where(item => item != null);
            return new FenceDoubleGate(items, _log);
        }

        private void EnsureDocument()
        {
            if (!Equals(_document, TxApplication.ActiveDocument) || _generation != SceneUndoScope.DocumentGeneration)
                throw new InvalidOperationException("工程已切换，请在当前工程重新打开编辑窗口。");
        }

        private void Convert()
        {
            if (_converting) return;
            _converting = true;
            _convert.Enabled = false;
            try
            {
                var plan = ReadPlan();
                var track = _track?.Invoke(plan.ReplacedObjects);
                FencePanelEdit gate;
                List<ITxObject> created;
                using (var undo = SceneUndoScope.Begin(_document, "转换双开门"))
                {
                    undo.EnsureDocument();
                    gate = plan.Convert((double)_width.Value, _red.Checked, _log, out created);
                }
                Result = gate;
                try { track?.Invoke(created); TxApplication.RefreshDisplay(); }
                catch (Exception ex) { _log?.Invoke("[双开门] 场景已转换，刷新编辑状态失败：" + ex.Message); }
            }
            catch (Exception ex)
            {
                _status.Text = ex.Message;
                _log?.Invoke("[双开门] ERR " + ex);
            }
            finally
            {
                _converting = false;
                if (Result != null) Close();
                else _convert.Enabled = true;
            }
        }
    }
}
