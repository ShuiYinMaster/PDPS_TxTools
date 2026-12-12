using System;
using System.Drawing;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;
using Theme = TxTools.Common.FormUiKit.Theme;

namespace TxTools.FootingPlanExport
{
    internal sealed class FootingPlanExportForm : TxForm
    {
        private static readonly Size DesignSize = new Size(440, 178);
        // 默认 +3 mm：地脚图通常取在设备底板略上方，0 常常落在空处。
        private const decimal DefaultHeight = 3m;
        private readonly NumericUpDown _height;
        private readonly Button _export;
        private readonly ThinProgressBar _progress;
        private readonly Label _stage;
        private readonly System.Windows.Forms.Timer _conversionTimer;
        private readonly Stopwatch _conversionTime = new Stopwatch();
        private string _conversionStage;
        private int _conversionPercent;
        private bool _dpiApplied, _busy, _ready, _converting;
        private CacheSession _cache;
        private CancellationTokenSource _cancellation;
        private string _lastDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        // DXF 默认名前缀：当前文档名，取不到时退回固定名称。
        private string _baseName = "FootingPlan";

        internal FootingPlanExportForm()
        {
            SemiModal = false;
            FormUiKit.InitStandardForm(this, "截面导出", DesignSize, new Size(420, 178));
            MaximizeBox = false;
            // 只保留关闭按钮：与失败提示窗口一致，避免 PS 皮肤在高 DPI 下挤掉右侧的关闭按钮。
            MinimizeBox = false;
            ShowIcon = false;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14, 12, 14, 10), ColumnCount = 2, RowCount = 4 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
            var label = FormUiKit.MkLabel("Z 距离（mm，正值向上，负值向下）");
            label.ForeColor = Theme.TextDim;
            label.Margin = Padding.Empty;
            layout.Controls.Add(label, 0, 0);
            layout.SetColumnSpan(label, 2);

            _height = FormUiKit.MkNumeric(-1000000, 1000000, DefaultHeight, decimals: 3);
            _height.BackColor = Theme.InputBg;
            _height.ForeColor = Theme.ClrText;
            _height.Dock = DockStyle.Fill;
            _height.Margin = new Padding(0, 3, 8, 3);
            _export = FormUiKit.MkFuncButton("导出", Theme.BtnPrimary);
            _export.Dock = DockStyle.Fill;
            _export.Margin = new Padding(0, 2, 0, 2);
            layout.Controls.Add(_height, 0, 1);
            layout.Controls.Add(_export, 1, 1);

            _progress = new ThinProgressBar { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 2), FillColor = Theme.BtnHover };
            layout.Controls.Add(_progress, 0, 2);
            layout.SetColumnSpan(_progress, 2);

            _stage = FormUiKit.MkLabel("就绪");
            _stage.ForeColor = Theme.TextDim;
            _stage.Margin = Padding.Empty;
            // MkLabel 默认 AutoSize，会和 Dock 冲突并让省略号失效。
            _stage.AutoSize = false;
            _stage.AutoEllipsis = true;
            _stage.Dock = DockStyle.Fill;
            layout.Controls.Add(_stage, 0, 3);
            layout.SetColumnSpan(_stage, 2);
            Controls.Add(layout);
            _conversionTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _conversionTimer.Tick += (s, e) => ShowConversionProgress();
            _export.Click += async (s, e) =>
            {
                if (_converting) CancelConversion();
                else await ExportAsync();
            };
            FormClosing += (s, e) =>
            {
                if (!_busy) return;
                e.Cancel = true;
                if (_converting) CancelConversion();
                else if (!_ready) _cancellation?.Cancel();
            };
            FormClosed += (s, e) =>
            {
                _conversionTimer.Dispose();
                _cancellation?.Dispose();
            };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _dpiApplied, DesignSize);
        }

        private void UpdateProgress(int value, string stage)
        {
            int percent = Math.Max(0, Math.Min(100, value));
            _progress.Value = percent;
            // 阶段提示放在进度条下方：窗口标题只保留工具名，避免任务栏里出现一长串阶段文字。
            _stage.Text = string.IsNullOrEmpty(stage) ? percent + "%" : stage + "  " + percent + "%";
            _progress.Refresh();
            _stage.Refresh();
        }

        private async Task ExportAsync()
        {
            if (_busy) return;
            _busy = true; _export.Enabled = false; _height.Enabled = false;
            try
            {
                if (!_ready)
                {
                    _cache = null;
                    if (!File.Exists(ConverterRunner.Executable)) throw new FileNotFoundException("缺少转换器，请完整更新插件运行目录。", ConverterRunner.Executable);
                    var document = TxApplication.ActiveDocument;
                    if (document == null) throw new InvalidOperationException("请先打开 PS 工程。");
                    _baseName = DocumentBase(document);
                    _cancellation?.Dispose(); _cancellation = new CancellationTokenSource();
                    var token = _cancellation.Token;
                    _cache = CacheSession.CreateTemporary();
                    UpdateProgress(2, "准备截取场景");
                    await Task.Delay(50); // Paint first; all SDK calls remain on PS UI thread.
                    token.ThrowIfCancellationRequested();
                    string jt;
                    try
                    {
                        _cache.Trace("开始生成截面 JT " + _height.Value.ToString("0.###", CultureInfo.InvariantCulture) + " mm");
                        jt = PsSectionService.Export(document, (double)_height.Value, _cache, token, UpdateProgress);
                    }
                    catch (ContourOutputNotFoundException error)
                    {
                        WriteError(error);
                        string source = ShowExportFailure(error, allowExistingJt: true);
                        if (source == null) { _stage.Text = "未定位到缓存 JT"; return; }
                        UpdateProgress(32, "读取所选 JT");
                        _cache.Trace("读取用户选定的 JT " + source);
                        jt = await Task.Run(() => _cache.StageLocalJt(source), token);
                    }
                    await ConvertWithProgressAsync(jt, token);
                    _ready = true;
                }
                UpdateProgress(90, "转换完成，请选择 DXF 保存位置");
                // A single export action leads directly to the standard save dialog.
                // Cancelling it retains the ready DXF; the same button retries saving.
                // 默认名：文档名_yyyyMMdd_序号，序号在目标目录里自动递增，避免同名覆盖。
                using (var dialog = new SaveFileDialog
                {
                    Title = "保存地脚图 DXF", Filter = "AutoCAD DXF (*.dxf)|*.dxf", DefaultExt = "dxf",
                    AddExtension = true, OverwritePrompt = true, InitialDirectory = _lastDirectory,
                    FileName = DxfNaming.DefaultFileName(_lastDirectory, _baseName, DateTime.Now)
                })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) { _stage.Text = "已保留结果，再次点击导出可重新保存"; return; }
                    UpdateProgress(94, "保存并校验 DXF");
                    await Task.Run(() => _cache.SaveDxf(dialog.FileName));
                }
                _ready = false;
                _lastDirectory = Path.GetDirectoryName(_cache.SavedPath);
                string warning = null;
                try
                {
                    UpdateProgress(98, "清理 COJT 缓存");
                    await Task.Run(() => _cache.CleanupAfterSave());
                }
                catch (Exception error) { warning = "\n缓存未能清理：" + _cache.RunDirectory + "\n" + error.Message; WriteError(error); }
                UpdateProgress(100, "导出完成");
                ExportNotice.Show(this, "截面导出完成", "DXF 已保存：" + Environment.NewLine + _cache.SavedPath + warning);
            }
            catch (OperationCanceledException) { _stage.Text = "已取消，缓存保留"; }
            catch (Exception error)
            {
                WriteError(error);
                _stage.Text = "导出失败";
                ShowExportFailure(error);
            }
            finally { _busy = false; _export.Enabled = true; _height.Enabled = !_ready; }
        }

        private async Task ConvertWithProgressAsync(string jt, CancellationToken token)
        {
            _converting = true;
            _conversionPercent = 0;
            _conversionStage = "启动转换器";
            _conversionTime.Restart();
            _export.Text = "取消";
            _export.Enabled = true;
            ShowConversionProgress();
            _conversionTimer.Start();
            try
            {
                var progress = new Progress<(int Percent, string Stage, string Count)>(update =>
                {
                    if (!_converting || token.IsCancellationRequested) return;
                    _conversionPercent = update.Percent;
                    _conversionStage = DescribeStage(update.Stage);
                    if (update.Count != null) _conversionStage += " " + update.Count;
                    ShowConversionProgress();
                });
                _cache.Trace("启动 JT 转 DXF 进程，转换器 " + ConverterRunner.Signature +
                    "，平面容差 " + _cache.PlaneToleranceMm.ToString("0.######", CultureInfo.InvariantCulture) + " mm");
                await Task.Run(() => ConverterRunner.RunAsync(jt, _cache.DxfPath, token, progress, _cache.PlaneToleranceMm), token);
                _cache.Trace("JT 转 DXF 已完成");
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                _conversionTimer.Stop();
                _conversionTime.Stop();
                _converting = false;
                _export.Text = "导出";
                _export.Enabled = false;
            }
        }

        private void CancelConversion()
        {
            _export.Enabled = false;
            _cancellation.Cancel();
            ShowConversionProgress();
        }

        private void ShowConversionProgress()
        {
            var elapsed = _conversionTime.Elapsed.ToString(@"hh\:mm\:ss");
            var stage = _cancellation.IsCancellationRequested ? "正在取消" : _conversionStage;
            UpdateProgress(38 + _conversionPercent * 52 / 100, $"{stage}  {_conversionPercent}%  {elapsed}");
        }

        private static string DescribeStage(string stage)
        {
            switch (stage)
            {
                case "read": return "读取 JT";
                case "inventory": return "检查 JT 结构";
                case "decode": return "解码几何段";
                case "scene": return "展开场景";
                case "plane": return "校验截面平面";
                case "circles": return "识别圆";
                case "fit": return "拟合轮廓";
                case "prepare": return "准备 DXF";
                case "entities": return "生成 DXF 图元";
                case "write": return "写入 DXF";
                case "readback": return "回读 DXF";
                case "audit": return "检查 DXF 结构";
                case "verify": return "逐图元校验";
                case "report": return "保存转换报告";
                case "done": return "转换完成";
                default: return "转换 DXF";
            }
        }

        private string ShowExportFailure(Exception error, bool allowExistingJt = false)
        {
            string jt = _cache?.GetInspectionJtPath();
            string location = jt ?? _cache?.RunDirectory;
            var message = error.Message + (location == null ? "" :
                Environment.NewLine + Environment.NewLine + (jt == null ? "缓存目录：" : "缓存 JT：") + location);
            using (var dialog = new ExportNotice("截面导出失败", message, new Size(620, 300)))
            {
                if (_cache != null && Directory.Exists(_cache.RunDirectory))
                {
                    string openText = jt == null ? "打开缓存文件夹" : "打开 JT 所在文件夹";
                    dialog.AddAction(openText, () => OpenCacheLocation(dialog));
                }
                string source = null;
                if (allowExistingJt)
                {
                    dialog.AddAction("选取已保存的 JT", () =>
                    {
                        using (var picker = new OpenFileDialog
                        {
                            Title = "选择本次截面保存的 JT", Filter = "JT 文件 (*.jt)|*.jt",
                            CheckFileExists = true, Multiselect = false
                        })
                        {
                            if (picker.ShowDialog(dialog) != DialogResult.OK) return;
                            source = picker.FileName;
                            dialog.DialogResult = DialogResult.Retry;
                        }
                    });
                }
                dialog.ShowDialog(this);
                return source;
            }
        }

        private void OpenCacheLocation(IWin32Window owner)
        {
            try
            {
                string jt = _cache.GetInspectionJtPath();
                string arguments;
                if (jt != null && File.Exists(jt)) arguments = "/select," + ConverterRunner.Quote(jt);
                else if (Directory.Exists(_cache.RunDirectory)) arguments = ConverterRunner.Quote(_cache.RunDirectory);
                else throw new IOException("缓存目录已被移动或删除。");
                Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
            }
            catch (Exception error)
            {
                ExportNotice.Show(owner, "无法打开缓存位置", error.Message);
            }
        }

        private void WriteError(Exception error)
        {
            if (_cache == null || !Directory.Exists(_cache.RunDirectory)) return;
            try { File.WriteAllText(Path.Combine(_cache.RunDirectory, "error.log"), error.ToString()); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // 文档名优先取当前研究名（PS 结构树里显示的名字），其次取工程文件名，最后退回固定名称。
        private static string DocumentBase(TxDocument document)
        {
            try
            {
                var study = document.CurrentStudy;
                if (study != null && !string.IsNullOrWhiteSpace(study.Name)) return DxfNaming.Sanitize(study.Name);
            }
            catch (Exception) { }
            try
            {
                string path = document.FinalDestination;
                if (!string.IsNullOrWhiteSpace(path))
                {
                    string name = Path.GetFileNameWithoutExtension(path);
                    if (!string.IsNullOrWhiteSpace(name)) return DxfNaming.Sanitize(name);
                }
            }
            catch (Exception) { }
            return DxfNaming.FallbackBase;
        }
    }

    internal sealed class ExportNotice : TxForm
    {
        private readonly Size _designSize;
        private readonly FlowLayoutPanel _actions;
        private bool _dpiApplied;

        internal ExportNotice(string title, string message, Size designSize)
        {
            _designSize = designSize;
            SemiModal = false;
            FormUiKit.InitStandardForm(this, title, designSize, new Size(420, designSize.Height));
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowIcon = false;
            ShowInTaskbar = false;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), RowCount = 2, ColumnCount = 1 };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var details = FormUiKit.MkTextBox(message, designSize.Width);
            details.ReadOnly = true;
            details.Multiline = true;
            details.ScrollBars = ScrollBars.Vertical;
            details.Dock = DockStyle.Fill;
            details.Margin = Padding.Empty;
            details.BackColor = Theme.ReadOnlyBg;
            details.ForeColor = Theme.ClrText;
            layout.Controls.Add(details, 0, 0);

            _actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                // 按钮多于一行时换行升高，绝不在右边缘裁掉“关闭”。
                WrapContents = true,
                Padding = new Padding(0, 0, 2, 0),
                Margin = new Padding(0, 8, 0, 0)
            };
            var close = FormUiKit.MkFuncButton("关闭", Theme.BtnPrimary);
            close.DialogResult = DialogResult.OK;
            _actions.Controls.Add(close);
            layout.Controls.Add(_actions, 0, 1);
            Controls.Add(layout);
            AcceptButton = close;
            CancelButton = close;
            ActiveControl = close;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _dpiApplied, _designSize);
        }

        internal void AddAction(string text, Action action)
        {
            var button = FormUiKit.MkFuncButton(text, Theme.BtnSecondary);
            button.Click += (sender, args) => action();
            _actions.Controls.Add(button);
        }

        internal static void Show(IWin32Window owner, string title, string message)
        {
            using (var dialog = new ExportNotice(title, message, new Size(560, 205)))
                dialog.ShowDialog(owner);
        }
    }

}
