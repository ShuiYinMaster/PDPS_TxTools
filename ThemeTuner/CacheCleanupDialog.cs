using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using TxTools.Common;

namespace TxTools.ThemeTuner
{
    /// <summary>「清理缓存」选择框：列出扫描到的全部可清理项目，由用户勾选后再删除。</summary>
    internal sealed class CacheCleanupDialog : Form
    {
        private readonly ListView _list = new ListView();
        private readonly Label _summary = new Label();
        private readonly Button _clean;
        private readonly List<CacheItem> _items;
        private List<CacheItem> _selected;
        private int _sortColumn = 2;
        private bool _sortDescending = true;

        internal static List<CacheItem> Pick(IWin32Window owner, List<CacheItem> items)
        {
            using (var dialog = new CacheCleanupDialog(items))
                return dialog.ShowDialog(owner) == DialogResult.OK ? dialog._selected : null;
        }

        private CacheCleanupDialog(List<CacheItem> items)
        {
            _items = items ?? new List<CacheItem>();
            PluginUiPolicy.Attach(this);
            Text = "清理缓存";
            Name = GetType().FullName;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            Font = FormUiKit.BaseFont;
            BackColor = FormUiKit.WinBg;
            ClientSize = new Size(760, 470);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(10), BackColor = FormUiKit.WinBg };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            root.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(720, 0),
                Text = "下方列出扫描到的全部缓存与临时项目，勾选后点击「清理所选」。正在使用或被占用的项目可能清理失败；" +
                       "WebView2 数据含登录、收藏与站点信息，删除后需重新登录。",
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, 0, 0, 8)
            }, 0, 0);

            _list.Dock = DockStyle.Fill;
            _list.View = View.Details;
            _list.CheckBoxes = true;
            _list.FullRowSelect = true;
            _list.HideSelection = false;
            _list.ShowItemToolTips = true;
            _list.GridLines = false;
            _list.HeaderStyle = ColumnHeaderStyle.Clickable;
            _list.Columns.Add("类别", 110);
            _list.Columns.Add("项目", 330);
            _list.Columns.Add("大小", 90, HorizontalAlignment.Right);
            _list.Columns.Add("修改时间", 128);
            _list.Columns.Add("状态", 72);
            _list.ItemChecked += (s, e) => UpdateSummary();
            _list.ColumnClick += (s, e) => SortByColumn(e.Column);
            root.Controls.Add(_list, 0, 1);

            _summary.AutoSize = true;
            _summary.Margin = new Padding(0, 8, 0, 4);
            root.Controls.Add(_summary, 0, 2);

            var buttons = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, AutoSize = true, Margin = Padding.Empty };
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            buttons.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var left = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoSize = true, Margin = Padding.Empty };
            var selectAll = FormUiKit.MkFuncButton("全选", FormUiKit.Theme.BtnMuted);
            var selectNone = FormUiKit.MkFuncButton("全不选", FormUiKit.Theme.BtnMuted);
            selectAll.Click += (s, e) => SetAllChecked(true);
            selectNone.Click += (s, e) => SetAllChecked(false);
            left.Controls.Add(selectAll);
            left.Controls.Add(selectNone);
            var right = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
            var cancel = FormUiKit.MkFuncButton("取消", FormUiKit.Theme.BtnMuted);
            cancel.DialogResult = DialogResult.Cancel;
            _clean = FormUiKit.MkFuncButton("清理所选", FormUiKit.Theme.BtnDanger);
            _clean.Click += (s, e) => ConfirmClean();
            right.Controls.Add(cancel);
            right.Controls.Add(_clean);
            buttons.Controls.Add(left, 0, 0);
            buttons.Controls.Add(right, 1, 0);
            root.Controls.Add(buttons, 0, 3);
            Controls.Add(root);
            CancelButton = cancel;

            RefreshRows();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            FitColumns();
        }

        /// <summary>按当前 DPI 与窗口宽度分配列宽，「项目」列吃掉剩余空间。</summary>
        private void FitColumns()
        {
            float scale = 1f;
            try { using (var graphics = _list.CreateGraphics()) scale = Math.Max(1f, graphics.DpiX / 96f); }
            catch { }
            _list.Columns[0].Width = (int)(110 * scale);
            _list.Columns[2].Width = (int)(90 * scale);
            _list.Columns[3].Width = (int)(132 * scale);
            _list.Columns[4].Width = (int)(74 * scale);
            int used = _list.Columns[0].Width + _list.Columns[2].Width + _list.Columns[3].Width + _list.Columns[4].Width;
            _list.Columns[1].Width = Math.Max((int)(200 * scale), _list.ClientSize.Width - used - 4);
        }

        private void RefreshRows()
        {
            var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ListViewItem row in _list.CheckedItems)
            {
                var item = row.Tag as CacheItem;
                if (item != null) checkedPaths.Add(item.FullPath);
            }
            IEnumerable<CacheItem> ordered = SortOrder().ToList();
            if (_sortDescending) ordered = ordered.Reverse();
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                foreach (CacheItem item in ordered)
                {
                    var row = new ListViewItem(item.Category) { Tag = item, ToolTipText = item.FullPath };
                    row.SubItems.Add(item.Name);
                    row.SubItems.Add(ConversionCache.FormatSize(item.Bytes));
                    row.SubItems.Add(item.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                    row.SubItems.Add(item.InUse ? "使用中" : "");
                    row.Checked = checkedPaths.Contains(item.FullPath);
                    _list.Items.Add(row);
                }
            }
            finally { _list.EndUpdate(); }
            UpdateSummary();
        }

        private IEnumerable<CacheItem> SortOrder()
        {
            Comparison<CacheItem> compare;
            switch (_sortColumn)
            {
                case 0: compare = (a, b) => string.CompareOrdinal(a.Category, b.Category); break;
                case 1: compare = (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); break;
                case 2: compare = (a, b) => a.Bytes.CompareTo(b.Bytes); break;
                case 3: compare = (a, b) => a.ModifiedUtc.CompareTo(b.ModifiedUtc); break;
                default: compare = (a, b) => a.InUse.CompareTo(b.InUse); break;
            }
            return _items.OrderBy(item => item, Comparer<CacheItem>.Create(compare));
        }

        private void SortByColumn(int column)
        {
            if (column < 0) return;
            if (_sortColumn == column) _sortDescending = !_sortDescending;
            else
            {
                _sortColumn = column;
                _sortDescending = column == 2 || column == 3;
            }
            RefreshRows();
        }

        private void SetAllChecked(bool check)
        {
            _list.BeginUpdate();
            try
            {
                foreach (ListViewItem row in _list.Items) row.Checked = check;
            }
            finally { _list.EndUpdate(); }
            UpdateSummary();
        }

        private void UpdateSummary()
        {
            int count = 0;
            long bytes = 0;
            foreach (ListViewItem row in _list.CheckedItems)
            {
                var item = row.Tag as CacheItem;
                if (item == null) continue;
                count++;
                bytes += item.Bytes;
            }
            _summary.Text = $"已选 {count} 项，约 {ConversionCache.FormatSize(bytes)}；共 {_items.Count} 项。";
            _clean.Enabled = count > 0;
        }

        private void ConfirmClean()
        {
            var selected = _list.CheckedItems.Cast<ListViewItem>()
                .Select(row => row.Tag as CacheItem).Where(item => item != null).ToList();
            if (selected.Count == 0) return;
            long bytes = selected.Sum(item => item.Bytes);
            if (MessageBox.Show(this,
                    $"清理选中的 {selected.Count} 项（约 {ConversionCache.FormatSize(bytes)}）？此操作无法恢复，被占用的项目会跳过。",
                    "清理缓存", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _selected = selected;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
