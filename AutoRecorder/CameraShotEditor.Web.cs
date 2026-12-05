using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;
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
        private bool _webPickersAttached;
        private bool _webPickerPage = true;
        private int _webObjectRow, _webPointRow;

        internal event Action WebStateChanged, WebProgressChanged;

        internal void MoveWebPickers(Panel objectHost, Panel pointHost)
        {
            if (objectHost != null)
            {
                _webObjectRow = _fields.GetRow(_object);
                _webPointRow = _fields.GetRow(_point);
                _webPickersAttached = true;
                objectHost.Controls.Add(_object);
                pointHost.Controls.Add(_point);
            }
            else if (_webPickersAttached)
            {
                _fields.Controls.Add(_object, 1, _webObjectRow);
                _fields.Controls.Add(_point, 1, _webPointRow);
                _webPickersAttached = false;
            }
            UpdateEnabled();
        }

        internal void ShowWebPickers(bool show)
        {
            _webPickerPage = show;
            UpdatePickerState();
        }

        private void UpdatePickerState()
        {
            if (_webPickersAttached)
            {
                _object.Parent.Visible = _webPickerPage && WebVisible(_object);
                _point.Parent.Visible = _webPickerPage && WebVisible(_point);
                _object.Visible = _point.Visible = true;
            }
            PickFocus.SetSuspended(_object, !_object.Visible || !_object.Enabled);
            PickFocus.SetSuspended(_point, !_point.Visible || !_point.Enabled);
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
                focus = !WebVisible(_object) ? (WebVisible(_point) ? "世界焦点坐标" : null)
                    : _kind.SelectedIndex == (int)ShotKind.Follow ? "跟随资源" : "焦点对象",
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
                    if (selected != null) _list.SelectedItem = selected;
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
