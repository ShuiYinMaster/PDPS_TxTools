using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;
using TxTools.WeldGunDefiner.Core;

namespace TxTools.LinkageKinematics
{
    internal sealed class LinkageForm : PickAwareTxForm
    {
        private static LinkageForm _instance;
        private static readonly Size DesignSize = new Size(1120, 700);
        private static readonly Regex ElementId = new Regex(@"\A[NL][1-9][0-9]*\z");
        private readonly TxDocument _document;
        private readonly long _documentGeneration;
        private readonly WebView2 _web = new WebView2 { Dock = DockStyle.Fill };
        private readonly TxObjEditBoxCtrl _targetPicker = new TxObjEditBoxCtrl { PickLevel = TxPickLevel.Component, PickOnly = true, PickAndClear = true };
        private readonly TxFrameEditBoxCtrl _coordinate = new TxFrameEditBoxCtrl
        {
            PickLevel = TxPickLevel.Entity, EnableRelativeToWorkingFrameCoordinates = false
        };
        private readonly TxObjGridCtrl _geometry = new TxObjGridCtrl
        {
            PickLevel = TxPickLevel.Entity, EnableMultipleSelection = true, EnableRecurringObjects = false
        };
        private readonly ComboBox _role = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Label _title = Label();
        private readonly Label _hint = Label();
        private readonly Label _status = Label();
        private readonly Label _loading = Label();
        private readonly ToolTip _statusTip = new ToolTip();
        private readonly Button _create = Button("创建并注入公式");
        private readonly Button _clear = Button("清除坐标");
        private readonly Dictionary<string, CoordinateBinding> _points = new Dictionary<string, CoordinateBinding>();
        private readonly Dictionary<string, List<ITxObject>> _bodies = new Dictionary<string, List<ITxObject>>();
        private ITxComponent _component;
        private ITxKinematicsModellable _target;
        private bool _scaled, _syncing, _ready, _busy, _loadingDocument;
        private Choice _active;
        private string _selectionKey;
        private TableLayoutPanel _sidebar;

        internal static void Open()
        {
            if (_instance != null && !_instance.IsDisposed && !_instance.SameDocument())
                _instance.Close();
            if (_instance == null || _instance.IsDisposed)
            {
                _instance = new LinkageForm(TxApplication.ActiveDocument);
                _instance.Show();
            }
            else
            {
                if (_instance.WindowState == FormWindowState.Minimized) _instance.WindowState = FormWindowState.Normal;
                _instance.Activate();
            }
        }

        private LinkageForm(TxDocument document)
        {
            SemiModal = false;
            _document = document;
            _documentGeneration = SceneUndoScope.DocumentGeneration;
            FormUiKit.InitStandardForm(this, "连杆运动学", DesignSize, new Size(880, 600));
            BuildLayout();
            WirePickers();
            SetSelection("", "PS 对象绑定");
            Report("在当前 PS 工程选取目标设备，再绘制并绑定各节点和杆件。");
            Shown += async (sender, args) => await StartPreview();
            Disposed += (sender, args) => _statusTip.Dispose();
        }

        public override void OnInitTxForm()
        {
            base.OnInitTxForm();
            SemiModal = false;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, DesignSize);
            DisplayPicker();
        }

        private void BuildLayout()
        {
            var layout = new TableLayoutPanel
            {
                ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Padding = new Padding(8)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 328));
            var preview = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            _loading.Text = "正在加载连杆预览…";
            _loading.TextAlign = ContentAlignment.MiddleCenter;
            preview.Controls.Add(_web);
            preview.Controls.Add(_loading);
            _loading.BringToFront();
            layout.Controls.Add(preview, 0, 0);

            var sidebar = _sidebar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 11,
                Padding = new Padding(12, 2, 4, 0), Margin = Padding.Empty
            };
            sidebar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var height in new[] { 23, 31, 34, 25, 29, 34, 0, 0 })
                sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));

            var targetHeading = Label("1  ·  当前工程的目标设备");
            targetHeading.Font = FormUiKit.BoldFont;
            sidebar.Controls.Add(targetHeading, 0, 0);
            sidebar.Controls.Add(_targetPicker, 0, 1);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
            var plane = Button("机构平面");
            plane.Click += (sender, args) => SetSelection("plane", "机构平面", new Choice("plane", "平面坐标系", true));
            var ground = Button("机架几何");
            ground.Click += (sender, args) => SetSelection("base", "机架几何", new Choice("base", "机架几何", false));
            actions.Controls.Add(plane);
            actions.Controls.Add(ground);
            sidebar.Controls.Add(actions, 0, 2);
            _title.Font = FormUiKit.BoldFont;
            sidebar.Controls.Add(_title, 0, 3);
            sidebar.Controls.Add(_role, 0, 4);
            sidebar.Controls.Add(_hint, 0, 5);
            sidebar.Controls.Add(_coordinate, 0, 6);
            var geometryPane = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            _geometry.AutoSize = false;
            _geometry.Dock = DockStyle.Fill;
            geometryPane.Controls.Add(_geometry);
            _clear.Dock = DockStyle.Top;
            geometryPane.Controls.Add(_clear);
            sidebar.Controls.Add(geometryPane, 0, 7);
            _status.AutoEllipsis = true;
            sidebar.Controls.Add(_status, 0, 9);
            _create.Dock = DockStyle.Fill;
            _create.Enabled = false;
            sidebar.Controls.Add(_create, 0, 10);
            layout.Controls.Add(sidebar, 1, 0);
            Controls.Add(layout);
        }

        private void WirePickers()
        {
            foreach (var picker in new Control[] { _targetPicker, _coordinate, _geometry })
            {
                picker.Font = FormUiKit.BaseFont;
                picker.Margin = Padding.Empty;
                PickFocus.Wire(picker);
            }
            _targetPicker.Dock = _coordinate.Dock = DockStyle.Top;
            _targetPicker.Height = 26;
            _coordinate.Height = 28;
            _role.Dock = DockStyle.Top;
            _targetPicker.Picked += (sender, args) => HandlePick(() => SetTarget(args.IsValidObjectPicked ? args.Object : null));
            _targetPicker.TypeValid += (sender, args) => HandlePick(() => SetTarget(_targetPicker.Object));
            _targetPicker.TypeInvalid += (sender, args) => HandlePick(() => SetTarget(null));
            _coordinate.ValidFrameSet += (sender, args) => HandlePick(() => StoreCoordinate(null, _coordinate.GetLocation()));
            _coordinate.InvalidFrameSet += (sender, args) => HandlePick(() => StoreCoordinate(null, null));
            _coordinate.Picked += (sender, args) => HandlePick(() =>
            {
                if (args is TxFrameEditBoxCtrl_PickedEventArgs picked && picked.Location != null)
                {
                    var source = picked.Object is TxPoint || picked.Object is TxFrame ? picked.Object as ITxLocatableObject : null;
                    StoreCoordinate(source, source?.AbsoluteLocation ?? picked.Location);
                }
            });
            _geometry.ObjectInserted += (sender, args) => HandlePick(StoreGeometry);
            _geometry.RowDeleted += (sender, args) => HandlePick(StoreGeometry);
            _role.SelectedIndexChanged += (sender, args) => { if (!_syncing) DisplayPicker(); };
            _clear.Click += (sender, args) =>
            {
                StoreCoordinate(null, null);
                DisplayPicker();
                _coordinate.Focus();
            };
            _create.Click += async (sender, args) => await CreateMechanism();
        }

        private async System.Threading.Tasks.Task StartPreview()
        {
            try
            {
                var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TxTools", "WebView2", "LinkageKinematics");
                var environment = await CoreWebView2Environment.CreateAsync(null, cache);
                if (IsDisposed) return;
                await _web.EnsureCoreWebView2Async(environment);
                if (IsDisposed) return;
                _web.AllowExternalDrop = false;
                var core = _web.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.NewWindowRequested += (sender, args) => args.Handled = true;
                core.NavigationStarting += (sender, args) =>
                {
                    if (args.Uri == "about:blank") return;
                    if (_loadingDocument && args.Uri.StartsWith("data:text/html;", StringComparison.Ordinal))
                    {
                        _loadingDocument = false;
                        return;
                    }
                    args.Cancel = true;
                };
                core.NavigationCompleted += (sender, args) =>
                {
                    if (!args.IsSuccess) _loading.Text = "连杆预览加载失败 · " + args.WebErrorStatus;
                };
                core.WebMessageReceived += OnMessage;
                var html = Resource("Workbench.html")
                    .Replace("/* LINKAGE_SOLVER */", Resource("Solver.js"))
                    .Replace("/* LINKAGE_PLAN */", Resource("Plan.js"))
                    .Replace("/* LINKAGE_WORKBENCH */", Resource("Workbench.js"));
                _loadingDocument = true;
                core.NavigateToString(PluginUiPolicy.PrepareWebDocument(html));
            }
            catch (Exception ex)
            {
                if (!IsDisposed) _loading.Text = "无法加载连杆预览 · " + ex.Message;
            }
        }

        private static string Resource(string name)
        {
            using (var stream = typeof(LinkageForm).Assembly.GetManifestResourceStream("TxTools.LinkageKinematics." + name))
            using (var reader = new StreamReader(stream))
                return reader.ReadToEnd();
        }

        private void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_busy) return;
            try
            {
                var message = JObject.Parse(e.WebMessageAsJson);
                switch ((string)message["type"])
                {
                    case "ready":
                        _ready = true;
                        _loading.Visible = false;
                        _create.Enabled = _target != null;
                        PublishScene();
                        break;
                    case "selection":
                        ReadSelection(message);
                        break;
                    case "refresh":
                        PublishScene();
                        break;
                }
            }
            catch (Exception ex) { Report(ex.Message); }
        }

        private void ReadSelection(JObject message)
        {
            string id = (string)message["id"];
            if (id == null)
            {
                bool multiple = (int?)message["count"] > 1;
                SetSelection(multiple ? "multiple" : "", multiple ? "已选多个对象" : "PS 对象绑定");
                return;
            }
            if (!ElementId.IsMatch(id)) return;
            string name = (string)message["name"], role = (string)message["role"];
            if ((string)message["kind"] == "node")
            {
                var point = new Choice("point:" + id, "节点零位坐标", true);
                if (role == "guide")
                    SetSelection("node:" + id, name, point, new Choice("axis:" + id, "导轨正向第二点", true),
                        new Choice("slider:" + id, "滑块几何", false));
                else
                    SetSelection("node:" + id, name, point);
            }
            else if ((string)message["kind"] == "member")
            {
                var body = new Choice("body:" + id, role == "cylinder" ? "活塞杆几何" : "杆件几何", false);
                if (role == "cylinder")
                    SetSelection("member:" + id, name, body, new Choice("barrel:" + id, "缸体几何", false));
                else
                    SetSelection("member:" + id, name, body);
            }
        }

        private void SetSelection(string selectionKey, string title, params Choice[] choices)
        {
            _title.Text = "2  ·  " + title;
            var key = _selectionKey == selectionKey ? _active?.Key : null;
            _selectionKey = selectionKey;
            _syncing = true;
            try
            {
                _role.Items.Clear();
                _role.Items.AddRange(choices);
                _role.SelectedItem = choices.FirstOrDefault(choice => choice.Key == key) ?? choices.FirstOrDefault();
            }
            finally { _syncing = false; }
            DisplayPicker();
        }

        private void DisplayPicker()
        {
            _active = _role.SelectedItem as Choice;
            bool frame = _active?.Coordinate == true;
            bool bodies = _active != null && !frame;
            bool enabled = _target != null && !_busy && SameDocument();
            _syncing = true;
            _sidebar.SuspendLayout();
            try
            {
                PickFocus.SetSuspended(_coordinate, !frame || !enabled);
                PickFocus.SetSuspended(_geometry, !bodies || !enabled);
                _role.Visible = _active != null;
                _role.Enabled = _role.Items.Count > 1;
                var scale = _scaled ? FormUiKit.GetLayoutScale(this) : 1f;
                _sidebar.RowStyles[4].Height = _active != null ? 29 * scale : 0;
                _sidebar.RowStyles[6].Height = frame ? 33 * scale : 0;
                int gridHeight = Math.Max((int)Math.Ceiling(174 * scale),
                    CrossEnvIO.CrossEnvPickForm.NativeGridHeight(_geometry.Font, DeviceDpi));
                _geometry.MinimumSize = new Size(0, gridHeight);
                _sidebar.RowStyles[7].Height = bodies ? gridHeight : frame ? 30 * scale : 0;
                _coordinate.Visible = _clear.Visible = frame;
                _geometry.Visible = bodies;
                _coordinate.Enabled = _clear.Enabled = _geometry.Enabled = enabled;
                if (frame)
                {
                    if (_points.TryGetValue(_active.Key, out var binding) && binding.Read() is TxTransformation location)
                        _coordinate.SetLocation(location);
                    else
                        _coordinate.Text = "";
                }
                if (bodies)
                {
                    var objects = new TxObjectList();
                    if (_bodies.TryGetValue(_active.Key, out var list))
                        foreach (var obj in list.Where(item => item.IsValid())) objects.Add(obj);
                    _geometry.Objects = objects;
                }
                _hint.Text = _selectionKey == "multiple" ? "单击一个节点或杆件即可绑定 PS 对象。"
                    : _active == null ? "在左侧点选一个节点或杆件。"
                    : !enabled ? "请在当前工程选取目标设备。"
                    : _active.Key == "plane" ? "拾取平行于运动平面的 PS 坐标系，正 Z 为旋转正向。"
                    : frame ? "激活坐标选取器，在当前工程拾取点、坐标系或坐标。"
                    : "激活多选框，在当前工程拾取属于目标设备的实体或零件。";
            }
            finally { _sidebar.ResumeLayout(); _syncing = false; }
        }

        private void SetTarget(ITxObject obj)
        {
            if (_syncing || _busy) return;
            EnsureDocument();
            var target = obj as ITxKinematicsModellable;
            var component = obj as ITxComponent;
            if (target == null || component == null || !obj.IsValid())
            {
                target = null;
                component = null;
                if (obj != null)
                {
                    _syncing = true;
                    try { _targetPicker.Object = null; }
                    finally { _syncing = false; }
                }
            }
            if (!Equals(target, _target))
            {
                _points.Clear();
                _bodies.Clear();
            }
            _target = target;
            _component = component;
            _create.Enabled = _ready && _target != null;
            Report(_target == null ? "请在当前 PS 工程选取可建模设备。" :
                "目标设备 · " + _target.Name + "。绘制机构后，逐个绑定节点与杆件。");
            DisplayPicker();
            PublishScene();
        }

        private void StoreCoordinate(ITxLocatableObject source, TxTransformation location)
        {
            if (_syncing || _busy || _active?.Coordinate != true) return;
            if (!SameDocument()) { Report("工程已切换，请重新打开连杆运动学。"); return; }
            if (location == null)
                _points.Remove(_active.Key);
            else
            {
                if (source == null && _points.TryGetValue(_active.Key, out var existing) && existing.Matches(location))
                    return;
                _points[_active.Key] = new CoordinateBinding(source, location);
            }
            PublishScene();
        }

        private void StoreGeometry()
        {
            if (_syncing || _busy || _active == null || _active.Coordinate || _target == null) return;
            if (!SameDocument()) { Report("工程已切换，请重新打开连杆运动学。"); return; }
            var bodies = new List<ITxObject>();
            var invalid = new List<int>();
            string reason = null;
            for (int i = 0; i < _geometry.Count; i++)
            {
                if (_geometry.GetObject(i) is ITxObject obj && LinkageBuilder.ValidateBody(obj, _target, out reason))
                    bodies.Add(obj);
                else
                    invalid.Add(i);
            }
            _syncing = true;
            try { for (int i = invalid.Count - 1; i >= 0; i--) _geometry.DeleteRow(invalid[i]); }
            finally { _syncing = false; }
            _bodies[_active.Key] = bodies;
            Report(invalid.Count == 0 ? "已绑定 " + bodies.Count + " 个实体或零件。" : reason ?? "请选择目标设备内的有效几何。");
            PublishScene();
        }

        private Scene CaptureScene()
        {
            EnsureDocument();
            var frames = new Dictionary<string, Frame>();
            foreach (var entry in _points)
            {
                var location = entry.Value.Read();
                if (location != null) frames.Add(entry.Key, new Frame(location));
            }
            return new Scene
            {
                Frames = frames,
                Bodies = _bodies.ToDictionary(pair => pair.Key, pair => pair.Value.Count),
                Target = _target != null
            };
        }

        private void PublishScene()
        {
            if (!_ready || _web.CoreWebView2 == null) return;
            try { _web.CoreWebView2.PostWebMessageAsJson(Serialize(new { type = "scene", scene = CaptureScene() })); }
            catch (Exception ex) { Report(ex.Message); }
        }

        private async System.Threading.Tasks.Task CreateMechanism()
        {
            if (_busy || !_ready || _target == null) return;
            _busy = true;
            _create.Enabled = _targetPicker.Enabled = _web.Enabled = false;
            PickFocus.SetSuspended(_targetPicker, true);
            DisplayPicker();
            try
            {
                EnsureDocument();
                if (!_target.IsValid()) throw new InvalidOperationException("目标设备已失效，请重新选取。");
                LinkageBuilder.RequireEmpty(_target);
                Report("正在根据当前 PS 零位坐标校核连杆、关节及公式…");
                string scene = Serialize(CaptureScene());
                var response = JObject.Parse(await _web.ExecuteScriptAsync("window.compileLinkageForPs(" + scene + ")"));
                if (IsDisposed) return;
                if (response["error"] != null) throw new InvalidOperationException((string)response["error"]);
                if (scene != Serialize(CaptureScene())) throw new InvalidOperationException("PS 拾取数据在计算时发生变化，请重新创建。");
                var plan = response["plan"]?.ToObject<LinkagePlan>();
                Report(LinkageBuilder.Create(_document, _component, _target, plan, _bodies));
                PsSdkHelper.RefreshView();
            }
            catch (Exception ex) { if (!IsDisposed) Report(ex.Message); }
            finally
            {
                _busy = false;
                if (!IsDisposed)
                {
                    _targetPicker.Enabled = _web.Enabled = true;
                    PickFocus.SetSuspended(_targetPicker, false);
                    _create.Enabled = _target != null && SameDocument();
                    DisplayPicker();
                }
            }
        }

        private bool SameDocument()
            => _document != null && Equals(_document, TxApplication.ActiveDocument) && _documentGeneration == SceneUndoScope.DocumentGeneration;

        private void EnsureDocument()
        {
            if (!SameDocument()) throw new InvalidOperationException("工程已切换或重新加载，请重新打开连杆运动学。");
        }

        private void HandlePick(Action action)
        {
            if (_syncing || _busy) return;
            try { action(); }
            catch (Exception ex) { Report(ex.Message); }
        }

        private void Report(string message)
        {
            _status.Text = message;
            _statusTip.SetToolTip(_status, message);
        }
        private static string Serialize(object value) => JsonConvert.SerializeObject(value,
            new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() });

        private static Label Label(string text = "") => new Label
        {
            Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty, Font = FormUiKit.BaseFont
        };
        private static Button Button(string text) => FormUiKit.MkFuncButton(text, FormUiKit.Theme.BtnSecondary);

        private sealed class Choice
        {
            internal readonly string Key, Caption;
            internal readonly bool Coordinate;
            internal Choice(string key, string caption, bool coordinate) { Key = key; Caption = caption; Coordinate = coordinate; }
            public override string ToString() => Caption;
        }

        private sealed class CoordinateBinding
        {
            private readonly ITxLocatableObject _source;
            private readonly TxTransformation _snapshot;
            internal CoordinateBinding(ITxLocatableObject source, TxTransformation snapshot) { _source = source; _snapshot = snapshot; }
            internal TxTransformation Read() => _source == null ? _snapshot : _source.IsValid() ? _source.AbsoluteLocation : null;
            internal bool Matches(TxTransformation location)
            {
                var current = Read();
                if (current == null) return false;
                for (int row = 0; row < 3; row++)
                    for (int col = 0; col < 4; col++)
                        if (Math.Abs(current[row, col] - location[row, col]) > 1e-8) return false;
                return true;
            }
        }

        private sealed class Scene
        {
            public Dictionary<string, Frame> Frames { get; set; }
            public Dictionary<string, int> Bodies { get; set; }
            public bool Target { get; set; }
        }

        private sealed class Frame
        {
            public double[] Point { get; }
            public double[] X { get; }
            public double[] Y { get; }
            internal Frame(TxTransformation transform)
            {
                Point = Column(transform, 3);
                X = Column(transform, 0);
                Y = Column(transform, 1);
            }
            private static double[] Column(TxTransformation transform, int index)
                => new[] { transform[0, index], transform[1, index], transform[2, index] };
        }
    }
}
