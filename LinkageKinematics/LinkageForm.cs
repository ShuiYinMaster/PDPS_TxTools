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
using TxTools.WeldGunDefiner.UI;
using ReferencePlane = TxTools.WeldGunDefiner.Math.ReferencePlane;
using Vec3 = TxTools.WeldGunDefiner.Math.Vec3;

namespace TxTools.LinkageKinematics
{
    internal sealed class LinkageForm : PickAwareTxForm
    {
        private static LinkageForm _instance;
        private static readonly Size DesignSize = new Size(1120, 700);
        private static readonly Regex ElementId = new Regex(@"\A[NL][1-9][0-9]*\z");
        private static readonly Regex BindingKey = new Regex(@"\A(?:base|(?:point|axis|slider):N[1-9][0-9]*|(?:body|barrel):L[1-9][0-9]*)\z");
        private const string SketchFilter = "连杆草图 (*.json)|*.json";
        private const int MaxSketchBytes = 4 * 1024 * 1024;
        private const int RoleRow = 1, CoordinateRow = 3, GeometryRow = 4;
        private readonly TxDocument _document;
        private readonly long _documentGeneration;
        private readonly WebView2 _web = new WebView2 { Dock = DockStyle.Fill };
        private readonly TxObjEditBoxCtrl _targetPicker = new TxObjEditBoxCtrl { PickLevel = TxPickLevel.Component, PickOnly = true, PickAndClear = true };
        private readonly TxObjEditBoxCtrl _planePicker = new TxObjEditBoxCtrl
        {
            PickLevel = TxPickLevel.Entity, PickOnly = true, PickAndClear = true,
            ValidatorType = TxValidatorType.AnyLocatableObjectAndFace
        };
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
        private readonly Label _readiness = Label();
        private readonly Label _loading = Label();
        private readonly Label _modelingStatus = Label();
        private readonly ToolTip _statusTip = new ToolTip();
        private readonly Button _create = Button("创建并注入公式");
        private readonly Button _clear = Button("清除坐标");
        private readonly Button _enableModeling = Button("启用建模");
        private readonly ListView _bindingList = new ListView
        {
            View = View.Details, HeaderStyle = ColumnHeaderStyle.None, FullRowSelect = true, MultiSelect = false,
            HideSelection = false, Dock = DockStyle.Fill, Margin = Padding.Empty, BorderStyle = BorderStyle.FixedSingle
        };
        private readonly Dictionary<string, CoordinateBinding> _points = new Dictionary<string, CoordinateBinding>();
        private readonly Dictionary<string, List<ITxObject>> _bodies = new Dictionary<string, List<ITxObject>>();
        private readonly Dictionary<string, (ITxObject Body, TxColor Original)> _highlights =
            new Dictionary<string, (ITxObject, TxColor)>();
        private ITxKinematicsModellable _target;
        private ITxObject _planeSource;
        private bool _scaled, _syncing, _ready, _busy, _loadingDocument;
        private bool _geometryReadPending;
        private bool _sketchDialogOpen;
        private string _pendingSketchImport;
        private bool _setupReady;
        private long _sceneRevision;
        private string _setupProblem = "";
        private List<Choice> _checklist = new List<Choice>();
        private Choice _active;
        private string _selectionKey;
        private TableLayoutPanel _sidebar, _pickerLayout;
        private Panel _coordinateBox, _geometryBox;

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
            Activated += (sender, args) => DisplayPicker();
            FormClosed += (sender, args) => ClearHighlights();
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

            var right = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Margin = Padding.Empty,
                Padding = new Padding(12, 2, 4, 0)
            };
            right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            foreach (var height in new[] { 32, 42, 35 }) right.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            var bindingScroll = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, AutoScroll = true };
            PluginUiPolicy.AllowListScrolling(bindingScroll);
            var sidebar = _sidebar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, RowCount = 6, Margin = Padding.Empty
            };
            sidebar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var height in new[] { 23, 33, 34, 23, 33, 56 })
                sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, height));

            var targetHeading = Label("当前工程的目标设备");
            targetHeading.Font = FormUiKit.BoldFont;
            sidebar.Controls.Add(targetHeading, 0, 0);
            sidebar.Controls.Add(FramePicker(_targetPicker), 0, 1);
            var modeling = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
            modeling.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            modeling.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 102));
            _modelingStatus.AutoEllipsis = true;
            _enableModeling.Dock = DockStyle.Fill;
            modeling.Controls.Add(_modelingStatus, 0, 0);
            modeling.Controls.Add(_enableModeling, 1, 0);
            sidebar.Controls.Add(modeling, 0, 2);
            var planeHeading = Label("基准平面（Frame 或平面，可选）");
            planeHeading.Font = FormUiKit.BoldFont;
            sidebar.Controls.Add(planeHeading, 0, 3);
            sidebar.Controls.Add(FramePicker(_planePicker), 0, 4);
            _statusTip.SetToolTip(_planePicker, "拾取 Frame 或实体平面以确定旋转法向。留空时从节点与导轨推导。");
            var checklist = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            var checklistHeading = Label("绑定清单");
            checklistHeading.Font = FormUiKit.BoldFont;
            checklistHeading.Dock = DockStyle.Top;
            checklistHeading.Height = 23;
            _bindingList.Columns.Add("项目");
            _bindingList.Columns.Add("状态");
            checklist.Controls.Add(_bindingList);
            checklist.Controls.Add(checklistHeading);
            sidebar.Controls.Add(checklist, 0, 5);

            // Keep the native picker outside the scrollable setup so every reserved row stays visible.
            var pickerLayout = _pickerLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, RowCount = 5, Margin = Padding.Empty
            };
            pickerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var height in new[] { 25, 0, 34, 0, 0 })
                pickerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            _title.Font = FormUiKit.BoldFont;
            pickerLayout.Controls.Add(_title, 0, 0);
            pickerLayout.Controls.Add(_role, 0, RoleRow);
            pickerLayout.Controls.Add(_hint, 0, 2);
            _coordinateBox = FramePicker(_coordinate);
            pickerLayout.Controls.Add(_coordinateBox, 0, CoordinateRow);
            var geometryPane = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            _geometry.AutoSize = false;
            _geometryBox = FramePicker(_geometry);
            geometryPane.Controls.Add(_geometryBox);
            _clear.Dock = DockStyle.Top;
            geometryPane.Controls.Add(_clear);
            pickerLayout.Controls.Add(geometryPane, 0, GeometryRow);
            _readiness.Font = FormUiKit.BoldFont;
            _readiness.AutoEllipsis = _status.AutoEllipsis = true;
            right.Controls.Add(_readiness, 0, 2);
            right.Controls.Add(_status, 0, 3);
            _create.Dock = DockStyle.Fill;
            _create.Enabled = false;
            right.Controls.Add(_create, 0, 4);
            right.Controls.Add(pickerLayout, 0, 1);
            bindingScroll.Controls.Add(sidebar);
            right.Controls.Add(bindingScroll, 0, 0);
            layout.Controls.Add(right, 1, 0);
            Controls.Add(layout);
        }

        private static Panel FramePicker(Control picker)
        {
            var frame = new Panel { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 2, 0, 2) };
            frame.Controls.Add(picker);
            bool arranging = false;
            void FitPicker(object sender, EventArgs args)
            {
                if (arranging) return;
                arranging = true;
                try { picker.Bounds = frame.ClientRectangle; }
                finally { arranging = false; }
            }
            // The PS SDK can reset picker bounds during initialization.
            frame.ClientSizeChanged += FitPicker;
            picker.HandleCreated += FitPicker;
            picker.SizeChanged += FitPicker;
            picker.LocationChanged += FitPicker;
            if (picker is UserControl view) view.Load += FitPicker;
            FitPicker(frame, EventArgs.Empty);
            return frame;
        }

        private void WirePickers()
        {
            foreach (var picker in new Control[] { _targetPicker, _planePicker, _coordinate, _geometry })
            {
                picker.Font = FormUiKit.BaseFont;
                picker.Margin = Padding.Empty;
                PickFocus.Wire(picker);
            }
            _role.Dock = DockStyle.Top;
            _bindingList.MouseUp += (sender, args) =>
            {
                if (args.Button == MouseButtons.Left && _bindingList.GetItemAt(args.X, args.Y)?.Tag is Choice choice)
                    HandlePick(() => OpenBinding(choice, true));
            };
            _bindingList.ItemActivate += (sender, args) =>
            {
                if (_bindingList.SelectedItems.Count == 1 && _bindingList.SelectedItems[0].Tag is Choice choice)
                    HandlePick(() => OpenBinding(choice, true));
            };
            _bindingList.SizeChanged += (sender, args) => ResizeBindingColumns();
            _targetPicker.Picked += (sender, args) => HandlePick(() => SetTarget(args.IsValidObjectPicked ? args.Object : null));
            _targetPicker.TypeValid += (sender, args) => HandlePick(() => SetTarget(_targetPicker.Object));
            _targetPicker.TypeInvalid += (sender, args) => HandlePick(() => SetTarget(null));
            _enableModeling.Click += (sender, args) => HandlePick(EnableModeling);
            _planePicker.Picked += (sender, args) => HandlePick(() =>
                SetPlane(args.IsValidObjectPicked ? args.Object : null));
            _planePicker.TypeValid += (sender, args) => HandlePick(() =>
            {
                if (!Equals(_planePicker.Object, _planeSource)) SetPlane(_planePicker.Object);
            });
            _planePicker.TypeInvalid += (sender, args) => HandlePick(() =>
            {
                if (_planePicker.Object == null) SetPlane(null);
            });
            _coordinate.ValidFrameSet += (sender, args) => HandlePick(() => StoreCoordinate(null, _coordinate.GetLocation()));
            _coordinate.InvalidFrameSet += (sender, args) => HandlePick(() => StoreCoordinate(null, null));
            _coordinate.Picked += (sender, args) => HandlePick(() =>
            {
                if (args is TxFrameEditBoxCtrl_PickedEventArgs picked && picked.Location != null)
                {
                    var source = picked.Object is TxPoint || picked.Object is TxFrame ? picked.Object as ITxLocatableObject : null;
                    var face = ReadFaceFrame(picked.Object, picked.Location);
                    StoreCoordinate(source, source?.AbsoluteLocation ?? face ?? picked.Location,
                        picked.Object is TxFrame || face != null, picked.Object);
                }
            });
            _geometry.ObjectInserted += (sender, args) => QueueGeometryRead();
            _geometry.RowDeleted += (sender, args) => QueueGeometryRead();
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
                        DisplayPicker();
                        PublishScene();
                        break;
                    case "selection":
                        ReadSelection(message);
                        break;
                    case "setup":
                        ReadSetup(message);
                        break;
                    case "xgunWizard":
                        OpenXGunWizard(message);
                        break;
                    case "refresh":
                        DisplayPicker();
                        PublishScene();
                        break;
                    case "saveSketch":
                        QueueSketchDialog(() => SaveSketch(message["sketch"] as JObject));
                        break;
                    case "openSketch":
                        QueueSketchDialog(OpenSketch);
                        break;
                    case "sketchImportResult":
                        FinishSketchImport((string)message["error"]);
                        break;
                }
            }
            catch (Exception ex) { Report(ex.Message); }
        }

        private void QueueSketchDialog(Action action)
        {
            if (_sketchDialogOpen || _pendingSketchImport != null) return;
            _sketchDialogOpen = true;
            // A modal file dialog must run after the WebView2 message callback has returned.
            BeginInvoke((Action)(() =>
            {
                try { if (!IsDisposed && !_busy) action(); }
                catch (Exception ex) { if (!IsDisposed) Report(ex.Message); }
                finally { _sketchDialogOpen = false; }
            }));
        }

        private void SaveSketch(JObject sketch)
        {
            if (sketch == null) throw new InvalidOperationException("无法读取当前草图。");
            string content = JsonConvert.SerializeObject(sketch, Formatting.Indented);
            if (System.Text.Encoding.UTF8.GetByteCount(content) + 3 > MaxSketchBytes)
                throw new InvalidOperationException("草图文件超过 4 MB。");
            using (var dialog = new SaveFileDialog
            {
                Title = "保存草图", Filter = SketchFilter, DefaultExt = "json", AddExtension = true, FileName = "连杆草图.json"
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                CrossEnvIO.TransferFile.Write(dialog.FileName, content);
                Report("已保存草图 · " + Path.GetFileName(dialog.FileName));
            }
        }

        private void OpenSketch()
        {
            using (var dialog = new OpenFileDialog
            {
                Title = "导入草图", Filter = SketchFilter, CheckFileExists = true
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                string text;
                using (var stream = File.OpenRead(dialog.FileName))
                using (var reader = new StreamReader(stream))
                {
                    if (stream.Length > MaxSketchBytes) throw new InvalidOperationException("草图文件超过 4 MB。");
                    text = reader.ReadToEnd();
                }
                _pendingSketchImport = Path.GetFileName(dialog.FileName);
                try { _web.CoreWebView2.PostWebMessageAsJson(Serialize(new { type = "importSketch", text })); }
                catch { _pendingSketchImport = null; throw; }
                _create.Enabled = false;
            }
        }

        private void FinishSketchImport(string error)
        {
            if (_pendingSketchImport == null) return;
            string name = _pendingSketchImport;
            _pendingSketchImport = null;
            if (!string.IsNullOrEmpty(error))
            {
                RefreshModelingState();
                Report("无法导入草图 · " + error);
                return;
            }
            ClearBindings();
            _checklist.Clear();
            _setupReady = false;
            SetSelection("", "PS 对象绑定");
            PublishScene();
            Report("已导入草图 · " + name + "。请在当前工程重新拾取坐标与几何。");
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
                bool barrel = role == "cylinder" && (string)message["part"] == "barrel";
                string key = (barrel ? "barrel:" : "body:") + id;
                string caption = barrel ? "缸体几何" : role == "cylinder" ? "活塞杆几何" : name + " 几何";
                OpenBinding(_checklist.FirstOrDefault(choice => choice.Key == key) ??
                    new Choice(key, caption, false, tint: ParseBindingTint((string)message["color"])),
                    false, role == "cylinder");
            }
        }

        private void ReadSetup(JObject message)
        {
            var choices = new List<Choice>();
            var seen = new HashSet<string>();
            if (message["tasks"] is JArray tasks)
                foreach (var task in tasks.OfType<JObject>())
                {
                    string key = (string)task["key"], caption = (string)task["caption"];
                    if (!BindingKey.IsMatch(key ?? "") || string.IsNullOrWhiteSpace(caption) || !seen.Add(key)) continue;
                    bool coordinate = key.StartsWith("point:", StringComparison.Ordinal) || key.StartsWith("axis:", StringComparison.Ordinal);
                    choices.Add(new Choice(key, caption, coordinate, (bool?)task["required"] == true,
                        (string)task["tone"], ParseBindingTint((string)task["color"])));
                }
            _checklist = choices;
            bool current = (long?)message["revision"] == _sceneRevision;
            _setupReady = current && (bool?)message["ready"] == true;
            _setupProblem = current ? (string)message["problem"] ?? "" : "";
            RefreshModelingState();
            RefreshChecklist();
            RefreshHighlights();
        }

        private void OpenBinding(Choice choice, bool fromList, bool focusPicker = true)
        {
            SetSelection("binding:" + choice.Key, choice.Caption, choice);
            if (fromList && _ready)
                _web.CoreWebView2.PostWebMessageAsJson(Serialize(new { type = "bindingSelection", key = choice.Key }));
            var picker = choice.Coordinate ? (Control)_coordinate : _geometry;
            if (focusPicker && picker.Enabled) picker.Focus();
        }

        private int BindingCount(Choice choice)
        {
            if (choice.Coordinate)
                return _points.TryGetValue(choice.Key, out var point) && point.Read() != null ? 1 : 0;
            return _bodies.TryGetValue(choice.Key, out var bodies) ? bodies.Count(body => body.IsValid()) : 0;
        }

        private void RefreshChecklist()
        {
            var missing = new List<string>();
            _bindingList.BeginUpdate();
            try
            {
                _bindingList.Items.Clear();
                foreach (var choice in _checklist)
                {
                    int count = BindingCount(choice);
                    if (count == 0 && choice.Required) missing.Add(choice.Caption);
                    string state = count == 0 ? (choice.Required ? "待拾取" : "可选") :
                        choice.Coordinate ? "已拾取" : "已绑 " + count + " 件";
                    var item = new ListViewItem(new[] { choice.Caption, state }) { Tag = choice };
                    if (!choice.Coordinate) item.ForeColor = choice.Tint ?? BindingInk(choice.Tone);
                    _bindingList.Items.Add(item);
                    if (_active?.Key == choice.Key) item.Selected = true;
                }
            }
            finally { _bindingList.EndUpdate(); }
            float scale = _scaled ? FormUiKit.GetLayoutScale(this) : 1f;
            _sidebar.RowStyles[5].Height = 27 * scale + Math.Max(1, Math.Min(8, _checklist.Count)) *
                (_bindingList.Font.Height + 5 * scale);
            ResizeBindingColumns();
            _readiness.Text = _target == null ? "请选择目标设备" : missing.Count > 0 ?
                "待拾取 " + missing.Count + " 项 · " + string.Join("、", missing) :
                _setupReady ? (_create.Enabled ? "设置已齐全，可以创建" : "设置已齐全，可以预览") :
                string.IsNullOrEmpty(_setupProblem) ? "等待校核" : _setupProblem;
            _statusTip.SetToolTip(_readiness, _readiness.Text);
        }

        private void ResizeBindingColumns()
        {
            if (_bindingList.Columns.Count < 2) return;
            int stateWidth = (int)Math.Ceiling(76 * (_scaled ? FormUiKit.GetLayoutScale(this) : 1f));
            _bindingList.Columns[0].Width = Math.Max(20, _bindingList.ClientSize.Width - stateWidth - SystemInformation.VerticalScrollBarWidth);
            _bindingList.Columns[1].Width = stateWidth;
        }

        private void SetSelection(string selectionKey, string title, params Choice[] choices)
        {
            _title.Text = title;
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
            HandlePick(FlushGeometryRead);
            _active = _role.SelectedItem as Choice;
            bool frame = _active?.Coordinate == true;
            bool bodies = _active != null && !frame;
            bool enabled = RefreshModelingState();
            _syncing = true;
            _pickerLayout.SuspendLayout();
            try
            {
                PickFocus.SetSuspended(_coordinate, !frame || !enabled);
                PickFocus.SetSuspended(_geometry, !bodies || !enabled);
                _role.Visible = _role.Items.Count > 1;
                _role.Enabled = _role.Items.Count > 1;
                var scale = _scaled ? FormUiKit.GetLayoutScale(this) : 1f;
                _pickerLayout.RowStyles[RoleRow].Height = _role.Items.Count > 1 ? 29 * scale : 0;
                _pickerLayout.RowStyles[CoordinateRow].Height = frame ? 36 * scale : 0;
                int gridHeight = Math.Max((int)Math.Ceiling(174 * scale),
                    CrossEnvIO.CrossEnvPickForm.NativeGridHeight(_geometry.Font, DeviceDpi));
                _pickerLayout.RowStyles[GeometryRow].Height = bodies ? gridHeight + 2 : frame ? 30 * scale : 0;
                _coordinateBox.Visible = _clear.Visible = frame;
                _geometryBox.Visible = bodies;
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
                    : _active == null ? "从绑定清单或左侧图形点选要拾取的项目。"
                    : !enabled ? "请选取设备，并启用运动学建模。"
                    : frame ? "激活坐标选取器，在当前工程拾取点、坐标系或坐标。"
                    : "激活多选框，在当前工程拾取属于目标设备的实体或零件。";
            }
            finally { _pickerLayout.ResumeLayout(); _syncing = false; }
            RefreshChecklist();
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
            if (!Equals(target, _target)) ClearBindings();
            _target = target;
            Report(_target == null ? "请在当前 PS 工程选取可建模设备。" :
                "目标设备 · " + _target.Name + "。启用建模后，逐个绑定节点与杆件。");
            DisplayPicker();
            PublishScene();
        }

        private void ClearBindings()
        {
            _geometryReadPending = false;
            ClearHighlights();
            _points.Clear();
            _bodies.Clear();
            _planeSource = null;
            _syncing = true;
            try { _planePicker.Object = null; }
            finally { _syncing = false; }
        }

        private bool RefreshModelingState()
        {
            bool editable = false;
            bool canEnable = false;
            bool empty = false;
            string status;
            try
            {
                if (!SameDocument()) status = "工程已切换，请重新打开插件";
                else if (_target == null || !_target.IsValid()) status = "请选取可建模设备";
                else if (!_target.IsOpenForKinematicsModeling)
                {
                    status = "未开启运动学建模";
                    canEnable = true;
                }
                else
                {
                    editable = !_busy;
                    empty = _target.Links.Count == 0 && _target.Joints.Count == 0;
                    status = empty ? "已开启运动学建模" : "设备已有运动学，可拾取和预览";
                }
            }
            catch (Exception ex) { status = ex.Message; }
            _modelingStatus.Text = status;
            _statusTip.SetToolTip(_modelingStatus, status);
            _enableModeling.Enabled = canEnable && !_busy;
            _create.Enabled = _ready && editable && empty && _setupReady && _pendingSketchImport == null;
            PickFocus.SetSuspended(_planePicker, !editable);
            _planePicker.Enabled = editable;
            return editable;
        }

        private void EnableModeling()
        {
            EnsureDocument();
            if (!(_target is ITxComponent component) || !_target.IsValid()) return;
            try
            {
                if (!_target.IsOpenForKinematicsModeling) component.SetModelingScope();
                if (!_target.IsOpenForKinematicsModeling)
                    throw new InvalidOperationException("PS 未开启运动学建模，请确认目标设备可编辑。");
                Report("已启用建模。可拾取基准平面及各零位坐标。");
            }
            finally
            {
                DisplayPicker();
                PublishScene();
            }
        }

        private void SetPlane(ITxObject source)
        {
            EnsureDocument();
            if (!RefreshModelingState()) return;
            _planeSource = ReadPlaneFrame(source) != null ? source : null;
            if (source != null && _planeSource == null)
            {
                _syncing = true;
                try { _planePicker.Object = null; }
                finally { _syncing = false; }
                Report("基准平面支持 PS Frame，或从图形窗口拾取实体平面。");
            }
            else Report(_planeSource == null ? "已清除基准平面，将从零位节点与导轨推导。" :
                "已选基准平面 · " + _planeSource.Name + "。");
            PublishScene();
        }

        private static TxTransformation ReadPlaneFrame(ITxObject source)
            => source is TxFrame frame && frame.IsValid() ? frame.AbsoluteLocation : ReadFaceFrame(source, null);

        private static TxTransformation ReadFaceFrame(ITxObject source, TxTransformation pick)
        {
            if (!(source is ITxFace) && !(source is ITx2Dimensional)) return null;
            if (!source.IsValid()) return null;
            TxPlaneData data = null;
            try
            {
                if (source is ITx2Dimensional surface)
                {
                    if (!surface.IsPlanar(0.05)) return null;
                    data = surface.GetPlaneData(0.05);
                }
            }
            catch (TxNotImplementedException) { }
            // Older CGR face wrappers expose GetPlaneData rather than ITx2Dimensional.
            if (data == null && source is ITxFace)
                try { data = source.GetType().GetMethod("GetPlaneData", Type.EmptyTypes)?.Invoke(source, null) as TxPlaneData; }
                catch (System.Reflection.TargetInvocationException) { return null; }
            if (data == null) return null;

            var sdkNormal = data.Normal;
            if (sdkNormal == null) return null;
            var normal = new Vec3(sdkNormal);
            if (!(normal.Length > 1e-8) || double.IsInfinity(normal.Length)) return null;
            var point = pick == null ? new Vec3(data.ProjectPoint(new TxVector(0, 0, 0))) :
                new Vec3(pick[0, 3], pick[1, 3], pick[2, 3]);
            var plane = new ReferencePlane(normal, point);
            var columns = new[] { plane.AxisX, plane.AxisY, plane.Normal, plane.Origin };
            var result = new TxTransformation();
            for (int column = 0; column < columns.Length; column++)
            {
                result[0, column] = columns[column].X;
                result[1, column] = columns[column].Y;
                result[2, column] = columns[column].Z;
            }
            return result;
        }

        private void StoreCoordinate(ITxLocatableObject source, TxTransformation location, bool hasNormal = false, ITxObject pickedObject = null)
        {
            if (_syncing || _busy || _active?.Coordinate != true) return;
            if (!SameDocument()) { Report("工程已切换，请重新打开连杆运动学。"); return; }
            if (location == null)
                _points.Remove(_active.Key);
            else
            {
                // The native editor can emit ValidFrameSet after Picked. Preserve the face/frame normal for the same point.
                if (pickedObject == null && _points.TryGetValue(_active.Key, out var existing) && existing.MatchesPoint(location))
                    return;
                _points[_active.Key] = new CoordinateBinding(source, location, hasNormal, pickedObject);
            }
            PublishScene();
        }

        private void OpenXGunWizard(JObject message)
        {
            if (_pendingSketchImport != null) return;
            FlushGeometryRead();
            EnsureDocument();
            if (!RefreshModelingState()) throw new InvalidOperationException("请先选择目标设备并开启运动学建模。");
            CoordinateBinding ReadBinding(string tag)
            {
                string id = (string)message[tag];
                if (!BindingKey.IsMatch("point:" + id) || !_points.TryGetValue("point:" + id, out var binding) || binding.Read() == null)
                    throw new InvalidOperationException("请先在当前设备拾取 " + tag.ToUpperInvariant() + " 铰点。");
                return binding;
            }
            Vec3 Column(TxTransformation location, int column) =>
                new Vec3(location[0, column], location[1, column], location[2, column]);
            List<ITxObject> Bodies(string key) => _bodies.TryGetValue(key, out var bodies)
                ? bodies.Where(body => body.IsValid()).ToList() : new List<ITxObject>();

            var a = ReadBinding("a");
            var o = ReadBinding("o");
            var c = ReadBinding("c");
            var model = new WeldGunModel
            {
                TargetKinematics = _target,
                TargetComponent = _target as ITxComponent,
                TargetDevice = _target as ITxDevice,
                WorldA = Column(a.Read(), 3), WorldO = Column(o.Read(), 3), WorldC = Column(c.Read(), 3),
                HasA = true, HasO = true, HasC = true,
                HingeA = a.Source, HingeO = o.Source, HingeC = c.Source,
                FixedLinkBodies = Bodies("base"),
                InputLinkBodies = Bodies("barrel:" + (string)message["cylinder"]),
                CouplerLinkBodies = Bodies("body:" + (string)message["cylinder"]),
                OutputLinkBodies = Bodies("body:" + (string)message["arm"]),
                PistonStroke = (double)message["stroke"], OpenGap = (double)message["opening"], WearAllowance = (double)message["wear"]
            };
            var plane = ReadPlane();
            if (plane != null) model.PlaneNormal = Column(plane, 2);
            else if (a.HasNormal) model.PlaneNormal = Column(a.Read(), 2);
            if (!new WeldGunService(model).UpdateHingePoints(out string planeError))
                throw new InvalidOperationException(planeError);
            ClearHighlights();
            if (!WeldGunWizardForm.TryOpenFromLinkage(model))
            {
                RefreshHighlights();
                throw new InvalidOperationException("X 枪向导已打开。请完成或关闭其中的工作，再从这里继续。");
            }
            Close();
        }

        private void QueueGeometryRead()
        {
            if (_syncing || _busy || _geometryReadPending || _active == null || _active.Coordinate || !IsHandleCreated) return;
            _geometryReadPending = true;
            BeginInvoke((Action)(() => HandlePick(FlushGeometryRead)));
        }

        private void FlushGeometryRead()
        {
            if (!_geometryReadPending) return;
            _geometryReadPending = false;
            if (_syncing || _busy || _active == null || _active.Coordinate || _target == null) return;
            if (!SameDocument()) { Report("工程已切换，请重新打开连杆运动学。"); return; }
            var bodies = new List<ITxObject>();
            var invalid = new List<int>();
            var rejected = new List<string>();
            var otherBindings = _checklist.Where(choice => !choice.Coordinate && choice.Key != _active.Key)
                .SelectMany(choice => _bodies.TryGetValue(choice.Key, out var bound)
                    ? bound.Where(body => body.IsValid()).Select(body => (Body: body, Caption: choice.Caption))
                    : Enumerable.Empty<(ITxObject Body, string Caption)>()).ToList();
            var existingIds = _bodies.TryGetValue(_active.Key, out var previous)
                ? new HashSet<string>(previous.Where(body => body.IsValid()).Select(body => body.Id)) : new HashSet<string>();
            var rows = Enumerable.Range(0, _geometry.Count)
                .Select(row => (Row: row, Body: _geometry.GetObject(row) as ITxObject))
                .OrderByDescending(entry => entry.Body != null && entry.Body.IsValid() && existingIds.Contains(entry.Body.Id));
            foreach (var entry in rows)
            {
                var obj = entry.Body;
                if (!LinkageBuilder.ValidateBody(obj, _target, out var reason))
                {
                    rejected.Add(reason ?? "请选择目标设备内的实体或零件。");
                }
                else if (bodies.Any(body => LinkageBuilder.OverlapsBody(obj, body)))
                {
                    rejected.Add(obj.Name + " 已选取，或与本组中的父子几何重复。");
                }
                else
                {
                    var conflict = otherBindings.FirstOrDefault(entry => LinkageBuilder.OverlapsBody(obj, entry.Body));
                    if (conflict.Body == null)
                    {
                        bodies.Add(obj);
                        continue;
                    }
                    rejected.Add(obj.Name + " 与「" + conflict.Caption + "」中已绑定几何重复或有父子关系。");
                }
                invalid.Add(entry.Row);
            }
            _syncing = true;
            try { foreach (var row in invalid.OrderByDescending(value => value)) _geometry.DeleteRow(row); }
            finally { _syncing = false; }
            _bodies[_active.Key] = bodies;
            int uncolored = RefreshHighlights();
            Report("已绑定 " + bodies.Count + " 件。" + (invalid.Count == 0 ? "" :
                " 已过滤 " + invalid.Count + " 项。 " + string.Join(" ", rejected.Distinct())) +
                (uncolored == 0 ? "" : " PS 未能给 " + uncolored + " 件几何着色。"));
            PublishScene();
        }

        private static TxColor BindingColor(string tone)
        {
            switch (tone)
            {
                case "base": return PsSdkHelper.ColorFixed;
                case "barrel": return PsSdkHelper.ColorInput;
                case "rod": return PsSdkHelper.ColorCoupler;
                case "slider": return PsSdkHelper.ColorLnk2;
                default: return PsSdkHelper.ColorOutput;
            }
        }

        private static Color? ParseBindingTint(string text)
        {
            if (text?.Length == 7 && text[0] == '#' && int.TryParse(text.Substring(1),
                System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var rgb))
                return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
            return null;
        }

        private static Color BindingInk(string tone)
        {
            switch (tone)
            {
                case "base": return Color.FromArgb(150, 75, 15);
                case "barrel": return Color.FromArgb(17, 107, 62);
                case "rod": return Color.FromArgb(115, 86, 0);
                case "slider": return Color.FromArgb(140, 42, 119);
                default: return Color.FromArgb(32, 79, 151);
            }
        }

        private int RefreshHighlights()
        {
            if (_busy) return 0;
            if (!SameDocument()) { ClearHighlights(); return 0; }
            var desired = new Dictionary<string, (ITxDisplayableObject Object, TxColor Color)>();
            foreach (var choice in _checklist.Where(item => !item.Coordinate))
                if (_bodies.TryGetValue(choice.Key, out var bodies))
                {
                    var color = choice.Tint is Color tint ? new TxColor(tint.R, tint.G, tint.B) : BindingColor(choice.Tone);
                    foreach (var body in bodies.Where(item => item.IsValid()))
                        foreach (var geometry in DisplayGeometry(body))
                            if (!desired.ContainsKey(geometry.Id)) desired.Add(geometry.Id, (geometry, color));
                }
            bool changed = false;
            foreach (var key in _highlights.Keys.Where(key => !desired.ContainsKey(key)).ToList())
            {
                RestoreHighlight(_highlights[key].Body, _highlights[key].Original);
                _highlights.Remove(key);
                changed = true;
            }
            int failed = 0;
            foreach (var entry in desired)
            {
                try
                {
                    var body = entry.Value.Object;
                    var current = body.Color;
                    var color = entry.Value.Color;
                    if (_highlights.TryGetValue(entry.Key, out var previous) && Equals(current, color)) continue;
                    var original = previous.Body != null ? previous.Original : current;
                    body.Color = color;
                    _highlights[entry.Key] = (body, original);
                    changed = true;
                }
                catch (Exception ex)
                {
                    failed++;
                    System.Diagnostics.Trace.WriteLine("[Linkage] " + ex.Message);
                }
            }
            if (changed) PsSdkHelper.RefreshView();
            return failed;
        }

        private static IEnumerable<ITxDisplayableObject> DisplayGeometry(ITxObject body)
        {
            // Setting a component's Color can recolor every descendant while its own Color is null.
            // Color its renderable entities directly so each entity keeps its individual original color.
            if (body is ITxObjectCollection collection && !(body is ITxGeometry))
            {
                try
                {
                    var descendants = collection.GetAllDescendants(new TxTypeFilter(typeof(ITxGeometry)));
                    var entities = descendants?.Cast<ITxObject>().Where(entity => !(entity is TxFrame) && !(entity is TxPoint) &&
                        !(entity is ITxFace) && entity.IsValid()).OfType<ITxDisplayableObject>().ToList();
                    if (entities?.Count > 0) return entities;
                }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine("[Linkage] " + ex.Message); }
            }
            return body is ITxDisplayableObject displayable ? new[] { displayable } : Array.Empty<ITxDisplayableObject>();
        }

        private void ClearHighlights()
        {
            if (_highlights.Count == 0) return;
            foreach (var old in _highlights.Values) RestoreHighlight(old.Body, old.Original);
            _highlights.Clear();
            PsSdkHelper.RefreshView();
        }

        private static void RestoreHighlight(ITxObject body, TxColor color)
        {
            if (!body.IsValid()) return;
            try
            {
                var displayable = (ITxDisplayableObject)body;
                if (color == null) displayable.RestoreColor();
                else displayable.Color = color;
            }
            catch { PsSdkHelper.Unhighlight(body); }
        }

        private Scene CaptureScene()
        {
            EnsureDocument();
            var frames = new Dictionary<string, Frame>();
            foreach (var entry in _points)
            {
                var location = entry.Value.Read();
                if (location != null) frames.Add(entry.Key, new Frame(location, entry.Value.HasNormal));
            }
            var plane = ReadPlane();
            if (plane != null) frames.Add("plane", new Frame(plane, true));
            return new Scene
            {
                Frames = frames,
                Bodies = _bodies.ToDictionary(pair => pair.Key, pair => pair.Value.Count(body => body.IsValid())),
                Target = _target != null,
                Revision = _sceneRevision
            };
        }

        private TxTransformation ReadPlane()
        {
            if (_planeSource == null) return null;
            var plane = ReadPlaneFrame(_planeSource);
            return plane ?? throw new InvalidOperationException("基准平面已失效，请重新拾取或清除。");
        }

        private void PublishScene()
        {
            if (!_ready || _web.CoreWebView2 == null) return;
            _sceneRevision++;
            _setupReady = _create.Enabled = false;
            _setupProblem = "";
            try
            {
                RefreshChecklist();
                _web.CoreWebView2.PostWebMessageAsJson(Serialize(new { type = "scene", scene = CaptureScene() }));
            }
            catch (Exception ex) { Report(ex.Message); }
        }

        private async System.Threading.Tasks.Task CreateMechanism()
        {
            HandlePick(FlushGeometryRead);
            if (_busy || !_ready || !_setupReady || !RefreshModelingState() || !_create.Enabled) return;
            ClearHighlights();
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
                Report(LinkageBuilder.Create(_document, _target, plan, _bodies));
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
                    DisplayPicker();
                    if (_planePicker.Enabled) RefreshHighlights();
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
            internal readonly string Key, Caption, Tone;
            internal readonly bool Coordinate, Required;
            internal readonly Color? Tint;
            internal Choice(string key, string caption, bool coordinate, bool required = false, string tone = null, Color? tint = null)
            {
                Key = key;
                Caption = caption;
                Coordinate = coordinate;
                Required = required;
                Tone = tone;
                Tint = tint;
            }
            public override string ToString() => Caption;
        }

        private sealed class CoordinateBinding
        {
            private readonly ITxLocatableObject _source;
            private readonly TxTransformation _snapshot;
            internal bool HasNormal { get; }
            internal ITxObject Source { get; }
            internal CoordinateBinding(ITxLocatableObject source, TxTransformation snapshot, bool hasNormal, ITxObject pickedObject)
            {
                _source = source;
                _snapshot = snapshot;
                HasNormal = hasNormal;
                Source = pickedObject ?? source;
            }
            internal TxTransformation Read() => _source == null ? _snapshot : _source.IsValid() ? _source.AbsoluteLocation : null;
            internal bool MatchesPoint(TxTransformation location)
            {
                var current = Read();
                if (current == null) return false;
                for (int row = 0; row < 3; row++)
                    if (Math.Abs(current[row, 3] - location[row, 3]) > 1e-6) return false;
                return true;
            }
        }

        private sealed class Scene
        {
            public Dictionary<string, Frame> Frames { get; set; }
            public Dictionary<string, int> Bodies { get; set; }
            public bool Target { get; set; }
            public long Revision { get; set; }
        }

        private sealed class Frame
        {
            public double[] Point { get; }
            public double[] X { get; }
            public double[] Y { get; }
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public double[] Normal { get; }
            internal Frame(TxTransformation transform, bool hasNormal)
            {
                Point = Column(transform, 3);
                X = Column(transform, 0);
                Y = Column(transform, 1);
                if (hasNormal) Normal = Column(transform, 2);
            }
            private static double[] Column(TxTransformation transform, int index)
                => new[] { transform[0, index], transform[1, index], transform[2, index] };
        }
    }
}
