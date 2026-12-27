using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;

namespace TxTools.FenceBuilder
{
    public partial class FenceBuilderForm
    {
        // 仅保存草稿。场景的撤销仍由 PS 管理。
        private sealed class Draft
        {
            internal List<FencePath> Paths;
            internal int Current;
            internal double Ground;
            internal bool Append, Changed;
        }

        private readonly List<Draft> _undoDraft = new List<Draft>(), _redoDraft = new List<Draft>();
        private Button _redoNode;
        private string _lengthText = "";
        private bool? _lockX;
        private bool _skipSnap, _atFirst;
        private TxVector _rawDrawingPoint;

        private static FencePath ClonePath(FencePath path)
        {
            var copy = new FencePath { Nodes = path.Nodes.ToList(), IsClosed = path.IsClosed,
                StartPost = path.StartPost, StartPostId = path.StartPostId };
            foreach (var entry in path.PickedPosts) copy.PickedPosts.Add(entry.Key, entry.Value);
            return copy;
        }

        private Draft CaptureDraft() => new Draft
        {
            Paths = _drawingPaths.Select(ClonePath).ToList(), Current = _drawingPaths.IndexOf(_drawingPath),
            Ground = _drawingZ, Append = _appendDrawing, Changed = _drawingParametersChanged
        };

        private void RememberDraft()
        {
            if (_undoDraft.Count >= 100) _undoDraft.RemoveAt(0);
            _undoDraft.Add(CaptureDraft());
            _redoDraft.Clear();
        }

        private void ResetDraftInput()
        {
            _lengthText = "";
            _lockX = null;
            _rawDrawingPoint = null;
            _atFirst = false;
            _drawingDirty = true;
        }

        private void RestoreDraft(bool redo)
        {
            var from = redo ? _redoDraft : _undoDraft;
            var to = redo ? _undoDraft : _redoDraft;
            if (from.Count == 0 || !DrawingDocumentIsCurrent()) return;
            to.Add(CaptureDraft());
            var draft = from.Last();
            from.RemoveAt(from.Count - 1);
            _drawingPaths.Clear();
            _drawingPaths.AddRange(draft.Paths);
            _drawingPath = draft.Current < 0 ? null : _drawingPaths[draft.Current];
            _drawingZ = draft.Ground;
            _appendDrawing = draft.Append;
            _drawingParametersChanged = draft.Changed;
            ResetDraftInput();
            UpdateDrawingControls();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
        internal static IntPtr CursorWindow() => WindowFromPoint(Cursor.Position);
        private IntPtr _drawingWindow;

        private bool NativeDraftKey(IntPtr window, Keys key)
        {
            if (!DrawingTabSelected) return false;
            if (!_drawingActive) return key == (Keys.Control | Keys.D) && _fenceEditor?.RepeatFromViewer(window) == true;
            if (window != _drawingWindow || !DrawingDocumentIsCurrent()) return false;
            return HandleDrawingKey(key);
        }

        private bool DraftKey(Keys key)
        {
            if (key == (Keys.Control | Keys.Z) || key == (Keys.Control | Keys.Y))
            {
                if (key == (Keys.Control | Keys.Z)) UndoDrawingNode();
                else RestoreDraft(true);
                return true;
            }
            if ((key & Keys.KeyCode) == Keys.Back && (key & Keys.Control) == 0)
            {
                if (_lengthText.Length == 0) UndoDrawingNode();
                else { _lengthText = _lengthText.Substring(0, _lengthText.Length - 1); _drawingDirty = true; }
                return true;
            }
            if (key == Keys.Escape && _lengthText.Length > 0)
            {
                _lengthText = "";
                _drawingDirty = true;
                return true;
            }
            if (_drawingPath == null || !_drawingPixel.HasValue || (key & Keys.Control) != 0) return false;
            if ((key & Keys.Shift) != 0 && (key & Keys.KeyCode) != Keys.Enter) return false;
            key &= Keys.KeyCode;
            if (key == Keys.Tab && DrawingOrthogonal)
            {
                var last = _drawingPath.Nodes.Last();
                var raw = _rawDrawingPoint ?? last.Point();
                _lockX = !(_lockX ?? (Math.Abs(raw.X - last.X) >= Math.Abs(raw.Y - last.Y)));
                _drawingDirty = true;
                return true;
            }
            if (key == Keys.Enter && _lengthText.Length > 0)
            {
                CommitDrawingPoint();
                return true;
            }
            int digit = (int)key - (int)Keys.D0;
            if (digit < 0 || digit > 9) digit = (int)key - (int)Keys.NumPad0;
            if (digit >= 0 && digit <= 9)
            {
                if (_lengthText.Length < 11) _lengthText += digit.ToString(CultureInfo.InvariantCulture);
            }
            else if (key == Keys.Decimal || key == Keys.OemPeriod || key == Keys.Oemcomma)
            {
                if (!_lengthText.Contains(".")) _lengthText += _lengthText.Length == 0 ? "0." : ".";
            }
            else return false;
            _drawingDirty = true;
            return true;
        }

        private static TxVector PointAtLength(TxVector start, TxVector end, double length)
        {
            double distance = FencePanelEdit.Length(start, end);
            if (distance < 1e-6) throw new InvalidOperationException("请移动鼠标指定方向。");
            return new TxVector(start.X + length * (end.X - start.X) / distance,
                start.Y + length * (end.Y - start.Y) / distance, start.Z);
        }

        private TxVector AdjustCandidate(TxVector raw, ref TxSolid post)
        {
            _rawDrawingPoint = raw;
            _atFirst = false;
            if (_drawingPath == null || raw == null) return raw;
            var last = _drawingPath.Nodes.Last();
            var first = _drawingPath.Nodes[0].Point();
            var point = ConstrainDrawingPoint(last, raw, DrawingOrthogonal);
            if (DrawingOrthogonal && _lockX.HasValue)
                point = _lockX.Value ? new TxVector(raw.X, last.Y, raw.Z) : new TxVector(last.X, raw.Y, raw.Z);
            if (_lengthText.Length > 0)
            {
                if (!double.TryParse(_lengthText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double length)
                    || length <= 0 || length > 10000000) return null;
                point = PointAtLength(last.Point(), point, length);
            }
            if (FencePanelEdit.Length(raw, point) > 1e-6) post = null;
            if (_drawingPath.Nodes.Count >= 3 && !_skipSnap && UsableSegment(last.Point(), first, DrawingParameters()) &&
                (!DrawingOrthogonal || Math.Abs(point.X - first.X) < 1e-6 && Math.Abs(point.X - last.X) < 1e-6 ||
                    Math.Abs(point.Y - first.Y) < 1e-6 && Math.Abs(point.Y - last.Y) < 1e-6))
            {
                var pixel = _drawingViewer.PointScreenCoordinates(first);
                if (FencePanelEdit.Length(point, first) < 1e-6 || _lengthText.Length == 0 && pixel != null &&
                    Math.Abs(pixel.X - _drawingPixel.Value.X) <= 10 && Math.Abs(pixel.Y - _drawingPixel.Value.Y) <= 10)
                {
                    _atFirst = true;
                    return first;
                }
            }
            return point;
        }

        private string SegmentHint(TxVector candidate)
        {
            if (_drawingPath == null || candidate == null) return "";
            var start = _drawingPath.Nodes.Last();
            var angle = Math.Atan2(candidate.Y - start.Y, candidate.X - start.X) * 180 / Math.PI;
            var length = _lengthText.Length > 0 ? _lengthText : FencePanelEdit.Length(start.Point(), candidate).ToString("F1");
            return $"{length} mm   {angle:F1}°" + (_atFirst ? "  闭合" : _lengthText.Length > 0 ? "  Enter" : "");
        }
    }
}
