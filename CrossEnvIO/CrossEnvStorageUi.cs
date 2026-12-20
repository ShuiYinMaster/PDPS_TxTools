using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;
using TxTools.Common;
using TxTools.Common.TreeWorkflow;
using TxTools.ResourceImporter;

namespace TxTools.CrossEnvIO
{
    public partial class CrossEnvIOForm
    {
        private ListView _storageSources;
        private ImageList _storageImages;
        private const string StorageDragFormat="TxTools.CrossEnvIO.Storage";
        private string[] _dragKeys;
        private DragDropEffects _dragEffect;
        private TreeView _libraryTree;
        private Label _allocationStatus, _filesTitle, _foldersTitle, _folderHint;
        private TextBox _folderSearch;
        private ListBox _folderResults;
        private Button _refreshFolders;
        private readonly Dictionary<string,TreeNode> _folderNodes = new Dictionary<string,TreeNode>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string,TreeNode> _placements = new Dictionary<string,TreeNode>();
        private bool _storageRefreshing;
        private MeasuredColumn _storageAdvanced;
        private CheckBox _advancedStorageToggle;
        private SplitContainer _storageSplit;
        private Button _assignButton,_sameTypeButton,_clearAssignmentButton;
        private readonly List<string> _libraryDirectories=new List<string>();

        private DataGridView CreatePreviewGrid()
        {
            var grid = new DataGridView
            {
                ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, Font = Font,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BorderStyle = BorderStyle.FixedSingle, BackgroundColor = FormUiKit.CardBack,
                GridColor = FormUiKit.Theme.BtnBorder, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                EnableHeadersVisualStyles = false, ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
                ColumnHeadersHeight = Math.Max(ScaleUi(28), Font.Height + ScaleUi(8)),
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing
            };
            grid.RowTemplate.Height = Math.Max(ScaleUi(26), Font.Height + ScaleUi(6));
            grid.ColumnHeadersDefaultCellStyle.BackColor = grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = FormUiKit.Theme.GridHeader;
            grid.ColumnHeadersDefaultCellStyle.Font = FormUiKit.BoldFont;
            grid.DefaultCellStyle.SelectionBackColor = Accent;
            grid.DefaultCellStyle.SelectionForeColor = Color.White;
            grid.AlternatingRowsDefaultCellStyle.BackColor = FormUiKit.Theme.GridAlt;
            return grid;
        }

        private static Control StoragePane(Label title, Control tools, Control content, Label hint)
        {
            var pane = new TableLayoutPanel { Dock=DockStyle.Fill, ColumnCount=1, RowCount=4, Margin=Padding.Empty };
            pane.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            pane.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            pane.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            pane.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            pane.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            title.ForeColor = Accent;
            title.Margin = new Padding(0, 4, 0, 4);
            tools.Dock = content.Dock = DockStyle.Fill;
            tools.Margin = new Padding(0,0,0,5);
            content.Margin = Padding.Empty;
            hint.AutoSize = false;
            hint.Dock = DockStyle.Fill;
            hint.AutoEllipsis = true;
            hint.UseMnemonic = false;
            hint.Height = hint.Font.Height + 6;
            hint.TextAlign = ContentAlignment.MiddleLeft;
            hint.ForeColor = FormUiKit.Theme.TextDim;
            hint.Margin = new Padding(0,3,0,0);
            pane.Controls.Add(title,0,0);
            pane.Controls.Add(tools,0,1);
            pane.Controls.Add(content,0,2);
            pane.Controls.Add(hint,0,3);
            return pane;
        }

        private void BuildStorageBrowser(MeasuredColumn page)
        {
            _storageSplit = new SplitContainer
            {
                Width=728, Height=320, SplitterWidth=10, SplitterDistance=395,
                Panel1MinSize=184, Panel2MinSize=184, Margin=Padding.Empty
            };
            int iconSize=ScaleUi(18);
            _storageImages=new ImageList { ImageSize=new Size(iconSize,iconSize), ColorDepth=ColorDepth.Depth32Bit };
            _ = _storageImages.Handle;
            CojtFolderTree.AddFolderImage(_storageImages);
            Disposed+=(s,e)=>_storageImages.Dispose();

            _storageSources=new ListView
            {
                View=View.Details, MultiSelect=true, FullRowSelect=true, HideSelection=false,
                ShowItemToolTips=true, HeaderStyle=ColumnHeaderStyle.Nonclickable, Font=Font,
                BorderStyle=BorderStyle.FixedSingle, SmallImageList=_storageImages, AccessibleName="本端模型文件"
            };
            _storageSources.Columns.Add("文件名");
            _storageSources.Columns.Add("类型");
            _storageSources.ClientSizeChanged+=(s,e)=>SizeStorageColumns();
            _storageSources.SelectedIndexChanged+=(s,e)=>
            {
                if(_storageRefreshing)return;
                if(_storageSources.SelectedItems.Count==1 && _storageSources.SelectedItems[0].Tag is TransferPackage item)
                    _package.SelectedIndex=_plan.Packages.IndexOf(item);
                UpdateStorageActions();
            };
            _storageSources.KeyDown+=(s,e)=>
            {
                if(e.Control && e.KeyCode==Keys.A)
                {
                    _storageRefreshing=true;
                    _storageSources.BeginUpdate();
                    try
                    {
                        foreach(ListViewItem row in _storageSources.Items) row.Selected=row.Tag is TransferPackage;
                    }
                    finally { _storageSources.EndUpdate(); _storageRefreshing=false; }
                    UpdateStorageActions();
                }
                else if(e.KeyCode==Keys.Enter) RevealPlacement();
                else return;
                e.Handled=e.SuppressKeyPress=true;
            };
            _storageSources.DoubleClick+=(s,e)=>RevealPlacement();
            _storageSources.MouseClick+=(s,e)=>
            {
                if(e.Button==MouseButtons.Right && _storageSources.GetItemAt(e.X,e.Y)?.Tag is TransferPackage package)
                    ShowFolderChoices(package,e.Location);
            };
            _storageSources.ItemDrag+=(s,e)=>
            {
                if(e.Button==MouseButtons.Left && e.Item is ListViewItem row && row.Tag is TransferPackage)
                    StartStorageDrag(_storageSources,SelectedStorageKeys(),DragDropEffects.Copy);
            };
            _libraryTree=new TreeView
            {
                Dock=DockStyle.Fill, AllowDrop=true, HideSelection=false, Font=Font, ShowNodeToolTips=true,
                ImageList=_storageImages, ImageKey=CojtFolderTree.FolderImage, SelectedImageKey=CojtFolderTree.FolderImage,
                BorderStyle=BorderStyle.FixedSingle, ItemHeight=Math.Max(ScaleUi(23),Font.Height+4), AccessibleName="接收库目录"
            };
            _libraryTree.AfterSelect+=(s,e)=>
            {
                if(!_storageRefreshing && e.Node.Tag is ListViewItem row && row.ListView==_storageSources)
                {
                    _storageSources.SelectedItems.Clear();
                    row.Selected=row.Focused=true;
                    row.EnsureVisible();
                }
                UpdateStorageActions();
            };
            _libraryTree.ItemDrag+=(s,e)=>
            {
                if(e.Button!=MouseButtons.Left || !(e.Item is TreeNode node) ||
                    !(node.Tag is ListViewItem row) || !(row.Tag is TransferPackage item))return;
                _libraryTree.SelectedNode=node;
                StartStorageDrag(_libraryTree,new[]{item.Key},DragDropEffects.Move);
            };
            WorkflowUi.EnableDragScrolling(_libraryTree);
            _libraryTree.DragEnter+=StorageDragOver;
            _libraryTree.DragOver+=StorageDragOver;
            _libraryTree.DragDrop+=(s,e)=>
            {
                string folder=StorageDropFolder(e);
                if(folder==null)return;
                try { AssignStorage(_dragKeys,folder,false); }
                catch(Exception ex){ShowFailure(ex);}
            };
            _filesTitle=Caption("本端模型文件",true);
            _foldersTitle=Caption("接收库目录",true);
            _folderHint=Caption("选择接收工程后加载目录");
            var actions=Row();
            _sameTypeButton=Btn(actions,"同分类分配",()=>AssignToSelectedFolder(true));
            _sameTypeButton.AccessibleDescription="按相同源目录或明确的设备分类批量分配，避免把所有普通组件归为一类。";
            _clearAssignmentButton=Btn(actions,"清除分配",()=>
            {
                if(_plan==null)return;var keys=new HashSet<string>(SelectedStorageKeys());
                foreach(var p in _plan.Packages.Where(p=>keys.Contains(p.Key)))p.OverrideDirectory=null;
                InvalidatePlan();ShowPackage();
            },100);
            _storageSplit.Panel1.Controls.Add(StoragePane(_filesTitle,actions,_storageSources,Caption("从空白处拖动框选，双击定位。")));
            var tools = new TableLayoutPanel { ColumnCount=2,RowCount=1,AutoSize=true };
            tools.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            _assignButton=Btn(tools,"分配到所选目录",()=>AssignToSelectedFolder(false));
            if(_assignButton is FormUiKit.FlatColorButton assign)
            {
                assign.BgColor=Color.FromArgb(222,242,245);
                assign.ForeColor=Accent;
            }
            var browser=BuildFolderSearch(tools);
            _storageSplit.Panel2.Controls.Add(StoragePane(_foldersTitle,tools,browser,_folderHint));
            page.Controls.Add(_storageSplit);
            _allocationStatus=Caption("尚未选择模型对象。");
            page.Controls.Add(_allocationStatus);
        }
        private void SizeStorageColumns()
        {
            // Leave a strip of blank list space for native marquee selection, even on a full page.
            int width=Math.Max(100,_storageSources.ClientSize.Width-ScaleUi(24));
            _storageSources.Columns[0].Width=width*65/100;
            _storageSources.Columns[1].Width=width-_storageSources.Columns[0].Width;
        }

        private void RevealPlacement()
        {
            if(_storageSources.SelectedItems.Count!=1 || !(_storageSources.SelectedItems[0].Tag is TransferPackage item))return;
            if(_placements.TryGetValue(item.Key,out var node))
            {
                _folderSearch.Clear();
                node.EnsureVisible();
                _libraryTree.SelectedNode=node;
            }
            else ShowFolderChoices(item,_storageSources.SelectedItems[0].Bounds.Location);
        }

        private void ShowFolderChoices(TransferPackage item,Point location)
        {
            if(_busy || _uncertain || _sourceDirty || _description==null || item.Conflict==TransferConflict.Skip)return;
            var plan=_plan;
            string scope=ReceiverScope(_confirmedPid,_description);
            IEnumerable<string> candidates=Array.Empty<string>();
            if(plan.Placement==TransferPlacement.Automatic)
                candidates=TransferDirectoryMatcher.Candidates(item,plan.LibraryDirectories,out _);
            else if(plan.Placement==TransferPlacement.ByType)
                candidates=plan.Categories().Where(c=>item.Types.ContainsKey(c.Key))
                    .Select(c=>plan.TypeDirectories.TryGetValue(c.Key,out var path) && !string.IsNullOrWhiteSpace(path)?path:plan.DefaultDirectory);
            var options=candidates.Where(p=>!string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(options.Length==0)return;
            var choices=new ContextMenuStrip();
            choices.Closed+=(s,e)=>choices.Dispose();
            foreach(string directory in options)
                choices.Items.Add(directory.Replace("&","&&"),null,(s,e)=>
                {
                    if(_sourceDirty || plan!=_plan || scope!=ReceiverScope(_confirmedPid,_description))return;
                    try { AssignStorage(new[]{item.Key},directory,false); }
                    catch(Exception ex){ShowFailure(ex);}
                });
            choices.Show(_storageSources,location);
        }

        private void StartStorageDrag(Control source,string[] keys,DragDropEffects effect)
        {
            if(keys.Length==0 || _busy || _uncertain || _sourceDirty || _description==null)return;
            _dragKeys=keys;
            _dragEffect=effect;
            try { source.DoDragDrop(new DataObject(StorageDragFormat,StorageDragFormat),effect); }
            finally { _dragKeys=null; _dragEffect=DragDropEffects.None; }
        }

        private string StorageDropFolder(DragEventArgs e)
        {
            if(_dragKeys==null || _busy || _uncertain || _sourceDirty || !e.Data.GetDataPresent(StorageDragFormat))return null;
            // Dropping onto a preview uses its parent, never the .cojt package itself.
            var node=CojtFolderTree.At(_libraryTree,e);
            return node?.Tag is string folder && folder!="." ? folder : null;
        }

        private void StorageDragOver(object sender,DragEventArgs e)
        {
            string folder=StorageDropFolder(e);
            e.Effect=folder==null?DragDropEffects.None:_dragEffect;
            if(folder!=null)_libraryTree.SelectedNode=_folderNodes[folder];
        }

        [DllImport("user32.dll", CharSet=CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr parameter, string text);

        private Control BuildFolderSearch(TableLayoutPanel tools)
        {
            _folderSearch = FormUiKit.MkTextBox("",120);
            _folderSearch.AccessibleName = "搜索接收库目录";
            _folderSearch.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            _folderSearch.Margin = new Padding(2,0,0,0);
            _folderSearch.HandleCreated += (s,e) => SendMessage(_folderSearch.Handle,0x1501,(IntPtr)1,"搜索目录…");
            tools.Controls.Add(_folderSearch,1,0);
            var browser = new Panel();
            _folderResults = new ListBox
            {
                Dock=DockStyle.Fill, IntegralHeight=false, HorizontalScrollbar=true, Visible=false,
                BorderStyle=BorderStyle.FixedSingle, Font=Font, AccessibleName="匹配的接收库路径"
            };
            browser.Controls.Add(_folderResults);
            browser.Controls.Add(_libraryTree);
            _folderSearch.TextChanged += (s,e) => FilterFolders();
            _folderResults.MouseClick += (s,e) =>
            {
                if(e.Button==MouseButtons.Left && _folderResults.IndexFromPoint(e.Location)>=0) LocateFolder();
            };
            _folderSearch.KeyDown += FolderSearchKeyDown;
            _folderResults.KeyDown += FolderSearchKeyDown;
            return browser;
        }

        private void FilterFolders()
        {
            string query = _folderSearch.Text.Trim().Replace('/','\\');
            _folderResults.BeginUpdate();
            try
            {
                _folderResults.Items.Clear();
                if (query.Length > 0)
                {
                    // Only search the receiver snapshot, never enumerate a remote path locally.
                    var matches = _folderNodes.Keys.Where(p => p!="." && p.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0)
                        .OrderByDescending(p => Path.GetFileName(p).IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0)
                        .ThenBy(p => p,StringComparer.CurrentCultureIgnoreCase);
                    _folderResults.Items.AddRange(matches.ToArray());
                    if (_folderResults.Items.Count>0) _folderResults.SelectedIndex=0;
                }
            }
            finally { _folderResults.EndUpdate(); }
            _folderResults.Visible = query.Length>0;
            _libraryTree.Visible = query.Length==0;
            UpdateStorageActions();
        }

        private void FolderSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode==Keys.Escape && _folderSearch.TextLength>0) _folderSearch.Clear();
            else if (e.KeyCode==Keys.Enter) LocateFolder();
            else if (sender==_folderSearch && e.KeyCode==Keys.Down && _folderResults.Items.Count>0) _folderResults.Focus();
            else return;
            e.SuppressKeyPress=true;
        }

        private void LocateFolder()
        {
            if (!(_folderResults.SelectedItem is string path) || !_folderNodes.TryGetValue(path,out var node)) return;
            _folderSearch.Clear();
            _libraryTree.SelectedNode=node;
            node.EnsureVisible();
            _libraryTree.Focus();
        }

        private string[] SelectedStorageKeys()=>_storageSources.SelectedItems.Cast<ListViewItem>()
            .Select(row=>row.Tag as TransferPackage).Where(p=>p!=null&&p.Conflict!=TransferConflict.Skip).Select(p=>p.Key).ToArray();
        private void UpdateStorageActions()
        {
            if(_assignButton==null||_storageRefreshing)return;
            var keys=new HashSet<string>(SelectedStorageKeys());
            bool ready=!_busy&&!_uncertain&&!_sourceDirty&&_plan!=null&&keys.Count>0;
            bool searching=_folderSearch.Text.Trim().Length>0;
            string folder=_libraryTree.SelectedNode?.Tag as string;
            _assignButton.Enabled=_sameTypeButton.Enabled=ready&&!searching&&folder!=null&&folder!=".";
            _clearAssignmentButton.Enabled=ready&&_plan.Packages.Any(p=>!string.IsNullOrWhiteSpace(p.OverrideDirectory)&&keys.Contains(p.Key));
            _filesTitle.Text=keys.Count==0?"本端模型文件":"本端模型文件 · 已选 "+keys.Count;
            _foldersTitle.Text=_folderNodes.Count<=1?"接收库目录":"接收库目录 · "+(_folderNodes.Count-1);
            _folderSearch.Enabled=_folderNodes.Count>1;
            _folderHint.Text=searching ? (_folderResults.Items.Count==0?"未找到匹配目录":_folderResults.Items.Count+" 项匹配 · 回车定位")
                : _description==null?"选择接收工程后加载目录"
                : _folderNodes.Count==1?"接收库中未找到子目录"
                : _libraryTree.SelectedNode?.Tag is ListViewItem ? "计划中的文件，可拖到其他目录"
                : folder==null||folder=="."?"请选择库内子目录":folder;
        }
        private bool IsStorageSubfolder(string folder)
        {
            try
            {
                if(_description==null)return false;
                string root=(string)_description["systemRoot"],directory=TransferPaths.Destination(root,folder);
                LibraryInsertion.CheckDestination(Path.Combine(directory,"model.cojt"),root);
                return true;
            }
            catch{return false;}
        }
        private static string PackageType(TransferPackage package)=>string.Join(" / ",package.Types.Where(p=>p.Key.StartsWith("Tecnomatix.",StringComparison.Ordinal)).Select(p=>p.Value).Distinct());
        private ListViewItem AddStorageRow(string name,string type,string hint,TransferPackage package=null)
        {
            var row=new ListViewItem(new[]{name,type}) { Tag=package,ToolTipText=hint };
            if(package!=null)
            {
                string icon=package.Prototype?.Type;
                if(string.IsNullOrWhiteSpace(icon))
                    icon=package.Types.Keys.FirstOrDefault(k=>k.StartsWith("planning:",StringComparison.Ordinal))?.Substring("planning:".Length);
                if(string.IsNullOrWhiteSpace(icon))icon=ResourcePrototype.BaseType;
                if(!_storageImages.Images.ContainsKey(icon))ResourcePrototypeImages.Add(_storageImages,icon,Font.FontFamily);
                row.ImageKey=icon;
            }
            else row.ForeColor=FormUiKit.Theme.StatusWarn;
            _storageSources.Items.Add(row);
            return row;
        }

        private void RefreshStorageSources()
        {
            if(_storageSources==null)return;
            var selected=new HashSet<string>(SelectedStorageKeys());
            var focused=(_storageSources.FocusedItem?.Tag as TransferPackage)?.Key;
            _storageRefreshing=true;
            _storageSources.BeginUpdate();
            _libraryTree.BeginUpdate();
            try
            {
                if(_libraryTree.SelectedNode?.Tag is ListViewItem)_libraryTree.SelectedNode=_libraryTree.SelectedNode.Parent;
                foreach(var node in _placements.Values)node.Remove();
                _placements.Clear();
                _storageSources.Items.Clear();
                if(_sourceDirty&&!_sourceFromFile)
                {
                    try
                    {
                        foreach(var item in ReadSceneSelection())
                            AddStorageRow(item.Name,item.GetType().Name,_sourceCaptureError??"正在读取原生选取内容，完成后显示实际模型文件。");
                    }
                    catch(Exception ex){_allocationStatus.Text="无法读取选取内容："+ex.Message;return;}
                    _allocationStatus.Text=_storageSources.Items.Count==0?"尚未选择模型对象。":_sourceCaptureError==null?"正在识别选取对象的模型文件…":"识别未完成，已保留选取项；原因见第三步。";
                    return;
                }
                if(_plan==null){_allocationStatus.Text="尚未选择模型对象。";return;}
                int pending=0,manual=0;
                foreach(var package in _plan.Packages)
                {
                    string folder=null,issue=null;
                    bool skip=package.Conflict==TransferConflict.Skip;
                    try
                    {
                        folder=skip?"已跳过":_plan.DirectoryFor(package);
                        if(!skip && (string.IsNullOrWhiteSpace(folder)||folder=="."))issue="请选择库内子目录。";
                    }
                    catch(Exception ex){issue=ex.Message;}
                    bool assigned=!string.IsNullOrWhiteSpace(package.OverrideDirectory);
                    string basis=assigned?"手动分配":_plan.Placement==TransferPlacement.Automatic?"自动匹配":"高级目录规则";
                    string status=skip?"已跳过":issue!=null?"待分配":"";
                    string type=PackageType(package);
                    if(status.Length>0)type=type.Length==0?status:type+" · "+status;
                    string target=skip?"高级规则中已跳过":issue??(basis+" → "+folder);
                    var row=AddStorageRow(package.Name,type,package.Source+"\n场景实例："+package.Instances+"\n"+target,package);
                    if(skip)row.ForeColor=SystemColors.GrayText;
                    else if(issue!=null){pending++;row.ForeColor=FormUiKit.Theme.StatusWarn;}
                    else
                    {
                        if(assigned){manual++;row.ForeColor=Accent;}
                        AddPlacement(row,package,folder);
                    }
                }
                if(_plan.Kind=="model")
                {
                    TransferTable table;
                    try{table=TransferTable.Read(_plan.DataFile);}
                    catch(Exception ex){_allocationStatus.Text="数据快照无法读取，请重新检查或打开数据文件。";_storageSources.AccessibleDescription=ex.Message;return;}
                    foreach(var row in table.Rows.Where(r=>string.IsNullOrWhiteSpace(table.Value(r,"COJT"))))
                    {
                        string type=table.Value(row,"Type");
                        if(type=="TxCompoundResource"||type=="TxCompoundPart"||type.Contains("PhysicalRoot"))continue;
                        AddStorageRow(table.Value(row,"Name"),type+" · 无库文件","此对象没有可读取的 .cojt 库引用。请核对源端存储状态，无法将其作为文件包拖放。");
                    }
                }
                _allocationStatus.Text=_plan.Packages.Count>0?$"模型文件 {_plan.Packages.Count}    ·    手动分配 {manual}    ·    待分配 {pending}"
                    :_storageSources.Items.Count>0?"选取对象没有可读的库文件，请核对源端存储状态。":"当前范围仅有结构节点，无模型文件需要分配。";
            }
            finally
            {
                _libraryTree.EndUpdate();
                _storageSources.EndUpdate();
                foreach(ListViewItem row in _storageSources.Items)
                {
                    if(!(row.Tag is TransferPackage package))continue;
                    if(_plan.Packages.Count==1||selected.Contains(package.Key))row.Selected=true;
                    if(package.Key==focused){row.Focused=true;row.EnsureVisible();}
                }
                _storageRefreshing=false;
                UpdateStorageActions();
            }
        }
        private string LibraryRelativePath(string folder)
        {
            string relative=folder.Replace('/','\\').TrimEnd('\\');
            string root=((string)_description["systemRoot"]??"").Replace('/','\\').TrimEnd('\\')+"\\";
            return relative.StartsWith(root,StringComparison.OrdinalIgnoreCase)?relative.Substring(root.Length):relative;
        }
        private void AddPlacement(ListViewItem row,TransferPackage package,string folder)
        {
            if(_description==null)return;
            string relative=LibraryRelativePath(folder);
            if(relative=="."||!_folderNodes.TryGetValue(relative,out var parent))return;
            string name=string.IsNullOrWhiteSpace(package.TargetName)?package.Name:package.TargetName;
            var node=new TreeNode(name)
            {
                Tag=row, ForeColor=Accent, ImageKey=row.ImageKey, SelectedImageKey=row.ImageKey,
                ToolTipText="计划存放 · "+relative+"\n"+package.Source+"\n拖动可更改目录"
            };
            parent.Nodes.Add(node);
            _placements[package.Key]=node;
        }
        private void AssignToSelectedFolder(bool sameType)
        {
            if(SelectedStorageKeys().Length==0){_allocationStatus.Text="先在本端模型文件列表中选中可分配的文件。";return;}
            if(!(_libraryTree.SelectedNode?.Tag is string folder))throw new InvalidOperationException("请先在右侧选择接收库文件夹。");
            AssignStorage(SelectedStorageKeys(),folder,sameType);
        }
        private void AssignStorage(string[] keys,string folder,bool sameType)
        {
            if(_busy||_uncertain)return;
            NeedPlan();if(_description==null)throw new InvalidOperationException("正在读取接收工程，请稍候再分配。");
            if(!IsStorageSubfolder(folder)){_allocationStatus.Text="模型不能存放在库根；请展开右侧目录，选择库内子文件夹。";return;}
            var requested=new HashSet<string>(keys);
            var selected=_plan.Packages.Where(p=>p.Conflict!=TransferConflict.Skip&&requested.Contains(p.Key)).ToArray();
            if(selected.Length==0){_allocationStatus.Text="先在本端模型文件列表中选中可分配的文件。";return;}
            TransferPaths.Destination((string)_description["systemRoot"],folder);
            var categories=new HashSet<string>(selected.Select(TransferDirectoryMatcher.Association).Where(k=>k!=null),StringComparer.OrdinalIgnoreCase);
            var assigned=sameType?_plan.Packages.Where(p=>p.Conflict!=TransferConflict.Skip&&(requested.Contains(p.Key)||categories.Contains(TransferDirectoryMatcher.Association(p)??""))).ToArray():selected;
            foreach(var package in assigned)package.OverrideDirectory=folder;
            InvalidatePlan();ShowPackage();
            if(_folderNodes.TryGetValue(LibraryRelativePath(folder),out var node))
            {
                _folderSearch.Clear();
                node.Expand();
                _libraryTree.SelectedNode=node;
                if(_placements.TryGetValue(selected[0].Key,out var placed))placed.EnsureVisible();
                else node.EnsureVisible();
            }
            _allocationStatus.Text="已分配 "+assigned.Length+" 个模型 · 尚未复制，请重新检查。";
        }
        private void ClearLibraryTree()
        {
            _dragKeys=null;
            _placements.Clear();
            _libraryTree.Nodes.Clear();
            _folderNodes.Clear();
            _libraryDirectories.Clear();
            _folderSearch.Clear();
            UpdateStorageActions();
        }
        private async Task LoadLibraryTree()
        {
            string selected=_libraryTree.SelectedNode?.Tag as string;
            ClearLibraryTree();
            if(_description==null){_allocationStatus.Text="请先选择接收工程。";return;}
            int pid=_confirmedPid;string scope=ReceiverScope(pid,_description);
            var result=await Call("crossenv_inspect",new JObject { ["library_relative"]=".",["recursive_folders"]=true,
                ["expected_study_id"]=(string)_description["study_id"],["expected_library_root"]=(string)_description["systemRoot"] },true,pid);
            if(IsDisposed||scope!=ReceiverScope(_confirmedPid,_description))return;
            if((bool?)result["ok"]==false)throw new IOException((string)result["error"]);
            if((string)result["study_id"]!=(string)_description["study_id"]||!TransferPaths.Same((string)result["systemRoot"],(string)_description["systemRoot"]))
                throw new InvalidOperationException("接收工程已变化，请重新读取目录。");
            var root=new TreeNode((string)_description["study"]+" / 库根") { Tag=".",ForeColor=SystemColors.GrayText,
                ToolTipText=(string)_description["systemRoot"]+"\n模型不能直接存放在库根，请选择子文件夹。" };
            _libraryTree.BeginUpdate();
            try
            {
                _libraryTree.Nodes.Add(root);
                var nodes=_folderNodes;
                nodes["."]=root;
                foreach(JObject folder in result["folders"] as JArray??new JArray())_libraryDirectories.Add(((string)folder["relative"]).Replace('/','\\'));
                foreach(string folder in _libraryDirectories.OrderBy(f=>f.Count(c=>c=='\\')).ThenBy(f=>f,StringComparer.CurrentCultureIgnoreCase))
                {
                    string parent=Path.GetDirectoryName(folder);if(string.IsNullOrEmpty(parent))parent=".";
                    if(!nodes.TryGetValue(parent,out var owner))continue;
                    var child=new TreeNode(Path.GetFileName(folder)) { Tag=folder,ToolTipText=folder };owner.Nodes.Add(child);nodes[folder]=child;
                }
                root.Expand();_libraryTree.SelectedNode=selected!=null&&nodes.TryGetValue(selected,out var previous)?previous:root;
            }
            finally{_libraryTree.EndUpdate();UpdateStorageActions();}
            if(_plan!=null){_plan.LibraryDirectories=new List<string>(_libraryDirectories);InvalidatePlan();}
            var warnings=result["folder_warnings"] as JArray;
            if(warnings?.Count>0)_allocationStatus.Text="部分库目录未读取；未匹配项请手动指定。";
        }
    }
}
