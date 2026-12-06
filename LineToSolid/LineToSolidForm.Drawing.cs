using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.LineToSolid
{
    public partial class LineToSolidForm
    {
        private sealed class DrawnPath
        {
            public readonly List<TxVector> Nodes = new List<TxVector>();
            public bool Closed;
        }

        private const double MinimumSegmentLength = 0.001;
        private readonly List<DrawnPath> _draft = new List<DrawnPath>();
        private readonly Timer _sceneTimer = new Timer { Interval = 50 };
        private DrawnPath _activePath;
        private TxDocument _sceneDocument;
        private long _sceneGeneration;
        private bool _sceneKnown, _drawingActive, _frameInvalid, _pressed, _previewDirty = true;
        private int _drawnPathCount, _drawnSegmentCount;
        private double _drawnLength;
        private double _drawingZ;
        private Point? _cursorPixel;
        private TxGraphicViewer _viewer;
        private TxManipulator _preview;
        private IDisposable _escape;
        private TxFrameEditBoxCtrl _drawingFrame;
        private Label _drawingFrameLabel;
        private CheckBox _snap, _lockZ;
        private ComboBox _direction;
        private NumericUpDown _zValue;
        private bool _restoringZLock;
        private Button _start, _undoNode, _break, _closePath, _finish, _clear;
        private Label _drawingStatus;
        private string _drawingMessage, _previewMessage;

        private bool DrawingTabSelected => _sourceTabs.SelectedTab == _drawingPage;

        private void BuildDrawingPage()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(8), AutoScroll = true
            };
            PluginUiPolicy.AllowListScrolling(layout);
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            _drawingFrameLabel = new Label { Text = "空白处落点标高（默认世界 Z = 0）", AutoSize = true };
            AddDrawingRow(layout, _drawingFrameLabel);
            _drawingFrame = new TxFrameEditBoxCtrl
            {
                Dock = DockStyle.Top, Height = 28, Font = FormUiKit.BaseFont,
                ListenToPick = true, EnableRelativeToWorkingFrameCoordinates = false, AccessibleName = "参考标高"
            };
            PickFocus.Wire(_drawingFrame);
            _drawingFrame.ValidFrameSet += (s, e) => { _frameInvalid = false; DrawingChanged(); };
            _drawingFrame.InvalidFrameSet += (s, e) => { _frameInvalid = true; DrawingChanged(); };
            AddDrawingRow(layout, _drawingFrame);

            var options = NewDrawingRow();
            _snap = new CheckBox { Text = "吸附模型三维顶点和边", Checked = true, AutoSize = true };
            _direction = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 125, AccessibleName = "路线方向约束" };
            _direction.Items.AddRange(new object[] { "自由方向", "90° 正交", "45° 转向" });
            _direction.SelectedIndex = (int)RouteDirection.Free;
            _snap.CheckedChanged += (s, e) => DrawingChanged();
            _direction.SelectedIndexChanged += (s, e) => DrawingChanged();
            options.Controls.Add(_snap);
            options.Controls.Add(_direction);
            AddDrawingRow(layout, options);

            var elevation = NewDrawingRow();
            _lockZ = new CheckBox { Text = "固定路线 Z（mm）", AutoSize = true };
            _zValue = MkNud(0, -2000000000m, 2000000000m, 3);
            _zValue.Width = 110;
            _zValue.AccessibleName = "固定路线世界 Z";
            _lockZ.CheckedChanged += (s, e) => ChangeZLock();
            elevation.Controls.Add(_lockZ);
            elevation.Controls.Add(_zValue);
            AddDrawingRow(layout, elevation);

            var actions = NewDrawingRow();
            _start = NewActionButton("开始绘制", StartDrawing);
            _undoNode = NewActionButton("撤销末点", UndoNode);
            _break = NewActionButton("断开另起", BreakPath);
            _closePath = NewActionButton("闭合路径", ToggleClosed);
            _finish = NewActionButton("完成绘制", FinishDrawing);
            _clear = NewActionButton("清空草稿", ClearRouteDraft);
            actions.Controls.AddRange(new Control[] { _start, _undoNode, _break, _closePath, _finish, _clear });
            AddDrawingRow(layout, actions);

            BuildRouteEditingRows(layout);
            _drawingStatus = NewStatusLabel(92);
            AddDrawingRow(layout, _drawingStatus);
            _drawingPage.Controls.Add(layout);
        }

        private static FlowLayoutPanel NewDrawingRow() => new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty
        };

        private static void AddDrawingRow(TableLayoutPanel layout, Control control)
        {
            int row = layout.RowCount++;
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control, 0, row);
        }

        private static Label NewStatusLabel(int height) => new Label
        {
            Dock = DockStyle.Fill, Height = height, TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = SystemColors.ControlText
        };

        private static FormUiKit.FlatColorButton NewActionButton(string text, Action action, bool primary = false)
        {
            var button = new FormUiKit.FlatColorButton
            {
                Text = text, AutoSize = true, Height = 29, FlatStyle = FlatStyle.Flat,
                Padding = new Padding(5, 0, 5, 0), Font = FormUiKit.BaseFont,
                BgColor = primary ? FormUiKit.Theme.BtnPrimary : FormUiKit.Theme.BtnSecondary,
                BorderColor = FormUiKit.Theme.BtnBorder, HoverColor = FormUiKit.Theme.BtnHover,
                ForeColor = FormUiKit.Theme.BtnFore
            };
            button.Click += (s, e) => action();
            return button;
        }

        private void OnSourceChanged(object sender, EventArgs e)
        {
            if (_drawingActive) FinishDrawing();
            StopViewportEditor();
            RemovePreview();
            _previewMessage = null;
            _previewDirty = true;
            if (!DrawingTabSelected) _featuresDirty = true;
            UpdatePickerAvailability();
            UpdateWorkflowControls();
        }

        private void UpdatePickerAvailability()
        {
            PickFocus.SetSuspended(_featureGrid, DrawingTabSelected || _building);
            bool suspended = !DrawingTabSelected || _drawingActive || _viewportEditing || _building || _draft.Count > 0;
            PickFocus.SetSuspended(_drawingFrame, suspended || LockedZ.HasValue);
            PickFocus.SetSuspended(_savedResource, suspended);
        }

        private bool EnsureCurrentScene()
        {
            TxDocument document;
            long generation;
            try
            {
                document = TxApplication.ActiveDocument;
                generation = SceneUndoScope.DocumentGeneration;
            }
            catch (Exception ex)
            {
                StopDrawing();
                StopViewportEditor();
                _drawingMessage = "无法访问当前 PS 工程。" + ex.Message;
                _buildStatus.Text = _drawingMessage;
                UpdatePickerAvailability();
                UpdateWorkflowControls();
                return false;
            }

            if (_sceneKnown && generation == _sceneGeneration && Equals(document, _sceneDocument))
                return _sceneDocument != null;

            bool switched = _sceneKnown;
            ClearRouteDraft();
            _sceneDocument = document;
            _sceneGeneration = generation;
            _sceneKnown = true;
            _featuresDirty = true;
            if (switched)
            {
                _featurePaths.Clear();
                _featureSummary = null;
                _lastBatch = null;
                _lastGeneratedOwnerId = null;
                _frameInvalid = false;
                try
                {
                    _featureGrid.Objects = new TxObjectList();
                    _savedResource.Object = null;
                    _drawingFrame.SetLocation(new TxTransformation());
                }
                catch (Exception ex) { Log("[工程切换] " + ex.Message); }
                _buildStatus.Text = document == null ? "请先打开 PS 工程。" : "工程已切换，请在当前工程重新选择路径。";
            }
            else
            {
                _buildStatus.Text = document == null ? "请先打开 PS 工程。" : "确认路径和截面参数后生成。";
            }
            UpdatePickerAvailability();
            UpdateWorkflowControls();
            return !switched && document != null;
        }

        private void StartDrawing()
        {
            if (_building || _drawingActive || !EnsureCurrentScene()) return;
            try
            {
                if (_viewportEditing && _selectedHandle.HasValue)
                {
                    DrawnPath path = _draft[_selectedHandle.Value.PathIndex];
                    _activePath = path.Closed ? null : path;
                }
                StopViewportEditor();
                _selectedHandle = null;
                _editHistory.Clear();
                if (_draft.Count == 0)
                    _drawingZ = LockedZ ?? _drawingFrame.GetLocation()?.Translation.Z ?? 0;
                if (!ViewportDrawing.IsFinite(_drawingZ) || (_frameInvalid && _draft.Count == 0 && !LockedZ.HasValue))
                    throw new InvalidOperationException("请重新拾取有效的参考坐标系。");
                CaptureViewport();
                _drawingActive = true;
                DrawingChanged();
            }
            catch (Exception ex)
            {
                StopDrawing();
                DrawingChanged(ex.Message);
            }
        }

        private void StopDrawing()
        {
            if (!_drawingActive) return;
            _drawingActive = false;
            ReleaseViewport();
        }

        private void CaptureViewport()
        {
            _viewer = GetViewer() ?? throw new InvalidOperationException("当前工程的三维视口不可用。");
            if (!ViewportDrawing.TryBegin(this))
                throw new InvalidOperationException("请先完成另一个工具中的视口绘制。");
            try
            {
                _escape = PickFocus.ListenForHostEscape(this, HandleEscape);
                TxGraphicViewer.MouseMove += OnViewerMove;
                TxGraphicViewer.MouseDown += OnViewerDown;
                TxGraphicViewer.MouseUp += OnViewerUp;
                TxGraphicViewer.MouseDoubleClick += OnViewerDoubleClick;
            }
            catch
            {
                ReleaseViewport();
                throw;
            }
        }

        private void ReleaseViewport()
        {
            TxGraphicViewer.MouseMove -= OnViewerMove;
            TxGraphicViewer.MouseDown -= OnViewerDown;
            TxGraphicViewer.MouseUp -= OnViewerUp;
            TxGraphicViewer.MouseDoubleClick -= OnViewerDoubleClick;
            _escape?.Dispose();
            _escape = null;
            ViewportDrawing.End(this);
            _cursorPixel = null;
            _pressed = false;
            _previewDirty = true;
        }

        private void FinishDrawing()
        {
            DiscardSinglePoint();
            StopDrawing();
            DrawingChanged();
            StartViewportEditor();
        }

        private void BreakPath()
        {
            DiscardSinglePoint();
            _activePath = null;
            _cursorPixel = null;
            DrawingChanged();
        }

        private void DiscardSinglePoint()
        {
            if (_activePath == null || _activePath.Nodes.Count > 1) return;
            _draft.Remove(_activePath);
            _activePath = null;
        }

        private void ResetPaths()
        {
            StopDrawing();
            StopViewportEditor();
            RemovePreview();
            _selectedHandle = null;
            _editHistory.Clear();
            _draft.Clear();
            _activePath = null;
            _drawnPathCount = _drawnSegmentCount = 0;
            _drawnLength = 0;
            _drawingMessage = _previewMessage = null;
            _previewDirty = true;
        }

        private void UndoNode()
        {
            _selectedHandle = null;
            _editHistory.Clear();
            var path = _activePath ?? _draft.LastOrDefault();
            if (path == null) return;
            path.Closed = false;
            path.Nodes.RemoveAt(path.Nodes.Count - 1);
            _activePath = path;
            if (path.Nodes.Count == 0)
            {
                _draft.Remove(path);
                _activePath = null;
            }
            DrawingChanged();
        }

        private void ToggleClosed()
        {
            var path = _activePath ?? _draft.LastOrDefault();
            if (path == null || path.Nodes.Count < 3) return;
            _selectedHandle = null;
            _editHistory.Clear();
            if (!path.Closed && !UsableSegment(path.Nodes.Last(), path.Nodes[0]))
            {
                if (path.Nodes.Count == 3)
                {
                    DrawingChanged("闭合路径至少需要三个节点，请撤销末点并继续绘制。");
                    return;
                }
                path.Nodes.RemoveAt(path.Nodes.Count - 1);
            }
            path.Closed = !path.Closed;
            _activePath = path.Closed ? null : path;
            _cursorPixel = null;
            DrawingChanged();
        }

        private static TxGraphicViewer GetViewer()
        {
            var manager = TxApplication.ViewersManager;
            return manager?.GetActiveViewer() as TxGraphicViewer ?? manager?.GraphicViewer;
        }

        private bool InDrawingViewer()
        {
            if (InvokeRequired || !(_drawingActive || _viewportEditing) || !DrawingTabSelected || !EnsureCurrentScene()) return false;
            var viewer = GetViewer();
            if (viewer == null) return false;
            if (_viewer == null || viewer.InstanceIndex != _viewer.InstanceIndex)
            {
                _viewer = viewer;
                _cursorPixel = null;
                _pressed = false;
                EndRouteDrag(cancel: true);
                _hoverHandle = null;
                _overlayDirty = true;
            }
            return true;
        }

        private void OnViewerMove(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (!InDrawingViewer()) return;
            bool navigating = (Control.MouseButtons & (MouseButtons.Middle | MouseButtons.Right)) != MouseButtons.None;
            Point? pixel = !navigating && Control.ModifierKeys == Keys.None ? new Point(e.X, e.Y) : (Point?)null;
            if (_viewportEditing)
            {
                if (_drag != null && !pixel.HasValue) EndRouteDrag(cancel: true);
                if (_drag != null) e.Handled = true;
                _editPixel = pixel;
                if (!pixel.HasValue && _hoverHandle.HasValue)
                {
                    _hoverHandle = null;
                    _overlayDirty = true;
                }
                return;
            }
            if (_cursorPixel == pixel) return;
            _cursorPixel = pixel;
            _drawingMessage = null;
            _previewDirty = true;
        }

        private void OnViewerDown(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || Control.ModifierKeys != Keys.None || !InDrawingViewer()) return;
            if (_viewportEditing)
            {
                if (EditMouseDown(new Point(e.X, e.Y))) e.Handled = _pressed = true;
                return;
            }
            e.Handled = _pressed = true;
            _cursorPixel = null;
            try
            {
                TxVector point = DrawingPoint(new Point(e.X, e.Y));
                if (point == null)
                {
                    DrawingChanged("当前位置无法投影到参考标高，请旋转视角或吸附模型。");
                    return;
                }
                if (_activePath != null && !UsableSegment(_activePath.Nodes.Last(), point))
                {
                    DrawingChanged("当前线段太短，请在离末点更远的位置落点。");
                    return;
                }
                if (_activePath == null)
                {
                    _activePath = new DrawnPath();
                    _draft.Add(_activePath);
                }
                _activePath.Nodes.Add(point);
                DrawingChanged();
            }
            catch (Exception ex) { DrawingChanged("无法读取视口坐标。" + ex.Message); }
        }

        private void OnViewerUp(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !_pressed || InvokeRequired) return;
            _pressed = false;
            e.Handled = true;
            if (_viewportEditing)
            {
                if (InDrawingViewer() && _drag != null) DragTo(new Point(e.X, e.Y));
                EndRouteDrag(cancel: false);
            }
        }

        private void OnViewerDoubleClick(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (!_drawingActive || e.Button != MouseButtons.Left || Control.ModifierKeys != Keys.None ||
                _activePath == null || _activePath.Nodes.Count < 2 || !InDrawingViewer()) return;
            e.Handled = true;
            FinishDrawing();
        }

        private bool HandleEscape()
        {
            if (_viewportEditing)
            {
                if (_drag != null) EndRouteDrag(cancel: true);
                else if (_selectedHandle.HasValue) SelectHandle(null);
                else return false;
                return true;
            }
            if (!_drawingActive || !EnsureCurrentScene()) return false;
            BreakPath();
            return true;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
            (keyData == Keys.Escape && HandleEscape()) || base.ProcessCmdKey(ref msg, keyData);

        protected override bool ProcessDialogKey(Keys keyData) =>
            (keyData == Keys.Escape && HandleEscape()) || base.ProcessDialogKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyData == Keys.Escape && HandleEscape())
            {
                e.Handled = e.SuppressKeyPress = true;
                return;
            }
            base.OnKeyDown(e);
        }

        private TxVector DrawingPoint(Point pixel)
        {
            double? z = LockedZ;
            var point = ViewportDrawing.PointOnGround(_viewer, pixel, z ?? _drawingZ, _snap.Checked, keepSnapElevation: !z.HasValue);
            if (point == null) return null;
            var candidate = RouteConstraints.AtElevation(RouteVectors.Point(point), z);
            if (_activePath == null || Direction == RouteDirection.Free) return RouteVectors.Vector(candidate);
            int last = _activePath.Nodes.Count - 1;
            var anchor = RouteVectors.Point(_activePath.Nodes[last]);
            var incoming = last > 0 ? anchor - RouteVectors.Point(_activePath.Nodes[last - 1]) : default;
            return RouteVectors.Vector(RouteConstraints.AtElevation(anchor + RouteConstraints.Guide(candidate - anchor, Direction, incoming), z));
        }

        private RouteDirection Direction => (RouteDirection)_direction.SelectedIndex;
        private double? LockedZ => _lockZ?.Checked == true ? (double?)_zValue.Value : null;

        private void RestoreZLock(bool locked, double value)
        {
            _restoringZLock = true;
            try
            {
                SetNumeric(_zValue, value);
                _lockZ.Checked = locked;
            }
            finally { _restoringZLock = false; }
        }

        private void ChangeZLock()
        {
            if (_restoringZLock) return;
            double? z = LockedZ;
            if (z.HasValue && _draft.Any(path => path.Nodes.Any(node => Math.Abs(node.Z - z.Value) > 1e-8)))
            {
                var undo = CaptureRouteEdit(false);
                foreach (var path in _draft)
                    for (int i = 0; i < path.Nodes.Count; i++)
                        path.Nodes[i] = RouteVectors.Vector(RouteConstraints.AtElevation(RouteVectors.Point(path.Nodes[i]), z));
                if (!DraftSegmentsValid())
                {
                    undo();
                    EditChanged("固定标高会使竖直段或相邻节点重合，请先调整路线。");
                    return;
                }
                _editHistory.Push(undo);
                _drawingZ = z.Value;
                EditChanged($"当前路线已固定在世界 Z = {z.Value:F3} mm。");
                return;
            }
            DrawingChanged();
        }

        private static bool UsableSegment(TxVector start, TxVector end)
        {
            double x = end.X - start.X, y = end.Y - start.Y, z = end.Z - start.Z;
            double squared = x * x + y * y + z * z;
            return ViewportDrawing.IsFinite(squared) && squared >= MinimumSegmentLength * MinimumSegmentLength;
        }

        private List<GeometryPath> DrawingPaths(TxVector cursor, out LineSegment cursorSegment)
        {
            cursorSegment = null;
            var paths = new List<GeometryPath>(_draft.Count);
            foreach (var path in _draft)
            {
                var segments = new List<LineSegment>();
                for (int i = 1; i < path.Nodes.Count; i++)
                    segments.Add(new LineSegment { Start = path.Nodes[i - 1], End = path.Nodes[i] });
                TxVector last = path.Nodes.Last();
                if (path.Closed)
                    segments.Add(new LineSegment { Start = last, End = path.Nodes[0] });
                else if (ReferenceEquals(path, _activePath) && cursor != null && UsableSegment(last, cursor))
                {
                    cursorSegment = new LineSegment { Start = last, End = cursor };
                    segments.Add(cursorSegment);
                }
                paths.Add(new GeometryPath(segments, path.Closed));
            }
            return paths;
        }

        private void UpdateScene(object sender, EventArgs e)
        {
            if (_building || !EnsureCurrentScene()) return;
            try
            {
                bool edited = UpdateEditOverlay();
                if (!DrawingTabSelected && _featuresDirty) RefreshSegmentInfo();
                if (!_previewDirty)
                {
                    if (edited) (GetViewer() ?? _viewer)?.Refresh();
                    return;
                }
                _previewDirty = false;
                _previewMessage = null;
                TxVector cursor = DrawingTabSelected && _drawingActive && _cursorPixel.HasValue
                    ? DrawingPoint(_cursorPixel.Value) : null;
                LineSegment cursorSegment = null;
                var paths = DrawingTabSelected ? DrawingPaths(cursor, out cursorSegment) : _featurePaths;
                int segments = paths.Sum(path => path.Segments.Count);
                if (segments == 0 && cursor == null && (!DrawingTabSelected || _draft.Count == 0))
                {
                    RemovePreview();
                    return;
                }
                if (_preview == null)
                    _preview = _sceneDocument.PhysicalRoot.CreateManipulator(
                        new TxManipulatorCreationData("TxTools 线槽、水管预览", new TxTransformation()));
                IEnumerable<TxVector> startPoints = DrawingTabSelected && !_viewportEditing
                    ? _draft.Select(path => path.Nodes[0]) : Enumerable.Empty<TxVector>();
                _previewMessage = GeometryPreview.Draw(_preview, paths, CollectOptions(), startPoints, cursor, cursorSegment);
                (GetViewer() ?? _viewer)?.Refresh();
            }
            catch (Exception ex)
            {
                _previewDirty = false;
                Log("[预览] " + ex.Message);
                RemovePreview();
                _previewMessage = "三维预览不可用。可根据已确认的路径继续生成。";
            }
            finally { UpdateWorkflowControls(); }
        }

        private void RemovePreview()
        {
            if (_preview == null) return;
            try { if (_preview.IsValid()) _preview.Delete(); }
            catch (Exception ex) { Log("[预览] 清理失败。" + ex.Message); }
            finally { _preview = null; }
        }

        private void DrawingChanged(string message = null)
        {
            _drawingMessage = message;
            _previewDirty = true;
            if (_btnBuild == null) return;
            var paths = DrawingPaths(null, out _);
            _drawnPathCount = paths.Count(path => path.Segments.Count > 0);
            _drawnSegmentCount = paths.Sum(path => path.Segments.Count);
            _drawnLength = paths.Sum(path => path.Segments.Sum(segment => segment.Length));
            UpdatePickerAvailability();
            UpdateWorkflowControls();
        }

        private void UpdateWorkflowControls()
        {
            if (_btnBuild == null || _routeMode == null) return;
            bool hasScene = _sceneDocument != null;
            bool drawing = DrawingTabSelected;
            bool hasDraft = _draft.Count > 0;
            var last = _activePath ?? _draft.LastOrDefault();
            _drawingFrame.Enabled = hasScene && !_building && !_drawingActive && !hasDraft && !LockedZ.HasValue;
            _drawingFrameLabel.Visible = _drawingFrame.Visible = !hasDraft && !_viewportEditing && !LockedZ.HasValue;
            _start.Enabled = hasScene && !_building && !_drawingActive && _drag == null && (!_frameInvalid || hasDraft || LockedZ.HasValue);
            _direction.Enabled = !_building && _drag == null;
            _lockZ.Enabled = !_building && _drag == null && (!_drawingActive || !hasDraft);
            _zValue.Enabled = _lockZ.Enabled && !LockedZ.HasValue;
            _start.Text = !hasDraft ? "开始绘制" : _activePath == null ? "绘制新路径" : "继续绘制";
            _undoNode.Visible = _break.Visible = _closePath.Visible = _finish.Visible = !_viewportEditing;
            _undoNode.Enabled = !_building && hasDraft;
            _break.Enabled = !_building && _drawingActive && _activePath != null;
            _closePath.Enabled = !_building && last?.Nodes.Count >= 3;
            _closePath.Text = last?.Closed == true ? "打开闭环" : "闭合路径";
            _finish.Enabled = _drawingActive;
            _clear.Text = _editingRoute == null ? "清空草稿" : "退出编辑";
            _clear.Enabled = !_building && _drag == null && (_drawingActive || hasDraft || _editingRoute != null);
            _resourceRow.Visible = !hasDraft && !_drawingActive && _editingRoute == null;
            _savedResource.Enabled = _loadRoute.Enabled = hasScene && !_building && !_drawingActive && !hasDraft && _editingRoute == null;
            _editTargetRow.Visible = _editingRoute?.Options.Mode == RouteMode.Both;
            _editTarget.Enabled = !_building && !_drawingActive && _drag == null;
            _editPoints.Visible = _drawnSegmentCount > 0 && !_drawingActive;
            _editPoints.Text = _viewportEditing ? "暂停视口编辑" : "编辑路线";
            _editPoints.Enabled = hasScene && !_building && !_drawingActive && _drag == null && _drawnSegmentCount > 0;
            _btnRefresh.Visible = !drawing;
            _btnRefresh.Enabled = hasScene && !_building;
            _btnBuild.Text = _editingRoute != null ? "原位更新" + EditTargetName
                : SelectedMode == RouteMode.Tray ? "生成线槽"
                : SelectedMode == RouteMode.Pipes ? "生成水管" : "生成线槽和水管";
            _btnBuild.Enabled = hasScene && !_building && !_drawingActive && _drag == null &&
                (drawing ? _drawnSegmentCount > 0 : _featurePaths.Count > 0);
            _btnCleanup.Enabled = hasScene && !_building && !_drawingActive && _drag == null && _editingRoute == null && _lastBatch?.Count > 0;
            _sourceTabs.Enabled = !_building;
            _tabs.Enabled = !_building;
            _generationModeRow.Visible = _editingRoute == null;
            _routeMode.Enabled = !_building;

            string instruction = _drawingMessage ?? (!hasScene ? "请先打开 PS 工程。"
                : _drawingActive
                    ? (_activePath == null ? "在当前 PS 三维视口左键选择起点。"
                        : "继续在视口左键落点。Esc 断开另起，双击或点击「完成绘制」结束。")
                    : _viewportEditing ? "在视口拖动节点或线段。选中直角节点可做 45° 倒角，Esc 可取消拖动。"
                    : _editingRoute != null ? $"可继续编辑或更新{EditTargetName}。"
                    : _drawnSegmentCount > 0 ? "确认路径和截面后生成，也可继续绘制或编辑路线。"
                    : _frameInvalid && !LockedZ.HasValue ? "请在当前 PS 工程重新拾取参考坐标系。"
                    : "可在当前 PS 工程拾取参考标高，然后点击「开始绘制」。");
            string counts = hasDraft ? $"\n{_drawnPathCount} 条有效路径 · {_draft.Sum(path => path.Nodes.Count)} 个节点 · {_drawnLength:F1} mm" : "";
            string preview = string.IsNullOrEmpty(_previewMessage) ? "" : "\n" + _previewMessage;
            _drawingStatus.Text = instruction + counts + (drawing ? preview : "");
            _lblSegInfo.Text = (hasScene ? _featureSummary ?? "在当前 PS 工程用列表拾取曲线。" : "请先打开 PS 工程。")
                + (drawing ? "" : preview);
            UpdateSelectionControls();
        }
    }
}
