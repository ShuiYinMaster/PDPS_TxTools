using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using Tecnomatix.Engineering.DataTypes.Graphics;
using TxTools.Common;

namespace TxTools.FenceBuilder
{
    internal sealed partial class FenceEditWorkspace
    {
        private readonly ComboBox _filter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 86, AccessibleName = "拾取过滤" };
        private readonly ToolStripMenuItem _snapMove = new ToolStripMenuItem("拖动吸附对齐（Shift 暂停）") { CheckOnClick = true, Checked = true };
        private readonly ToolTip _tips = new ToolTip();
        private readonly EditNumber _clearance = Number(0, 10, "离地间隙");
        private Button _repeatCopy;
        private TxVector _copyStep;
        private string _copyKeys;
        private bool _loadingOpening;
        private string _focusKey;
        private ContextMenuStrip _pieceMenu;

        private bool MatchesFilter(Pick pick) => _filter.SelectedIndex <= 0 ||
            _filter.SelectedIndex == 1 && pick.Panel?.Data.IsGate == false ||
            _filter.SelectedIndex == 2 && pick.Post != null ||
            _filter.SelectedIndex == 3 && pick.Panel?.Data.IsGate == true;

        private List<Pick> FilterHits(List<Pick> hits)
        {
            if (_filter.SelectedIndex <= 0) return FilterBox(hits, _boxPanels.Checked);
            return hits.Where(MatchesFilter).ToList();
        }

        private void SetFilter()
        {
            if (!_active || _editing) return;
            StopPlacement();
            _pendingPicks.Clear();
            _pickRevision++;
            _viewerPick = null;
            SetSelection(_selection.Where(MatchesFilter).ToList());
            ActivatePicker();
        }

        private void ApplyClearance()
        {
            if (!_clearance.TryRead(out decimal value)) return;
            Run("调整离地间隙", () =>
            {
                var panels = ReadPanels();
                FencePlacement.ApplyDimensions(panels, null, false, (double)value, _log);
                foreach (var panel in panels) NotifyEdited(panel);
            });
        }

        private void PaintSelection()
        {
            using (var picker = new ColorDialog { FullOpen = true, Color = _cornerStyle().FrameColor })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                Run("统一边框和网面颜色", () =>
                {
                    var panels = ReadPanels();
                    FencePlacement.PaintPanels(panels, picker.Color, _log);
                    foreach (var panel in panels) NotifyEdited(panel);
                });
            }
        }

        private string SelectionKeys => string.Join("|", _selection.Select(p => p.Key));

        private void CopyBy(TxVector shift)
        {
            if (shift == null || _placement != null || _selection.Count == 0 || _selection.Any(p => p.Panel == null)) return;
            Run("复制围栏", () =>
            {
                var source = ReadPanels();
                var track = _trackReplacement?.Invoke(source.SelectMany(p => p.Solids));
                var panels = FencePlacement.Duplicate(source, shift, _log, out var created);
                track?.Invoke(created);
                foreach (var panel in panels) NotifyEdited(panel);
                SetSelection(panels.Select(p => ReadPick(p.Solids[0])));
                _copyStep = shift;
                _copyKeys = SelectionKeys;
            }, () => "已选中副本，可按相同步距继续复制");
        }

        private void CopyOffset()
        {
            decimal y = 0;
            if (!_offsetX.TryRead(out var x) || !OffsetGate && !_offsetY.TryRead(out y)) return;
            var shift = FencePlacement.TranslationVector(_selection[0].Panel, (double)x, (double)y, _offsetAxes.SecondSelected);
            CopyBy(shift);
        }

        private void FocusRow()
        {
            if (_syncing || _closed || !_active || _editing || _placement != null || _selection.Count == 0) return;
            _pieces.GetCurrentCell(out var row, out _);
            if (row < 0 || row >= _selection.Count) return;
            _focusKey = _selection[row].Key;
            RefreshHighlights();
        }

        private void LocateHit(string key)
        {
            int row = _selection.FindIndex(p => p.Key == key);
            if (row < 0) return;
            _syncing = true;
            try { _pieces.SetCurrentCell(row, 0); _focusKey = key; }
            finally { _syncing = false; }
        }

        private void HighlightBounds(ITxObject item, TxColor color)
        {
            if (item == null || !item.IsValid()) return;
            var overlay = _document.PhysicalRoot.CreateManipulator(new TxManipulatorCreationData("围栏定位", new TxTransformation()));
            _highlights.Add(overlay);
            new FenceViewport.EditPreview(overlay).Bounds(item, color);
            overlay.Display();
        }

        private void ShowPieceMenu()
        {
            if (_editing || _closed || !_active || _placement != null || !CanEditSelection()) return;
            _pieceMenu?.Dispose();
            _pieceMenu = new ContextMenuStrip { Font = FormUiKit.BaseFont };
            void Add(string text, Action action) => _pieceMenu.Items.Add(text, null, (s, e) => action());
            void Tool(EditTool tool) { if (_selectedTool != tool) SelectTool(tool); }
            if (_move.Enabled) Add("移动所选", () => StartPlacement(false));
            if (_moveRow.Enabled) Add("移动整排", () => StartPlacement(true));
            if (_selection.All(p => p.Panel != null) && _offsetValueRow.Enabled)
            {
                Add("按输入位移复制", CopyOffset);
                if (_copyKeys == SelectionKeys) Add("重复复制", () => CopyBy(_copyStep));
            }
            if (_selection.Count == 1 && _selection[0].Panel?.Data.IsGate == true)
                Add(_swing.Text, () => ChangeOpening(false));
            if (_extend.Visible && _extend.Enabled) Add("从立柱续画", Extend);
            if (_fillGap.Visible && _fillGap.Enabled) Add("补网片", FillGap);
            foreach (var tool in _availableTools)
                Add(tool.Button.Text, () => Tool(tool));
            if (_restorePanel.Visible && _restorePanel.Enabled) Add("恢复为网片", RestorePanel);
            if (_delete.Enabled) Add(_delete.Text, DeletePanels);
            if (_pieceMenu.Items.Count != 0) _pieceMenu.Show(Cursor.Position);
        }

        private sealed class Drag
        {
            internal TxGraphicViewer Viewer;
            internal Point Down;
            internal readonly int Time = Environment.TickCount;
            internal Pick Hit;
            internal bool Copy, Started;
            internal TxVector Start, Shift;
            internal double Position;
            internal string Keys;
            internal List<(PointF Pixel, double Position)> Curve;
        }
        private Drag _drag;
        private IntPtr _gestureWindow;

        internal bool RepeatFromViewer(IntPtr window)
        {
            if (!_active || _closed || _gestureWindow != window || _copyKeys != SelectionKeys ||
                !CurrentDocument() || _drag != null || _placement != null || !CanEditSelection()) return false;
            BeginInvoke((MethodInvoker)(() =>
            {
                if (!_closed && _active && _copyKeys == SelectionKeys && CurrentDocument()) CopyBy(_copyStep);
            }));
            return true;
        }

        private bool TryStartGesture(TxGraphicViewer viewer, TxGraphicViewer_MouseEventArgs e, Keys modifiers)
        {
            if (_placement != null || e.Handled || !_active || _editing || !CurrentDocument()) return false;
            bool menu = e.Button == MouseButtons.Right;
            bool copy = modifiers == Keys.Control;
            if (!menu && (e.Button != MouseButtons.Left || !CanEditSelection() ||
                (copy ? _selection.Any(p => p.Panel == null || p.Owner.Id != _selection[0].Owner.Id)
                      : modifiers != Keys.None || _selection.Count != 1 || _selection[0].Panel?.Data.IsGate != true))) return false;
            var item = viewer.PickSingleObject(e.X, e.Y, MovePick)?.Object as ITxObject;
            if (item == null || !FencePanelEdit.IsCandidate(item)) return false;
            var hit = ReadPick(item);
            if (!MatchesFilter(hit)) return false;
            bool already = _selection.Any(p => p.Key == hit.Key);
            if (menu)
            {
                if (!already) SetSelection(new[] { hit }, hit.Key);
                if (!CanEditSelection()) return false;
                e.Handled = true;
                BeginInvoke((MethodInvoker)ShowPieceMenu);
                return true;
            }
            if (!already || hit.Panel == null || _collecting && !copy) return false;
            var drag = new Drag { Viewer = viewer, Down = new Point(e.X, e.Y), Hit = hit, Copy = copy, Keys = SelectionKeys };
            if (copy)
            {
                drag.Start = ViewportDrawing.PointOnGround(viewer, drag.Down, hit.Panel.Center.Z, false);
                if (drag.Start == null) return false;
            }
            else
            {
                int index = hit.Panel.IsDoubleGate ? Enumerable.Range(0, FenceDoubleGate.LeafCount(hit.Panel.Data.Kind))
                    .FirstOrDefault(i => FencePanelEdit.HasRole(item, FenceDoubleGate.Prefix(i))) : 0;
                if (hit.Panel.IsDoubleGate && !FencePanelEdit.HasRole(item, FenceDoubleGate.Prefix(index))) return false;
                drag.Curve = DragCurve(viewer, hit.Panel, index, drag.Down);
                if (drag.Curve.Count == 0) return false;
            }
            _drag = drag;
            _pickRevision++;
            _pendingPicks.Clear();
            e.Handled = true;
            return true;
        }

        // 在屏幕空间匹配用户抓住的门扇位置，避免斜视时以地面投影代替门扇高度。
        private static List<(PointF Pixel, double Position)> DragCurve(TxGraphicViewer viewer, FencePanelEdit gate, int index, Point down)
        {
            var line = gate.LeafLine(index, gate.CurrentAngle);
            var height = gate.Data.Height - gate.Data.JambWidth;
            TxVector At((TxVector A, TxVector B) leaf, double u, double h) => new TxVector(
                leaf.A.X + (leaf.B.X - leaf.A.X) * u, leaf.A.Y + (leaf.B.Y - leaf.A.Y) * u, leaf.A.Z + h);
            var a = viewer.PointScreenCoordinates(line.A);
            var b = viewer.PointScreenCoordinates(line.B);
            var top = viewer.PointScreenCoordinates(At(line, 0, height));
            double x = b.X - a.X, y = b.Y - a.Y, dx = top.X - a.X, dy = top.Y - a.Y;
            double det = x * dy - y * dx;
            double Clamp(double t) => Math.Max(0, Math.Min(t, 1));
            double u = Math.Abs(det) < 1 ? 0.8 : Clamp(((down.X - a.X) * dy - (down.Y - a.Y) * dx) / det);
            double h = Math.Abs(det) < 1 ? height / 2 : height * Clamp((x * (down.Y - a.Y) - y * (down.X - a.X)) / det);
            if (!gate.Slides) u = Math.Max(0.2, u);
            var origin = viewer.PointScreenCoordinates(At(line, u, h));
            var curve = new List<(PointF, double)>();
            for (int angle = 0; angle <= (gate.Slides ? 90 : gate.MaxAngle); angle++)
            {
                var point = viewer.PointScreenCoordinates(At(gate.LeafLine(index, angle), u, h));
                curve.Add((new PointF((float)(down.X + point.X - origin.X), (float)(down.Y + point.Y - origin.Y)), angle));
            }
            return curve;
        }

        private void OnGestureMove(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            var drag = _drag;
            _gestureWindow = FenceBuilderForm.CursorWindow();
            if (drag == null) return;
            if (!CanPickInViewer || GraphicViewer(sender)?.InstanceIndex != drag.Viewer.InstanceIndex || drag.Keys != SelectionKeys)
            { CancelDrag(); return; }
            e.Handled = true;
            if (!drag.Started && Math.Abs(e.X - drag.Down.X) < SystemInformation.DragSize.Width &&
                Math.Abs(e.Y - drag.Down.Y) < SystemInformation.DragSize.Height) return;
            try
            {
                if (!drag.Started)
                {
                    drag.Started = true;
                    ClearValuePreview();
                    if (!drag.Copy) RefreshHighlights();
                    _valuePreview = _document.PhysicalRoot.CreateManipulator(new TxManipulatorCreationData("围栏拖动预览", new TxTransformation()));
                }
                else _valuePreview.RemoveAllElements();
                var preview = new FenceViewport.EditPreview(_valuePreview);
                if (drag.Copy)
                {
                    var now = ViewportDrawing.PointOnGround(drag.Viewer, new Point(e.X, e.Y), drag.Start.Z, false);
                    if (now == null) { drag.Shift = null; return; }
                    drag.Shift = new TxVector(now.X - drag.Start.X, now.Y - drag.Start.Y, 0);
                    TxVector Move(TxVector p) => new TxVector(p.X + drag.Shift.X, p.Y + drag.Shift.Y, p.Z);
                    foreach (var pick in _selection)
                        pick.Panel.DrawPreview(preview, Move(pick.Panel.Hinge), Move(pick.Panel.Latch), pick.Panel.Data.Height);
                    _status.Text = $"复制 {_selection.Count} 项 · ΔX {drag.Shift.X:F1}  ΔY {drag.Shift.Y:F1} mm · Esc 取消";
                }
                else
                {
                    drag.Position = drag.Curve.OrderBy(p => Math.Pow(e.X - p.Pixel.X, 2) + Math.Pow(e.Y - p.Pixel.Y, 2)).First().Position;
                    var gate = drag.Hit.Panel;
                    gate.DrawOpening(preview, drag.Position);
                    _status.Text = (gate.Slides ? $"开度 {drag.Position / 90:P0}" : $"开度 {drag.Position:F0}°") + " · 松开应用 · Esc 取消";
                }
                _valuePreview.Display();
                drag.Viewer.Refresh();
            }
            catch (Exception ex) { CancelDrag(); ShowError(ex); }
        }

        private bool CancelDrag()
        {
            if (_drag == null) return false;
            bool restore = _drag.Started && !_drag.Copy;
            _drag = null;
            ClearValuePreview();
            if (_active && !_closed && CurrentDocument())
            {
                RefreshActions();
                if (restore) RefreshHighlights();
            }
            return true;
        }

        private void FinishGesture(object sender, TxGraphicViewer_MouseEventArgs e)
        {
            OnGestureMove(sender, e);
            var drag = _drag;
            if (!CancelDrag() || drag == null) return;
            if (!drag.Started)
            {
                if (drag.Copy) SetSelection(_selection.Where(p => p.Key != drag.Hit.Key).ToList());
                return;
            }
            if (drag.Copy) { if (drag.Shift != null) CopyBy(drag.Shift); }
            else
            {
                double target = drag.Position;
                if (Math.Abs(target - drag.Hit.Panel.CurrentAngle) < 0.01) return;
                EditSingle("拖动门扇", gate => gate.SetOpening(target > 0, target > 0 ? target : gate.Data.OpenAngle,
                    _checkGate.Checked, _log, target));
            }
        }
    }
}
