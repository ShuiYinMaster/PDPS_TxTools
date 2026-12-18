using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using Newtonsoft.Json;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;
using TxTools.CrossEnvIO;
using TxTools.OpenResourceFolder;

namespace TxTools.ResourceLibrary
{
    internal sealed class Station
    {
        public string Name, Library;
        public List<Member> Members = new List<Member>();
        internal sealed class Member
        {
            public string Package;
            public double[] Pose;
        }
    }

    internal sealed partial class ResourceLibraryForm
    {
        private string StationDirectory()
        {
            EnsureProject();
            using (var sha = SHA256.Create())
                return Path.Combine(Home, "stations", BitConverter.ToString(sha.ComputeHash(
                    Encoding.UTF8.GetBytes(_projectRoot.TrimEnd('\\').ToUpperInvariant()))).Replace("-", ""));
        }

        private Dictionary<string, Station> Stations()
        {
            var data = new Dictionary<string, Station>();
            if (string.IsNullOrEmpty(_projectRoot)) return data;
            var folder = StationDirectory();
            if (Directory.Exists(folder))
                foreach (string path in Directory.EnumerateFiles(folder, "*.json"))
                {
                    var id = Path.GetFileNameWithoutExtension(path);
                    if (!Guid.TryParseExact(id, "N", out _)) continue;
                    var station = JsonConvert.DeserializeObject<Station>(File.ReadAllText(path));
                    if (station?.Members?.Count > 0 && string.Equals(station.Library, _projectRoot, StringComparison.OrdinalIgnoreCase))
                        data.Add(id, station);
                }
            return data;
        }

        private void ListStations() => Send(new { action = "stations", rows = Stations().Select(s =>
            new { id = s.Key, name = s.Value.Name, count = s.Value.Members.Count }) });

        private void SceneTool(string action, string id)
        {
            EnsureProject();
            Station template = null;
            if (action == "place" || action == "forgetStation")
            {
                if (!Stations().TryGetValue(id ?? "", out template)) throw new IOException("当前工程找不到该模板。");
                if (action == "forgetStation")
                {
                    File.Delete(Path.Combine(StationDirectory(), id + ".json"));
                    ListStations();
                    return;
                }
            }
            string folder = StationDirectory();
            var tool = new LibrarySceneForm(_document, _projectRoot, folder, template, action == "coverage");
            tool.FormClosed += (s, e) => { if (tool.Saved && !ClosedWindow) Send(new { action = "notice", text = "工位模板已保存，可在组合与工位中使用。" }); };
            tool.Show(this);
        }
    }

    internal sealed class LibrarySceneForm : PickAwareTxForm
    {
        private readonly TxDocument _document;
        private readonly long _generation = SceneUndoScope.DocumentGeneration;
        private readonly string _root, _folder;
        private readonly Station _template;
        private readonly bool _coverage;
        private readonly Size _design;
        private readonly TxObjGridCtrl _items, _obstacles;
        private readonly TxObjEditBoxCtrl _gun;
        private readonly TxFrameEditBoxCtrl _frame;
        private readonly TextBox _name;
        private readonly TextBox _report;
        private bool _scaled, _invalidFrame;
        internal bool Saved { get; private set; }

        internal LibrarySceneForm(TxDocument document, string root, string folder, Station template, bool coverage)
        {
            _document = document;
            _root = root;
            _folder = folder;
            _template = template;
            _coverage = coverage;
            bool capture = !coverage && template == null;
            _design = coverage ? new Size(790, 660) : new Size(620, capture ? 560 : 365);
            string action = coverage ? "逐点验证" : capture ? "保存工位模板" : "插入工位";
            FormUiKit.InitStandardForm(this, "资源库 · " + action, _design, _design, sizable: true);
            SemiModal = false;
            int grid = CrossEnvPickForm.NativeGridHeight(FormUiKit.BaseFont) + 26;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12),
                AutoScroll = true, ColumnCount = 2, RowCount = 7 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            foreach (var h in new[] { 50, 32, 35, 26, template == null ? grid : 0 })
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            Controls.Add(layout);
            void Wide(Control c, int row) { layout.Controls.Add(c, 0, row); layout.SetColumnSpan(c, 2); }
            Label Caption(string text) => new Label { Dock = DockStyle.Fill, Text = text, TextAlign = ContentAlignment.MiddleLeft };
            Wide(Caption("当前工程「" + document.CurrentStudy.Name + "」  " + (coverage ?
                "选取带 TCP 的焊钳、焊点与障碍物，按每个焊点的完整姿态验证临时副本。" :
                capture ? "选取项目库中的独立组件和工位基准。留空基准时采用世界坐标。" :
                "模板「" + template.Name + "」共 " + template.Members.Count + " 项。选择目标基准后插入到场景根节点，留空采用世界坐标。")), 0);
            if (coverage)
            {
                Wide(Caption("1   当前场景中的焊钳（采用当前开度，不移动原件）"), 1);
                _gun = new TxObjEditBoxCtrl { Dock = DockStyle.Top, ListenToPick = true };
                PickFocus.Wire(_gun);
                Wide(_gun, 2);
            }
            else
            {
                if (capture)
                {
                    layout.Controls.Add(Caption("1   模板名称"), 0, 1);
                    _name = new TextBox { Dock = DockStyle.Fill, MaxLength = 64 };
                    layout.Controls.Add(_name, 1, 1);
                }
                else Wide(Caption("1   目标工位基准"), 1);
                _frame = new TxFrameEditBoxCtrl { Dock = DockStyle.Top, Height = 28 };
                PickFocus.Wire(_frame);
                _frame.ValidFrameSet += (s, e) => _invalidFrame = false;
                _frame.InvalidFrameSet += (s, e) => _invalidFrame = true;
                if (capture)
                {
                    layout.Controls.Add(Caption("2   工位基准"), 0, 2);
                    layout.Controls.Add(_frame, 1, 2);
                }
                else Wide(_frame, 2);
            }
            TxObjGridCtrl Grid()
            {
                var g = new TxObjGridCtrl { Dock = DockStyle.Fill, Font = FormUiKit.BaseFont,
                    MinimumSize = new Size(0, grid - 6), ListenToPick = true, EnableMultipleSelection = true,
                    EnableRecurringObjects = false, Objects = new TxObjectList() };
                PickFocus.Wire(g);
                return g;
            }
            if (template == null)
            {
                _items = Grid();
                if (coverage)
                {
                    _obstacles = Grid();
                    layout.Controls.Add(Caption("2   焊点或焊接位置操作"), 0, 3);
                    layout.Controls.Add(Caption("3   障碍物（不含焊钳自身）"), 1, 3);
                    layout.Controls.Add(_items, 0, 4);
                    layout.Controls.Add(_obstacles, 1, 4);
                }
                else { Wide(Caption("3   工位组件（项目库 COJT）"), 3); Wide(_items, 4); }
            }
            _report = new TextBox { Multiline = true, Dock = DockStyle.Fill, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Text = coverage ? "仅核对静态姿态与所选障碍物。接触按干涉处理，未校验机器人可达性及运动路径。" :
                    capture ? "保存组件的相对位姿和库内路径，不复制模型或操作。" : string.Join(Environment.NewLine, template.Members.Select(m => m.Package)) };
            Wide(_report, 5);
            var run = FormUiKit.MkFuncButton(action, FormUiKit.Theme.BtnPrimary);
            run.Anchor = AnchorStyles.Right;
            run.Click += (s, e) =>
            {
                try
                {
                    run.Enabled = false;
                    if (_generation != SceneUndoScope.DocumentGeneration || !Equals(_document, TxApplication.ActiveDocument) ||
                        !string.Equals(_root, TxApplication.SystemRootDirectory, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("当前工程已切换，请重新打开此窗口。");
                    if (_coverage) CheckSpots();
                    else
                    {
                        if (_invalidFrame) throw new InvalidOperationException("请重新选择有效的基准坐标。");
                        var origin = _frame.GetLocation() ?? new TxTransformation();
                        if (_template == null) Capture(origin); else Place(origin);
                        Close();
                    }
                }
                catch (Exception ex) { _report.Text = ex.GetBaseException().Message; }
                finally { if (!IsDisposed) run.Enabled = true; }
            };
            Wide(run, 6);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, _design);
            foreach (var g in new[] { _items, _obstacles })
                if (g != null) g.MinimumSize = new Size(0, CrossEnvPickForm.NativeGridHeight(g.Font, DeviceDpi));
        }

        private static IEnumerable<ITxObject> Picked(TxObjGridCtrl grid)
        {
            if (grid.Count == 0) throw new InvalidOperationException("请完成所有对象拾取。");
            for (int i = 0; i < grid.Count; i++)
            {
                var obj = grid.GetObject(i) as ITxObject;
                if (obj == null || !obj.IsValid()) throw new InvalidOperationException("所选对象已失效。");
                yield return obj;
            }
        }

        private void Capture(TxTransformation origin)
        {
            var station = new Station { Name = _name.Text.Trim(), Library = _root };
            if (station.Name.Length == 0) throw new InvalidOperationException("请填写模板名称。");
            foreach (var obj in Picked(_items))
            {
                if (!(obj is ITxComponent) || !(obj is ITxLocatableObject loc)) throw new IOException("请选择独立组件：" + obj.Name);
                var file = OpenResourceFolderCmd.TryResolveStoragePath(obj);
                if (string.IsNullOrEmpty(file) || !Path.IsPathRooted(file)) throw new IOException("未找到已保存的 COJT：" + obj.Name);
                if (file.EndsWith(".jt", StringComparison.OrdinalIgnoreCase)) file = Path.GetDirectoryName(file);
                file = Path.GetFullPath(file).TrimEnd('\\');
                LibraryInsertion.CheckDestination(file, _root, true);
                if (!Directory.Exists(file)) throw new DirectoryNotFoundException(file);
                station.Members.Add(new Station.Member { Package = CojtTransfer.RelativeToRoot(file, _root),
                    Pose = TxMath.WorldValues(origin.Inverse * loc.AbsoluteLocation) });
            }
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".json"), JsonConvert.SerializeObject(station));
            Saved = true;
        }

        private void Place(TxTransformation origin)
        {
            var paths = _template.Members.Select(m => Path.GetFullPath(Path.Combine(_root, m.Package))).ToArray();
            var poses = _template.Members.Select(m => origin * TxMath.FromWorldValues(m.Pose)).ToArray();
            foreach (string path in paths)
            {
                LibraryInsertion.CheckDestination(path, _root, true);
                if (!Directory.Exists(path)) throw new DirectoryNotFoundException("模板组件已移动：" + path);
            }
            using (var undo = SceneUndoScope.Begin(_document, "资源库 · 插入工位模板"))
            {
                try
                {
                    var loaded = ComponentIO.LoadCojts(paths, _root, i => undo.EnsureDocument(), allowRoot: true);
                    for (int i = 0; i < paths.Length; i++)
                    {
                        ComponentIO.VerifyLoadedCojt(loaded[i], paths[i], _root);
                        ((ITxLocatableObject)loaded[i].Instance).AbsoluteLocation = poses[i];
                    }
                }
                catch (Exception ex) { throw new IOException("可能已插入部分组件，请核对场景，必要时执行撤销。" + ex.GetBaseException().Message); }
            }
        }

        private void CheckSpots()
        {
            var gun = _gun.Object as TxGun;
            if (gun == null || !gun.IsValid() || gun.TCPF == null) throw new InvalidOperationException("请选择已定义 TCP 的焊钳。");
            var points = Picked(_items).ToArray();
            var obstacles = new TxObjectList();
            foreach (var o in Picked(_obstacles))
            {
                if (o.Id == gun.Id || !(o is ITxLocatableObject)) throw new InvalidOperationException("请选择有效障碍物，排除原焊钳。");
                obstacles.Add(o);
            }
            if (points.Any(p => !(p is TxWeldPoint || p is TxWeldLocationOperation) || !(p is ITxLocatableObject)))
                throw new InvalidOperationException("请仅选择具有位姿的焊点或焊接位置操作。");
            var report = new StringBuilder();
            int clear = 0, blocked = 0;
            var query = new TxCollisionQueryParams { Mode = TxCollisionQueryParams.TxCollisionQueryMode.All,
                UseAllowedPenetration = false, UseNearMiss = false, UsePredefinedAllowedPairs = false, StopQueryAfterFirstCollision = false };
            var source = new TxObjectList(); source.Add(gun);
            using (var undo = SceneUndoScope.Begin(_document, "资源库 · 焊钳静态验证"))
            {
                var copies = ((ITxObjectCollection)_document.PhysicalRoot).Paste(source);
                try
                {
                    if (copies == null || copies.Count != 1 || !(copies[0] is TxGun probe) || probe.Id == gun.Id || probe.TCPF == null)
                        throw new InvalidOperationException("无法创建独立的焊钳验证副本。");
                    var offset = probe.TCPF.AbsoluteLocation.Inverse * probe.AbsoluteLocation;
                    foreach (var point in points)
                    {
                        undo.EnsureDocument();
                        try
                        {
                            var target = ((ITxLocatableObject)point).AbsoluteLocation;
                            probe.AbsoluteLocation = target * offset;
                            var actual = TxMath.WorldValues(probe.TCPF.AbsoluteLocation);
                            if (!TxMath.WorldValues(target).Zip(actual, (a,b) => Math.Abs(a-b) <= 1e-5).All(ok => ok))
                                throw new InvalidOperationException("焊钳副本 TCP 未到达目标姿态");
                            var states = _document.CollisionRoot.GetCollidingObjectsFromLists(copies, obstacles, query)?.States;
                            bool unknown = states == null;
                            string hit = null;
                            if (states != null) foreach (TxCollisionState state in states)
                            {
                                if (state.Type == TxCollisionState.TxCollisionStateType.Unchecked) unknown = true;
                                if (state.Type == TxCollisionState.TxCollisionStateType.Collision || state.Type == TxCollisionState.TxCollisionStateType.Contact)
                                {
                                    hit = state.FirstObject?.Name + " / " + state.SecondObject?.Name;
                                    break;
                                }
                            }
                            if (hit != null) blocked++;
                            else if (!unknown) clear++;
                            report.AppendLine(point.Name + "   " + (hit != null ? "干涉 · " + hit : unknown ? "未验证" : "无干涉"));
                        }
                        catch (Exception ex) { report.AppendLine(point.Name + "   未验证 · " + ex.GetBaseException().Message); }
                    }
                }
                finally
                {
                    undo.EnsureDocument();
                    if (copies != null) foreach (ITxObject obj in copies)
                        if (obj.Id != gun.Id && obj.IsValid()) obj.Delete();
                }
            }
            _report.Text = $"{gun.Name}   静态无干涉覆盖率 {clear}/{points.Length} · {(double)clear / points.Length:P1}   干涉 {blocked}   未验证 {points.Length-clear-blocked}\r\n" +
                "仅当前开度及所选障碍物，不含机器人可达性和路径。\r\n" + report;
        }
    }
}
