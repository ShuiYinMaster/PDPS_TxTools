using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Agent.Core;
using TxTools.Common;

namespace TxTools.PostHub
{
    // 浏览器界面和外部站点分属两个顶层 WebView。只有本地 HTML 可以发送导航命令。
    internal sealed class PostHubForm : TxForm
    {
        private static readonly Size DesignSize = new Size(1280, 820);
        private static readonly Size DesignMinimumSize = new Size(920, 600);
        private static PostHubForm _instance;
        private static CoreWebView2Environment _sharedEnvironment;
        private const string BrowserArguments =
            "--disable-background-networking --disable-component-update --disable-domain-reliability "
            + "--disable-sync --no-first-run --disable-features=msEdgeFRE,msEdgeTranslate,msWebOOUI,msPdfOOUI";

        private readonly WebView2 _toolbar = new WebView2 { Dock = DockStyle.Top, Height = 54 };
        private readonly WebView2 _web = new WebView2 { Dock = DockStyle.Fill };
        private CoreWebView2 _core;
        private bool _scaled;
        private int _modelDownloads;
        private readonly System.Threading.SemaphoreSlim _insertLock = new System.Threading.SemaphoreSlim(1);
        private string _lastRoute = PostHubProtocol.DefaultRoute;
        private long _lastTokenTicks;
        private readonly Stopwatch _transfer = new Stopwatch();
        private readonly Timer _saveTimeout = new Timer { Interval = 30000 };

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
            FormUiKit.InitStandardForm(this, "PostHub 浏览器", DesignSize, DesignMinimumSize);
            try { SemiModal = false; } catch { }
            Controls.Add(_web);
            Controls.Add(_toolbar);
            _saveTimeout.Tick += delegate
            {
                _saveTimeout.Stop();
                Notice("error", "未收到模型文件", "网页未启动保存，请检查页面提示后重试。", reload: true);
            };
            FormClosing += OnFormClosing;
            FormClosed += delegate
            {
                _saveTimeout.Dispose();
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

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        }

        private static async Task<CoreWebView2Environment> GetEnvironmentAsync(string cache)
        {
            if (_sharedEnvironment != null) return _sharedEnvironment;
            var options = new CoreWebView2EnvironmentOptions(BrowserArguments, null, null, false, null);
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(null, cache, options);
            _sharedEnvironment = environment;
            return environment;
        }

        private static string ReadResource(string name)
        {
            using (var stream = typeof(PostHubForm).Assembly.GetManifestResourceStream("TxTools.PostHub." + name))
            {
                if (stream == null) throw new FileNotFoundException("未找到浏览器资源 " + name);
                using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
            }
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, DesignSize);
            try
            {
                string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TxTools", "WebView2", "PostHub");
                Directory.CreateDirectory(cache);
                var environment = await GetEnvironmentAsync(cache);
                if (IsDisposed || Disposing) return;
                await Task.WhenAll(_toolbar.EnsureCoreWebView2Async(environment), _web.EnsureCoreWebView2Async(environment));
                if (IsDisposed || Disposing) return;

                _toolbar.AllowExternalDrop = _web.AllowExternalDrop = false;
                var ui = _toolbar.CoreWebView2;
                ui.Settings.AreDefaultContextMenusEnabled = false;
                ui.Settings.AreBrowserAcceleratorKeysEnabled = false;
                ui.Settings.IsZoomControlEnabled = false;
                ui.Settings.IsStatusBarEnabled = false;
                // NavigateToString 的首个导航 URI 是 data:，加载后的消息来源才是 about:blank。
                bool initialPage = true;
                ui.NavigationStarting += (s, args) =>
                {
                    args.Cancel = !initialPage;
                    initialPage = false;
                };
                ui.NewWindowRequested += (s, args) => args.Handled = true;
                ui.WebMessageReceived += OnToolbarMessage;

                _core = _web.CoreWebView2;
                _core.Settings.IsStatusBarEnabled = false;
                _core.SourceChanged += delegate { RememberRoute(CurrentUri); UpdateNavigation(); };
                _core.HistoryChanged += delegate { UpdateNavigation(); };
                _core.NavigationStarting += delegate(object s, CoreWebView2NavigationStartingEventArgs args)
                {
                    if (Uri.TryCreate(args.Uri, UriKind.Absolute, out Uri uri)) RememberRoute(uri);
                };
                _core.NavigationCompleted += OnNavigationCompleted;
                _core.NewWindowRequested += delegate(object s, CoreWebView2NewWindowRequestedEventArgs args)
                {
                    args.Handled = true;
                    NavigateTo(args.Uri);
                };
                _core.DownloadStarting += OnDownloadStarting;
                _core.WebMessageReceived += OnWebMessageReceived;
                await _core.AddScriptToExecuteOnDocumentCreatedAsync(ReadResource("DownloadObserver.js"));
                if (IsDisposed || Disposing) return;
                ui.NavigateToString(ReadResource("Browser.html"));
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing)
                    MessageBox.Show(this, "无法启动浏览器：" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private Uri CurrentUri => Uri.TryCreate(_core?.Source, UriKind.Absolute, out Uri uri) ? uri : null;

        private void OnToolbarMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_core == null || e.Source != "about:blank") return;
            string command = e.TryGetWebMessageAsString();
            switch (command)
            {
                case "ready":
                    if (string.IsNullOrEmpty(_core.Source) || _core.Source == "about:blank")
                        NavigateTo(PostHubProtocol.HomeUrl);
                    UpdateNavigation();
                    break;
                case "back": if (_core.CanGoBack) _core.GoBack(); break;
                case "forward": if (_core.CanGoForward) _core.GoForward(); break;
                case "reload": _core.Reload(); break;
                case "home": NavigateTo(PostHubProtocol.HomeUrl); break;
                case "robots": NavigateTo(PostHubProtocol.RobotsUrl); break;
                default:
                    if (command.StartsWith("go:", StringComparison.Ordinal))
                        NavigateTo(NormalizeAddress(command.Substring(3)));
                    else if (command.StartsWith("height:", StringComparison.Ordinal)
                        && int.TryParse(command.Substring(7), out int height))
                        _toolbar.Height = Math.Max(40, Math.Min(ClientSize.Height / 2, height));
                    break;
            }
        }

        private void UpdateNavigation()
        {
            if (_core == null || IsDisposed) return;
            _toolbar.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(new
            {
                kind = "navigation", url = _core.Source, back = _core.CanGoBack, forward = _core.CanGoForward
            }));
        }

        private void Notice(string kind, string title, string detail, int? percent = null, bool reload = false)
        {
            if (_core == null || IsDisposed || Disposing) return;
            _toolbar.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(
                new { kind, title, detail, percent, reload }));
        }

        private string NormalizeAddress(string text)
        {
            string input = (text ?? string.Empty).Trim();
            if (input.Length == 0) return null;

            Uri uri;
            if (Uri.TryCreate(input, UriKind.Absolute, out uri)
                && (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
                return NormalizePostHubRoot(uri);

            if (input.IndexOf(' ') < 0 && input.IndexOf('.') > 0
                && Uri.TryCreate("https://" + input, UriKind.Absolute, out uri))
                return NormalizePostHubRoot(uri);

            return "https://www.bing.com/search?q=" + Uri.EscapeDataString(input);
        }

        private string NormalizePostHubRoot(Uri uri)
        {
            if (PostHubProtocol.IsPostHubHost(uri) && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            {
                string path = uri.AbsolutePath;
                if (path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase))
                {
                    _lastRoute = PostHubProtocol.DefaultRoute;
                    return PostHubProtocol.HomeUrl;
                }
            }
            return uri.AbsoluteUri;
        }

        private void NavigateTo(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
            RememberRoute(uri);
            try { _core.Navigate(url); }
            catch (Exception ex) { Notice("error", "无法打开网址", ex.Message); }
        }

        private void RememberRoute(Uri uri)
        {
            if (PostHubProtocol.IsPostHubHost(uri) && PostHubProtocol.HasRoute(uri))
                _lastRoute = uri.Fragment;
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (_core == null || IsDisposed) return;
            if (!e.IsSuccess)
            {
                if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled && _modelDownloads == 0)
                    Notice("error", "页面加载失败", e.WebErrorStatus.ToString(), reload: true);
                return;
            }
            UpdateNavigation();
            Uri uri = CurrentUri;
            if (!PostHubProtocol.IsPostHubHost(uri)) return;
            InjectTokens();

            // 允许预登录和带回调参数的 SSO 导航完成。只为没有路由的空入口恢复书签。
            if (uri.Query.Length == 0 && uri.Fragment.Length == 0
                && (uri.AbsolutePath == "/" || uri.AbsolutePath == "/index.html"))
                NavigateTo(PostHubProtocol.EntryUrl(_lastRoute));
        }

        private void OnActivated(object sender, EventArgs e)
        {
            if (_core == null) return;
            if (DateTime.UtcNow.Ticks - _lastTokenTicks < TimeSpan.FromSeconds(15).Ticks) return;
            InjectTokens();
        }

        private void InjectTokens()
        {
            if (_core == null || !PostHubProtocol.IsPostHubHost(CurrentUri)) return;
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
            if (_core == null || !Uri.TryCreate(e.Source, UriKind.Absolute, out Uri source)
                || !PostHubProtocol.IsPostHubHost(source) || !PostHubProtocol.IsPostHubHost(CurrentUri)) return;
            JToken message;
            try { message = JToken.Parse(e.WebMessageAsJson); }
            catch (JsonException) { return; }
            if (message.Type == JTokenType.String)
            {
                if (message.ToString().IndexOf("handoffId", StringComparison.OrdinalIgnoreCase) >= 0)
                    _core.PostWebMessageAsJson("{}");
                return;
            }
            if (_modelDownloads > 0 || !PostHubProtocol.IsRobotLibrary(CurrentUri)
                || !(message is JObject data) || data["kind"]?.ToString() != "robotDownload") return;
            switch (data["state"]?.ToString())
            {
                case "start":
                    _saveTimeout.Stop();
                    _transfer.Restart();
                    Notice("busy", "正在下载机器人模型", "等待服务器响应…");
                    break;
                case "progress":
                    long.TryParse(data["loaded"]?.ToString(), out long loaded);
                    long.TryParse(data["total"]?.ToString(), out long total);
                    ShowProgress("正在下载机器人模型", loaded, total, _transfer);
                    break;
                case "received":
                    Notice("busy", "已接收模型数据", "等待网页保存压缩包…");
                    _saveTimeout.Start();
                    break;
                case "failed":
                    _saveTimeout.Stop();
                    string status = data["status"]?.ToString();
                    string detail = status == "401" ? "请刷新页面并重新登录。"
                        : status == "403" ? "服务器拒绝访问，请确认账号有下载权限。"
                        : status == "0" ? "网络中断或请求被取消。"
                        : "服务器返回 HTTP " + status + "。";
                    Notice("error", "模型下载失败", detail, reload: true);
                    break;
                case "nonFile":
                    _saveTimeout.Stop();
                    Notice("error", "未收到模型压缩包", "服务器返回了网页或错误信息，请检查登录状态及下载权限。", reload: true);
                    break;
            }
        }

        // 保留网页的原始请求和浏览器登录会话。只在浏览器准备保存文件时指定临时目录。
        private void OnDownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
        {
            var download = e.DownloadOperation;
            if (download == null) return;
            string name = Path.GetFileName(e.ResultFilePath);
            if (string.IsNullOrWhiteSpace(name)) name = "下载文件";
            bool model = PostHubProtocol.IsModelDownload(CurrentUri, download.Uri, name);
            if (_modelDownloads > 0 && !model) return;

            string directory = null;
            var watch = Stopwatch.StartNew();
            try
            {
                if (model)
                {
                    _modelDownloads++;
                    _saveTimeout.Stop();
                    directory = TxToolsTemp.SessionDirectory("PostHub", "download");
                    e.ResultFilePath = Path.Combine(directory, "model.zip");
                    e.Handled = true;
                }

                bool finished = false;
                void Progress(object s, object args)
                {
                    if (finished || (_modelDownloads > 0 && !model)) return;
                    ulong size = download.TotalBytesToReceive ?? 0;
                    ShowProgress((model ? "正在保存 " : "正在下载 ") + name, download.BytesReceived,
                        (long)Math.Min(size, (ulong)long.MaxValue), watch);
                }

                void StateChanged(object s, object args)
                {
                    if (finished || download.State == CoreWebView2DownloadState.InProgress) return;
                    finished = true;
                    download.BytesReceivedChanged -= Progress;
                    download.StateChanged -= StateChanged;
                    if (!model && _modelDownloads > 0) return;
                    if (download.State == CoreWebView2DownloadState.Interrupted)
                    {
                        if (model)
                        {
                            _modelDownloads--;
                            TryDelete(directory);
                        }
                        Notice("error", "下载中断 · " + name, download.InterruptReason.ToString());
                    }
                    else if (model)
                        InsertAsync(Path.Combine(directory, "model.zip"), directory, name);
                    else
                        Notice("done", "下载完成 · " + name, download.ResultFilePath);
                }

                download.BytesReceivedChanged += Progress;
                download.StateChanged += StateChanged;
                Progress(null, null);
                StateChanged(null, null);
            }
            catch (Exception ex)
            {
                if (model)
                {
                    e.Cancel = true;
                    _modelDownloads--;
                    TryDelete(directory);
                }
                Notice("error", "无法开始下载", ex.Message);
            }
        }

        private void ShowProgress(string title, long received, long total, Stopwatch watch)
        {
            int? percent = null;
            string detail = FormatBytes(received);
            if (total > 0)
            {
                percent = (int)Math.Min(100, 100.0 * received / total);
                detail += " / " + FormatBytes(total) + "  ·  " + percent + "%";
            }
            if (watch.ElapsedMilliseconds >= 700)
                detail += "  ·  " + FormatBytes((long)(received / watch.Elapsed.TotalSeconds)) + "/s";
            Notice("busy", title, detail, percent);
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 0) bytes = 0;
            string[] units = { "B", "KB", "MB", "GB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return unit == 0 ? bytes.ToString() + " B" : value.ToString("0.0") + " " + units[unit];
        }

        private async void InsertAsync(string path, string directory, string name)
        {
            // 多个模型可能写入同一个 COJT 目录，按完成顺序逐个解压并插入。
            await _insertLock.WaitAsync();
            bool keep = false;
            try
            {
                if (IsDisposed || Disposing) return;
                Notice("busy", "正在校验并解压", name);
                var package = await Task.Run(() =>
                {
                    PostHubPackages.ValidateDownload(path);
                    keep = true;
                    return PostHubPackages.Extract(path);
                });
                if (IsDisposed || Disposing) return;
                Notice("busy", "正在插入机器人", package.DisplayName);
                ITxObject component = PostHubInserter.Insert(package, out string warning);
                keep = false;
                string insertedName = package.DisplayName;
                try
                {
                    if (!string.IsNullOrWhiteSpace(component?.Name)) insertedName = component.Name;
                }
                catch { }
                Notice("done", "已插入机器人", insertedName +
                    (string.IsNullOrWhiteSpace(warning) ? "" : "（" + warning.Trim() + "）"));
            }
            catch (Exception ex)
            {
                if (keep)
                    Notice("error", "插入失败 · " + name, ex.Message + " 模型包已保留在 " + path);
                else
                    Notice("error", "模型下载失败 · " + name, ex.Message, reload: true);
            }
            finally
            {
                _modelDownloads--;
                _insertLock.Release();
                if (!keep) TryDelete(directory);
            }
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
