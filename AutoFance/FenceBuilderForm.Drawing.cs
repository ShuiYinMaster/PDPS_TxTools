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
        private TxComponent _drawingTarget;
        private FenceDesign _originalDrawing;
        private TxTransformation _drawingTargetPose;
        private bool _drawingParametersChanged;
        private readonly Timer _drawingTimer = new Timer { Interval = 80 };
        private TabPage _drawingPage;
        private TabControl _sourceTabs;
        private TxObjEditBoxCtrl _savedFence;
        private CheckBox _drawingSnap, _drawingOrthogonal;
        private Button _startDrawing, _finishDrawing, _breakDrawing, _undoNode, _closePath, _clearDrawing, _newFence, _enterModeling;
        private Button _drawWorkspace, _editWorkspace;
        private Control _drawingTools;
        private Label _drawingStatus;
        private TxDocument _drawingDocument;
        private long _drawingGeneration;
        private TxGraphicViewer _drawingViewer;
        private TxManipulator _drawingPreview;
        private FenceSceneBaseline _existingBaseline;
        private bool _appendDrawing;
        private int _lastBaselineCheck;
        private double _drawingZ;
        private Point? _drawingPixel;
        private bool _drawingActive, _drawingDirty, _drawingAltHeld, _drawingPressed, _updatingFencePicker, _selectionQueued;
        private bool _targetInModeling, _changingContext, _switchingWorkspaces, _closingFence, _showEditWorkspace;
        private IDisposable _drawingEscape;
        private bool _previewErrorLogged;
        private FenceEditWorkspace _fenceEditor;
        private TxSelection _observedSelection;
        private long _observedGeneration = -1;

        private bool DrawingTabSelected => _sourceTabs.SelectedTab == _drawingPage;

        private void BuildDrawingPage(TabControl tabs)
        {
            _sourceTabs = tabs;
            var rows = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
                Padding = new Padding(8), Font = _baseFont
            };
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rows.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rows.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            _drawingPage.Controls.Add(rows);

            var saved = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, RowCount = 1,
                Margin = new Padding(0, 0, 0, 6) };
            saved.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            saved.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            saved.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            saved.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            saved.Controls.Add(new Label { Text = "已有围栏", AutoSize = true, Anchor = AnchorStyles.Left, Font = _boldFont,
                Margin = new Padding(0, 0, 8, 0) }, 0, 0);
            _savedFence = new TxObjEditBoxCtrl { Anchor = AnchorStyles.Left | AnchorStyles.Right, Font = _baseFont, ListenToPick = false,
                AccessibleName = "选择已有围栏、网片或立柱" };
            _savedFence.Enter += (s, e) => _fenceEditor?.ReleasePicker();
            PickFocus.Wire(_savedFence);
            _savedFence.Picked += (s, e) => { if (e.IsValidObjectPicked) QueueFencePick(e.Object); };
            _savedFence.TypeValid += (s, e) => QueueFencePick(_savedFence.Object);
            saved.Controls.Add(_savedFence, 1, 0);
            _enterModeling = NewFlatButton("进入建模", 83);
            _enterModeling.Click += (s, e) => EnterFenceModeling();
            saved.Controls.Add(_enterModeling, 2, 0);
            _newFence = NewFlatButton("新建草稿", 86);
            _newFence.Click += (s, e) => SwitchToNewFence();
            saved.Controls.Add(_newFence, 3, 0);
            rows.Controls.Add(saved, 0, 0);

            var workspaces = DrawingButtons();
            workspaces.Margin = new Padding(0, 0, 0, 7);
            _drawWorkspace = DrawingButton(workspaces, "绘制路径", () => ShowEditWorkspace(false));
            _editWorkspace = DrawingButton(workspaces, "编辑部件", () => ShowEditWorkspace(true, startPicking: true));
            rows.Controls.Add(workspaces, 0, 1);

            var surface = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            rows.Controls.Add(surface, 0, 2);
            var drawing = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            drawing.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _drawingTools = drawing;
            surface.Controls.Add(drawing);

            var actions = DrawingButtons();
            _startDrawing = DrawingButton(actions, "开始绘制", StartDrawing, primary: true);
            _finishDrawing = DrawingButton(actions, "完成绘制", FinishDrawing, primary: true);
            _undoNode = DrawingButton(actions, "撤销", UndoDrawingNode);
            _redoNode = DrawingButton(actions, "重做", () => RestoreDraft(true));
            _breakDrawing = DrawingButton(actions, "断开另起", BreakDrawing);
            _closePath = DrawingButton(actions, "闭合路径", ToggleDrawingClosed);
            _clearDrawing = DrawingButton(actions, "清空草稿", ClearDraft);
            AddDrawingRow(drawing, actions);
            var constraints = DrawingButtons();
            _drawingSnap = new CheckBox { Text = "吸附模型与立柱", AutoSize = true, Checked = true };
            _drawingOrthogonal = new CheckBox { Text = "锁定正交", AutoSize = true };
            _drawingSnap.CheckedChanged += (s, e) => _drawingDirty = true;
            _drawingOrthogonal.CheckedChanged += (s, e) => { _lockX = null; _drawingDirty = true; };
            constraints.Controls.Add(_drawingSnap);
            constraints.Controls.Add(_drawingOrthogonal);
            constraints.Controls.Add(new Label { Text = "Alt 正交 · Tab 换轴 · Shift 暂停吸附 · 输入长度后回车", AutoSize = true,
                Margin = new Padding(8, 5, 0, 0), ForeColor = FormUiKit.Theme.ClrMuted });
            AddDrawingRow(drawing, constraints);

            _drawingStatus = new Label { Dock = DockStyle.Top, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(6, 4, 6, 4), BackColor = FormUiKit.WinBg, ForeColor = FormUiKit.Theme.ClrText };
            AddDrawingRow(drawing, _drawingStatus);
            drawing.SizeChanged += (s, e) => _drawingStatus.MaximumSize =
                new Size(Math.Max(1, drawing.ClientSize.Width - _drawingStatus.Margin.Horizontal), 0);

            _fenceEditor = new FenceEditWorkspace(BeginFromPost, OnFencePanelEdited, TrackFenceReplacement,
                () => _preferences.Parameters, ReleaseFencePicker, AdoptPickedPiece, Log);
            _fenceEditor.Visible = false;
            surface.Controls.Add(_fenceEditor);
            UpdateWorkspaceButtons();

            _drawingTimer.Tick += UpdateDrawingPreview;
            tabs.SelectedIndexChanged += (s, e) =>
            {
                StopDrawing();
                if (DrawingTabSelected)
                {
                    _baselineGrid.LoseFocus();
                    _drawingDirty = true;
                    WatchActiveSelection();
                }
                else
                {
                    ReleaseFencePicker();
                    RemoveDrawingPreview();
                }
                RefreshWorkspaceInput();
                UpdateDrawingControls();
                FitWorkspaceHeight();
                if (DrawingTabSelected && _drawingTarget == null) FollowActiveFenceSelection();
            };
            UpdateDrawingControls();
        }

        private void ShowEditWorkspace(bool edit, bool startPicking = false)
        {
            if (_drawingActive) return;
            if (_showEditWorkspace != edit)
            {
                _showEditWorkspace = edit;
                _drawingTools.Visible = !edit;
                _fenceEditor.Visible = edit;
                UpdateWorkspaceButtons();
                RefreshWorkspaceInput();
                UpdateDrawingControls();
                FitWorkspaceHeight();
            }
            if (edit && startPicking && (_drawingTarget == null || _targetInModeling)) _fenceEditor.BeginPicking();
        }

        private void UpdateWorkspaceButtons()
        {
            _drawWorkspace.Font = _showEditWorkspace ? _baseFont : _boldFont;
            _editWorkspace.Font = _showEditWorkspace ? _boldFont : _baseFont;
            ((FormUiKit.FlatColorButton)_drawWorkspace).BorderColor = _showEditWorkspace
                ? FormUiKit.Theme.BtnBorder : FormUiKit.Theme.ClrAccent;
            ((FormUiKit.FlatColorButton)_editWorkspace).BorderColor = _showEditWorkspace
                ? FormUiKit.Theme.ClrAccent : FormUiKit.Theme.BtnBorder;
            _drawWorkspace.AccessibleDescription = _showEditWorkspace ? "切换到绘制路径" : "当前工作区";
            _editWorkspace.AccessibleDescription = _showEditWorkspace ? "当前工作区，点击激活拾取" : "切换到编辑部件";
        }

        private static void AddDrawingRow(TableLayoutPanel table, Control control)
        {
            int index = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(control, 0, index);
        }

        private void ReleaseFencePicker()
        {
            if (!_savedFence.ListenToPick) return;
            _savedFence.LoseFocus();
            _savedFence.ListenToPick = false;
        }

        private void RefreshWorkspaceInput()
        {
            if (_fenceEditor == null) return;
            bool interactive = DrawingTabSelected && !_drawingActive && !_switchingWorkspaces && !_closingFence;
            _fenceEditor.SetActive(interactive && _showEditWorkspace);
            PickFocus.SetSuspended(_savedFence, !interactive);
            PickFocus.SetSuspended(_baselineGrid, DrawingTabSelected || _switchingWorkspaces || _closingFence);
            if (DrawingTabSelected) _baselineGrid.ListenToPick = false;
        }

        private void WatchActiveSelection()
        {
            _observedGeneration = SceneUndoScope.DocumentGeneration;
            SetObservedSelection(TxApplication.ActiveSelection);
        }

        private void SetObservedSelection(TxSelection selection)
        {
            if (ReferenceEquals(_observedSelection, selection)) return;
            if (_observedSelection != null)
            {
                _observedSelection.ItemsSet -= OnActiveFenceSelectionChanged;
                _observedSelection.ItemsAdded -= OnActiveFenceSelectionChanged;
                _observedSelection.ItemsRemoved -= OnActiveFenceSelectionChanged;
                _observedSelection.Cleared -= OnActiveFenceSelectionChanged;
            }
            _observedSelection = selection;
            if (_observedSelection != null)
            {
                _observedSelection.ItemsSet += OnActiveFenceSelectionChanged;
                _observedSelection.ItemsAdded += OnActiveFenceSelectionChanged;
                _observedSelection.ItemsRemoved += OnActiveFenceSelectionChanged;
                _observedSelection.Cleared += OnActiveFenceSelectionChanged;
            }
        }

        private bool CanFollowFenceSelection => DrawingTabSelected && Visible && Enabled && !_drawingActive &&
            !_changingContext && !_switchingWorkspaces && !_closingFence;

        private void OnActiveFenceSelectionChanged(object sender, EventArgs e)
        {
            if (_selectionQueued || !CanFollowFenceSelection || !IsHandleCreated || _fenceEditor.IsApplyingViewerMultiPick) return;
            _selectionQueued = true;
            BeginInvoke((MethodInvoker)(() =>
            {
                _selectionQueued = false;
                FollowActiveFenceSelection();
            }));
        }

        private void FollowActiveFenceSelection(bool initial = false)
        {
            if (!CanFollowFenceSelection) return;
            try
            {
                if (_fenceEditor.IsMoving || _fenceEditor.IsApplyingViewerMultiPick || !initial && _savedFence.ListenToPick) return;
                var items = TxApplication.ActiveSelection?.GetItems()?.Cast<ITxObject>().ToList();
                if (items == null || items.Count == 0 || _fenceEditor.OwnsPicking &&
                    (items.Count != 1 || !(items[0] is TxComponent))) return;
                var owner = FenceOwner(items[0]);
                if (owner == null || items.Skip(1).Any(item => FenceOwner(item)?.Id != owner.Id)) return;
                if (_fenceEditor.OwnsPicking && owner.Id == _drawingTarget?.Id) return;
                if (SelectFence(owner))
                {
                    ReleaseFencePicker();
                    ShowEditWorkspace(true);
                    _fenceEditor.SelectItems(items, pickMore: _targetInModeling);
                }
            }
            catch (Exception ex) { Log("[围栏] 无法读取当前选择：" + ex.Message); }
        }

        private static TxComponent FenceOwner(ITxObject item)
        {
            var owner = FencePanelEdit.ResolveOwner(item);
            if (owner == null || !owner.IsValid()) return null;
            if (FencePanelEdit.IsCandidate(item)) return owner;
            if (!(item is TxComponent)) return null;
            return FencePanelEdit.IsFenceResource(owner) ? owner : null;
        }

        private void QueueFencePick(ITxObject item)
        {
            if (_updatingFencePicker || !CanFollowFenceSelection || item == null || !IsHandleCreated) return;
            BeginInvoke((MethodInvoker)(() =>
            {
                if (!CanFollowFenceSelection) return;
                try
                {
                    var owner = FenceOwner(item);
                    if (owner == null) throw new InvalidOperationException("请拾取当前工程中的围栏资源、网片或立柱。");
                    if (SelectFence(owner))
                    {
                        ReleaseFencePicker();
                        ShowEditWorkspace(true);
                        _fenceEditor.SelectItems(new[] { item }, pickMore: _targetInModeling);
                    }
                }
                catch (Exception ex)
                {
                    SetFencePicker(_drawingTarget);
                    ShowFenceContextMessage(ex.Message);
                }
            }));
        }

        private void AdoptPickedPiece(ITxObject item)
        {
            if (!CanFollowFenceSelection) return;
            var owner = FenceOwner(item);
            if (owner != null && owner.Id != _drawingTarget?.Id) SelectFence(owner);
        }

        private void SetFencePicker(TxComponent owner)
        {
            _updatingFencePicker = true;
            try { _savedFence.Object = owner; }
            finally { _updatingFencePicker = false; }
        }

        private bool SelectFence(TxComponent owner)
        {
            if (_drawingDocument != null && !DrawingDocumentIsCurrent()) ClearDrawing();
            if (_drawingTarget?.Id == owner.Id)
            {
                SetFencePicker(owner);
                return true;
            }
            if (HasDrawingChanges())
            {
                SetFencePicker(_drawingTarget);
                ShowFenceContextMessage("请先更新或清空当前草稿，再切换围栏。");
                return false;
            }
            var design = FenceDesign.ReadSource(owner) == null ? null : FenceDesign.Load(owner);
            _changingContext = true;
            try
            {
                ClearDrawing();
                BindDrawingTarget(owner, design);
                var last = _drawingPaths.LastOrDefault();
                _drawingPath = last?.IsClosed == true ? null : last;
                SetFencePicker(owner);
                UpdateDrawingControls();
            }
            finally { _changingContext = false; }
            return true;
        }

        private void EnterFenceModeling()
        {
            try
            {
                var owner = _drawingTarget;
                if (!DrawingDocumentIsCurrent() || owner == null || !owner.IsValid())
                    throw new InvalidOperationException("请重新拾取当前工程的围栏。");
                if (!FencePanelEdit.InModeling(owner))
                {
                    if (!FencePanelEdit.CanEnterModeling(owner))
                        throw new InvalidOperationException("所选围栏无法进入建模，请在 PS 中检查该资源的编辑权限与状态。");
                    owner.SetModelingScope();
                }
                FencePanelEdit.RequireModeling(owner);
                RefreshFenceModeling();
                ReleaseFencePicker();
                ShowEditWorkspace(true, startPicking: true);
                UpdateDrawingControls();
            }
            catch (Exception ex) { ShowFenceContextMessage("无法进入建模。" + ex.Message); }
        }

        private void RefreshFenceModeling()
        {
            bool open = FencePanelEdit.InModeling(_drawingTarget);
            if (open == _targetInModeling) return;
            _targetInModeling = open;
            if (!open && _drawingActive) StopDrawing();
            _existingBaseline = null;
            _lastBaselineCheck = unchecked(Environment.TickCount - 750);
            _drawingDirty = true;
            UpdateDrawingControls();
        }

        private void ClearDraft()
        {
            if (_drawingPaths.Count == 0 && !_drawingParametersChanged) return;
            RememberDraft();
            StopDrawing();
            StartSceneContinuation();
            _appendDrawing = _drawingTarget != null;
            _drawingParametersChanged = false;
            _drawingDirty = true;
            UpdateDrawingControls();
        }

        private void SwitchToNewFence()
        {
            if (HasDrawingChanges())
            {
                ShowFenceContextMessage("请先更新或清空当前草稿，再新建草稿。");
                return;
            }
            ClearDrawing();
            ReleaseFencePicker();
            SetFencePicker(null);
            _fenceEditor.ReleasePicker();
            _fenceEditor.ClearSelection();
            ShowEditWorkspace(false);
        }

        private void OnFencePanelEdited(FencePanelEdit panel)
        {
            if (_drawingTarget != null)
            {
                _lastBaselineCheck = unchecked(Environment.TickCount - 750);
                _drawingDirty = true;
            }
            if (panel != null && _lastBatch != null && panel.Solids.Any(_lastBatch.Contains))
                foreach (TxSolid solid in panel.Solids) _lastBatch.Add(solid);
        }

        private Action<IEnumerable<ITxObject>> TrackFenceReplacement(IEnumerable<ITxObject> originals)
        {
            var batch = _lastBatch;
            if (batch == null || !originals.All(batch.Contains)) return null;
            return created =>
            {
                foreach (var item in created)
                {
                    if (item is TxGroup) batch.AddNewContainer(item);
                    else batch.Add(item);
                }
            };
        }

        private void BeginFromPost(TxSolid post)
        {
            if (!FencePanelEdit.TryPost(post, out _, out TxVector point))
                throw new InvalidOperationException("所选立柱已不可用，请重新拾取。");
            if (_drawingDocument != null && !DrawingDocumentIsCurrent()) ClearDrawing();
            var owner = FencePanelEdit.ComponentOf(post);
            if (owner == null) throw new InvalidOperationException("无法确定立柱所属的围栏资源。");
            FencePanelEdit.RequireModeling(owner);
            if ((_drawingPaths.Count > 0 || _drawingTarget != null) && owner.Id != _drawingTarget?.Id)
                throw new InvalidOperationException("请先完成或清除当前路径草稿，再从这根立柱续画。");
            if (_drawingTarget == null)
            {
                var design = FenceDesign.ReadSource(owner) == null ? null : FenceDesign.Load(owner);
                if (design != null && Math.Abs(design.Paths[0].Nodes[0].Z - point.Z) > 0.01)
                    throw new InvalidOperationException("所选立柱与原围栏路径标高不同。");
                BindDrawingTarget(owner, design, append: true);
                SetFencePicker(owner);
            }
            else if (!_appendDrawing && !HasDrawingChanges()) StartSceneContinuation();
            if (_drawingPaths.Any(path => path.CanBuild) && Math.Abs(_drawingZ - point.Z) > 0.01)
                throw new InvalidOperationException("立柱与当前草稿标高不同，请先生成或清空草稿。");
            BreakDrawing();
            if (_drawingDocument == null) BindDrawingDocument();
            _drawingZ = point.Z;
            _drawingPath = new FencePath { StartPost = post, StartPostId = post.Id };
            AddDrawingNode(_drawingPath, point, post);
            _drawingPaths.Add(_drawingPath);
            _sourceTabs.SelectedTab = _drawingPage;
            ShowEditWorkspace(false);
            BeginInvoke((MethodInvoker)(() => { if (!IsDisposed && !_drawingActive) StartDrawing(); }));
        }

        private static FlowLayoutPanel DrawingButtons() => new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
        };

        private Button DrawingButton(FlowLayoutPanel row, string caption, Action action, bool primary = false)
        {
            Button button = NewFlatButton(caption, 86, primary);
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
                if (_drawingTarget != null) FencePanelEdit.RequireModeling(_drawingTarget);
                RefreshFenceModeling();
                if (_drawingTarget != null) RefreshSceneBaseline();
                if (_drawingPaths.Count == 0 && _drawingTarget == null)
                    _drawingZ = _preferences.DrawingGroundZ;
                if (!FenceDesign.IsFinite(_drawingZ)) throw new InvalidOperationException("绘制标高无效。");
                if (_drawingDocument == null) BindDrawingDocument();
                _fenceEditor.ReleasePicker();
                if (!ViewportDrawing.TryBegin(this))
                    throw new InvalidOperationException("请先完成另一个工具中的视口绘制。");
                _drawingActive = true;
                ReadDrawingModifiers();
                RefreshWorkspaceInput();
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
                ViewportDrawing.End(this);
            }
            _drawingActive = false;
            _drawingWindow = IntPtr.Zero;
            _drawingAltHeld = _skipSnap = false;
            ResetDraftInput();
            RefreshWorkspaceInput();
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
            if (_drawingActive && _drawingPath != null) RememberDraft();
            ResetDraftInput();
            if (_drawingPath != null && !_drawingPath.CanBuild) _drawingPaths.Remove(_drawingPath);
            _drawingPath = null;
            _drawingPressed = false;
            _drawingPixel = null;
            _drawingDirty = true;
            UpdateDrawingControls();
        }

        private void ClearDrawing()
        {
            _undoDraft.Clear();
            _redoDraft.Clear();
            StopDrawing();
            RemoveDrawingPreview();
            _drawingPaths.Clear();
            _drawingPath = null;
            _loadedDrawingParameters = null;
            _originalDrawing = null;
            _drawingTarget = null;
            _targetInModeling = false;
            _drawingTargetPose = null;
            _existingBaseline = null;
            _appendDrawing = false;
            _drawingParametersChanged = false;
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
            if (_undoDraft.Count > 0) { RestoreDraft(false); return; }
            FencePath path = _drawingPaths.LastOrDefault();
            if (path == null) return;
            _redoDraft.Add(CaptureDraft());
            ResetDraftInput();
            if (path.IsClosed)
            {
                path.IsClosed = false;
                _drawingPath = path;
                UpdateDrawingControls();
                return;
            }
            path.PickedPosts.Remove(path.Nodes.Last().Id);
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
            RememberDraft();
            ResetDraftInput();
            path.IsClosed = !path.IsClosed;
            _drawingPath = path.IsClosed ? null : path;
            _drawingDirty = true;
            UpdateDrawingControls();
        }

        private bool InDrawingViewer()
        {
            if (InvokeRequired || !_drawingActive || !DrawingTabSelected || !DrawingDocumentIsCurrent()) return false;
            if (_drawingTarget != null && !FencePanelEdit.InModeling(_drawingTarget)) return false;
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

        private bool DrawingOrthogonal => _drawingOrthogonal.Checked || _drawingAltHeld;

        // 焦点常在 PS 视口，不能只依赖窗体的 KeyDown/KeyUp。
        private Keys ReadDrawingModifiers()
        {
            var keys = FenceEditWorkspace.ViewerModifiers();
            bool alt = (keys & Keys.Alt) != 0;
            bool skip = (keys & Keys.Shift) != 0;
            if (_drawingAltHeld != alt || _skipSnap != skip)
            {
                _drawingAltHeld = alt;
                _skipSnap = skip;
                if (!DrawingOrthogonal) _lockX = null;
                _drawingDirty = true;
            }
            return keys;
        }

        private static bool DrawingKeysAllowed(Keys keys) => (keys & ~(Keys.Shift | Keys.Alt)) == Keys.None;

        private void OnDrawingMove(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (!InDrawingViewer()) return;
            _drawingWindow = CursorWindow();
            bool navigating = (Control.MouseButtons & (MouseButtons.Middle | MouseButtons.Right)) != MouseButtons.None;
            Point? pixel = !navigating && DrawingKeysAllowed(ReadDrawingModifiers()) ? new Point(e.X, e.Y) : (Point?)null;
            if (_drawingPixel == pixel) return;
            _drawingPixel = pixel;
            _drawingDirty = true;
        }

        private void OnDrawingDown(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !InDrawingViewer() || !DrawingKeysAllowed(ReadDrawingModifiers())) return;
            _drawingWindow = CursorWindow();
            _drawingPressed = true;
            e.Handled = true;
            // 以视口的左键按下为落点，不等待宿主在模型拾取后的焦点或 MouseUp。
            _drawingPixel = new Point(e.X, e.Y);
            CommitDrawingPoint();
        }

        private void CommitDrawingPoint()
        {
            _drawingDirty = true;
            try
            {
                TxVector point = DrawingPoint(out TxSolid snappedPost);
                if (point == null)
                {
                    UpdateDrawingControls(_lengthText.Length > 0 ? "请输入有效长度并指定方向。" : "当前位置无法投影到绘制标高，请旋转视角后再选点。");
                    return;
                }
                if (_drawingPath != null && !UsableSegment(_drawingPath.Nodes.Last().Point(), point, DrawingParameters()))
                {
                    UpdateDrawingControls("该段太短，请拉开距离再选点。");
                    return;
                }
                if (_atFirst) { ToggleDrawingClosed(); _drawingPixel = null; return; }
                if (_drawingPath == null)
                {
                    if (snappedPost != null && _drawingPaths.Count == 0 && _drawingTarget == null)
                    {
                        var resource = FencePanelEdit.ComponentOf(snappedPost);
                        if (!FencePanelEdit.InModeling(resource))
                        {
                            StopDrawing();
                            SelectFence(resource);
                            return;
                        }
                        var design = FenceDesign.ReadSource(resource) == null ? null : FenceDesign.Load(resource);
                        if (design != null && Math.Abs(design.Paths[0].Nodes[0].Z - point.Z) > 0.01)
                            throw new InvalidOperationException("所选立柱与原围栏路径标高不同。");
                        BindDrawingTarget(resource, design, append: true);
                        SetFencePicker(resource);
                    }
                    RememberDraft();
                    if (snappedPost != null && _drawingPaths.Count == 0) _drawingZ = point.Z;
                    _drawingPath = new FencePath { StartPost = snappedPost };
                    _drawingPaths.Add(_drawingPath);
                }
                else RememberDraft();
                AddDrawingNode(_drawingPath, point, snappedPost);
                ResetDraftInput();
                _drawingPixel = null;
                UpdateDrawingControls();
            }
            catch (Exception ex) { UpdateDrawingControls("无法获取视口坐标。" + ex.Message); }
        }

        private static void AddDrawingNode(FencePath path, TxVector point, TxSolid snappedPost)
        {
            var node = new FencePathNode(Guid.NewGuid(), point);
            path.Nodes.Add(node);
            if (snappedPost != null) path.PickedPosts.Add(node.Id, snappedPost);
        }

        private void OnDrawingUp(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !_drawingPressed) return;
            _drawingPressed = false;
            e.Handled = true;
        }

        private void OnDrawingDoubleClick(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || _drawingPath?.CanBuild != true ||
                !InDrawingViewer() || !DrawingKeysAllowed(ReadDrawingModifiers())) return;
            e.Handled = true;
            FinishDrawing();
        }

        private bool HandleDrawingKey(Keys keyData)
        {
            if (!_drawingActive)
            {
                if (!DrawingTabSelected || _fenceEditor == null) return false;
                if (_drawingTools.Visible && (keyData == (Keys.Control | Keys.Z) && _undoNode.Enabled ||
                    keyData == (Keys.Control | Keys.Y) && _redoNode.Enabled)) return DraftKey(keyData);
                return keyData == Keys.Escape ? _fenceEditor.EndMove() : _fenceEditor.HandleShortcut(keyData);
            }
            if (DraftKey(keyData)) return true;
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

        private TxVector DrawingPoint(out TxSolid snappedPost)
        {
            snappedPost = null;
            if (!_drawingActive || !_drawingPixel.HasValue || _drawingViewer == null) return null;
            bool orthogonal = DrawingOrthogonal;
            _atFirst = false;
            var previous = _drawingPath?.Nodes.LastOrDefault();
            if (!_skipSnap && _drawingSnap.Checked && (_drawingTarget != null || _drawingPaths.Count == 0))
            {
                TxVector center = FencePanelEdit.PickPost(_drawingViewer, _drawingPixel.Value, out var post);
                if (center != null && (_drawingPaths.Count == 0 || Math.Abs(center.Z - _drawingZ) <= 0.01) &&
                    (_drawingTarget == null || FencePanelEdit.ComponentOf(post)?.Id == _drawingTarget.Id) &&
                    (previous == null || !orthogonal ||
                        Math.Abs(center.X - previous.X) <= 1e-6 || Math.Abs(center.Y - previous.Y) <= 1e-6))
                {
                    snappedPost = post;
                    return AdjustCandidate(center, ref snappedPost);
                }
            }
            TxVector point = ViewportDrawing.PointOnGround(_drawingViewer, _drawingPixel.Value, _drawingZ, !_skipSnap && _drawingSnap.Checked);
            return AdjustCandidate(point, ref snappedPost);
        }

        private static TxVector ConstrainDrawingPoint(FencePathNode last, TxVector point, bool orthogonal)
        {
            if (point == null || !orthogonal || last == null) return point;
            return Math.Abs(point.X - last.X) >= Math.Abs(point.Y - last.Y)
                ? new TxVector(point.X, last.Y, point.Z) : new TxVector(last.X, point.Y, point.Z);
        }

        private FenceParameters DrawingParameters(FenceParameters draft = null)
        {
            var parameters = (draft ?? _loadedDrawingParameters ?? _preferences.Parameters).Copy();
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

        private List<BaseSegmentChain> DrawingChains(TxVector candidate, double? previewZ = null)
        {
            var chains = new List<BaseSegmentChain>(_drawingPaths.Count);
            foreach (FencePath path in _drawingPaths)
            {
                var nodes = previewZ.HasValue
                    ? path.Nodes.Select(node => new FencePathNode(node.Id, new TxVector(node.X, node.Y, previewZ.Value))).ToList()
                    : path.Nodes;
                var chain = FenceDesign.CreateChain(nodes, previewZ ?? _drawingZ, path.IsClosed, path == _drawingPath ? candidate : null);
                if (path.StartPost != null)
                {
                    TxVector start = path.Nodes[0].Point();
                    chain.ReuseStartPost = path.StartPost.IsValid() && FencePanelEdit.TryPost(path.StartPost, out _, out TxVector post) &&
                        FencePanelEdit.Length(start, post) <= 0.01 && Math.Abs(start.Z - post.Z) <= 0.01;
                }
                chains.Add(chain);
            }
            return chains;
        }

        private void UpdateDrawingPreview(object sender, EventArgs e) => UpdateDrawingPreview();

        private void UpdateDrawingPreview(FencePreferences settings = null)
        {
            if (_closingFence || _switchingWorkspaces && settings == null) return;
            if (_observedGeneration != SceneUndoScope.DocumentGeneration) WatchActiveSelection();
            if (_drawingDocument != null && !DrawingDocumentIsCurrent())
            {
                ClearDrawing();
                SetFencePicker(null);
                WatchActiveSelection();
                UpdateDrawingControls("工程已切换。请在当前工程重新开始绘制。");
                return;
            }
            if (!DrawingTabSelected || _drawingDocument == null) return;
            try
            {
                RefreshFenceModeling();
                if (_fenceEditor.IsMoving && Control.MouseButtons != MouseButtons.None) return;
                RefreshSceneBaseline();
                if (settings == null)
                {
                    // 鼠标静止时按下或松开 Alt 也要刷新当前段。
                    if (_drawingActive) ReadDrawingModifiers();
                    if (!_drawingDirty) return;
                    _drawingDirty = false;
                }
                var parameters = DrawingParameters(settings?.Parameters);
                double? previewZ = _drawingTarget == null ? settings?.DrawingGroundZ : null;
                double ground = previewZ ?? _drawingZ;
                TxVector candidate = settings == null ? DrawingPoint(out _) : null;
                var chains = DrawingChains(candidate, previewZ);
                var startPoints = _drawingPaths.Select(path => new TxVector(path.Nodes[0].X, path.Nodes[0].Y, ground)).ToList();
                if (_drawingPath == null && candidate != null) startPoints.Add(candidate);
                if (startPoints.Count == 0 && _existingBaseline == null)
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
                bool anchorsValid = DrawingPostsAreCurrent();
                FenceLayout layout = anchorsValid && widthValid && length / parameters.MeshNominalWidth + segmentCount <= 300
                    ? FenceLayoutPlanner.PlanDrawing(chains, ground, parameters, null) : null;
                FencePathUpdate change = null;
                string previewIssue = anchorsValid ? null : "草稿吸附的立柱已移动或删除，请撤销对应的草稿节点后重新拾取。";
                bool editingSavedPath = _drawingTarget != null && !_appendDrawing;
                if (_targetInModeling && layout != null && (HasDrawingChanges() || candidate != null || settings != null))
                {
                    try
                    {
                        change = new FencePathUpdate(_drawingTarget, _appendDrawing ? null : _originalDrawing, layout,
                            parameters, DrawingAnchors(), Log, _existingBaseline);
                        layout = change.Added;
                    }
                    catch (InvalidOperationException ex) { layout = null; previewIssue = ex.Message; }
                }
                else if (editingSavedPath) layout = null;
                if (_drawingPreview?.IsValid() != true)
                    _drawingPreview = _drawingDocument.PhysicalRoot.CreateManipulator(
                        new TxManipulatorCreationData("TxTools 围栏预览", new TxTransformation()));
                bool drawDraft = anchorsValid && !editingSavedPath;
                FenceViewport.Draw(_drawingPreview, drawDraft ? (IReadOnlyList<BaseSegmentChain>)chains : Array.Empty<BaseSegmentChain>(),
                    layout, parameters, drawDraft ? (IEnumerable<TxVector>)startPoints : Array.Empty<TxVector>(), anchorsValid ? invalid : null,
                    _existingBaseline, change?.Removed, editingSavedPath, ground,
                    _drawingPaths.Where(path => path.StartPost != null && path.Nodes.Count > 0 && path.StartPost.IsValid())
                        .Select(path => path.Nodes[0].Point()));
                var hint = SegmentHint(candidate);
                if (hint.Length > 0)
                {
                    var overlay = new FenceViewport.EditPreview(_drawingPreview);
                    if (_atFirst) overlay.Marker(candidate, FenceViewport.EditPreview.Added, 35);
                    var screen = _drawingViewer.PointScreenCoordinates(candidate);
                    var label = screen == null ? candidate : _drawingViewer.PointWorldCoordinates(
                        new TxVector(screen.X + 16, screen.Y - 22, screen.Z), candidate);
                    _drawingPreview.AddElement(new TxManipulatorTextElementData(new TxTransformation { Translation = label ?? candidate }, hint)
                        { Color = FenceViewport.EditPreview.Fixed, Pickable = false, AlwaysOnTop = true, Unzoomable = true });
                    _drawingPreview.Display();
                }
                (_drawingViewer ?? TxApplication.ViewersManager.GraphicViewer)?.Refresh();
                string counts = layout == null ? "仅预览中心线" : $"{layout.Posts.Count} 根立柱 · {layout.Panels.Count} 片网片";
                if (!widthValid) counts = "标称网片太窄，请增大宽度或减小外框截面";
                int nodes = _drawingPaths.Sum(path => path.Nodes.Count);
                string saved = _existingBaseline == null ? "" :
                    $"\n当前围栏 {_existingBaseline.Posts.Count} 根立柱 · {_existingBaseline.Panels.Count} 片网片或门";
                string draft = _drawingPaths.Count == 0 || editingSavedPath && change == null && !HasDrawingChanges() ? "" :
                    $"\n草稿 {_drawingPaths.Count} 条路径 · {nodes} 个节点 · {length:F0} mm · {counts}";
                UpdateDrawingControls((hint.Length > 0 ? hint + " · " : "") + DrawingInstruction() + saved + draft + (invalid == null ? "" : " · 当前段太短") +
                    (previewIssue == null ? "" : "\n" + previewIssue));
                _previewErrorLogged = false;
            }
            catch (Exception ex)
            {
                RemoveDrawingPreview();
                if (!_previewErrorLogged) Log("[绘制] 三维预览失败：" + ex.Message);
                _previewErrorLogged = true;
                UpdateDrawingControls(_drawingTarget != null && !_targetInModeling
                    ? DrawingInstruction() : "三维预览暂不可用。已确认的路径仍可生成。");
            }
        }

        private void RefreshSceneBaseline()
        {
            if (_drawingTarget == null) return;
            int now = Environment.TickCount;
            if (unchecked(now - _lastBaselineCheck) < 750) return;
            _lastBaselineCheck = now;
            if (!_drawingTarget.IsValid())
            {
                ClearDrawing();
                _drawingDirty = false;
                UpdateDrawingControls("所选围栏已从当前工程移除，请重新拾取。");
                return;
            }
            string saved = FenceDesign.ReadSource(_drawingTarget);
            if (saved != _originalDrawing?.Source && !_drawingActive && !HasDrawingChanges())
            {
                var latest = saved == null ? null : FenceDesign.Load(_drawingTarget);
                _drawingPaths.Clear();
                _drawingPath = null;
                _drawingParametersChanged = false;
                BindDrawingTarget(_drawingTarget, latest, _appendDrawing);
                _existingBaseline = null;
            }
            var solids = FencePanelEdit.Owned<TxSolid>(_drawingTarget);
            if (_existingBaseline?.IsCurrent(solids) == true) return;
            _existingBaseline = new FenceSceneBaseline(_drawingTarget, solids, Log);
            RefreshContinuationPosts();
            if (_originalDrawing == null && _drawingPaths.Count == 0 && _existingBaseline.Posts.Count > 0)
                _drawingZ = _existingBaseline.Posts[0].Value.Z;
            if (_targetInModeling && !_appendDrawing && _originalDrawing != null && !HasDrawingChanges() &&
                !FencePathUpdate.MatchesOriginal(_existingBaseline, _originalDrawing)) StartSceneContinuation();
            _drawingDirty = true;
        }

        private void RefreshContinuationPosts()
        {
            if (!_appendDrawing) return;
            foreach (var path in _drawingPaths.Where(item => item.Nodes.Count > 0 && item.StartPostId != null))
            {
                var live = _existingBaseline.Posts.FirstOrDefault(item => item.Key.Id == path.StartPostId);
                if (live.Key == null || Math.Abs(live.Value.Z - _drawingZ) > 0.01) continue;
                path.StartPost = live.Key;
                var first = path.Nodes[0];
                path.Nodes[0] = new FencePathNode(first.Id, live.Value);
                path.PickedPosts[first.Id] = live.Key;
            }
        }

        private void StartSceneContinuation()
        {
            _appendDrawing = true;
            _drawingPaths.Clear();
            _drawingPath = null;
        }

        private string DrawingInstruction()
        {
            if (_drawingTarget != null && !_targetInModeling)
                return FencePanelEdit.CanEnterModeling(_drawingTarget)
                    ? $"已选「{_drawingTarget.Name}」。请点击【进入建模】或在 PS 中进入建模后编辑。"
                    : $"已选「{_drawingTarget.Name}」。当前无法进入建模，请在 PS 中检查资源状态。";
            if (_drawingActive)
            {
                string mode = DrawingOrthogonal ? "正交" : "自由";
                if (_drawingPath?.StartPost?.IsValid() == true)
                    return $"{mode} · 从立柱「{_drawingPath.StartPost.Name}」续画。左键选取下一点，Esc 断开另起。";
                return _drawingPath == null ? "在 PS 三维视口任意位置左键选取新起点。"
                    : $"{mode} · 继续左键选点，Esc 断开另起，双击或点击完成本次绘制。";
            }
            if (_drawingTarget != null)
            {
                if (_appendDrawing && !HasDrawingChanges()) return "已读取现场立柱和网片。可从立柱续画或新增路径。";
                return HasDrawingChanges() ? "已修改路径。点击「更新已有围栏」应用到当前资源。"
                    : "正在编辑已有围栏路径，可继续绘制或撤销路径末点。";
            }
            if (_drawingPaths.Count == 0) return "点击【开始绘制】后，可直接在当前工程的空白处落点。";
            return "可继续绘制或生成新围栏，每条路径至少需要两个节点。";
        }

        private void UpdateDrawingControls(string message = null)
        {
            if (_drawingStatus == null || _fenceEditor == null) return;
            bool hasPaths = _drawingPaths.Count > 0;
            bool editingPath = _drawingTarget != null;
            bool canEditPath = !editingPath || _targetInModeling;
            FencePath lastPath = _drawingPath ?? _drawingPaths.LastOrDefault();
            _startDrawing.Visible = !_drawingActive;
            _startDrawing.Enabled = canEditPath && !_drawingActive;
            _startDrawing.Text = editingPath && !hasPaths ? "继续绘制" :
                !hasPaths ? "开始绘制" : _drawingPath == null ? "绘制新路径" : "继续绘制";
            _undoNode.Enabled = (hasPaths || _undoDraft.Count > 0) && canEditPath;
            _redoNode.Enabled = _redoDraft.Count > 0 && canEditPath;
            _redoNode.Visible = _drawingActive || _redoNode.Enabled;
            _undoNode.Visible = _drawingActive || _undoNode.Enabled;
            _breakDrawing.Visible = _drawingActive;
            _breakDrawing.Enabled = _drawingActive && _drawingPath != null;
            _finishDrawing.Visible = _drawingActive;
            _finishDrawing.Enabled = _drawingActive;
            _closePath.Enabled = canEditPath && lastPath?.Nodes.Count >= 3;
            _closePath.Visible = _drawingActive || _closePath.Enabled;
            _closePath.Text = lastPath?.IsClosed == true ? "打开闭环" : "闭合路径";
            _clearDrawing.Enabled = _drawingActive || (!editingPath && hasPaths) || HasDrawingChanges();
            _clearDrawing.Visible = _clearDrawing.Enabled;
            _savedFence.Enabled = !_drawingActive;
            _newFence.Visible = editingPath;
            _newFence.Enabled = !_drawingActive;
            _enterModeling.Visible = editingPath && !_targetInModeling;
            _enterModeling.Enabled = editingPath && !_targetInModeling && !_drawingActive &&
                FencePanelEdit.CanEnterModeling(_drawingTarget);
            _editWorkspace.Enabled = !_drawingActive;
            _fenceEditor.SetTargetNeedsModeling(editingPath && !_targetInModeling);
            _btnGenerate.Text = !DrawingTabSelected ? "生成围栏" : editingPath ? "更新已有围栏" : "生成新围栏";
            bool draft = HasDrawingChanges();
            _btnGenerate.Enabled = !DrawingTabSelected || (canEditPath && !_drawingActive && draft);
            _btnGenerate.Visible = !DrawingTabSelected || !_showEditWorkspace || draft;
            _btnUndoLast.Visible = !(_showEditWorkspace && DrawingTabSelected) && _lastBatch?.Count > 0;
            _drawingStatus.Text = message ?? DrawingInstruction();
        }

        private void ShowFenceContextMessage(string message)
        {
            if (_showEditWorkspace) _fenceEditor.ShowContextMessage(message);
            else UpdateDrawingControls(message);
        }

        private void BindDrawingTarget(TxComponent owner, FenceDesign design, bool append = false)
        {
            var pose = design?.OwnerPose ?? new TxTransformation(owner.AbsoluteLocation);
            BindDrawingDocument();
            _undoDraft.Clear();
            _redoDraft.Clear();
            _drawingTarget = owner;
            _targetInModeling = FencePanelEdit.InModeling(owner);
            _drawingTargetPose = pose;
            _originalDrawing = design;
            _loadedDrawingParameters = design?.Parameters;
            _appendDrawing = append || design == null;
            if (design != null) _drawingZ = design.Paths[0].Nodes[0].Z;
            if (!_appendDrawing) _drawingPaths.AddRange(design.Paths.Select(path => new FencePath
            {
                Nodes = new List<FencePathNode>(path.Nodes), IsClosed = path.IsClosed,
                StartPost = path.StartPost, StartPostId = path.StartPostId
            }));
            _lastBaselineCheck = unchecked(Environment.TickCount - 750);
            _drawingDirty = true;
        }

        private bool HasDrawingChanges()
        {
            var paths = _drawingPaths.Where(path => path.CanBuild).ToList();
            if (paths.Count == 0) return false;
            if (_appendDrawing || _originalDrawing == null || _drawingParametersChanged || paths.Count != _originalDrawing.Paths.Count) return true;
            return paths.Where((path, i) => path.IsClosed != _originalDrawing.Paths[i].IsClosed ||
                !path.Nodes.Select(node => node.Id).SequenceEqual(_originalDrawing.Paths[i].Nodes.Select(node => node.Id))).Any();
        }

        private void GenerateDrawing()
        {
            if (_drawingActive || !HasDrawingChanges()) return;
            if (_drawingTarget != null && !FencePanelEdit.InModeling(_drawingTarget))
            {
                RefreshFenceModeling();
                UpdateDrawingControls("请先进入所选围栏的建模状态，再更新已有围栏。");
                return;
            }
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
            if (!DrawingPostsAreCurrent())
            {
                UpdateDrawingControls("草稿吸附的立柱已移动或删除，请撤销对应的草稿节点后重新拾取。");
                return;
            }
            var chains = DrawingChains(null);
            for (int i = 0; i < chains.Count; i++)
            {
                if (_drawingPaths[i].CanBuild && (_drawingPaths[i].StartPost != null || _drawingPaths[i].StartPostId != null) && !chains[i].ReuseStartPost)
                {
                    UpdateDrawingControls("续画起点的原立柱已移动或删除，请撤销该路径后重新拾取。");
                    return;
                }
            }
            if (chains.SelectMany(chain => chain.Segments).Any(segment => !UsableSegment(segment.Start, segment.End, parameters)))
            {
                UpdateDrawingControls("路径含有太短的区段，请调整参数或撤销末点。");
                return;
            }

            _btnGenerate.Enabled = false;
            _fenceEditor.ReleasePicker();
            RemoveDrawingPreview();
            SceneCreationBatch batch = null;
            try
            {
                FenceLayout layout = FenceLayoutPlanner.PlanDrawing(chains, _drawingZ, parameters, Log);
                if (_drawingTarget != null)
                {
                    ApplyDrawingChanges(layout, parameters);
                    return;
                }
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
                            TrackDrawingBuild(batch, build);
                            batch.AddNewContainer(build.Container);
                        }
                        undo.EnsureDocument();
                        if (build.Container == null || !CompleteDrawingBuild(layout, parameters, build))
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
                OpenCommittedFence(build.Container,
                    $"已生成 {build.PostCount} 根立柱和 {layout.Panels.Count} 片网片。可在当前页继续编辑或绘制。");
            }
            catch (Exception ex)
            {
                _drawingDirty = true;
                Log("[绘制] " + ex);
                if (batch != null && batch.Count > 0 && DrawingDocumentIsCurrent())
                {
                    _lastBatch = batch;
                    UpdateDrawingControls("生成失败，仍有生成物。可用「清理上次生成」移除。");
                }
                else UpdateDrawingControls((_drawingTarget == null ? "生成失败。" : "更新失败。") + ex.Message);
            }
        }

        private void ApplyDrawingChanges(FenceLayout layout, FenceParameters parameters)
        {
            var owner = _drawingTarget;
            FencePanelEdit.SetEditingScope(owner);
            if (!owner.IsValid() || FenceDesign.ReadSource(owner) != _originalDrawing?.Source)
                throw new InvalidOperationException("该围栏路径已在场景中变更，请退出后重新编辑。");
            var pose = owner.AbsoluteLocation;
            foreach (var probe in new[] { new TxVector(), new TxVector(1000, 0, 0), new TxVector(0, 0, 1000) })
            {
                var before = _drawingTargetPose.Transform(probe);
                var now = pose.Transform(probe);
                if (FencePanelEdit.Length(before, now) > 0.01 || Math.Abs(before.Z - now.Z) > 0.01)
                    throw new InvalidOperationException("原围栏资源已移动，请退出后重新编辑路径。");
            }

            var anchors = DrawingAnchors().ToList();
            var change = new FencePathUpdate(owner, _appendDrawing ? null : _originalDrawing, layout, parameters, anchors, Log);
            var anchor = anchors.FirstOrDefault(post => _lastBatch?.Contains(post) == true);
            var track = change.Removed.Count > 0 ? TrackFenceReplacement(change.Removed) :
                anchor == null ? null : TrackFenceReplacement(new[] { anchor });
            var batch = new SceneCreationBatch();
            var build = new BuildResult();
            bool removed = false;
            using (var undo = SceneUndoScope.Begin(_drawingDocument, "更新已有围栏"))
            {
                try
                {
                    try { FenceGeometryBuilder.Build(change.Added, parameters, Log, build, true, owner); }
                    finally { TrackDrawingBuild(batch, build); }
                    undo.EnsureDocument();
                    if (!CompleteDrawingBuild(change.Added, parameters, build))
                        throw new InvalidOperationException("更新所需的网片或立柱未完整生成。");
                    foreach (var part in change.Removed)
                    {
                        undo.EnsureDocument();
                        part.Delete();
                        removed = true;
                    }
                    var saved = _appendDrawing && _originalDrawing != null
                        ? _originalDrawing.Paths.Concat(_drawingPaths).ToList() : _drawingPaths;
                    FenceDesign.Save(owner, saved, parameters);
                    foreach (var group in change.Groups) FencePanelEdit.RemoveEmptyGroup(group, Log);
                }
                catch (Exception ex)
                {
                    if (!removed && batch.Count > 0 && DrawingDocumentIsCurrent()) batch.RemoveCreated(Log);
                    if (removed || batch.Count > 0)
                        throw new InvalidOperationException("原资源已部分更新，可在 PS 中撤销本次更新。", ex);
                    throw;
                }
            }

            track?.Invoke(build.CreatedSolids.Cast<ITxObject>().Concat(build.PanelGroups).Concat(build.PostGroups));
            OpenCommittedFence(owner, $"已更新「{owner.Name}」，修改已应用到原围栏，可在 PS 中撤销。");
        }

        private void OpenCommittedFence(TxComponent owner, string message)
        {
            ClearDrawing();
            _fenceEditor.ClearSelection();
            try { SelectFence(owner); }
            catch (Exception ex)
            {
                Log("[围栏] 无法自动载入已提交的围栏：" + ex.Message);
                message += "\n可重新拾取该围栏进入编辑。";
            }
            UpdateDrawingControls(message);
        }

        private IEnumerable<TxSolid> DrawingAnchors() =>
            _drawingPaths.Where(path => path.CanBuild).SelectMany(path =>
                path.PickedPosts.Values.Concat(path.StartPost == null ? Array.Empty<TxSolid>() : new[] { path.StartPost }))
                .GroupBy(post => post.Id).Select(group => group.First());

        private bool DrawingPostsAreCurrent() => _drawingPaths.All(path => path.Nodes.All(node =>
            !path.PickedPosts.TryGetValue(node.Id, out TxSolid post) ||
            post.IsValid() && FencePanelEdit.TryPost(post, out _, out TxVector point) &&
            FencePanelEdit.Length(node.Point(), point) <= 0.01 && Math.Abs(node.Z - point.Z) <= 0.01));

        private static void TrackDrawingBuild(SceneCreationBatch batch, BuildResult build)
        {
            foreach (var solid in build.CreatedSolids) batch.Add(solid);
            foreach (var group in build.PanelGroups.Concat(build.PostGroups)) batch.AddNewContainer(group);
        }

        private static bool CompleteDrawingBuild(FenceLayout layout, FenceParameters parameters, BuildResult build) =>
            build.PostCount == layout.Posts.Count && build.FrameRailCount == layout.Panels.Count * 4 &&
            build.MeshPanelCount == layout.Panels.Count &&
            build.BaseplateCount == (parameters.BaseplateMode == BaseplateMode.WithBaseplate ? layout.Posts.Count : 0);
    }
}
