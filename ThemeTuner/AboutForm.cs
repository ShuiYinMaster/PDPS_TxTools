using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using TxTools.Common;

namespace TxTools.ThemeTuner
{
    public sealed class AboutCmd : Tecnomatix.Engineering.TxButtonCommand
    {
        public override string Bitmap => "image.Small.About.bmp";
        public override string LargeBitmap => "image.About.png";
        public override string Name => "关于与更新";
        public override string Category => "TxTools";
        public override string Tooltip => "查看帮助文档、检查更新与清理缓存";
        public override string Description => "查看版本、开源许可和诊断信息，清理各插件临时文件与缓存";
        public override void Execute(object cmdParams) => new AboutForm().Show();
    }

    public sealed class AboutForm : Tecnomatix.Engineering.Ui.TxForm
    {
        private readonly Size _designSize = new Size(800, 640);
        private bool _dpiApplied;
        private readonly CancellationTokenSource _aboutCancellation = new CancellationTokenSource();
        private Label _updateStatus;
        private Image _sponsorQr;

        public AboutForm()
        {
            SemiModal = false;
            FormUiKit.InitStandardForm(this, "TxTools · 关于与更新", _designSize, new Size(680, 500), sizable: true);
            Controls.Add(BuildAboutBody());
            FormClosed += (s, e) => { _aboutCancellation.Cancel(); _sponsorQr?.Dispose(); };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _dpiApplied, _designSize);
        }

        private Control BuildAboutBody()
        {
            var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(10), Font = FormUiKit.BaseFont };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 178));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            body.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 344));
            header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var info = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            info.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            info.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            info.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            info.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));
            info.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "TxTools — Process Simulate 工具集\n" + ReleaseChecker.BuildLabel,
                Font = FormUiKit.BoldFont }, 0, 0);
            var links = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            AddLink(links, "项目主页", ReleaseChecker.ProjectUrl);
            AddLink(links, "发行版与下载", ReleaseChecker.ProjectUrl + "/releases");
            AddLink(links, "问题反馈", ReleaseChecker.ProjectUrl + "/issues");
            AddLink(links, "帮助文档", "https://shuiyinmaster.github.io/");
            info.Controls.Add(links, 0, 1);
            var updates = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            updates.RowStyles.Add(new RowStyle(SizeType.Absolute, 32)); updates.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var check = FormUiKit.MkFuncButton("检查更新", FormUiKit.Theme.BtnPrimary);
            _updateStatus = new Label { Dock = DockStyle.Fill, Text = "仅手动联网检查；不会自动下载或安装更新。", AutoEllipsis = false };
            check.Click += async (s, e) =>
            {
                check.Enabled = false; _updateStatus.Text = "正在查询 GitHub 最新稳定版…";
                try
                {
                    string message = await ReleaseChecker.CheckAsync(_aboutCancellation.Token);
                    if (!IsDisposed) _updateStatus.Text = message;
                }
                catch (OperationCanceledException) { if (!IsDisposed) _updateStatus.Text = "检查超时或已取消，请稍后重试。"; }
                catch (Exception) { if (!IsDisposed) _updateStatus.Text = "检查失败，请检查网络或代理，也可直接打开发行版页面。"; }
                finally { if (!IsDisposed) check.Enabled = true; }
            };
            updates.Controls.Add(check, 0, 0); updates.Controls.Add(_updateStatus, 0, 1); info.Controls.Add(updates, 0, 2);
            header.Controls.Add(info, 0, 0); header.Controls.Add(BuildSponsor(), 1, 0); body.Controls.Add(header, 0, 0);
            body.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "开源鸣谢 · 感谢以下项目及其贡献者（双击条目查看来源）", TextAlign = ContentAlignment.MiddleLeft }, 0, 1);
            var credits = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle, MultiSelect = false };
            credits.Columns.Add("Project", "项目"); credits.Columns.Add("Use", "用途"); credits.Columns.Add("License", "许可证");
            foreach (var item in Credits)
            {
                int row = credits.Rows.Add(item[0], item[1], item[2]); credits.Rows[row].Tag = item[3];
            }
            credits.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) OpenProjectLink((string)credits.Rows[e.RowIndex].Tag); };
            credits.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter && credits.CurrentRow != null) { e.Handled = true; e.SuppressKeyPress = true; OpenProjectLink((string)credits.CurrentRow.Tag); } };
            body.Controls.Add(credits, 0, 2);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(0, 6, 0, 0) };
            var licenses = FormUiKit.MkFuncButton("许可原文", FormUiKit.Theme.BtnMuted);
            licenses.Click += (s, e) => ShowLicenseTexts();
            var diagnostics = FormUiKit.MkFuncButton("复制诊断信息", FormUiKit.Theme.BtnMuted);
            diagnostics.Click += (s, e) =>
            {
                try { Clipboard.SetText("TxTools: " + ReleaseChecker.BuildLabel + "\n.NET: " + Environment.Version + "\n进程: " + (Environment.Is64BitProcess ? "64" : "32") + " 位\n系统: " + Environment.OSVersion.VersionString + "\n项目: " + ReleaseChecker.ProjectUrl); _updateStatus.Text = "已复制版本与运行环境信息，不包含日志、路径、用户名或密钥。"; }
                catch { _updateStatus.Text = "剪贴板暂不可用，请稍后重试。"; }
            };
            var clear = FormUiKit.MkFuncButton("清理缓存", FormUiKit.Theme.BtnMuted);
            clear.Click += async (s, e) =>
            {
                clear.Enabled = false;
                try
                {
                    var items = await System.Threading.Tasks.Task.Run(ConversionCache.Scan);
                    if (IsDisposed) return;
                    if (items.Count == 0)
                    {
                        MessageBox.Show(this, "未找到可清理的缓存项目。", "清理缓存");
                        return;
                    }
                    var selected = CacheCleanupDialog.Pick(this, items);
                    if (selected == null || selected.Count == 0) return;
                    var result = await System.Threading.Tasks.Task.Run(() => ConversionCache.Clear(selected));
                    if (IsDisposed) return;
                    string message = result.Removed > 0
                        ? $"已清理 {result.Removed} 项，释放约 {ConversionCache.FormatSize(result.RemovedBytes)}。"
                        : "没有项目被清理。";
                    if (result.Skipped > 0)
                    {
                        message += $"\n跳过 {result.Skipped} 项（正在使用、含链接或无权限）。";
                        if (result.Failed.Count > 0)
                            message += "\n" + string.Join("\n", result.Failed.Take(5)) + (result.Failed.Count > 5 ? "\n…" : "");
                    }
                    MessageBox.Show(this, message, "清理缓存");
                }
                catch (Exception ex)
                {
                    if (!IsDisposed) MessageBox.Show(this, ex.Message, "缓存清理失败");
                }
                finally { if (!IsDisposed) clear.Enabled = true; }
            };
            footer.Controls.AddRange(new Control[] { licenses, diagnostics, clear });
            body.Controls.Add(footer, 0, 3);
            return body;
        }

        /// <summary>窗口右上角的赞助区：左侧文案，右侧内嵌的微信收款码。</summary>
        private Control BuildSponsor()
        {
            var sponsor = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            sponsor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            sponsor.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            sponsor.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var caption = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2,
                Anchor = AnchorStyles.Right, Margin = new Padding(0, 0, 12, 0) };
            caption.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            caption.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            caption.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            caption.Controls.Add(new Label { AutoSize = true, Anchor = AnchorStyles.Right, Text = "微信扫码赞助", Font = FormUiKit.BoldFont, Margin = new Padding(0, 0, 0, 5) }, 0, 0);
            caption.Controls.Add(new Label { AutoSize = true, Anchor = AnchorStyles.Right, Text = "感谢支持 TxTools", ForeColor = SystemColors.GrayText, Margin = new Padding(0) }, 0, 1);
            sponsor.Controls.Add(caption, 0, 0);
            var qr = new PictureBox { Size = new Size(156, 170), SizeMode = PictureBoxSizeMode.Zoom, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
            _sponsorQr = LoadSponsorQr();
            if (_sponsorQr != null) qr.Image = _sponsorQr;
            sponsor.Controls.Add(qr, 1, 0);
            return sponsor;
        }

        /// <summary>解码源码内嵌的二维码 PNG（Base64）；失败时返回 null，不影响关于页其余内容。</summary>
        private static Image LoadSponsorQr()
        {
            try
            {
                byte[] png = Convert.FromBase64String(SponsorQrPngBase64);
                using (var stream = new MemoryStream(png, false))
                using (var decoded = Image.FromStream(stream))
                    return new Bitmap(decoded);
            }
            catch { return null; }
        }

        private void AddLink(Control parent, string text, string url)
        {
            var link = new LinkLabel { Text = text, AutoSize = true, Margin = new Padding(0, 5, 18, 0), Font = FormUiKit.BaseFont };
            link.LinkClicked += (s, e) => OpenProjectLink(url); parent.Controls.Add(link);
        }

        private void OpenProjectLink(string url)
        {
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") return;
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch { if (_updateStatus != null) _updateStatus.Text = "无法打开浏览器，请访问 " + url; }
        }

        private void ShowLicenseTexts()
        {
            var assembly = typeof(AboutForm).Assembly;
            string text = string.Join("\r\n\r\n", assembly.GetManifestResourceNames().Where(n => n.StartsWith("TxTools.Licenses.", StringComparison.Ordinal)).OrderBy(n => n)
                .Select(n => { using (var stream = assembly.GetManifestResourceStream(n)) using (var reader = new StreamReader(stream)) return "===== " + n.Substring("TxTools.Licenses.".Length) + " =====\r\n" + reader.ReadToEnd(); }));
            using (var dialog = new Form { Text = "TxTools · 许可证与第三方声明", StartPosition = FormStartPosition.CenterParent, Size = new Size(700, 500), MinimizeBox = false, MaximizeBox = false, FormBorderStyle = FormBorderStyle.FixedDialog })
            {
                dialog.Controls.Add(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, WordWrap = true, Text = text });
                dialog.ShowDialog(this);
            }
        }

        private static readonly string[][] Credits = {
            new[] { "Open CASCADE (OCCT) 7.9.2", "STEP 读取与曲面细分", "LGPL-2.1 + OCCT exception", "https://github.com/Open-Cascade-SAS/OCCT/tree/V7_9_2" },
            new[] { "ezdxf", "地脚图 DXF 写出", "MIT", "https://github.com/mozman/ezdxf" },
            new[] { "NumPy", "地脚图几何计算", "BSD-3-Clause / 随附第三方声明", "https://github.com/numpy/numpy" },
            new[] { "Python (CPython)", "地脚图转换运行时", "PSF / 随附第三方声明", "https://github.com/python/cpython" },
            new[] { "PyInstaller", "地脚图转换器打包", "GPL-2.0-or-later + bootloader exception", "https://pyinstaller.org/en/stable/license.html" },
            new[] { "fontTools", "DXF 字体支持", "MIT", "https://github.com/fonttools/fonttools" },
            new[] { "pyparsing", "DXF 表达式解析", "MIT", "https://github.com/pyparsing/pyparsing" },
            new[] { "typing_extensions", "Python 类型支持", "PSF", "https://github.com/python/typing_extensions" },
            new[] { "packaging", "Python 版本支持", "Apache-2.0 或 BSD-2-Clause", "https://github.com/pypa/packaging" },
            new[] { "lxml", "转换器随附 XML 解析库", "BSD / 随附第三方声明", "https://github.com/lxml/lxml" },
            new[] { "PyYAML", "转换器随附 YAML 库", "MIT", "https://github.com/yaml/pyyaml" },
            new[] { "MarkupSafe", "转换器随附文本库", "BSD-3-Clause", "https://github.com/pallets/markupsafe" },
            new[] { "psutil", "转换器随附系统支持", "BSD-3-Clause", "https://github.com/giampaolo/psutil" },
            new[] { "pywin32", "转换器随附 Windows 支持", "PSF", "https://github.com/mhammond/pywin32" },
            new[] { "oneTBB", "OCCT 并行运行库", "Apache-2.0 / 随附第三方声明", "https://github.com/uxlfoundation/oneTBB" },
            new[] { "FreeType", "OCCT 随附字体库", "FTL 或 GPL", "https://freetype.org/" },
            new[] { "FreeImage", "OCCT 随附图像库", "FIPL 或 GPL / 随附第三方声明", "https://freeimage.sourceforge.io/" },
            new[] { "FFmpeg", "OCCT 随附音视频库", "LGPL / GPL，依 SDK 构建配置", "https://ffmpeg.org/legal.html" },
            new[] { "jemalloc", "OCCT 随附内存分配库", "BSD-2-Clause", "https://github.com/jemalloc/jemalloc" },
            new[] { "OpenVR", "OCCT 随附 VR 库", "BSD-3-Clause", "https://github.com/ValveSoftware/openvr" },
            new[] { "Newtonsoft.Json", "JSON 读写", "MIT", "https://github.com/JamesNK/Newtonsoft.Json" },
            new[] { "Open XML SDK", "Office 文档", "MIT", "https://github.com/dotnet/Open-XML-SDK" },
            new[] { "ONNX Runtime", "本地模型推理", "MIT", "https://github.com/microsoft/onnxruntime" },
            new[] { "JTReader", "JT 几何解码（含本地修改）", "MIT", "https://github.com/svr2kos2/JTReader" },
            new[] { "EarCut", "多边形三角化", "MIT", "https://github.com/MadWorldNL/EarCut" },
            new[] { "dsh-pet", "桌面宠物（含本地修改）", "MIT", "https://github.com/PC2005-cloud/dsh-pet" },
            new[] { "Lobe Icons", "模型品牌图标", "MIT / 品牌权利另属原权利人", "https://github.com/lobehub/lobe-icons" },
            new[] { "SharpCompress", "JT 解码压缩依赖", "MIT", "https://github.com/adamhathcock/sharpcompress" },
            new[] { "Electron / Chromium", "可选桌面宠物运行时", "MIT / 第三方声明见运行时目录", "https://github.com/electron/electron" },
            new[] { ".NET 配套库", "内存、向量及异步支持", "MIT / 随附许可", "https://github.com/dotnet/runtime" },
            new[] { "WebView2", "嵌入式浏览器", "Microsoft 专有许可（非开源）", "https://developer.microsoft.com/microsoft-edge/webview2/" },
            new[] { "Process Simulate / CATIA / C1", "宿主 SDK、COM 与表格控件", "专有许可，不属于本项目 MIT", ReleaseChecker.ProjectUrl + "/blob/main/NOTICE.md" }
        };

        // 微信收款码：原图 1490×2030，截取二维码卡片及少量绿色边框（254,349–1235,1416），等比缩至 313×340，
        // 量化为 128 色调色板 PNG 后 Base64 内嵌，不依赖外部文件或额外资源项。
        private const string SponsorQrPngBase64 =
            "iVBORw0KGgoAAAANSUhEUgAAATkAAAFUCAMAAABoVbtHAAABgFBMVEX///////f+///+//7+//X8//7//v7+/v/+/v7+/v39/v78/v3+/f79/f79/f38/f39" +
            "/fz9/Pz8/Pz+/fL+++/7/fz7+/v7+vr6/fr6+vr6+u3w/PX5+fn4+Pj/+er/+Ov/+Or/+On9+Ov89un78uT39/b19fXz8/Px8PDM8t/J8dz77+Dv7u767N7s" +
            "7Ozr6+ro6Ofj4+Pf39/c3Nzp3NXW1tbS0tLOzc3Ly8eszr0ryncpynYQw2YJwmIJwWIJwWEIwWEHw2EHwWIHwWAHwV8FwmG8vLu3s7Gvr66qqqqmpqagoKCc" +
            "nJyWl5WSkI+Li4uFhoWCgoKAgIB9fX17e3t9dnMIwGAAv18Av1sAv1oAv1lWiG5vb29rampiZmdgYmJdXV1YWFhTVFRMTExFREQ7PT02NjUzMjIuLi4qKiol" +
            "JSUhISEeHh4cHBwYGBgWFhYUFBQREREPDw8MDAwJCQkHBwcGBgYFBQUEBQQEBAQDAwMCAgICAgEBAgIBAQEAAAAyIlmaAABDUklEQVR42u19i38aR5ZuK/bM" +
            "tpPZ3mxLYQcHktgSgtgyQsIg5FiJkzigBy9JMHa8vAQICRBICAEXuBf+9XtOPbqroZGd/LJqZ8OZ2Z2iqvqhz9VVX506D+nnufw+keYQzJGbIzdHbo7cXObI" +
            "zZH7KJF7tbOz88OruUzIDzs7r25Hbuf1u3fv3s5lUn599+7NBHaSccC9+/7F9pMn385lQp5sv3j57vXOLORevX734ltpLuby5fbO2x1z5F79/HZbkj6bi7lI" +
            "0pPvROgE5HbebUuffTofXDPk3hfSty9fvzJBbufdC+mLT+YIzZYvpO13O2Zj7vtv781H3K3y2b0XOnSSOOT+NgfnwwedgNz2vc/m4Nwqn0rf/vCzCXJPpDly" +
            "71kkpC9fvnk1idwPv86Re598In323dsf5sj9HuTuzZGbIzdHbo7cHLm5zJGbIzdHbo7cHLk5cnPk5sjNkZsjN5c5cnPk5sjNkZsjNwdnjtwcuTlyc+TmyM2R" +
            "myM3R26O3By5ucyRmyM3R26O3By534WcfLtofQwXTBeMF3xIx+nOH3Kf973qfMx9/GNOsd0uWh/tCvyhTBU0UQx3NhTUqbtrnaebZLFJNe9jEPVOkbNJ8Yv6" +
            "xS1ytgZ9EtDnzCPh3yJL3ir8ikp2yVdjhY2q3h9rbPTOR/Cj4oDCMRROFSikJ55Vv9innVUpM9W0y5uy8KPECzMF+yh3itzR+Fa59gI0KSysMeR8PfiVkBzS" +
            "xoAX+uIVCY5cFn40nXB5DgoNRC4/dfsoh6cw1aSBWoQfVV64Rc7vGLnksDscdk2lPxwMm4jcUbfdbazb7PBJ2G2+9rAzJICRgm3VttmGjn16zU03bnPht2mT" +
            "MtB8gchloVBH5HL4LBSts4ZcDn5o0oM3GiJyss3mtJ3A0yvY52TYGw7MX3UATZW7Rm7cn/3POBpfInIZKPa0S9rjHh1qN1CIQY27DR01ifM7Z8bdMUUOChS5" +
            "qWfFOHInEw19PuYkMtTqtM9g9qsOxnePXG/cyWbMpAKvA8ipUgR/xZkkOzpyg3ExnogfdcfD8Sm/6jART0RttyE3Gpd55xD9axVpX3xwgSJnl9bheYkU1CQo" +
            "cv3xpembZurQdPfIdcct80YEFZCji5zDMCAYciO9JsqvwgF67SYjdQZyA0DlVvFR5BzSFnbfZUssINcFeEyFNlmAHM5hdoPYYLZKceQUnN6u+r1+D2U06o00" +
            "5AZajd1Fr8r0b/r1VY6cS3bI08jFaGfGSpDFqvShKA5bEG+IyAX7/U5/H+Y6lSN3ZjN5VaetaBVya5Js0nSsjzlZWm/pI2w0NeZGML3JwvSmIWeDP2cauah0" +
            "C+FXpADekCBHB5+qj7kzyeRSXHYtRM7uXtXE7ZJNkeu1b1Cub+IcuS6racfdHrdrCrnG2qpnNTc95lZJZ4aU9lCOnB8fsTcbOafhVS1Gzi4lmhcNTc6xZhK5" +
            "3jjl29wg4oa3BOT64yMfrfBlmhfNyqoRuf54gDdrwwJiXFtbjUbz1EbuDDix5zaBLdPxZMM7ugAQU+SAEguv2iwBd7EWuZS4xre8psglxW+KsJK4uDA03ZPI" +
            "MRmasJK6nSEX4DU1xfglKrOQKxoJsNXIHY16Qy6jpjlyh3aXw64osiIjctewFsDC4ABx2TO9m27dgysEIoeFLOI0GsJ/EDkH1OShZtQHGQ4Ho6qLUGtYD24I" +
            "le2Pqg4bXyQcdoeiIWdYIUhh1OdvOhidWY+cPiAYAZ5GLm4YcwLvpWOOsJsUzmpYSItjroY1WbGmyq/cmKoxjrmIyErOJijxcPxnQG4wLicSiZid1XhSmXTq" +
            "KJkgkjxOpdMpLJ1Cv1YykYTCUL/hFXRJILVuZdKZ1DlybHZlIpmGmirWJARJBuDlgghNAX4c/LmRoxyk6xZno4y46fKO3ydsYGXFCe9iqobIAV1b2aT4J0VO" +
            "honN18IpC9hwkyMn24HPZoCqAkG+6eFG338N7TjQRsiPh8aNKAhOeDUXXEUmPEKre51e1VDTpwIEWHbKBDnQD/TP/rRjDsZTmzdNjLk+Vy7ZpU3D1t98zJEJ" +
            "z7DIkpr8xJjrj/foPMfh+XMi51zzeDYb19etjoic7PF4PfiVDaHlOiYiBzXXra45cl64qkCvQmldn4k1rZ62Efase0J/buQISW5W/T6gu1jjZjzMV29SltuA" +
            "JsKNGXK0xpc31V/1m41m4wYh3KAk2hdCQktr4NeJzpabjcs/O3JIkltu6H4MnTXkmCp4OL6wMxKhIVe3iR/yLUsFit9QY4b3x44czvVUYBkwIjfqji7XQOuR" +
            "MiDXHg0Jy224ZYVw4026QgCWHvuqnSyXfVG0xaMPk37VAesOKEnkQI/dp+qEpaLA2XJPXy+mVgj9Vbv9iuXIpcV/5e66ccxBge7QRORu+LfJaza1vdYEEzaT" +
            "hrb76rP7VKcWj7E5KymJTTWLkVOlcDqlS3JV15V8KHKytHYEl54h3T1KJgklvhZvSghwi/+Iq1ynRJGDKSIJV+HlV6lJiQvIgQI5Pdn0cernPhQ5JoZNV91w" +
            "S1TUTW+xGHJmU6BRCfcx6ue8MOWoBkWrLNvl1GzkcH7CeW404sgR+wSiE+aclkx4btzEcyVzHi6vuViNjaqD6TxHoNOuqpFtv6Ylpp0ZcsjKDUphGzxWtgw5" +
            "t2nj0W1jDk4LumyIiGPOZlQuwTmE0IQqzpptctD4Zy+7pmPOTKxC7npzzbs2Ketr6dnIrXq9a4FGq3XV4citete8HpkhN2yxJoIcaTIg56Y1cOAI9wldks6g" +
            "K8aruhw5oQ8pUOTO10xftWQJcvCHXjbNpM2J3SRyQGEuG83zTaC7OWhqYM0x1JxxnXCDN5GzrxQ0VRQdOehzSXTCtFABSgwEuDeu+UiBzIXQGZrKQoHSuJ7p" +
            "mzY7lpy3vv+kehq5DDQ17YTudilyqDRpcJ1wnTexU8MRtY7QkMtDDfShBbaT7XImzJArQpNWOP8YT6qpssNMdEoMyt+mF88RsYA4pXvt3oUbuDE5IySqYGDL" +
            "tEBqCBNmyGWgc01DzgV9clBT5YVzqisBwFRYlgocuQI0neG6cjLqjHQCPOtVO/27Ri51u3Kjw60jOjLR9xL9nJ1Y27R5gamCe5SDaMrhNEcODXGuOHJkYKH9" +
            "TYMXLjTCQq12GHIlSoCxjxkBnpbqnSKnSOHUUWqmHKeSeASFfY4PDw+TR1jjQHsJqEnYSeEYm46SRN97TPqkeE0fkaOd4zJBrje+OoI+x/QqofMZdBaRU6Q9" +
            "fudzaDrjNbe8akySP0qbTSdSrqRp05rhn15QDk+zkj7X97LjhwPDOYSA3IQy4Oxjtdm0zxayK0friEtQ/CbRqoGQK8qWsclhoxv90Wg0JMphu9vub/Otv4tz" +
            "bKTWObqb7/SjYDsWuIHOWAh2yOVwGobznIacanfatzg3PtNsNgWjCEHsnFp/dGMOziGQoyRNP/iNCSswYWN2YTBBFawjHFJgRCwPHfruqyasrVSCH/OYI7h4" +
            "b5V1Fxq51lvNVnLN513Dz291XWtiyLWviFy24tAnqG1pfd51fhvfWkFEzt+8arb2OXJweauyDn1OOHLu9XVvCG/ZFZGz8XfyGP4C9/pkzV0gB+d/tavLq5nS" +
            "vEIDVsW77ltPXTavaoT3Qi1pQiX6BtoiJr2+dRDfeuayedniY3Ao3uiyw6kXmmqq2NtFd/z9cRwuD12SPkPGhK+al6fQxVvUN11wMnFFXvXyqmzYmBXgVcp3" +
            "urZS5Nbat6/3R9x8MgWjo8V5Lzu4cVDk4lPniLeQ1qhkM+hK+rBUyAblsMaEJXG7qkgh3ShCRK4Enc+sQO6y16WMEuf5wQTLhIUB/1A8I0wBO22uEd4LRnNo" +
            "5RbnY47Yz+EyAGYSvR497cODQpA+tbEDMSDHF5ggIheFdSXYgdcg6mJCgJEJ40O1MYedQz3oM4Dl5Eww5gctE7DlihXIveesL6WPOWDCtNCnJ1QaclGdevym" +
            "MSfheUafWHFuaOpiwTxYY8JUAnxcVizWz1HkXIkjKik0/S0fHhnkMBWGd3Mnj48Oj45pt8MKtXxA5MjXilcdH8cdhFofHmV6UFM6PD7KDHhhZIKcIu3CDbNI" +
            "O7CPIMfH+CyoOk4dVjUmzLugKUUD+oAcHcesQ078x7si1tNm6PrGjAkbDYbZmKO4XHNFnYePQg+aYyPd9Q515jLQ3SAMJukNg43O7gQTprsvtnkbWH4OITgk" +
            "2e0Ou+8K9u1HOGMZCCfata1fwU4+CbORrwUzDRlx+jwHSt0BzE91N/JemI38bbgPocQdVgggciMq/VEU5kOZuEHgpEjnwk7v3AmvYMeZDyfXfSDJW+TEDGc1" +
            "AjPMfBViFQy3GHLjioqs2GXLx9zaNVlJTZkwtTyESbFj9LiBr5Urh+sOfvDaI5RYljaGxOmBFEai6w2bn/LGUyzdTnjM7YS1lVTV1U0TloeW6IQFWQXm6a8D" +
            "Oz1aI8yMilcWkUt5fF7/BfCpG8rVmi3C52gN8N4N7zrlxg1oIpSYF7aGIluOwSPWiLtXq6mxPWTC6+tOtH/FO+9y5NrQRDSbOeDipJBvXepXnQLRtEAnLCrq" +
            "rq9adVSrH7eurq+50UdtTbQC64C+u74BBh+oFGr6PGtrThwkgoHJ1TW61WDNWqZ11aquk0Kr1SaTIvTzYFMOHlHB81bXmofL2tpWCy7fp5d71uzc8jAKF5CD" +
            "ktU1j1bQrwq1WmiNMrAOuWNkuYjT8YTB8IT9XAv3Yqh7azjEG2gHN3HOODI4ClXonJ3yNsnjAZfd9CjHQJKD1KjpVtmyRiesrRAu2zGaQPgcq44UZblAicF+" +
            "t6Ehh54kA1gKLlEVnIbl4gLXA+brDAQYVCDAUsFjjrJcqAFPt7obbpjFGxLkZKJfsck5aCJ2wrAkOGidw+kIDqDjATrKaXbCxJDOAcbJZKHijtP4v4qDiNMR" +
            "Ag+77tC6MSdJCTxskInTknAy0efI+ca6/RxVBd+4jbo3JknupYmz/7UwHPtGMtKYegPfkGzDhDEnei/NkoB1Yw5mm0NQqqJZ700mlU4x+97huAzWCnHu8LEa" +
            "h1+n6LPmRi0xGALH7QbdcpKJ5gRHalLEXmJoQE6WIryJmDcoRN+bSuVGBDlwlMPqIDzGh/00RXBQhwYWa92SA6QK/+xWIGdq39s3ocSH4kn1h4jHcEPjpovX" +
            "N/E07IT30cyDD0QvTaZJVvV/qZCBy5xYtPtau+x2uoSW99A1gf8RRzBHORSZzWYOnAKHHZznVEVl847C5h2F1Nhx5tH+OhXmJ6IcHqCHhYYcMW+ApuANuuDB" +
            "g8/tsl1Bz+AenQudSgCdhvc0z2CcQWmNyuNHqMoWcSFGKzCHc9VRHFq042+bjrlpDTAxQXT8hnv7OkZPTmHM+XtGVbDmEMwW2X19Uhxw/3RBw2xUF5fu3Bud" +
            "aTarxG4VrGvQFLXN/4g0HLmjbOD3qaBtaqpx0aj6id+XLKnQbFrgXypasnbhrtfUbpUiZ6M33fCFURUMDmCNU7R5zUKB9ImDa1kILmjuisj1sCYCP+zslTbC" +
            "jWazgWrQc3yxk8ZFs2TB2iq7XG4HHphebbg8jhRfW/vEjfCm3U3irN3sXHeTDo9r4woKREXS6rS7ZN96JRZifG0FVnLTIWA4PM7AkCAHSnTqnHiDTeB0CE3B" +
            "NjwiCgWyz+hBy7kLRBUNcVgNrLb8nSr4zkWk3/hrz+F2Oa05wVGI5dIVmiAeTdhLDMeHiNw1/KHIOLyoiSLb1Q4vYA0it4lbsLiGHF9SEctNDbnhpLopgFom" +
            "VhiJG9hpEyaF894xNaQrcvf23Q8fb38sckhcj9DywQdWDcfcClfTCR8CUQZPku7oEHUlqAehSnTUg+BQa+FhoV6wUWpN9MZIZYnSREPuhumf+wQ5cBehx4eo" +
            "E+7y40NyXKkhBy92RmsAudGI6K1HZ9RsjtjqdXq7VPlize4L7YR7NmKAPim4VNi4x5wxdgR+tpu0j50XbBPGmzGqn6PIBSaUwxoHmeE6R9VyNWHMjXSNXZE/" +
            "Yl+yWRULDAgSxmmAMAzZo/ikHEFsiVyHBYjI9fQICD3ykbpj0GcLbsEKquRNQ0diFZyIx2PHcHl+RJCzS2v8pqkBq/GSX9AnDf8bo1518Bpb9AME2sxfbAvg" +
            "mUQObNDwcr9VXysXe99UP5cyIckacjaTfwWjkXrWlJX4emKNZqMjWFDYJpQBLJqEAbmZ0ST+55EDEqsolLg6Hb4mEE5CgG2c2BJlANJU4odL3Xq7w4TiUghy" +
            "CcWhKJwAy3iFqtiUzWuk1sP+EOyEYcLTWC4ltyxARAfuE+V0Nw86gHMXPLlAY/ZQJizhyyFtDuF8uQcPDcFLYJCdYUVR7AoQ4OEZvLdDsTpyn6dtMubMLMVw" +
            "Y7Z+Y/QVFgkwPyfQ4jJNjjmm+DXEZarxwTc9dQVxUtzVCbCmCjYevN4pch7/xuYGHjSsbW5uBs8v6vWjTT+vIU00FhiJt3WNEUrgf+sJ6BPCCAjHG364Djpi" +
            "qDDbxiaVUI1coccCqzemkPPXxVhg6Yta/XQT7pqt12lorwg0Odj9NiKE/MGzwhf0zvUy1hfqNSxsbK7eOXKgCu5ed5poyXoIhQYwYedx57pz4WU1FyQgxyoS" +
            "UWCeqNC8Woc+mQ5huWMkrpSZMiZMfnRqXhe9hGha7BAagzFhm4F+u1a139gHKXEn6nSTC1eR9wY7Om2Gk15oBgKMd3a7QvicfafHFepAYffO11YbqD/6GCEN" +
            "fZUG1BkHC1fUPJgUZH2cEDvhVTw/GAuEFg/7h4QJt4eEbA3rrskHbXbR+Ov2vy+AM/+Bvkoq+rc5FgiwpgoejffoajscW4FcEuwKmMccGgODvhcLDS+radDo" +
            "QkQw3hBqmYhOWPNZ6w/GBj5HNO5u4g2nxcdUZb8Q+WsyfCb5gWsGQReDsNGjSkBuxIXQP9SMyOxgkq4ZcLIYggPHviXIifFKeuvMda6jFbyiNu6Q26ZnxXGQ" +
            "BfViOgQjcY0bzibsUypA2ufWNXCDLgzSbWOuxr2XAlxdTAp71iGnAhOOxaMuQomNBTD0zWayKBl0ZyM6YWiKxeL0v9E/wrDRk4bbw/NiqSx9FOG9QcP2OQ9E" +
            "ew8BjUJzBn5AZ1KIWcCEb/GYk0SHJNFDYkonLE+FKlXNzQjk2chtcCP1gmnsCLJVi4j7sSpXy1WtYSUYLbIzJMipeAxFKbGDF0gN0Ao+qw0wfqRHAbLr0MUu" +
            "/wFjDoK09asu4Lx5pM3kyAt4b1CL2kOi1mnBcjB+JDGTgJm4Yg0TphFKb7y3j7mUqHe6tn8AEL8dudZYd5UY82NWo3pgjwdoKur2EpbtvmxSrF6tk4i3Xr/f" +
            "v6maFATkWrV6/SzoN8qmbSLAtCKpivzhoiFXx7tla7Uaoc3xzYA/XKeCNQJyGXjnEkeuile5LdhD2IBXOtHN47Db7jQoAWaFI17Q7AyPqE74pqPLTedyA6dn" +
            "ATcJtLO/DTqC3GjU6QATBp4dZBy7c0bp9KozJCAHtBnqHFzLNMSrdq3TMtkoE/YySiwyYQE5phM2ShuR04GT78VzaIL425EbUyZs0z1ezw371j1JnXKl1nTC" +
            "Nms8SVTVqVKdsOpSj8VCYx0KqUFnANIZJIF5+ogrNZdBr98Sx5yiPkgmfYn0qkJcUNQZ361iqCYrxABsL9A6ArXE+DRUDp+zM0J5y4CcSt/ZoRa5a4qFY04i" +
            "S0XHwXTCN1rBLurnUDnsnAohRJH7lP6RUjz5YOlB/Ej6HA5FyZ/5xRfwX5v6KYPpU5UwmAc6dp8gckPhpFozBj4XVMHTY06StLAwd8+EFSmSy2Zz8J/sEXDb" +
            "GJJQQyGu1aAcwY9CT2SnxWgsqrnxI3DhzOLDhw8X0hH4yqWtWMIvDm4Fxw9OVG63uKSg3zXc54hbR6zBo6LoQ2eKHDBh+s65bB1qL6BvbNMCJpzSnR7gHL/H" +
            "Ci4sHGKhzwozlMMxQ34HRfbk/IsPN1YWn+e9UiCV2c3Etg4AlIO9Lf5AaSt6BBHn0n5tKvyE774MFjlokm6KnMFdc2gdK0liwHKcKlAVTHTC5KSLFKBm4xIm" +
            "Oyw4iHUE9NONm4ly2LFKmPAnNHaEtB9fWAokHy4vxHfDhfDC2ulJMrobiewmqrn4wW7QKYWz6f2Q37cWi0uqgJwMUSeDHDkSg4Ics6JOGKPvbA0hMDpBDlXB" +
            "JzzIOnGms5IJa7YQbtQJH2MGgzYbap4rMTDp8ZTretyYUsSeDSwtHJ8sLC8GyhnfwsNU0nd/AWT5IBrZjyUOD9OZ0OIDaWFlIYzI0YXi7/ywQRhzNnpAbThm" +
            "1awjih/FmAMmXKvhMVTGH/CHzmrVOuqCvJVatXaENdesCSTgN0Qm7NegTwJqbXzMqVIgs7j0PFs4uP94uRi8v7z8/P7SMsrKMsD3YDF8WvdJ93272fRiFCyT" +
            "ZF3VZIP7RKaQq+FTMcpYAJ+F1hEufI08/CCCkciqUBGwggmrToedWLIOOp1u0+dwOsk/rB22kMf05AWmmA79ODoD8R+7sWZfdWS63ZbG576QdpML93fTkZPg" +
            "0mI6tLj81dLyo29QvvoG4Hv8fD9xnN0P59MnBxKonGxSKCSrjJVcwnnz2IgcMA44yunhRyqjeSY5qcbDHbTiJAFli7yPVazEw22AgfcKy+7xeHhbGLSGiyiH" +
            "KRP+hE5zB7GF+/F4JJ28fz8dWVj+huLG5PHS/YXFcP4sGkqHH2a9kvNBKiP9F0PuWmMlAnJjGgZcNVhxoiqYGp9Zy4Th2FBeQ+RIDE2vaPpL4qohKTWEQRsP" +
            "iPQGNHbEaHStjTlALrqwlI5GItmNhWzo/vI3EwIDb7dciUQKz0OHyCNOyquSwvYQI2ZjZ3MCfwZmfoL0myhNgPKqVEkFyPEY9DaiK+F9duEC1QL/1jUtbuu6" +
            "aPqbvt3xrc3cNYUxJ+8lHiyn9yORdGil8GwJv1KjPH58/3khfZBdOA5L7tBhOn3o+/xTWd999XWdsLYM7BosEQw1Gj2JWHLeSpADv7ZoNLrvFN9yKxadkBL8" +
            "aW1eu0/TZwjIQaBz4MHpbDpd8kfSC1NDDqFbvr9WKIdCWecXvpPzSOQ8R3i0vm89zeVzOfy/JH9oKpcjNXlU2K9jTZp0gP8meB+sSd557AiCXG9GXAgTO+FJ" +
            "dTFB7u9kkfR6c0EpkY7tJZa3AkvLZMx9Rccd/A/+5/HD5fvPy6Hs1r1/SlK4UNhfVcUdvyB7U4NvmpUYBl/1ji0PYY+ueBG5Y5r5h9lLULMEoxA74eHlGvFj" +
            "cFB1cWY4vGZjDnZe+cNS/uHK+uLS0uMlSkeWHxkFGcpCqAJf12era1K2/Ansb2UROeJPTBfQVYed2wn3qXWEXQGFtctBaogFBXWVYMphC2w2XYjc0QcsTyk6" +
            "vQlzIRyC9egKAQYmycjDjcPIw5Xl5YeLSIDvLy5+DUiBUBThfx8v3l98GiqnDlO5UiUJa6tNNiI3OeY0O+GBPsI0y+Fd6zyD4QMLBAJAdzXkwNsmMEOC/hRQ" +
            "UEgCARFx4acfdL9SslY98xFdCVy7v7ewcFAtl8ulYiGbTsZ2Q0Hf4/v3YQQS+AC1peehaLZcLOcODnIn5XwohFuwTyaR61ar1VrUHwhsCsiBNag/SN7DX4aa" +
            "jqGPJfHnhmB0RPS9Wm44npVrUrqDJBAEhefyaqzi3G5TWC4bz15o93BxMVwvFkulUrl8WimVTk8K+XQ8Enq+vAgAPg/Hs6XK6WkqltwKJvK5cprt2ozIYbAc" +
            "xYGsZHhOiR0bYaMBz2yA21XYwKrASoYWxnYdME05R+54VrAytBNW+cIAJn+rwmKmwiFoIl/yLS0VSrlCPg9LYSaaiYZjxdPT08ppMXuUzJYrp6VCLpeKpiJb" +
            "sUI+V9lT7Zp+zoAcHWq9sRG5yQjDCrE8tC6ecI/Nv0f0TA6Qo/a9Yhxg4vXc7/SSaI6rQkcIENEnMTQVtu9UpURI8m2tLN8/OM+fnBROTvLxTDK8m8nl/hsY" +
            "Q7EEX3Aul0F+EctEQ/v5QuGkHiKznIbciIcIxtgR9hN4xBlHzvg+ZMzBwmAvkgBriNydrxAT+jk25mbG8jvWPTCZN5ww5qILDxe/frzkK5cKJ4BLIpXa3c3k" +
            "CRnL/XcBht4pKcZTifBeHoZleVwLEk3T3yfnOTF2xKwxV9FDmQByZQuiqAWjB0SiR/l8IetmAZivYweaRA9K8O5tqImiz5obP8ZDuCoKf34hzF5Xkbcyi8vL" +
            "wHRhjcjDmDs+zuzvHRcocJly+SAUTp8XgK8mEdBGrXTShD92Q1ghxg3+wFgBHpGIgmaKf7YXB+L7oC3xVQE6XZCwEjDqw9F96Cxbdw7R56Grm+pUsjlDEAlU" +
            "y7lFS3R46QzZqAL5KJ7mi5lkLrp3yIErlQLL91ee7lcLqWRmf/c4Xx3fNP/f+P+MTz14HiGeVGumOXuzQ7oWJuKmW2OzqXJjYGoFxoN++xjddWjJ5jAPHbjK" +
            "Kb4WJg5yuB2bLTBSiCtEHytLgUQJ9lvAdJ8uh85LmcNcfD8Bo4ICd/rcl4gdhhei54eZ+F7iJH/6f3GpHLcLCZ0Jj8E6AlReYOFFPOb2kZkTDTCqOAW7Zcwo" +
            "N0DlEtMJwzsp6p1nvjUoh3v0dNWQUIPNhSRCKa1x8yhM3pGuE1akZCIcWoK91crTZ8uRaiZ9eJDA6Q5X2VIltLDoK4buf7UYq6YiMfjKizdDGDbt2IN0hDgQ" +
            "imNOix1h03MWnk145Qws1wkz3quaIKeQJr+qI0cJMDEPTgeCgdB59byagIKNBLCJSUuPv0Hgnj1/Gjk72Y/BEguLbC5XOd16HtqKHaZCW8/u75az+WKxfA6B" +
            "Otql0OJioODWxlwdia4HnQKqcGe0E3YB/Q6UCPVAe6eAwI2RCVevkcLgH+D+bZ/sH2vtOomc4Yxfi4or6DqbgmYT9iJ5/+LyYwQOoHsWKpSKRRhv+UKpmt9Y" +
            "iORjqc1ENgakJZSHPUYxUUrtbi2Cun0hgft4QVcyGQFhbPS4OTMEULdQs2nIrDGJnFnEeSGyd2NV0M9hPKaHsMlC3ECePTsonZ1VTitn5YOlhysrsf3dcGZv" +
            "8fHy8uIiNj8FZTrg9vjR4vO03aCfO5iNnJBZo2vwXhpYgxzM91fr6C4yhZxmMDyNHOZDuqDRg6l1hPwgVEncX1mhwBHswtHkYSy8sgCr7UP/0fFhFPb9uPZ+" +
            "vQyDMh1ZXHkEuvZHi+CeD1Y8jAmjnbCT50afQo7Q3ckUGwNyFEtp/J0z4aHKqIcRuTSPJ2w25rS4EMQ6ApS1+d3Q4+WnzzTonj9b+fr+wv2v8Ohmeem+7ymc" +
            "hz0mKvUVRG6XKj6XF+AQTFF0JmxmJyxEtKqZpdgYjMMWrBCBvb29/ZNisViFFzSuEEFoijj0FUJDbjAu7O3vHZwUT4rJvf1dFw6arcw9YMIrInLPnsEoe8QO" +
            "IJa+1lTERuTCSYbcuAHP28sU8WXg/4XgeSJyshTa290LG+a5EFyQgME6PoVLUhYwYWXAc+jdykoEc7AYjwsR18ZHMgbfJVlaNeCerjx+zOHip2CgIcaRiSdj" +
            "2LZ8P5DCWXLSZtNgJzycYiUCT/Hzbdtd64SJo9wVCf8rIreu2lSiE0ZjK5piA46XUoMunnt1B4QJt2GWAesIB7G6lN3ZyCJB7pmO3PLyY5OzCBiZT9Ph+6QN" +
            "9rnHboLcYFBFj7k8tXwAJgzmZ1tgDEZ1SngeRhTR8D+qFj9SQccIRK4PF5xaoBN2tFgmGh0511SKDYM5GHrMrfGs8mwkBPNLy4yVENzwY3382PQUZ+VpdmuR" +
            "Ifc0RZhiT4sNKeiEA+bxhCf80y0Zc0AHQltb4etJ5FrhLU1CW5iDC2pCoVSlcgZSqSRDoa1IBw0noNlB3WzCcfa5ciFrqSlyXz8v+JYYcivHiJz39OysFIJH" +
            "ZPgjYqFQaBdLLQx/tSW+T5lyYw05SJkAFxXuWMt0KPo6MORmapmSZqFvb8jZF/iLRZCArDxl2D3FwwdT5GByi2QX2Hhc8h3xDYCfu6WzgTXkUXFnaDY15Prv" +
            "i930P+T31ePRakXkRqKMeWzIJA3mBXG+tKuG7Ixf8uQ2vnr0zSM8cXgKgqc1fEnQDqy/ImeIXy0vHB08WH5Ixtzi5pGN+YYFSCww/ghMC3FOCojcxPtMIXfn" +
            "ERCEnCQQKXNwiVbBx2hyQLZCA6OAnbDKTBcy2IfBTfYQcGR4hKvl48fL7LTrsT7HGcH75tHSSv75IrQDkLAdoyfMMPEHe3DXKLVzAIXm4GZwTs0kyEmJOOLA" +
            "NqOiErGrIURu786tIyayudy4TGNH3Pa1jvjuKxleXKFr6SMC2dffzJLlBWoA8DUp78b4/LQpfK02PWREcUYeDYn7do76FlhHaMgNxieRvV2kxKWj3b3dgzar" +
            "MUjkuFQkUkpCU5TEXBqxHf9G9hkOtUfLjx6xI30zIdXLi+kIKEEfYU/Y8kfw8rVCsZTHZ2RKxVKWsFz4EcVnxeF9EoY5LoNPLzIp4ztUoF/6Tpmwhhy12XR2" +
            "uZ2weWDhlGiq6WnryIHVc3zpGc5u5FT60aNvZsujbx4HEeHHi2CM+OCe30M0SAPBY65hCBkhBBYWXOcCFmdzAeRgbiHnrcdAbsE8uN09hLnOdwnVR9Q8mIlK" +
            "mDBzjEhAn402cWFA5D6XPNnnKxQ4Ct6j2eDBBAf7tKWFewY14fWYxo4gQSTIq4HlwxY+CylxaMzmXeo6hzWGKbh350zYxmc1OuZWb0iUdDtGPxNM0idd51i8" +
            "En2es0l7iaWnmtwy8r4i0K0s/xfc796nn4F88R/3pHuyEmnqTPhCGHN9HqbE4DpnrLFizKnSASrR+vA6OWCeYThMrqBucQ0Kp0chQbbUSeTWTyuV0yZBDlbW" +
            "4PLTp0bsVmYNvK+Wl/4uPXjwufYWn//zE1naOi3hczJwsH2Co9APP/YF5CAxGBx5n08gB4+vEDmt5C3Y8bu1iLeGvB7G8LiGHX9COHgla+vS06dTyJGRZzbR" +
            "LcK7A25fPtlGeQImtp9+orKpS1tbi3yEMeQGJOf31gRyvy/Ryx9r7Yqk9nJdVvToYMc8PC7G37qcRo5QYo7cs6dPp8AjfBjBe7Ss87lHBLh/l9a3v3vz9td3" +
            "797+67vtb6V/3FNkd2PcpUyY8DlKtkXkwCXMBDkebOGuY4GBsYPqvQJf6RHdQ7DnK7AeHNP1AKdlTNOnOBUdOQwqJFoeLj2dIboNGJOVx2RJ2P7u7ZsfXr7c" +
            "2dn58c27l9sw6/2nFO33qCcJWOQoxE4YHUjQuVoHjLqUkMKQhBk6gz9AlS2KLuTs6Lsv2fRrBeQcRGmiJdSYsNnkyD0Tx96K4cvl8p/Sv/37J9v/evP9T/9C" +
            "3H7c+eXl9+9efPnp31S0xpsO6cqUJhS5EA9tFZqixHeLnCrtAfMs7kV2I2hFf8XjLnvg7Kp0FGEEGHeOXTDtKtbofAgJasDSK+8UTnAAuWe6muTpLbIMs5q0" +
            "/ebVzk8//vQ9Qe7HN29ebn/5j08VJdAhHnMb8KxSnD8dLARKpxQ5WLqgYhcf6OHsPArvVQpJ6p3vIXBg9e36OQRzDu+KrOTQVHtyLdqmLz2blFnILQJw6y/f" +
            "fP/6x52fALidnTdvvtv2frH95O8AXUn30py0Ezbz0pQsjVcCG+sr3OgfwbxClOg484lMeJXGLKUTHudUECWt7oarROSePn1qgM4Uv5W/45B7t/P963e/wMf6" +
            "y9s3L7a/lJ68ePvik3vgSzUgGcC4nbCDWAVzRTR3xqH2GFRLDAHWBv3OwPIYOTfcH8JtcJQ7Mh1zLGGmhhx8rk/fP/JWpHvSly/e7bx9sf39m1/e/gtx8734" +
            "5e3Od6jhSpiMuYJpPGHJsOO3EDmbFAUDtxLaJmyEQ6EIOsrlQmHkpuFQYUK3CDpY7ByGphPxa50GTh99FFUwOoEh9+3LNzuvv/vyyYuXL57cl77cfvnux53v" +
            "f3oCyO1VwhjfCY3tYvzpaBXcxhqSyAir1rn3UiAcDkUtRk7+4IyubG2VydGBpmV6+OwDhSIHH+qbbcn77T+lz7dfvMHPdufNxGufmGqAQ8LgU/Up0FLkGJlk" +
            "1q4sOpqoFDbE2QRSSrPKj2atELch9x1g9ct3X4Jj67cvfnrzcufHX3786V/42rLudXbCeTilu+TtSFTc/kgP+cLZsiXI8ehCLOCmYO06GtJQ8bQgBPphO/42" +
            "hrwcUE+SxQ9FbgVe+8sXb3bIoFvffvnmp5ffAzX58ZeXXpgBFeqwR5gwmsjT1wC6y3xbFBK4ZB+s6hQSZ1OzK6HM/M59qjuGc+nj23J+i7Fd2VDsI3IPVj4U" +
            "us8JnQPkYHF4AevrT9+/AuBgxbhn3AgUTTXAwQmXkr4h2NWdnhr6I5FIGPMm75dLpROPfvYFJhDAj/fb8KsQEWSfhHSFfq4wrQhjYhzpP5dXPkwWpXv3vvzu" +
            "9c4PO7/8+mbn1U8//fgj2Uc8kcDpMF0Ow78dY8KRSAxfIwWvcVBicooz6xn/1eTMHGsy1tgJ04Whs64jRzNrTCuHXTSGtU36/fIZDLrXP7764ccdHG4gP7x+" +
            "u/033EMM9DjXe1w/t2uqAbY6wzezE5ZoXKZuk5x9Ud6LTNjt2LiCwiGeLBEjXSTJBDm9RlV/M3L/pkjbL3/56fvvfyAfKkx5v27/7R//AM+QQfdAY8LUOgJ0" +
            "wvAaIar4hVwagxnSHViWtSrFz7600zDcfbk7ohsES7tsFkZYUSeFepioE4qMeyr6P8Go+9ePP/9CR9zbd99tg5snnGXw/MtCxOrxVDi1WQ5Cd+0xtxEGNmlD" +
            "5fBp+bQUCVPe2zuFX0fQFClDARPQ2EPwC9eCdZz5svgrTGp+V9y+z+Qn3797+fLtu1/f/frDd9vr0qcwybmL8Cw0D97Ap+OE58dCDB4TJWqGUyaXmuKB11zB" +
            "O921D44hcp+nrYeEpFqmlpvbn9yQUeigqb6FYNYslPI+uJWIgk4mEL2Depuogh1LvhCH4Eww5ra//ZbqhL+UpC/+9ok06w8X6K7RS1OoscbXkPM50K2uX43w" +
            "NAuQW1ccMuZOIzERZJJjDn4lOXIjSvG6Qy2PRs4kQriTHj4nJoJ+FzE40/YT/S0+/XdNPS0zPqfwnGg2oMR9phyWbTRaQJEjt8dTr1mCHDg6trzgjUHguWTK" +
            "YUCO6ISHTSE7H+oAOHLcbzNO48I7lIwQYZg6PMdBl7t5A7a9WhhhGahs4GZQsxG++8Xntn9+jqdf4KBiIvKUZ7C2dTgZkvj3qBy2WeUZzJiwi8/+N/xrXWVf" +
            "a9scucmvVchraAg8tN4hNnaG3MqjQVhyyP/x+ecPyIrxXt3rNHKliaj01vhU+2FRiIAPZRm30XYoh3GF6J6C18IRNIXtxvytDrpC5MIRskBEMHzZOvgBly50" +
            "PEfjZgRYcgpucTpkeXDI3xfHmhGElWOBwYJBYjoXS5enpFQOayNsAjlZCtKHhyM+SbYyTzWMvJ6YxtvASiYz3zooK4mZ5NEQVBvGhBpaNqaC5kqxC/lEQ+We" +
            "ns1lWg4m8n3N0glbhpxCzr6Q9+KbEhMInQmvOhy8j++KWIGB4cQ1WkdgE7fDAte5TtcQsumCqIu5KUWMG3blmO0YbOQhvRembopCv0C7w+I+cbrbpUYRxOLM" +
            "oRp0wqbcEcJGgmbbkhxzQuwIm3H3pclqj1mBrYom6US8U2PugrrnCBmE2PrLtTAsgvxonxt/TSsVdmfHK5kWK+KVzERuMM4jScb8tP4wmQvLp4eEG0MhiU0K" +
            "a9rFiamhz3MCch2YL08T2NmAHEb9G6LNeQaa9vjcViHkFqh3hWz0GdcOZ09p82l4AhqY8IQ+p1mrYuRMIseCL3FnnLaTxytRmeVha5UF7b9UjGurhlyX2tZg" +
            "n6ZiRE6QOn8Rkk1tehTuzV52P4a4TGbIjTBKOrEcHiKxwzN+LHigwKJu2En4jQs31pgj54KmLPSpmSOHWsuqA317geqRaJFRYIGBsa5OxTN+u4HhiQsDDRDS" +
            "G969ZpNFF7oashUCA4WIyA0ocjBhN73Mfq7pYXbCDQCMFC7cfFbjFgt13lQnp9lQAPbrUPN6n+FwqMXYcBAeDtuLPlBrsmZwZTS1yFHtAioahCReCUbuA+QG" +
            "VkXuI9YRGis5NP9aHfxrVfjXyg2Gr9ziekBcX/lHesVzLzVoTd/EPr9q8I87mPhaB7dZ7FsYTxh26jj/IrNETuspgXKiTud6tkKAfYy0yRaG8iHTnpSTYiGk" +
            "stgvTcZQYc3gTfoqAnduwk0bfFI/6DP3lZtToiJRpVWszqDjMBbKlMbhmlE+zWnEXVCjnJYv0ckEO69b4FOtWUcQutudmW15tT/JStYEekKR0+b69Snm4pvK" +
            "WbjRE3dxMTHZHDMY7huSuBhODTWLHEvjCbe74A0Hu25Ersk5rcaEbcQIwenYaHEmjCEjqMcc1MQ5yyWz2hp0tFFuDGElOJFGi99Ah9wZhogTnoVWDcHOgISi" +
            "HBD1AEsmz+yEtWiRPDKl7jdC0885pC3L4wnjmBtq2/qeOAUZ7ISdfPflE2zTe3q2VjKrGfZj5mOuZmMf1oZhuotNJDi0GQNVn310Yw7mObTucnPjrxP4haZe" +
            "XTgIAysw8cirTZCzSx4M9ZXEmo6OHAQXgtoTiFYNOgDIBs/7hHEkB7AzHlU1YOoC5GAt4DWaEMsHfA7afOXwhknaUC7h7HimzXO0sw0LtKmGV/nufJ4zEzQH" +
            "azpMnHH6em7WjG4mISxq6wa9E47CFq6teX217SJyNIf8xXSgI4PHnKRb5HRnGQNbuLYyayp9DJIdP8bI4Q5gmmjICX5fAnIKTG9+VAZgjUz73HA+B9pMO9Tk" +
            "OXI5qKm60ExVP+4BPif4fWnbetjxi8jJ/EhI1vJDoDLAsvwQQpYLMKzWom7oboiiryFZD2iTgBzmL9hE1V1c79MZXSByWSjUyR4CCgQ5hLBq15Mj0PQZNPch" +
            "9xpkdi5mcZkkrmgvUrfI/sjCbMuSGMBVC1Myw2PONuNr9bX1vAd0zdCykDYUAhh8pAbkDOIfivGEpdkRraa/1l2L9q3uckWQBixYJHbERogY0lG+2gJrtq3U" +
            "2Wml7OJNhhUiDk1naMR+AbcoYp9N9D/BFYIUuHNIEDKLceRgGYCrNDknlnlQOMEbHp+dgps0Cz1/NjUpBvAKjINcRSu7HHTOW6Er6U7sw/XYEWC8SZHT/Phv" +
            "uAv02s0kK9HkcvW2v0JDzqZ77RvkgnuS1GYjZ2QlVujnIMmK6r3sClrZEUcOw0psXA76JKzEpQ/IL9vxUypLmTBbM3hKZfQw7g3qq+RyByfSDqpAZlGIVb5C" +
            "OG05jBQhqIKx0NGZMC1gFLUJLbCdesyNKBNedRSBP1sRO0Ltzxxzrh6vUYjBsBDD2mPIIZ+Z0AnLtx9nMR1A3nTMNQxkxJyVBCweczD3gPfv3gn19y2Wujpy" +
            "MJVAE/gKoxvEcHy9Dw66uJZBgco+XrKL2S7QcyGFTroDHTkMsbNrImHkHzHwMC7grzRehYP8rFgqakKaTuFZdUPBIAnNZJn4E8OrZO7YMxjpbs/BLby0Wc2g" +
            "Cj6cbZuOU86GdrraZqHQiGYzZz6e+O5L8z3f6E8uqZvj3yqWeKP3wR/CS0gpHnCJyEF+iAGxCzP4Q4z4LrzhJnoCQI4QYOi3aUAuYyDS/KoqIoe0OdAhvNel" +
            "BhG5KD3ponNYgM5h7Fkj/aGCaK4ZlAnD5Yo12ZbZjv+KUN/RiDFhtCvhLoYTptaDUYOkVAYn/A269cc81QJycmYyeoe44wfe2yO8FzLK9TkB1ijxtFH3VBCQ" +
            "8YT204oM38Nxe003gWBfIgVsZMhrOCFNnkxiEjn4JJ1ws4ypBljTlfgJcphevk8C9omU+Dd+q1YgJxNOu8Ufa9viHtQ2vYnGAmuFWVP4hgYVCoU5iT0fks0E" +
            "QU5oagJOTYNbNkbMrNkIAYarRoT3nukFLmfoXL1VFsOQ1gz3wehCVaHPYGxpXsNbzTl71EvTGNt1wreEIRcTtXFGhYimKyncPobqEzphs4hWFYNtuhXIaXwV" +
            "Rc+lYdOJK0POh/peONujdsJwtreBRhF9OFkkJhC4QvgROVQX+6+ZBhhODWlqZjtaihFdiRMmcwMB7tG4EOBawXJjdauoHD7RwvDQyPyqYqf3QTcIYHjoTFek" +
            "fT7yMaeIdsJ67AjR5svbJlOXNhwBOafoaZHDTddsAizuviYSyU1H7qsIGYSsmecC+3u3iRYt8voAokoGMIdPm/lDeAsQ1BFJ8g1Gd0xC5xga2eR3SSBJbBog" +
            "cnB2ACQ6IhPkQGeKz0ufnGi096Q84lEgeFWehI2EYJRlY7TIfS1aJJwWCX2sWVuP35OayrC2HnErME3xm+YmEBnDjp/WdMcXXMtktI6IGnhvn3GZqoEJ7+mL" +
            "rBChtGqIYb1rqZemCV/VpD/Q+dwQz74IcqMuRY4ofiHcQ8PDbb60HT91GmbIEZ2whhwSVwPvDfZJkjRAzk4IOWHCNDTOlhAzTSXRwSocOUKA9zBYzmjYs8jX" +
            "8BYvrxFXcWqxm4xjzkYGVmPijF+0KyE6YSjUhTE3MAaqDmhjTiGTIrHCpgFeZkZiHojBcizzb/3tyPVF5EhaFywMZiPXm0JOSFUYGGjpbxghn4lcbwo5Ow1l" +
            "YpV/a1uIqimEs8Q/9HIqN7oN23zcq3kDw3QCiz1LwAWRG8O+lSKHCuStUFCwn0O98RkJpnmGf7ELn4UkuYroHp1XzqoUOdZU5hHnN+E+AcM8h+E1i/g+axZY" +
            "RxDPYOf7DiT6E6eGBlnn6Q58bRPkDKxkcnxrB9SEsCjsQHHMkTM9NVSNkTfPLbOOQOS8jK8KMdOAuKbMkXPQsL70bA9dHDZoig2nsjmN3CpRILMgbHl6yIea" +
            "DmYbF6VGES5HHrXE5IumumVADlcRLbOGEE8YDwsH/D7gNGyVdcSkH7+BsHzImGO2EMlJXQlBrj6x++pP7NSjBqMIw5jb/cBsLhVLxxy6JQT3Bdl1zEDOLjn3" +
            "eB+eAccLyUeK6Ok2iRyEjjkQbrpHokBgvg3N0CyK5hbYloakQxk8FosVT05K2JSB52gZhOriy+1hBqEW3gfNLUjThlXz3Nrk6erNujE/hLC2+oQYOfLE4JtA" +
            "bqadYVZfZB0mRhEbwtb/PVmrLLOOEDNr6JSYEWAz5Jzy+jWx3oKcweSYhugimXnDZptxWkwnTJEzEOsRtQKjEx45m49C2mGmHIZZDe+F6uIgCdwGj9ByzI2m" +
            "7nNmsXWEISdJf4LGmY857bChsfp7xhyzjhDGHNUJT/gj0s63Z+ezOifJ70NuxJGTueqAITcyQW4k5Cz8UORGJshpsbb/bMiBJ9zZ+Xl1iNN3cGsrgJGrE+dQ" +
            "dQ7/Dx1kHMHgVpA43GHVFV8GUsFQMDIcj0TkYNLfgntk4MoaAtsgt2FSxvuUJzJCDscJqA3SpsH4Bh/R4o/4yJEzaIClCaOIme6aVGPnm0DuVkVdnRNgETmz" +
            "zLfjjyC60PuRw9zyxIahzxJq0GzLSFwHzLmaGPqiizBhurCQ9KmNHSiQ/UOWuL7Kkau5oTNRDqMr8YB7SRDrCBIjR0Nu0KVpgvYxtzLhxlDTp69C/ZAHf5Yx" +
            "N54ac4I5WGbK0jMGk5l/yGappmHMFWZZR1BDnHPBYFgLhKOKJsTjj4GV3I5c50QIb3ByiExYRTNjqC72GXLu/f2D/RTW4BnEGRLkgY4ccDC4MqOyea5xwDrj" +
            "/Qp1Hg4C+6QF5MC+DPqU8EPPwgURXEHiJwWjnFgRLfLDkNPOISQhf6tmDqadtwoHEj0yva1Rb3SHwapQ5WurQIBzfPne5y/GkJs4ga1Jvy/Mx/9wjjkterAZ" +
            "cmhBQXOYkQRpkDN4ldk5bGrIXcMcF7et2vzEtA7tJQzIReFKlSIHz9KUw5geE7AkiYl5H0SuQ5HDR4SwETwnMFMa7NHwJchZHRflN4UTvuMxZ4juR1TBq0yF" +
            "K57x42frkDapUSKcjxmR4wae+QnlsFajZeczjDnFELH6Ixxzgjp8FnL0re2zkeu9BzmZ4zSaRK6nISfPRG7AkJMFAq4ZXFumK1mnye6JBEle0knkbFIcsoOC" +
            "nJ8ngZH6FW4Fxp1x7AGoTgNZrg3Z4BORg10HXF3CzJkbwWAgQrcO0ITZTONB8vhgMAuXl4i2ORgI+vl7uviL+RHmDFxQ5AUm59WTO88q/yH6OZZjLi3m+9I2" +
            "SxuCG5PBycSIHGUlF5r9XI8hZ9SVFEQv61tcqatT9OTcCuTWeW5l3TqCJ1kmny1JxIw11Ie5OyRx0+nk7LDBwnADCwNJjgzBcrhSF5cKyEN3Q9eMLrBgVOES" +
            "+zn0oQvekMyZq7bgDVwRxRsSCwpwwK5SbbPCH4FLABeisQMddIWkXabvg/z57jNrEOTkmW5MBDkcRh1ZN97sGyP3Gd01c+Kma43Hjlg395g74AUtpolGkt8/" +
            "5gT9HCUsd41cb3wj5JDXk7fvl+jZl03aPckXclFSM+DI2aXVfdYTE08DNz442LMRbpxHbgzBJvejtClJC4V8jXvMhdhVBdakxQszIAfuBvxlIgZtVgwuyOIb" +
            "VmgO49G4DLc/siaD0C3nrfR9nKOpCKUGg+EMDbmmceOR3pTl9hIGj7nGVL6gSeQUPWVLfZZtumX5W1mOub6pDDGhBiKnwDRI821SptwbEeSuoQa22/26h3Hj" +
            "upt0dgAThkuRuNbd0JSFppoDCnkwn6Uec1BTdUENK9htsoYcWN/qnv1sR983HtOomEKTviGRwWiP8uc7HnOD2yxyLjWn4Wvx35ggxwOHadYRF27G8Da1pokz" +
            "/p6un6vZWaFqEzk2aZrIGTyaOlRVDBmEhtZomfSULdMyHAnx50ZDXs3GHI1hPRjRqBswnuoaclqTua8hFoj3EikYkTOMOT6mpr2XtoTXBF9DC+zn1vy3yiZf" +
            "r9RNsdqD1ILXbCKl90JhgyNgbFrHJokXZJOCmBWVdqbi4M/bmHpzp+E13R+FT/VfQP6gGDm3iyE4jTGUo6GPbN7Z0HRLwfg+U/cxGVFmoSXnY+5PMebmyM2R" +
            "myM3R26O3By5ucyRmyM3R26O3By5OXJz5ObIzZGbIzdHbo7cHLm/KnLTKfput8rijbJNno85Q/h/DC/F4yyJYMkq8yhWfhvS/2uRUzHniFE89lnjjEFHPLwC" +
            "Mb/Kk0rKfz3kZMl1ecrOqFHc/nD8pHW06lsD8XrpIZcKDuyQDCDsg0MryV9hhtRRzSLE5rtD6D4C5MgZn6q4aiX+d4OhUvVq0K2V9hOtxtXlZfOMhOyUdhvg" +
            "gg9xRQ/wOw5WR0fuRC6TKV+dZDKZ7LFTSp257u6D/Xi+VletjEkJpRBat4WHud0gZK077J3k87nzuhdnvPV6xaNsQmbWXWnDAWf7pXGkcFmrNRq1er3eOF2V" +
            "IhBGRvnLIAe2FcR4d9N13vTLKhhpY6iM8Ait3RxKsoM2DdkGmNJC3LRxSApel7Otwkl/H40pogSm8jmf9qRCa+POoLMcOfAdH3f6nZuy86yfkJT0uOSXbYAc" +
            "OGipTjnZDUBUhFwDzbfd1VNV2UhVWo1WNReSfIhpqJDL1es5kEIQQiSGwMxH/asgB8ZGiXg82Sqq5zdnm/lxwY3DK8ycAgE5DMrUQKP2MJizAiyes84VxqQq" +
            "XYQkZfeq1riqo1yG4TLbWUWR/1rzXGgUl6r1enUMLl3o8hpug+1pvhiI9xE5/FrtUrIXBLbsLtwkqlW/okYabRLUKtHd0v8VMtd39rl+DGurzSFnewHp4iQL" +
            "1ogysRwPty4ajfp1OD7gYw5sosG0TpF9tYwUuUKTYH8tt3+Sy51fFvBrzZ1AXlLpYBy5q8/1YxhzAEfjVHHVi/42zQOu4jzndDvdiv61ylKlQuNzuFR5g3Ra" +
            "U1Lt+uX1RaPZbFw02nRlOfgrIaeCpf++5K6XwdyVOJkicnuEwenISY5qSfd9IpR50+PyuEqXyPFyJWaF2Uv8NsvLPzVyqhS8qrgkV70kr51dhyQbHXOqSyYr" +
            "hAo21Ijcar1IpjBZpvsMWTotS9Jep3p4eJisNg6Pg3BlsHP010FOll3lPrA3QE6Sti4bsGLSMQe/3IlegPE5STkrG9fkjeusvFG/rNSbDZTrXcymNIj9db5W" +
            "BezO0xhzHpCzSZF2Ez/Y0OBg6/B0HIp3tw5i8VrVhUPsXDbYde/CalAaHqT2FY+nfL7mccBNIrclaP1fx+eOxyUXqDycuG8FPK4huJd03Gn2+pWUL9EJno1v" +
            "rhK4xS9c+gTGoUrZa+/hOOOp3iQcUonsI1Q5Pgj9hZDLnK8T7UgdVwAgvFXguclmMb5F5jm/PxTcYHsNJLvaps1RK8XGJbfsO4WvvHSuYvh16aTpuSt1yUew" +
            "b/UAed0rFU7HBRwuoEWC2lUfUQLIyZuAFj0n2E3p40kFlUnCn/dhcrSDTPa6TJIwrTVK0l9qD2GXDtoXtfIW+RgVnpRLgW/3aByA2CIsA1W57taUSOBVdxUi" +
            "mNql6FWtEiZbj4Px7l9n30pphs3rdYt6X5auC1KaaF8fTv+GhdPnlAmmsuJy0vs4z87vTkH3EZ1DyMp7mtVSe3PWrlShhPrO9l4fkTbdfKwoqizm58r7hG6T" +
            "kQsUaT/z19Km/7HrzRw58w9Wfo/qQJojJ83P+OfIzWWO3By5OXJz5ObIzZGbIzdHbo7cHLm5zJGbIzdHbo7cHLm5/Ebkdt7NkXuf3JO+NEVu+94cufch5335" +
            "+tU0ci/mY+498tm9J+92fp5E7tWbl1/+7d4cnVuRk16YIIefq/TFHJ1bgfv29U8/TyP36vUPT+bQ3QrcP1/8umOC3M87b7/7Vrr32d/ufTJHaYqP3PvsM8kp" +
            "fKsG5AC6l9ufzlGaJU8MwBmQ+3nn9bsX299+OV8npuSf3icvXhuAMyL386udd+9efvdiLpPy3ct37342ADeBHAy7nddv3/46lwl5+3pn59XPtyIH4+6HuUzL" +
            "qymcppGby4fJHLk5cnPk5sjNkZvLHLk/Vv4/2r6vp+D99pgAAAAASUVORK5CYII=";
    }
}
