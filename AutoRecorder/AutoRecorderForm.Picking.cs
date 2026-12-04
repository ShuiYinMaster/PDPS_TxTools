using System;
using System.Linq;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes.Graphics;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.AutoRecorder
{
    public partial class AutoRecorderForm
    {
        private enum WebPick { None, Operations, FocusObject, FocusPoint }

        private readonly TxGraphicsSingleObjectPickParameters _pointPickParameters =
            new TxGraphicsSingleObjectPickParameters(new TxGraphicsSnapParameters(
                TxGraphicsSnapParameters.TxSnapTarget.WherePicked,
                TxGraphicsSnapParameters.TxPlaneCalculation.None));
        private TxPickListener _webPickListener;
        private IDisposable _webPickEscape;
        private TxDocument _recordingDocument, _pickDocument;
        private Guid? _pickShot;
        private WebPick _webPick;
        private string _webPickHint;
        private int _operationsVersion;

        private void BeginWebPick(WebPick target)
        {
            if (!_txtPath.Enabled || (target != WebPick.Operations
                && !_shotEditor.CanWebPickFocus(target == WebPick.FocusPoint))) return;
            if (!CheckWebDocument()) return;
            EndWebPick();
            _pickDocument = TxApplication.ActiveDocument;
            if (_pickDocument == null) { SetWebPickHint("请先打开 Process Simulate 工程。"); return; }
            _pickShot = _shotEditor.WebSelectedShot;
            try
            {
                if (target == WebPick.FocusPoint)
                {
                    if (!ViewportDrawing.TryBegin(this))
                    {
                        SetWebPickHint("主视口正在处理另一项绘制操作。");
                        return;
                    }
                    _webPick = target;
                    TxGraphicViewer.MouseDown += OnWebPointPicked;
                }
                else
                {
                    _webPick = target;
                    _webPickListener = new TxPickListener();
                    _webPickListener.Deactivated += OnWebPickDeactivated;
                    _webPickListener.Picked += OnWebObjectPicked;
                }
                _webPickEscape = PickFocus.ListenForHostEscape(this, CancelWebPick);
                SetWebPickHint(target == WebPick.Operations
                    ? "在 PS 主视口或操作树拾取，可连续添加。按 Esc 或点击完成结束。"
                    : target == WebPick.FocusPoint ? "在主视口点击模型表面，或按 Esc 退出。"
                    : "在 PS 主视口或对象树拾取一个对象，或按 Esc 退出。");
            }
            catch (Exception ex)
            {
                EndWebPick();
                SetWebPickHint("无法开始拾取：" + ex.Message);
            }
        }

        private bool CancelWebPick()
        {
            if (_webPick == WebPick.None) return false;
            EndWebPick();
            return true;
        }

        private void EndWebPick(bool deactivated = false)
        {
            var target = _webPick;
            if (target == WebPick.None) return;
            _webPick = WebPick.None;
            var listener = _webPickListener;
            _webPickListener = null;
            if (listener != null)
            {
                listener.Deactivated -= OnWebPickDeactivated;
                // The SDK unregisters displaced listeners itself. Resetting here can interrupt the new owner.
                if (!deactivated)
                    try { listener.Picked -= OnWebObjectPicked; }
                    catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
            }
            if (target == WebPick.FocusPoint)
            {
                TxGraphicViewer.MouseDown -= OnWebPointPicked;
                ViewportDrawing.End(this);
            }
            _webPickEscape?.Dispose();
            _webPickEscape = null;
            SetWebPickHint(null);
        }

        private void SetWebPickHint(string hint)
        {
            _webPickHint = hint;
            QueueWebState();
        }

        private bool CheckWebDocument()
        {
            if (_operations.Count == 0 || ReferenceEquals(_recordingDocument, TxApplication.ActiveDocument)) return true;
            EndWebPick();
            UpdateStatusLabel("当前 PS 工程已切换。请返回原工程，或重新打开操作录像。", "—");
            return false;
        }

        private bool CurrentWebPick()
        {
            if (!_webReady || !_txtPath.Enabled || !ReferenceEquals(_pickDocument, TxApplication.ActiveDocument))
            {
                EndWebPick();
                return false;
            }
            if (_webPick == WebPick.Operations) return true;
            bool valid = _pickShot == _shotEditor.WebSelectedShot
                && _shotEditor.CanWebPickFocus(_webPick == WebPick.FocusPoint);
            if (!valid) EndWebPick();
            return valid;
        }

        private void OnWebPickDeactivated(object sender, TxPickListener_DeactivatedEventArgs args)
        {
            if (!ReferenceEquals(sender, _webPickListener)) return;
            EndWebPick(deactivated: true);
            SetWebPickHint("拾取已结束，可再次点击拾取按钮。");
        }

        private void OnWebObjectPicked(object sender, TxPickListener_PickedEventArgs args)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || Disposing || !ReferenceEquals(sender, _webPickListener) || !CurrentWebPick()) return;
                try
                {
                    var obj = args.Object;
                    if (_webPick == WebPick.Operations && obj is ITxOperation) AddWebOperation(obj);
                    else if (_webPick == WebPick.FocusObject && obj is ITxLocatableObject locatable)
                    {
                        EndWebPick();
                        _shotEditor.SetWebFocusObject(locatable);
                    }
                    else SetWebPickHint(_webPick == WebPick.Operations ? "请选择可播放的操作。" : "请选择带位置的对象。");
                }
                catch (Exception ex) { SetWebPickHint("无法使用拾取结果：" + ex.Message); }
            }));
        }

        private void OnWebPointPicked(object sender, TxGraphicViewer_MouseEventArgs args)
        {
            if (InvokeRequired || _webPick != WebPick.FocusPoint || args.Button != MouseButtons.Left
                || ModifierKeys != Keys.None || !CurrentWebPick()) return;
            args.Handled = true;
            try
            {
                var viewer = TxApplication.ViewersManager.GetActiveViewer() as TxGraphicViewer ?? PsReader.GetGraphicViewer();
                var hit = viewer?.PickSingleObject(args.X, args.Y, _pointPickParameters);
                if (hit == null || !hit.IsValid || hit.SnappedLocation == null
                    || !(hit.Object is ITxLocatableObject obj) || obj is TxManipulator)
                {
                    SetWebPickHint("请点击模型表面获取世界坐标，或手动输入 X、Y、Z。");
                    return;
                }
                var point = obj.AbsoluteLocation.Transform(hit.SnappedLocation.Translation);
                if (!FiniteWebPoint(point)) return;
                EndWebPick();
                _shotEditor.SetWebFocusPoint(point);
            }
            catch (Exception ex) { SetWebPickHint("无法读取拾取坐标：" + ex.Message); }
        }

        private static bool FiniteWebPoint(TxVector point) => point != null
            && ViewportDrawing.IsFinite(point.X) && ViewportDrawing.IsFinite(point.Y) && ViewportDrawing.IsFinite(point.Z);

        private void AddWebOperation(ITxObject operation)
        {
            int existing = _operations.FindIndex(item => Equals(item, operation));
            if (existing >= 0)
            {
                SelectWebOperation(_operations[existing]);
                SetWebPickHint("该操作已在列表中，可继续拾取其他操作。");
                return;
            }
            if (_operations.Count == 0) _recordingDocument = _pickDocument;
            _operations.Add(operation);
            _operationsVersion++;
            HandleNewOpCamera(operation);
            UpdateOperationOutput();
            SelectWebOperation(operation);
            SetWebPickHint("已加入录制列表，可继续拾取。按 Esc 或点击完成结束。");
        }

        private void SelectWebOperation(ITxObject operation)
        {
            if (ReferenceEquals(_kfEditingOp, operation)) return;
            if (_webPick == WebPick.FocusObject || _webPick == WebPick.FocusPoint) EndWebPick();
            _kfEditingOp = operation;
            RefreshKfPanelContent();
            RefreshButtonState();
        }

        private void ReceiveWebOperation(JObject message, bool remove)
        {
            if (!_txtPath.Enabled || (int?)message["operationsVersion"] != _operationsVersion) return;
            int index = (int?)message["value"] ?? -1;
            if (index < 0 || index >= _operations.Count) return;
            var operation = _operations[index];
            if (!remove) { SelectWebOperation(operation); return; }

            _operations.RemoveAt(index);
            _operationsVersion++;
            if (_opSchedules.TryGetValue(operation, out var schedule))
            {
                foreach (var shot in schedule.Shots) shot.DisposeThumbnails();
                _opSchedules.Remove(operation);
            }
            UpdateOperationOutput();
            if (ReferenceEquals(_kfEditingOp, operation))
                SelectWebOperation(_operations.ElementAtOrDefault(Math.Min(index, _operations.Count - 1)));
            else RefreshButtonState();
        }
    }
}
