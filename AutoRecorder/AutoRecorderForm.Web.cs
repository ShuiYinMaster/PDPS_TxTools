using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TxTools.Common;
using Tecnomatix.Engineering;

namespace TxTools.AutoRecorder
{
    public partial class AutoRecorderForm
    {
        private readonly Timer _webTimer = new Timer { Interval = 60 };
        private WebView2 _recorderWeb;
        private readonly Label _webStartupLabel = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Text = "正在加载操作录像…"
        };
        private bool _webNavigating, _webReady, _handlingWebMessage;
        private bool _webPlanBlocked;
        private int _webJumpVersion;
        private string _webJumpTarget;
        private bool _webStatePending, _webStatusPending, _webProgressPending;
        private DateTime _webDeadline;
        private JObject _lastWebState = new JObject();

        private async Task StartWebWorkspace()
        {
            try
            {
                string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TxTools", "WebView2", "AutoRecorder");
                var environment = await CoreWebView2Environment.CreateAsync(null, cache);
                if (IsDisposed || Disposing) return;

                BuildWebWorkspace();
                await _recorderWeb.EnsureCoreWebView2Async(environment);
                if (IsDisposed || Disposing) return;
                _recorderWeb.AllowExternalDrop = false;
                var core = _recorderWeb.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.NewWindowRequested += (sender, args) => args.Handled = true;
                core.NavigationStarting += (sender, args) =>
                {
                    args.Cancel = !_webNavigating || !IsRecorderDocument(args.Uri);
                    if (!args.Cancel) _webNavigating = false;
                };
                core.NavigationCompleted += (sender, args) =>
                {
                    if (!args.IsSuccess) DeferWebFailure("页面加载失败：" + args.WebErrorStatus);
                };
                core.ProcessFailed += (sender, args) => DeferWebFailure("WebView2 进程异常：" + args.ProcessFailedKind);
                core.WebMessageReceived += ReceiveRecorderMessage;

                _webTimer.Tick += PublishWebState;
                _webDeadline = DateTime.UtcNow.AddSeconds(10);
                _webTimer.Start();
                _webNavigating = true;
                core.NavigateToString(ReadWebResource("Recorder.html")
                    .Replace("/* RECORDER_CSS */", ReadWebResource("Recorder.css"))
                    .Replace("/* RECORDER_JS */", ReadWebResource("Recorder.js")));
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing) ShowWebFailure(ex.Message);
            }
        }

        private void BuildWebWorkspace()
        {
            _recorderWeb = new WebView2
            {
                Dock = DockStyle.Fill, Margin = Padding.Empty,
                DefaultBackgroundColor = Color.FromArgb(237, 242, 246)
            };
            Controls.Add(_recorderWeb);
            _webStartupLabel.BringToFront();
        }

        private void ActivateWebWorkspace()
        {
            _webReady = true;
            _recorderWeb.BringToFront();
            _webStartupLabel.Hide();
            _shotEditor.WebStateChanged += QueueWebState;
            _shotEditor.WebProgressChanged += QueueWebProgress;
            QueueWebState();
            QueueWebStatus();
            QueueWebProgress();
        }

        private void DeferWebFailure(string reason)
        {
            if (!IsDisposed && !Disposing && IsHandleCreated)
                BeginInvoke(new Action(() => ShowWebFailure(reason)));
        }

        private void ShowWebFailure(string reason)
        {
            if (IsDisposed || Disposing) return;
            _webReady = false;
            EndWebPick();
            _webTimer.Stop();
            _shotEditor.WebStateChanged -= QueueWebState;
            _shotEditor.WebProgressChanged -= QueueWebProgress;
            _recorderWeb?.Dispose();
            _recorderWeb = null;
            Trace.WriteLine("[AutoRecorder] Web workspace failed: " + reason);
            _webStartupLabel.Text = "无法加载操作录像界面。请关闭窗口后重试。\n" + reason;
            _webStartupLabel.Show();
            _webStartupLabel.BringToFront();
        }

        private static bool IsRecorderDocument(string uri) =>
            uri == "about:blank" || (uri != null && uri.StartsWith("data:text/html;", StringComparison.Ordinal));

        private static string ReadWebResource(string name)
        {
            using (var stream = typeof(AutoRecorderForm).Assembly.GetManifestResourceStream("TxTools.AutoRecorder." + name))
            using (var reader = new StreamReader(stream ?? throw new InvalidOperationException("缺少界面资源 " + name)))
                return reader.ReadToEnd();
        }

        private void ReceiveRecorderMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (!IsRecorderDocument(args.Source) || IsDisposed || Disposing || !IsHandleCreated) return;
            string json = args.WebMessageAsJson;
            // File dialogs and the native player can run nested message loops.
            BeginInvoke(new Action(() =>
            {
                if (_recorderWeb == null || IsDisposed || Disposing || _handlingWebMessage) return;
                _handlingWebMessage = true;
                try
                {
                    var message = JObject.Parse(json);
                    if ((string)message["type"] == "ready")
                    {
                        if (!_webReady) ActivateWebWorkspace();
                        return;
                    }
                    if (!_webReady) return;
                    ReceiveWebAction(message);
                }
                catch (Exception ex)
                {
                    if (!_webReady) ShowWebFailure(ex.Message);
                    else UpdateStatusLabel(ex.Message, _lblTimer.Text);
                }
                finally { _handlingWebMessage = false; }
            }));
        }

        private Dictionary<string, Control> WebOutputFields() => new Dictionary<string, Control>
        {
            ["path"] = _txtPath, ["fps"] = _numFps, ["codec"] = _cmbCodec, ["timeSource"] = _cmbTimeSource,
            ["compression"] = _numCompression, ["customResolution"] = _chkCustomRes,
            ["width"] = _numResW, ["height"] = _numResH, ["speed"] = _cmbSpeedup,
            ["focusOperation"] = _chkFocus, ["autoApplyView"] = _chkAutoApplyView
        };

        private void ReceiveWebAction(JObject message)
        {
            string key = (string)message["key"];
            switch ((string)message["type"])
            {
                case "field":
                    if (key != null && WebOutputFields().TryGetValue(key, out var control))
                    {
                        RecorderWebField.Write(control, message["value"]);
                        if (key == "width" || key == "height") _lastWebState.Remove("output");
                    }
                    break;
                case "action":
                    switch (key)
                    {
                        case "browse" when _btnBrowse.Enabled: OnBrowse(this, EventArgs.Empty); break;
                        case "start" when _btnStart.Enabled: OnStart(this, EventArgs.Empty); break;
                        case "cancel" when _btnCancel.Enabled: OnCancel(this, EventArgs.Empty); break;
                        case "close": Close(); break;
                        case "pickOperations":
                            if (_webPick == WebPick.Operations) EndWebPick(); else BeginWebPick(WebPick.Operations);
                            break;
                        case "cancelPick": EndWebPick(); break;
                        case "focusPick" when _shotEditor.IsCurrentWebShot(message):
                            var target = _shotEditor.CanWebPickFocus(true) ? WebPick.FocusPoint : WebPick.FocusObject;
                            if (_webPick == target) EndWebPick(); else BeginWebPick(target);
                            break;
                        case "clearFocus" when _shotEditor.IsCurrentWebShot(message):
                            EndWebPick();
                            if (_shotEditor.CanWebPickFocus(true)) _shotEditor.SetWebFocusPoint(null);
                            else _shotEditor.SetWebFocusObject(null);
                            break;
                        case "readiness" when _webPlanBlocked:
                            RevealWebIssue();
                            break;
                        case "log": OnToggleLog(this, EventArgs.Empty); QueueWebStatus(); break;
                        case "recordLocation" when _btnKfSet.Enabled && WebLocationMatches(message):
                            OnKfSet(this, EventArgs.Empty); break;
                        case "previewLocation" when _btnKfPreview.Enabled && WebLocationMatches(message):
                            OnKfPreview(this, EventArgs.Empty); break;
                        case "clearLocation" when _btnKfClear.Enabled && WebLocationMatches(message):
                            OnKfClear(this, EventArgs.Empty); break;
                    }
                    break;
                case "location":
                    int row = (int?)message["value"] ?? -1;
                    if (_txtPath.Enabled && _shotEditor.IsWebPlan(message) && row >= 0 && row < _gridKf.Rows.Count)
                    {
                        _gridKf.ClearSelection();
                        _gridKf.Rows[row].Selected = true;
                    }
                    break;
                case "selectOperation":
                case "removeOperation":
                    ReceiveWebOperation(message, (string)message["type"] == "removeOperation");
                    break;
                case "setFocusPoint" when _shotEditor.IsCurrentWebShot(message):
                    if (message["value"] is JArray xyz && xyz.Count == 3
                        && xyz.All(v => v.Type == JTokenType.Integer || v.Type == JTokenType.Float))
                    {
                        var point = new TxVector((double)xyz[0], (double)xyz[1], (double)xyz[2]);
                        if (FiniteWebPoint(point))
                        {
                            EndWebPick();
                            _shotEditor.SetWebFocusPoint(point);
                        }
                    }
                    break;
                case "tab":
                    if (_webPick == WebPick.FocusObject || _webPick == WebPick.FocusPoint) EndWebPick();
                    break;
                default:
                    if (CheckWebDocument())
                    {
                        _shotEditor.ReceiveWebEditor(message);
                        if (_webPick == WebPick.FocusObject || _webPick == WebPick.FocusPoint) CurrentWebPick();
                    }
                    break;
            }
            if (_webReady) QueueWebState();
        }

        private void RevealWebIssue()
        {
            if (!CheckWebDocument()) return;
            foreach (var op in _operations)
            {
                var schedule = GetOrCreateSchedule(op);
                if (schedule.Quick) continue;
                var duration = PsReader.GetOperationDuration(op);
                int locations = PsReader.GetOperationLocations(op).Count;
                if (ShotPlan.Issues(schedule, duration, locations).Count == 0) continue;
                SelectWebOperation(op);
                _webJumpTarget = schedule.Keyframes.Any(key => key?.Camera != null
                    && (key.LocationIndex < 1 || key.LocationIndex > locations))
                    && (!schedule.Shots.Any(shot => shot.Enabled)
                        || ShotPlan.Issues(schedule.Shots, duration, locations).Count == 0)
                    ? "locations" : _shotEditor.RevealFirstWebIssue();
                _webJumpVersion++;
                return;
            }
        }

        private int SelectedWebLocation => _gridKf.SelectedRows.Count == 0 ? -1 : _gridKf.SelectedRows[0].Index;

        private bool WebLocationMatches(JObject message) => _shotEditor.IsWebPlan(message)
            && (int?)message["location"] == SelectedWebLocation;

        private void QueueWebState() { _webStatePending = true; }
        private void QueueWebProgress() { _webProgressPending = true; }
        private void QueueWebStatus() { _webStatusPending = true; }

        private void PublishWebState(object sender, EventArgs args)
        {
            if (!_webReady)
            {
                if (DateTime.UtcNow >= _webDeadline) ShowWebFailure("等待 HTML 界面初始化超时");
                return;
            }
            try
            {
                var changed = new JObject();
                if (_webStatePending)
                {
                    _webStatePending = false;
                    var editor = JObject.FromObject(_shotEditor.ReadWebEditor());
                    AddWebState(changed, "editor", editor);
                    AddWebState(changed, "output", JObject.FromObject(new
                    {
                        operation = _kfEditingOp == null ? "" : PsReader.GetObjectName(_kfEditingOp),
                        pathLabel = _lblPath.Text.TrimEnd('：', ':'),
                        fields = WebOutputFields().ToDictionary(pair => pair.Key, pair =>
                            RecorderWebField.Read(pair.Value,
                                warning: pair.Value == _txtPath && _txtPath.Enabled && string.IsNullOrWhiteSpace(_txtPath.Text))),
                        hint = _planHint.Text,
                        needsFix = _webPlanBlocked && _txtPath.Enabled && !string.IsNullOrWhiteSpace(_txtPath.Text),
                        start = _btnStart.Enabled, cancel = _btnCancel.Enabled, browse = _btnBrowse.Enabled,
                        settings = _advancedSettingsButton.Enabled
                    }));
                    AddWebState(changed, "picking", JObject.FromObject(new
                    {
                        operationsVersion = _operationsVersion,
                        operations = _operations.Select(op => new
                        {
                            name = PsReader.GetObjectName(op),
                            selected = ReferenceEquals(op, _kfEditingOp),
                            composed = _opSchedules.TryGetValue(op, out var schedule) && !schedule.Quick
                        }).ToArray(),
                        target = _webPick.ToString(),
                        hint = _webPickHint,
                        enabled = _txtPath.Enabled
                    }));
                    if (_webJumpTarget != null)
                        AddWebState(changed, "reveal", JObject.FromObject(new { target = _webJumpTarget, version = _webJumpVersion }));
                    AddWebState(changed, "locations", JObject.FromObject(new
                    {
                        hint = _lblKfStatus.Text,
                        selected = SelectedWebLocation,
                        rows = _gridKf.Rows.Cast<DataGridViewRow>().Select(row =>
                            row.Cells.Cast<DataGridViewCell>().Select(cell => Convert.ToString(cell.Value)).ToArray()).ToArray(),
                        recordLocation = _btnKfSet.Enabled, previewLocation = _btnKfPreview.Enabled,
                        clearLocation = _btnKfClear.Enabled
                    }));
                }
                if (_webProgressPending)
                {
                    _webProgressPending = false;
                    AddWebState(changed, "playback", JObject.FromObject(_shotEditor.ReadWebPlayback()));
                }
                if (_webStatusPending)
                {
                    _webStatusPending = false;
                    bool showLog = PluginLog.Enabled && _logExpanded;
                    string log = showLog ? _rtbLog.Text : "";
                    AddWebState(changed, "status", JObject.FromObject(new
                    {
                        text = _lblStatus.Text, elapsed = _lblTimer.Text, showLog,
                        logAvailable = PluginLog.Enabled,
                        log = log.Substring(Math.Max(0, log.Length - 32000))
                    }));
                }
                if (changed.HasValues)
                {
                    // Process Simulate can preload Newtonsoft.Json 13.0.3, which only has the overload with converters.
                    _recorderWeb.CoreWebView2.PostWebMessageAsJson(
                        changed.ToString(Formatting.None, Array.Empty<JsonConverter>()));
                }
            }
            catch (Exception ex) { ShowWebFailure(ex.Message); }
        }

        private void AddWebState(JObject changed, string key, JObject value)
        {
            if (JToken.DeepEquals(_lastWebState[key], value)) return;
            _lastWebState[key] = value;
            changed[key] = value.DeepClone();
        }
    }
}
