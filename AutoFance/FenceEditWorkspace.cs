using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes.Graphics;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed partial class FenceEditWorkspace : UserControl
    {
        private readonly TxObjGridCtrl _pieces;
        private readonly Panel _piecesFrame;
        private readonly EditNumber _opening;
        private readonly Label _angleLabel;
        private readonly Button _applyAngle;
        private readonly CheckBox _checkGate;
        private readonly ComboBox _gateKind;
        private GateKind SelectedKind => (GateKind)_gateKind.SelectedIndex;
        private readonly CheckBox _red, _markDouble;
        private readonly ToolStripMenuItem _autoMove, _autoCorners, _boxPanels, _deleteUnusedPosts;
        private static readonly TxGraphicsSingleObjectPickParameters MovePick = new TxGraphicsSingleObjectPickParameters();
        private readonly Label _status, _widthLabel, _widthNote, _heightLabel, _postWidthLabel, _postOtherWidth, _offsetNote, _offsetXLabel, _offsetYLabel, _sideHint;
        private readonly Button _collectButton, _move, _moveRow, _delete, _gate, _swing, _extend, _fillGap, _restorePanel, _applyWidth, _markSingle, _convert, _sideApply;
        private readonly FlowLayoutPanel _actions, _toolsBar, _widthRow, _offsetValueRow, _arrangeRow, _spacingRow, _doubleRow, _insertRow, _postRow, _sideRow;
        private readonly EditNumber _width, _height, _offsetX, _offsetY, _gap, _doubleWidth, _insertDistance, _postWidth;
        private readonly BinaryChoice _heightAnchor, _axis, _spacingBasis, _side, _offsetAxes;
        private readonly Action<TxSolid> _beginFromPost;
        private readonly Action<FencePanelEdit> _panelEdited;
        private readonly Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> _trackReplacement;
        private readonly Func<FenceParameters> _cornerStyle;
        private readonly Action _pickingPieces;
        private readonly Action<ITxObject> _pieceSelected;
        private readonly Action<string> _log;
        private TxDocument _document;
        private long _generation;
        private readonly Timer _timer = new Timer { Interval = 50 };
        private readonly List<Pick> _selection = new List<Pick>();
        private readonly List<(ITxObject Item, Keys Modifiers, ViewerPick Gesture)> _pendingPicks =
            new List<(ITxObject, Keys, ViewerPick)>();
        private readonly List<TxManipulator> _highlights = new List<TxManipulator>();
        private FencePlacement _placement;
        private FencePlacement.PostAdjustment _postAdjustment;
        private FencePlacement.PostInsertion _postInsertion;
        private readonly Label _insertHint;
        private readonly Label _mergeHint, _arrangeAnchor;
        private readonly Button _mergeApply;
        private readonly Button _applyOffset;
        private FencePlacement.GapPlan _gapPlan;
        private FencePlacement.MergePlan _mergePlan;
        private FenceSceneBaseline _structuralScene;
        private readonly Dictionary<TxSolid, double> _structuralHeights = new Dictionary<TxSolid, double>();
        private TxVector _postGround;
        private double? _postHeight;
        private bool _active, _syncing, _gridQueued, _pickQueued, _editing, _closed, _collecting, _activatingPicker, _selectionInModeling;
        private bool _gridInserted, _gridDeleted;
        private bool _targetNeedsModeling;
        private bool _canChangeWidth;
        private int _pickRevision, _lastSceneCheck = Environment.TickCount;
        private string _doubleSelection;
        private ViewerPick _viewerPick;
        private ViewerPick _lastPlainClick, _doubleClickStart;
        private bool _movementHighlightDirty;
        private EditNumber _previewInput;
        private TxManipulator _valuePreview;
        private bool _valuePreviewDirty;
        private string _previewError, _statusBeforePreviewError;
        private bool _readingSceneSelection;
        private readonly List<SelectionChange> _selectionChanges = new List<SelectionChange>();

        private sealed class SelectionChange
        {
            internal string[] Before, After, Removed, Added;
        }

        private sealed class ViewerPick
        {
            internal TxGraphicViewer Viewer;
            internal Point Down;
            internal Keys Modifiers;
            internal readonly int Started = Environment.TickCount;
            internal IReadOnlyList<Pick> PreviousSelection;
            internal bool Received, Replaying, StartedWhileMoving, Dragged;
            internal readonly PickBatch Batch = new PickBatch();
        }

        // PS 可能将同一次框选拆成多次回调，并分别回报边框、薄板和组。
        private sealed class PickBatch
        {
            internal List<Pick> Before;
            internal readonly List<Pick> Hits = new List<Pick>();
            private readonly HashSet<string> _resolved = new HashSet<string>(StringComparer.Ordinal);
            private readonly HashSet<string> _keys = new HashSet<string>(StringComparer.Ordinal);

            internal void Add(ITxObject item)
            {
                if (!_resolved.Add(item.Id)) return;
                var pick = ReadPick(item);
                if (!_keys.Add(pick.Key)) return;
                Hits.Add(pick);
                if (pick.Panel != null)
                    foreach (var solid in pick.Panel.Solids) _resolved.Add(solid.Id);
            }
        }

        private sealed class EditTool
        {
            internal readonly Button Button;
            internal readonly Control[] Rows;
            internal EditTool(Button button, params Control[] rows) { Button = button; Rows = rows; }
        }

        private readonly EditTool[] _tools;
        private readonly EditTool _heightTool, _arrangeTool, _doubleTool, _singleTool, _insertTool, _mergeTool;
        private IReadOnlyList<EditTool> _availableTools = Array.Empty<EditTool>();
        private EditTool _selectedTool;

        private sealed class Pick
        {
            internal ITxObject Item, Source;
            internal FencePanelEdit Panel;
            internal TxSolid Post;
            internal TxComponent Owner;
            internal string Key;
        }

        private TxSolid SelectedPost => _selection.Count == 1 ? _selection[0].Post : null;

        internal bool OwnsPicking => _drag != null || _placement != null || _pieces.ListenToPick || _pickQueued;
        internal bool IsApplyingViewerMultiPick => _viewerPick != null && _viewerPick.Modifiers != Keys.None ||
            _pendingPicks.Any(pick => pick.Modifiers != Keys.None);
        internal bool IsMoving => _drag != null || _placement != null;
        internal void BeginPicking() => ActivatePicker();
        internal void ShowContextMessage(string message) => _status.Text = message;

        internal void SetTargetNeedsModeling(bool required)
        {
            if (_targetNeedsModeling == required) return;
            _targetNeedsModeling = required;
            if (_selection.Count == 0) RefreshActions();
        }

        internal FenceEditWorkspace(Action<TxSolid> beginFromPost, Action<FencePanelEdit> panelEdited,
            Func<IEnumerable<ITxObject>, Action<IEnumerable<ITxObject>>> trackReplacement, Func<FenceParameters> cornerStyle,
            Action pickingPieces, Action<ITxObject> pieceSelected, Action<string> log)
        {
            _beginFromPost = beginFromPost;
            _panelEdited = panelEdited;
            _trackReplacement = trackReplacement;
            _cornerStyle = cornerStyle;
            _pickingPieces = pickingPieces;
            _pieceSelected = pieceSelected;
            _log = log;
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;

            var workspace = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty };
            workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Controls.Add(workspace);
            _pieces = new TxObjGridCtrl
            {
                Dock = DockStyle.Fill, Height = 167, MinimumSize = new Size(0, 167), Font = FormUiKit.BaseFont,
                ListenToPick = false, PickLevel = TxPickLevel.Entity, EnableMultipleSelection = true,
                EnableRecurringObjects = true, ChangeGeneralSelection = false, Margin = Padding.Empty,
                AccessibleName = "围栏网片、门和立柱多选"
            };
            _pieces.SetValidator(new PieceValidator());
            _pieces.Enter += (s, e) => StartGridCollection();
            PickFocus.Wire(_pieces);
            WireGridClick(_pieces);
            _pieces.Picked += (s, e) => QueuePick(e.Obj);
            _pieces.ObjectInserted += (s, e) =>
            {
                if (_viewerPick != null || _pieces.ListenToPick && FencePanelEdit.IsCandidate(e.Obj)) QueuePick(e.Obj);
                else QueueGridRead(inserted: true);
            };
            _pieces.RowDeleted += (s, e) => QueueGridRead(deleted: true);
            _pieces.DataChanged += (s, e) => QueueGridRead();
            var pickActions = Flow();
            Button(pickActions, "点选", () => { SetCollectionMode(false); StopPlacement(); ActivatePicker(); });
            _collectButton = Button(pickActions, "连续多选", ToggleCollection);
            Button(pickActions, "清空", () =>
            {
                ClearSelection();
                ActivatePicker();
            });
            _autoMove = new ToolStripMenuItem("单选普通网片时启动移动") { CheckOnClick = true };
            _autoCorners = new ToolStripMenuItem("侧移时自动补节点") { CheckOnClick = true, Checked = true };
            _boxPanels = new ToolStripMenuItem("框选网片或门时忽略立柱") { CheckOnClick = true, Checked = true };
            _deleteUnusedPosts = new ToolStripMenuItem("删除时也清理失去连接的端柱") { CheckOnClick = true };
            var options = new ContextMenuStrip { Font = FormUiKit.BaseFont, BackColor = FormUiKit.CardBack };
            options.Items.AddRange(new ToolStripItem[] { _autoMove, _autoCorners, _snapMove, _boxPanels, _deleteUnusedPosts });
            var optionsButton = FormUiKit.MkFuncButton("选项 ▾", FormUiKit.Theme.BtnSecondary);
            optionsButton.ContextMenuStrip = options;
            optionsButton.Click += (s, e) => options.Show(optionsButton, 0, optionsButton.Height);
            optionsButton.Disposed += (s, e) => options.Dispose();
            pickActions.Controls.Add(optionsButton);
            _filter.Items.AddRange(new object[] { "全部", "网片", "立柱", "门" });
            _filter.SelectedIndex = 0;
            _filter.SelectedIndexChanged += (s, e) => SetFilter();
            pickActions.Controls.Add(_filter);
            var hint = AddLabel(pickActions, "Ctrl 拖动复制");
            hint.ForeColor = FormUiKit.Theme.ClrMuted;
            _tips.SetToolTip(hint, "框选 · Ctrl 切换 · Shift 加选 · 双击移动 · Ctrl+D 重复复制 · 右键编辑");
            Row(workspace, pickActions);

            var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 72));
            columns.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            workspace.RowCount++;
            workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            workspace.Controls.Add(columns, 0, 1);
            _piecesFrame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1), Margin = new Padding(0, 0, 8, 0),
                BackColor = FormUiKit.CardBorder, MinimumSize = new Size(0, 169), TabStop = false };
            _piecesFrame.Controls.Add(_pieces);
            columns.Controls.Add(_piecesFrame, 0, 0);

            var layout = new TableLayoutPanel { AutoScroll = true, Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            columns.Controls.Add(layout, 1, 0);
            _status = new Label { AutoSize = false, Dock = DockStyle.Top, Height = FormUiKit.BaseFont.Height * 3 + 8,
                Padding = new Padding(6, 4, 6, 4), Margin = new Padding(0, 0, 0, 4),
                BackColor = FormUiKit.WinBg, ForeColor = FormUiKit.Theme.ClrText, AutoEllipsis = true, AccessibleName = "围栏编辑状态" };
            _status.TextChanged += (s, e) => _tips.SetToolTip(_status, _status.Text);
            Row(layout, _status);

            var moveActions = Flow();
            moveActions.Margin = new Padding(0, 4, 0, 0);
            _move = Button(moveActions, "移动所选", () => { if (_placement != null) { StopPlacement(); ActivatePicker(); } else StartPlacement(false); },
                FormUiKit.Theme.BtnPrimary);
            _moveRow = Button(moveActions, "移动整排", () => StartPlacement(true));
            Row(layout, moveActions);

            _actions = Flow();
            _opening = new EditNumber { Width = 62, Minimum = 1, Maximum = 180, Value = 90,
                DecimalPlaces = 1, Increment = 5, AccessibleName = "开门角度" };
            _checkGate = new CheckBox { Text = "干涉检测", Checked = true, AutoSize = true, Margin = new Padding(3, 6, 2, 0) };
            _swing = Button(_actions, "打开门", () => ChangeOpening(false));
            _angleLabel = AddLabel(_actions, "角度°");
            _actions.Controls.Add(_opening);
            _applyAngle = Button(_actions, "应用角度", () => ChangeOpening(true));
            _opening.ApplyButton = _applyAngle;
            _actions.Controls.Add(_checkGate);
            _repeatCopy = Button(_actions, "重复复制", () => CopyBy(_copyStep));
            _extend = Button(_actions, "从立柱续画", Extend, FormUiKit.Theme.BtnPrimary);
            _fillGap = Button(_actions, "补网片", FillGap, FormUiKit.Theme.BtnPrimary);
            _restorePanel = Button(_actions, "恢复为网片", RestorePanel);
            _delete = Button(_actions, "删除", DeletePanels, FormUiKit.Theme.BtnDanger);
            _widthRow = Flow();
            _widthLabel = AddLabel(_widthRow, "网片宽度（mm）");
            _width = Number(0, 10, "网片或门宽度");
            _width.AllowBlank = true;
            _widthRow.Controls.Add(_width);
            _applyWidth = Button(_widthRow, "应用宽度", ApplyWidths);
            _width.ApplyButton = _applyWidth;
            _width.TextChanged += (s, e) => RefreshWidthApply();
            _widthNote = AddLabel(_widthRow, "");
            _markSingle = Button(_actions, "标为红色", () => EditSingle("标红单开门", panel => panel.SetGateRed(true, _log)));
            _markDouble = new CheckBox { Text = "门框和门扇标红", AutoSize = true, Margin = new Padding(6, 6, 3, 0) };
            _markDouble.Click += (s, e) =>
            {
                bool red = _markDouble.Checked;
                EditSingle("更新组合门颜色", panel => panel.SetGateRed(red, _log));
            };
            _actions.Controls.Add(_markDouble);

            _toolsBar = Flow();
            _toolsBar.Margin = new Padding(0, 5, 0, 0);

            var heightRow = Flow();
            _heightLabel = AddLabel(heightRow, "网片高度（mm）");
            _height = Number(0, 10, "高度（mm）");
            _height.AllowBlank = _clearance.AllowBlank = true;
            heightRow.Controls.Add(_height);
            _height.ApplyButton = Button(heightRow, "应用高度", ApplyHeight);
            var clearanceRow = Flow();
            AddLabel(clearanceRow, "离地（mm）");
            clearanceRow.Controls.Add(_clearance);
            _clearance.ApplyButton = Button(clearanceRow, "应用间隙", ApplyClearance);
            Button(clearanceRow, "统一颜色", PaintSelection);
            var heightAnchorRow = Flow();
            _heightAnchor = new BinaryChoice("高度固定端", "固定顶端", "固定底端")
            {
                AccessibleDescription = "固定顶端时抬高底边。固定底端时降低顶边，并同步调整相连立柱。"
            };
            heightAnchorRow.Controls.Add(_heightAnchor);

            _insertRow = Flow();
            AddLabel(_insertRow, "立柱距网片首端（mm）");
            _insertDistance = Number(0, 10, "新立柱中心距网片首端");
            _insertRow.Controls.Add(_insertDistance);
            _insertDistance.ApplyButton = Button(_insertRow, "插入立柱并拆分", InsertPost);
            var insertHintRow = Flow();
            _insertHint = AddLabel(insertHintRow, "");
            insertHintRow.SizeChanged += (s, e) => _insertHint.MaximumSize =
                new Size(Math.Max(1, insertHintRow.ClientSize.Width - _insertHint.Margin.Horizontal), 0);
            _insertDistance.TextChanged += (s, e) => RefreshInsertHint();

            _postRow = Flow();
            _postWidthLabel = AddLabel(_postRow, "A 侧净宽（mm）");
            _postWidth = Number(0, 1, "移动立柱后 A 侧网片净宽");
            _postRow.Controls.Add(_postWidth);
            _postWidth.ApplyButton = Button(_postRow, "应用净宽", MovePost);
            _postOtherWidth = AddLabel(_postRow, "");
            _postWidth.TextChanged += (s, e) => ShowOtherPostWidth();

            _sideRow = Flow();
            AddLabel(_sideRow, "铰链位置");
            _side = new BinaryChoice("单开门的铰链端", "首端", "末端");
            _side.Enter += (s, e) => { StopPlacement(); RefreshHighlights(); };
            _side.Leave += (s, e) => RefreshHighlights();
            _side.Changed += (s, e) => { if (_side.ContainsFocus) RefreshHighlights(); };
            _sideRow.Controls.Add(_side);
            _gate = Button(_sideRow, "转为单开门", ConvertSingle);
            _sideApply = Button(_sideRow, "应用铰链端", ChangeHingeSide);
            _sideApply.AccessibleDescription = "把铰链和把手移到门的另一端。需在关门状态下执行。";
            _sideHint = AddLabel(_sideRow, "");

            _offsetAxes = new BinaryChoice("精确位移坐标系", "世界 XY", "围栏 XY");
            moveActions.Controls.Add(_offsetAxes);
            _offsetNote = AddLabel(moveActions, "正值朝末端");
            _offsetAxes.Changed += (s, e) =>
            {
                UpdateOffsetHint();
                RefreshPlacementOffset();
                InvalidateValuePreview();
            };
            _offsetValueRow = Flow();
            _offsetXLabel = AddLabel(_offsetValueRow, "X（mm）");
            _offsetX = Number(-10000000, 1, "X 位移（mm）");
            _offsetX.Width = 84;
            _offsetValueRow.Controls.Add(_offsetX);
            _offsetYLabel = AddLabel(_offsetValueRow, "Y（mm）");
            _offsetY = Number(-10000000, 1, "Y 位移（mm）");
            _offsetY.Width = 84;
            _offsetValueRow.Controls.Add(_offsetY);
            _applyOffset = Button(_offsetValueRow, "应用位移", SubmitOffset);
            _offsetX.ApplyButton = _offsetY.ApplyButton = _applyOffset;
            Row(layout, _offsetValueRow);
            Row(layout, _widthRow);
            Row(layout, _actions);
            Row(layout, _toolsBar);
            Row(layout, heightAnchorRow);
            Row(layout, heightRow);
            Row(layout, clearanceRow);
            Row(layout, _postRow);
            Row(layout, _insertRow);
            Row(layout, insertHintRow);
            Row(layout, _sideRow);

            var mergeRow = Flow();
            _mergeApply = Button(mergeRow, "应用合并", MergePanels);
            _mergeHint = AddLabel(mergeRow, "");
            mergeRow.SizeChanged += (s, e) => _mergeHint.MaximumSize =
                new Size(Math.Max(1, mergeRow.ClientSize.Width - _mergeHint.Margin.Horizontal), 0);
            Row(layout, mergeRow);

            _arrangeRow = Flow();
            Button(_arrangeRow, "沿 X 对齐", () => Align(FenceArrangementAxis.X)).AccessibleDescription = "沿世界 X 排列，网片中心的 Y 坐标对齐到基准网片。";
            Button(_arrangeRow, "沿 Y 对齐", () => Align(FenceArrangementAxis.Y)).AccessibleDescription = "沿世界 Y 排列，网片中心的 X 坐标对齐到基准网片。";
            Button(_arrangeRow, "设为基准", SetArrangeAnchor);
            _arrangeAnchor = AddLabel(_arrangeRow, "基准为第 1 项");
            Row(layout, _arrangeRow);

            var spacingOptionsRow = Flow();
            _axis = new BinaryChoice("间距方向", "世界 X", "世界 Y");
            spacingOptionsRow.Controls.Add(_axis);
            _spacingBasis = new BinaryChoice("间距测量口径", "中心距", "外缘净距")
            {
                AccessibleDescription = "中心距按网片中心测量，外缘净距包括立柱和底板。"
            };
            _spacingBasis.Margin = new Padding(10, 0, 0, 0);
            spacingOptionsRow.Controls.Add(_spacingBasis);
            Row(layout, spacingOptionsRow);

            _spacingRow = Flow();
            AddLabel(_spacingRow, "间距（mm）");
            _gap = Number(0, 10, "世界轴方向的相邻网片间距");
            _spacingRow.Controls.Add(_gap);
            _gap.ApplyButton = Button(_spacingRow, "设置间距", () =>
            {
                if (_gap.TryRead(out decimal gap)) Arrange(SpacingAxis, (double)gap, SpacingBasis);
            });
            Row(layout, _spacingRow);

            _doubleRow = Flow();
            _gateKind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 128, AccessibleName = "门型" };
            _gateKind.Items.AddRange(FenceDoubleGate.Names);
            _gateKind.SelectedIndex = 0;
            _doubleRow.Controls.Add(_gateKind);
            AddLabel(_doubleRow, "净宽(mm)");
            _doubleWidth = Number(0, 10, "组合门净宽");
            _doubleRow.Controls.Add(_doubleWidth);
            _red = new CheckBox { Text = "标红", Checked = true, AutoSize = true, Margin = new Padding(4, 6, 4, 0) };
            _doubleRow.Controls.Add(_red);
            _convert = Button(_doubleRow, "转为门", ConvertDouble);
            _doubleWidth.ApplyButton = _convert;
            Row(layout, _doubleRow);

            _heightTool = new EditTool(Button(_toolsBar, "高度", () => SelectTool(_heightTool)), heightAnchorRow, heightRow, clearanceRow);
            _arrangeTool = new EditTool(Button(_toolsBar, "对齐与间距", () => SelectTool(_arrangeTool)),
                _arrangeRow, spacingOptionsRow, _spacingRow);
            _doubleTool = new EditTool(Button(_toolsBar, "更多门型", () => SelectTool(_doubleTool)), _doubleRow);
            _singleTool = new EditTool(Button(_toolsBar, "单开门", () => SelectTool(_singleTool)), _sideRow);
            _insertTool = new EditTool(Button(_toolsBar, "插入立柱", () => SelectTool(_insertTool)), _insertRow, insertHintRow);
            _mergeTool = new EditTool(Button(_toolsBar, "合并两片", () => SelectTool(_mergeTool)), mergeRow);
            _tools = new[] { _heightTool, _arrangeTool, _doubleTool, _singleTool, _insertTool, _mergeTool };
            foreach (var input in new[] { _width, _height, _clearance, _opening, _insertDistance, _postWidth, _offsetX, _offsetY, _gap, _doubleWidth })
            {
                input.TextChanged += (s, e) => { if (!_loadingOpening && input.ContainsFocus) QueueValuePreview(input); };
                input.Enter += (s, e) => QueueValuePreview(input);
            }
            _heightAnchor.Changed += (s, e) => QueueValuePreview(_height);
            _axis.Changed += (s, e) => QueueValuePreview(_gap);
            _spacingBasis.Changed += (s, e) => QueueValuePreview(_gap);
            _gateKind.SelectedIndexChanged += (s, e) =>
            {
                RefreshDoublePlan();
                QueueValuePreview(_doubleWidth);
            };
            _red.CheckedChanged += (s, e) => QueueValuePreview(_doubleWidth);
            _autoCorners.CheckedChanged += (s, e) => InvalidateValuePreview();

            _timer.Tick += (s, e) =>
            {
                if (!BindCurrentDocument()) return;
                if (_drag != null)
                {
                    if ((Control.MouseButtons & MouseButtons.Left) == 0 && unchecked(Environment.TickCount - _drag.Time) > 300)
                        CancelDrag();
                    return;
                }
                // 鼠标在视口外松开时，宿主有可能不发送 MouseUp。
                if (_viewerPick != null && !_viewerPick.Replaying && Control.MouseButtons == MouseButtons.None &&
                    unchecked(Environment.TickCount - _viewerPick.Started) > 500) _viewerPick = null;
                if (_placement?.IsApplying == true) return;
                if (_placement != null && !_placement.IsVisible)
                {
                    if (_placement.NeedsBaselineReload) ReloadSceneBaseline();
                    else
                    {
                        StopPlacement();
                        ActivatePicker();
                    }
                }
                else if (Control.MouseButtons == MouseButtons.None)
                {
                    ReadExternalSceneChange();
                    if (_placement != null && _movementHighlightDirty) RefreshHighlights();
                }
                if (_valuePreviewDirty && !_editing) RefreshValuePreview();
            };
            RefreshActions();
        }

        internal void SetActive(bool active)
        {
            if (_closed || _active == active) return;
            _active = active;
            if (active)
            {
                BindCurrentDocument();
                PickFocus.SetSuspended(_pieces, false);
                Enabled = true;
                TxGraphicViewer.MouseDown += OnViewerMouseDown;
                TxGraphicViewer.MouseMove += OnGestureMove;
                TxGraphicViewer.MouseUp += OnViewerMouseUp;
                TxGraphicViewer.MouseDoubleClick += OnViewerDoubleClick;
                _timer.Start();
                RefreshActions();
                RefreshHighlights();
            }
            else
            {
                TxGraphicViewer.MouseDown -= OnViewerMouseDown;
                TxGraphicViewer.MouseMove -= OnGestureMove;
                TxGraphicViewer.MouseUp -= OnViewerMouseUp;
                TxGraphicViewer.MouseDoubleClick -= OnViewerDoubleClick;
                _timer.Stop();
                _pickRevision++;
                _pendingPicks.Clear();
                ReleasePicker();
                PickFocus.SetSuspended(_pieces, true);
                ClearHighlights();
                Enabled = false;
            }
        }

        internal bool EndMove()
        {
            if (CancelDrag()) return true;
            if (_placement == null) return ClearValuePreview();
            StopPlacement();
            ActivatePicker();
            return true;
        }

        internal void ReleasePicker()
        {
            CancelDrag();
            _viewerPick = null;
            _lastPlainClick = _doubleClickStart = null;
            StopPlacement();
            ClearValuePreview();
            _pieces.LoseFocus();
            _pieces.ListenToPick = false;
        }

        internal void SelectItems(IEnumerable<ITxObject> items, bool pickMore = false, bool autoMove = false)
        {
            if (!_active || !BindCurrentDocument()) return;
            try
            {
                StopPlacement();
                string previous = _selection.Count == 1 ? _selection[0].Key : null;
                _pickRevision++;
                _pendingPicks.Clear();
                _viewerPick = null;
                SetCollectionMode(false);
                var batch = new PickBatch();
                foreach (var item in items.Where(FencePanelEdit.IsCandidate)) batch.Add(item);
                var hits = FilterHits(batch.Hits);
                if (hits.Count != 0 || batch.Hits.Count == 0) SetSelection(hits, hits.LastOrDefault()?.Key);
                if (autoMove && hits.Count == 1 && batch.Hits.Count == 1 && !_collecting && _selection.Count == 1 && _selection[0].Panel?.Data.IsGate == false &&
                    _selection[0].Key != previous && !MultiKey())
                    StartPlacement(false);
                else if (pickMore) ActivatePicker();
            }
            catch (Exception ex) { ShowError(ex); }
        }

        internal void ClearSelection()
        {
            _selectionChanges.Clear();
            _pickRevision++;
            _pendingPicks.Clear();
            _viewerPick = null;
            _lastPlainClick = _doubleClickStart = null;
            StopPlacement();
            SetCollectionMode(false);
            SetSelection(Array.Empty<Pick>());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                _closed = true;
                TxGraphicViewer.MouseDown -= OnViewerMouseDown;
                TxGraphicViewer.MouseMove -= OnGestureMove;
                TxGraphicViewer.MouseUp -= OnViewerMouseUp;
                TxGraphicViewer.MouseDoubleClick -= OnViewerDoubleClick;
                _timer.Stop();
                _timer.Dispose();
                _pieceMenu?.Dispose();
                StopPlacement();
                ClearValuePreview();
                ClearHighlights();
                _tips.Dispose();
            }
            base.Dispose(disposing);
        }

        internal void FitGrid()
        {
            double scale = Math.Max(1, DeviceDpi / 96.0);
            int min = (int)Math.Ceiling(32 * scale + 5 * Math.Max(27 * scale, _pieces.Font.Height + 10 * scale));
            _pieces.MinimumSize = new Size(0, min);
            _piecesFrame.Padding = new Padding((int)Math.Round(scale));
            _piecesFrame.MinimumSize = new Size(0, min + _piecesFrame.Padding.Vertical);
            _status.Height = Math.Max((int)Math.Ceiling(49 * scale), _status.Font.Height * 3 + 8);
        }

        private sealed class BinaryChoice : FlowLayoutPanel
        {
            private readonly RadioButton _first, _second;

            internal event EventHandler Changed;

            internal BinaryChoice(string name, string first, string second)
            {
                AutoSize = true;
                AutoSizeMode = AutoSizeMode.GrowAndShrink;
                WrapContents = false;
                Margin = Padding.Empty;
                AccessibleName = name;
                AccessibleRole = AccessibleRole.Grouping;
                _first = new RadioButton { Text = first, AutoSize = true, Checked = true, Margin = new Padding(3, 5, 5, 1) };
                _second = new RadioButton { Text = second, AutoSize = true, Margin = new Padding(3, 5, 5, 1) };
                Controls.Add(_first);
                Controls.Add(_second);
                _second.CheckedChanged += (s, e) => Changed?.Invoke(this, EventArgs.Empty);
            }

            internal bool SecondSelected
            {
                get => _second.Checked;
                set
                {
                    if (value) _second.Checked = true;
                    else _first.Checked = true;
                }
            }

            internal void SetSecondAvailable(bool available)
            {
                if (!available) SecondSelected = false;
                _second.Visible = available;
            }
        }

        private sealed class EditFlow : FlowLayoutPanel, IManagedFlowRow
        {
            internal event EventHandler Arranged;

            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                // 右栏控件换行后的实际底边在布局完成后才可读取。
                Arranged?.Invoke(this, EventArgs.Empty);
            }
        }

        private static FlowLayoutPanel Flow() => new EditFlow
        {
            Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 1, 0, 0)
        };

        private static void Row(TableLayoutPanel layout, Control control)
        {
            var flow = control as EditFlow;
            var style = new RowStyle(flow == null ? SizeType.AutoSize : SizeType.Absolute);
            layout.RowStyles.Add(style);
            int row = layout.RowCount++;
            layout.Controls.Add(control, 0, row);
            if (flow == null) return;
            bool measuring = false;
            int pendingHeight = -1;
            void Measure(object sender, EventArgs args)
            {
                if (measuring || flow.Disposing || flow.IsDisposed) return;
                measuring = true;
                try
                {
                    int width = Math.Max(1, layout.ClientSize.Width - flow.Margin.Horizontal);
                    int occupied = flow.Controls.Cast<Control>().Where(child => child.Visible)
                        .Select(child => child.Bottom + child.Margin.Bottom).DefaultIfEmpty().Max();
                    int height = flow.Visible ? Math.Max(occupied, flow.GetPreferredSize(new Size(width, 0)).Height) +
                        flow.Margin.Vertical : 0;
                    if (style.Height != height) style.Height = height;
                    var rows = layout.GetRowHeights();
                    if (row < rows.Length && rows[row] == height) pendingHeight = -1;
                    else if (layout.IsHandleCreated && height != pendingHeight)
                    {
                        // 行高可能是在表格布局过程中改变的，等本轮完成后再布局一次。
                        pendingHeight = height;
                        layout.BeginInvoke((MethodInvoker)(() =>
                        {
                            if (!layout.IsDisposed && !layout.Disposing) layout.PerformLayout();
                        }));
                    }
                }
                finally { measuring = false; }
            }
            flow.Arranged += Measure;
            flow.VisibleChanged += Measure;
            layout.ClientSizeChanged += Measure;
            Measure(flow, EventArgs.Empty);
        }

        private static void SetRow(Control row, bool enabled)
        {
            row.Visible = enabled;
            row.Enabled = enabled;
        }

        private static Label AddLabel(Control row, string text)
        {
            var label = new Label { Text = text, AutoSize = true, Margin = new Padding(3, 6, 3, 0) };
            row.Controls.Add(label);
            return label;
        }

        private static Button Button(Control row, string text, Action action, Color? background = null)
        {
            var button = FormUiKit.MkFuncButton(text, background ?? FormUiKit.Theme.BtnSecondary);
            button.AutoSize = true;
            button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            button.MinimumSize = new Size(PluginUiPolicy.ButtonWidth, PluginUiPolicy.ButtonHeight);
            button.Click += (s, e) => action();
            row.Controls.Add(button);
            return button;
        }

        private sealed class EditNumber : NumericUpDown
        {
            internal Button ApplyButton { get; set; }
            internal bool AllowBlank { get; set; }

            internal bool TryRead(out decimal value) => decimal.TryParse(Text, NumberStyles.Number,
                CultureInfo.CurrentCulture, out value) && value >= Minimum && value <= Maximum;

            internal void ClearInput()
            {
                ChangingText = true;
                Text = string.Empty;
                ChangingText = false;
                UserEdit = false;
            }

            public override void UpButton()
            {
                if (!AllowBlank || !string.IsNullOrWhiteSpace(Text)) base.UpButton();
            }

            public override void DownButton()
            {
                if (!AllowBlank || !string.IsNullOrWhiteSpace(Text)) base.DownButton();
            }

            protected override void ValidateEditText()
            {
                if (AllowBlank && string.IsNullOrWhiteSpace(Text)) { UserEdit = false; return; }
                base.ValidateEditText();
            }

            protected override void OnEnter(EventArgs e)
            {
                base.OnEnter(e);
                if (IsHandleCreated) BeginInvoke((MethodInvoker)(() =>
                {
                    if (!IsDisposed && ContainsFocus) Select(0, Text.Length);
                }));
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                if (keyData != Keys.Enter || ApplyButton == null) return base.ProcessCmdKey(ref msg, keyData);
                if (!ApplyButton.CanSelect || (msg.LParam.ToInt64() & (1L << 30)) != 0) return true;
                if (!TryRead(out _))
                {
                    Select(0, Text.Length);
                    return true;
                }
                ValidateEditText();
                ApplyButton.PerformClick();
                return true;
            }
        }

        private static EditNumber Number(int minimum, int increment, string name) => new EditNumber
        {
            Width = 95, Minimum = minimum, Maximum = 10000000, DecimalPlaces = 2, Increment = increment, AccessibleName = name
        };

        private static void ShowValue(NumericUpDown field, double value) =>
            field.Value = Math.Max(field.Minimum, Math.Min(field.Maximum, (decimal)Math.Round(value, 2)));

        private bool CurrentDocument() =>
            _document != null && Equals(_document, TxApplication.ActiveDocument) && _generation == SceneUndoScope.DocumentGeneration;

        private bool BindCurrentDocument()
        {
            var document = TxApplication.ActiveDocument;
            long generation = SceneUndoScope.DocumentGeneration;
            if (!Equals(_document, document) || _generation != generation)
            {
                _selectionChanges.Clear();
                _copyKeys = null;
                _copyStep = null;
                ReleasePicker();
                _document = document;
                _generation = generation;
                _pickRevision++;
                _pendingPicks.Clear();
                SetSelection(Array.Empty<Pick>());
            }
            return document != null;
        }

        private void EnsureDocument()
        {
            if (!CurrentDocument()) throw new InvalidOperationException("工程已切换，请重新打开围栏编辑。");
        }

        private static bool MultiKey() => (Control.ModifierKeys & (Keys.Control | Keys.Shift)) != Keys.None;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);

        internal static Keys ViewerModifiers()
        {
            Keys keys = Control.ModifierKeys;
            if (GetAsyncKeyState((int)Keys.ControlKey) < 0) keys |= Keys.Control;
            if (GetAsyncKeyState((int)Keys.ShiftKey) < 0) keys |= Keys.Shift;
            if (GetAsyncKeyState((int)Keys.Menu) < 0) keys |= Keys.Alt;
            return keys;
        }

        private static TxGraphicViewer GraphicViewer(object sender)
        {
            var viewers = TxApplication.ViewersManager;
            return sender as TxGraphicViewer ?? viewers?.GetActiveViewer() as TxGraphicViewer ?? viewers?.GraphicViewer;
        }

        private bool CanPickInViewer => _active && !_closed && !_editing && !_syncing && Visible &&
            IsHandleCreated && _placement?.IsApplying != true && CurrentDocument();

        private void ActivatePicker()
        {
            if (!_active || _closed || _editing || _placement != null) return;
            _pickingPieces?.Invoke();
            _activatingPicker = true;
            try { PickFocus.Activate(_pieces); }
            finally { _activatingPicker = false; }
        }

        private void SetCollectionMode(bool enabled)
        {
            _collecting = enabled;
            _collectButton.Text = enabled ? "连续多选（开）" : "连续多选";
            _collectButton.AccessibleDescription = enabled ? "连续多选已开启，点击关闭" : "点击开启连续多选";
        }

        private void ToggleCollection()
        {
            if (_closed || _editing) return;
            SetCollectionMode(!_collecting);
            StopPlacement();
            ActivatePicker();
            _status.Text = _collecting ? $"已选 {_selection.Count} 项。点击加选，Ctrl 点击可取消。"
                : $"已保留 {_selection.Count} 项。单击换选，Ctrl 或 Shift 加选。";
        }

        private void WireGridClick(Control control)
        {
            control.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                _viewerPick = null;
                _lastPlainClick = _doubleClickStart = null;
                StartGridCollection();
            };
            control.MouseUp += (s, e) =>
            {
                if (_closed || !IsHandleCreated || e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
                BeginInvoke((MethodInvoker)(() =>
                {
                    try { FocusRow(); if (e.Button == MouseButtons.Right) ShowPieceMenu(); }
                    catch (Exception ex) { ShowError(ex); }
                }));
            };
            control.ControlAdded += (s, e) => WireGridClick(e.Control);
            foreach (Control child in control.Controls) WireGridClick(child);
        }

        private void StartGridCollection()
        {
            if (!_timer.Enabled || _activatingPicker || _syncing || _editing) return;
            _pickingPieces?.Invoke();
            if (_placement != null || !_pieces.ListenToPick)
                BeginInvoke((MethodInvoker)(() => { StopPlacement(); ActivatePicker(); }));
        }

        private void OnViewerMouseDown(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (!CanPickInViewer || _viewerPick?.Replaying == true) return;
            _viewerPick = null;
            if (_drag != null) CancelDrag();
            _gestureWindow = FenceBuilderForm.CursorWindow();
            var previousClick = _lastPlainClick;
            _lastPlainClick = _doubleClickStart = null;
            Keys modifiers = ViewerModifiers();
            if ((modifiers & Keys.Alt) == 0 && _placement == null)
            {
                try
                {
                    var viewer = GraphicViewer(sender);
                    if (viewer != null && TryStartGesture(viewer, e, modifiers)) return;
                }
                catch (Exception ex) { ShowError(ex); return; }
            }
            if (e.Button != MouseButtons.Left) return;
            if ((modifiers & Keys.Alt) != 0) return;
            bool modified = (modifiers & (Keys.Control | Keys.Shift)) != 0;
            if (e.Handled && (!modified || _placement == null)) return;
            if (!modified && _placement != null) return;

            try
            {
                var viewer = GraphicViewer(sender);
                if (viewer == null) return;
                var gesture = new ViewerPick { Viewer = viewer, Down = new Point(e.X, e.Y),
                    Modifiers = modifiers & (Keys.Control | Keys.Shift), StartedWhileMoving = _placement != null };
                if (!modified)
                {
                    // 第一次单击可能先替换了网格选择，双击仍可恢复点击前的整组选片。
                    if (MatchesDoubleClick(previousClick, viewer, gesture.Down)) _doubleClickStart = previousClick;
                    if (_selection.Count > 1) gesture.PreviousSelection = _selection.ToArray();
                    _lastPlainClick = gesture;
                }
                if (modified || _pieces.ListenToPick) _viewerPick = gesture;
                if (modified && (_placement != null || !_pieces.ListenToPick))
                {
                    StopPlacement();
                    ActivatePicker();
                }
            }
            catch (Exception ex)
            {
                _viewerPick = null;
                _log?.Invoke("[围栏编辑] 无法准备视口多选：" + ex.Message);
            }
        }

        private void OnViewerMouseUp(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (_drag != null && e.Button == MouseButtons.Left)
            {
                try { FinishGesture(sender, e); }
                catch (Exception ex) { CancelDrag(); ShowError(ex); }
                return;
            }
            var gesture = _viewerPick;
            if (gesture == null || gesture.Replaying || e.Button != MouseButtons.Left) return;
            if (!CanPickInViewer) { _viewerPick = null; return; }
            var click = new Point(e.X, e.Y);
            var drag = SystemInformation.DragSize;
            bool withinClick = Math.Abs(click.X - gesture.Down.X) <= drag.Width / 2 &&
                Math.Abs(click.Y - gesture.Down.Y) <= drag.Height / 2;
            gesture.Dragged = !withinClick;
            if (gesture.Dragged) _lastPlainClick = _doubleClickStart = null;
            bool replayIfMissing = (!e.Handled || gesture.StartedWhileMoving) && withinClick && gesture.Modifiers != Keys.None;
            BeginInvoke((MethodInvoker)(() => FinishViewerPick(sender, gesture, click, replayIfMissing)));
        }

        private void FinishViewerPick(object sender, ViewerPick gesture, Point click, bool replayIfMissing)
        {
            if (!ReferenceEquals(_viewerPick, gesture)) return;
            try
            {
                if (!replayIfMissing || gesture.Received || !CanPickInViewer ||
                    GraphicViewer(sender)?.InstanceIndex != gesture.Viewer.InstanceIndex) return;
                ActivatePicker();
                if (!_pieces.ListenToPick) return;
                // 把被宿主快捷键接管的点击送回原生拾取框，结果仍由网格回调处理。
                gesture.Replaying = true;
                gesture.Viewer.Pick(click.X, click.Y);
            }
            catch (Exception ex) { _log?.Invoke("[围栏编辑] 无法重新发送原生视口拾取：" + ex.Message); }
            finally
            {
                gesture.Replaying = false;
                // SDK 网格可能在模拟拾取返回之后才发出插入或拾取事件。
                if (!_closed && IsHandleCreated)
                    BeginInvoke((MethodInvoker)(() =>
                    {
                        if (!ReferenceEquals(_viewerPick, gesture)) return;
                        _viewerPick = null;
                        if (gesture.Modifiers != Keys.None && !gesture.Received && CanPickInViewer) WriteGrid();
                    }));
            }
        }

        private static bool MatchesDoubleClick(ViewerPick click, TxGraphicViewer viewer, Point point)
        {
            if (click == null || viewer == null || click.Viewer.InstanceIndex != viewer.InstanceIndex ||
                unchecked(Environment.TickCount - click.Started) > SystemInformation.DoubleClickTime) return false;
            var size = SystemInformation.DoubleClickSize;
            return Math.Abs(point.X - click.Down.X) <= size.Width / 2 &&
                Math.Abs(point.Y - click.Down.Y) <= size.Height / 2;
        }

        private static IReadOnlyList<Pick> DoubleClickSelection(Pick clicked, IReadOnlyList<Pick> before, IReadOnlyList<Pick> current)
        {
            var selected = before ?? current;
            return clicked.Post == null && selected.Count > 1 && selected.Any(pick => pick.Key == clicked.Key)
                ? selected.ToArray() : new[] { clicked };
        }

        private void OnViewerDoubleClick(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (!_active || _closed || _editing || _placement != null || !Visible || !IsHandleCreated || e.Handled ||
                e.Button != MouseButtons.Left || ViewerModifiers() != Keys.None || IsApplyingViewerMultiPick || !CurrentDocument()) return;
            try
            {
                var viewer = GraphicViewer(sender);
                var item = viewer?.PickSingleObject(e.X, e.Y, MovePick)?.Object as ITxObject;
                if (!FencePanelEdit.IsCandidate(item)) return;
                var pick = ReadPick(item);
                if (!MatchesFilter(pick) || pick.Panel == null && pick.Post == null) return;
                var firstClick = _doubleClickStart ?? _lastPlainClick;
                var previous = MatchesDoubleClick(firstClick, viewer, new Point(e.X, e.Y)) ? firstClick.PreviousSelection : null;
                var moveSelection = DoubleClickSelection(pick, previous, _selection);
                long generation = _generation;
                e.Handled = true;
                BeginInvoke((MethodInvoker)(() =>
                {
                    if (!_active || _closed || _editing || _placement != null || IsApplyingViewerMultiPick ||
                        _generation != generation || !CurrentDocument()) return;
                    try
                    {
                        if (!item.IsValid() || !FencePanelEdit.InModeling(pick.Owner)) return;
                        _pickRevision++;
                        _pendingPicks.Clear();
                        _viewerPick = null;
                        _lastPlainClick = _doubleClickStart = null;
                        SetCollectionMode(false);
                        _pieceSelected?.Invoke(pick.Source);
                        SetSelection(moveSelection);
                        if (moveSelection.Count > 1 && (moveSelection.Any(value => value.Panel == null) ||
                            !CanMoveTogether(moveSelection.Select(value => value.Panel).ToList())))
                        {
                            _status.Text = "已保留多选。整组移动需要同一资源内的普通网片。";
                            return;
                        }
                        StartPlacement(false);
                    }
                    catch (Exception ex) { ShowError(ex); }
                }));
            }
            catch (Exception ex) { _log?.Invoke("[围栏编辑] 无法从双击位置读取围栏部件：" + ex.Message); }
        }

        /// <summary>编辑页快捷键：Delete 删除所选，方向键沿围栏切向/法向微调，Shift 加大步长。</summary>
        internal bool HandleShortcut(Keys keyData)
        {
            if (!_active || _closed || _editing || _placement != null || !CanEditSelection()) return false;
            if (_drag != null || InInput()) return false;
            if (keyData == (Keys.Control | Keys.D) && _copyKeys == SelectionKeys)
            {
                CopyBy(_copyStep);
                return true;
            }
            if (_pieces.ContainsFocus) return false;
            if (keyData == Keys.Delete) return DeleteByShortcut();
            if ((keyData & (Keys.Control | Keys.Alt)) != Keys.None) return false;
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down)
                return Nudge(key, (keyData & Keys.Shift) != Keys.None ? 100 : 10);
            return false;
        }

        private bool DeleteByShortcut()
        {
            if (_selection.All(pick => pick.Panel == null)) return false;
            DeletePanels();
            return true;
        }

        private bool Nudge(Keys key, double step)
        {
            bool across = key == Keys.Up || key == Keys.Down;
            double distance = key == Keys.Left || key == Keys.Down ? -step : step;
            if (SelectedPost != null)
            {
                ApplyOffset(across ? 0 : distance, across ? distance : 0, fenceAxes: false);
                return true;
            }
            var panels = _selection.Select(pick => pick.Panel).Where(panel => panel != null).ToList();
            if (panels.Count != _selection.Count || (panels.Count == 1 && panels[0].Data.IsGate ? across : !CanMoveTogether(panels)))
                return false;
            ApplyOffset(across ? 0 : distance, across ? distance : 0, fenceAxes: true);
            return true;
        }

        /// <summary>焦点在输入框、下拉框或多选列表时让控件自己处理按键。</summary>
        private static bool InInput()
        {
            Control control = Form.ActiveForm?.ActiveControl;
            while (control is ContainerControl container && container.ActiveControl != null)
                control = container.ActiveControl;
            for (int depth = 0; control != null && depth < 12; depth++, control = control.Parent)
                if (control is TextBoxBase || control is NumericUpDown || control is ComboBox || control is RadioButton)
                    return true;
            return false;
        }

        private static Pick ReadPick(ITxObject item)
        {
            var owner = FencePanelEdit.ResolveOwner(item);
            if (!FencePanelEdit.InModeling(owner))
                return new Pick { Item = item, Source = item, Owner = owner, Key = item.Id };
            if (FencePanelEdit.TryPost(item, out TxSolid post, out _))
                return new Pick { Item = item, Source = post, Post = post, Owner = owner, Key = post.Id };
            var panel = FencePanelEdit.Resolve(item);
            var part = panel.Solids.First(solid => FencePanelEdit.HasRole(solid, "FenceFrameBottom") ||
                FencePanelEdit.HasRole(solid, FenceDoubleGate.Header));
            return new Pick { Item = item, Source = part, Panel = panel, Owner = panel.Owner, Key = part.Id };
        }

        private void QueuePick(ITxObject item)
        {
            if (!_active || _closed || _syncing || _editing || _activatingPicker || _drag != null || _placement != null ||
                !IsHandleCreated || !FencePanelEdit.IsCandidate(item)) return;
            var gesture = _viewerPick;
            if (gesture != null) gesture.Received = true;
            Keys keys = gesture?.Modifiers ?? (Control.ModifierKeys & (Keys.Control | Keys.Shift));
            _pendingPicks.Add((item, keys, gesture));
            _pickRevision++;
            if (_pickQueued) return;
            _pickQueued = true;
            BeginInvoke((MethodInvoker)(() =>
            {
                _pickQueued = false;
                if (!_active || _closed || _editing || _pendingPicks.Count == 0) return;
                var input = _pendingPicks.ToList();
                _pendingPicks.Clear();
                try
                {
                    EnsureDocument();
                    StopPlacement();
                    string previous = _selection.Count == 1 ? _selection[0].Key : null;
                    var selected = _selection.ToList();
                    int failed = 0, ignored = 0;
                    string hitKey = null;
                    // 同一次点击通常同时产生 ObjectInserted 和 Picked。
                    bool singleClick = input[0].Gesture?.Dragged != true &&
                        input.All(entry => entry.Gesture == input[0].Gesture && entry.Item.Id == input[0].Item.Id);
                    bool auto = false;
                    Exception firstFailure = null;
                    foreach (var entries in input.GroupBy(entry => (entry.Gesture, entry.Modifiers)))
                    {
                        var gesture = entries.Key.Gesture;
                        var keys = entries.Key.Modifiers;
                        var batch = gesture?.Batch ?? new PickBatch();
                        if (batch.Before == null) batch.Before = selected.ToList();
                        foreach (var entry in entries)
                        {
                            try { batch.Add(entry.Item); }
                            catch (Exception ex)
                            {
                                failed++;
                                if (firstFailure == null) firstFailure = ex;
                                _log?.Invoke("[围栏编辑] 无法读取选取项：" + ex);
                            }
                        }
                        if (batch.Hits.Count == 0) continue;
                        var hits = FilterHits(batch.Hits);
                        ignored += batch.Hits.Count - hits.Count;
                        if (hits.Count == 0) continue;
                        hitKey = hits.Last().Key;
                        bool replace = !_collecting && keys == Keys.None;
                        selected = CombinePicks(batch.Before, hits, replace, (keys & Keys.Control) != 0);
                        auto = replace && _autoMove.Checked && singleClick && batch.Hits.Count == 1;
                    }
                    SetSelection(selected, hitKey);
                    if (ignored > 0) _status.Text += $"\n已按类别和框选设置忽略 {ignored} 项。";
                    if (singleClick && hitKey != null && _selection.Count == 1)
                        _pieceSelected?.Invoke(_selection[0].Source);
                    if (failed > 0)
                        _status.Text += $"\n有 {failed} 项无法拾取。{PickError(firstFailure)}";
                    else if (auto && _selection.Count == 1 && _selection[0].Panel?.Data.IsGate == false &&
                        _selection[0].Key != previous &&
                        input[0].Gesture?.PreviousSelection?.Any(pick => pick.Key == _selection[0].Key) != true)
                        StartPlacement(false);
                }
                catch (Exception ex) { WriteGrid(); ShowError(ex); }
            }));
        }

        private static List<Pick> FilterBox(List<Pick> hits, bool preferPanels)
        {
            if (!preferPanels || hits.Count < 2 || !hits.Any(p => p.Panel != null)) return hits;
            return hits.Where(p => p.Post == null).ToList();
        }

        // 以手势开始时的选择为基准，避免分批到达的 Ctrl 框选反复切换同一片。
        private static List<Pick> CombinePicks(List<Pick> before, List<Pick> hits, bool replace, bool toggle)
        {
            if (replace) return hits.ToList();
            var existing = new HashSet<string>(before.Select(p => p.Key), StringComparer.Ordinal);
            var incoming = new HashSet<string>(hits.Select(p => p.Key), StringComparer.Ordinal);
            var result = before.Where(p => !toggle || !incoming.Contains(p.Key)).ToList();
            result.AddRange(hits.Where(p => !existing.Contains(p.Key)));
            return result;
        }

        private void QueueGridRead(bool inserted = false, bool deleted = false)
        {
            if (!_active || _closed || _editing || _syncing || _drag != null || _pickQueued || IsApplyingViewerMultiPick || !IsHandleCreated) return;
            _gridInserted |= inserted;
            _gridDeleted |= deleted;
            if (_gridQueued) return;
            int revision = _pickRevision;
            _gridQueued = true;
            BeginInvoke((MethodInvoker)(() =>
            {
                _gridQueued = false;
                bool removedRows = _gridDeleted && !_gridInserted;
                _gridInserted = _gridDeleted = false;
                if (!_active || _closed || _editing || _pickQueued || IsApplyingViewerMultiPick ||
                    revision != _pickRevision || _placement != null) return;
                try
                {
                    EnsureDocument();
                    var rows = Enumerable.Range(0, _pieces.Count).Select(_pieces.GetObject)
                        .Where(FencePanelEdit.IsCandidate).ToList();
                    if (removedRows)
                        SetSelection(rows.Select(item => _selection.FirstOrDefault(pick => pick.Item.Id == item.Id) ?? ReadPick(item)));
                    else
                    {
                        var known = new HashSet<string>(_selection.Select(p => p.Item.Id), StringComparer.Ordinal);
                        var batch = new PickBatch();
                        foreach (var item in rows.Where(item => !known.Contains(item.Id))) batch.Add(item);
                        var hits = FilterHits(batch.Hits);
                        if (hits.Count == 0) WriteGrid();
                        else SetSelection(CombinePicks(_selection, hits, !_collecting && batch.Hits.Count > 1 && !MultiKey(), false), hits.Last().Key);
                    }
                }
                catch (Exception ex) { WriteGrid(); ShowError(ex); }
            }));
        }

        private void SetSelection(IEnumerable<Pick> items, string hitKey = null)
        {
            var unique = items.GroupBy(pick => pick.Key, StringComparer.Ordinal).Select(group => group.First()).ToList();
            if (!_selection.Select(pick => pick.Key).SequenceEqual(unique.Select(pick => pick.Key)))
            {
                if (!_editing && !_readingSceneSelection) _selectionChanges.Clear();
                ResetOffsetInputs();
                ClearValuePreview();
                if (_selectedTool == _doubleTool) _selectedTool = null;
            }
            _selection.Clear();
            _selection.AddRange(unique);
            if (!_selection.Any(p => p.Key == _focusKey)) _focusKey = null;
            WriteGrid();
            if (hitKey != null) LocateHit(hitKey);
            RefreshActions();
            RefreshHighlights();
        }

        private void WriteGrid()
        {
            _syncing = true;
            try
            {
                // Objects 的全量赋值会重设原生网格的当前行。已正确写入的拾取保持原样。
                for (int i = _pieces.Count - 1; i >= _selection.Count; i--) _pieces.DeleteRow(i);
                int existing = _pieces.Count;
                for (int i = 0; i < _selection.Count; i++)
                {
                    ITxObject item = _selection[i].Item;
                    if (i >= existing) _pieces.AppendObject(item);
                    else if (_pieces.GetObject(i)?.Id != item.Id) _pieces.SetObject(i, item);
                }
            }
            finally { _syncing = false; }
        }

        private void RefreshActions()
        {
            var single = _selection.Count == 1 ? _selection[0] : null;
            var panel = single?.Panel;
            var post = single?.Post;
            _selectionInModeling = CanEditSelection();
            bool edit = _active && !_editing && _selectionInModeling;
            bool free = edit && _placement == null;
            bool gate = panel?.Data.IsGate == true;
            bool singleGate = gate && !panel.IsDoubleGate;
            var panels = _selection.Select(pick => pick.Panel).Where(picked => picked != null).ToList();
            bool allOrdinary = panels.Count > 0 && panels.Count == _selection.Count && panels.All(picked => !picked.Data.IsGate);
            bool multiple = allOrdinary && _selection.Count > 1;
            bool moveTogether = multiple && CanMoveTogether(panels);
            bool postPair = _selection.Count == 2 && _selection.All(pick => pick.Post != null) &&
                _selection[0].Owner.Id == _selection[1].Owner.Id;

            _move.Enabled = edit && (_placement != null || post != null || panel != null || moveTogether);
            _move.Text = _placement != null ? "结束移动" : post != null ? "移动立柱" : "移动所选";
            _autoCorners.Enabled = _active && _placement == null;
            _moveRow.Enabled = free && panel != null && !gate;
            _snapMove.Enabled = _placement == null;
            _gate.Enabled = free && (!gate || panel.IsDoubleGate && !panel.Data.IsOpen);
            _gate.Visible = panel != null && (!gate || panel.IsDoubleGate);
            _repeatCopy.Visible = free && _copyStep != null && _copyKeys == SelectionKeys;
            _doubleTool.Button.Text = gate ? "更换门型" : "更多门型";
            _convert.Text = gate ? "更换门型" : "转为门";
            _swing.Visible = _checkGate.Visible = free && gate;
            _angleLabel.Visible = _opening.Visible = _applyAngle.Visible = free && gate && !panel.Slides;
            if (gate && !panel.Slides)
            {
                _loadingOpening = true;
                try
                {
                    _opening.Maximum = (decimal)panel.MaxAngle;
                    _opening.Value = Math.Max(1, Math.Min(_opening.Maximum, (decimal)panel.Data.OpenAngle));
                }
                finally { _loadingOpening = false; }
            }
            _swing.Enabled = edit && gate;
            _swing.Text = panel?.Data.IsOpen == true ? "关闭门" : "打开门";
            _extend.Enabled = free && single?.Post != null;
            _extend.Visible = single?.Post != null;
            _fillGap.Visible = postPair;
            _gapPlan = null;
            string gapIssue = null;
            if (free && postPair)
            {
                try { _gapPlan = FencePlacement.PlanPostGap(_selection[0].Post, _selection[1].Post, _cornerStyle(), _log); }
                catch (Exception ex) { gapIssue = ex.Message; }
            }
            _fillGap.Enabled = _gapPlan != null;
            _restorePanel.Visible = free && gate;
            _restorePanel.Enabled = free && gate;
            _delete.Enabled = edit && panels.Count > 0;
            _delete.Visible = free && panels.Count > 0;
            _deleteUnusedPosts.Enabled = _active && _placement == null;
            _delete.Text = _selection.Count > 1 && panels.Count > 0 ? $"删除所选（{panels.Count}）" : gate ? "删除门" : "删除网片";
            _offsetAxes.Enabled = _offsetValueRow.Enabled = edit && (_placement != null || post != null || panel != null || moveTogether);
            UpdateOffsetHint();
            if (singleGate) _side.SecondSelected = panel.Data.HingeRight;
            _singleTool.Button.Text = singleGate ? "铰链位置" : "单开门";
            _sideApply.Visible = singleGate;
            _sideApply.Enabled = singleGate && !panel.Data.IsOpen;
            _side.Enabled = !singleGate || !panel.Data.IsOpen;
            _sideHint.Text = singleGate && panel.Data.IsOpen ? "关门后可切换铰链端" : "";
            _markSingle.Visible = free && gate && !panel.IsDoubleGate && !panel.Data.MarkRed;
            _markDouble.Visible = free && panel?.IsDoubleGate == true;
            _markDouble.Checked = panel?.IsDoubleGate == true && panel.Data.MarkRed;
            _postAdjustment = null;
            _postGround = null;
            _postHeight = null;
            if (edit && post != null)
            {
                try
                {
                    FencePanelEdit.TryPost(post, out _, out _postGround);
                    _postHeight = FencePlacement.ReadPostHeight(post);
                    if (free) _postAdjustment = FencePlacement.ReadPostAdjustment(post, _log);
                }
                catch (Exception ex) { _log?.Invoke("[围栏编辑] 无法读取立柱状态：" + ex.Message); }
            }
            _heightLabel.Text = _height.AccessibleName = post == null ? "网片高度（mm）" : "立柱高度（mm）";
            if (edit && (_postHeight.HasValue || allOrdinary))
            {
                if (multiple && panels.Select(p => Math.Round(p.Data.Height, 2)).Distinct().Skip(1).Any())
                {
                    _height.ClearInput();
                    _heightLabel.Text = "高度混合（mm）";
                }
                else
                {
                    ShowValue(_height, _postHeight ?? panels[0].Data.Height);
                    _height.Text = _height.Value.ToString("F2", CultureInfo.CurrentCulture);
                }
            }
            SetRow(_postRow, _postAdjustment != null);
            if (_postAdjustment != null)
            {
                _postWidthLabel.Text = $"A 侧净宽（{_postAdjustment.Coordinate} 较小，mm）";
                ShowValue(_postWidth, _postAdjustment.A.GateWidth);
            }
            ShowOtherPostWidth();
            _widthLabel.Text = gate ? (panel.IsDoubleGate ? "门净宽（mm）" : "门宽（mm）") : "网片宽度（mm）";
            _applyWidth.Text = multiple ? "统一改宽" : "应用宽度";
            var widths = panels.Select(picked => picked.GateWidth).DefaultIfEmpty().ToArray();
            double minWidth = widths.Min(), maxWidth = widths.Max();
            bool mixedWidth = multiple && Math.Round(minWidth, 2) != Math.Round(maxWidth, 2);
            _canChangeWidth = edit && (allOrdinary || gate);
            _width.Enabled = _canChangeWidth;
            _widthNote.Text = mixedWidth ? "混合" : "";
            if (!_canChangeWidth || mixedWidth) _width.ClearInput();
            else
            {
                ShowValue(_width, minWidth);
                _width.Text = _width.Value.ToString("F2", CultureInfo.CurrentCulture);
            }
            RefreshWidthApply();
            SetRow(_widthRow, panel != null || multiple);
            if (_selection.Count > 0 && !_selectionInModeling)
                _status.Text = "已选围栏部件。请进入其所属资源的建模状态后编辑。";
            else if (panel != null)
            {
                TxVector c = panel.Center;
                string kind = panel.IsDoubleGate ? FenceDoubleGate.Names[(int)panel.Data.Kind] : gate ? "单开门" : "网片";
                _status.Text = $"{kind} · {minWidth:F2} × {panel.Data.Height:F2} mm" +
                    (singleGate ? (panel.Data.HingeRight ? " · 末端铰链" : " · 首端铰链") : "") +
                    (gate ? (panel.Data.IsOpen ? " · 开门" : " · 关门") : "") +
                    $"\n底边中心 X {c.X:F2}   Y {c.Y:F2}   Z {c.Z:F2} mm";
                if (free && gate)
                {
                    try
                    {
                        string state = panel.Slides ? $"{panel.CurrentAngle / 90:P0}" : $"{panel.CurrentAngle:F1}°";
                        _status.Text = $"{kind} · 宽 {minWidth:F1} mm · 开度 {state} · 拖门扇调节\n" +
                            (panel.Data.IsOpen ? "关门后可更换门型。 " : "") + FencePlacement.ReadGateLimits(_document, panel);
                    }
                    catch (Exception ex) { _log?.Invoke("[围栏编辑] 无法读取门的余量：" + ex.Message); }
                }
            }
            else if (post != null)
            {
                _status.Text = $"立柱 · {post.Name}" + (_postHeight.HasValue ? $" · 高 {_postHeight.Value:F2} mm" : "");
                if (_postGround != null)
                    _status.Text += $"\n柱脚中心 X {_postGround.X:F2}   Y {_postGround.Y:F2}   Z {_postGround.Z:F2} mm";
            }
            else if (_selection.Count == 0) _status.Text = _targetNeedsModeling
                ? "点击上方【进入建模】，然后在视口点选要编辑的部件。"
                : "点击【点选】，在当前工程拾取网片、门或立柱。";
            else if (postPair) _status.Text = _gapPlan == null ? gapIssue ?? "已选两根立柱。" :
                "点击【补网片】连接当前空段。\n" + _gapPlan.Summary;
            else if (!multiple)
            {
                int posts = _selection.Count - panels.Count;
                if (panels.Count == 0) _status.Text = $"已选 {posts} 根立柱。选一根可续画，选同一围栏的两根可补网片。";
                else if (posts > 0) _status.Text = $"已选{DescribePanels(panels)}、{posts} 根立柱。默认删除网片或门，保留立柱。";
                else _status.Text = $"已选{DescribePanels(panels)}。可批量删除，门的开合与门宽可单独调整。";
            }
            else
                _status.Text = $"已选 {panels.Count} 片 · " + (mixedWidth ? $"宽度混合 {minWidth:F2}–{maxWidth:F2} mm" : $"同宽 {minWidth:F2} mm") +
                    (moveTogether ? "" : "\n跨资源可统一改宽。移动时请选择同一资源的网片。");

            var tools = new List<EditTool>();
            if (multiple)
            {
                tools.Add(_arrangeTool);
                if (moveTogether) tools.Add(_doubleTool);
            }
            _heightTool.Button.Text = allOrdinary ? "高度与外观" : "高度";
            if (allOrdinary || _postHeight.HasValue) tools.Add(_heightTool);
            if (panel != null && (!panel.IsDoubleGate || !panel.Data.IsOpen)) tools.Add(_singleTool);
            if (panel != null && (!gate || !panel.Data.IsOpen)) tools.Add(_doubleTool);
            if (panel != null && !gate) tools.Add(_insertTool);
            if (post != null) tools.Add(_mergeTool);
            UpdateTools(tools, free);
            _actions.Visible = free && (panels.Count > 0 || single?.Post != null || postPair);
            if (free && _selectedTool == _doubleTool) RefreshDoublePlan();
            if (free && _selectedTool == _insertTool) RefreshInsertPlan();
            _mergePlan = null;
            if (free && _selectedTool == _mergeTool) RefreshMergePlan();
            WatchStructuralSelection(free && (postPair || _selectedTool == _mergeTool));
            if (free && (_gapPlan != null || _mergePlan != null)) _valuePreviewDirty = true;
        }

        private void RefreshWidthApply() => _applyWidth.Enabled =
            _canChangeWidth && _width.TryRead(out decimal width) && width > 0;

        private void UpdateTools(List<EditTool> tools, bool enabled)
        {
            _toolsBar.Visible = enabled && tools.Count > 0;
            _toolsBar.Enabled = enabled;
            if (!_availableTools.SequenceEqual(tools))
            {
                _availableTools = tools;
                if (!tools.Contains(_selectedTool)) _selectedTool = null;
                foreach (var tool in _tools) tool.Button.Visible = tools.Contains(tool);
            }
            ShowToolRows();
        }

        private void SelectTool(EditTool tool)
        {
            ClearValuePreview();
            _selectedTool = ReferenceEquals(_selectedTool, tool) ? null : tool;
            ShowToolRows();
            if (_selectedTool == _doubleTool) RefreshDoublePlan();
            if (_selectedTool == _doubleTool) QueueValuePreview(_doubleWidth);
            else if (_selectedTool == _insertTool)
            {
                RefreshInsertPlan();
                QueueValuePreview(_insertDistance);
            }
            else if (_selectedTool == _arrangeTool) QueueValuePreview(_gap);
            else if (_selectedTool == _mergeTool)
            {
                RefreshMergePlan();
                _valuePreviewDirty = _mergePlan != null;
            }
            if (SelectedPost != null) WatchStructuralSelection(_selectedTool == _mergeTool);
            RefreshHighlights();
        }

        private void ShowToolRows()
        {
            if (_selectedTool == _heightTool && _toolsBar.Enabled && SelectedPost == null)
            {
                _clearance.ClearInput();
                try
                {
                    var values = FencePlacement.ReadClearances(_selection.Select(p => p.Panel)).Select(x => Math.Round(x, 2)).Distinct().Take(2).ToList();
                    if (values.Count == 1 && values[0] >= 0)
                    {
                        ShowValue(_clearance, values[0]);
                        _clearance.Text = _clearance.Value.ToString("F2", CultureInfo.CurrentCulture);
                    }
                    _tips.SetToolTip(_clearance, values.Count > 1 ? "多种离地间隙，输入新值统一调整" : "网片下沿到柱脚基准面的高度");
                }
                catch (Exception ex) { _tips.SetToolTip(_clearance, ex.Message); }
            }
            foreach (var tool in _tools)
            {
                bool open = _toolsBar.Enabled && ReferenceEquals(tool, _selectedTool);
                if (tool.Button is FormUiKit.FlatColorButton button)
                    button.BorderColor = open ? FormUiKit.Theme.ClrAccent : FormUiKit.Theme.BtnBorder;
                tool.Button.AccessibleDescription = open ? "已展开，按此收起" : "显示设置";
                foreach (var row in tool.Rows) SetRow(row, open && (row != _heightAnchor.Parent && row != _clearance.Parent || SelectedPost == null));
            }
        }

        private bool CanEditSelection() => _selection.Count > 0 &&
            _selection.All(pick => FencePanelEdit.InModeling(pick.Owner));

        private static bool CanMoveTogether(IReadOnlyList<FencePanelEdit> panels) =>
            panels.All(panel => !panel.Data.IsGate && panel.Owner.Id == panels[0].Owner.Id);

        private static string DescribePanels(IReadOnlyList<FencePanelEdit> panels)
        {
            int gates = panels.Count(panel => panel.Data.IsGate);
            int meshes = panels.Count - gates;
            return gates == 0 ? $" {meshes} 片网片" : meshes == 0 ? $" {gates} 樘门" : $" {meshes} 片网片、{gates} 樘门";
        }

        private void SetArrangeAnchor()
        {
            _pieces.GetCurrentCell(out int row, out _);
            if (row < 0 || row >= _selection.Count)
            {
                _status.Text = "请先点选列表中要固定的网片行，再点击【设为基准】。";
                return;
            }
            var ordered = _selection.ToList();
            var anchor = ordered[row];
            ordered.RemoveAt(row);
            ordered.Insert(0, anchor);
            SetSelection(ordered);
            _pieces.SetCurrentCell(0, 0);
            _arrangeAnchor.Text = "已设第 1 项为基准";
            if (_selectedTool == _arrangeTool) QueueValuePreview(_gap);
        }

        private void RefreshDoublePlan()
        {
            string summary = $"已选 {_selection.Count} 片";
            string selection = string.Join("\n", _selection.Select(pick => pick.Key).OrderBy(key => key, StringComparer.Ordinal));
            try
            {
                var plan = new FenceDoubleGate(_selection.Select(pick => pick.Source), _log, SelectedKind);
                _convert.Enabled = _red.Enabled = _doubleWidth.Enabled = true;
                if (_doubleSelection != selection)
                {
                    ShowValue(_doubleWidth, plan.MaxClearWidth);
                    if (_selection.Count == 1 && _selection[0].Panel?.Data.IsGate == true)
                        _red.Checked = _selection[0].Panel.Data.MarkRed;
                }
                _doubleSelection = selection;
                _status.Text = summary + $"\n{_gateKind.Text} · 净宽 {plan.MinClearWidth:F2}–{plan.MaxClearWidth:F2} mm" +
                    (FenceDoubleGate.SingleSlide(SelectedKind) ? "\n左开沿首端收门，右开沿末端收门。请预留一倍门框宽度。" :
                    SelectedKind == GateKind.Sliding ? "\n导轨总长为门框全宽的两倍，请预留两侧收门空间。" : "");
            }
            catch (Exception ex)
            {
                _convert.Enabled = _red.Enabled = _doubleWidth.Enabled = false;
                _doubleSelection = null;
                _status.Text = summary + "\n组合门：" + ex.Message;
                if (!(ex is InvalidOperationException)) _log?.Invoke("[围栏编辑] 无法检查组合门条件：" + ex);
            }
        }

        private void StartPlacement(bool wholeRow)
        {
            var post = SelectedPost;
            if (!_active || _closed || _editing || _placement != null || !CanEditSelection() ||
                (wholeRow && (_selection.Count != 1 || post != null)) ||
                (post == null && _selection.Any(pick => pick.Panel == null))) return;
            try
            {
                EnsureDocument();
                void Status(string message)
                {
                    _status.Text = (wholeRow ? "整排 · " : "") + message +
                        (post == null ? "\n亮线移动 · 淡线联动" : "\n淡线显示相连网片");
                    ClearHighlights();
                    _movementHighlightDirty = true;
                }
                FencePlacement placement;
                if (post != null) placement = new FencePlacement(_document, post, Status, NotifyEdited, _log);
                else
                {
                    var panels = ReadPanels();
                    if (panels.Count > 1 && !CanMoveTogether(panels))
                        throw new InvalidOperationException("请选择同一资源内的普通网片一起移动。");
                    placement = new FencePlacement(_document, panels, wholeRow, Status, NotifyEdited, _log);
                }
                ClearHighlights();
                ClearValuePreview();
                placement.SnapEnabled = _snapMove.Checked;
                _placement = placement;
                placement.OffsetChanged += RefreshPlacementOffset;
                ResetOffsetInputs();
                PickFocus.SetSuspended(_pieces, true);
                RefreshActions();
                _placement.Show(post == null && (_autoCorners.Checked || _placement.MovesGate) ? _cornerStyle() : null, _trackReplacement);
                RefreshHighlights();
            }
            catch (Exception ex) { StopPlacement(); ActivatePicker(); ShowError(ex); }
        }

        private void StopPlacement()
        {
            if (_placement == null) return;
            var placement = _placement;
            _placement = null;
            placement.OffsetChanged -= RefreshPlacementOffset;
            try { placement.Dispose(); }
            catch (Exception ex) { _log?.Invoke("[围栏移动] 无法关闭操纵器：" + ex.Message); }
            if (_closed) return;
            ResetOffsetInputs();
            ClearValuePreview();
            PickFocus.SetSuspended(_pieces, false);
            ReloadSelection();
        }

        private void ReloadSelection()
        {
            var items = new List<Pick>();
            foreach (var pick in _selection)
            {
                try
                {
                    var source = pick.Source.IsValid() ? pick.Source : _document.GetObjectById(pick.Key);
                    if (source?.IsValid() != true) continue;
                    var refreshed = ReadPick(source);
                    if (pick.Item.IsValid()) refreshed.Item = pick.Item;
                    items.Add(refreshed);
                }
                catch (Exception ex) { _log?.Invoke("[围栏编辑] 无法重新读取选取项：" + ex.Message); }
            }
            SetSceneSelection(items);
        }

        private void SetSceneSelection(IEnumerable<Pick> items)
        {
            _readingSceneSelection = true;
            try { SetSelection(items); }
            finally { _readingSceneSelection = false; }
        }

        private ITxObject FindScenePick(string id)
        {
            try
            {
                var item = _document.GetObjectById(id);
                return item?.IsValid() == true ? item : null;
            }
            catch (Exception ex) when (ex is TxInvalidObjectException || ex is NullReferenceException) { return null; }
        }

        private bool RefreshReplacedSelection()
        {
            var current = _selection.Select(pick => pick.Key).ToArray();
            bool Exists(string id) => FindScenePick(id) != null;
            foreach (var change in _selectionChanges.AsEnumerable().Reverse())
            {
                string[] target = null;
                if (current.SequenceEqual(change.After) &&
                    ((change.Removed.Length > 0 && change.Removed.All(Exists)) || change.Added.Any(id => !Exists(id))))
                    target = change.Before;
                else if (current.SequenceEqual(change.Before) &&
                    ((change.Added.Length > 0 && change.Added.All(Exists)) || change.Removed.Any(id => !Exists(id))))
                    target = change.After;
                if (target == null) continue;
                var objects = target.Select(FindScenePick).ToList();
                if (objects.Any(item => item == null)) continue;
                try
                {
                    var picks = objects.Select(ReadPick).ToList();
                    StopPlacement();
                    ClearValuePreview();
                    SetSceneSelection(picks);
                    ActivatePicker();
                    NotifyEdited(null);
                    return true;
                }
                catch (Exception ex) { _log?.Invoke("[围栏编辑] 回读撤销或重做后的选择失败：" + ex.Message); }
            }
            return false;
        }

        private void ReadExternalSceneChange()
        {
            if (_editing || _syncing || _pickQueued || (_selection.Count == 0 && _selectionChanges.Count == 0)) return;
            int now = Environment.TickCount;
            if (unchecked(now - _lastSceneCheck) < 250) return;
            _lastSceneCheck = now;
            if (RefreshReplacedSelection() || _selection.Count == 0) return;
            if (CanEditSelection() != _selectionInModeling)
            {
                ReloadSceneBaseline();
                return;
            }
            bool changed;
            try
            {
                changed = _placement?.SceneChanged() ?? _selection.Any(pick => !pick.Source.IsValid() ||
                    pick.Panel?.SceneBaselineChanged() == true);
                if (!changed && _placement == null && _postHeight.HasValue && _postGround != null && SelectedPost is TxSolid post)
                {
                    changed = !FencePanelEdit.TryPost(post, out _, out TxVector ground) ||
                        FencePanelEdit.Length(ground, _postGround) > 0.005 || Math.Abs(ground.Z - _postGround.Z) > 0.005 ||
                        Math.Abs(FencePlacement.ReadPostHeight(post) - _postHeight.Value) > 0.005;
                }
                if (!changed && _postAdjustment != null)
                    changed = _postAdjustment.A.SceneBaselineChanged() || _postAdjustment.B.SceneBaselineChanged();
                if (!changed && _structuralScene != null)
                    changed = !_structuralScene.IsCurrent(FencePanelEdit.Owned<TxSolid>(_selection[0].Owner)) ||
                        _structuralHeights.Any(item => !item.Key.IsValid() ||
                            Math.Abs(FencePlacement.ReadPostHeight(item.Key) - item.Value) > 0.005);
            }
            catch (Exception ex)
            {
                _log?.Invoke("[围栏编辑] 无法检查场景变化：" + ex.Message);
                changed = true;
            }
            if (changed) ReloadSceneBaseline();
        }

        private void WatchStructuralSelection(bool enabled)
        {
            _structuralScene = null;
            _structuralHeights.Clear();
            if (!enabled || _selection.Count == 0) return;
            try
            {
                var owner = _selection[0].Owner;
                _structuralScene = new FenceSceneBaseline(owner, FencePanelEdit.Owned<TxSolid>(owner), null);
                foreach (var pick in _selection.Where(item => item.Post != null))
                    _structuralHeights[pick.Post] = FencePlacement.ReadPostHeight(pick.Post);
            }
            catch (Exception ex) { _log?.Invoke("[围栏编辑] 无法观察柱间区段：" + ex.Message); }
        }

        private void ReloadSceneBaseline()
        {
            ClearValuePreview();
            if (_placement == null) ReloadSelection();
            else
            {
                StopPlacement();
                ActivatePicker();
            }
            if (_selection.Any(pick => pick.Panel != null))
                _status.Text += "\n已按场景几何重新读取基线，可继续编辑。";
            NotifyEdited(null);
        }

        private void NotifyEdited(FencePanelEdit panel)
        {
            _panelEdited(panel);
        }

        private void Run(string title, Action operation, Func<string> result = null)
        {
            if (!_active || _editing || _closed) return;
            StopPlacement();
            var before = _selection.Select(pick => pick.Key).ToArray();
            _editing = true;
            _pickRevision++;
            _pendingPicks.Clear();
            ClearHighlights();
            ClearValuePreview();
            Exception error = null;
            try
            {
                EnsureDocument();
                foreach (var pick in _selection) FencePanelEdit.RequireModeling(pick.Owner);
                using (var undo = SceneUndoScope.Begin(_document, title))
                {
                    undo.EnsureDocument();
                    operation();
                }
            }
            catch (Exception ex) { error = ex; }
            finally { _editing = false; }
            if (_closed) return;
            if (CurrentDocument())
            {
                try { TxApplication.RefreshDisplay(); }
                catch (Exception ex) { _log?.Invoke("[围栏编辑] 场景刷新失败：" + ex.Message); }
            }
            ReloadSelection();
            if (error == null && CurrentDocument())
            {
                var after = _selection.Select(pick => pick.Key).ToArray();
                if (!before.SequenceEqual(after))
                    _selectionChanges.Add(new SelectionChange
                    {
                        Before = before, After = after, Added = after.Except(before).ToArray(),
                        Removed = before.Where(id => FindScenePick(id) == null).ToArray()
                    });
            }
            ActivatePicker();
            if (error == null) _status.Text = (result?.Invoke() ?? title + "已完成") + "。Ctrl+Z 撤销。\n" + _status.Text;
            else ShowError(error);
        }

        private void EditSingle(string title, Action<FencePanelEdit> operation, Func<string> result = null)
        {
            if (_selection.Count != 1) return;
            Run(title, () =>
            {
                var panel = FencePanelEdit.Resolve(_selection[0].Source);
                FencePanelEdit.SetEditingScope(panel.Owner);
                operation(panel);
                NotifyEdited(panel);
            }, result);
        }

        private void ChangeOpening(bool apply)
        {
            double angle = (double)_opening.Value;
            bool check = _checkGate.Checked;
            EditSingle("调整门开合", panel => panel.SetOpening(apply || !panel.Data.IsOpen, angle, check, _log),
                () => check ? "门扇已到位，采样未发现外部干涉" : "门扇已到位，未检测干涉");
        }

        private void ConvertSingle()
        {
            bool hingeRight = _side.SecondSelected;
            if (_selection.Count == 1 && _selection[0].Panel?.IsDoubleGate == true)
            {
                ReplaceWithPanel(hingeRight);
                return;
            }
            bool marked = false;
            EditSingle("转为单开门", panel =>
            {
                panel.MakeGate(hingeRight, _log);
                marked = panel.Data.MarkRed;
            }, () => marked ? "已转为单开门" : "已转为单开门。PS 未能标红，可用【标为红色】重试");
        }

        private void RestorePanel() => ReplaceWithPanel(null);

        private void ReplaceWithPanel(bool? hingeRight)
        {
            if (_selection.Count != 1 || _selection[0].Panel?.Data.IsGate != true) return;
            Run(hingeRight.HasValue ? "转为单开门" : "恢复为网片", () =>
            {
                var gate = FencePanelEdit.Resolve(_selection[0].Source);
                var track = _trackReplacement?.Invoke(gate.Solids);
                var panel = FencePlacement.RestoreGatePanel(gate, _cornerStyle(), _log, out var created, hingeRight);
                track?.Invoke(created);
                NotifyEdited(panel);
                SetSelection(new[] { ReadPick(panel.Solids[0]) });
            }, () => hingeRight.HasValue ? "已更换为单开门" : "已在当前门洞恢复普通网片");
        }

        private void FillGap()
        {
            if (_selection.Count != 2 || _selection.Any(pick => pick.Post == null)) return;
            Run("两柱间补网片", () =>
            {
                var posts = _selection.Select(pick => pick.Post).ToList();
                var track = _trackReplacement?.Invoke(posts);
                var panels = FencePlacement.FillPostGap(posts[0], posts[1], _cornerStyle(), _log, out var created);
                track?.Invoke(created);
                foreach (var panel in panels) NotifyEdited(panel);
                SetCollectionMode(false);
                SetSelection(panels.Select(p => ReadPick(p.Solids[0])));
            }, () => "已连接两根立柱");
        }

        private void RefreshMergePlan()
        {
            _mergePlan = null;
            _mergeApply.Enabled = false;
            if (SelectedPost == null) return;
            try
            {
                _mergePlan = FencePlacement.PlanMerge(SelectedPost, _cornerStyle(), _log);
                _mergeHint.Text = $"合并净宽 {FencePanelEdit.Length(_mergePlan.Start, _mergePlan.End):F2} mm · 移除中间柱及其底板";
                _mergeApply.Enabled = true;
            }
            catch (Exception ex) { _mergeHint.Text = ex.Message; }
        }

        private void MergePanels()
        {
            var post = SelectedPost;
            if (post == null || _mergePlan == null) return;
            Run("合并两片网片", () =>
            {
                var panel = FencePlacement.MergePanels(post, _cornerStyle(), _log, _trackReplacement);
                NotifyEdited(panel);
                SetSelection(new[] { ReadPick(panel.Solids[0]) });
            }, () => "已合并为一片网片");
        }

        private void ChangeHingeSide()
        {
            bool hingeRight = _side.SecondSelected;
            EditSingle("切换单开门铰链端", panel => panel.SetHingeSide(hingeRight, _log));
        }

        private bool OffsetGate => _placement?.MovesGate ??
            (_selection.Count == 1 && _selection[0].Panel?.Data.IsGate == true);

        private void UpdateOffsetHint()
        {
            bool gate = OffsetGate;
            bool post = SelectedPost != null;
            _offsetAxes.Visible = !gate && !post;
            _offsetYLabel.Visible = _offsetY.Visible = !gate;
            _offsetNote.Visible = gate || post;
            _offsetNote.Text = post ? "世界 XY" : "正值朝末端";
            _offsetXLabel.Text = gate ? "沿围栏（mm）" : "X（mm）";
            _offsetX.AccessibleName = gate ? "沿围栏位移（mm）" : "X 位移（mm）";
            string origin = _placement == null ? "相对当前位置" : "相对本次移动起点";
            _applyOffset.Text = _placement == null ? "应用位移" : "移动到目标";
            _applyOffset.AccessibleDescription = origin;
            _offsetAxes.AccessibleDescription = _offsetAxes.SecondSelected
                ? origin + "，正 X 朝末端，正 Y 朝左侧" : origin + "的世界坐标位移";
            _offsetX.AccessibleDescription = _offsetY.AccessibleDescription = origin + "的位移（mm）";
        }

        private static void WriteOffset(EditNumber input, double value)
        {
            decimal displayed = (decimal)Math.Round(Math.Max((double)input.Minimum, Math.Min((double)input.Maximum, value)), 2);
            input.Value = displayed;
            string text = displayed.ToString("F2", CultureInfo.CurrentCulture);
            if (input.Text != text) input.Text = text;
        }

        private void ResetOffsetInputs()
        {
            WriteOffset(_offsetX, 0);
            WriteOffset(_offsetY, 0);
        }

        private void RefreshPlacementOffset()
        {
            if (_closed || _placement == null) return;
            var offset = _placement.ReadOffset(_offsetAxes.SecondSelected);
            WriteOffset(_offsetX, offset.X);
            WriteOffset(_offsetY, offset.Y);
            if (_previewInput == _offsetX || _previewInput == _offsetY) ClearValuePreview();
            else InvalidateValuePreview();
        }

        private void SubmitOffset()
        {
            decimal y = 0;
            if (!_offsetX.TryRead(out decimal x) || !OffsetGate && !_offsetY.TryRead(out y)) return;
            ApplyOffset((double)x, (double)y, _offsetAxes.SecondSelected, ResetOffsetInputs);
        }

        private void ApplyOffset(double x, double y, bool fenceAxes, Action applied = null)
        {
            var placement = _placement;
            if (placement != null)
            {
                var input = _offsetY.ContainsFocus ? _offsetY : _offsetX;
                try
                {
                    placement.TranslateToOffset(x, y, fenceAxes);
                    RefreshPlacementOffset();
                    if (ReferenceEquals(_placement, placement) && input.CanFocus)
                    {
                        input.Focus();
                        input.Select(0, input.Text.Length);
                    }
                }
                catch (Exception ex)
                {
                    ClearValuePreview();
                    if (placement.NeedsBaselineReload) ReloadSceneBaseline();
                    ShowError(ex);
                }
                return;
            }
            if (Math.Abs(x) < 0.005 && Math.Abs(y) < 0.005) return;

            var post = SelectedPost;
            bool gate = OffsetGate;
            double movedX = 0, movedY = 0;
            Run(post != null ? "精确移动立柱" : gate ? "精确移动门" : "精确移动围栏", () =>
            {
                if (post != null)
                {
                    var delta = FencePlacement.MovePostBy(_document, post, new TxVector(x, y, 0), _log);
                    movedX = delta.X;
                    movedY = delta.Y;
                    NotifyEdited(null);
                    return;
                }
                var panels = ReadPanels();
                var first = panels[0];
                var before = first.Center;
                var shift = FencePlacement.TranslationVector(first, x, y, fenceAxes);
                if (gate)
                {
                    FencePanelEdit.SetEditingScope(first.Owner);
                    FencePlacement.MoveGateAlongFence(_document, first, x, _log, defaults: _cornerStyle(), track: _trackReplacement);
                }
                else
                {
                    if (!CanMoveTogether(panels)) throw new InvalidOperationException("请选择同一资源内的普通网片进行精确移动。");
                    FencePlacement.MoveBy(_document, panels, shift, _log, _autoCorners.Checked ? _cornerStyle() : null, _trackReplacement);
                }
                var after = first.Center;
                movedX = after.X - before.X;
                movedY = after.Y - before.Y;
                foreach (var panel in panels) NotifyEdited(panel);
            }, () =>
            {
                applied?.Invoke();
                return $"已移动 · 世界 ΔX {movedX:+0.00;-0.00;0} mm，ΔY {movedY:+0.00;-0.00;0} mm";
            });
        }

        private List<FencePanelEdit> ReadPanels() => _selection.Select(pick => FencePanelEdit.Resolve(pick.Source)).ToList();

        private void ApplyWidths()
        {
            if (!_canChangeWidth || !_width.TryRead(out decimal target) || target <= 0) return;
            double width = (double)target;
            if (_selection.Count == 1 && _selection[0].Panel?.Data.IsGate == true)
            {
                EditSingle("调整门宽", panel => FencePlacement.ResizeGate(_document, panel, width, _log));
                return;
            }
            Run("调整网片宽度", () =>
            {
                var panels = ReadPanels();
                FencePlacement.SetPanelWidths(_document, panels, width, _log);
                foreach (var panel in panels) NotifyEdited(panel);
            });
        }

        private void ApplyHeight()
        {
            if (_placement != null || _selection.Count == 0 || !_height.TryRead(out decimal target)) return;
            double applied = 0;
            if (SelectedPost is TxSolid post)
            {
                Run("调整立柱高度", () =>
                {
                    applied = FencePlacement.ResizePostHeight(post, (double)target, _log);
                    NotifyEdited(null);
                }, () => $"立柱高度 {applied:F2} mm");
                return;
            }
            if (_selection[0].Panel?.Data.IsGate != false) return;
            bool keepTop = !_heightAnchor.SecondSelected;
            if (_selection.Count > 1)
            {
                Run("统一网片高度", () =>
                {
                    var panels = ReadPanels();
                    FencePlacement.ApplyDimensions(panels, (double)target, keepTop, null, _log);
                    foreach (var item in panels) NotifyEdited(item);
                });
                return;
            }
            EditSingle("调整网片高度", panel => applied = FencePlacement.ResizePanelHeight(panel, (double)target, keepTop, _log),
                () => $"{(keepTop ? "固定顶端" : "固定底端")}，网片高度 {applied:F2} mm");
        }

        private void Align(FenceArrangementAxis direction)
        {
            _axis.SecondSelected = direction == FenceArrangementAxis.Y;
            Arrange(direction, null, FenceSpacingBasis.Centers);
        }

        private FenceArrangementAxis SpacingAxis => _axis.SecondSelected ? FenceArrangementAxis.Y : FenceArrangementAxis.X;
        private FenceSpacingBasis SpacingBasis => _spacingBasis.SecondSelected ? FenceSpacingBasis.OutsideEdges : FenceSpacingBasis.Centers;

        private void Arrange(FenceArrangementAxis direction, double? gap, FenceSpacingBasis basis)
        {
            string result = $"已沿世界 {direction} 轴对齐，{(direction == FenceArrangementAxis.X ? "Y" : "X")} 坐标与基准网片一致";
            Run(gap.HasValue ? $"设置世界 {direction} 向网片间距" : $"沿世界 {direction} 轴对齐网片", () =>
            {
                var panels = ReadPanels();
                var measured = FencePlacement.ArrangePanels(_document, panels, direction, gap, basis, _log);
                if (measured.Count > 0)
                {
                    string first = measured.Min().ToString("F2"), last = measured.Max().ToString("F2");
                    string distance = first == last ? first : first + "–" + last;
                    string kind = basis == FenceSpacingBasis.Centers ? "中心距" : "外缘净距";
                    result = $"世界 {direction} 轴回读的相邻{kind}为 {distance} mm";
                }
                foreach (var panel in panels) NotifyEdited(panel);
            }, () => result);
        }

        private void ConvertDouble()
        {
            if (!_doubleWidth.TryRead(out decimal target)) return;
            double width = (double)target;
            bool red = _red.Checked;
            Run("转换组合门", () =>
            {
                var plan = new FenceDoubleGate(_selection.Select(pick => pick.Source), _log, SelectedKind);
                var track = _trackReplacement?.Invoke(plan.ReplacedObjects);
                var gate = plan.Convert(width, red, _log, out var created);
                track?.Invoke(created);
                NotifyEdited(gate);
                SetCollectionMode(false);
                SetSelection(new[] { ReadPick(gate.Solids[0]) });
            });
        }

        private void DeletePanels()
        {
            var targets = _selection.Where(pick => pick.Panel != null).ToList();
            if (targets.Count == 0) return;
            string description = DescribePanels(targets.Select(pick => pick.Panel).ToList());
            bool removeUnusedPosts = _deleteUnusedPosts.Checked;
            string supports = removeUnusedPosts ? "失去全部连接的立柱和底板会一并删除。" :
                targets.Count > 1 ? "失去全部连接的共用中间立柱和底板会一并删除。" : "两端立柱及底板将保留。";
            if ((_selection.Count > 1 || removeUnusedPosts) && MessageBox.Show(this,
                $"将删除{description}。{supports}\n可在 PS 中按 Ctrl+Z 撤销本次删除。",
                "删除所选围栏", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            int posts = 0;
            Run("删除" + description, () =>
            {
                var panels = targets.Select(pick => FencePanelEdit.Resolve(pick.Source)).ToList();
                posts = FencePanelEdit.DeleteSelection(panels, _log, () => NotifyEdited(null), removeUnusedPosts);
            }, () => posts > 0 ? $"已删除{description}，并移除 {posts} 根立柱" : "已删除" + description);
        }

        private void RefreshInsertPlan()
        {
            var panel = _selection.Count == 1 ? _selection[0].Panel : null;
            _postInsertion = null;
            try
            {
                if (panel == null || panel.Data.IsGate) return;
                var plan = FencePlacement.PlanPostInsertion(panel, _cornerStyle(), _log);
                _postInsertion = plan;
                _insertDistance.Enabled = plan.CanSplit;
                if (plan.CanSplit) ShowValue(_insertDistance, Math.Max(plan.Minimum, Math.Min(plan.Maximum, Math.Round(plan.Span / 2, 2))));
                RefreshInsertHint();
            }
            catch (Exception ex)
            {
                _insertDistance.Enabled = _insertDistance.ApplyButton.Enabled = false;
                _insertHint.Text = ex.Message;
                _log?.Invoke("[围栏拆分] " + ex.Message);
            }
        }

        private void RefreshInsertHint()
        {
            var plan = _postInsertion;
            if (plan == null) return;
            bool valid = _insertDistance.TryRead(out decimal input) && plan.CanSplit &&
                (double)input >= plan.Minimum && (double)input <= plan.Maximum;
            _insertDistance.ApplyButton.Enabled = valid;
            if (valid)
            {
                double left = (double)input - plan.Inset, right = plan.Span - (double)input - plan.Inset;
                _insertHint.Text = $"{plan.RangeMessage} · 拆分净宽 {left:F2} / {right:F2} mm";
            }
            else _insertHint.Text = plan.RangeMessage;
        }

        private void InsertPost()
        {
            if (_selection.Count != 1 || _selection[0].Panel?.Data.IsGate != false || !_insertDistance.TryRead(out decimal target)) return;
            double distance = (double)target;
            Run("插入立柱并拆分网片", () =>
            {
                var panel = FencePanelEdit.Resolve(_selection[0].Source);
                var track = _trackReplacement?.Invoke(panel.Solids);
                var halves = FencePlacement.InsertPost(panel, distance, _cornerStyle(), _log, track);
                foreach (var half in halves) NotifyEdited(half);
                _selectedTool = null;
                SetSelection(halves.Select(half => ReadPick(half.Solids[0])));
            }, () => "已插入立柱并选中两片新网片");
        }

        private void MovePost()
        {
            var post = _postAdjustment?.Post;
            if (post == null || !_postWidth.TryRead(out decimal target)) return;
            Run("移动立柱并调整两侧净宽", () =>
            {
                var edit = FencePlacement.ReadPostAdjustment(post, _log);
                if (edit == null) throw new InvalidOperationException("此立柱当前未连接两片同向普通网片，请重新拾取。");
                FencePlacement.MovePostToWidth(_document, edit, (double)target, _log);
                NotifyEdited(edit.A);
                NotifyEdited(edit.B);
            });
        }

        private void ShowOtherPostWidth()
        {
            bool enabled = _postAdjustment != null;
            if (enabled)
            {
                double other = _postWidth.TryRead(out decimal target)
                    ? _postAdjustment.A.GateWidth + _postAdjustment.B.GateWidth - (double)target : double.NaN;
                _postOtherWidth.Text = double.IsNaN(other) ? "" : other > 0 ? $"B 侧将为 {other:F2} mm" : "B 侧宽度不足";
            }
            _postOtherWidth.Visible = enabled;
        }

        private void Extend()
        {
            try
            {
                EnsureDocument();
                if (_selection.Count != 1 || _selection[0].Post == null) return;
                FencePanelEdit.RequireModeling(_selection[0].Owner);
                _beginFromPost(_selection[0].Post);
            }
            catch (Exception ex) { ShowError(ex); }
        }

        private void QueueValuePreview(EditNumber input)
        {
            if (!_active || _closed || _editing || !input.Visible || !input.Enabled) return;
            bool refresh = (input == _opening) != (_previewInput == _opening);
            _previewInput = input;
            if (refresh) RefreshHighlights();
            _valuePreviewDirty = true;
        }

        private void InvalidateValuePreview()
        {
            if (_previewInput != null) _valuePreviewDirty = true;
        }

        private bool ClearValuePreview()
        {
            bool pending = _previewInput != null || _valuePreview != null;
            bool opening = _previewInput == _opening;
            _previewInput = null;
            if (opening && !_closed && _active && !_editing && _drag == null) RefreshHighlights();
            _valuePreviewDirty = false;
            ResetPreviewError();
            RemoveValuePreview();
            return pending;
        }

        private void RemoveValuePreview()
        {
            if (_valuePreview != null)
            {
                try { if (_valuePreview.IsValid()) _valuePreview.Delete(); }
                catch (Exception ex) { _log?.Invoke("[围栏预览] 无法清理：" + ex.Message); }
                finally { _valuePreview = null; }
            }
        }

        private void ResetPreviewError()
        {
            if (_previewError != null && _status.Text == _previewError) _status.Text = _statusBeforePreviewError;
            _previewError = _statusBeforePreviewError = null;
        }

        private void RefreshValuePreview()
        {
            _valuePreviewDirty = false;
            ResetPreviewError();
            var input = _previewInput;
            bool structure = input == null && (_gapPlan != null || (_selectedTool == _mergeTool && _mergePlan != null));
            decimal value = 0;
            if (!_active || !CurrentDocument() || !_selectionInModeling || (!structure &&
                (input?.Visible != true || !input.Enabled || !input.TryRead(out value))))
            {
                ClearValuePreview();
                return;
            }

            try
            {
                if (_valuePreview?.IsValid() != true)
                    _valuePreview = _document.PhysicalRoot.CreateManipulator(
                        new TxManipulatorCreationData("围栏数值预览", new TxTransformation()));
                _valuePreview.RemoveAllElements();
                var preview = new FenceViewport.EditPreview(_valuePreview);
                try
                {
                    if (structure) DrawStructuralPreview(preview);
                    else DrawValuePreview(input, (double)value, preview);
                }
                catch (FencePlacement.Constraint ex)
                {
                    _valuePreview.RemoveAllElements();
                    preview = new FenceViewport.EditPreview(_valuePreview);
                    foreach (var point in ex.Points) preview.Marker(point, FenceViewport.EditPreview.Removed, 28);
                    preview.Note = ex.Message;
                }
                if (preview.Note != null)
                {
                    _statusBeforePreviewError = _status.Text;
                    _status.Text = _previewError = "预览：" + preview.Note;
                }
                if (preview.HasElements) _valuePreview.Display();
                else RemoveValuePreview();
                TxApplication.ViewersManager.GraphicViewer?.Refresh();
            }
            catch (Exception ex)
            {
                ClearValuePreview();
                if (ex is InvalidOperationException)
                {
                    _previewInput = input;
                    _statusBeforePreviewError = _status.Text;
                    _status.Text = _previewError = "预览：" + ex.Message;
                }
                else _log?.Invoke("[围栏预览] " + ex.Message);
            }
        }

        private void DrawStructuralPreview(FenceViewport.EditPreview preview)
        {
            if (_gapPlan != null)
            {
                FencePlacement.PreviewFill(_gapPlan.Start, _gapPlan.End, _gapPlan.Style, preview);
                return;
            }
            if (_mergePlan == null) return;
            preview.Face(_mergePlan.Start, _mergePlan.End, _mergePlan.Style.MeshHeight, FenceViewport.EditPreview.Added);
            if (FencePanelEdit.TryPost(_mergePlan.Post, out _, out TxVector ground))
            {
                preview.Marker(ground, FenceViewport.EditPreview.Removed);
                var top = new TxVector(ground.X, ground.Y, _mergePlan.Start.Z + _mergePlan.Style.MeshHeight);
                preview.Marker(top, FenceViewport.EditPreview.Removed);
            }
        }

        private void DrawValuePreview(EditNumber input, double value, FenceViewport.EditPreview preview)
        {
            if (input == _offsetX || input == _offsetY)
            {
                decimal y = 0;
                if (!_offsetX.TryRead(out decimal x) || !OffsetGate && !_offsetY.TryRead(out y)) return;
                bool fenceAxes = _offsetAxes.SecondSelected;
                if (_placement != null)
                    _placement.PreviewOffset((double)x, (double)y, fenceAxes, preview);
                else if (x != 0 || y != 0)
                {
                    if (SelectedPost is TxSolid post)
                        FencePlacement.MovePostBy(_document, post, new TxVector((double)x, (double)y, 0), null, preview);
                    else
                    {
                        var panels = ReadPanels();
                        if (OffsetGate) FencePlacement.MoveGateAlongFence(_document, panels[0], (double)x, null, preview, _cornerStyle());
                        else FencePlacement.MoveBy(_document, panels, FencePlacement.TranslationVector(panels[0], (double)x, (double)y, fenceAxes),
                            null, _autoCorners.Checked ? _cornerStyle() : null, preview: preview);
                    }
                }
                return;
            }
            if (_placement != null && input != _width) return;
            if (input == _height && SelectedPost is TxSolid heightPost)
            {
                FencePlacement.ResizePostHeight(heightPost, value, null, preview);
                return;
            }
            if (input == _postWidth)
            {
                if (_postAdjustment != null) FencePlacement.MovePostToWidth(_document, _postAdjustment, value, null, preview);
                return;
            }
            if (input == _doubleWidth)
            {
                new FenceDoubleGate(_selection.Select(pick => pick.Source), null, SelectedKind).Preview(value, _red.Checked, preview);
                return;
            }

            var selected = ReadPanels();
            if (input == _opening) selected[0].DrawOpening(preview, value);
            else if (input == _height) FencePlacement.ApplyDimensions(selected, value, !_heightAnchor.SecondSelected, null, null, preview);
            else if (input == _clearance) FencePlacement.ApplyDimensions(selected, null, false, value, null, preview);
            else if (input == _width && selected.Count == 1 && selected[0].Data.IsGate)
                FencePlacement.ResizeGate(_document, selected[0], value, null, preview);
            else if (input == _width)
                FencePlacement.SetPanelWidths(_document, selected, value, null, preview);
            else if (input == _gap)
                FencePlacement.ArrangePanels(_document, selected, SpacingAxis, value, SpacingBasis, null, preview);
            else if (input == _insertDistance)
                FencePlacement.InsertPost(selected[0], value, _cornerStyle(), null, null, preview);
        }

        private void ClearHighlights()
        {
            foreach (var highlight in _highlights)
            {
                try { if (highlight.IsValid()) highlight.Delete(); }
                catch (Exception ex) { _log?.Invoke("[围栏编辑] 无法清理选片轮廓：" + ex.Message); }
            }
            _highlights.Clear();
        }

        private void RefreshHighlights()
        {
            ClearHighlights();
            _movementHighlightDirty = false;
            if (!_active || !CurrentDocument()) return;
            if (_placement != null)
            {
                void ShowScope(IEnumerable<FencePanelEdit> panels, bool linked)
                {
                    foreach (var panel in panels)
                    {
                        try { _highlights.Add(panel.Highlight(_document.PhysicalRoot, linked: linked)); }
                        catch (Exception ex) { _log?.Invoke("[围栏编辑] 移动轮廓不可用：" + ex.Message); }
                    }
                }
                ShowScope(_placement.LinkedPanels, linked: true);
                ShowScope(_placement.MovingPanels, linked: false);
                return;
            }
            foreach (var pick in _selection)
            {
                try
                {
                    if (pick.Panel == null)
                    {
                        HighlightBounds(pick.Post, pick.Key == _focusKey ? FenceViewport.EditPreview.Fixed : FenceViewport.EditPreview.Added);
                        continue;
                    }
                    if (_selection.Count == 1 && pick.Panel.Data.IsGate && _previewInput != _opening && _drag == null)
                    {
                        var overlay = _document.PhysicalRoot.CreateManipulator(new TxManipulatorCreationData("开门范围", new TxTransformation()));
                        _highlights.Add(overlay);
                        pick.Panel.DrawOpening(new FenceViewport.EditPreview(overlay), pick.Panel.Slides ? 90 : pick.Panel.Data.OpenAngle);
                        overlay.Display();
                    }
                    bool? hingeAtEnd = null;
                    if (_selection.Count == 1 && !pick.Panel.IsDoubleGate)
                    {
                        if (_side.ContainsFocus && _sideRow.Visible) hingeAtEnd = _side.SecondSelected;
                        else if (pick.Panel.Data.IsGate) hingeAtEnd = pick.Panel.Data.HingeRight;
                    }
                    bool anchor = _selectedTool == _arrangeTool ? ReferenceEquals(pick, _selection[0]) :
                        _selection.Count > 1 && _focusKey == pick.Key;
                    _highlights.Add(pick.Panel.Highlight(_document.PhysicalRoot, hingeAtEnd: hingeAtEnd, anchor: anchor));
                }
                catch (Exception ex) { _log?.Invoke("[围栏编辑] 选片轮廓不可用：" + ex.Message); }
            }
        }

        private void ShowError(Exception ex)
        {
            if (ex is FencePanelEdit.GateContact contact)
            {
                try { HighlightBounds(contact.Obstacle, FenceViewport.EditPreview.Removed); }
                catch (Exception highlightError) { _log?.Invoke("干涉对象定位失败：" + highlightError.Message); }
            }
            _status.Text = PickError(ex);
            _log?.Invoke("[围栏编辑] " + ex);
        }

        private static string PickError(Exception ex) => ex is NullReferenceException ?
            "PS 暂时无法读取该网片，请尝试拾取边框或网片组。" : ex.Message;

        private sealed class PieceValidator : ITxValidator
        {
            public bool IsValidObject(ITxObject obj, out string errorMessage)
            {
                errorMessage = "请选择围栏网片、门或立柱。";
                return obj == null || FencePanelEdit.IsCandidate(obj);
            }

            public bool IsValidText(string text, out string errorMessage)
            {
                errorMessage = "该名称没有唯一匹配的围栏对象，请从场景拾取。";
                return string.IsNullOrWhiteSpace(text) || GetObject(text) != null;
            }

            public ITxObject GetObject(string text)
            {
                if (string.IsNullOrWhiteSpace(text)) return null;
                var items = TxApplication.ActiveDocument?.GetObjectsByName(text);
                if (items == null) return null;
                var matches = items.Cast<ITxObject>().Where(FencePanelEdit.IsCandidate).Take(2).ToList();
                return matches.Count == 1 ? matches[0] : null;
            }

            public string GetText(ITxObject obj) => obj?.Name ?? string.Empty;
        }
    }
}
