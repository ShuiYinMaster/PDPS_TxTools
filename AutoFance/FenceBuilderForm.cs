using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;
using TxTools.LineToSolid;
using Theme = TxTools.Common.FormUiKit.Theme;

namespace TxTools.FenceBuilder
{
    /// <summary>非模态围栏工作台。场景拾取和生成操作留在主窗体，参数通过独立对话框配置。</summary>
    public partial class FenceBuilderForm : PickAwareTxForm
    {
        private FencePreferences _preferences;
        private TxObjGridCtrl _baselineGrid;
        private Button _btnDxfClear, _btnGenerate, _btnUndoLast;
        private Label _baselineSummary;
        private string _dxfSummary = "DXF 未导入";
        private string _baselineStatus;
        private RichTextBox _logBox;
        private SceneCreationBatch _lastBatch;

        private List<BaseSegmentChain> _dxfChains = new List<BaseSegmentChain>();
        private string _dxfPath;
        private string _lastDxfDir;
        private bool _dxfDirty;
        private double _dxfMinX, _dxfMinY;

        private readonly Font _baseFont = FormUiKit.BaseFont;
        private readonly Font _boldFont = FormUiKit.BoldFont;
        private static readonly Size DesignSize = new Size(624, 548);
        private const int DrawingHeight = 338, BaselineHeight = 386;
        private bool _dpiApplied;

        public FenceBuilderForm()
        {
            SemiModal = false;
            FormUiKit.InitStandardForm(this, "围栏建模", DesignSize, new Size(604, DrawingHeight));
            BuildUI();
            DpiChanged += (s, e) =>
            {
                FitPickGrids(DeviceDpi / 96f);
                FitWorkspaceHeight();
            };
            try { _preferences = FencePreferences.Load(FencePreferences.SettingsPath); }
            catch (Exception ex)
            {
                _preferences = new FencePreferences();
                Log("[设置] WARN 读取失败，已使用默认参数：" + ex.Message);
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _dpiApplied, DesignSize, FitPickGrids);
            FitWorkspaceHeight();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            RefreshWorkspaceInput();
            WatchActiveSelection();
            _drawingEscape = PickFocus.ListenForHostEscape(this, () => HandleDrawingKey(Keys.Escape), NativeDraftKey);
            _drawingTimer.Start();
            FollowActiveFenceSelection(initial: true);
        }

        private void FitPickGrids(float scale)
        {
            // SDK 网格在最小窗口下也要保留一行表头和五行对象。
            int height = (int)Math.Ceiling(32 * scale + 5 * Math.Max(27 * scale, _baselineGrid.Font.Height + 10 * scale));
            _baselineGrid.MinimumSize = new Size(0, height);
            _fenceEditor.FitGrid();
        }

        private void FitWorkspaceHeight()
        {
            if (!_dpiApplied || _closingFence || !IsHandleCreated) return;
            int designHeight = !DrawingTabSelected ? BaselineHeight : _showEditWorkspace ? DesignSize.Height : DrawingHeight;
            Rectangle work = Screen.FromControl(this).WorkingArea;
            int height = Math.Min(work.Height, (int)Math.Ceiling(designHeight * FormUiKit.GetLayoutScale(this)));
            height = Math.Max(height, MinimumSize.Height);
            if (Height != height) Height = height;
            if (Bottom > work.Bottom) Top = Math.Max(work.Top, work.Bottom - Height);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closingFence)
            {
                _closingFence = true;
                SetObservedSelection(null);
                _drawingEscape?.Dispose();
                _drawingEscape = null;
                StopDrawing();
                _drawingTimer.Dispose();
                RemoveDrawingPreview();
                _logBox?.Dispose();
            }
            base.Dispose(disposing);
        }

        public override void OnInitTxForm()
        {
            if (_baselineGrid == null) return;
            try
            {
                _baselineGrid.ListenToPick = !DrawingTabSelected;
                _baselineGrid.EnableMultipleSelection = true;
                _baselineGrid.EnableRecurringObjects = false;
            }
            catch (Exception ex) { Log("[基线] ERR 初始化拾取：" + ex.Message); }
        }

        private void BuildUI()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                Padding = new Padding(6), BackColor = FormUiKit.CardBack
            };
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            var sourceTabs = new TabControl { Dock = DockStyle.Fill, Margin = Padding.Empty };
            _drawingPage = new TabPage("交互绘制") { BackColor = FormUiKit.CardBack };
            var baselinePage = new TabPage("基线选择") { BackColor = FormUiKit.CardBack };
            sourceTabs.TabPages.Add(_drawingPage);
            sourceTabs.TabPages.Add(baselinePage);
            root.Controls.Add(sourceTabs, 0, 0);
            BuildBaselinePage(baselinePage);

            var footer = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = new Padding(0, 6, 0, 0) };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _btnGenerate = NewFlatButton("生成围栏", 104, true);
            _btnGenerate.Click += OnGenerate;
            footer.Controls.Add(_btnGenerate, 0, 0);
            _btnUndoLast = NewFlatButton("清理上次生成", 106);
            _btnUndoLast.Click += OnUndoLast;
            footer.Controls.Add(_btnUndoLast, 1, 0);

            var settings = NewFlatButton("参数设置…", 90);
            settings.Click += (s, e) => ShowFenceSettings();
            footer.Controls.Add(settings, 3, 0);
            var log = NewFlatButton("日志…", 60);
            log.Click += (s, e) => ShowFenceLog();
            footer.Controls.Add(log, 4, 0);
            root.Controls.Add(footer, 0, 1);

            _logBox = new RichTextBox
            {
                Dock = DockStyle.Fill, BackColor = Theme.LogBg, ForeColor = Theme.LogText,
                ReadOnly = true, BorderStyle = BorderStyle.None
            };
            BuildDrawingPage(sourceTabs);
        }

        private void BuildBaselinePage(TabPage page)
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 2, RowCount = 2, Padding = new Padding(8, 7, 8, 5)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.Controls.Add(layout);
            PluginUiPolicy.AllowListScrolling(layout);

            _baselineGrid = new TxObjGridCtrl { Dock = DockStyle.Fill, MinimumSize = new Size(0, 167) };
            FormUiKit.GridPickFocus.Wire(_baselineGrid);
            layout.Controls.Add(_baselineGrid, 0, 0);

            var actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, Margin = new Padding(4, 2, 0, 0)
            };
            AddBaselineButton(actions, "从选择添加", OnAddFromSelection);
            AddBaselineButton(actions, "清空基线", OnClearList);
            AddBaselineButton(actions, "导入 DXF…", OnImportDxf);
            _btnDxfClear = AddBaselineButton(actions, "清除 DXF", OnClearDxf);
            _btnDxfClear.Enabled = false;
            layout.Controls.Add(actions, 1, 0);

            _baselineSummary = new Label
            {
                Text = _dxfSummary, Height = 32, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true, ForeColor = Theme.LogText, Margin = new Padding(2, 0, 0, 0)
            };
            layout.Controls.Add(_baselineSummary, 0, 1);
            layout.SetColumnSpan(_baselineSummary, 2);
        }

        private Button AddBaselineButton(FlowLayoutPanel actions, string text, EventHandler handler)
        {
            var button = NewFlatButton(text, 102);
            button.Margin = new Padding(0, 0, 0, 5);
            button.Click += handler;
            actions.Controls.Add(button);
            return button;
        }

        private void SetBaselineStatus(string message)
        {
            _baselineStatus = message;
            RefreshBaselineSummary();
        }

        private void RefreshBaselineSummary()
        {
            _baselineSummary.Text = string.IsNullOrEmpty(_baselineStatus)
                ? _dxfSummary : _baselineStatus + Environment.NewLine + _dxfSummary;
        }

        private void ShowFenceSettings()
        {
            bool resume = _drawingActive;
            _switchingWorkspaces = true;
            if (resume) StopDrawing();
            else RefreshWorkspaceInput();
            try
            {
                var preview = DrawingTabSelected ? (Action<FencePreferences>)(draft =>
                {
                    if (draft != null) UpdateDrawingPreview(draft);
                    else RemoveDrawingPreview();
                }) : BaselineSettingsPreview();
                FencePreferences initial = _preferences.Copy();
                if (DrawingTabSelected && _loadedDrawingParameters != null)
                {
                    FenceParameters loaded = _loadedDrawingParameters.Copy();
                    loaded.IgnoreSegmentZ = initial.Parameters.IgnoreSegmentZ;
                    loaded.ForceAxisAligned = initial.Parameters.ForceAxisAligned;
                    loaded.CreateUnderActiveModeling = initial.Parameters.CreateUnderActiveModeling;
                    initial.Parameters = loaded;
                }
                using (var dialog = new FenceSettingsForm(initial, preview))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    FencePreferences saved = dialog.SavedSettings;
                    if (_dxfPath != null && (saved.DxfLayers != _preferences.DxfLayers ||
                        saved.DxfIsolatedThreshold != _preferences.DxfIsolatedThreshold))
                        _dxfDirty = true;

                    _preferences = saved;
                    if (_drawingTarget == null)
                    {
                        _drawingZ = saved.DrawingGroundZ;
                        foreach (var path in _drawingPaths)
                            for (int i = 0; i < path.Nodes.Count; i++)
                            {
                                var node = path.Nodes[i];
                                path.Nodes[i] = new FencePathNode(node.Id, new TxVector(node.X, node.Y, _drawingZ));
                            }
                    }
                    if (DrawingTabSelected)
                    {
                        _loadedDrawingParameters = _drawingTarget == null ? null : saved.Parameters;
                        if (_originalDrawing != null)
                            _drawingParametersChanged = Newtonsoft.Json.JsonConvert.SerializeObject(DrawingParameters()) !=
                                Newtonsoft.Json.JsonConvert.SerializeObject(_originalDrawing.Parameters);
                        _drawingDirty = true;
                        UpdateDrawingControls("围栏参数已保存。");
                    }
                    else SetBaselineStatus("围栏参数已保存。");
                }
            }
            finally
            {
                _switchingWorkspaces = false;
                RefreshWorkspaceInput();
                if (resume && DrawingDocumentIsCurrent()) StartDrawing();
                if (DrawingTabSelected)
                {
                    _drawingDirty = true;
                    UpdateDrawingPreview();
                }
                else
                {
                    RemoveDrawingPreview();
                    TxApplication.ViewersManager.GraphicViewer?.Refresh();
                }
            }
        }

        private Action<FencePreferences> BaselineSettingsPreview()
        {
            var document = TxApplication.ActiveDocument;
            long generation = SceneUndoScope.DocumentGeneration;
            List<BaseSegmentChain> scene = null, dxf = null;
            double minX = 0, minY = 0, threshold = double.NaN;
            string layers = null;
            return draft =>
            {
                if (draft == null || document == null || !Equals(document, TxApplication.ActiveDocument) ||
                    generation != SceneUndoScope.DocumentGeneration)
                {
                    RemoveDrawingPreview();
                    return;
                }
                try
                {
                    scene = scene ?? ReadSceneChains(null);
                    if (_dxfPath != null && (dxf == null || threshold != draft.DxfIsolatedThreshold || layers != draft.DxfLayers))
                    {
                        threshold = draft.DxfIsolatedThreshold;
                        layers = draft.DxfLayers;
                        if (!_dxfDirty && threshold == _preferences.DxfIsolatedThreshold && layers == _preferences.DxfLayers)
                        {
                            dxf = _dxfChains;
                            minX = _dxfMinX;
                            minY = _dxfMinY;
                        }
                        else
                        {
                            dxf = null;
                            var source = ReadDxf(_dxfPath, draft, null);
                            dxf = FenceDxfReader.ToBaseChains(source, 0, "DXF:" + Path.GetFileNameWithoutExtension(_dxfPath));
                            minX = source.MinX;
                            minY = source.MinY;
                        }
                    }
                    var chains = new List<BaseSegmentChain>(scene);
                    if (dxf?.Count > 0)
                        chains.AddRange(draft.DxfToOrigin ? FenceDxfReader.OffsetChains(dxf, -minX, -minY, "@origin") : dxf);
                    if (chains.Count == 0)
                    {
                        RemoveDrawingPreview();
                        return;
                    }
                    if (_drawingPreview?.IsValid() != true)
                        _drawingPreview = document.PhysicalRoot.CreateManipulator(
                            new TxManipulatorCreationData("围栏基线参数预览", new TxTransformation()));
                    FenceViewport.DrawLayouts(_drawingPreview, chains.Select(chain => FenceLayoutPlanner.Plan(chain, draft.Parameters, null)),
                        draft.Parameters);
                    TxApplication.ViewersManager.GraphicViewer?.Refresh();
                }
                catch (Exception ex)
                {
                    RemoveDrawingPreview();
                    Log("[基线预览] " + ex.Message);
                }
            };
        }

        private void ShowFenceLog()
        {
            bool resume = _drawingActive;
            _switchingWorkspaces = true;
            if (resume) StopDrawing();
            else RefreshWorkspaceInput();
            try
            {
                using (var dialog = new Form
                {
                    Text = "围栏生成日志", StartPosition = FormStartPosition.CenterParent, Size = new Size(610, 315),
                    ShowInTaskbar = false, MinimizeBox = false
                })
                {
                    dialog.Controls.Add(_logBox);
                    try { dialog.ShowDialog(this); }
                    finally { dialog.Controls.Remove(_logBox); }
                }
            }
            finally
            {
                _switchingWorkspaces = false;
                RefreshWorkspaceInput();
                if (resume && DrawingDocumentIsCurrent()) StartDrawing();
            }
        }

        private Button NewFlatButton(string text, int width, bool primary = false)
        {
            var button = FormUiKit.MkFuncButton(text, primary ? Theme.BtnPrimary : Theme.BtnSecondary);
            button.Font = primary ? _boldFont : _baseFont;
            button.Width = Math.Max(width, PluginUiPolicy.MeasureButtonWidth(text, button.Font));
            button.Margin = new Padding(0, 0, 4, 0);
            return button;
        }

        // ===================== 操作 =====================

        private void OnAddFromSelection(object sender, EventArgs e)
        {
            try
            {
                TxObjectList sel = TxApplication.ActiveSelection.GetItems();
                if (sel == null || sel.Count == 0)
                {
                    Log("[UI] 当前 PS 中没有选中对象");
                    return;
                }

                // 用 TxTools.LineToSolid 同款 PolylineReader 展开曲线（替代原 FenceBaselineReader）
                var features = new List<ITxObject>();
                foreach (ITxObject obj in sel)
                {
                    if (obj == null) continue;
                    if (PolylineReader.ClassifyFeature(obj) != TxTools.LineToSolid.FeatureKind.Unknown)
                    {
                        if (!features.Contains(obj)) features.Add(obj);
                    }
                    else
                    {
                        int before = features.Count;
                        PolylineReader.CollectCurvesRecursive(obj, features);
                        Log("[UI] 容器展开，新增 " + (features.Count - before) + " 条曲线");
                    }
                }

                if (features.Count == 0)
                {
                    Log("[UI] WARN 选中对象不是曲线，且容器内未找到任何曲线特征");
                    return;
                }
                Log("[UI] 选中 " + sel.Count + " 项，展开后曲线特征 " + features.Count + " 个");

                int added = 0;
                foreach (ITxObject feat in features)
                {
                    try
                    {
                        _baselineGrid.AppendObject(feat);
                        added++;
                    }
                    catch (Exception ex) { Log("[UI] AppendObject 失败: " + ex.Message); }
                }
                Log("[UI] 已添加 " + added + " 个曲线特征到基线列表");
            }
            catch (Exception ex)
            {
                Log("[UI] ERR 从选择添加失败: " + ex.Message);
            }
        }

        private void OnClearList(object sender, EventArgs e)
        {
            try
            {
                _baselineGrid.Objects = new TxObjectList();
                Log("[UI] 列表已清空");
            }
            catch (Exception ex)
            {
                Log("[UI] ERR 清空列表: " + ex.Message);
            }
        }

        private void OnGenerate(object sender, EventArgs e)
        {
            if (DrawingTabSelected)
            {
                GenerateDrawing();
                return;
            }
            try
            {
                _btnGenerate.Enabled = false;

                // ---- 1) 收集基线链：DXF + 场景特征 ----
                var chains = new List<BaseSegmentChain>();

                if (_dxfChains.Count > 0 || _dxfPath != null)
                {
                    if (_dxfDirty && !string.IsNullOrEmpty(_dxfPath))
                    {
                        Log("[Gen] DXF 读取参数已变更，先重读 " + Path.GetFileName(_dxfPath));
                        if (!ImportDxf(_dxfPath, true))
                        {
                            SetBaselineStatus("按当前参数重读 DXF 失败，请检查设置或清除 DXF。");
                            return;
                        }
                    }
                    if (_dxfChains.Count > 0)
                    {
                        bool toOrigin = _preferences.DxfToOrigin;
                        double ox = toOrigin ? -_dxfMinX : 0.0;
                        double oy = toOrigin ? -_dxfMinY : 0.0;
                        chains.AddRange(FenceDxfReader.OffsetChains(_dxfChains, ox, oy,
                            toOrigin ? "@origin" : null));
                        Log("[Gen] DXF 基线 " + _dxfChains.Count + " 条链" +
                            (toOrigin
                                ? "，平移 (" + ox.ToString("F1") + ", " + oy.ToString("F1") + ") 到原点"
                                : "，保持图纸坐标"));
                    }
                }

                chains.AddRange(ReadSceneChains(Log));

                if (chains.Count == 0)
                {
                    Log("[Gen] 没有可用基线：请从场景选择特征，或导入 DXF");
                    SetBaselineStatus("请先选取场景基线或导入 DXF。");
                    return;
                }

                FenceParameters p = _preferences.Parameters;
                Log("[Gen] 开始: 基线链=" + chains.Count +
                    "  网片=" + p.MeshNominalWidth + "×" + p.MeshHeight +
                    "  立柱=" + p.PostWidth + "  底板=" + p.BaseplateMode);

                // ---- 2) 逐链生成 ----
                int totalSolids = 0;
                int doneChains = 0;
                var batch = new TxTools.Common.SceneCreationBatch();
                using (var undo = TxTools.Common.SceneUndoScope.Begin("生成围栏"))
                foreach (BaseSegmentChain chain in chains)
                {
                    FenceLayout layout = FenceLayoutPlanner.Plan(chain, p, Log);
                    if (layout.Posts.Count + layout.Panels.Count == 0) continue;
                    undo.EnsureDocument();
                    var br = new BuildResult();
                    try { FenceGeometryBuilder.Build(layout, p, Log, br); }
                    finally
                    {
                        foreach (var solid in br.CreatedSolids) batch.Add(solid);
                        foreach (var group in br.PanelGroups) batch.AddNewContainer(group);
                        foreach (var group in br.PostGroups) batch.AddNewContainer(group);
                        if (!br.UsedActiveModeling) batch.AddNewContainer(br.Container);
                        if (batch.Count > 0) _lastBatch = batch;
                    }
                    totalSolids += br.CreatedSolids.Count;
                    doneChains++;
                }
                Log("[Gen] 全部完成: 链 " + doneChains + "/" + chains.Count +
                    "，本次共创建 " + totalSolids + " 个 Solid");
                SetBaselineStatus(doneChains > 0 ? $"已生成 {doneChains} 条基线，共 {totalSolids} 个实体。" : "没有可生成的围栏，请检查基线长度和围栏参数。");
            }
            catch (Exception ex)
            {
                Log("[Gen] ERR " + ex.Message + "\r\n" + ex.StackTrace);
                SetBaselineStatus("围栏生成失败，详情见日志。");
            }
            finally
            {
                UpdateDrawingControls();
            }
        }

        private List<BaseSegmentChain> ReadSceneChains(Action<string> log)
        {
            var raw = ReadGridObjects();
            var baselines = new List<ITxObject>();
            foreach (ITxObject obj in raw)
            {
                if (PolylineReader.ClassifyFeature(obj) != TxTools.LineToSolid.FeatureKind.Unknown)
                    baselines.Add(obj);
                else PolylineReader.CollectCurvesRecursive(obj, baselines);
            }
            log?.Invoke($"[基线] 网格 {raw.Count} 项，展开后有 {baselines.Count} 个曲线特征。");
            return baselines.Select(obj => FenceBaselineReader.ReadAsChain(obj, log)).Where(chain => chain != null).ToList();
        }

        // ===================== DXF 基线 =====================

        private void OnImportDxf(object sender, EventArgs e)
        {
            try
            {
                using (OpenFileDialog dlg = new OpenFileDialog())
                {
                    dlg.Title = "选择 DXF 图纸作为围栏基线";
                    dlg.Filter = "DXF 图纸 (*.dxf)|*.dxf|所有文件 (*.*)|*.*";
                    dlg.CheckFileExists = true;
                    if (!string.IsNullOrEmpty(_lastDxfDir) && Directory.Exists(_lastDxfDir))
                        dlg.InitialDirectory = _lastDxfDir;
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    _lastDxfDir = Path.GetDirectoryName(dlg.FileName);
                    ImportDxf(dlg.FileName, false);
                }
            }
            catch (Exception ex)
            {
                Log("[DXF] ERR 导入失败: " + ex.Message);
            }
        }

        private void OnClearDxf(object sender, EventArgs e)
        {
            _dxfChains = new List<BaseSegmentChain>();
            _dxfPath = null;
            _dxfDirty = false;
            _dxfMinX = _dxfMinY = 0.0;
            if (_btnDxfClear != null) _btnDxfClear.Enabled = false;
            UpdateDxfStatus(null);
            SetBaselineStatus(null);
            Log("[DXF] 已清除已导入的 DXF 基线");
        }

        /// <summary>
        /// 解析 DXF 并存入 _dxfChains。quiet=true 时（生成前自动重读）不弹确认框。
        /// </summary>
        private bool ImportDxf(string path, bool quiet)
        {
            try
            {
                FenceDxfResult r = ReadDxf(path, _preferences, Log);
                if (r.Polylines.Count == 0)
                {
                    Log("[DXF] WARN 未解析出可用基线，保留原有导入结果");
                    if (!quiet)
                    {
                        MessageBox.Show(this,
                            "没有从该 DXF 中解析出可用的基线线段。\r\n"
                            + "支持 LINE / LWPOLYLINE / POLYLINE / ARC；如需限定范围请填写图层过滤。",
                            "DXF 导入", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    return false;
                }

                // 大图纸保护：链过多通常说明把设备轮廓一起读进来了
                if (r.Polylines.Count > 200 && !quiet)
                {
                    DialogResult dr = MessageBox.Show(this,
                        "解析出 " + r.Polylines.Count + " 条基线链，总长 " + (r.TotalLength / 1000.0).ToString("F1") + " m。\r\n"
                        + "链数过多通常表示图纸里还包含设备轮廓，建议先填写图层过滤。\r\n\r\n仍要导入吗？",
                        "DXF 导入确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (dr != DialogResult.Yes) return false;
                }

                string prefix = "DXF:" + Path.GetFileNameWithoutExtension(path);
                _dxfChains = FenceDxfReader.ToBaseChains(r, 0.0, prefix);
                _dxfPath = path;
                _dxfDirty = false;
                _dxfMinX = r.MinX;
                _dxfMinY = r.MinY;
                if (_btnDxfClear != null) _btnDxfClear.Enabled = true;
                UpdateDxfStatus(r);
                SetBaselineStatus(null);
                return true;
            }
            catch (Exception ex)
            {
                Log("[DXF] ERR " + ex.Message);
                if (!quiet)
                    MessageBox.Show(this, "读取 DXF 失败：\r\n" + ex.Message,
                        "DXF 导入", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private static FenceDxfResult ReadDxf(string path, FencePreferences settings, Action<string> log) =>
            FenceDxfReader.Read(path, new FenceDxfOptions
            {
                IsolatedSegmentThreshold = settings.DxfIsolatedThreshold,
                LayerFilter = settings.DxfLayers,
                JoinTolerance = 0.5,
                EntityZ = 0
            }, log);

        private void UpdateDxfStatus(FenceDxfResult r)
        {
            if (_baselineSummary == null) return;
            try
            {
                if (r == null || _dxfChains.Count == 0)
                {
                    _dxfSummary = "DXF 未导入";
                    RefreshBaselineSummary();
                    return;
                }

                int segCount = 0;
                foreach (BaseSegmentChain c in _dxfChains) segCount += c.Segments.Count;

                string text = "DXF: " + Path.GetFileName(_dxfPath) + "  —  链 " + _dxfChains.Count
                            + " / 线段 " + segCount
                            + " / 总长 " + (r.TotalLength / 1000.0).ToString("F1") + " m"
                            + "  |  范围 " + (r.Width / 1000.0).ToString("F1") + " × "
                            + (r.Depth / 1000.0).ToString("F1") + " m";
                if (r.DuplicateCount > 0) text += "  |  去重 " + r.DuplicateCount;
                if (r.IsolatedDroppedCount > 0) text += "  |  丢弃孤立短线 " + r.IsolatedDroppedCount;
                _dxfSummary = text;
                RefreshBaselineSummary();
            }
            catch { }
        }

        private void OnUndoLast(object sender, EventArgs e)
        {
            try
            {
                if (_lastBatch == null || _lastBatch.Count == 0)
                { Log("[清理] 没有上次生成记录；原生撤销请在 PS 中按 Ctrl+Z。"); return; }
                bool complete = _lastBatch.RemoveCreated(Log);
                if (complete) _lastBatch = null;
                Log(complete ? "[清理] 已清理整批生成物；原有组件保留。本次清理也可 Ctrl+Z 撤销。"
                             : "[清理] 部分对象保留，记录未丢失，可再次清理。");
                TxApplication.RefreshDisplay();
            }
            catch (Exception ex) { Log("[清理] 已停止: " + ex.Message); }
            finally { UpdateDrawingControls(); }
        }

        private List<ITxObject> ReadGridObjects()
        {
            var result = new List<ITxObject>();
            try
            {
                int n = 0;
                try { n = _baselineGrid.Count; }
                catch (Exception ex) { Log("[UI] Count 失败: " + ex.Message); }

                for (int i = 0; i < n; i++)
                {
                    try
                    {
                        ITxObject o = _baselineGrid.GetObject(i) as ITxObject;
                        if (o != null) result.Add(o);
                    }
                    catch (Exception ex) { Log("[UI] GetObject(" + i + ") 失败: " + ex.Message); }
                }
            }
            catch (Exception ex) { Log("[UI] ReadGridObjects 异常: " + ex.Message); }
            return result;
        }

        private void Log(string msg)
        {
            try
            {
                if (_logBox == null) return;
                if (InvokeRequired)
                {
                    BeginInvoke(new Action<string>(Log), msg);
                    return;
                }
                Color c = Theme.LogText;
                if (msg.Contains("ERR")) c = Theme.LogErr;
                else if (msg.Contains("WARN")) c = Theme.LogWarn;

                int start = _logBox.TextLength;
                string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg + Environment.NewLine;
                _logBox.AppendText(line);
                _logBox.Select(start, line.Length);
                _logBox.SelectionColor = c;
                _logBox.Select(_logBox.TextLength, 0);
                _logBox.ScrollToCaret();
            }
            catch { }
        }
    }
}
