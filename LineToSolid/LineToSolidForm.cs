using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;
using Theme = TxTools.Common.FormUiKit.Theme;

namespace TxTools.LineToSolid
{
    /// <summary>在 PS 视口绘制或拾取基线，按选定截面预览并生成实体。</summary>
    public partial class LineToSolidForm : PickAwareTxForm
    {
        // ── 工具条 ──────────────────────────────────────────────────────
        private TxToolStrip _toolStrip;
        private ToolStripButton _btnRefresh;
        private ToolStripButton _btnToggleLog;

        // ── 左列：基线特征列表 + 共享采样参数 ───────────────────────────
        private TxObjGridCtrl _featureGrid;
        private TabControl _sourceTabs;
        private TabPage _drawingPage;
        private Label _lblSegInfo;
        private NumericUpDown _numSagitta;     // 共享曲线弦高（采样精度）

        // ── 右列：截面参数选项卡 ────────────────────────────────────────
        private TabControl _tabs;
        private TabPage _tabRect;
        private TabPage _tabCyl;
        private FormUiKit.FlatColorButton _btnBuild;
        private FormUiKit.FlatColorButton _btnCleanup;
        private Label _buildStatus;
        private bool _building;
        private SceneCreationBatch _lastBatch;

        // 矩形参数
        private NumericUpDown _numWidth;
        private NumericUpDown _numHeight;
        private NumericUpDown _numRectOffsetX;
        private NumericUpDown _numRectOffsetY;
        private CheckBox _chkRectOnGround;
        private TextBox _txtRectPrefix;

        // 圆柱参数
        private NumericUpDown _numDiameter;
        private NumericUpDown _numPipeCount;
        private NumericUpDown _numPipeSpacing;
        private ComboBox _cmbPipeLayout;
        private NumericUpDown _numCylOffsetX;
        private NumericUpDown _numCylOffsetY;
        private CheckBox _chkCylOnGround;
        private CheckBox _chkRoundCorner;
        private NumericUpDown _numBendRadius;
        private TextBox _txtCylPrefix;

        // ── 日志 ────────────────────────────────────────────────────────
        private Panel _logPanel;
        private RichTextBox _logBox;
        private bool _logCollapsed = true;
        private TableLayoutPanel _bodyLayout;
        private Control _sectionCard;
        private bool _fittingSection;

        // ── 数据 ────────────────────────────────────────────────────────
        private readonly List<GeometryPath> _featurePaths = new List<GeometryPath>();
        private bool _featuresDirty = true;
        private string _featureSummary;

        // ── DPI ─────────────────────────────────────────────────────────
        private static readonly Size _designSize = new Size(792, 500);
        private bool _dpiApplied;

        // =================================================================
        // 构造 + 生命周期
        // =================================================================
        public LineToSolidForm()
        {
            SemiModal = false;
            FormUiKit.InitStandardForm(this, "创建线槽、水管", _designSize, new Size(720, 440));
            this.Padding = new Padding(4);

            BuildToolStrip();
            BuildBody();
            BuildLogPanel();
            _bodyLayout.BringToFront();

            _sourceTabs.SelectedIndexChanged += OnSourceChanged;
            _sceneTimer.Tick += UpdateScene;
            UpdateWorkflowControls();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _dpiApplied, _designSize, FitFeatureGrid);
            FitSectionLayout();
            UpdatePickerAvailability();
            UpdateScene(this, EventArgs.Empty);
            _sceneTimer.Start();
        }

        private void FitFeatureGrid(float scale)
        {
            int height = (int)Math.Ceiling(32 * scale + 5 * Math.Max(27 * scale, _featureGrid.Font.Height + 10 * scale));
            _featureGrid.MinimumSize = new Size(0, height);
        }

        public override void OnInitTxForm()
        {
            base.OnInitTxForm();
            if (_featureGrid == null) return;
            _featureGrid.EnableMultipleSelection = true;
            _featureGrid.EnableRecurringObjects = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopDrawing();
                _sceneTimer.Dispose();
                RemovePreview();
            }
            base.Dispose(disposing);
        }

        // =================================================================
        // UI — 工具条
        // =================================================================
        private void BuildToolStrip()
        {
            _toolStrip = new TxToolStrip
            {
                Dock = DockStyle.Top,
                GripStyle = ToolStripGripStyle.Hidden
            };

            _btnRefresh = new ToolStripButton("刷新段信息");
            _btnRefresh.Click += (s, e) => _featuresDirty = true;

            _btnToggleLog = new ToolStripButton("展开日志");
            _btnToggleLog.Click += (s, e) => ToggleLog();

            _toolStrip.Items.Add(_btnRefresh);
            _toolStrip.Items.Add(_btnToggleLog);
            this.Controls.Add(_toolStrip);
        }

        // =================================================================
        // UI — 主体：左右分栏
        // =================================================================
        private void BuildBody()
        {
            var body = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 2, 0, 2),
                Padding = Padding.Empty
            };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 340F));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            _sourceTabs = new TabControl { Dock = DockStyle.Fill, Font = FormUiKit.BaseFont };
            _drawingPage = new TabPage("交互绘制") { UseVisualStyleBackColor = true };
            var featurePage = new TabPage("拾取曲线") { UseVisualStyleBackColor = true };
            _sourceTabs.TabPages.Add(_drawingPage);
            _sourceTabs.TabPages.Add(featurePage);
            BuildDrawingPage();
            BuildFeaturePage(featurePage);
            body.Controls.Add(_sourceTabs, 0, 0);
            body.Controls.Add(BuildRightColumn(), 1, 0);
            _bodyLayout = body;
            this.Controls.Add(body);
        }

        private void BuildFeaturePage(TabPage page)
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
                Padding = new Padding(8), AutoScroll = true
            };
            PluginUiPolicy.AllowListScrolling(layout);
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _featureGrid = new TxObjGridCtrl
            {
                Dock = DockStyle.Fill, MinimumSize = new Size(0, 167), Font = FormUiKit.BaseFont,
                AccessibleName = "在当前 PS 工程拾取基线曲线"
            };
            FormUiKit.GridPickFocus.Wire(_featureGrid);
            _featureGrid.ObjectInserted += (s, e) => _featuresDirty = true;
            _featureGrid.RowDeleted += (s, e) => _featuresDirty = true;
            layout.Controls.Add(_featureGrid, 0, 0);

            var sampling = MkParamTable();
            _numSagitta = MkNud(0.5m, 0.001m, 100m, 3);
            _numSagitta.ValueChanged += (s, e) => _featuresDirty = true;
            AddRow(sampling, "曲线弦高（mm）", _numSagitta);
            layout.Controls.Add(sampling, 0, 1);

            _lblSegInfo = NewStatusLabel(72);
            layout.Controls.Add(_lblSegInfo, 0, 2);
            page.Controls.Add(layout);
        }

        // ── 右列：截面参数卡（TabControl + 生成按钮）──────────────────
        private Control BuildRightColumn()
        {
            var card = new FormUiKit.ColoredGroupBox
            {
                Text = "截面参数",
                Dock = DockStyle.Fill,
                HeaderColor = Theme.CardTitle,
                ForeColor = Theme.CardTitle,
                Padding = new Padding(8, 18, 8, 8)
            };
            _sectionCard = card;

            _tabs = new TabControl
            {
                Dock = DockStyle.Fill,
                Font = FormUiKit.BaseFont
            };

            _tabRect = new TabPage("矩形截面")
            {
                Padding = new Padding(6),
                UseVisualStyleBackColor = true
            };
            _tabRect.Controls.Add(BuildRectTable());

            _tabCyl = new TabPage("圆柱截面")
            {
                Padding = new Padding(6),
                UseVisualStyleBackColor = true
            };
            _tabCyl.Controls.Add(BuildCylTable());

            _tabs.TabPages.Add(_tabRect);
            _tabs.TabPages.Add(_tabCyl);
            _tabs.SelectedIndexChanged += (s, e) =>
            {
                _previewDirty = true;
                UpdateWorkflowControls();
                FitSectionLayout();
            };

            var footer = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 2, RowCount = 2,
                Padding = new Padding(0, 4, 0, 0)
            };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56F));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44F));
            footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _buildStatus = NewStatusLabel(48);
            footer.Controls.Add(_buildStatus, 0, 0);
            footer.SetColumnSpan(_buildStatus, 2);
            _btnBuild = NewActionButton("生成线槽", OnBuild, primary: true);
            _btnBuild.Dock = DockStyle.Fill;
            footer.Controls.Add(_btnBuild, 0, 1);
            _btnCleanup = NewActionButton("清理上次生成", CleanLastBuild);
            _btnCleanup.Dock = DockStyle.Fill;
            footer.Controls.Add(_btnCleanup, 1, 1);

            card.Controls.Add(_tabs);
            card.Controls.Add(footer);
            return card;
        }

        private void FitSectionLayout()
        {
            if (!_dpiApplied || _fittingSection || _bodyLayout == null || _sectionCard == null
                || _tabs.SelectedTab == null || _tabs.SelectedTab.Controls.Count == 0) return;
            _fittingSection = true;
            try
            {
                PerformLayout();
                var page = _tabs.SelectedTab;
                int parameters = page.Controls[0].GetPreferredSize(new Size(Math.Max(1, page.ClientSize.Width), 0)).Height;
                int frame = _sectionCard.Height - page.ClientSize.Height;
                int outside = Height - _bodyLayout.Height;
                int minimum = (int)Math.Round(330 * FormUiKit.GetLayoutScale(this));
                int target = outside + Math.Max(minimum, parameters + page.Padding.Vertical + frame);
                int maxHeight = Screen.FromControl(this).WorkingArea.Height - 16;
                Height = Math.Min(maxHeight, Math.Max(MinimumSize.Height, target));
            }
            finally { _fittingSection = false; }
        }

        // =================================================================
        // 参数行工厂（TableLayoutPanel：标签列 AutoSize + 内容列 100%）
        // =================================================================
        private static TableLayoutPanel MkParamTable()
        {
            var t = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                Padding = new Padding(0, 4, 0, 0),
                BackColor = Color.Transparent
            };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            return t;
        }

        private static void AddRow(TableLayoutPanel t, string label, Control ctrl)
        {
            int r = t.RowCount;
            t.RowCount = r + 1;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var lbl = new Label
            {
                Text = label,
                AutoSize = true,
                Font = FormUiKit.BaseFont,
                ForeColor = SystemColors.GrayText,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 6, 8, 2)
            };
            ctrl.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            ctrl.Margin = new Padding(0, 2, 0, 2);

            t.Controls.Add(lbl, 0, r);
            t.Controls.Add(ctrl, 1, r);
        }

        /// <summary>整行控件（如 CheckBox），跨两列。</summary>
        private static void AddSpanRow(TableLayoutPanel t, Control ctrl)
        {
            int r = t.RowCount;
            t.RowCount = r + 1;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            ctrl.Anchor = AnchorStyles.Left;
            ctrl.Margin = new Padding(0, 4, 0, 2);
            t.Controls.Add(ctrl, 0, r);
            t.SetColumnSpan(ctrl, 2);
        }

        private NumericUpDown MkNud(decimal val, decimal min, decimal max, int dec)
        {
            var input = new NumericUpDown
            {
                Minimum = min,
                Maximum = max,
                DecimalPlaces = dec,
                Value = val,
                Font = FormUiKit.BaseFont
            };
            input.ValueChanged += (s, e) => _previewDirty = true;
            return input;
        }

        // =================================================================
        // 矩形截面选项卡
        // =================================================================
        private Control BuildRectTable()
        {
            var t = MkParamTable();

            _numWidth = MkNud(50, 0.01m, 100000m, 2);
            AddRow(t, "宽（mm）", _numWidth);

            _numHeight = MkNud(50, 0.01m, 100000m, 2);
            _numHeight.ValueChanged += (s, e) =>
            {
                if (_chkRectOnGround.Checked) _numRectOffsetY.Value = _numHeight.Value / 2m;
            };
            AddRow(t, "高（mm）", _numHeight);

            _numRectOffsetX = MkNud(0, -100000m, 100000m, 2);
            AddRow(t, "局部X偏移", _numRectOffsetX);

            _numRectOffsetY = MkNud(0, -100000m, 100000m, 2);
            AddRow(t, "局部Y偏移", _numRectOffsetY);

            _chkRectOnGround = new CheckBox
            {
                Text = "底面贴地（自动按高/2 设 Y 偏移）",
                AutoSize = true,
                Font = FormUiKit.BaseFont
            };
            _chkRectOnGround.CheckedChanged += (s, e) =>
            {
                if (_chkRectOnGround.Checked) _numRectOffsetY.Value = _numHeight.Value / 2m;
            };
            AddSpanRow(t, _chkRectOnGround);

            _txtRectPrefix = new TextBox { Text = "LTS_Rect", Font = FormUiKit.BaseFont };
            AddRow(t, "Resource 前缀", _txtRectPrefix);

            return t;
        }

        // =================================================================
        // 圆柱截面选项卡
        // =================================================================
        private Control BuildCylTable()
        {
            var t = MkParamTable();

            _numDiameter = MkNud(30, 0.01m, 100000m, 2);
            _numDiameter.ValueChanged += (s, e) =>
            {
                if (_chkCylOnGround.Checked) _numCylOffsetY.Value = _numDiameter.Value / 2m;
            };
            AddRow(t, "直径（mm）", _numDiameter);

            _numPipeCount = MkNud(1, 1m, 1000m, 0);
            _numPipeCount.ValueChanged += (s, e) => UpdateCylEnabledState();
            AddRow(t, "圆柱根数", _numPipeCount);

            _numPipeSpacing = MkNud(50, 0m, 100000m, 2);
            AddRow(t, "圆柱间距（mm）", _numPipeSpacing);

            _cmbPipeLayout = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Font = FormUiKit.BaseFont
            };
            _cmbPipeLayout.Items.Add("对称中线");
            _cmbPipeLayout.Items.Add("起点偏移");
            _cmbPipeLayout.SelectedIndex = 0;
            _cmbPipeLayout.SelectedIndexChanged += (s, e) => _previewDirty = true;
            AddRow(t, "排列方式", _cmbPipeLayout);

            _numCylOffsetX = MkNud(0, -100000m, 100000m, 2);
            AddRow(t, "局部X偏移", _numCylOffsetX);

            _numCylOffsetY = MkNud(0, -100000m, 100000m, 2);
            AddRow(t, "局部Y偏移", _numCylOffsetY);

            _chkCylOnGround = new CheckBox
            {
                Text = "底面贴地（自动按直径/2 设 Y 偏移）",
                AutoSize = true,
                Font = FormUiKit.BaseFont
            };
            _chkCylOnGround.CheckedChanged += (s, e) =>
            {
                if (_chkCylOnGround.Checked) _numCylOffsetY.Value = _numDiameter.Value / 2m;
            };
            AddSpanRow(t, _chkCylOnGround);

            _chkRoundCorner = new CheckBox
            {
                Text = "拐角过渡（单根球体 / 多根圆环）",
                AutoSize = true,
                Font = FormUiKit.BaseFont
            };
            _chkRoundCorner.CheckedChanged += (s, e) =>
            {
                UpdateCylEnabledState();
                _previewDirty = true;
            };
            AddSpanRow(t, _chkRoundCorner);

            _numBendRadius = MkNud(0, 0m, 100000m, 2);
            AddRow(t, "拐弯半径（mm）", _numBendRadius);

            _txtCylPrefix = new TextBox { Text = "LTS_Cyl", Font = FormUiKit.BaseFont };
            AddRow(t, "Resource 前缀", _txtCylPrefix);

            UpdateCylEnabledState();
            return t;
        }

        /// <summary>圆柱选项卡内的状态联动：根数 > 1 才有间距/排列；勾了拐角过渡才有拐弯半径。</summary>
        private void UpdateCylEnabledState()
        {
            bool multi = _numPipeCount != null && _numPipeCount.Value > 1;
            if (_numPipeSpacing != null) _numPipeSpacing.Enabled = multi;
            if (_cmbPipeLayout != null) _cmbPipeLayout.Enabled = multi;
            if (_numBendRadius != null && _chkRoundCorner != null)
                _numBendRadius.Enabled = _chkRoundCorner.Checked;
        }

        // =================================================================
        // 日志面板（可折叠）
        // =================================================================
        private void BuildLogPanel()
        {
            _logPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 120,
                Padding = new Padding(0, 2, 0, 0)
            };

            _logBox = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                Font = new Font("Consolas", 8f),
                BackColor = Theme.LogBg,
                ForeColor = Theme.LogText,   // 跟随主题（默认白底黑字，深色主题下自动反色）
                BorderStyle = BorderStyle.None,
                WordWrap = false,
                ScrollBars = RichTextBoxScrollBars.Vertical
            };
            _logPanel.Controls.Add(_logBox);
            this.Controls.Add(_logPanel);
            PluginLog.Register(_logPanel, false, _btnToggleLog);
            _logPanel.VisibleChanged += (s, e) => FitSectionLayout();
        }

        private void ToggleLog()
        {
            if (!PluginLog.Enabled) return;
            _logCollapsed = !_logCollapsed;
            PluginLog.SetVisible(_logPanel, !_logCollapsed);
            _btnToggleLog.Text = _logCollapsed ? "展开日志" : "折叠日志";
            FitSectionLayout();
        }

        // =================================================================
        // 段信息刷新
        // =================================================================
        private List<ITxObject> GetGridObjects()
        {
            var list = new List<ITxObject>();
            try
            {
                int count = 0;
                try { count = _featureGrid.Count; } catch { }
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        var obj = _featureGrid.GetObject(i);
                        if (obj != null) list.Add(obj);
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        private void RefreshSegmentInfo()
        {
            _featuresDirty = false;
            _previewDirty = true;
            _featurePaths.Clear();
            _featureSummary = "在当前 PS 工程用列表拾取曲线，或拾取包含曲线的资源、零件。";
            var selected = GetGridObjects();
            if (selected.Count == 0) return;

            var features = ExpandContainersToCurves(selected);
            var result = PolylineReader.ExtractAll(features,
                new PolylineReader.ReadOptions { MaxSagitta = (double)_numSagitta.Value });
            foreach (var message in result.Diagnostics) Log(message);

            GeometryPath path = null;
            foreach (var segment in result.Segments)
            {
                // 段编号在每个特征内从零开始，与特征名称是否重复无关。
                if (segment.IndexInSource == 0 || path == null)
                {
                    path = new GeometryPath(new List<LineSegment>());
                    _featurePaths.Add(path);
                }
                path.Segments.Add(segment);
            }

            _featureSummary = result.Segments.Count == 0
                ? "所选对象没有可用曲线，请重新拾取。"
                : $"{_featurePaths.Count} 条基线 · {result.Segments.Count} 段 · {result.Segments.Sum(seg => seg.Length):F1} mm\n" +
                    "检查视口预览和截面参数后，点击生成。";
        }

        private List<ITxObject> ExpandContainersToCurves(List<ITxObject> input)
        {
            var result = new List<ITxObject>();
            foreach (var obj in input)
            {
                if (obj == null) continue;
                var kind = PolylineReader.ClassifyFeature(obj);
                if (kind != FeatureKind.Unknown)
                {
                    if (!result.Contains(obj)) result.Add(obj);
                }
                else
                {
                    PolylineReader.CollectCurvesRecursive(obj, result);
                }
            }
            return result;
        }

        // =================================================================
        // 生成
        // =================================================================
        private GeometryParams CollectRectParams()
        {
            return new GeometryParams
            {
                Section = CrossSectionType.Rectangle,
                Width = (double)_numWidth.Value,
                Height = (double)_numHeight.Value,
                OffsetX = (double)_numRectOffsetX.Value,
                OffsetY = (double)_numRectOffsetY.Value,
                PartNamePrefix = string.IsNullOrEmpty(_txtRectPrefix.Text)
                    ? "LTS_Rect" : _txtRectPrefix.Text.Trim()
            };
        }

        private GeometryParams CollectCylParams()
        {
            return new GeometryParams
            {
                Section = CrossSectionType.Circle,
                Diameter = (double)_numDiameter.Value,
                PipeCount = (int)_numPipeCount.Value,
                PipeSpacing = (double)_numPipeSpacing.Value,
                PipeLayout = (_cmbPipeLayout.SelectedIndex == 0)
                    ? MultiPipeLayout.SymmetricCentered
                    : MultiPipeLayout.OffsetFromStart,
                OffsetX = (double)_numCylOffsetX.Value,
                OffsetY = (double)_numCylOffsetY.Value,
                RoundCornerForCylinder = _chkRoundCorner.Checked,
                BendRadius = (double)_numBendRadius.Value,
                PartNamePrefix = string.IsNullOrEmpty(_txtCylPrefix.Text)
                    ? "LTS_Cyl" : _txtCylPrefix.Text.Trim()
            };
        }

        private GeometryParams CollectParams() =>
            _tabs.SelectedTab == _tabCyl ? CollectCylParams() : CollectRectParams();

        private void OnBuild()
        {
            if (_building || _drawingActive || !EnsureCurrentScene()) return;
            _building = true;
            UpdateWorkflowControls();
            SceneCreationBatch batch = null;
            bool completed = false;
            try
            {
                bool drawn = DrawingTabSelected;
                if (!drawn) RefreshSegmentInfo();
                var paths = drawn ? DrawingPaths(null, out _) : _featurePaths;
                if (paths.All(path => path.Segments.Count == 0))
                {
                    _buildStatus.Text = "请先确认至少一段路径。";
                    return;
                }

                _buildStatus.Text = "正在当前 PS 工程生成…";
                UpdatePickerAvailability();
                RemovePreview();
                batch = new SceneCreationBatch();
                var result = GeometryBuilder.BuildPaths(_sceneDocument, paths, CollectParams(), batch);
                foreach (var message in result.Messages) Log(message);
                if (result.SuccessCount == 0)
                {
                    _buildStatus.Text = "生成失败，请检查路径、截面参数和日志。";
                    return;
                }

                completed = result.FailCount == 0;
                _buildStatus.Text = completed
                    ? $"已生成 {result.SuccessCount} 个实体。可在 PS 中 Ctrl+Z 撤销。"
                    : $"已生成 {result.SuccessCount} 个实体，{result.FailCount} 段未完整生成。详情见日志。";
                Log(_buildStatus.Text);
                if (completed && drawn) ResetPaths();
            }
            catch (Exception ex)
            {
                Log("[生成] " + ex.Message);
                _buildStatus.Text = "生成失败。可查看日志，或清理已生成的对象。";
            }
            finally
            {
                if (batch?.Count > 0) _lastBatch = batch;
                _building = false;
                _previewDirty = !completed;
                UpdatePickerAvailability();
                UpdateWorkflowControls();
            }
        }

        private void CleanLastBuild()
        {
            if (_lastBatch == null || _building || _drawingActive || !EnsureCurrentScene()) return;
            _building = true;
            UpdatePickerAvailability();
            UpdateWorkflowControls();
            try
            {
                bool complete = _lastBatch.RemoveCreated(Log);
                if (complete) _lastBatch = null;
                _buildStatus.Text = complete ? "已清理上次生成的对象。" : "有生成物未清理，可查看日志并重试。";
            }
            catch (Exception ex)
            {
                Log("[清理] " + ex.Message);
                _buildStatus.Text = "清理失败，详情见日志。";
            }
            finally
            {
                _building = false;
                UpdatePickerAvailability();
                UpdateWorkflowControls();
            }
        }

        // =================================================================
        // 工具
        // =================================================================
        private void Log(string msg)
        {
            try
            {
                _logBox.AppendText(string.Format("[{0:HH:mm:ss}] {1}{2}",
                    DateTime.Now, msg, Environment.NewLine));
            }
            catch { }
        }
    }
}
