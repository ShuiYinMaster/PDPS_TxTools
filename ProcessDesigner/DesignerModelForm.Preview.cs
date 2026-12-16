using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using TxTools.CatiaPartTree;
using TxTools.CatiaPartTree.Core;
using TxTools.Common;
using TxTools.Common.TreeWorkflow;
using TxTools.ResourceImporter;

namespace TxTools.ProcessDesigner
{
    internal sealed partial class DesignerModelForm
    {
        private CojtFolderEdits _folderEdits;
        private readonly List<TreeNode> _placementNodes = new List<TreeNode>();
        private readonly Dictionary<string, ResourcePrototype> _resourceTypes =
            new Dictionary<string, ResourcePrototype>(StringComparer.OrdinalIgnoreCase);
        private ResourcePrototype[] _prototypeChoices = { ResourcePrototype.Default };
        private ImageList _previewImages;
        private ContextMenuStrip _prototypeMenu;
        private int _searchVersion;
        private readonly TextBox _search = new TextBox { Dock = DockStyle.Fill, AccessibleName = "检索目录" };
        private string[] _matches = Array.Empty<string>();
        private int _matchIndex;

        private void ConfigurePanes(Control source)
        {
            var tools = new TableLayoutPanel { ColumnCount = 3, Dock = DockStyle.Fill, Margin = Padding.Empty };
            tools.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            tools.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tools.Controls.Add(WorkflowUi.Label("检索目录"), 0, 0);
            tools.Controls.Add(_search, 1, 0);
            WorkflowUi.Button(tools, "下一处", NextMatch);
            _search.TextChanged += async (s, e) => await LocateFolder(_search.Text.Trim(), false);
            _search.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) NextMatch();
                else if (e.KeyCode == Keys.Escape) _search.Clear();
                else return;
                e.SuppressKeyPress = true;
            };
            _storage.Panel1.Controls.Add(Pane(_parts ? "来源装配" : "待导入文件",
                _parts ? "勾选零件，拖动调整层级，按 F2 改名。" : "添加或拖入文件，可框选并批量设置原型。", _sourceActions, source));
            _storage.Panel2.Controls.Add(Pane("系统库目录", "拖入模型分配目录，右键新建文件夹。", tools, _folders));
        }

        private static Control Pane(string title, string hint, Control tools, Control body)
        {
            var box = new GroupBox { Dock = DockStyle.Fill, Text = title, Padding = new Padding(8) };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(new Label { Text = hint, Dock = DockStyle.Fill, AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            layout.Controls.Add(tools, 0, 1);
            layout.Controls.Add(body, 0, 2);
            box.Controls.Add(layout);
            return box;
        }

        private async Task LocateFolder(string query, bool byPrototype)
        {
            int version = ++_searchVersion;
            _matches = Array.Empty<string>();
            if (_folders.Nodes.Count == 0 || query.Length == 0) return;
            string root = (string)_folders.Nodes[0].Tag;
            try
            {
                await Task.Delay(250);
                if (version != _searchVersion || IsDisposed || _work != null) return;
                var hits = await Task.Run(() => ResourceFolderSearch.Search(root, query, 200, out _));
                if (version != _searchVersion || IsDisposed || _work != null) return;
                if (byPrototype)
                {
                    if (hits.Count > 0 && hits[0].Score >= ResourceFolderSearch.AutoLocateScore)
                    {
                        SelectFolder(hits[0].Path);
                        _status.Text = "已定位匹配目录 " + hits[0].Relative + "，拖入文件后分配。";
                    }
                    return;
                }
                var drafts = WorkflowUi.Nodes(_folders.Nodes).Where(n => n.Tag is string && _folderEdits.IsDraft(n)
                    && n.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).Select(n => (string)n.Tag);
                _matches = drafts.Concat(hits.Select(hit => hit.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                _matchIndex = 0;
                if (_matches.Length == 0) _status.Text = "没有找到匹配目录。";
                else NextMatch();
            }
            catch (Exception ex) { if (!IsDisposed && version == _searchVersion) _status.Text = ex.GetBaseException().Message; }
        }

        private void NextMatch()
        {
            if (_matches.Length == 0) return;
            string path = _matches[_matchIndex];
            SelectFolder(path);
            _status.Text = $"目录 {_matchIndex + 1}/{_matches.Length}  {path}";
            _matchIndex = (_matchIndex + 1) % _matches.Length;
        }

        private void MapPartFolders(StructureNode node, string folder, Dictionary<string, string> folders)
        {
            if (!node.Include || (_skipHidden.Checked && _source.IsHidden(node.Key))) return;
            if (node.IsContainer && !node.SkipLevel)
                folder = Path.Combine(folder, CatiaLibraryDestination.FolderSegment(node.Label));
            if (_source.Parts.TryGetValue(node.Key, out var part) && !folders.ContainsKey(part.AssetKey))
                folders.Add(part.AssetKey, folder);
            foreach (var child in node.Children) MapPartFolders(child, folder, folders);
        }
        private ResourcePrototype DefaultPrototype =>
            _prototypeChoices.FirstOrDefault(type => type.Type == ResourcePrototype.BaseType) ?? ResourcePrototype.Default;

        private void LoadPreviewImages()
        {
            if (_parts)
            {
                _previewImages = StructureTreeImages.Create(DeviceDpi);
                _structure.ImageList = _previewImages;
            }
            else
            {
                try { _prototypeChoices = ResourcePrototype.ReadDesigner(TxApplication.ActiveDocument); }
                catch (Exception error) { _status.Text = "读取资源原型失败。" + error.GetBaseException().Message; }
                int size = Math.Max(16, (int)Math.Round(16 * DeviceDpi / 96.0));
                _previewImages = new ImageList { ImageSize = new Size(size, size), ColorDepth = ColorDepth.Depth32Bit };
                foreach (var type in _prototypeChoices) ResourcePrototypeImages.Add(_previewImages, type, Font.FontFamily);
                _files.SmallImageList = _previewImages;
                UpdateFolderDisplays();
            }
            CojtFolderTree.AddFolderImage(_previewImages);
            _folders.ImageList = _previewImages;
            Disposed += (sender, args) => { _prototypeMenu?.Dispose(); _previewImages.Dispose(); };
        }

        private void ShowPrototypeMenu(ListViewItem[] items, Point location)
        {
            if (_work != null || items.Length == 0 || _previewImages == null) return;
            _prototypeMenu?.Dispose();
            _prototypeMenu = new ContextMenuStrip { Font = FormUiKit.BaseFont, ImageScalingSize = _previewImages.ImageSize };
            foreach (var type in _prototypeChoices)
            {
                var option = new ToolStripMenuItem(type.Label, _previewImages.Images[type.Type]);
                option.Click += (sender, args) =>
                {
                    foreach (var item in items) _resourceTypes[(string)item.Tag] = type;
                    if (_search.TextLength == 0)
                        _ = LocateFolder(ResourceFolderSearch.PrototypeQuery(type.Label + " " + type.Type), true);
                    UpdateFolderDisplays();
                    RefreshFolderPreview();
                };
                _prototypeMenu.Items.Add(option);
            }
            _prototypeMenu.Show(location);
        }

        private void ConfigureFolderMenu()
        {
            _folderEdits = new CojtFolderEdits(_folders, () => _work == null, message => _status.Text = message, () =>
            {
                UpdateFolderDisplays();
                RefreshFolderPreview();
            });
        }

        private void SourceLabelEdited(object sender, NodeLabelEditEventArgs args)
        {
            args.CancelEdit = args.Label != null && string.IsNullOrWhiteSpace(args.Label);
            if (args.Label != null && !args.CancelEdit) BeginInvoke((Action)RefreshFolderPreview);
        }

        private void RefreshFolderPreview()
        {
            _folders.BeginUpdate();
            try
            {
                foreach (var node in _placementNodes) node.Remove();
                _placementNodes.Clear();
                if (_assignedFolders.Count == 0) return;
                if (_parts)
                {
                    var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (TreeNode node in _structure.Nodes) PreviewAssignedParts(node, shown);
                }
                else
                {
                    foreach (ListViewItem row in _files.Items)
                        AddPlacement((string)row.Tag, StructureEngine.Clean(row.Text), row.ImageKey, (string)row.Tag);
                }
            }
            finally { _folders.EndUpdate(); }
        }

        private void PreviewAssignedParts(TreeNode node, HashSet<string> shown)
        {
            if (!node.Checked) return;
            var source = (StructureNode)node.Tag;
            if (_skipHidden.Checked && _source.IsHidden(source.Key)) return;
            if (_source.Parts.TryGetValue(source.Key, out var part) && shown.Add(part.AssetKey))
                AddPlacement(part.AssetKey, string.IsNullOrWhiteSpace(source.PartNumber) ? StructureEngine.Clean(node.Text) : source.PartNumber,
                    "part", part.File);
            foreach (TreeNode child in node.Nodes) PreviewAssignedParts(child, shown);
        }

        private sealed class Placement
        {
            internal DesignerModelForm Owner;
            internal string Asset;
        }

        private void AddPlacement(string asset, string name, string image, string source)
        {
            if (!_assignedFolders.TryGetValue(asset, out var folder)) return;
            CojtFolderTree.Populate(folder, message => _status.Text = message);
            var node = new TreeNode(CatiaLibraryDestination.FolderSegment(name) + ".cojt")
            {
                Tag = new Placement { Owner = this, Asset = asset }, ImageKey = image, SelectedImageKey = image, ToolTipText = source
            };
            folder.Nodes.Add(node);
            _placementNodes.Add(node);
        }
    }
}
