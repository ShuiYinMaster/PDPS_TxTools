using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.CatiaPartTree.Core;
using TxTools.CatiaPartTree.Ps;
using TxTools.Common;
using TxTools.Common.TreeWorkflow;
using TxTools.ResourceImporter;
using TxTools.CrossEnvIO;

namespace TxTools.CatiaPartTree
{
    public class CatiaPartTreeForm : PickAwareTxForm
    {
        private enum SourceKind { CatiaCurrent, PsBranch, FromFile }
        private enum SourceFormat { Unknown, CatProduct, ThreeDXml, Step }
        private const string FileFilter = "支持的文件 (*.CATProduct;*.3dxml;*.step;*.stp)|*.CATProduct;*.3dxml;*.step;*.stp";
        private readonly Size _design = new Size(650, 780);
        private readonly System.Windows.Forms.Timer _autoPreview = new System.Windows.Forms.Timer { Interval = 250 };
        private readonly TxObjEditBoxCtrl _sourcePick = new TxObjEditBoxCtrl(), _targetPick = new TxObjEditBoxCtrl(), _assignmentPick = new TxObjEditBoxCtrl();
        private readonly ComboBox _sourceKind = new ComboBox { Width = 145, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _mode = new ComboBox { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly CheckBox _customTarget = FormUiKit.MkCheckBox("指定 PS 目标或分配已有零件", false);
        private readonly TextBox _modelFolder = new TextBox { Dock = DockStyle.Fill };
        private readonly CheckBox _documentFolder = FormUiKit.MkCheckBox("按文档名建目录", true);
        private readonly CheckBox _hierarchyFolder = FormUiKit.MkCheckBox("按层级建目录");
        private readonly CheckBox _noReduction = FormUiKit.MkCheckBox("不减面", true);
        private readonly CheckBox _skipHidden = FormUiKit.MkCheckBox("跳过隐藏几何", true);
        private readonly CheckBox _useModelName = FormUiKit.MkCheckBox("用模型默认名", true);
        private readonly Label _rightLegend = WorkflowUi.Label("目标结构");
        private readonly Button _undo, _wrap;
        private readonly ToolTip _tips = new ToolTip { AutoPopDelay = 15000, ShowAlways = true };
        private ImageList _treeImages;
        private readonly TextBox _search = new TextBox { Width = 105 };
        private readonly Label _sourceLabel = WorkflowUi.Label("在 CATIA 中打开文档并保存零件几何，然后读取。");
        private readonly Label _status = WorkflowUi.Label("");
        private readonly TextBox _issues = new TextBox { Dock = DockStyle.Bottom, Height = 48, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
        private readonly TreeView _left = new TreeView { Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true };
        private readonly TreeView _right = new TreeView { Dock = DockStyle.Fill, HideSelection = false, LabelEdit = true, ShowNodeToolTips = true };
        private readonly Control _sourceFrame, _targetFrame, _assignmentFrame, _settings, _input, _modelLocation;
        private readonly Button _read, _check, _apply, _exportJt, _create, _assign, _browseDestination;
        private CatiaExistingAssignment _assignment;
        private bool _assignmentInvalid;
        private StructureNode _source;
        private TargetTreeDraft _draft;
        private StructurePlan _plan;
        private CatiaImportSource _catia;
        private CatiaImportSession _import;
        private object _document;
        private long _generation;
        private CancellationTokenSource _cancel;
        private bool _busy, _scaled, _stale = true, _finished, _targetInvalid;
        private SourceKind SelectedKind { get { return (SourceKind)_sourceKind.SelectedIndex; } }
        private bool IsCatia { get { return SelectedKind != SourceKind.PsBranch; } }
        private bool Frozen { get { return _import != null && _import.Stage != CatiaImportStage.Ready; } }
        private StructureNode SelectedSource { get { return _left.SelectedNode == null ? null : _left.SelectedNode.Tag as StructureNode; } }
        private bool DefaultTarget => IsCatia && !_customTarget.Checked;
        private ITxObject ParentTarget => Frozen ? _import.Parent : DefaultTarget ? TxApplication.ActiveDocument.PhysicalRoot : _targetPick.Object as ITxObject;
        private bool CanEdit => _draft != null && !_busy && !Frozen && !_finished;
        private bool CanEditTarget => CanEdit && !_stale;
        private StructureNode TargetOf(TreeNode node) => _draft?.Find((node?.Tag as StructureChange)?.Node.Key);
        private bool CanRename(StructureNode node) => CanEditTarget && node != null &&
            (node.IsContainer || (IsCatia && _assignment == null));

        public CatiaPartTreeForm(SynchronizationContext context)
        {
            FormUiKit.InitStandardForm(this, "零件导入", _design, new Size(650, 680), sizable: true);
            SemiModal = false; FormBorderStyle = FormBorderStyle.Sizable;
            _document = TxApplication.ActiveDocument; _generation = SceneUndoScope.DocumentGeneration;
            _sourceKind.Items.AddRange(new object[] { "CATIA 当前文档", "PS 零件分支", "来自文件" });
            _sourceKind.SelectedIndex = (int)SourceKind.CatiaCurrent;
            _mode.Items.AddRange(new object[] { "仅创建容器结构", "创建结构并归类现有零件" }); _mode.SelectedIndex = 0;
            foreach (var picker in new[] { _sourcePick, _targetPick, _assignmentPick })
            { picker.Font = FormUiKit.BaseFont; picker.ListenToPick = true; PickFocus.Wire(picker); }
            _sourceFrame = CrossEnvPickForm.Frame("PS 来源分支 · 单对象选取", _sourcePick);
            _targetFrame = CrossEnvPickForm.Frame("PS 目标父容器", _targetPick);
            _assignmentFrame = CrossEnvPickForm.Frame("待分配复合零件（可选）", _assignmentPick);
            _assignmentFrame.Dock = DockStyle.Fill;
            _tips.SetToolTip(_assignmentPick, "仅分配选中复合零件及其下级容器内的零件，不读取其他分支。");
            _targetPick.Object = TxApplication.ActiveDocument.PhysicalRoot;
            var inputs = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1 };
            inputs.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            _sourceFrame.Dock = _targetFrame.Dock = DockStyle.Fill; inputs.Controls.Add(_sourceFrame, 0, 0); inputs.Controls.Add(_targetFrame, 1, 0); _input = inputs;
            var origin = WorkflowUi.Bar(); origin.Controls.Add(WorkflowUi.Label("来源")); origin.Controls.Add(_sourceKind);
            _read = WorkflowUi.Button(origin, "读取 / 重新读取", async () => await ReadSource());
            origin.Controls.Add(_customTarget);
            _tips.SetToolTip(_customTarget, "默认导入当前 PS 物理根。建树前可指定其他父容器，建树后只能选择已有零件的分配范围。");
            _sourceLabel.AutoSize = false; _sourceLabel.AutoEllipsis = true; _sourceLabel.Dock = DockStyle.Fill;
            _sourceLabel.Padding = new Padding(3, 2, 3, 2);
            _sourceLabel.Height = FormUiKit.BaseFont.Height + 8;
            _sourceLabel.MinimumSize = new Size(0, _sourceLabel.Height);
            _sourceLabel.TextChanged += (s, e) => _tips.SetToolTip(_sourceLabel, _sourceLabel.Text);
            var location = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, RowCount = 2 };
            location.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            location.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            location.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            location.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            location.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            location.Controls.Add(WorkflowUi.Label("COJT 保存至"), 0, 0); location.Controls.Add(_modelFolder, 1, 0);
            _browseDestination = WorkflowUi.Button(location, "浏览…", BrowseDestination);
            location.SetCellPosition(_browseDestination, new TableLayoutPanelCellPosition(2, 0));
            // A wrapping flow in a spanning cell reserves extra rows during the table's width measurement.
            var saveOptions = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
                Dock = DockStyle.Top, Margin = Padding.Empty, Padding = new Padding(6, 3, 0, 0)
            };
            foreach (var option in new[] { _documentFolder, _hierarchyFolder, _noReduction, _skipHidden, _useModelName })
            {
                option.Anchor = AnchorStyles.Left;
                option.Margin = new Padding(0, 2, 14, 2);
                saveOptions.Controls.Add(option);
            }
            location.Controls.Add(saveOptions, 0, 1); location.SetColumnSpan(saveOptions, 3);
            _modelLocation = location;
            _tips.SetToolTip(_modelFolder, "模型文件的基准保存文件夹，必须在当前 PS 系统库内。默认模糊匹配库内的 product 文件夹；勾选下方选项时再按 CATIA 文档名建立子文件夹。");
            _tips.SetToolTip(_documentFolder, "勾选后在保存文件夹下按来源文件名建立子文件夹；取消则 COJT 直接保存到所选文件夹。");
            _tips.SetToolTip(_hierarchyFolder, "勾选后按本次导入创建的复合零件层级建立子文件夹，COJT 放在所属复合零件的文件夹中；默认不勾选，全部平铺在保存文件夹下。");
            _tips.SetToolTip(_noReduction, "保留来源网格或 STEP 细分后的三角面。取消勾选可按几何与光照误差自动减面。");
            _tips.SetToolTip(_useModelName, "默认由模型提供实例名称。手工修改过的目标名称仍会应用。取消勾选后统一使用预览名称。");
            var settings = WorkflowUi.Bar(); settings.Controls.Add(WorkflowUi.Label("整理")); settings.Controls.Add(_mode); _settings = settings;
            settings.Dock = DockStyle.None; settings.Margin = Padding.Empty; settings.Padding = Padding.Empty; origin.Controls.Add(settings);
            var leftTools = WorkflowUi.Bar();
            leftTools.Controls.Add(WorkflowUi.Label("来源结构")); leftTools.Controls.Add(WorkflowUi.Label("搜索")); leftTools.Controls.Add(_search);
            _tips.SetToolTip(_search, "按实例名称或零件编号筛选来源，不影响目标结构。");
            var rightTools = WorkflowUi.Bar();
            rightTools.Controls.Add(_rightLegend);
            _wrap = WorkflowUi.Button(rightTools, "新增根层", () => AddLevel(true));
            _undo = WorkflowUi.Button(rightTools, "撤销", UndoEdit);
            _tips.SetToolTip(_wrap, "在所有顶层节点外新增一层复合零件。右键容器可以只移除一层、保留子项。");
            _tips.SetToolTip(_undo, "撤销上一步目标编辑（Ctrl+Z）");
            var split = new SplitContainer { Dock = DockStyle.Fill, Size = _design };
            split.Panel1.Controls.Add(_left); split.Panel1.Controls.Add(leftTools); split.Panel2.Controls.Add(_right); split.Panel2.Controls.Add(rightTools); WorkflowUi.EqualTrees(split);
            var footer = WorkflowUi.Bar(); footer.Dock = DockStyle.Bottom;
            _check = WorkflowUi.Button(footer, "重新检查", Preview);
            _create = WorkflowUi.Button(footer, "创建复合零件", CreateCompounds);
            _apply = WorkflowUi.Button(footer, "转换格式并导入", Advance);
            _exportJt = WorkflowUi.Button(footer, "仅转换 JT", () => Advance(true));
            _assign = WorkflowUi.Button(footer, "分配已有零件", AssignExisting);
            Controls.Add(split); Controls.Add(_issues); Controls.Add(footer);
            var header = WorkflowUi.Stack(origin, _sourceLabel, inputs, location, _status);
            header.RowStyles[1] = new RowStyle(SizeType.Absolute, _sourceLabel.Height + _sourceLabel.Margin.Vertical);
            Controls.Add(header);

            _sourceKind.SelectedIndexChanged += (s, e) => { ClearSource(); ShowSourceMode(); };
            _sourcePick.Picked += (s, e) => { if (!IsCatia) { if (e.IsValidObjectPicked) Run(ReadPs); else ClearSource(); } };
            _sourcePick.TypeValid += (s, e) => { if (!IsCatia) Run(ReadPs); };
            _sourcePick.TypeInvalid += (s, e) => { if (!IsCatia) ClearSource(); };
            _customTarget.CheckedChanged += (s, e) =>
            {
                UpdatePickers();
                if (Frozen) RefreshAssignment(); else InvalidatePlan();
            };
            _targetPick.Picked += (s, e) => { _targetInvalid = !e.IsValidObjectPicked; InvalidatePlan(); };
            _targetPick.TypeValid += (s, e) => { _targetInvalid = false; InvalidatePlan(); };
            _targetPick.TypeInvalid += (s, e) => { _targetInvalid = true; InvalidatePlan(); if (!DefaultTarget) _issues.Text = "请选择有效的 PS 目标父容器。"; };
            _assignmentPick.Picked += (s, e) => { _assignmentInvalid = !e.IsValidObjectPicked; RefreshAssignment(); };
            _assignmentPick.TypeValid += (s, e) => { _assignmentInvalid = false; RefreshAssignment(); };
            _assignmentPick.TypeInvalid += (s, e) => { _assignmentInvalid = true; RefreshAssignment(); };
            _modelFolder.TextChanged += (s, e) => InvalidatePlan();
            _documentFolder.CheckedChanged += (s, e) => InvalidatePlan();
            _hierarchyFolder.CheckedChanged += (s, e) => InvalidatePlan();
            _skipHidden.CheckedChanged += (s, e) => { RefreshSource(); InvalidatePlan(); };
            _mode.SelectedIndexChanged += (s, e) => InvalidatePlan();
            _search.TextChanged += (s, e) => RefreshSource();
            WireTrees();
            FileDropInput.Wire(() => !_busy, ReadDroppedSource, message => _issues.Text = message, _left, _sourceLabel, origin, _read);
            _autoPreview.Tick += (s, e) => { _autoPreview.Stop(); if (!_busy && _source != null && !Frozen) Preview(); };
            FormClosing += (s, e) => { if (_busy) { e.Cancel = true; if (_cancel != null) { _cancel.Cancel(); _issues.Text = "正在取消格式转换，待当前转换程序退出后可关闭。"; } else _issues.Text = "当前步骤正在执行，请等待结束后关闭。"; } };
            FormClosed += (s, e) => { _autoPreview.Dispose(); _tips.Dispose(); _sourceFrame.Dispose(); _assignmentFrame.Dispose(); if (_cancel != null) _cancel.Dispose(); _left.ImageList = _right.ImageList = null; if (_treeImages != null) _treeImages.Dispose(); };
            DpiChanged += (s, e) => InstallImages();
            ShowSourceMode(); UpdateActions();
        }
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e); FormUiKit.ApplyDpiScaling(this, ref _scaled, _design); WorkflowUi.LimitWidth(this);
            ((CrossEnvNativeFrame)_sourceFrame).RefreshMetrics(DeviceDpi); ((CrossEnvNativeFrame)_targetFrame).RefreshMetrics(DeviceDpi);
            ((CrossEnvNativeFrame)_assignmentFrame).RefreshMetrics(DeviceDpi);
            InstallImages();
        }
        private void InstallImages()
        {
            var previous = _treeImages; _treeImages = StructureTreeImages.Create(DeviceDpi);
            _left.ImageList = _right.ImageList = _treeImages;
            if (previous != null) previous.Dispose();
        }
        private void ShowSourceMode()
        {
            _settings.Visible = !IsCatia;
            _customTarget.Visible = _modelLocation.Visible = IsCatia;
            _customTarget.Checked = false;
            _rightLegend.Text = "目标结构";
            _status.Text = "";
            _status.Visible = false;
            var layout = (TableLayoutPanel)_input;
            layout.SuspendLayout(); layout.Controls.Clear();
            layout.Controls.Add(IsCatia ? _targetFrame : _sourceFrame, 0, 0);
            layout.Controls.Add(IsCatia ? _assignmentFrame : _targetFrame, 1, 0);
            layout.ColumnStyles[0].Width = layout.ColumnStyles[1].Width = 50;
            layout.ResumeLayout(true);
            UpdatePickers();
            _read.Text = SelectedKind == SourceKind.FromFile ? "选择文件…" : "读取 / 重新读取";
            switch (SelectedKind)
            {
                case SourceKind.FromFile: _sourceLabel.Text = "选择或拖入 CATProduct、3DXML 或 STEP（.step / .stp）文件。"; break;
                case SourceKind.PsBranch: _sourceLabel.Text = "在当前 PS 工程的原生选取框中选择来源分支与目标。"; break;
                default: _sourceLabel.Text = "读取 CATIA 当前文档，或将 CATProduct、3DXML、STEP 文件拖到来源树。"; break;
            }
            _issues.Text = IsCatia ? "默认导入当前 PS 物理根。读取后可在右侧拖动或右键编辑目标结构。" : "选取 PS 来源和目标后，在右侧编辑目标结构。";
            UpdateActions();
        }
        private void UpdatePickers()
        {
            _input.Visible = !DefaultTarget;
            _sourceFrame.Visible = !IsCatia;
            _targetFrame.Visible = !DefaultTarget && !Frozen;
            ((TableLayoutPanel)_input).ColumnStyles[0].Width = Frozen ? 0 : 50;
            _assignmentFrame.Visible = IsCatia && !DefaultTarget;
            _sourcePick.ListenToPick = !IsCatia;
            _targetPick.ListenToPick = !DefaultTarget && !Frozen;
            _assignmentPick.ListenToPick = IsCatia && !DefaultTarget;
        }
        private void ClearSource()
        {
            _draft = null; _status.Visible = false;
            _autoPreview.Stop(); _source = null; _catia = null; _import = null; _plan = null; _stale = true; _finished = false;
            _assignment = null;
            _left.Nodes.Clear(); _right.Nodes.Clear(); UpdatePickers(); UpdateActions();
        }
        private void BrowseDestination()
        {
            Run(() =>
            {
                EnsureDocument();
                string library = Path.GetFullPath(TxApplication.SystemRootDirectory);
                string path = CojtFolderEdits.Pick(this, library, CatiaLibraryDestination.ResolveFolder(library, _modelFolder.Text));
                if (path != null) _modelFolder.Text = path;
            });
        }
        private void EnsureDocument()
        {
            if (!ReferenceEquals(_document, TxApplication.ActiveDocument) || _generation != SceneUndoScope.DocumentGeneration)
                throw new InvalidOperationException("PS 工程已切换或重载，请重新读取来源并重新选择目标。");
        }
        private static Task<CatiaImportSource> ReadCatiaAsync()
        {
            var completion = new TaskCompletionSource<CatiaImportSource>();
            var thread = new Thread(() =>
            {
                try { completion.SetResult(CatiaImportSource.ReadActive()); }
                catch (Exception ex) { completion.SetException(ex); }
            });
            thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start(); return completion.Task;
        }
        private static SourceFormat FormatOf(string path)
        {
            switch (Path.GetExtension(path)?.ToLowerInvariant())
            {
                case ".catproduct": return SourceFormat.CatProduct;
                case ".3dxml": return SourceFormat.ThreeDXml;
                case ".step":
                case ".stp": return SourceFormat.Step;
                default: return SourceFormat.Unknown;
            }
        }

        private bool ReadDroppedSource(string[] paths)
        {
            if (paths.Length != 1 || !File.Exists(paths[0]) || FormatOf(paths[0]) == SourceFormat.Unknown)
            {
                _issues.Text = "请拖入一个 CATProduct、3DXML 或 STEP 文件。";
                return false;
            }
            _sourceKind.SelectedIndex = (int)SourceKind.FromFile;
            _ = ReadSource(paths[0]);
            return true;
        }

        private async Task ReadSource(string path = null)
        {
            if (_busy) return;
            if (!IsCatia) { Run(ReadPs); return; }
            if (SelectedKind == SourceKind.FromFile && path == null)
            {
                using (var dialog = new OpenFileDialog { Title = "选择来源文件", Filter = FileFilter, CheckFileExists = true })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    path = dialog.FileName;
                }
                if (FormatOf(path) == SourceFormat.Unknown)
                {
                    _issues.Text = "请选择 CATProduct、3DXML 或 STEP 文件。";
                    return;
                }
            }
            ClearSource(); _busy = true; UpdateActions();
            if (path != null) _sourceLabel.Text = "来源：" + path;
            _issues.Text = path == null ? "正在读取 CATIA 活动文档及实例位置…" : "正在读取装配结构和实例位置…";
            _document = TxApplication.ActiveDocument; _generation = SceneUndoScope.DocumentGeneration;
            try
            {
                CatiaImportSource source;
                if (SelectedKind == SourceKind.FromFile)
                    source = await Task.Run(() => ReadFile(path));
                else
                {
                    try { source = await ReadCatiaAsync(); }
                    catch (ThreeDXmlFileRequiredException missing)
                    {
                        _sourceLabel.Text = "CATIA 当前文档：" + missing.FileName + "（待定位）";
                        _issues.Text = missing.Message;
                        using (var dialog = new OpenFileDialog
                        {
                            Title = "定位 CATIA 当前文档的原始 3DXML 文件", Filter = "3DXML 文件 (*.3dxml)|*.3dxml",
                            CheckFileExists = true, FileName = missing.FileName, InitialDirectory = missing.Directory
                        })
                        {
                            if (dialog.ShowDialog(this) != DialogResult.OK) return;
                            string original = dialog.FileName;
                            source = await Task.Run(() => ThreeDXmlSource.Read(original, allowXmlGeometry: true, readVisibility: true));
                        }
                    }
                }
                if (source == null) return;
                EnsureDocument(); _catia = source; _source = source.Root;
                _sourceLabel.Text = "来源：" + source.DocumentPath; _sourceLabel.MaximumSize = new Size(610, 0);
                _modelFolder.Text = CatiaLibraryDestination.DefaultFolder(TxApplication.SystemRootDirectory);
                InitDraft();
            }
            catch (Exception ex) { _issues.Text = ex.GetBaseException().Message + (SelectedKind == SourceKind.CatiaCurrent ? Environment.NewLine + "读取 3DXML 时，也可将来源切换为“来自文件”，选择原始文件读取。" : ""); }
            finally { _busy = false; UpdateActions(); }
            if (_source != null) Preview();
        }
        private static CatiaImportSource ReadFile(string path)
        {
            switch (FormatOf(path))
            {
                case SourceFormat.CatProduct: return CatiaImportSource.ReadProductFile(path);
                case SourceFormat.ThreeDXml: return ThreeDXmlSource.Read(path, allowXmlGeometry: true, readVisibility: true);
                case SourceFormat.Step: return StepSource.Read(path, readVisibility: true);
                default: throw new NotSupportedException("请选择 CATProduct、3DXML 或 STEP 文件。");
            }
        }

        private void ReadPs()
        {
            var picked = _sourcePick.Object as ITxObject; ClearSource();
            if (picked == null) throw new InvalidOperationException("请在原生来源选取框中选取一个 PS 零件分支。");
            _source = StructureEngine.Read(picked); _document = TxApplication.ActiveDocument; _generation = SceneUndoScope.DocumentGeneration;
            InitDraft(); InvalidatePlan();
        }
        private void InitDraft()
        {
            _draft = new TargetTreeDraft(_source, IsCatia);
            if (_search.Text.Length > 0) _search.Clear(); else RefreshSource();
            _status.Visible = true;
        }
        private void Run(Action action)
        { if (_busy) return; try { action(); } catch (Exception ex) { _issues.Text = ex.GetBaseException().Message; } }
        private void InvalidatePlan()
        {
            if (Frozen || _finished || _busy) return;
            _autoPreview.Stop(); _autoPreview.Start();
            _stale = true; _plan = null; _import = null; _assignment = null;
            UpdateActions();
        }
        private void RefreshSource()
        {
            WorkflowUi.Rebuild(_left, () =>
            {
                if (_source == null) return;
                var root = Build(_source);
                if (root != null)
                {
                    _left.Nodes.Add(root);
                    if (_search.Text.Length > 0) root.ExpandAll();
                }
            }, tag => ((StructureNode)tag).Key);
        }

        private TreeNode Build(StructureNode source)
        {
            var children = source.Children.Select(Build).Where(n => n != null).ToArray();
            if (_search.Text.Length > 0 && (source.SourceName + " " + source.PartNumber).IndexOf(_search.Text, StringComparison.OrdinalIgnoreCase) < 0 && children.Length == 0) return null;
            string kind = IsCatia ? (source.IsContainer ? "product" : "catpart") : (source.IsContainer ? "container" : "part");
            bool hidden = _catia?.IsHidden(source.Key) == true;
            var target = _draft.Find(source.Key);
            string state = target == null ? "已移除此层" : !target.Include ? "已从目标删除，右键可恢复" :
                hidden && _skipHidden.Checked ? "已跳过隐藏几何" : null;
            var node = new TreeNode(source.SourceName + (hidden ? "（隐藏）" : ""))
            {
                Tag = source, ImageKey = kind, SelectedImageKey = kind,
                ForeColor = state == null ? SystemColors.WindowText : SystemColors.GrayText,
                ToolTipText = state ?? (source.IsContainer ? "装配" : "零件") + "  " + source.PartNumber + "  ·  双击定位目标"
            };
            node.Nodes.AddRange(children);
            return node;
        }

        private void SelectTarget(StructureNode target)
        {
            if (target == null) return;
            var node = WorkflowUi.Nodes(_right.Nodes).FirstOrDefault(n => TargetOf(n) == target);
            if (node == null) return;
            _right.SelectedNode = node;
            node.EnsureVisible();
        }

        private void EditTarget(Action edit, StructureNode select = null)
        {
            if (!CanEdit) return;
            Run(() =>
            {
                edit();
                RefreshSource();
                InvalidatePlan();
                Preview();
                SelectTarget(select);
            });
        }

        private void UndoEdit()
        {
            if (CanEdit && _draft.CanUndo) EditTarget(_draft.Undo);
        }

        private void AddLevel(bool wrap)
        {
            if (!CanEditTarget) return;
            var parent = wrap ? _draft.Root : TargetOf(_right.SelectedNode) ?? _draft.Root;
            if (!parent.IsContainer) parent = parent.Parent;
            string name = WorkflowUi.AskName(this, wrap ? "新增根层" : "新增复合零件层", "新建复合零件");
            if (name == null || !CanEditTarget || _draft.Find(parent.Key) != parent) return;
            StructureNode added = null;
            EditTarget(() => added = _draft.AddLevel(parent, name, wrap));
            SelectTarget(added);
            if (wrap) _right.SelectedNode?.Expand();
        }

        private void DeleteTarget(bool keepChildren)
        {
            var node = TargetOf(_right.SelectedNode);
            if (!CanEditTarget || node == null) return;
            var next = TargetOf(_right.SelectedNode.NextNode ?? _right.SelectedNode.PrevNode) ?? node.Parent;
            if (keepChildren) EditTarget(() => _draft.Dissolve(node), node.Children.FirstOrDefault() ?? next);
            else EditTarget(() => _draft.Include(node, false), next);
        }

        private void WireTrees()
        {
            _right.AfterSelect += (s, e) =>
            {
                var key = ((StructureChange)e.Node.Tag).Node.Key;
                _left.SelectedNode = WorkflowUi.Nodes(_left.Nodes).FirstOrDefault(n => ((StructureNode)n.Tag).Key == key);
                _left.SelectedNode?.EnsureVisible();
            };
            _left.NodeMouseDoubleClick += (s, e) => SelectTarget(_draft?.Find(((StructureNode)e.Node.Tag).Key));
            foreach (var tree in new[] { _left, _right })
                tree.MouseDown += (s, e) => { if (e.Button == MouseButtons.Right) tree.SelectedNode = tree.GetNodeAt(e.Location); };

            var sourceMenu = new ContextMenuStrip();
            var locate = sourceMenu.Items.Add("定位目标节点");
            var include = sourceMenu.Items.Add("");
            sourceMenu.Opening += (s, e) =>
            {
                var node = _draft?.Find(SelectedSource?.Key);
                if (node == null) { e.Cancel = true; return; }
                locate.Enabled = node.Include;
                include.Enabled = CanEdit;
                include.Text = node.Include ? "从目标删除" : "恢复到目标";
            };
            locate.Click += (s, e) => SelectTarget(_draft?.Find(SelectedSource?.Key));
            include.Click += (s, e) =>
            {
                var node = _draft?.Find(SelectedSource?.Key);
                if (node != null) EditTarget(() => _draft.Include(node, !node.Include), node);
            };
            _left.ContextMenuStrip = sourceMenu;

            var menu = new ContextMenuStrip();
            var add = menu.Items.Add("新增子层", null, (s, e) => AddLevel(false));
            var wrap = menu.Items.Add("新增根层", null, (s, e) => AddLevel(true));
            var rename = menu.Items.Add("重命名    F2", null, (s, e) => _right.SelectedNode?.BeginEdit());
            var dissolve = menu.Items.Add("移除此层，保留子项", null, (s, e) => DeleteTarget(true));
            var delete = menu.Items.Add("从目标删除    Del", null, (s, e) => DeleteTarget(false));
            menu.Items.Add(new ToolStripSeparator());
            var undo = menu.Items.Add("撤销    Ctrl+Z", null, (s, e) => UndoEdit());
            menu.Opening += (s, e) =>
            {
                var node = TargetOf(_right.SelectedNode);
                add.Text = node == null ? "新增顶层" : node.IsContainer ? "新增子层" : "新增同级容器";
                add.Enabled = wrap.Enabled = CanEditTarget;
                rename.Enabled = CanRename(node);
                dissolve.Enabled = CanEditTarget && node?.IsContainer == true;
                delete.Enabled = CanEditTarget && node != null;
                undo.Enabled = CanEdit && _draft.CanUndo;
            };
            _right.ContextMenuStrip = menu;
            FormClosed += (s, e) => { menu.Dispose(); sourceMenu.Dispose(); };
            string originalLabel = null;
            _right.BeforeLabelEdit += (s, e) =>
            {
                if (!CanRename(TargetOf(e.Node))) e.CancelEdit = true;
                else
                {
                    originalLabel = e.Node.Text;
                    e.Node.Text = ((StructureChange)e.Node.Tag).Name;
                }
            };
            _right.AfterLabelEdit += (s, e) =>
            {
                e.CancelEdit = true;
                var node = TargetOf(e.Node);
                e.Node.Text = originalLabel ?? e.Node.Text;
                if (e.Label == null || !CanRename(node) || node.Label == e.Label) return;
                Run(() =>
                {
                    _draft.Rename(node, e.Label);
                    e.Node.Text = node.Label;
                    // Defer rebuilding until the native edit control has closed.
                    InvalidatePlan();
                });
            };
            _right.NodeMouseDoubleClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left && CanRename(TargetOf(e.Node))) e.Node.BeginEdit();
            };
            _right.KeyDown += (s, e) =>
            {
                if (_right.SelectedNode?.IsEditing == true) return;
                if (e.KeyData == Keys.F2 && CanRename(TargetOf(_right.SelectedNode))) _right.SelectedNode.BeginEdit();
                else if (e.KeyData == Keys.Delete) DeleteTarget(false);
                else if (e.KeyData == Keys.Insert) AddLevel(false);
                else if (e.KeyData == (Keys.Control | Keys.Z)) UndoEdit();
                else return;
                e.SuppressKeyPress = true;
            };
            WireDragDrop();
        }

        private void WireDragDrop()
        {
            _right.AllowDrop = true;
            WorkflowUi.EnableDragScrolling(_right);
            StructureNode moving = null;
            string legend = null;
            TreeNode highlight = null;
            void ClearHighlight()
            {
                if (highlight != null) highlight.BackColor = Color.Empty;
                highlight = null;
            }
            _right.ItemDrag += (s, e) =>
            {
                if (!CanEditTarget || e.Button != MouseButtons.Left) return;
                moving = TargetOf((TreeNode)e.Item);
                if (moving == null) return;
                legend = _rightLegend.Text;
                try { _right.DoDragDrop(moving, DragDropEffects.Move); }
                finally { moving = null; ClearHighlight(); _rightLegend.Text = legend; }
            };
            _right.DragLeave += (s, e) => { ClearHighlight(); if (moving != null) _rightLegend.Text = legend; };
            _right.DragOver += (s, e) => HandleDrag(e, false);
            _right.DragDrop += (s, e) => HandleDrag(e, true);
            void HandleDrag(DragEventArgs e, bool drop)
            {
                ClearHighlight();
                e.Effect = DragDropEffects.None;
                if (moving == null || !CanEditTarget || _draft.Find(moving.Key) != moving) return;
                _rightLegend.Text = "不可放置";
                var point = _right.PointToClient(new Point(e.X, e.Y));
                var row = _right.GetNodeAt(point);
                var target = TargetOf(row);
                if (target == moving) return;
                var parent = _draft.Root;
                int index = parent.Children.Count;
                string hint = "移至顶层";
                if (target != null)
                {
                    int y = point.Y - row.Bounds.Top, h = row.Bounds.Height;
                    if (target.IsContainer && y >= h / 4 && y < h * 3 / 4)
                    {
                        parent = target;
                        index = target.Children.Count;
                        hint = "移入容器";
                    }
                    else
                    {
                        parent = target.Parent;
                        index = parent.Children.IndexOf(target) + (y < h / 2 ? 0 : 1);
                        hint = y < h / 2 ? "放在上方" : "放在下方";
                    }
                }
                if (!TargetTreeDraft.CanMove(moving, parent)) return;
                e.Effect = DragDropEffects.Move;
                _rightLegend.Text = hint;
                if (drop)
                {
                    var node = moving;
                    EditTarget(() => _draft.Move(node, parent, index), node);
                }
                else if (row != null)
                {
                    highlight = row;
                    row.BackColor = SystemColors.GradientInactiveCaption;
                }
            }
        }

        private void Preview()
        {
            if (_busy || _finished) return;
            if (Frozen) { RefreshAssignment(); return; }
            _autoPreview.Stop(); _stale = true;
            try
            {
                EnsureDocument();
                if (_source == null) throw new InvalidOperationException("请先读取来源。");
                var parent = ParentTarget;
                if ((!DefaultTarget && _targetInvalid) || parent == null || !parent.IsValid() || !(parent is ITxCompoundPartCreation)) throw new InvalidOperationException("请用目标原生选取框选择一个有效的零件容器或物理根。");
                List<StructureChange> changes;
                if (IsCatia)
                {
                    _import = new CatiaImportSession(_catia, _draft.Root, parent,
                        _modelFolder.Text, _documentFolder.Checked, _hierarchyFolder.Checked, _skipHidden.Checked);
                    changes = _import.Items;
                    _status.Text = "目标  " + parent.Name + "    ·    复合零件 " + changes.Count(c => c.Container && c.Existing == null) + "    ·    零件实例 " + _import.InstanceCount;
                    _issues.Text = "拖到容器内移动，上下边缘排序。右键编辑层级，F2 改名，Del 从目标删除。" +
                        Environment.NewLine + "保存至 " + _import.OutputDirectory;
                }
                else
                {
                    // Dissolving the original top level must not bypass the PS source-branch guard.
                    if (StructureEngine.Under(parent, _source.Source))
                        throw new InvalidOperationException("目标必须位于来源分支之外。");
                    _plan = StructureEngine.Plan(_draft.Root, parent, false, _mode.SelectedIndex == 1);
                    changes = _plan.Changes; _issues.Text = _plan.Issues.Count == 0 ? "检查通过。拖动或右键编辑目标结构，重新检查可读取 PS 外部变化。" : string.Join(Environment.NewLine, _plan.Issues);
                    _status.Text = "目标结构：" + changes.Count + " 项；问题 " + _plan.Issues.Count;
                }
                if (IsCatia)
                {
                    PrepareAssignment();
                    int unsupported = _import.Items.Count(c => !c.Container && _catia.Parts[c.Node.Key].ConversionIssue != null);
                    if (unsupported > 0)
                        _issues.AppendText(Environment.NewLine + unsupported + " 个实例缺少可转换的几何。悬停目标预览中的零件可查看原因。");
                }
                RenderPreview(IsCatia && _assignment != null ? _assignment.Plan.Changes : changes);
                _stale = false;
            }
            catch (Exception ex) { _assignment = null; _right.Nodes.Clear(); _plan = null; _import = null; _issues.Text = "预览未通过：" + ex.GetBaseException().Message; }
            finally { UpdateActions(); }
        }
        private void RenderPreview(List<StructureChange> changes)
        {
            WorkflowUi.Rebuild(_right, () =>
            {
                var nodes = new Dictionary<StructureChange, TreeNode>();
                foreach (var c in changes)
                {
                    if (c.Node.Key == _draft.Root.Key) continue;
                    string kind = c.Container ? "container" : "part";
                    var node = new TreeNode(c.Name + (c.Error != null ? "【" + c.Error + "】" : !c.Container && c.Existing != null ? "【" + c.Status + "】" : "")) { Tag = c, ImageKey = kind, SelectedImageKey = kind,
                            ToolTipText = c.Error ?? (c.Container ? (c.Existing == null && c.Result == null ? "新建复合零件容器" : "使用已有复合零件容器") : c.Existing != null ? "分配所选范围下的已有零件，保留名称和位置" : IsCatia ? PartPreviewTooltip(_catia.Parts[c.Node.Key]) : "归类已有零件实例"),
                        ForeColor = c.Error == null ? SystemColors.WindowText : Color.Firebrick };
                    nodes.Add(c, node);
                    if (c.Parent == null || c.Parent.Node.Key == _draft.Root.Key) _right.Nodes.Add(node);
                    else nodes[c.Parent].Nodes.Add(node);
                }
            }, tag => ((StructureChange)tag).Node.Key);
        }
        private static string PartPreviewTooltip(CatiaSourcePart part)
        {
            if (part.GeometryEntry != null) return part.ConversionIssue ?? "包内 CGR：" + part.GeometryEntry;
            if (part.StepDefinition != null) return part.ConversionIssue ?? "STEP 零件：按源装配位置导入。";
            if (part.InstancePath == null) return "导入零件实例；模型文件名保持源 CATIA 文件名";
            return string.Format(CultureInfo.InvariantCulture, "CATProduct 实例位置（mm） X {0:0.###} · Y {1:0.###} · Z {2:0.###}",
                part.Frame[9], part.Frame[10], part.Frame[11]);
        }
        private void PrepareAssignment()
        {
            _assignment = null;
            if (DefaultTarget) return;
            if (_assignmentInvalid) throw new InvalidOperationException("待分配范围输入无效，请重新选取一个复合零件。");
            var scope = _assignmentPick.Object as ITxObject;
            if (scope == null) return;
            _assignment = new CatiaExistingAssignment(_catia, _import, scope);
            _issues.Text = "待分配范围：" + scope.Name + "（仅此复合零件下）。匹配 " +
                _assignment.Plan.Changes.Count(c => !c.Container && c.Existing != null && c.Error == null) +
                " 项；问题 " + _assignment.Plan.Issues.Count + " 项。" + Environment.NewLine +
                "可从目标删除有问题的实例。其余 PS 零件保留原位。" +
                Environment.NewLine + string.Join(Environment.NewLine, _assignment.Plan.Issues);
        }
        private void RefreshAssignment()
        {
            if (_busy || _finished || !IsCatia || _source == null) return;
            if (!Frozen) { InvalidatePlan(); return; }
            try
            {
                EnsureDocument(); PrepareAssignment();
                if (_assignment == null) _issues.Text = "已创建 " + _import.Created + " 个复合零件。可继续转换并导入新实例。";
                RenderPreview(_assignment == null ? _import.Items : _assignment.Plan.Changes);
            }
            catch (Exception ex) { _assignment = null; RenderPreview(_import.Items); _issues.Text = ex.GetBaseException().Message; }
            UpdateActions();
        }
        private void CreateCompounds()
        {
            if (_busy || !_create.Enabled) return;
            _autoPreview.Stop(); _busy = true; UpdateActions();
            try
            {
                EnsureDocument(); _import.CreateTree();
                UpdatePickers();
                _status.Text = "复合零件已创建；可继续转换格式并导入，或选择范围分配已有零件。";
                _issues.Text = "已创建 " + _import.Created + " 个复合零件。";
                PrepareAssignment(); RenderPreview(_assignment == null ? _import.Items : _assignment.Plan.Changes);
            }
            catch (Exception ex) { _issues.Text = _import.Failure(ex); }
            finally { _busy = false; UpdateActions(); }
        }
        private void AssignExisting()
        {
            if (_busy || !_assign.Enabled) return;
            _autoPreview.Stop(); _busy = true; UpdateActions();
            try
            {
                EnsureDocument(); _import.EnsureDocument();
                _issues.Text = _assignment.Apply(message => _issues.AppendText(Environment.NewLine + message));
                _finished = true; _status.Text = "已有零件分配完成。";
                RenderPreview(_assignment.Plan.Changes);
            }
            catch (Exception ex)
            {
                _issues.Text = _assignment.Plan.Execution.Failure(ex);
                _finished = _assignment.Plan.Execution.WriteAttempted;
                if (!_finished) { _stale = true; _assignment = null; }
            }
            finally { _busy = false; UpdateActions(); }
        }
        private void MarkImportIssues(TreeNodeCollection nodes)
        {
            foreach (TreeNode node in nodes)
            {
                StructureChange change;
                if ((change = node.Tag as StructureChange) != null && change.Error != null)
                {
                    node.ForeColor = change.Result == null ? Color.Firebrick : Color.DarkOrange;
                    node.Text = change.Name + "（" + change.Error + "）";
                }
                MarkImportIssues(node.Nodes);
            }
        }
        private void Advance() { Advance(false); }
        private async void Advance(bool jtOnly)
        {
            if (_busy || _stale || !(jtOnly ? _exportJt.Enabled : _apply.Enabled)) return;
            string jtFolder = null;
            if (jtOnly)
            {
                using (var dialog = new FolderBrowserDialog { Description = "选择独立 JT 保存文件夹", ShowNewFolderButton = true,
                    SelectedPath = Path.GetDirectoryName(_catia.DocumentPath) })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    jtFolder = dialog.SelectedPath;
                }
            }
            var session = _import;
            _autoPreview.Stop(); _busy = true; UpdateActions();
            try
            {
                EnsureDocument();
                if (!IsCatia)
                {
                    _finished = true;
                    _issues.Text = StructureEngine.Apply(_plan, message => _issues.AppendText(Environment.NewLine + message));
                    _status.Text = "零件树整理完成。";
                }
                else
                {
                    _cancel = new CancellationTokenSource();
                    if (jtOnly)
                        session = new CatiaImportSession(_catia, _draft.Root, ParentTarget, skipHidden: _skipHidden.Checked);
                    else RenderPreview(session.Items);
                    _issues.Text = jtOnly ? "正在将选中的零件转换成独立 JT。关闭窗口可请求取消转换。" :
                        "正在转换格式，完成后将自动创建所需复合零件并导入。关闭窗口可请求取消转换。";
                    bool converting = true;
                    var progress = new Progress<string>(message => { if (converting && !IsDisposed) _issues.Text = message; });
                    try { await session.ConvertAsync(_cancel.Token, progress, reduceMesh: !_noReduction.Checked, jtOutputDirectory: jtFolder); }
                    finally { converting = false; }
                    EnsureDocument(); _cancel.Token.ThrowIfCancellationRequested();
                    if (jtOnly)
                    {
                        _status.Text = "已生成 " + session.ConvertedFileCount + " 个独立 JT。";
                        _issues.Text = _status.Text + Environment.NewLine + "保存位置：" + session.OutputDirectory;
                        if (session.Warnings.Count != 0) _issues.AppendText(Environment.NewLine + string.Join(Environment.NewLine, session.Warnings));
                        return;
                    }
                    _import.CreateTree();
                    _import.Import(message => _issues.AppendText(Environment.NewLine + message), _useModelName.Checked);
                    _finished = true;
                    _status.Text = _import.Warnings.Count == 0 ? "转换格式并导入完成。" : "转换格式并导入完成，请查看日志中的待核对项。";
                    _issues.Text = _import.ImportSummary + Environment.NewLine + "模型保存在：" + _import.OutputDirectory;
                    if (_import.Warnings.Count != 0)
                        _issues.AppendText(Environment.NewLine + string.Join(Environment.NewLine, _import.Warnings));
                    _issues.SelectionStart = 0;
                    _issues.ScrollToCaret();
                    RenderPreview(_import.Items); MarkImportIssues(_right.Nodes);
                }
            }
            catch (Exception ex)
            {
                if (jtOnly)
                {
                    _status.Text = "独立 JT 转换已停止。";
                    _issues.Text = ex.GetBaseException().Message;
                    if (session?.Warnings.Count > 0) _issues.AppendText(Environment.NewLine + string.Join(Environment.NewLine, session.Warnings));
                    if (session?.DiagnosticLog != null) _issues.AppendText(Environment.NewLine + "诊断日志：" + session.DiagnosticLog);
                    return;
                }
                _issues.Text = IsCatia && _import != null ? _import.Failure(ex) : _plan != null ?
                    _plan.Execution.Failure(ex.GetBaseException()) : ex.GetBaseException().Message;
                _finished = IsCatia ? _import != null && _import.SceneWriteAttempted :
                    _plan != null && _plan.Execution.WriteAttempted;
                if (!_finished) { _stale = true; _import = null; _assignment = null; }
                _status.Text = "执行已停止，请核对结果后重新读取或检查。";
            }
            finally { if (_cancel != null) { _cancel.Dispose(); _cancel = null; } _busy = false; UpdateActions(); }
        }
        private void UpdateActions()
        {
            if (_apply == null) return;
            bool locked = Frozen || _finished; bool edit = !_busy && !locked;
            _sourceKind.Enabled = _read.Enabled = !_busy; _sourcePick.Enabled = !_busy;
            _targetPick.Enabled = _mode.Enabled = edit;
            _customTarget.Enabled = !_busy && !_finished;
            _customTarget.Text = Frozen ? "分配已有零件" : "指定 PS 目标或分配已有零件";
            _undo.Enabled = CanEdit && _draft.CanUndo;
            _wrap.Enabled = CanEditTarget;
            _rightLegend.Text = _assignment == null ? "目标结构" : "分配预览";
            _assignmentPick.Enabled = !_busy && !_finished;
            _left.Enabled = !_busy; _right.Enabled = !_busy; _search.Enabled = !_busy;
            _modelFolder.Enabled = _browseDestination.Enabled = _documentFolder.Enabled = _hierarchyFolder.Enabled = edit;
            _noReduction.Enabled = !_busy && !_finished;
            var format = FormatOf(_catia?.DocumentPath);
            bool supportsVisibility = format == SourceFormat.ThreeDXml || format == SourceFormat.Step;
            _skipHidden.Visible = supportsVisibility;
            _skipHidden.Enabled = edit && IsCatia;
            _useModelName.Enabled = !_busy && !_finished && IsCatia;
            _check.Enabled = !_busy && !_finished && _source != null;
            bool ready = !_busy && !_stale && !_finished;
            bool catiaReady = ready && IsCatia && _import != null &&
                (_import.Stage == CatiaImportStage.Ready || _import.Stage == CatiaImportStage.TreeCreated);
            _create.Visible = IsCatia;
            _assign.Visible = IsCatia && _assignment != null;
            _create.Enabled = catiaReady && !_import.TreeBuilt && _import.Items.Any(c => c.Container && c.Existing == null);
            _assign.Enabled = catiaReady && _assignment != null && _assignment.Plan.Issues.Count == 0 &&
                _assignment.Plan.Changes.Any(c => !c.Container && c.Existing != null);
            _apply.Visible = _assignment == null;
            _apply.Enabled = IsCatia ? catiaReady && _assignment == null && _import.CanConvert :
                ready && _plan != null && _plan.HasChanges && _plan.Issues.Count == 0;
            _apply.Text = IsCatia ? "转换格式并导入" : "执行整理";
            _exportJt.Visible = supportsVisibility && _assignment == null;
            _exportJt.Enabled = catiaReady && _import.CanConvert;
        }
    }
}
