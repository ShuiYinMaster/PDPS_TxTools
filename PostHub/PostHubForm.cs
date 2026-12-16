using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Agent.Core;
using TxTools.Common;

namespace TxTools.PostHub
{
    /// <summary>
    /// 内置 WebView2 浏览器打开 Siemens PostHub 机器人库，下载完成后自动解压并插入当前工程。
    /// 页面下载时会校验宿主是否为 Process Simulate：通过 env=TX 与 sessionStorage 令牌握手。
    /// </summary>
    internal sealed class PostHubForm : TxForm
    {
        private static readonly Size DesignSize = new Size(1280, 820);
        private static readonly Size DesignMinimumSize = new Size(920, 600);

        private static PostHubForm _instance;

        private readonly WebView2 _web = new WebView2 { Dock = DockStyle.Fill, Visible = false };
        private readonly Label _loading = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.White,
            ForeColor = Color.FromArgb(90, 90, 90),
            Text = "正在加载 PostHub 机器人库…"
        };
        private readonly Label _status = new Label
        {
            Dock = DockStyle.Fill,
            AutoSize = false,
            Height = 20,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = FormUiKit.Theme.TextDim,
            BackColor = Color.Transparent,
            AutoEllipsis = true,
            Text = "就绪"
        };
        private readonly Label _hint = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Text = "下载完成后自动解压并插入当前工程",
            ForeColor = FormUiKit.Theme.TextFaint,
            BackColor = Color.Transparent
        };

        private readonly Button _back;
        private readonly Button _forward;
        private readonly Button _reload;
        private readonly Button _home;

        private CoreWebView2 _core;
        private bool _scaled;
        private bool _working;
        private long _lastTokenTicks;

        internal static void Open()
        {
            if (_instance == null || _instance.IsDisposed)
                _instance = new PostHubForm();
            if (!_instance.Visible) _instance.Show();
            if (_instance.WindowState == FormWindowState.Minimized)
                _instance.WindowState = FormWindowState.Normal;
            _instance.Activate();
            _instance.BringToFront();
        }

        private PostHubForm()
        {
            FormUiKit.InitStandardForm(this, "PostHub 机器人库", DesignSize, DesignMinimumSize);
            try { SemiModal = false; } catch { }

            _back = FormUiKit.MkFuncButton("后退", FormUiKit.Theme.BtnSecondary);
            _forward = FormUiKit.MkFuncButton("前进", FormUiKit.Theme.BtnSecondary);
            _reload = FormUiKit.MkFuncButton("刷新", FormUiKit.Theme.BtnSecondary);
            _home = FormUiKit.MkFuncButton("机器人库", FormUiKit.Theme.BtnPrimary);
            _back.Enabled = false;
            _forward.Enabled = false;

            _back.Click += delegate { if (_core != null && _core.CanGoBack) _core.GoBack(); };
            _forward.Click += delegate { if (_core != null && _core.CanGoForward) _core.GoForward(); };
            _reload.Click += delegate { if (_core != null) _core.Reload(); };
            _home.Click += delegate { if (_core != null) _core.Navigate(PostHubProtocol.RobotsEntryUrl); };

            BuildLayout();

            FormClosed += delegate
            {
                if (ReferenceEquals(_instance, this)) _instance = null;
                _core = null;
            };
            Activated += OnActivated;
        }

        public override void OnInitTxForm()
        {
            base.OnInitTxForm();
            try { SemiModal = false; } catch { }
        }

        private void BuildLayout()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                BackColor = FormUiKit.WinBg
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = Padding.Empty,
                Padding = new Padding(6, 4, 6, 2),
                BackColor = FormUiKit.WinBg
            };
            toolbar.Controls.Add(_back);
            toolbar.Controls.Add(_forward);
            toolbar.Controls.Add(_reload);
            toolbar.Controls.Add(_home);
            root.Controls.Add(toolbar, 0, 0);

            var webHost = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                BackColor = Color.White
            };
            webHost.Controls.Add(_web);
            webHost.Controls.Add(_loading);
            _loading.BringToFront();
            root.Controls.Add(webHost, 0, 1);

            var statusBar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = Padding.Empty,
                Padding = new Padding(8, 2, 8, 4),
                BackColor = FormUiKit.WinBg
            };
            statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            statusBar.Controls.Add(_status, 0, 0);
            statusBar.Controls.Add(_hint, 1, 0);
            root.Controls.Add(statusBar, 0, 2);

            Controls.Add(root);
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, DesignSize);
            try
            {
                string cache = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TxTools", "WebView2", "PostHub");
                Directory.CreateDirectory(cache);

                CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, cache);
                if (IsDisposed || Disposing) return;

                await _web.EnsureCoreWebView2Async(environment);
                if (IsDisposed || Disposing) return;

                _web.AllowExternalDrop = false;
                _core = _web.CoreWebView2;
                _core.Settings.AreDevToolsEnabled = true;
                _core.Settings.AreDefaultContextMenusEnabled = true;
                _core.Settings.IsStatusBarEnabled = false;
                _core.Settings.IsZoomControlEnabled = true;

                _core.NewWindowRequested += OnNewWindowRequested;
                _core.NavigationCompleted += OnNavigationCompleted;
                _core.DownloadStarting += OnDownloadStarting;
                _core.WebMessageReceived += OnWebMessageReceived;
                _core.HistoryChanged += OnHistoryChanged;

                _core.Navigate(PostHubProtocol.RobotsUrl);
            }
            catch (Exception ex)
            {
                if (IsDisposed || Disposing) return;
                _loading.Visible = true;
                _loading.BringToFront();
                _loading.Text = "无法启动 WebView2：" + ex.Message;
                SetStatus("WebView2 启动失败", 2);
            }
        }

        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            CoreWebView2Deferral deferral = e.GetDeferral();
            try
            {
                e.Handled = true;
                if (_core != null && !string.IsNullOrWhiteSpace(e.Uri))
                    _core.Navigate(e.Uri);
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (IsDisposed) return;
            if (e.IsSuccess)
            {
                _loading.Visible = false;
                _web.Visible = true;
                InjectTokens();
                UpdateHistoryButtons();
                RecoverRobotsRoute();
                if (!_working) SetStatus("就绪", 0);
            }
            else
            {
                if (!_web.Visible)
                {
                    _loading.Visible = true;
                    _loading.BringToFront();
                    _loading.Text = "页面加载失败：" + e.WebErrorStatus;
                }
                SetStatus("页面加载失败：" + e.WebErrorStatus, 2);
            }
        }

        private void OnHistoryChanged(object sender, object e)
        {
            RunOnUi(UpdateHistoryButtons);
        }

        /// <summary>
        /// Siemens SSO 回跳地址只有站点根路径，原始 #/robots 片段会丢失，页面会停在空白壳。
        /// 检测到回到 PostHub 的根路径或 index.html 且没有机器人路由时，补跳到带路由的入口。
        /// </summary>
        private void RecoverRobotsRoute()
        {
            if (_core == null) return;
            string current;
            try { current = _core.Source; }
            catch { return; }
            Uri uri;
            if (!Uri.TryCreate(current, UriKind.Absolute, out uri)) return;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return;
            if (!string.Equals(uri.Host, "posthub.sws.siemens.com", StringComparison.OrdinalIgnoreCase)) return;

            string path = uri.AbsolutePath;
            bool appShell = path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase);
            if (!appShell) return;
            if (uri.Fragment.StartsWith("#/robots", StringComparison.OrdinalIgnoreCase)) return;

            RunOnUi(delegate
            {
                if (IsDisposed || _core == null) return;
                try { _core.Navigate(PostHubProtocol.RobotsEntryUrl); }
                catch { }
            });
        }

        private void UpdateHistoryButtons()
        {
            if (_core == null)
            {
                _back.Enabled = false;
                _forward.Enabled = false;
                return;
            }
            try
            {
                _back.Enabled = _core.CanGoBack;
                _forward.Enabled = _core.CanGoForward;
            }
            catch
            {
                _back.Enabled = false;
                _forward.Enabled = false;
            }
        }

        private void OnActivated(object sender, EventArgs e)
        {
            if (_core == null) return;
            if (DateTime.UtcNow.Ticks - _lastTokenTicks < TimeSpan.FromSeconds(15).Ticks) return;
            InjectTokens();
        }

        private void InjectTokens()
        {
            if (_core == null) return;
            try
            {
                DateTime now = DateTime.UtcNow;
                _lastTokenTicks = now.Ticks;
                _core.ExecuteScriptAsync(PostHubProtocol.BuildTokenScript(now));
            }
            catch
            {
            }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                string text = e.TryGetWebMessageAsString();
                if (!string.IsNullOrEmpty(text)
                    && text.IndexOf("handoffId", StringComparison.OrdinalIgnoreCase) >= 0
                    && _core != null)
                {
                    // 没有 SSO handoffId；回复空对象让页面立即转入正常登录流程，不必等 5 秒超时。
                    _core.PostWebMessageAsJson("{}");
                }
            }
            catch
            {
            }
        }

        private void OnDownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            CoreWebView2Deferral deferral = e.GetDeferral();
            try
            {
                e.Handled = true;
                string suggested = null;
                try { suggested = Path.GetFileName(e.ResultFilePath); } catch { }
                if (string.IsNullOrWhiteSpace(suggested))
                    suggested = "posthub-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip";

                string sessionDir = TxToolsTemp.SessionDirectory("PostHub", "download");
                string targetPath = Path.Combine(sessionDir, suggested);
                e.ResultFilePath = targetPath;

                CoreWebView2DownloadOperation operation = e.DownloadOperation;
                if (operation == null)
                {
                    _working = false;
                    SetStatus("下载失败：无法取得下载任务", 2);
                    return;
                }

                _working = true;
                SetStatus("正在下载：" + suggested, 0);

                EventHandler<object> changed = null;
                changed = delegate(object s, object args)
                {
                    CoreWebView2DownloadOperation download = s as CoreWebView2DownloadOperation;
                    if (download == null) return;
                    if (download.State == CoreWebView2DownloadState.Completed)
                    {
                        download.StateChanged -= changed;
                        string path = download.ResultFilePath;
                        if (string.IsNullOrWhiteSpace(path)) path = targetPath;
                        RunOnUi(delegate { StartInsert(path, sessionDir); });
                    }
                    else if (download.State == CoreWebView2DownloadState.Interrupted)
                    {
                        download.StateChanged -= changed;
                        string reason = string.Empty;
                        try { reason = download.InterruptReason.ToString(); } catch { }
                        RunOnUi(delegate { OnDownloadInterrupted(sessionDir, reason); });
                    }
                };
                operation.StateChanged += changed;
            }
            catch (Exception ex)
            {
                _working = false;
                SetStatus("下载失败：" + ex.Message, 2);
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void OnDownloadInterrupted(string sessionDir, string reason)
        {
            _working = false;
            SetStatus("下载失败：" + reason, 2);
            TryDelete(sessionDir);
            if (!IsDisposed)
                MessageBox.Show(this, "模型下载未完成：" + reason, "PostHub 机器人库",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void StartInsert(string zipPath, string sessionDir)
        {
            if (IsDisposed) return;
            _working = true;
            SetStatus("下载完成，正在解压模型包：" + Path.GetFileName(zipPath), 0);
            Task.Run(delegate
            {
                PostHubPackage package = null;
                Exception error = null;
                try
                {
                    package = PostHubPackages.Extract(zipPath);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                RunOnUi(delegate { FinishInsert(package, error, zipPath, sessionDir); });
            });
        }

        private void FinishInsert(PostHubPackage package, Exception extractionError, string zipPath, string sessionDir)
        {
            if (IsDisposed) return;
            try
            {
                if (extractionError != null) throw extractionError;
                if (package == null) throw new InvalidOperationException("模型包解压失败。");

                SetStatus("正在插入机器人：" + package.DisplayName, 0);
                string warning;
                ITxObject component = PostHubInserter.Insert(package, out warning);
                string name = package.DisplayName;
                try
                {
                    if (component != null && !string.IsNullOrWhiteSpace(component.Name))
                        name = component.Name;
                }
                catch
                {
                }

                string message = "已插入机器人：" + name;
                if (!string.IsNullOrWhiteSpace(warning))
                    message += "（" + warning.Replace("\r", " ").Replace("\n", " ").Trim() + "）";
                SetStatus(message, 1);
                TryDelete(sessionDir);
            }
            catch (Exception ex)
            {
                _working = false;
                SetStatus("插入失败：" + ex.Message, 2);
                if (!IsDisposed)
                {
                    string detail = ex.Message;
                    try { detail += "\n\n模型包已保留：" + zipPath; } catch { }
                    MessageBox.Show(this, detail, "PostHub 机器人库",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                _working = false;
            }
        }

        private void RunOnUi(Action action)
        {
            if (IsDisposed || Disposing) return;
            try
            {
                if (InvokeRequired) BeginInvoke(action);
                else action();
            }
            catch
            {
            }
        }

        private void SetStatus(string text, int state)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                RunOnUi(delegate { SetStatus(text, state); });
                return;
            }
            _status.Text = text ?? string.Empty;
            if (state == 1) _status.ForeColor = FormUiKit.Theme.StatusOk;
            else if (state == 2) _status.ForeColor = FormUiKit.Theme.StatusErr;
            else _status.ForeColor = FormUiKit.Theme.TextDim;
        }

        private static void TryDelete(string directory)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                    Directory.Delete(directory, true);
            }
            catch
            {
            }
        }
    }
}
