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

namespace TxTools.AutoRecorder
{
    public partial class AutoRecorderForm
    {
        private readonly Timer _webTimer = new Timer { Interval = 60 };
        private WebView2 _recorderWeb;
        private TableLayoutPanel _webWorkspace;
        private Control _nativeGridHost;
        private Label _webOperationInfo, _webFocusLabel;
        private Panel _webFocusSection, _webObjectHost, _webPointHost;
        private bool _webNavigating, _webReady, _webLocations, _handlingWebMessage;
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
                    if (!args.IsSuccess) DeferWebFallback("页面加载失败：" + args.WebErrorStatus);
                };
                core.ProcessFailed += (sender, args) => DeferWebFallback("WebView2 进程异常：" + args.ProcessFailedKind);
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
                if (!IsDisposed && !Disposing) UseNativeWorkspace(ex.Message);
            }
        }

        private void BuildWebWorkspace()
        {
            _webWorkspace = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = Padding.Empty,
                Margin = Padding.Empty, Visible = false, BackColor = Color.FromArgb(237, 242, 246)
            };
            float scale = FormUiKit.GetLayoutScale(this);
            _webWorkspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, (float)Math.Round(225 * scale)));
            _webWorkspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _webWorkspace.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var sidebar = new TableLayoutPanel
            {
                ColumnCount = 1, RowCount = 5, Dock = DockStyle.Fill,
                Padding = new Padding((int)Math.Round(12 * scale)), Margin = Padding.Empty,
                BackColor = Color.FromArgb(247, 249, 251)
            };
            sidebar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            sidebar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            sidebar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sidebar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            sidebar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var title = SidebarLabel("录制操作", true);
            var gridHint = SidebarLabel("在主视口或操作树拾取，可追加多个操作。");
            _webOperationInfo = SidebarLabel("");
            _webFocusLabel = SidebarLabel("", true);
            _webObjectHost = new Panel { Dock = DockStyle.Top, Height = (int)Math.Round(30 * scale) };
            _webPointHost = new Panel { Dock = DockStyle.Top, Height = (int)Math.Round(44 * scale) };
            _webFocusSection = new Panel { Dock = DockStyle.Fill, AutoSize = true, Visible = false };
            _webFocusSection.Controls.Add(_webPointHost);
            _webFocusSection.Controls.Add(_webObjectHost);
            _webFocusSection.Controls.Add(_webFocusLabel);
            sidebar.Controls.Add(title, 0, 0);
            sidebar.Controls.Add(gridHint, 0, 1);
            sidebar.Controls.Add(_webOperationInfo, 0, 3);
            sidebar.Controls.Add(_webFocusSection, 0, 4);
            _recorderWeb = new WebView2
            {
                Dock = DockStyle.Fill, Margin = Padding.Empty,
                DefaultBackgroundColor = Color.FromArgb(237, 242, 246)
            };
            _webWorkspace.Controls.Add(sidebar, 0, 0);
            _webWorkspace.Controls.Add(_recorderWeb, 1, 0);
            // Hidden behind the current workspace until the page confirms that its bridge is ready.
            Controls.Add(_webWorkspace);
            _webWorkspace.Visible = true;
            _workspace.BringToFront();
        }

        private static Label SidebarLabel(string text, bool heading = false) => new Label
        {
            Text = text, AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, 4, 0, 6),
            Font = heading ? FormUiKit.BoldFont : FormUiKit.BaseFont,
            ForeColor = heading ? Color.FromArgb(24, 43, 61) : Color.FromArgb(72, 91, 111)
        };

        private void ActivateWebWorkspace()
        {
            var sidebar = (TableLayoutPanel)_webWorkspace.GetControlFromPosition(0, 0);
            _nativeGridHost = _grid.Parent;
            _grid.MinimumSize = Size.Empty;
            sidebar.Controls.Add(_grid, 0, 2);
            _shotEditor.MoveWebPickers(_webObjectHost, _webPointHost);
            _workspace.Hide();
            _webWorkspace.BringToFront();
            _webReady = true;
            _shotEditor.WebStateChanged += QueueWebState;
            _shotEditor.WebProgressChanged += QueueWebProgress;
            QueueWebState();
            QueueWebStatus();
            QueueWebProgress();
            if (_grid.Enabled) FormUiKit.GridPickFocus.Activate(_grid);
        }

        private void DeferWebFallback(string reason)
        {
            if (!IsDisposed && !Disposing && IsHandleCreated)
                BeginInvoke(new Action(() => UseNativeWorkspace(reason)));
        }

        private void UseNativeWorkspace(string reason = null)
        {
            if (IsDisposed || Disposing) return;
            _webReady = false;
            _webTimer.Stop();
            _shotEditor.WebStateChanged -= QueueWebState;
            _shotEditor.WebProgressChanged -= QueueWebProgress;
            _workspace.Show();
            if (_nativeGridHost != null)
            {
                _nativeGridHost.Controls.Add(_grid);
                _nativeGridHost = null;
            }
            _shotEditor.MoveWebPickers(null, null);
            _webWorkspace?.Dispose();
            _webWorkspace = null;
            _recorderWeb = null;
            if (reason != null)
            {
                Trace.WriteLine("[AutoRecorder] Web workspace fallback: " + reason);
                UpdateStatusLabel("已切换到原生界面 · " + reason, _lblTimer.Text);
            }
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
                    if (!_webReady) UseNativeWorkspace(ex.Message);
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
                        case "native": UseNativeWorkspace(); break;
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
                    if (_cmbKfOpSelector.Enabled && _shotEditor.IsWebPlan(message) && row >= 0 && row < _gridKf.Rows.Count)
                    {
                        _gridKf.ClearSelection();
                        _gridKf.Rows[row].Selected = true;
                    }
                    break;
                case "tab":
                    _webLocations = key == "locations";
                    break;
                default:
                    _shotEditor.ReceiveWebEditor(message);
                    break;
            }
            if (_webReady) QueueWebState();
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
                if (DateTime.UtcNow >= _webDeadline) UseNativeWorkspace("等待 HTML 界面初始化超时");
                return;
            }
            try
            {
                var changed = new JObject();
                if (_webStatePending)
                {
                    _webStatePending = false;
                    _webOperationInfo.Text = GetGridCount() == 0 ? "未选择操作" : _lblOpInfo.Text;
                    var editor = JObject.FromObject(_shotEditor.ReadWebEditor());
                    string focus = _webLocations ? null : (string)editor["focus"];
                    _webFocusLabel.Text = focus ?? "";
                    _webFocusSection.Visible = focus != null;
                    _shotEditor.ShowWebPickers(focus != null);
                    AddWebState(changed, "editor", editor);
                    AddWebState(changed, "output", JObject.FromObject(new
                    {
                        operation = _kfEditingOp == null ? "" : PsReader.GetObjectName(_kfEditingOp),
                        pathLabel = _lblPath.Text.TrimEnd('：', ':'),
                        fields = WebOutputFields().ToDictionary(pair => pair.Key, pair =>
                            RecorderWebField.Read(pair.Value,
                                warning: pair.Value == _txtPath && _txtPath.Enabled && string.IsNullOrWhiteSpace(_txtPath.Text))),
                        hint = _planHint.Text,
                        start = _btnStart.Enabled, cancel = _btnCancel.Enabled, browse = _btnBrowse.Enabled,
                        settings = _advancedSettingsButton.Enabled
                    }));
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
            catch (Exception ex) { UseNativeWorkspace(ex.Message); }
        }

        private void AddWebState(JObject changed, string key, JObject value)
        {
            if (JToken.DeepEquals(_lastWebState[key], value)) return;
            _lastWebState[key] = value;
            changed[key] = value.DeepClone();
        }
    }
}
