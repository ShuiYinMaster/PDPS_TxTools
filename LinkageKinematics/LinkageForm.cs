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
using Vec3 = TxTools.WeldGunDefiner.Math.Vec3;

namespace TxTools.LinkageKinematics
{
    internal sealed class LinkageForm : PickAwareTxForm
    {
        private static LinkageForm _instance;
        private static readonly Size DesignSize = new Size(1120, 700);
        private static readonly Regex ElementId = new Regex(@"\A[NL][1-9][0-9]*\z");
        private static readonly Regex BindingKey = new Regex(@"\A(?:base|(?:point|axis|slider):N[1-9][0-9]*|(?:body|barrel|caxis):L[1-9][0-9]*)\z");
        private const string SketchFilter = "连杆草图 (*.json)|*.json";
        private const int MaxSketchBytes = 4 * 1024 * 1024;
        private const int RoleRow = 1, CoordinateRow = 3, GeometryRow = 4;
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
        private readonly Label _readiness = Label();
        private readonly Label _progress = Label("绑定清单");
        private readonly Button _next = Button("下一项");
        private readonly Button _toggle = Button("收起左侧");
        private readonly Button _details = Button("查看详情");
        private readonly Queue<string> _messages = new Queue<string>();
        private readonly Label _loading = Label();
        private readonly Label _modelingStatus = Label();
        private readonly ToolTip _statusTip = new ToolTip();
        private readonly Button _create = Button("创建并注入公式");
        private readonly Button _clear = Button("清除坐标");
        private readonly Button _enableModeling = Button("启用建模");
        private readonly Button _editExisting = Button("编辑关节");
        private readonly CheckBox _replace = new CheckBox { Text = "清理后重建", AutoSize = true, Anchor = AnchorStyles.Left };
        private TableLayoutPanel _existingRow;
        private bool? _hasSketch;
        private readonly ListView _bindingList = new ListView
        {
            View = View.Details, HeaderStyle = ColumnHeaderStyle.None, FullRowSelect = true, MultiSelect = false,
            HideSelection = false, Dock = DockStyle.Fill, Margin = Padding.Empty, BorderStyle = BorderStyle.FixedSingle
        };
        private readonly Dictionary<string, CoordinateBinding> _points = new Dictionary<string, CoordinateBinding>();
        private readonly Dictionary<string, List<ITxObject>> _bodies = new Dictionary<string, List<ITxObject>>();
        private readonly Dictionary<string, (ITxDisplayableObject Body, TxColor Applied)> _highlights =
            new Dictionary<string, (ITxDisplayableObject, TxColor)>();
        private ITxKinematicsModellable _target;
        private LinkageDefinition _loadedDefinition, _pendingDefinition;
        private bool _scaled, _syncing, _ready, _busy, _loadingDocument;
        private bool _geometryReadPending, _resolvingOverlap;
        private readonly HashSet<string> _pendingGeometryIds = new HashSet<string>();
        private bool _sketchDialogOpen;
        private string _pendingSketchImport;
        private bool _pendingDevice, _deviceLoaded;
        private JArray _draftChanges;
        private JArray _tableChanges = new JArray();
        private string _editRevision;
        private readonly Dictionary<string,string> _bindingLinks = new Dictionary<string,string>();
        private bool DeviceLinked => _deviceLoaded && _draftChanges != null;
        private readonly Dictionary<string,string> _pointJoints = new Dictionary<string,string>();
        private bool _setupReady;
        private long _sceneRevision;
        private string _setupProblem = "";
        private string _estimatedLimits = "";
        private List<Choice> _checklist = new List<Choice>();
        private Choice _active;
        private string _lastRevealedKey;
        private string _selectionKey;
        private TableLayoutPanel _pickerLayout;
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
            Activated += (sender, args) =>
            {
                if (!_syncing && !_busy) DisplayPicker();
                ApplyButtonTheme();
            };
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
            // The shared DPI pass normalizes button anchors. Restore the action column afterwards.
            foreach (var action in new[] { _toggle, _enableModeling, _editExisting, _next, _clear, _create })
                action.Anchor = AnchorStyles.Right;
            _details.Anchor = AnchorStyles.Left;
            ApplyButtonTheme();
            DisplayPicker();
        }

        private static TableLayoutPanel ActionRow(Control caption, Button action)
        {
            var row = new TableLayoutPanel
            {
                ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            action.Anchor = AnchorStyles.Right;
            action.Margin = new Padding(6, 0, 0, 0);
            row.Controls.Add(caption, 0, 0);
            row.Controls.Add(action, 1, 0);
            return row;
        }

        private void BuildLayout()
        {
            var layout = new TableLayoutPanel
            {
                ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Padding = new Padding(8)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 350));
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
                Padding = new Padding(8, 2, 4, 0)
            };
            right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            foreach (var height in new[] { 32, 42, 35 }) right.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            var checklistArea = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            PluginUiPolicy.AllowListScrolling(checklistArea);
            var sidebar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, ColumnCount = 1, RowCount = 6, Margin = Padding.Empty
            };
            sidebar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var height in new[] { 32, 30, 32, 0, 32 })
                sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var targetHeading = Label("1   当前工程 · 目标设备");
            targetHeading.Font = FormUiKit.BoldFont;
            var toggle = _toggle;
            sidebar.Controls.Add(ActionRow(targetHeading, toggle), 0, 0);
            Size expandedSize = Size.Empty, expandedMinimum = Size.Empty;
            toggle.Click += (sender, args) => HandlePick(() =>
            {
                if (!FlushGeometryRead()) return;
                layout.SuspendLayout();
                try
                {
                    if (preview.Visible)
                    {
                        expandedSize = Size;
                        expandedMinimum = MinimumSize;
                        int compactWidth = Width - preview.Width;
                        preview.Visible = false;
                        MinimumSize = new Size(compactWidth, MinimumSize.Height);
                        Width = compactWidth;
                        toggle.Text = "展开左侧";
                    }
                    else
                    {
                        MinimumSize = expandedMinimum;
                        Size = expandedSize;
                        var work = Screen.FromControl(this).WorkingArea;
                        Left = Math.Max(work.Left, Math.Min(Left, work.Right - Width));
                        preview.Visible = true;
                        toggle.Text = "收起左侧";
                    }
                }
                finally { layout.ResumeLayout(true); }
                if (_active != null) (_active.Coordinate ? (Control)_coordinate : _geometry).Focus();
            });
            sidebar.Controls.Add(FramePicker(_targetPicker), 0, 1);
            _modelingStatus.AutoEllipsis = true;
            sidebar.Controls.Add(ActionRow(_modelingStatus, _enableModeling), 0, 2);
            _existingRow = ActionRow(_replace, _editExisting);
            sidebar.Controls.Add(_existingRow, 0, 3);
            _statusTip.SetToolTip(_replace, "勾选不会清理。新方案校核通过后，点击底部按钮并确认才替换已有机构。");
            _progress.Font = FormUiKit.BoldFont;
            _progress.AutoEllipsis = true;
            _bindingList.Columns.Add("项目");
            _bindingList.Columns.Add("状态");
            _bindingList.ShowItemToolTips = true;
            sidebar.Controls.Add(ActionRow(_progress, _next), 0, 4);
            sidebar.Controls.Add(_bindingList, 0, 5);

            // Keep the native picker outside the scrollable setup so every reserved row stays visible.
            var pickerLayout = _pickerLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, RowCount = 5, Margin = Padding.Empty
            };
            pickerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var height in new[] { 32, 0, 34, 0, 0 })
                pickerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            _title.Font = FormUiKit.BoldFont;
            _title.AutoEllipsis = _hint.AutoEllipsis = true;
            pickerLayout.Controls.Add(ActionRow(_title, _clear), 0, 0);
            pickerLayout.Controls.Add(_role, 0, RoleRow);
            pickerLayout.Controls.Add(_hint, 0, 2);
            _coordinateBox = FramePicker(_coordinate);
            pickerLayout.Controls.Add(_coordinateBox, 0, CoordinateRow);
            _geometry.AutoSize = false;
            _geometryBox = FramePicker(_geometry);
            pickerLayout.Controls.Add(_geometryBox, 0, GeometryRow);
            _readiness.Font = FormUiKit.BoldFont;
            _readiness.AutoEllipsis = _status.AutoEllipsis = true;
            right.Controls.Add(_readiness, 0, 2);
            right.Controls.Add(_status, 0, 3);
            _details.Margin = Padding.Empty;
            _create.Enabled = false;
            right.Controls.Add(ActionRow(_details, _create), 0, 4);
            right.Controls.Add(pickerLayout, 0, 1);
            // Only scroll the setup area when there is too little space for two checklist rows.
            void FitChecklist(object sender, EventArgs args)
            {
                var headerHeight = sidebar.RowStyles.Cast<RowStyle>().Take(5).Sum(row => row.Height);
                int minimum = (int)Math.Ceiling(headerHeight) + 3 * _bindingList.Font.Height + _bindingList.Margin.Vertical;
                sidebar.Height = Math.Max(checklistArea.ClientSize.Height, minimum);
            }
            checklistArea.Controls.Add(sidebar);
            checklistArea.ClientSizeChanged += FitChecklist;
            _existingRow.VisibleChanged += FitChecklist;
            Load += FitChecklist;
            right.Controls.Add(checklistArea, 0, 0);
            layout.Controls.Add(right, 1, 0);
            Controls.Add(layout);
        }

        private static Panel FramePicker(Control picker)
        {
            // Single-object and frame pickers already paint their own native focus border.
            var frame = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2),
                BorderStyle = picker is TxObjGridCtrl ? BorderStyle.FixedSingle : BorderStyle.None };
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
            foreach (var picker in new Control[] { _targetPicker, _coordinate, _geometry })
            {
                picker.Font = FormUiKit.BaseFont;
                picker.Margin = Padding.Empty;
                PickFocus.Wire(picker);
            }
            _role.Dock = DockStyle.Top;
            _next.Click += (sender, args) => HandlePick(() =>
            {
                if (!FlushGeometryRead()) return;
                var choice = NextBinding();
                if (choice != null) OpenBinding(choice, true);
            });
            _details.Click += (sender, args) => ShowDetails();
            _replace.CheckedChanged += (sender, args) =>
            {
                if (_busy || _syncing) return;
                RefreshModelingState();
                RefreshChecklist();
            };
            _editExisting.Click += (sender, args) => HandlePick(() =>
            {
                EnsureDocument();
                if (!FlushGeometryRead() || _target == null || !_target.IsOpenForKinematicsModeling) return;
                var current = new ExistingKinematics(_target);
                CheckEditRevision(current);
                var changes = current.Edit(this, DeviceLinked ? _draftChanges : _tableChanges);
                if (changes == null) return;
                _editRevision = current.Revision;
                if (DeviceLinked)
                {
                    _draftChanges = changes;
                    _web.CoreWebView2.PostWebMessageAsJson(Serialize(new { type = "jointDraft", changes }));
                }
                else
                {
                    var affected = new HashSet<string>(_tableChanges.OfType<JObject>().Concat(changes.OfType<JObject>())
                        .Where(c => c["low"] != null).Select(c => (string)c["id"]));
                    _tableChanges = changes;
                    var limits = _loadedDefinition.DriverLimits.Where(pair => affected.Contains(_loadedDefinition.Joints[pair.Key])).Select(pair =>
                    {
                        var id = _loadedDefinition.Joints[pair.Key];
                        var edit = changes.OfType<JObject>().FirstOrDefault(o => (string)o["id"] == id);
                        return new { driver = pair.Key, original = pair.Value, edit };
                    }).ToArray();
                    _web.CoreWebView2.PostWebMessageAsJson(Serialize(new { type = "driverDraft", limits }));
                }
                _replace.Checked = false;
                DisplayPicker();
                PublishScene();
                Report($"已暂存 {changes.Count} 个关节修改。点击「创建并注入公式」统一应用。");
            });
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
            _enableModeling.Click += (sender, args) => HandlePick(() =>
            {
                if (_target?.IsOpenForKinematicsModeling != true) EnableModeling();
                else if (FlushGeometryRead())
                {
                    LoadDeviceSketch();
                }
            });
            _coordinate.ValidFrameSet += (sender, args) => HandlePick(() => StoreCoordinate(null, _coordinate.GetLocation()));
            _coordinate.InvalidFrameSet += (sender, args) => HandlePick(() => StoreCoordinate(null, null));
            _coordinate.Picked += (sender, args) => HandlePick(() =>
            {
                if (args is TxFrameEditBoxCtrl_PickedEventArgs picked && picked.Location != null)
                {
                    var source = picked.Object is TxPoint || picked.Object is TxFrame ? picked.Object as ITxLocatableObject : null;
                    var location = source?.AbsoluteLocation ?? picked.Location;
                    var hasNormal = picked.Object is TxFrame || (picked.Object != null && !(picked.Object is TxPoint) &&
                        new Vec3(location[0, 2], location[1, 2], location[2, 2]).Length > 0.5);
                    StoreCoordinate(source, new TxTransformation(location), hasNormal, picked.Object);
                }
            });
            _geometry.Picked += (sender, args) => QueueGeometryRead(args.Obj as ITxObject);
            _geometry.ObjectInserted += (sender, args) => QueueGeometryRead(args.Obj as ITxObject);
            _geometry.DataChanged += (sender, args) => QueueGeometryRead();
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
                    .Replace("/* LINKAGE_DEVICE */", Resource("DeviceSketch.js"))
                    .Replace("/* LINKAGE_WORKBENCH */", Resource("Workbench.js"));
                _loadingDocument = true;
                core.NavigateToString(PluginUiPolicy.PrepareWebDocument(html));
            }
            catch (Exception ex)
            {
                if (!IsDisposed) _loading.Text = "无法加载连杆预览 · " + ex.Message;
            }
        }

        private void LoadDeviceSketch()
        {
            EnsureDocument();
            if (!_ready || _pendingSketchImport != null || _target == null) return;
            if (LinkageDefinition.HasSketch(_target)) { LoadDefinition(); return; }
            var snapshot = ExistingKinematics.CaptureSketch(_target);
            _pendingDevice = true;
            _pendingSketchImport = _target.Name ?? "设备";
            try
            {
                _web.CoreWebView2.PostWebMessageAsJson(Serialize(new { type = "deviceSketch", snapshot }));
                _targetPicker.Enabled = _create.Enabled = false;
            }
            catch { _pendingSketchImport = null; _pendingDevice = false; throw; }
        }

        private void RestoreDeviceBindings(JArray bindings)
        {
            var joints = _target.Joints.Cast<TxJoint>().ToDictionary(j => j.Id);
            var children = new HashSet<string>(joints.Values.Select(j=>j.ChildLink?.Id));
            var roots = _target.Links.Cast<TxKinematicLink>().Where(l=>!children.Contains(l.Id)).ToList();
            if (roots.Count == 1)
            {
                _bindingLinks["base"] = roots[0].Id;
                _bodies["base"] = LinkageBuilder.Geometry(roots[0]);
            }
            foreach (var row in bindings.OfType<JObject>())
            {
                if (!joints.TryGetValue((string)row["joint"], out var joint)) continue;
                string key = "body:" + (string)row["member"];
                if (joint.ChildLink != null && BindingKey.IsMatch(key))
                {
                    _bindingLinks[key] = joint.ChildLink.Id;
                    _bodies[key] = LinkageBuilder.Geometry(joint.ChildLink);
                }
                string point = "point:" + (string)row["node"];
                if (!BindingKey.IsMatch(point) || (bool?)row["axis"] != true) continue;
                _pointJoints[point] = joint.Id;
                var p = joint.Axis.FromPoint;
                var frame = new TxTransformation();
                frame[0, 3] = p.X;
                frame[1, 3] = p.Y;
                frame[2, 3] = p.Z;
                _points[point] = new CoordinateBinding(null, frame, false, null);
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
                if (_resolvingOverlap && (string)message["type"] == "selection") return;
                switch ((string)message["type"])
                {
                    case "ready":
                        _ready = true;
                        ApplyButtonTheme();
                        _loading.Visible = false;
                        DisplayPicker();
                        PublishScene();
                        break;
                    case "selection":
                        ReadSelection(message);
                        break;
                    case "selectBase":
                        var baseChoice = _checklist.FirstOrDefault(item => item.Key == "base");
                        if (baseChoice != null) OpenBinding(baseChoice, false);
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
                        FinishSketchImport((string)message["error"], message["bindings"] as JArray);
                        break;
                    case "loadDevice":
                        if ((string)message["id"] == _target?.Id && _target?.IsOpenForKinematicsModeling == true &&
                            _target.Joints.Count > 0 && !_busy && FlushGeometryRead()) LoadDeviceSketch();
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

        private void FinishSketchImport(string error, JArray bindings)
        {
            if (_pendingSketchImport == null) return;
            string name = _pendingSketchImport;
            bool source = _pendingDevice;
            _pendingDevice = false;
            _pendingSketchImport = null;
            var saved = _pendingDefinition;
            _pendingDefinition = null;
            _targetPicker.Enabled = true;
            if (!string.IsNullOrEmpty(error))
            {
                RefreshModelingState();
                Report("无法导入草图 · " + error);
                return;
            }
            ClearBindings();
            _replace.Checked = false;
            _checklist.Clear();
            _setupReady = false;
            if (saved != null)
            {
                EnsureDocument();
                if (saved.Device != _target?.Id) throw new InvalidOperationException("目标已改变，请重新载入定义。");
                var restored = saved.ResolveBodies(_target);
                foreach (var entry in saved.WorldFrames(_target))
                {
                    _points[entry.Key] = new CoordinateBinding(null, entry.Value, saved.Frames[entry.Key][12] > 0, null);
                }
                foreach (var entry in restored) _bodies.Add(entry.Key, entry.Value);
                _loadedDefinition = saved;
            }
            if (bindings != null && source)
            {
                RestoreDeviceBindings(bindings);
                _deviceLoaded = true;
            }
            if (saved != null || _deviceLoaded) _editRevision = new ExistingKinematics(_target).Revision;
            SetSelection("", "PS 对象绑定");
            PublishScene();
            Report(bindings != null ? "已载入设备关节与几何，可在草图编辑并切换到 PS 姿态试动。" :
                saved != null ? "已恢复零位及几何，可修改关节和绑定。" :
                "已导入草图 · " + name + "。请在当前工程重新拾取坐标与几何。");
        }

        private void LoadDefinition()
        {
            EnsureDocument();
            if (!_ready || _pendingSketchImport != null) return;
            var saved = LinkageDefinition.Read(_target);
            saved.ReadDriverLimits(_target);
            saved.ResolveBodies(_target);
            saved.WorldFrames(_target);
            _pendingDefinition = saved;
            _pendingSketchImport = _target.Name ?? "设备";
            try
            {
                _web.CoreWebView2.PostWebMessageAsJson(Serialize(new
                {
                    // PS may load a Json.NET version without JToken.ToString(Formatting).
                    type = "importSketch", restore = true, text = JsonConvert.SerializeObject(saved.Model)
                }));
                _targetPicker.Enabled = _create.Enabled = false;
            }
            catch { _pendingDefinition = null; _pendingSketchImport = null; throw; }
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
                if (role == "cylinder" && (string)message["part"] == "caxis")
                {
                    var axis = _checklist.FirstOrDefault(choice => choice.Key == "caxis:" + id);
                    if (axis != null) OpenBinding(axis, false);
                    return;
                }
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
                    bool coordinate = key.StartsWith("point:", StringComparison.Ordinal) || key.StartsWith("axis:", StringComparison.Ordinal)
                        || key.StartsWith("caxis:", StringComparison.Ordinal);
                    choices.Add(new Choice(key, caption, coordinate, (bool?)task["required"] == true,
                        (string)task["tone"], ParseBindingTint((string)task["color"]), (double?)task["offset"]));
                }
            _checklist = choices;
            bool current = (long?)message["revision"] == _sceneRevision;
            if (current) _draftChanges = message["changes"] as JArray;
            _setupReady = current && (bool?)message["ready"] == true;
            _setupProblem = current ? (string)message["problem"] ?? "" : "";
            _estimatedLimits = current && message["estimates"] is JArray estimates
                ? string.Join("、", estimates.Values<string>()) : "";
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

        private Choice NextBinding()
        {
            int start = _checklist.FindIndex(c => c.Key == _active?.Key) + 1;
            var ordered = _checklist.Skip(start).Concat(_checklist.Take(start)).ToList();
            return ordered.FirstOrDefault(c => c.Required && BindingCount(c) == 0)
                ?? ordered.FirstOrDefault(c => c.Key != "base" && BindingCount(c) == 0)
                ?? ordered.FirstOrDefault();
        }

        private void RefreshChecklist()
        {
            var missing = new List<string>();
            int required = _checklist.Count(c => c.Required);
            int top = _bindingList.IsHandleCreated && _bindingList.Items.Count > 0 ? _bindingList.TopItem?.Index ?? 0 : 0;
            _bindingList.BeginUpdate();
            try
            {
                _bindingList.Items.Clear();
                foreach (var choice in _checklist)
                {
                    int count = BindingCount(choice);
                    if (count == 0 && choice.Required) missing.Add(choice.Caption);
                    string state = count == 0 ? (choice.Key == "base" ? "自动归入" : choice.Required ? "待拾取" : "可选") :
                        choice.Coordinate ? "已拾取" : "已绑 " + count + " 件";
                    var item = new ListViewItem(new[] { choice.Caption, state }) { Tag = choice };
                    item.ToolTipText = choice.Caption + " · " + state;
                    item.UseItemStyleForSubItems = false;
                    item.SubItems[1].ForeColor = count > 0 ? Color.FromArgb(16, 104, 85)
                        : choice.Required ? Color.FromArgb(159, 78, 11) : SystemColors.GrayText;
                    if (!choice.Coordinate)
                    {
                        var ink = choice.Tint ?? BindingInk(choice.Tone);
                        item.ForeColor = ink.GetBrightness() > 0.62f ? SystemColors.WindowText : ink;
                        var color = choice.Tint ?? BindingColor(choice.Tone).Color;
                        item.SubItems[1].BackColor = Color.FromArgb((color.R + 510) / 3, (color.G + 510) / 3, (color.B + 510) / 3);
                        if (_bodies.TryGetValue(choice.Key, out var group))
                            foreach (var body in group.Where(b => b.IsValid()).Take(6))
                                item.ToolTipText += Environment.NewLine + body.Name + " · " + body.Id;
                    }
                    else if (count > 0 && choice.Offset.HasValue && choice.Key.StartsWith("caxis:", StringComparison.Ordinal))
                    {
                        item.SubItems[1].Text = $"侧铰 {choice.Offset.Value:0.###} mm";
                        item.ToolTipText = $"{choice.Caption} · 已拾取，实测侧铰偏置 {choice.Offset.Value:0.###} mm";
                    }
                    else if (count > 0 && choice.Offset.HasValue)
                    {
                        item.SubItems[1].Text = $"偏移 {choice.Offset.Value:0.###} mm";
                        item.ToolTipText = $"{choice.Caption} · 已拾取，距运动平面 {choice.Offset.Value:0.###} mm（有向）";
                    }
                    _bindingList.Items.Add(item);
                    if (_active?.Key == choice.Key) item.Selected = true;
                }
            }
            finally { _bindingList.EndUpdate(); }
            ResizeBindingColumns();
            if (_bindingList.IsHandleCreated && _bindingList.Items.Count > 0)
            {
                _bindingList.TopItem = _bindingList.Items[Math.Min(top, _bindingList.Items.Count - 1)];
                if (_lastRevealedKey != _active?.Key)
                {
                    int index = _checklist.FindIndex(c => c.Key == _active?.Key);
                    if (index >= 0) _bindingList.EnsureVisible(index);
                    _lastRevealedKey = _active?.Key;
                }
            }
            _progress.Text = required == 0 ? "2   绑定清单" : $"2   绑定清单 · 必选 {required - missing.Count}/{required}";
            _next.Enabled = _checklist.Count > 0 && _coordinate.Enabled && !_busy;
            _statusTip.SetToolTip(_next, "优先跳到下一项未完成的必选绑定，再定位可选项。");
            _readiness.Text = _target == null ? "请选择目标设备" :
                _replace.Checked && DeviceLinked ? "重建前请绘制或导入新方案" : missing.Count > 0 ?
                "待拾取 " + missing.Count + " 项 · " + missing[0] :
                _setupReady ? (_replace.Checked && _create.Enabled ? "方案已校核，确认后替换已有机构" :
                    _create.Enabled ? (DeviceLinked || _loadedDefinition != null ? "校核通过，可原位更新关节和几何" : "设置已齐全，可以创建") :
                    "请载入设备草图，或勾选「清理后重建」") :
                string.IsNullOrEmpty(_setupProblem) ? "等待校核" : _setupProblem;
            _readiness.ForeColor = _create.Enabled ? Color.FromArgb(16, 104, 85) : SystemColors.ControlText;
            if (!_replace.Checked && _estimatedLimits.Length > 0 && missing.Count == 0 && _setupReady && _create.Enabled)
                _readiness.Text = "请核对预估限位 · " + _estimatedLimits;
            _statusTip.SetToolTip(_readiness, missing.Count > 0 ? string.Join("、", missing) : _readiness.Text);
        }

        private void ResizeBindingColumns()
        {
            if (_bindingList.Columns.Count < 2) return;
            int stateWidth = (int)Math.Ceiling(108 * (_scaled ? FormUiKit.GetLayoutScale(this) : 1f));
            _bindingList.Columns[0].Width = Math.Max(20, _bindingList.ClientSize.Width - stateWidth - SystemInformation.VerticalScrollBarWidth);
            _bindingList.Columns[1].Width = stateWidth;
        }

        private void SetSelection(string selectionKey, string title, params Choice[] choices)
        {
            _title.Text = title;
            _statusTip.SetToolTip(_title, title);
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
            if (_geometryReadPending)
            {
                bool committed = false;
                HandlePick(() => committed = FlushGeometryRead());
                if (!committed) return;
            }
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
                _pickerLayout.RowStyles[GeometryRow].Height = bodies ? gridHeight + 6 : 0;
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
                _hint.Text = !enabled ? "请在当前工程选取设备，并启用运动学建模。"
                    : _selectionKey == "multiple" ? "单击一个节点或杆件即可绑定 PS 对象。"
                    : _active == null ? "从绑定清单选择项目，或点「下一项」开始拾取。"
                    : _active.Key.StartsWith("caxis:", StringComparison.Ordinal) ? "在当前工程拾取伸缩轴线上区别于杆端的点 C。清除坐标可恢复手动偏置。"
                    : frame ? "在当前工程拾取铰点。投影基准铰点可用 Frame 的 Z 轴或面法向。"
                    : _active.Key == "base" ? "可留空。创建时，设备内未分配的几何自动归入 base_link。"
                    : "在当前工程拾取目标设备内的实体、零件或已有 Link。选 Link 可复用其几何。";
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
            bool changed = !Equals(target, _target);
            if (changed) ClearBindings();
            _target = target;
            if (changed)
            {
                _hasSketch = null;
                _replace.Checked = false;
            }
            Report(_target == null ? "请在当前 PS 工程选取可建模设备。" :
                "目标设备 · " + _target.Name + "。启用建模后，逐个绑定节点与杆件。");
            DisplayPicker();
            PublishScene();
        }

        private void ClearBindings()
        {
            _geometryReadPending = false;
            _pendingGeometryIds.Clear();
            ClearHighlights();
            _points.Clear();
            _bodies.Clear();
            _deviceLoaded = false;
            _bindingLinks.Clear();
            _pointJoints.Clear();
            _editRevision = null;
            _tableChanges = new JArray();
            _draftChanges = null;
            _loadedDefinition = null;
        }

        private bool RefreshModelingState()
        {
            bool editable = false;
            bool canEnable = false;
            bool empty = false;
            bool existing = false;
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
                    existing = !empty;
                    if (empty) _hasSketch = null;
                    else if (!_hasSketch.HasValue) _hasSketch = LinkageDefinition.HasSketch(_target);
                    status = empty ? "已开启运动学建模" : _replace.Checked ? "重建模式 · 旧机构尚未清理" :
                        _loadedDefinition != null || DeviceLinked ? "已载入 · 原位修改" : $"已有 {_target.Links.Count} 个 Link · {_target.Joints.Count} 个关节";
                }
            }
            catch (Exception ex) { status = ex.Message; }
            _modelingStatus.Text = status;
            _statusTip.SetToolTip(_modelingStatus, status);
            var sidebar = (TableLayoutPanel)_existingRow.Parent;
            sidebar.RowStyles[3].Height = existing ? 32 * (_scaled ? FormUiKit.GetLayoutScale(this) : 1f) : 0;
            _existingRow.Visible = existing;
            _replace.Enabled = existing && editable && _pendingSketchImport == null;
            _editExisting.Enabled = existing && editable && _pendingSketchImport == null &&
                !_replace.Checked && (_loadedDefinition != null || DeviceLinked);
            _statusTip.SetToolTip(_editExisting, _editExisting.Enabled ? "编辑关节参数，返回后与几何绑定一起提交。" : "请先载入设备草图。");
            _enableModeling.Text = !existing ? "启用建模" : "载入草图";
            _statusTip.SetToolTip(_enableModeling, !existing ? "启用运动学建模" : _hasSketch == true
                ? "恢复本插件保存的草图和绑定。" : "读取设备当前关节、轴线、公式和几何，载入草图编辑器。");
            _enableModeling.Enabled = (canEnable || existing) && !_busy && _pendingSketchImport == null;
            _create.Enabled = _ready && editable && _pendingSketchImport == null && _setupReady &&
                (empty && _draftChanges == null || existing && (DeviceLinked && !_replace.Checked ||
                    _draftChanges == null && (_loadedDefinition != null || _replace.Checked)));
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
                Report("已启用建模。请拾取零位铰点，运动平面由铰点自动确定。");
            }
            finally
            {
                DisplayPicker();
                PublishScene();
            }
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
            if (!FlushGeometryRead()) return;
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
            if (a.HasNormal) model.PlaneNormal = Column(a.Read(), 2);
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

        private void QueueGeometryRead(ITxObject picked = null)
        {
            if (_syncing || _busy || _active == null || _active.Coordinate || !IsHandleCreated) return;
            if (picked != null && picked.IsValid()) _pendingGeometryIds.Add(picked.Id);
            if (_geometryReadPending) return;
            // Read the final rows after PS has finished the entire pick, including multi-selection.
            _geometryReadPending = true;
            BeginInvoke((Action)(() => HandlePick(() => FlushGeometryRead())));
        }

        private bool FlushGeometryRead()
        {
            if (!_geometryReadPending) return true;
            _geometryReadPending = false;
            var pickedIds = new HashSet<string>(_pendingGeometryIds);
            _pendingGeometryIds.Clear();
            if (_syncing || _busy || _active == null || _active.Coordinate || _target == null) return false;
            if (!SameDocument()) { Report("工程已切换，请重新打开连杆运动学。"); return false; }
            var bodies = new List<ITxObject>();
            var invalid = new List<int>();
            var rejected = new List<string>();
            var group = _active;
            var conflicts = new List<(int Row, ITxObject Pick, Choice Owner, ITxObject Bound)>();
            var others = _checklist.Where(choice => !choice.Coordinate && choice.Key != group.Key &&
                _bodies.ContainsKey(choice.Key)).ToList();
            var existingIds = _bodies.TryGetValue(_active.Key, out var previous)
                ? new HashSet<string>(previous.Where(body => body.IsValid()).Select(body => body.Id)) : new HashSet<string>();
            bool expanded = false;
            IEnumerable<ITxObject> Expand(ITxObject item)
            {
                if (!(item is TxKinematicLink link) || !link.IsValid() ||
                    !_target.Links.Cast<TxKinematicLink>().Any(l => l.Id == link.Id))
                {
                    yield return item;
                    yield break;
                }
                expanded = true;
                var contents = RprrBuilder.ReadLinkBodies(link).Where(o => o is ITxGeometry || o is ITxComponent)
                    .Where(o => !(o is TxKinematicLink) && !(o is ITxDevice)).ToList();
                if (contents.Count == 0) rejected.Add(link.Name + " 没有可复用的几何。");
                foreach (var child in contents) yield return child;
            }
            var rows = Enumerable.Range(0, _geometry.Count)
                .SelectMany(row => Expand(_geometry.GetObject(row) as ITxObject).Select(body => (Row: row, Body: body)))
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
                    bodies.Add(obj);
                    // A picked assembly can cover multiple parts in several different links.
                    foreach (var owner in others)
                        foreach (var bound in _bodies[owner.Key])
                            if (bound.IsValid() && LinkageBuilder.OverlapsBody(obj, bound))
                                conflicts.Add((entry.Row, obj, owner, bound));
                    continue;
                }
                invalid.Add(entry.Row);
            }
            int moved = 0;
            _syncing = true;
            try
            {
                if (conflicts.Count > 0)
                {
                    var crossed = new HashSet<string>(conflicts.Select(c => c.Pick.Id));
                    var owners = conflicts.GroupBy(c => c.Owner.Key).ToList();
                    var summary = string.Join("、", owners.Select(g => $"「{g.First().Owner.Caption}」{g.Select(c => c.Bound.Id).Distinct().Count()} 件"));
                    var examples = conflicts.Take(6).Select(c => $"{c.Pick.Name} [{c.Pick.Id}] " +
                        (c.Pick.Id == c.Bound.Id ? "重复" : $"与 {c.Bound.Name} [{c.Bound.Id}] 父子重叠") +
                        $" · {c.Owner.Caption}");
                    var message = $"「{group.Caption}」中 {crossed.Count} 件与 {summary} 交叉。\n\n" +
                        string.Join("\n", examples) + (conflicts.Count > 6 ? "\n…" : "") +
                        (conflicts.Any(c => c.Pick.Id != c.Bound.Id) ? "\n\n父子重叠时将移除原组中整条冲突绑定，不会拆分零件。" : "") +
                        $"\n\n是　归入「{group.Caption}」，从原组移除冲突绑定" +
                        "\n否　保留原组，本组仅接收不冲突的几何\n取消　撤销本次拾取，返回当前组";
                    DialogResult answer;
                    _resolvingOverlap = true;
                    try
                    {
                        answer = MessageBox.Show(this, message, "几何交叉归组", MessageBoxButtons.YesNoCancel,
                            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                    }
                    finally { _resolvingOverlap = false; }
                    EnsureDocument();
                    if (answer == DialogResult.Cancel)
                    {
                        var original = new TxObjectList();
                        if (previous != null)
                            foreach (var body in previous.Where(b => b.IsValid())) original.Add(body);
                        _geometry.Objects = original;
                        Report("已取消本次拾取，原有绑定保持不变。");
                        PublishScene();
                        BeginInvoke((Action)(() => HandlePick(() => OpenBinding(group, true))));
                        return false;
                    }
                    if (answer == DialogResult.No)
                    {
                        invalid.AddRange(conflicts.Select(c => c.Row).Distinct());
                        bodies.RemoveAll(body => crossed.Contains(body.Id));
                        rejected.Add("交叉几何保留在原组。");
                    }
                    else moved = crossed.Count;
                }
                if (expanded)
                {
                    var accepted = new TxObjectList();
                    foreach (var body in bodies) accepted.Add(body);
                    _geometry.Objects = accepted;
                }
                else foreach (var row in invalid.OrderByDescending(value => value)) _geometry.DeleteRow(row);
                if (moved > 0)
                    foreach (var owner in conflicts.GroupBy(c => c.Owner.Key))
                    {
                        var ids = new HashSet<string>(owner.Select(c => c.Bound.Id));
                        _bodies[owner.Key].RemoveAll(body => body.IsValid() && ids.Contains(body.Id));
                    }
            }
            finally { _syncing = false; }
            _bodies[group.Key] = bodies;
            pickedIds.IntersectWith(bodies.Select(body => body.Id));
            foreach (var body in bodies)
                if (!existingIds.Contains(body.Id)) pickedIds.Add(body.Id);
            RemovePickEmphasis(pickedIds);
            string previewProblem = RefreshHighlights(pickedIds);
            Report("已绑定 " + bodies.Count + " 件。" + (moved > 0 ? $" 已将 {moved} 件归入「{group.Caption}」。" : "") + (rejected.Count == 0 ? "" :
                " 已过滤 " + invalid.Count + " 项。 " + string.Join(" ", rejected.Distinct())) +
                previewProblem);
            PublishScene();
            return true;
        }

        private void RemovePickEmphasis(HashSet<string> pickedIds)
        {
            if (pickedIds.Count == 0) return;
            // PS selection emphasis masks the geometry color. Leave the grid and unrelated selections intact.
            _syncing = true;
            try
            {
                var selection = TxApplication.ActiveSelection;
                var remove = new TxObjectList();
                foreach (ITxObject item in selection.GetItems())
                    if (item != null && item.IsValid() && pickedIds.Contains(item.Id)) remove.Add(item);
                if (remove.Count > 0) selection.RemoveItems(remove);
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("[Linkage] " + ex.Message); }
            finally { _syncing = false; }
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

        private string RefreshHighlights(HashSet<string> pickedIds = null)
        {
            if (_busy) return "";
            if (!SameDocument()) { ClearHighlights(); return ""; }
            var desired = new Dictionary<string, (ITxObject Body, TxColor Color)>();
            foreach (var choice in _checklist.Where(item => !item.Coordinate))
            {
                if (!_bodies.TryGetValue(choice.Key, out var bodies)) continue;
                var color = choice.Tint is Color tint ? new TxColor(tint.R, tint.G, tint.B) : BindingColor(choice.Tone);
                foreach (var body in bodies.Where(item => item.IsValid()))
                    desired[body.Id] = (body, color);
            }

            var errors = new List<string>();
            bool redraw = pickedIds != null;
            foreach (var id in _highlights.Keys.Where(id => !desired.ContainsKey(id)).ToList())
            {
                RestoreHighlight(id, errors);
                redraw = true;
            }
            foreach (var entry in desired)
            {
                var (body, color) = entry.Value;
                if (pickedIds == null && _highlights.TryGetValue(entry.Key, out var previous) &&
                    Equals(previous.Applied, color)) continue;
                try
                {
                    // Like the X-gun picker, set the selected object directly. A mesh can reject get_Color.
                    if (!(body is ITxDisplayableObject displayable))
                        throw new InvalidOperationException("对象不支持显示颜色");
                    displayable.Color = color;
                    _highlights[entry.Key] = (displayable, color);
                    redraw = true;
                }
                catch (Exception ex)
                {
                    errors.Add($"着色 {entry.Key} ({body.GetType().Name}) · {ex.GetType().Name} · {ex.Message}");
                }
            }
            if (redraw)
            {
                try { TxApplication.RefreshDisplay(); }
                catch (Exception ex) { errors.Add("刷新图形窗口 · " + ex.Message); }
            }
            string problem = errors.Count == 0 ? "" : $" PS 预览失败 {errors.Count} 项。{errors[0]}";
            if (pickedIds == null && problem.Length > 0) Report(problem);
            return problem;
        }

        private void RestoreHighlight(string id, List<string> errors)
        {
            var body = _highlights[id].Body;
            try
            {
                if (body.IsValid()) body.RestoreColor();
                _highlights.Remove(id);
            }
            catch (Exception ex) { errors.Add($"恢复原色 {id} · {ex.Message}"); }
        }

        private void ClearHighlights()
        {
            if (_highlights.Count == 0) return;
            var errors = new List<string>();
            foreach (var id in _highlights.Keys.ToList()) RestoreHighlight(id, errors);
            if (errors.Count > 0) Report(errors[0]);
            _highlights.Clear();
            PsSdkHelper.RefreshView();
        }

        private Scene CaptureScene()
        {
            EnsureDocument();
            var frames = new Dictionary<string, Frame>();
            foreach (var entry in _points)
            {
                var location = entry.Value.Read();
                if (location == null && entry.Key.StartsWith("caxis:", StringComparison.Ordinal) &&
                    _checklist.Any(choice => choice.Key == entry.Key))
                    throw new InvalidOperationException("轴向参考点 C 已失效，请重新拾取或清除坐标。");
                if (location != null) frames.Add(entry.Key, new Frame(location, entry.Value.HasNormal));
            }
            return new Scene
            {
                Frames = frames,
                Bodies = _bodies.ToDictionary(pair => pair.Key, pair => pair.Value.Count(body => body.IsValid())),
                Target = _target != null,
                Revision = _sceneRevision
            };
        }


        private void PublishScene()
        {
            if (!_ready || _web.CoreWebView2 == null) return;
            _sceneRevision++;
            _setupReady = _create.Enabled = false;
            _setupProblem = "";
            _estimatedLimits = "";
            try
            {
                RefreshChecklist();
                _web.CoreWebView2.PostWebMessageAsJson(Serialize(new { type = "scene", scene = CaptureScene(),
                    device = _target?.IsOpenForKinematicsModeling == true && _target.Joints.Count > 0 ? _target.Id : null }));
            }
            catch (Exception ex) { Report(ex.Message); }
        }

        private void CheckEditRevision(ExistingKinematics current)
        {
            if (_editRevision != null && _editRevision != current.Revision)
                throw new InvalidOperationException("设备关节、姿态或几何归属已在外部改变，请重新载入草图。");
        }

        private string ApplyDeviceChanges(JArray changes)
        {
            if (!DeviceLinked || _replace.Checked) throw new InvalidOperationException("请重新载入当前设备草图。");
            var current = new ExistingKinematics(_target);
            CheckEditRevision(current);
            var edits = current.PrepareChanges(changes);
            var joints = _target.Joints.Cast<TxJoint>().ToDictionary(j=>j.Id);
            var axes = new List<Action>();
            foreach (var pair in _pointJoints)
            {
                var joint = joints[pair.Value];
                var frame = _points[pair.Key].Read();
                var from = joint.Axis.FromPoint;
                var to = joint.Axis.ToPoint;
                var p = new TxVector(frame[0,3],frame[1,3],frame[2,3]);
                bool Same(TxVector a, TxVector b) => Math.Abs(a.X-b.X)<1e-6 && Math.Abs(a.Y-b.Y)<1e-6 && Math.Abs(a.Z-b.Z)<1e-6;
                if (Same(from,p)) continue;
                var q = new TxVector(p.X+to.X-from.X,p.Y+to.Y-from.Y,p.Z+to.Z-from.Z);
                axes.Add(() => {
                    joint.Axis = new TxJointAxis(p,q);
                    if (!Same(joint.Axis.FromPoint,p) || !Same(joint.Axis.ToPoint,q))
                        throw new InvalidOperationException(joint.Name + " 轴线回读不一致。");
                });
            }
            var desired = new Dictionary<string,List<ITxObject>>();
            foreach (var entry in _bindingLinks)
            {
                if (!desired.TryGetValue(entry.Value, out var items))
                    desired[entry.Value] = items = new List<ITxObject>();
                if (_bodies.TryGetValue(entry.Key, out var bodies)) items.AddRange(bodies);
            }
            if (_bodies.Any(p => p.Value.Count > 0 && !_bindingLinks.ContainsKey(p.Key)))
                throw new InvalidOperationException("绑定项没有对应的原 Link，请检查机架和杆件。");
            _bindingLinks.TryGetValue("base", out string root);
            var moves = LinkageBuilder.PrepareGeometry(_target, desired, root);
            if (edits.Count + moves.Count + axes.Count == 0) return "关节和几何绑定没有变化。";
            try
            {
                using (var undo = SceneUndoScope.Begin(_document, "应用连杆运动学修改"))
                    foreach (var action in axes.Concat(moves).Concat(edits)) { undo.EnsureDocument(); action(); }
            }
            catch (Exception ex) { throw new InvalidOperationException(ex.Message + " 如有部分修改，请在 PS 按 Ctrl+Z 撤销。", ex); }
            return $"已更新 {edits.Count} 组关节参数、{axes.Count} 条轴线，重新绑定 {Math.Max(0,moves.Count-1)} 件几何。";
        }

        private async System.Threading.Tasks.Task CreateMechanism()
        {
            if (_geometryReadPending)
            {
                bool flushed = false;
                HandlePick(() => flushed = FlushGeometryRead());
                if (!flushed) return;
            }
            if (_busy || !_ready || !RefreshModelingState() || !_create.Enabled) return;
            ClearHighlights();
            _busy = true;
            _create.Enabled = _targetPicker.Enabled = _web.Enabled = false;
            PickFocus.SetSuspended(_targetPicker, true);
            DisplayPicker();
            try
            {
                EnsureDocument();
                if (!_target.IsValid()) throw new InvalidOperationException("目标设备已失效，请重新选取。");
                var replacement = _replace.Checked && (_target.Links.Count > 0 || _target.Joints.Count > 0)
                    ? new ExistingKinematics(_target) : null;
                bool updating = replacement == null && (_loadedDefinition != null || DeviceLinked) && _target.Links.Count > 0;
                if (!updating && replacement == null) LinkageBuilder.RequireEmpty(_target);
                Report("正在根据当前 PS 零位坐标校核连杆、关节及公式…");
                string scene = Serialize(CaptureScene());
                var response = JObject.Parse(await _web.ExecuteScriptAsync("window.compileLinkageForPs(" + scene + ")"));
                if (IsDisposed) return;
                if (response["error"] != null) throw new InvalidOperationException((string)response["error"]);
                if (scene != Serialize(CaptureScene())) throw new InvalidOperationException("PS 拾取数据在计算时发生变化，请重新创建。");
                if (response["changes"] is JArray changes)
                {
                    Report(ApplyDeviceChanges(changes));
                    PsSdkHelper.RefreshView();
                    LoadDeviceSketch();
                    return;
                }
                if (DeviceLinked) throw new InvalidOperationException("画布结构已变化，请重新校核。");
                var plan = response["plan"]?.ToObject<LinkagePlan>();
                var model = (JObject)response["model"];
                var definition = CaptureDefinition(model);
                if (replacement != null)
                {
                    if (!replacement.ConfirmReplacement(this, plan)) { Report("已取消重建，原机构保持不变。"); return; }
                    EnsureDocument();
                    if (scene != Serialize(CaptureScene())) throw new InvalidOperationException("拾取数据已变化，请重新校核。");
                }
                if (updating)
                {
                    var current = new ExistingKinematics(_target);
                    CheckEditRevision(current);
                    foreach (var spec in plan.Joints.Where(s => s.Limits != null))
                    {
                        if (!_loadedDefinition.Joints.TryGetValue(spec.Name, out var id)) continue;
                        var edit = _tableChanges.OfType<JObject>().FirstOrDefault(o => (string)o["id"] == id && o["low"] != null);
                        if (edit == null) continue;
                        double factor = spec.Type == "R" ? 180 / Math.PI : 1;
                        edit["low"] = spec.Limits[0] * factor;
                        edit["high"] = spec.Limits[1] * factor;
                    }
                    var editedLimits = new HashSet<string>(_tableChanges.OfType<JObject>()
                        .Where(o => o["low"] != null).Select(o => (string)o["id"]));
                    Report(LinkageBuilder.UpdateExisting(_document, _target, plan, _bodies, _loadedDefinition, definition,
                        current.PrepareChanges(_tableChanges), editedLimits));
                }
                else Report(LinkageBuilder.Create(_document, _target, plan, _bodies, (bool?)model["createPoses"] == true, definition, replacement));
                PsSdkHelper.RefreshView();
                if (LinkageDefinition.HasSketch(_target)) LoadDefinition();
                else { _loadedDefinition = null; _tableChanges.Clear(); _editRevision = null; }
            }
            catch (Exception ex) { if (!IsDisposed) Report(ex.Message); }
            finally
            {
                _busy = false;
                if (!IsDisposed)
                {
                    _hasSketch = null;
                    _replace.Checked = false;
                    _targetPicker.Enabled = _pendingSketchImport == null;
                    _web.Enabled = true;
                    PickFocus.SetSuspended(_targetPicker, false);
                    DisplayPicker();
                    if (_target != null) RefreshHighlights();
                }
            }
        }

        private LinkageDefinition CaptureDefinition(JObject model)
        {
            var saved = new LinkageDefinition { Device = _target.Id, Model = model };
            var inverse = ((ITxLocatableObject)_target).AbsoluteLocation.Inverse;
            foreach (var choice in _checklist)
            {
                if (choice.Coordinate && _points.TryGetValue(choice.Key, out var point) && point.Read() is TxTransformation frame)
                    saved.AddFrame(choice.Key, inverse * frame, point.HasNormal);
                else if (!choice.Coordinate && _bodies.TryGetValue(choice.Key, out var bodies) && bodies.Count > 0)
                    saved.Bodies.Add(choice.Key, bodies.Select(body => body.Id).ToArray());
            }
            return saved;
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
            if (!string.IsNullOrWhiteSpace(message) && _messages.LastOrDefault() != message)
            {
                _messages.Enqueue(message);
                if (_messages.Count > 20) _messages.Dequeue();
            }
        }

        private void ShowDetails()
        {
            var lines = new List<string> { _readiness.Text };
            if (_estimatedLimits.Length > 0) lines.Add("预估限位 · " + _estimatedLimits);
            lines.AddRange(_checklist.Where(c => c.Required && BindingCount(c) == 0).Select(c => "待拾取 · " + c.Caption));
            lines.AddRange(new[] { "", "最近操作（最新在前）" });
            lines.AddRange(_messages.Reverse());
            using (var dialog = new Form { Text = "连杆运动学 · 校核与操作详情", StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(540, 340), Font = FormUiKit.BaseFont, ShowInTaskbar = false, MinimizeBox = false })
            {
                var close = Button("关闭");
                close.DialogResult = DialogResult.OK;
                close.Dock = DockStyle.Bottom;
                dialog.CancelButton = close;
                dialog.Controls.Add(new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
                    BackColor = SystemColors.Window, ScrollBars = ScrollBars.Vertical, Lines = lines.ToArray() });
                dialog.Controls.Add(close);
                dialog.ShowDialog(this);
            }
        }
        private static string Serialize(object value) => JsonConvert.SerializeObject(value,
            new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() });

        private static Label Label(string text = "") => new Label
        {
            Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty, Font = FormUiKit.BaseFont
        };
        private void ApplyButtonTheme()
        {
            var primary = FormUiKit.Theme.BtnPrimary;
            var secondary = FormUiKit.Theme.BtnSecondary;
            var danger = FormUiKit.Theme.BtnDanger;
            var hover = FormUiKit.Theme.BtnHover;
            var border = FormUiKit.Theme.BtnBorder;
            Color Ink(Color bg) => bg.GetBrightness() > .62f ? FormUiKit.Theme.BtnFore : Color.White;
            string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            Color Tint(Color background, Color ink, int percent) => Color.FromArgb(
                (background.R * (100 - percent) + ink.R * percent) / 100,
                (background.G * (100 - percent) + ink.G * percent) / 100,
                (background.B * (100 - percent) + ink.B * percent) / 100);
            var surface = FormUiKit.WinBg;
            // The neutral preset has white buttons. Use the PS title blue for its action hierarchy.
            var accent = primary.GetBrightness() > .9f ? Color.FromArgb(0, 100, 130) : primary;
            foreach (var button in new[] { _create, _next, _details, _toggle, _clear, _enableModeling, _editExisting })
            {
                if (!(button is FormUiKit.FlatColorButton flat)) continue;
                bool main = button == _create;
                bool step = button == _next || button == _enableModeling || button == _editExisting;
                var tone = button == _clear && danger.GetBrightness() < .8f ? danger : accent;
                flat.BgColor = main ? accent : step ? Tint(surface, tone, 9) : surface;
                flat.ForeColor = main ? Ink(accent) : surface.GetBrightness() < .45f ? Color.White : tone;
                flat.HoverColor = main ? Tint(accent, hover, 28) : Tint(surface, tone, 18);
                flat.BorderColor = Color.Empty;
            }
            if (!_ready || _web.IsDisposed || _web.CoreWebView2 == null) return;
            _web.CoreWebView2.PostWebMessageAsJson(Serialize(new
            {
                type = "buttonTheme",
                colors = new
                {
                    primary = Hex(primary), secondary = Hex(secondary), danger = Hex(danger),
                    primaryText = Hex(Ink(primary)), secondaryText = Hex(Ink(secondary)), dangerText = Hex(Ink(danger)),
                    hover = Hex(hover), hoverText = Hex(Ink(hover)), border = Hex(border),
                    accent = Hex(primary.GetBrightness() > .9f ? FormUiKit.Theme.TxAccent.Color : hover)
                }
            }));
        }

        private static Button Button(string text) => FormUiKit.MkFuncButton(text, FormUiKit.Theme.BtnSecondary);

        private sealed class Choice
        {
            internal readonly string Key, Caption, Tone;
            internal readonly bool Coordinate, Required;
            internal readonly Color? Tint;
            internal readonly double? Offset;
            internal Choice(string key, string caption, bool coordinate, bool required = false, string tone = null, Color? tint = null, double? offset = null)
            {
                Key = key;
                Caption = caption;
                Coordinate = coordinate;
                Required = required;
                Tone = tone;
                Tint = tint;
                Offset = offset;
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
