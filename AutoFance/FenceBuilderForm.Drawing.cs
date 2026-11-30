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
    public partial class FenceBuilderForm
    {
        private readonly List<FencePath> _drawingPaths = new List<FencePath>();
        private FencePath _drawingPath;
        private FenceParameters _loadedDrawingParameters;
        private readonly Timer _drawingTimer = new Timer { Interval = 80 };
        private TabPage _drawingPage;
        private TabControl _sourceTabs;
        private TxFrameEditBoxCtrl _drawingFrame;
        private TxObjEditBoxCtrl _savedFence;
        private CheckBox _drawingSnap, _drawingOrthogonal;
        private Button _startDrawing, _finishDrawing, _breakDrawing, _undoNode, _closePath, _clearDrawing, _loadFence;
        private Label _drawingStatus;
        private TxDocument _drawingDocument;
        private long _drawingGeneration;
        private TxGraphicViewer _drawingViewer;
        private TxManipulator _drawingPreview;
        private double _drawingZ;
        private Point? _drawingPixel;
        private bool _drawingActive, _drawingDirty, _drawingFrameInvalid, _drawingPressed;
        private IDisposable _drawingEscape;
        private bool _previewErrorLogged;

        private bool DrawingTabSelected => _sourceTabs.SelectedTab == _drawingPage;

        private void BuildDrawingPage(TabControl tabs)
        {
            _sourceTabs = tabs;
            var rows = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true, Padding = new Padding(8), Font = _baseFont
            };
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _drawingPage.Controls.Add(rows);

            AddDrawingRow(rows, new Label { Text = "绘制标高 · 使用所选坐标系的 Z，默认世界 Z = 0", AutoSize = true });
            _drawingFrame = new TxFrameEditBoxCtrl
            {
                Dock = DockStyle.Top, Height = 27, Font = _baseFont,
                ListenToPick = true, EnableRelativeToWorkingFrameCoordinates = false
            };
            PickFocus.Wire(_drawingFrame);
            _drawingFrame.ValidFrameSet += (s, e) => { _drawingFrameInvalid = false; UpdateDrawingControls(); };
            _drawingFrame.InvalidFrameSet += (s, e) => { _drawingFrameInvalid = true; UpdateDrawingControls(); };
            AddDrawingRow(rows, _drawingFrame);

            var constraints = DrawingButtons();
            _drawingSnap = new CheckBox { Text = "吸附模型顶点和边", AutoSize = true, Checked = true };
            _drawingOrthogonal = new CheckBox { Text = "正交", AutoSize = true };
            _drawingSnap.CheckedChanged += (s, e) => _drawingDirty = true;
            _drawingOrthogonal.CheckedChanged += (s, e) => _drawingDirty = true;
            constraints.Controls.Add(_drawingSnap);
            constraints.Controls.Add(_drawingOrthogonal);
            AddDrawingRow(rows, constraints);

            var actions = DrawingButtons();
            _startDrawing = DrawingButton(actions, "开始绘制", StartDrawing);
            _undoNode = DrawingButton(actions, "撤销点", UndoDrawingNode);
            _breakDrawing = DrawingButton(actions, "断开另起", BreakDrawing);
            _closePath = DrawingButton(actions, "闭合路径", ToggleDrawingClosed);
            _finishDrawing = DrawingButton(actions, "完成绘制", FinishDrawing);
            _clearDrawing = DrawingButton(actions, "清空草稿", ClearDrawing);
            AddDrawingRow(rows, actions);
            _drawingStatus = new Label { Dock = DockStyle.Top, Height = 36, TextAlign = ContentAlignment.MiddleLeft };
            AddDrawingRow(rows, _drawingStatus);

            var saved = new TableLayoutPanel { Dock = DockStyle.Top, Height = 31, ColumnCount = 3, RowCount = 1 };
            saved.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            saved.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            saved.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            saved.Controls.Add(new Label { Text = "已有围栏", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            _savedFence = new TxObjEditBoxCtrl { Dock = DockStyle.Fill, Font = _baseFont, ListenToPick = true, AccessibleName = "选择已有围栏" };
            PickFocus.Wire(_savedFence);
            saved.Controls.Add(_savedFence, 1, 0);
            _loadFence = NewFlatButton("载入路径", 86);
            _loadFence.Click += (s, e) => LoadDrawing();
            saved.Controls.Add(_loadFence, 2, 0);
            AddDrawingRow(rows, saved);

            _drawingTimer.Tick += UpdateDrawingPreview;
            tabs.SelectedIndexChanged += (s, e) =>
            {
                StopDrawing();
                if (DrawingTabSelected)
                {
                    _baselineGrid.LoseFocus();
                    _drawingDirty = true;
                }
                else
                {
                    _drawingFrame.LoseFocus();
                    _savedFence.LoseFocus();
                    RemoveDrawingPreview();
                }
                UpdateDrawingControls();
            };
            UpdateDrawingControls();
        }

        private static void AddDrawingRow(TableLayoutPanel table, Control control)
        {
            int index = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(control, 0, index);
        }

        private static FlowLayoutPanel DrawingButtons() => new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
        };

        private Button DrawingButton(FlowLayoutPanel row, string caption, Action action)
        {
            Button button = NewFlatButton(caption, 86);
            button.Click += (s, e) => action();
            row.Controls.Add(button);
            return button;
        }

        private void BindDrawingDocument()
        {
            _drawingDocument = TxApplication.ActiveDocument;
            if (_drawingDocument == null || _drawingDocument.PhysicalRoot == null)
                throw new InvalidOperationException("请先在 Process Simulate 打开工程。");
            _drawingGeneration = SceneUndoScope.DocumentGeneration;
            _drawingTimer.Start();
        }

        private bool DrawingDocumentIsCurrent() => _drawingDocument != null &&
            _drawingGeneration == SceneUndoScope.DocumentGeneration && Equals(_drawingDocument, TxApplication.ActiveDocument);

        private void StartDrawing()
        {
            try
            {
                if (_drawingDocument != null && !DrawingDocumentIsCurrent()) ClearDrawing();
                if (_drawingFrameInvalid && _drawingPaths.Count == 0)
                    throw new InvalidOperationException("请重新拾取有效的参考坐标系。");
                if (_drawingPaths.Count == 0)
                    _drawingZ = _drawingFrame.GetLocation()?.Translation.Z ?? 0;
                if (!FenceDesign.IsFinite(_drawingZ)) throw new InvalidOperationException("绘制标高无效。");
                if (_drawingDocument == null) BindDrawingDocument();
                _drawingActive = true;
                PickFocus.SetSuspended(_drawingFrame, true);
                PickFocus.SetSuspended(_savedFence, true);
                PickFocus.SetSuspended(_baselineGrid, true);
                _drawingEscape = PickFocus.ListenForHostEscape(this, () => HandleDrawingKey(Keys.Escape));
                _drawingViewer = TxApplication.ViewersManager.GraphicViewer;
                _drawingDirty = true;
                TxGraphicViewer.MouseMove += OnDrawingMove;
                TxGraphicViewer.MouseDown += OnDrawingDown;
                TxGraphicViewer.MouseUp += OnDrawingUp;
                TxGraphicViewer.MouseDoubleClick += OnDrawingDoubleClick;
                UpdateDrawingControls();
            }
            catch (Exception ex)
            {
                StopDrawing();
                UpdateDrawingControls("无法开始绘制。" + ex.Message);
            }
        }

        private void StopDrawing()
        {
            if (_drawingActive)
            {
                TxGraphicViewer.MouseMove -= OnDrawingMove;
                TxGraphicViewer.MouseDown -= OnDrawingDown;
                TxGraphicViewer.MouseUp -= OnDrawingUp;
                TxGraphicViewer.MouseDoubleClick -= OnDrawingDoubleClick;
                _drawingEscape?.Dispose();
                _drawingEscape = null;
                PickFocus.SetSuspended(_drawingFrame, false);
                PickFocus.SetSuspended(_savedFence, false);
                PickFocus.SetSuspended(_baselineGrid, false);
            }
            _drawingActive = false;
            _drawingPressed = false;
            _drawingPixel = null;
            _drawingDirty = true;
        }

        private void FinishDrawing()
        {
            if (_drawingPath != null && !_drawingPath.CanBuild)
            {
                _drawingPaths.Remove(_drawingPath);
                _drawingPath = null;
            }
            StopDrawing();
            UpdateDrawingControls();
        }

        private void BreakDrawing()
        {
            if (_drawingPath != null && !_drawingPath.CanBuild) _drawingPaths.Remove(_drawingPath);
            _drawingPath = null;
            _drawingPressed = false;
            _drawingPixel = null;
            _drawingDirty = true;
            UpdateDrawingControls();
        }

        private void ClearDrawing()
        {
            StopDrawing();
            _drawingTimer.Stop();
            RemoveDrawingPreview();
            _drawingPaths.Clear();
            _drawingPath = null;
            _loadedDrawingParameters = null;
            _drawingDocument = null;
            _drawingViewer = null;
            _previewErrorLogged = false;
            UpdateDrawingControls();
        }

        private void RemoveDrawingPreview()
        {
            if (_drawingPreview == null) return;
            try
            {
                if (_drawingPreview.IsValid()) _drawingPreview.Delete();
            }
            catch (Exception ex) { Log("[绘制] 清理预览失败：" + ex.Message); }
            finally { _drawingPreview = null; }
        }

        private void UndoDrawingNode()
        {
            FencePath path = _drawingPaths.LastOrDefault();
            if (path == null) return;
            path.Nodes.RemoveAt(path.Nodes.Count - 1);
            path.IsClosed = false;
            if (path.Nodes.Count == 0)
            {
                _drawingPaths.Remove(path);
                if (path == _drawingPath) _drawingPath = null;
            }
            _drawingDirty = true;
            UpdateDrawingControls();
        }

        private void ToggleDrawingClosed()
        {
            FencePath path = _drawingPath ?? _drawingPaths.LastOrDefault();
            if (path == null || path.Nodes.Count < 3) return;
            if (!path.IsClosed && !UsableSegment(path.Nodes[path.Nodes.Count - 1].Point(), path.Nodes[0].Point(), DrawingParameters()))
            {
                UpdateDrawingControls("首尾距离不足以布置立柱和网片。可撤销末点，或将路径保持开放。");
                return;
            }
            path.IsClosed = !path.IsClosed;
            _drawingPath = path.IsClosed ? null : path;
            _drawingDirty = true;
            UpdateDrawingControls();
        }

        private bool InDrawingViewer()
        {
            if (InvokeRequired || !_drawingActive || !DrawingTabSelected || !DrawingDocumentIsCurrent()) return false;
            var manager = TxApplication.ViewersManager;
            var viewer = manager.GetActiveViewer() as TxGraphicViewer ?? manager.GraphicViewer ?? _drawingViewer;
            if (viewer == null) return false;
            if (_drawingViewer == null || viewer.InstanceIndex != _drawingViewer.InstanceIndex)
            {
                _drawingViewer = viewer;
                _drawingPressed = false;
                _drawingPixel = null;
            }
            return true;
        }

        private void OnDrawingMove(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (!InDrawingViewer()) return;
            bool navigating = (Control.MouseButtons & (MouseButtons.Middle | MouseButtons.Right)) != MouseButtons.None;
            Point? pixel = !navigating && Control.ModifierKeys == Keys.None ? new Point(e.X, e.Y) : (Point?)null;
            if (_drawingPixel == pixel) return;
            _drawingPixel = pixel;
            _drawingDirty = true;
        }

        private void OnDrawingDown(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || Control.ModifierKeys != Keys.None || !InDrawingViewer()) return;
            _drawingPressed = true;
            e.Handled = true;
            // 以视口的左键按下为落点，不等待宿主在模型拾取后的焦点或 MouseUp。
            _drawingPixel = new Point(e.X, e.Y);
            _drawingDirty = true;
            try
            {
                TxVector point = DrawingPoint();
                if (point == null)
                {
                    UpdateDrawingControls("当前位置无法投影到绘制标高，请旋转视角后再选点。");
                    return;
                }
                if (_drawingPath != null && !UsableSegment(_drawingPath.Nodes.Last().Point(), point, DrawingParameters()))
                {
                    UpdateDrawingControls("该段太短，请拉开距离再选点。");
                    return;
                }
                if (_drawingPath == null)
                {
                    _drawingPath = new FencePath();
                    _drawingPaths.Add(_drawingPath);
                }
                _drawingPath.Nodes.Add(new FencePathNode(Guid.NewGuid(), point));
                _drawingPixel = null;
                UpdateDrawingControls();
            }
            catch (Exception ex) { UpdateDrawingControls("无法获取视口坐标。" + ex.Message); }
        }

        private void OnDrawingUp(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !_drawingPressed) return;
            _drawingPressed = false;
            e.Handled = true;
        }

        private void OnDrawingDoubleClick(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || Control.ModifierKeys != Keys.None ||
                _drawingPath?.CanBuild != true || !InDrawingViewer()) return;
            e.Handled = true;
            FinishDrawing();
        }

        private bool HandleDrawingKey(Keys keyData)
        {
            if (!_drawingActive) return false;
            if (keyData == Keys.Escape)
            {
                BreakDrawing();
                return true;
            }
            if (keyData != Keys.Enter) return false;
            FinishDrawing();
            return true;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
            HandleDrawingKey(keyData) || base.ProcessCmdKey(ref msg, keyData);

        protected override bool ProcessDialogKey(Keys keyData) =>
            HandleDrawingKey(keyData) || base.ProcessDialogKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (HandleDrawingKey(e.KeyData))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            base.OnKeyDown(e);
        }

        private TxVector DrawingPoint()
        {
            if (!_drawingActive || !_drawingPixel.HasValue || _drawingViewer == null) return null;
            TxVector point = FenceViewport.PointOnGround(_drawingViewer, _drawingPixel.Value, _drawingZ, _drawingSnap.Checked);
            if (point == null || !_drawingOrthogonal.Checked || _drawingPath == null) return point;
            FencePathNode last = _drawingPath.Nodes.Last();
            return Math.Abs(point.X - last.X) >= Math.Abs(point.Y - last.Y)
                ? new TxVector(point.X, last.Y, _drawingZ) : new TxVector(last.X, point.Y, _drawingZ);
        }

        private FenceParameters DrawingParameters()
        {
            var parameters = (_loadedDrawingParameters ?? _preferences.Parameters).Copy();
            parameters.IgnoreSegmentZ = false;
            parameters.ForceAxisAligned = false;
            parameters.CreateUnderActiveModeling = false;
            return parameters;
        }

        private static bool UsableSegment(TxVector start, TxVector end, FenceParameters parameters)
        {
            double dx = end.X - start.X, dy = end.Y - start.Y;
            double minLength = parameters.PostWidth + 2 * parameters.PostGap + FenceLayoutPlanner.MinimumDrawnPanelWidth(parameters);
            return dx * dx + dy * dy >= minLength * minLength;
        }

        private List<BaseSegmentChain> DrawingChains(TxVector candidate)
        {
            return _drawingPaths.Select(path => FenceDesign.CreateChain(path.Nodes, _drawingZ, path.IsClosed,
                path == _drawingPath ? candidate : null)).ToList();
        }

        private void UpdateDrawingPreview(object sender, EventArgs e)
        {
            if (_drawingDocument != null && !DrawingDocumentIsCurrent())
            {
                ClearDrawing();
                _savedFence.Object = null;
                _drawingFrame.SetLocation(new TxTransformation());
                UpdateDrawingControls("工程已切换。请在当前工程重新开始绘制。");
                return;
            }
            if (!DrawingTabSelected || !_drawingDirty) return;
            _drawingDirty = false;
            try
            {
                var parameters = DrawingParameters();
                TxVector candidate = DrawingPoint();
                var chains = DrawingChains(candidate);
                var startPoints = _drawingPaths.Select(path => path.Nodes[0].Point()).ToList();
                if (_drawingPath == null && candidate != null) startPoints.Add(candidate);
                if (startPoints.Count == 0)
                {
                    RemoveDrawingPreview();
                    UpdateDrawingControls();
                    return;
                }
                int segmentCount = chains.Sum(chain => chain.Segments.Count);
                double length = chains.Sum(chain => chain.Segments.Sum(segment => segment.Length));
                BaseSegment invalid = null;
                if (_drawingPath != null && candidate != null && !UsableSegment(_drawingPath.Nodes.Last().Point(), candidate, parameters))
                    invalid = chains[_drawingPaths.IndexOf(_drawingPath)].Segments.Last();
                bool widthValid = parameters.MeshNominalWidth >= FenceLayoutPlanner.MinimumDrawnPanelWidth(parameters);
                FenceLayout layout = widthValid && length / parameters.MeshNominalWidth + segmentCount <= 300
                    ? FenceLayoutPlanner.PlanDrawing(chains, _drawingZ, parameters, null) : null;
                if (_drawingPreview == null)
                    _drawingPreview = _drawingDocument.PhysicalRoot.CreateManipulator(
                        new TxManipulatorCreationData("TxTools 围栏预览", new TxTransformation()));
                FenceViewport.Draw(_drawingPreview, chains, layout, parameters, startPoints, invalid);
                _drawingViewer?.Refresh();
                string counts = layout == null ? "仅预览中心线" : $"{layout.Posts.Count} 根立柱 · {layout.Panels.Count} 片网片";
                if (!widthValid) counts = "标称网片太窄，请增大宽度或减小外框截面";
                int nodes = _drawingPaths.Sum(path => path.Nodes.Count);
                UpdateDrawingControls($"{DrawingInstruction()}\n{_drawingPaths.Count} 条路径 · {nodes} 个节点 · {length:F0} mm · {counts}" +
                    (invalid != null ? " · 当前段太短" : ""));
                _previewErrorLogged = false;
            }
            catch (Exception ex)
            {
                if (!_previewErrorLogged) Log("[绘制] 三维预览失败：" + ex.Message);
                _previewErrorLogged = true;
                UpdateDrawingControls("三维预览暂不可用。已确认的路径仍可生成。");
            }
        }

        private string DrawingInstruction()
        {
            if (_drawingActive)
                return _drawingPath == null ? "在 PS 三维视口任意位置左键选取新起点。"
                    : "继续左键选点，Esc 断开另起，双击或点击完成本次绘制。";
            if (_drawingPaths.Count == 0) return "选定标高后开始绘制，可直接在当前工程的空白处落点。";
            return "可继续绘制或生成新围栏，每条路径至少需要两个节点。";
        }

        private void UpdateDrawingControls(string message = null)
        {
            if (_drawingStatus == null || _loadFence == null) return;
            bool hasPaths = _drawingPaths.Count > 0;
            FencePath lastPath = _drawingPath ?? _drawingPaths.LastOrDefault();
            _drawingFrame.Enabled = !_drawingActive && !hasPaths;
            _startDrawing.Enabled = !_drawingActive && (!_drawingFrameInvalid || hasPaths);
            _startDrawing.Text = !hasPaths ? "开始绘制" : _drawingPath == null ? "绘制新路径" : "继续绘制";
            _undoNode.Enabled = hasPaths;
            _breakDrawing.Enabled = _drawingActive && _drawingPath != null;
            _finishDrawing.Enabled = _drawingActive;
            _closePath.Enabled = lastPath?.Nodes.Count >= 3;
            _closePath.Text = lastPath?.IsClosed == true ? "打开闭环" : "闭合路径";
            _clearDrawing.Enabled = _drawingActive || hasPaths;
            _savedFence.Enabled = _loadFence.Enabled = !_drawingActive;
            _btnGenerate.Text = DrawingTabSelected ? "生成新围栏" : "生成围栏";
            _btnGenerate.Enabled = !DrawingTabSelected || (!_drawingActive && _drawingPaths.Any(path => path.CanBuild));
            _drawingStatus.Text = message ?? DrawingInstruction();
        }

        private void LoadDrawing()
        {
            try
            {
                var design = FenceDesign.Load(_savedFence.Object);
                ClearDrawing();
                BindDrawingDocument();
                _drawingPaths.AddRange(design.Paths);
                _drawingPath = _drawingPaths.Last().IsClosed ? null : _drawingPaths.Last();
                _drawingZ = _drawingPaths[0].Nodes[0].Z;
                _loadedDrawingParameters = design.Parameters;
                _savedFence.LoseFocus();
                _drawingDirty = true;
                UpdateDrawingControls("已载入路径和参数，可以继续绘制或生成新围栏。");
            }
            catch (Exception ex) { UpdateDrawingControls("载入失败。" + ex.Message); }
        }

        private void GenerateDrawing()
        {
            if (_drawingActive || !_drawingPaths.Any(path => path.CanBuild)) return;
            if (!DrawingDocumentIsCurrent())
            {
                ClearDrawing();
                UpdateDrawingControls("工程已切换。请在当前工程重新开始绘制。");
                return;
            }
            var parameters = DrawingParameters();
            if (parameters.MeshNominalWidth < FenceLayoutPlanner.MinimumDrawnPanelWidth(parameters))
            {
                UpdateDrawingControls("标称网片太窄，请增大宽度或减小外框截面。");
                return;
            }
            var chains = DrawingChains(null);
            if (chains.SelectMany(chain => chain.Segments).Any(segment => !UsableSegment(segment.Start, segment.End, parameters)))
            {
                UpdateDrawingControls("路径含有太短的区段，请调整参数或撤销末点。");
                return;
            }

            _btnGenerate.Enabled = false;
            RemoveDrawingPreview();
            SceneCreationBatch batch = null;
            try
            {
                FenceLayout layout = FenceLayoutPlanner.PlanDrawing(chains, _drawingZ, parameters, Log);
                var build = new BuildResult();
                batch = new SceneCreationBatch();
                using (var undo = SceneUndoScope.Begin(_drawingDocument, "生成绘制围栏"))
                {
                    try
                    {
                        try
                        {
                            undo.EnsureDocument();
                            FenceGeometryBuilder.Build(layout, parameters, Log, build, orientBoxes: true);
                        }
                        finally
                        {
                            foreach (var solid in build.CreatedSolids) batch.Add(solid);
                            foreach (var group in build.PanelGroups) batch.AddNewContainer(group);
                            foreach (var group in build.PostGroups) batch.AddNewContainer(group);
                            batch.AddNewContainer(build.Container);
                        }
                        undo.EnsureDocument();
                        int expectedBaseplates = parameters.BaseplateMode == BaseplateMode.WithBaseplate ? layout.Posts.Count : 0;
                        if (build.Container == null || build.PostCount != layout.Posts.Count ||
                            build.FrameRailCount != layout.Panels.Count * 4 || build.BaseplateCount != expectedBaseplates ||
                            build.MeshPanelCount != layout.Panels.Count)
                            throw new InvalidOperationException("围栏实体未全部生成。");
                        FenceDesign.Save(build.Container, _drawingPaths, parameters);
                    }
                    catch
                    {
                        if (batch.Count > 0 && DrawingDocumentIsCurrent())
                        {
                            try { batch.RemoveCreated(Log); }
                            catch (Exception ex) { Log("[绘制] 清理生成物失败：" + ex.Message); }
                        }
                        throw;
                    }
                }
                if (batch.Count > 0) _lastBatch = batch;
                ClearDrawing();
                UpdateDrawingControls($"已生成 {build.PostCount} 根立柱和 {layout.Panels.Count} 片网片，路径参数已写入围栏资源。");
            }
            catch (Exception ex)
            {
                _drawingDirty = true;
                Log("[绘制] 生成失败：" + ex.Message);
                if (batch != null && batch.Count > 0 && DrawingDocumentIsCurrent())
                {
                    _lastBatch = batch;
                    UpdateDrawingControls("生成失败，仍有生成物。可用「清理上次生成」移除。");
                }
                else UpdateDrawingControls("生成失败，路径草稿仍可调整。详情见日志。");
            }
        }
    }
}
