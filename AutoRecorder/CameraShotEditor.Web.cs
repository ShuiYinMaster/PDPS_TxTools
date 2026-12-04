using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxTools.Common;

namespace TxTools.AutoRecorder
{
    internal sealed partial class CameraShotEditor
    {
        private readonly Dictionary<string, (Button Button, Action Run)> _webActions =
            new Dictionary<string, (Button, Action)>();
        private readonly Dictionary<Control, bool> _webFieldVisibility = new Dictionary<Control, bool>();
        private readonly HashSet<Control> _webWarnedFields = new HashSet<Control>();
        private int _webPlanVersion;
        private Image _webStartImage, _webEndImage;
        private string _webStartPreview, _webEndPreview;

        internal event Action WebStateChanged, WebProgressChanged;

        internal Guid? WebSelectedShot => Selected?.Id;

        internal bool CanWebPickFocus(bool point)
        {
            var shot = Selected;
            return !_busy && !_quick && shot != null && (shot.FocusSource == 0) == point
                && (shot.Kind == ShotKind.Orbit || shot.Kind == ShotKind.Dolly || shot.Kind == ShotKind.Follow);
        }

        internal void SetWebFocusObject(ITxLocatableObject obj)
        {
            if (!CanWebPickFocus(false)) return;
            var shot = Selected;
            shot.FocusObject = obj;
            shot.FocusLabel = obj == null ? null : PsReader.GetObjectName(obj);
            shot.Focus = null;
            shot.FocusLocal = null;
            try { if (obj != null) shot.CaptureFocus(); }
            catch (Exception ex) { Report(ex); }
            UpdateEnabled();
            Changed?.Invoke();
        }

        internal void SetWebFocusPoint(TxVector point)
        {
            if (!CanWebPickFocus(true)) return;
            Selected.Focus = point == null ? null : CameraShot.Copy(point);
            UpdateEnabled();
            Changed?.Invoke();
        }

        internal string RevealFirstWebIssue()
        {
            var shot = _shots?.FirstOrDefault(item => _hints.TryGetValue(item.Id, out string hint) && hint != null);
            if (shot == null) return "addShot";
            _list.SelectedItem = shot;
            if (CanWebPickFocus(shot.FocusSource == 0) && shot.Focus == null
                && (!shot.InheritStart || shot.FocusSource > 0))
                return "focusPick";
            if (shot.From == null && !shot.InheritStart) return "captureStart";
            if (shot.Kind == ShotKind.Move && shot.To == null) return "captureEnd";
            if (shot.Trigger == ShotTrigger.Location && shot.LocationIndex > _locationCount) return "location";
            return _webWarnedFields.Contains(_startView) ? "startView" : "duration";
        }

        private object ReadWebFocus()
        {
            var shot = Selected;
            if (shot == null || _quick || !_webFieldVisibility.TryGetValue(_focusMode, out bool visible)
                || (!visible && shot.Kind != ShotKind.Follow)) return null;
            bool point = shot.FocusSource == 0;
            var xyz = point ? shot.Focus : null;
            return new
            {
                point,
                title = point ? "世界焦点坐标" : shot.Kind == ShotKind.Follow ? "跟随资源" : "焦点对象",
                name = shot.FocusObject == null ? shot.FocusLabel : PsReader.GetObjectName(shot.FocusObject),
                coordinates = xyz == null ? null : new[] { xyz.X, xyz.Y, xyz.Z },
                enabled = CanWebPickFocus(point),
                warning = shot.Enabled && shot.Focus == null && (!shot.InheritStart || shot.FocusSource > 0)
            };
        }

        private static string PreviewImage(Image image, ref Image previous, ref string data)
        {
            if (ReferenceEquals(image, previous)) return data;
            previous = image;
            data = null;
            if (image == null) return null;
            try
            {
                using (var stream = new MemoryStream())
                {
                    image.Save(stream, ImageFormat.Png);
                    data = "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
                }
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("[AutoRecorder] 读取视角缩略图失败：" + ex.Message); }
            return data;
        }

        private bool WebVisible(Control control) =>
            !_webFieldVisibility.TryGetValue(control, out bool visible) || visible;

        private void WireWebAction(string id, Button button, Action action, bool allowWhileBusy)
        {
            void Run()
            {
                if (!button.Enabled || (_busy && !allowWhileBusy)) return;
                try { action(); } catch (Exception ex) { Report(ex); }
            }
            button.Click += (sender, args) => Run();
            _webActions.Add(id, (button, Run));
        }

        private Dictionary<string, Control> WebFields() => new Dictionary<string, Control>
        {
            ["mode"] = _mode, ["addKind"] = _addKind,
            ["name"] = _name, ["enabled"] = _enabled, ["kind"] = _kind, ["trigger"] = _trigger,
            ["start"] = _start, ["location"] = _location, ["duration"] = _duration, ["startView"] = _startView,
            ["focusMode"] = _focusMode, ["geometryCenter"] = _geometryCenter, ["motion"] = _motionToggle,
            ["axis"] = _axis, ["radius"] = _radius, ["height"] = _height, ["startAngle"] = _startAngle,
            ["angle"] = _angle, ["distance"] = _distance, ["smooth"] = _smooth
        };

        internal object ReadWebEditor()
        {
            var ranges = _shots == null ? new List<ShotRange>() : ShotPlan.Ranges(_shots);
            double maximum = Math.Max(1, Math.Max(_operationDuration ?? 0, ranges
                .Where(range => range.Start.HasValue)
                .Select(range => range.Start.Value + range.Shot.Duration).DefaultIfEmpty().Max()));
            var starts = ranges.ToDictionary(range => range.Shot.Id, range => range.Start);
            return new
            {
                version = _webPlanVersion,
                selected = Selected?.Id,
                quick = _quick,
                busy = _busy,
                fields = WebFields().ToDictionary(pair => pair.Key, pair =>
                    RecorderWebField.Read(pair.Value, WebVisible(pair.Key == "motion" ? _motionRow : pair.Value),
                        _webWarnedFields.Contains(pair.Value))),
                actions = WebActionStates(false),
                summary = _summary.Text,
                instruction = _instruction.Text,
                status = _status.Text,
                issue = _selectedIssue,
                focus = ReadWebFocus(),
                startImage = PreviewImage(Selected?.FromThumbnail, ref _webStartImage, ref _webStartPreview),
                endImage = PreviewImage(Selected?.ToThumbnail, ref _webEndImage, ref _webEndPreview),
                maximum,
                shots = (_shots ?? Array.Empty<CameraShot>()).Select(shot => new
                {
                    id = shot.Id,
                    name = shot.Name,
                    kind = _kind.Items[(int)shot.Kind].ToString(),
                    trigger = shot.ToString().Substring((shot.Name ?? "").Length).TrimStart(' ', '·'),
                    start = starts.TryGetValue(shot.Id, out double? start) ? start : null,
                    duration = shot.Duration,
                    channel = Channel(shot),
                    enabled = shot.Enabled,
                    issue = _hints.TryGetValue(shot.Id, out string issue) ? issue : null
                }).ToArray()
            };
        }

        internal object ReadWebPlayback() => new
        {
            time = _transportTime.Text,
            cursor = _simulationRunning ? _simulationTime : _timelineCursor,
            playing = _simulationRunning || _previewTimer.Enabled || _singlePaused,
            progress = _preview.Value,
            scrub = _preview.Enabled,
            actions = WebActionStates(true)
        };

        private object WebActionStates(bool playback) => _webActions
            .Where(pair => IsPlaybackAction(pair.Key) == playback)
            .ToDictionary(pair => pair.Key, pair =>
            {
                var button = pair.Value.Button;
                return new
                {
                    enabled = button.Enabled,
                    visible = pair.Key != "captureEnd" || Selected?.Kind == ShotKind.Move,
                    label = button.AccessibleName ?? button.Text,
                    active = (button as TransportIconButton)?.Active ?? false
                };
            });

        private static bool IsPlaybackAction(string id) =>
            id == "PlayShot" || id == "PlayOperation" || id == "Pause" || id == "Stop" || id == "RestoreView";

        internal bool IsCurrentWebShot(JObject message) => IsWebPlan(message) && Selected != null
            && Guid.TryParse((string)message["shot"], out Guid id) && id == Selected.Id;

        internal bool IsWebPlan(JObject message) => (int?)message["version"] == _webPlanVersion;

        internal void ReceiveWebEditor(JObject message)
        {
            string type = (string)message["type"];
            string key = (string)message["key"];
            if (!IsWebPlan(message)) return;
            Guid? shot = Guid.TryParse((string)message["shot"], out var id) ? id : (Guid?)null;
            if (type == "shotAction" && key != null && _webActions.TryGetValue(key, out var action))
            {
                if (key == "captureEnd" && Selected?.Kind != ShotKind.Move) return;
                if (shot == Selected?.Id || key == "Stop" || key == "Pause") action.Run();
                return;
            }
            if (_busy) return;
            switch (type)
            {
                case "shotField" when key != null && (shot == Selected?.Id || key == "mode" || key == "addKind"):
                    if (WebFields().TryGetValue(key, out var field)
                        && WebVisible(key == "motion" ? _motionRow : field))
                        RecorderWebField.Write(field, message["value"]);
                    break;
                case "selectShot" when !_quick && _shots != null:
                    var selected = _shots.FirstOrDefault(item => item.Id == shot);
                    if (selected != null && !ReferenceEquals(selected, Selected))
                    {
                        _timelineSelecting = true;
                        _singlePaused = false;
                        try { _list.SelectedItem = selected; }
                        finally { _timelineSelecting = false; }
                        _timelineCursor = SelectedRange()?.Start;
                        RefreshTransportFeedback();
                    }
                    break;
                case "reorderShot" when shot.HasValue:
                    ReorderShot(shot.Value, (int?)message["value"] ?? -1, _shots);
                    break;
                case "timeline" when !_quick:
                    double? time = (double?)message["value"];
                    if (!time.HasValue || double.IsNaN(time.Value) || double.IsInfinity(time.Value)) break;
                    int? lane = (int?)message["lane"];
                    _hitLane = lane >= 0 && lane <= 2 ? lane : null;
                    SelectTimelineTime(time.Value);
                    break;
                case "scrub" when _preview.Enabled && shot == Selected?.Id:
                    _preview.Value = Math.Max(0, Math.Min(1000, (int?)message["value"] ?? 0));
                    ScrubPreview();
                    break;
            }
        }

        private void ScrubPreview()
        {
            _previewTimer.Stop();
            PreviewAt(_preview.Value / 1000.0);
        }
    }
}
