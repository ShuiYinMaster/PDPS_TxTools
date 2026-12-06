using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using TxTools.Common;
using static TxTools.LineToSolid.RouteVectors;

namespace TxTools.LineToSolid
{
    public partial class LineToSolidForm
    {
        private readonly struct RouteHandle
        {
            internal readonly int PathIndex, Index;
            internal readonly bool IsSegment;

            internal RouteHandle(int pathIndex, int index, bool isSegment)
            {
                PathIndex = pathIndex;
                Index = index;
                IsSegment = isSegment;
            }
        }

        private sealed class NodeMove
        {
            internal DrawnPath Path;
            internal int Index;
            internal RoutePoint Start;
        }

        private sealed class RouteDrag
        {
            internal Point Pixel;
            internal RoutePoint HandlePoint, GrabPoint, Delta;
            internal bool UseElevation;
            internal List<NodeMove> Nodes;
            internal Action Undo;
            internal double DrawingZ, FirstZ;
        }

        private static readonly TxColor NodeColor = new TxColor(81, 208, 249);
        private static readonly TxColor SelectedColor = new TxColor(255, 192, 62);
        private static readonly TxColor HoverColor = new TxColor(245, 245, 245);
        private static readonly ArrayList NodeGlyph = new ArrayList(new byte[] { 24, 60, 126, 255, 255, 126, 60, 24 });
        private bool _viewportEditing, _overlayDirty;
        private RouteHandle? _hoverHandle;
        private Point? _editPixel;
        private TxManipulator _editOverlay;
        private RouteDrag _drag;

        private void ToggleViewportEditor()
        {
            if (_viewportEditing)
            {
                StopViewportEditor();
                DrawingChanged();
            }
            else StartViewportEditor();
        }

        private void StartViewportEditor()
        {
            if (_viewportEditing || _drawingActive || _building || !DrawingTabSelected ||
                _drawnSegmentCount == 0 || !EnsureCurrentScene()) return;
            try
            {
                CaptureViewport();
                _viewportEditing = true;
                UpdateOriginalVisibility();
                string message = _drawingMessage;
                _overlayDirty = true;
                RefreshSelectedNumbers();
                DrawingChanged(message);
            }
            catch (Exception ex)
            {
                StopViewportEditor();
                DrawingChanged("无法进入视口编辑。" + ex.Message);
            }
        }

        private void StopViewportEditor()
        {
            if (!_viewportEditing) return;
            EndRouteDrag(cancel: true);
            _viewportEditing = false;
            _hoverHandle = null;
            _editPixel = null;
            ReleaseViewport();
            RemoveEditOverlay();
            RestoreOriginalVisibility();
        }

        private void SelectHandle(RouteHandle? target)
        {
            _selectedHandle = target;
            _drawingMessage = null;
            RefreshSelectedNumbers();
            _overlayDirty = true;
            UpdateWorkflowControls();
        }

        private static int SegmentCount(DrawnPath path) =>
            path.Closed ? path.Nodes.Count : Math.Max(0, path.Nodes.Count - 1);

        private static int EndIndex(DrawnPath path, int segment) => (segment + 1) % path.Nodes.Count;

        private RoutePoint HandleAnchor(RouteHandle handle)
        {
            var path = _draft[handle.PathIndex];
            var start = Point(path.Nodes[handle.Index]);
            return handle.IsSegment ? (start + Point(path.Nodes[EndIndex(path, handle.Index)])) * 0.5 : start;
        }

        private List<NodeMove> EditNodes(RouteHandle handle)
        {
            var nodes = new List<NodeMove>();
            if (_moveAll.Checked)
            {
                foreach (var path in _draft)
                    for (int i = 0; i < path.Nodes.Count; i++) nodes.Add(CreateMove(path, i));
            }
            else
            {
                var path = _draft[handle.PathIndex];
                nodes.Add(CreateMove(path, handle.Index));
                if (handle.IsSegment) nodes.Add(CreateMove(path, EndIndex(path, handle.Index)));
            }
            return nodes;
        }

        private static NodeMove CreateMove(DrawnPath path, int i) =>
            new NodeMove { Path = path, Index = i, Start = Point(path.Nodes[i]) };

        private static void MoveNodes(List<NodeMove> nodes, RoutePoint delta)
        {
            foreach (var node in nodes) node.Path.Nodes[node.Index] = Vector(node.Start + delta);
        }

        private bool EditMouseDown(Point pixel)
        {
            try
            {
                RouteHandle? target = HitHandle(pixel);
                SelectHandle(target);
                if (!target.HasValue) return false;
                RoutePoint anchor = HandleAnchor(target.Value);
                TxVector grabbed = CanDragAtElevation()
                    ? ViewportDrawing.PointOnGround(_viewer, pixel, anchor.Z, false) : null;
                bool useElevation = grabbed != null;
                grabbed = grabbed ?? ProjectAtHandleDepth(pixel, anchor);
                if (grabbed == null)
                {
                    _drawingMessage = "可输入精确坐标，或旋转视角后拖动。";
                    UpdateWorkflowControls();
                    return true;
                }
                _drag = new RouteDrag
                {
                    Pixel = pixel, HandlePoint = anchor, GrabPoint = Point(grabbed), UseElevation = useElevation,
                    Nodes = EditNodes(target.Value), Undo = CaptureRouteEdit(), DrawingZ = _drawingZ,
                    FirstZ = _draft[0].Nodes[0].Z
                };
                UpdateWorkflowControls();
                return true;
            }
            catch (Exception ex)
            {
                Log("[路线编辑] " + ex.Message);
                _drawingMessage = "无法从当前视角拾取路线手柄。";
                UpdateWorkflowControls();
                return false;
            }
        }

        private void DragTo(Point pixel)
        {
            var drag = _drag;
            if (drag == null) return;
            if (drag.Delta.Length == 0 && DistanceSquared(pixel, drag.Pixel) < 9) return;
            try
            {
                TxVector world = drag.UseElevation
                    ? ViewportDrawing.PointOnGround(_viewer, pixel, drag.HandlePoint.Z, _snap.Checked, keepSnapElevation: !LockedZ.HasValue)
                    : ProjectAtHandleDepth(pixel, drag.HandlePoint);
                if (world == null) return;
                RoutePoint delta = Point(world) - drag.GrabPoint;
                if (!delta.IsFinite) return;
                delta = ConstrainDrag(drag, delta);
                if ((delta - drag.Delta).Length < 0.0001) return;
                MoveNodes(drag.Nodes, delta);
                if (!DraftSegmentsValid())
                {
                    MoveNodes(drag.Nodes, drag.Delta);
                    _drawingMessage = "相邻节点太近，已保留上一次有效位置。";
                    UpdateWorkflowControls();
                    return;
                }
                drag.Delta = delta;
                _drawingZ = drag.DrawingZ + (_draft[0].Nodes[0].Z - drag.FirstZ);
                EditChanged();
            }
            catch (Exception ex)
            {
                EndRouteDrag(cancel: true);
                EditChanged("无法继续拖动。" + ex.Message);
            }
        }

        private TxVector ProjectAtHandleDepth(Point pixel, RoutePoint anchor)
        {
            TxVector reference = Vector(anchor);
            TxVector screen = _viewer.PointScreenCoordinates(reference);
            if (screen == null) return null;
            TxVector world = _viewer.PointWorldCoordinates(reference, new TxVector(pixel.X, pixel.Y, screen.Z));
            return world != null && Point(world).IsFinite ? world : null;
        }

        private bool CanDragAtElevation()
        {
            var camera = _viewer.ViewPointData;
            if (camera?.Position == null || camera.ReferencePoint == null) return true;
            RoutePoint direction = Point(camera.Position) - Point(camera.ReferencePoint);
            // A nearly horizontal camera makes plane intersection amplify small mouse movements.
            return Math.Abs(direction.Z) > direction.Length * 0.15;
        }

        private RoutePoint ConstrainDrag(RouteDrag drag, RoutePoint delta)
        {
            delta = RouteConstraints.AtElevation(delta, LockedZ.HasValue ? (double?)0 : null);
            if (Direction != RouteDirection.Diagonal || drag.Nodes.Count != 1)
                return RouteConstraints.Guide(delta, Direction);

            var node = drag.Nodes[0];
            var path = node.Path;
            if (path.Nodes.Count < 2) return RouteConstraints.Guide(delta, Direction);
            bool forward = path.Closed || node.Index > 0;
            int anchorIndex = forward ? (node.Index + path.Nodes.Count - 1) % path.Nodes.Count : 1;
            RoutePoint anchor = Point(path.Nodes[anchorIndex]);
            int refIndex = forward ? anchorIndex - 1 : anchorIndex + 1;
            if (path.Closed) refIndex = (refIndex + path.Nodes.Count) % path.Nodes.Count;
            RoutePoint incoming = refIndex >= 0 && refIndex < path.Nodes.Count && refIndex != node.Index
                ? anchor - Point(path.Nodes[refIndex]) : default;
            RoutePoint target = anchor + RouteConstraints.Guide(node.Start + delta - anchor, Direction, incoming);
            return RouteConstraints.AtElevation(target, LockedZ) - node.Start;
        }

        private void EndRouteDrag(bool cancel)
        {
            var drag = _drag;
            if (drag == null) return;
            _drag = null;
            _editPixel = null;
            if (cancel) drag.Undo();
            else if (drag.Delta.Length > 0) _editHistory.Push(drag.Undo);
            EditChanged(cancel ? "已取消本次拖动。" : null);
        }

        private RouteHandle? HitHandle(Point pixel)
        {
            RouteHandle? node = null, segment = null;
            double nodeDistance = 12 * 12, segmentDistance = 8 * 8;
            for (int pi = 0; pi < _draft.Count; pi++)
            {
                DrawnPath path = _draft[pi];
                var screens = path.Nodes.Select(Project).ToArray();
                for (int i = 0; i < screens.Length; i++)
                {
                    if (!screens[i].HasValue) continue;
                    double distance = DistanceSquared(pixel, screens[i].Value);
                    if (distance < nodeDistance)
                    {
                        nodeDistance = distance;
                        node = new RouteHandle(pi, i, false);
                    }
                }
                for (int i = 0; i < SegmentCount(path); i++)
                {
                    var start = screens[i];
                    var end = screens[EndIndex(path, i)];
                    if (!start.HasValue || !end.HasValue) continue;
                    double distance = DistanceToSegmentSquared(pixel, start.Value, end.Value);
                    if (distance < segmentDistance)
                    {
                        segmentDistance = distance;
                        segment = new RouteHandle(pi, i, true);
                    }
                }
            }
            return node ?? segment;
        }

        private PointF? Project(TxVector world)
        {
            TxVector screen = _viewer.PointScreenCoordinates(world);
            return screen != null && Point(screen).IsFinite ? new PointF((float)screen.X, (float)screen.Y) : (PointF?)null;
        }

        private static double DistanceSquared(PointF a, PointF b)
        {
            double x = a.X - b.X, y = a.Y - b.Y;
            return x * x + y * y;
        }

        internal static double DistanceToSegmentSquared(PointF pixel, PointF start, PointF end)
        {
            double dx = end.X - start.X, dy = end.Y - start.Y, lengthSquared = dx * dx + dy * dy;
            if (lengthSquared < 1e-8) return DistanceSquared(pixel, start);
            double t = Math.Max(0, Math.Min(1, ((pixel.X - start.X) * dx + (pixel.Y - start.Y) * dy) / lengthSquared));
            return DistanceSquared(pixel, new PointF((float)(start.X + dx * t), (float)(start.Y + dy * t)));
        }

        private bool UpdateEditOverlay()
        {
            if (!_viewportEditing) return false;
            try
            {
                if (_drag != null && _editPixel.HasValue)
                {
                    Point pixel = _editPixel.Value;
                    _editPixel = null;
                    DragTo(pixel);
                }
                if (_drag != null && (Control.MouseButtons & MouseButtons.Left) == MouseButtons.None)
                {
                    EndRouteDrag(cancel: false);
                }
                if (_editPixel.HasValue && _drag == null)
                {
                    var hit = HitHandle(_editPixel.Value);
                    if (!Nullable.Equals(hit, _hoverHandle)) _overlayDirty = true;
                    _hoverHandle = hit;
                    _editPixel = null;
                }
                if (!_overlayDirty) return false;
                _overlayDirty = false;
                if (_editOverlay == null)
                    _editOverlay = _sceneDocument.PhysicalRoot.CreateManipulator(
                        new TxManipulatorCreationData("TxTools 路线编辑手柄", new TxTransformation()));
                _editOverlay.RemoveAllElements();
                DrawHighlightedHandle(_hoverHandle, HoverColor, false);
                DrawHighlightedHandle(_selectedHandle, SelectedColor, true);
                for (int pi = 0; pi < _draft.Count; pi++)
                for (int i = 0; i < _draft[pi].Nodes.Count; i++)
                {
                    var handle = new RouteHandle(pi, i, false);
                    TxColor color = Nullable.Equals(handle, _selectedHandle) ? SelectedColor
                        : Nullable.Equals(handle, _hoverHandle) ? HoverColor : NodeColor;
                    var location = new TxTransformation { Translation = _draft[pi].Nodes[i] };
                    _editOverlay.AddElement(new TxManipulatorSymbolElementData(location, 8, 8, NodeGlyph)
                    { Color = color, Pickable = false });
                }
                _editOverlay.Display();
                return true;
            }
            catch (Exception ex)
            {
                Log("[路线编辑] 手柄预览失败：" + ex.Message);
                StopViewportEditor();
                DrawingChanged("三维编辑手柄不可用，可重试「编辑路线」。");
                return true;
            }
        }

        private void DrawHighlightedHandle(RouteHandle? target, TxColor color, bool selected)
        {
            if (!target.HasValue) return;
            RouteHandle handle = target.Value;
            var path = _draft[handle.PathIndex];
            TxVector start = path.Nodes[handle.Index];
            string label = $"点 {handle.Index + 1}";
            if (handle.IsSegment)
            {
                TxVector end = path.Nodes[EndIndex(path, handle.Index)];
                _editOverlay.AddElement(new TxManipulatorLineElementData(new TxTransformation(), start, end)
                { Color = color, Pickable = false, LineWidth = selected ? 4 : 2 });
                label = $"{(Point(end) - Point(start)).Length:F1} mm";
            }
            if (selected || !Nullable.Equals(target, _selectedHandle))
            {
                var location = new TxTransformation { Translation = Vector(HandleAnchor(handle)) };
                _editOverlay.AddElement(new TxManipulatorTextElementData(location, "   " + label)
                { Color = color, Pickable = false });
            }
        }

        private void RemoveEditOverlay()
        {
            if (_editOverlay == null) return;
            try { if (_editOverlay.IsValid()) _editOverlay.Delete(); }
            catch (Exception ex) { Log("[路线编辑] 清理手柄失败：" + ex.Message); }
            finally { _editOverlay = null; }
        }
    }
}
