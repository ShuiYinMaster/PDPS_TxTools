using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed class FenceSettingsForm : PickAwareTxForm
    {
        private static readonly Size DesignSize = new Size(652, 484);
        private readonly FencePreferences _draft;
        private readonly List<Action> _readControls = new List<Action>();
        private readonly HashSet<NumericUpDown> _invalidNumbers = new HashSet<NumericUpDown>();
        private readonly Panel _settingsScroll;
        private readonly Action<FencePreferences> _preview;
        private readonly Timer _previewTimer = new Timer { Interval = 120 };
        private bool _previewDirty = true;
        private bool _scaled;

        internal FenceSettingsForm(FencePreferences settings, Action<FencePreferences> preview)
        {
            _draft = settings.Copy();
            _preview = preview;
            FormUiKit.InitStandardForm(this, "围栏参数设置", DesignSize, new Size(620, 415));
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new Padding(8) };
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            _settingsScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            var columns = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1 };
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            var left = SettingsColumn();
            var right = SettingsColumn();
            columns.Controls.Add(left, 0, 0);
            columns.Controls.Add(right, 1, 0);
            _settingsScroll.Controls.Add(columns);
            root.Controls.Add(_settingsScroll, 0, 0);

            FenceParameters p = _draft.Parameters;
            TableLayoutPanel mesh = Section(left, "网片");
            Number(mesh, "标称宽度 (mm)", p.MeshNominalWidth, 200, 6000, value => p.MeshNominalWidth = value);
            Number(mesh, "高度 (mm)", p.MeshHeight, 500, 4000, value => p.MeshHeight = value);
            Number(mesh, "薄板厚度 (mm)", p.MeshThickness, 1, 20, value => p.MeshThickness = value, 1);
            Number(mesh, "外框截面 (mm)", p.MeshFrameWidth, 10, 200, value => p.MeshFrameWidth = p.MeshFrameThickness = value);
            Number(mesh, "离地间隙 (mm)", p.GroundClearance, 0, 1000, value => p.GroundClearance = value);
            ColorField(mesh, "薄板颜色", p.MeshColor, value => p.MeshColor = value);
            ColorField(mesh, "外框颜色", p.FrameColor, value => p.FrameColor = value);

            TableLayoutPanel rules = Section(left, "生成规则");
            Check(rules, "拐角共享立柱", p.ShareCornerPost, value => p.ShareCornerPost = value);
            Number(rules, "末片最小宽度 (mm)", p.MinLastPanelWidth, 0, 5000, value => p.MinLastPanelWidth = value);
            Check(rules, "基线忽略 Z（贴世界地面）", p.IgnoreSegmentZ, value => p.IgnoreSegmentZ = value);
            Check(rules, "基线强制正交", p.ForceAxisAligned, value => p.ForceAxisAligned = value);
            Check(rules, "基线生成到当前建模资源", p.CreateUnderActiveModeling, value => p.CreateUnderActiveModeling = value);

            TableLayoutPanel drawing = Section(left, "交互绘制");
            var elevation = Number(drawing, "新围栏世界 Z (mm)", _draft.DrawingGroundZ, -10000000, 10000000,
                value => _draft.DrawingGroundZ = value, 2);
            var frame = new TxFrameEditBoxCtrl
            {
                Dock = DockStyle.Fill, Height = 27, Font = FormUiKit.BaseFont, ListenToPick = true,
                EnableRelativeToWorkingFrameCoordinates = false, AccessibleName = "拾取参考坐标系读取世界 Z"
            };
            PickFocus.Wire(frame);
            frame.ValidFrameSet += (s, e) =>
            {
                double z = e.Location?.Translation?.Z ?? double.NaN;
                if (FenceDesign.IsFinite(z) && z >= (double)elevation.Minimum && z <= (double)elevation.Maximum)
                    elevation.Value = (decimal)Math.Round(z, elevation.DecimalPlaces);
            };
            AddField(drawing, "从参考坐标系读取 Z", frame);

            TableLayoutPanel posts = Section(right, "立柱与底板");
            Number(posts, "立柱截面 (mm)", p.PostWidth, 20, 300, value => p.PostWidth = p.PostThickness = value);
            Number(posts, "立柱与网片间隙 (mm)", p.PostGap, 0, 200, value => p.PostGap = value);
            Number(posts, "立柱顶上边距 (mm)", p.PostTopMargin, 0, 500, value => p.PostTopMargin = value);
            ColorField(posts, "立柱颜色", p.PostColor, value => p.PostColor = value);
            var baseplate = Check(posts, "启用底板", p.BaseplateMode == BaseplateMode.WithBaseplate,
                value => p.BaseplateMode = value ? BaseplateMode.WithBaseplate : BaseplateMode.None);
            var baseplateWidth = Number(posts, "底板宽 (mm)", p.BaseplateWidth, 50, 500, value => p.BaseplateWidth = value);
            var baseplateLength = Number(posts, "底板长 (mm)", p.BaseplateLength, 50, 500, value => p.BaseplateLength = value);
            var baseplateThickness = Number(posts, "底板厚 (mm)", p.BaseplateThickness, 2, 50, value => p.BaseplateThickness = value, 1);
            var baseplateColor = ColorField(posts, "底板颜色", p.BaseplateColor, value => p.BaseplateColor = value);
            Action syncBaseplate = () => baseplateWidth.Enabled = baseplateLength.Enabled = baseplateThickness.Enabled = baseplateColor.Enabled = baseplate.Checked;
            baseplate.CheckedChanged += (s, e) => syncBaseplate();
            syncBaseplate();

            TableLayoutPanel dxf = Section(right, "DXF 选项");
            var layers = new TextBox { Text = _draft.DxfLayers ?? string.Empty, Dock = DockStyle.Fill, AccessibleName = "图层过滤" };
            AddField(dxf, "图层过滤（逗号分隔）", layers);
            _readControls.Add(() => _draft.DxfLayers = layers.Text.Trim());
            layers.TextChanged += (s, e) =>
            {
                _draft.DxfLayers = layers.Text.Trim();
                _previewDirty = true;
            };
            Number(dxf, "孤立短线阈值 (mm)", _draft.DxfIsolatedThreshold, 0, 10000, value => _draft.DxfIsolatedThreshold = value);
            Check(dxf, "生成时平移到原点", _draft.DxfToOrigin, value => _draft.DxfToOrigin = value);

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
            var save = FormUiKit.MkFuncButton("保存", FormUiKit.Theme.BtnPrimary);
            var cancel = FormUiKit.MkFuncButton("取消", FormUiKit.Theme.BtnSecondary);
            cancel.DialogResult = DialogResult.Cancel;
            actions.Controls.Add(save);
            actions.Controls.Add(cancel);
            root.Controls.Add(actions, 0, 1);
            AcceptButton = save;
            CancelButton = cancel;
            save.Click += SaveSettings;
            _previewTimer.Tick += (s, e) =>
            {
                if (!_previewDirty) return;
                _previewDirty = false;
                _preview(_invalidNumbers.Count == 0 ? _draft : null);
            };
        }

        internal FencePreferences SavedSettings { get; private set; }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, DesignSize);
            _settingsScroll.AutoScroll = true;
            _previewTimer.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _previewTimer.Dispose();
            base.Dispose(disposing);
        }

        private void SaveSettings(object sender, EventArgs e)
        {
            foreach (Action read in _readControls) read();
            try
            {
                _draft.Save(FencePreferences.SettingsPath);
                SavedSettings = _draft;
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法保存围栏参数。" + Environment.NewLine + ex.Message, Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static TableLayoutPanel SettingsColumn() => new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty
        };

        private static TableLayoutPanel Section(TableLayoutPanel column, string title)
        {
            var group = new GroupBox { Text = title, AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(6, 5, 6, 6) };
            var table = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2 };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 63));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 37));
            group.Controls.Add(table);
            column.Controls.Add(group, 0, column.RowCount++);
            return table;
        }

        private static void AddField(TableLayoutPanel table, string label, Control field)
        {
            int row = table.RowCount++;
            field.Margin = new Padding(3, 2, 3, 2);
            table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 4, 0) }, 0, row);
            table.Controls.Add(field, 1, row);
        }

        private NumericUpDown Number(TableLayoutPanel table, string label, double value, decimal min, decimal max,
            Action<double> setter, int decimals = 0)
        {
            decimal initial = FenceDesign.IsFinite(value) ? (decimal)Math.Max((double)min, Math.Min((double)max, value)) : min;
            var number = new NumericUpDown
            {
                Minimum = min, Maximum = max, Value = initial, DecimalPlaces = decimals,
                Increment = decimals == 0 ? 1 : 0.5m, Dock = DockStyle.Fill, AccessibleName = label
            };
            AddField(table, label, number);
            _readControls.Add(() => setter((double)number.Value));
            number.TextChanged += (s, e) =>
            {
                _previewDirty = true;
                if (!decimal.TryParse(number.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal target) ||
                    target < number.Minimum || target > number.Maximum)
                {
                    _invalidNumbers.Add(number);
                    return;
                }
                _invalidNumbers.Remove(number);
                setter((double)target);
            };
            return number;
        }

        private CheckBox Check(TableLayoutPanel table, string label, bool value, Action<bool> setter)
        {
            var control = new CheckBox { Text = label, Checked = value, AutoSize = true, Margin = new Padding(3, 2, 3, 2) };
            table.Controls.Add(control, 0, table.RowCount++);
            table.SetColumnSpan(control, 2);
            _readControls.Add(() => setter(control.Checked));
            control.CheckedChanged += (s, e) => { setter(control.Checked); _previewDirty = true; };
            return control;
        }

        private Button ColorField(TableLayoutPanel table, string label, Color value, Action<Color> setter)
        {
            var button = new FormUiKit.FlatColorButton { Dock = DockStyle.Fill, BgColor = value,
                BorderColor = FormUiKit.Theme.BtnBorder, HoverColor = FormUiKit.Theme.BtnHover, AccessibleName = label };
            button.Click += (s, e) =>
            {
                using (var picker = new ColorDialog { Color = button.BgColor, FullOpen = true })
                    if (picker.ShowDialog(this) == DialogResult.OK) button.BgColor = picker.Color;
            };
            AddField(table, label, button);
            _readControls.Add(() => setter(button.BgColor));
            return button;
        }
    }
}
