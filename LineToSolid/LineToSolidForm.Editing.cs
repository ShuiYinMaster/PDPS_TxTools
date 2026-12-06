using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;
using static TxTools.LineToSolid.RouteVectors;

namespace TxTools.LineToSolid
{
    public partial class LineToSolidForm
    {
        private TxObjEditBoxCtrl _savedResource;
        private TableLayoutPanel _resourceRow, _selectionPanel, _editTargetRow;
        private ComboBox _editTarget;
        private Button _loadRoute, _editPoints, _applyPosition, _applyLength, _insertPoint, _deletePoint, _undoEdit;
        private FlowLayoutPanel _chamferRow;
        private NumericUpDown _chamferSetback;
        private Label _selectionTitle, _coordinateLabel;
        private NumericUpDown[] _coordinate;
        private NumericUpDown _segmentLength;
        private CheckBox _moveAll, _hideOriginal;
        private RouteDesign _editingRoute;
        private RouteMode? _editMode;
        private RouteOptions _beforeEditing;
        private readonly List<TxSolid> _hiddenOriginals = new List<TxSolid>();
        private Stack<Action> _editHistory = new Stack<Action>();
        private RouteHandle? _selectedHandle;
        private readonly Dictionary<RouteMode, EditDraft> _editDrafts = new Dictionary<RouteMode, EditDraft>();

        private sealed class EditDraft
        {
            internal List<DrawnPath> Paths;
            internal DrawnPath ActivePath;
            internal Stack<Action> History = new Stack<Action>();
            internal RouteHandle? Selection;
            internal double Elevation;
            internal RouteOptions Options;
        }

        private void BuildRouteEditingRows(TableLayoutPanel layout)
        {
            _resourceRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Margin = Padding.Empty
            };
            _resourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _resourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _resourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _resourceRow.Controls.Add(new Label { Text = "已有线槽、水管", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            _savedResource = new TxObjEditBoxCtrl
            {
                Dock = DockStyle.Fill, Height = 28, Font = FormUiKit.BaseFont, ListenToPick = true,
                AccessibleName = "在当前 PS 工程拾取已有线槽、水管"
            };
            PickFocus.Wire(_savedResource);
            _loadRoute = NewActionButton("载入编辑", LoadEditingRoute);
            _resourceRow.Controls.Add(_savedResource, 1, 0);
            _resourceRow.Controls.Add(_loadRoute, 2, 0);
            AddDrawingRow(layout, _resourceRow);

            _editTargetRow = MkParamTable();
            _editTarget = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Font = FormUiKit.BaseFont, AccessibleName = "编辑对象"
            };
            _editTarget.Items.AddRange(new object[] { "线槽", "水管" });
            _editTarget.SelectedIndexChanged += (s, e) => ChangeEditTarget();
            AddRow(_editTargetRow, "编辑对象", _editTarget);
            AddDrawingRow(layout, _editTargetRow);

            _editPoints = NewActionButton("编辑路线", ToggleViewportEditor);
            var mode = NewDrawingRow();
            mode.Controls.Add(_editPoints);
            AddDrawingRow(layout, mode);

            _selectionPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Margin = Padding.Empty
            };
            _selectionPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _selectionTitle = new Label { Font = FormUiKit.BoldFont, AutoSize = true };
            AddDrawingRow(_selectionPanel, _selectionTitle);
            _coordinateLabel = new Label { Text = "世界坐标（mm）", AutoSize = true };
            AddDrawingRow(_selectionPanel, _coordinateLabel);
            var coordinates = NewDrawingRow();
            _coordinate = new NumericUpDown[3];
            for (int i = 0; i < _coordinate.Length; i++)
            {
                string axis = "XYZ"[i].ToString();
                var number = MkNud(0, -2000000000m, 2000000000m, 3);
                number.Width = 88;
                number.AccessibleName = "世界坐标 " + axis;
                number.KeyDown += (s, e) => ApplyOnEnter(e, ApplyPosition);
                _coordinate[i] = number;
                coordinates.Controls.Add(new Label { Text = axis, AutoSize = true, Margin = new Padding(0, 6, 0, 0) });
                coordinates.Controls.Add(number);
            }
            _applyPosition = NewActionButton("应用位置", ApplyPosition);
            coordinates.Controls.Add(_applyPosition);
            AddDrawingRow(_selectionPanel, coordinates);

            var lengthRow = NewDrawingRow();
            lengthRow.Controls.Add(new Label { Text = "段长（mm）", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });
            _segmentLength = MkNud(1, 0.001m, 4000000000m, 3);
            _segmentLength.Width = 104;
            _segmentLength.KeyDown += (s, e) => ApplyOnEnter(e, ApplyLength);
            _applyLength = NewActionButton("应用段长", ApplyLength);
            lengthRow.Controls.Add(_segmentLength);
            lengthRow.Controls.Add(_applyLength);
            AddDrawingRow(_selectionPanel, lengthRow);

            var actions = NewDrawingRow();
            _insertPoint = NewActionButton("插入中点", InsertPoint);
            _deletePoint = NewActionButton("删除节点", DeletePoint);
            _undoEdit = NewActionButton("撤销编辑", UndoRouteEdit);
            actions.Controls.AddRange(new Control[] { _insertPoint, _deletePoint, _undoEdit });
            AddDrawingRow(_selectionPanel, actions);

            _chamferRow = NewDrawingRow();
            _chamferRow.Controls.Add(new Label { Text = "退距（mm）", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });
            _chamferSetback = MkNud(200, 0.001m, 2000000000m, 3);
            _chamferSetback.Width = 96;
            _chamferSetback.AccessibleName = "45 度倒角两侧退距";
            _chamferRow.Controls.Add(_chamferSetback);
            _chamferRow.Controls.Add(NewActionButton("45° 倒角", ChamferCorner));
            AddDrawingRow(_selectionPanel, _chamferRow);

            var toggles = NewDrawingRow();
            _moveAll = new CheckBox { Text = "整体平移当前路线", AutoSize = true };
            _hideOriginal = new CheckBox { Text = "隐藏当前原实体", AutoSize = true, Checked = true };
            _moveAll.CheckedChanged += (s, e) => UpdateSelectionControls();
            _hideOriginal.CheckedChanged += (s, e) => UpdateOriginalVisibility();
            toggles.Controls.AddRange(new Control[] { _moveAll, _hideOriginal });
            AddDrawingRow(_selectionPanel, toggles);
            AddDrawingRow(layout, _selectionPanel);
            _selectionPanel.Visible = false;
        }

        private void LoadEditingRoute()
        {
            if (_building || _drawingActive || _draft.Count > 0 || !EnsureCurrentScene()) return;
            try
            {
                ITxObject picked = _savedResource.Object;
                var design = RouteDesign.Load(picked, _sceneDocument);
                _beforeEditing = CollectOptions();
                _editingRoute = design;
                _savedResource.Object = design.Owner;
                _savedResource.LoseFocus();
                OpenEditTarget(design.ModeForSelection(picked));
            }
            catch (Exception ex)
            {
                if (_editingRoute != null) ClearRouteDraft();
                DrawingChanged(ex.Message);
            }
        }

        private void ChangeEditTarget()
        {
            if (_editingRoute == null || !_editMode.HasValue || _editTarget.SelectedIndex < 0) return;
            var mode = (RouteMode)_editTarget.SelectedIndex;
            if (_editMode == mode || _building || _drag != null || _drawingActive || !EnsureCurrentScene()) return;
            try
            {
                _editingRoute.EnsureCurrent();
                OpenEditTarget(mode);
            }
            catch (Exception ex)
            {
                _editTarget.SelectedIndex = (int)_editMode.Value;
                DrawingChanged(ex.Message);
            }
        }

        private void OpenEditTarget(RouteMode mode)
        {
            if (_editingRoute.Part(mode) == null) throw new InvalidOperationException("该资源没有可编辑的此类对象。");
            if (!_editDrafts.TryGetValue(mode, out var next))
            {
                var routes = _editingRoute.GetWorldPaths(mode);
                next = new EditDraft
                {
                    Paths = routes.Select(route =>
                    {
                        var path = new DrawnPath { Closed = route.Closed };
                        path.Nodes.AddRange(route.Nodes.Select(Vector));
                        return path;
                    }).ToList(),
                    Elevation = routes[0].Nodes[0].Z,
                    Options = _editingRoute.EditOptions(mode, routes)
                };
                if (!next.Paths.Last().Closed) next.ActivePath = next.Paths.Last();
            }
            StopViewportEditor();
            if (_editMode.HasValue)
            {
                _editDrafts[_editMode.Value] = new EditDraft
                {
                    Paths = _draft.ToList(), ActivePath = _activePath, History = _editHistory,
                    Selection = _selectedHandle, Elevation = _drawingZ, Options = CollectOptions()
                };
            }
            _editMode = mode;
            _draft.Clear();
            _draft.AddRange(next.Paths);
            _activePath = next.ActivePath;
            _editHistory = next.History;
            _selectedHandle = next.Selection;
            _drawingZ = next.Elevation;
            _moveAll.Checked = false;
            _editTarget.SelectedIndex = (int)mode;
            ApplyOptions(next.Options);
            _tabs.SelectedTab = mode == RouteMode.Tray ? _tabRect : _tabCyl;
            _buildStatus.Text = $"正在编辑「{_editingRoute.Owner.Name}」中的{EditTargetName}。";
            DrawingChanged();
            StartViewportEditor();
        }

        private string EditTargetName => SelectedMode == RouteMode.Tray ? "线槽" : "水管";

        private void ClearRouteDraft()
        {
            var previous = _beforeEditing;
            _beforeEditing = null;
            _editingRoute = null;
            _editMode = null;
            _editDrafts.Clear();
            ResetPaths();
            _moveAll.Checked = false;
            if (previous != null)
            {
                ApplyOptions(previous);
                _buildStatus.Text = "已退出路径编辑。";
            }
            DrawingChanged();
        }

        private void UpdateOriginalVisibility()
        {
            if (!_viewportEditing || _editingRoute == null || !_hideOriginal.Checked)
            {
                RestoreOriginalVisibility();
                return;
            }
            if (_hiddenOriginals.Count != 0) return;
            try
            {
                _editingRoute.EnsureCurrent();
                RouteMode mode = SelectedMode;
                var group = _editingRoute.GetOriginalGroup(_sceneDocument, mode);
                foreach (var solid in _editingRoute.GetOriginalSolids(_sceneDocument, mode, group))
                {
                    if (solid.Visibility != TxDisplayableObjectVisibility.All) continue;
                    _hiddenOriginals.Add(solid);
                    solid.Blank();
                }
            }
            catch (Exception ex)
            {
                RestoreOriginalVisibility();
                Log("[路线编辑] 隐藏原实体失败：" + ex.Message);
                _drawingMessage = "原实体保持显示，仍可编辑路线手柄。";
            }
            _overlayDirty = true;
        }

        private void RestoreOriginalVisibility()
        {
            foreach (var solid in _hiddenOriginals)
            {
                try { if (solid.IsValid()) solid.Display(); }
                catch (Exception ex) { Log("[路线编辑] 恢复原实体显示失败：" + ex.Message); }
            }
            _hiddenOriginals.Clear();
            _overlayDirty = true;
        }

        private void UpdateSelectionControls()
        {
            if (_selectionPanel == null) return;
            _selectionPanel.Visible = _viewportEditing;
            bool selected = _selectedHandle.HasValue && _viewportEditing;
            var handle = _selectedHandle.GetValueOrDefault();
            bool available = selected && _drag == null && !_building;
            bool segment = selected && handle.IsSegment;
            _selectionTitle.Text = !selected ? "在视口点击节点或线段"
                : $"路径 {handle.PathIndex + 1} · {(segment ? "线段" : "节点")} {handle.Index + 1}";
            _coordinateLabel.Text = segment ? "线段中点 XYZ（mm）" : "节点世界 XYZ（mm）";
            _applyPosition.Enabled = available;
            foreach (var control in _coordinate) control.Enabled = available;
            _coordinate[2].Enabled = available && !LockedZ.HasValue;
            _segmentLength.Enabled = _applyLength.Enabled = available && segment;
            _insertPoint.Enabled = available && segment;
            _deletePoint.Enabled = available && !segment &&
                _draft[handle.PathIndex].Nodes.Count > (_draft[handle.PathIndex].Closed ? 3 : 2);
            _chamferRow.Visible = selected && !segment &&
                (_draft[handle.PathIndex].Closed || (handle.Index > 0 && handle.Index < _draft[handle.PathIndex].Nodes.Count - 1));
            _chamferRow.Enabled = available;
            _undoEdit.Enabled = _drag == null && !_building && _editHistory.Count > 0;
            _moveAll.Enabled = _drag == null && !_building;
            _hideOriginal.Visible = _editingRoute != null;
        }

        private void RefreshSelectedNumbers()
        {
            if (!_selectedHandle.HasValue)
            {
                foreach (var input in _coordinate) input.Text = "";
                _segmentLength.Text = "";
                return;
            }
            var handle = _selectedHandle.Value;
            RoutePoint anchor = HandleAnchor(handle);
            SetNumeric(_coordinate[0], anchor.X);
            SetNumeric(_coordinate[1], anchor.Y);
            SetNumeric(_coordinate[2], anchor.Z);
            foreach (var input in _coordinate) input.Text = input.Value.ToString("F3");
            if (handle.IsSegment)
            {
                var path = _draft[handle.PathIndex];
                SetNumeric(_segmentLength, (Point(path.Nodes[EndIndex(path, handle.Index)]) - Point(path.Nodes[handle.Index])).Length);
                _segmentLength.Text = _segmentLength.Value.ToString("F3");
            }
            else _segmentLength.Text = "";
        }

        private static void ApplyOnEnter(KeyEventArgs e, Action apply)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            apply();
        }

        private void ApplyPosition()
        {
            if (!_applyPosition.Enabled || !EnsureCurrentScene() || !_selectedHandle.HasValue) return;
            RouteHandle handle = _selectedHandle.Value;
            var target = new RoutePoint((double)_coordinate[0].Value, (double)_coordinate[1].Value, (double)_coordinate[2].Value);
            RoutePoint anchor = HandleAnchor(handle);
            RoutePoint delta = RouteConstraints.AtElevation(target, LockedZ) - anchor;
            if (delta.Length < 1e-6) return;
            ApplyRouteEdit(() => MoveNodes(EditNodes(handle), delta));
        }

        private void ApplyLength()
        {
            if (!_applyLength.Enabled || !EnsureCurrentScene() || !_selectedHandle.HasValue) return;
            RouteHandle handle = _selectedHandle.Value;
            var path = _draft[handle.PathIndex];
            int end = EndIndex(path, handle.Index);
            var startPoint = Point(path.Nodes[handle.Index]);
            var direction = (Point(path.Nodes[end]) - startPoint).Unit();
            ApplyRouteEdit(() => path.Nodes[end] = Vector(startPoint + direction * (double)_segmentLength.Value));
        }

        private void InsertPoint()
        {
            if (!_insertPoint.Enabled || !EnsureCurrentScene() || !_selectedHandle.HasValue) return;
            RouteHandle handle = _selectedHandle.Value;
            var location = HandleAnchor(handle);
            ApplyRouteEdit(() =>
            {
                _draft[handle.PathIndex].Nodes.Insert(handle.Index + 1, Vector(location));
                _selectedHandle = new RouteHandle(handle.PathIndex, handle.Index + 1, false);
            });
        }

        private void DeletePoint()
        {
            if (!_deletePoint.Enabled || !EnsureCurrentScene() || !_selectedHandle.HasValue) return;
            RouteHandle handle = _selectedHandle.Value;
            var path = _draft[handle.PathIndex];
            ApplyRouteEdit(() =>
            {
                path.Nodes.RemoveAt(handle.Index);
                _selectedHandle = new RouteHandle(handle.PathIndex, Math.Min(handle.Index, path.Nodes.Count - 1), false);
            });
        }

        private void ChamferCorner()
        {
            if (!_chamferRow.Visible || !_chamferRow.Enabled || !EnsureCurrentScene() || !_selectedHandle.HasValue) return;
            RouteHandle handle = _selectedHandle.Value;
            var path = _draft[handle.PathIndex];
            int node = handle.Index;
            int previous = (node + path.Nodes.Count - 1) % path.Nodes.Count;
            try
            {
                var chamfer = RouteConstraints.ChamferRightAngle(Point(path.Nodes[previous]), Point(path.Nodes[node]),
                    Point(path.Nodes[EndIndex(path, node)]), (double)_chamferSetback.Value);
                ApplyRouteEdit(() =>
                {
                    path.Nodes[node] = Vector(RouteConstraints.AtElevation(chamfer.Before, LockedZ));
                    path.Nodes.Insert(node + 1, Vector(RouteConstraints.AtElevation(chamfer.After, LockedZ)));
                    _selectedHandle = new RouteHandle(handle.PathIndex, node, true);
                });
            }
            catch (InvalidOperationException ex) { EditChanged(ex.Message); }
        }

        private void ApplyRouteEdit(Action change)
        {
            var undo = CaptureRouteEdit();
            double firstZ = _draft[0].Nodes[0].Z;
            change();
            if (DraftSegmentsValid())
            {
                _drawingZ += _draft[0].Nodes[0].Z - firstZ;
                _editHistory.Push(undo);
            }
            else
            {
                undo();
                EditChanged("该修改会使相邻节点重合或线段过短。");
                return;
            }
            EditChanged();
        }

        private Action CaptureRouteEdit(bool? lockBeforeChange = null)
        {
            var paths = _draft.Select(path => path.Nodes.ToArray()).ToArray();
            RouteHandle? previous = _selectedHandle;
            double elevation = _drawingZ;
            bool locked = lockBeforeChange ?? LockedZ.HasValue;
            double zValue = (double)_zValue.Value;
            return () =>
            {
                for (int i = 0; i < paths.Length; i++)
                {
                    _draft[i].Nodes.Clear();
                    _draft[i].Nodes.AddRange(paths[i]);
                }
                _selectedHandle = previous;
                _drawingZ = elevation;
                RestoreZLock(locked, zValue);
            };
        }

        private bool DraftSegmentsValid()
        {
            foreach (var path in _draft)
                for (int i = 0; i < SegmentCount(path); i++)
                    if (!UsableSegment(path.Nodes[i], path.Nodes[EndIndex(path, i)])) return false;
            return true;
        }

        private void UndoRouteEdit()
        {
            if (_editHistory.Count == 0 || _drag != null) return;
            _editHistory.Pop()();
            EditChanged();
        }

        private void EditChanged(string message = null)
        {
            _hoverHandle = null;
            _overlayDirty = true;
            RefreshSelectedNumbers();
            DrawingChanged(message);
        }
    }
}
