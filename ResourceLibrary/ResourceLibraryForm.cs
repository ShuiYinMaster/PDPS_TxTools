using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using Tecnomatix.Engineering.Utilities;
using TxTools.Common;
using TxTools.CrossEnvIO;
using TxTools.ExportByColor;
using TxTools.ResourceImporter;

namespace TxTools.ResourceLibrary
{
    internal sealed partial class ResourceLibraryForm : TxForm
    {
        private const string Origin = "https://resource-library.invalid/";
        private static readonly Size Design = new Size(888, 552);
        private static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TxTools", "ResourceLibrary");
        // Partial class files have no guaranteed field initialization order.
        private static string Config => Path.Combine(Home, "libraries.json");
        private static string SuppliersFile => Path.Combine(Home, "suppliers.json");
        private readonly WebView2 _web = new WebView2 { Dock = DockStyle.Fill };
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private CancellationTokenSource _scan, _preview;
        private string _previewId;
        private Dictionary<string, string> _roots = new Dictionary<string, string>();
        private string _kind = "project", _projectRoot, _configWarning;
        private TxDocument _document;
        private long _generation;
        private Catalog _catalog;
        private bool _scaled, _busy;
        private bool ClosedWindow => IsDisposed || Disposing || _lifetime.IsCancellationRequested;

        internal ResourceLibraryForm()
        {
            FormUiKit.InitStandardForm(this, "TxTools · 资源库", Design, new Size(600, 400), sizable: true);
            SemiModal = false;
            Controls.Add(_web);
            FormClosed += (s, e) => _lifetime.Cancel();
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref _scaled, Design);
            try
            {
                Directory.CreateDirectory(Home);
                if (File.Exists(Config))
                {
                    try { _roots = JsonSettingsFile.Read(Config).ToObject<Dictionary<string, string>>() ?? _roots; }
                    catch (Exception ex) when (ex is JsonException || ex is DecoderFallbackException) { _configWarning = "库配置无法解析，请检查文件并重新打开资源库。" + Config; }
                }
                LoadSuppliers();
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Home, "WebView2"));
                if (ClosedWindow) return;
                await _web.EnsureCoreWebView2Async(env);
                if (ClosedWindow) return;
                _web.AllowExternalDrop = false;
                _web.ZoomFactor = 0.6;
                var core = _web.CoreWebView2;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.NewWindowRequested += (s, args) => args.Handled = true;
                core.NavigationStarting += (s, args) => args.Cancel = args.Uri != Origin;
                core.DownloadStarting += (s, args) => args.Cancel = true;
                core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += Serve;
                core.WebMessageReceived += (s, args) =>
                {
                    if (args.Source != Origin || ClosedWindow) return;
                    var json = args.WebMessageAsJson;
                    // Leave the WebView callback before showing a native picker or dialog.
                    BeginInvoke(new Action(() => Dispatch(json)));
                };
                core.Navigate(Origin);
            }
            catch (Exception ex)
            {
                if (ClosedWindow) return;
                MessageBox.Show(this, "资源库初始化失败，请检查 WebView2 运行时。\n" + ex.GetBaseException().Message, Text);
                Close();
            }
        }

        private static Stream Asset(string name)
        {
            var stream = typeof(ResourceLibraryForm).Assembly.GetManifestResourceStream("TxTools.ResourceLibrary." + name);
            if (stream == null) throw new FileNotFoundException("缺少资源库界面文件 " + name);
            if (name != "Library.html") return stream;
            using (var reader = new StreamReader(stream))
                return new MemoryStream(Encoding.UTF8.GetBytes(PluginUiPolicy.PrepareWebDocument(reader.ReadToEnd())));
        }

        private async void Serve(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            var pending = e.GetDeferral();
            try
            {
                string route = e.Request.Uri.Substring(Origin.Length);
                Stream content;
                string mime;
                switch (route)
                {
                    case "": content = Asset("Library.html"); mime = "text/html; charset=utf-8"; break;
                    case "Library.css": content = Asset(route); mime = "text/css; charset=utf-8"; break;
                    case "Workbench.js":
                    case "Library.js":
                    case "Viewer.js": content = Asset(route); mime = "application/javascript; charset=utf-8"; break;
                    default:
                        var parts = route.Split('/');
                        if (parts.Length != 2) throw new FileNotFoundException();
                        var item = Lookup(parts[1]);
                        if (parts[0] == "picture" && item.HasPicture)
                        {
                            mime = item.Picture.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase) ? "image/bmp" : "image/png";
                            content = await Task.Run(() =>
                            {
                                if (new FileInfo(item.Picture).Length > 16777216) throw new InvalidDataException("预览图片超过 16 MB。");
                                return new MemoryStream(File.ReadAllBytes(item.Picture));
                            });
                        }
                        else if (parts[0] == "mesh" && item.CanPreview)
                        {
                            _preview?.Cancel();
                            using (var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                            {
                                _preview = request;
                                _previewId = item.Id;
                                try
                                {
                                    mime = "application/octet-stream";
                                    content = await Task.Run(() => PreviewMesh.Build(item, request.Token), request.Token);
                                    if (request.IsCancellationRequested)
                                    {
                                        content.Dispose();
                                        request.Token.ThrowIfCancellationRequested();
                                    }
                                }
                                finally
                                {
                                    if (_preview == request) { _preview = null; _previewId = null; }
                                }
                            }
                        }
                        else throw new FileNotFoundException();
                        break;
                }
                if (ClosedWindow) { content.Dispose(); return; }
                e.Response = _web.CoreWebView2.Environment.CreateWebResourceResponse(content, 200, "OK",
                    "Content-Type: " + mime + "\r\nCache-Control: " + (mime.StartsWith("image/") ? "private, max-age=300" : "no-store") +
                    "\r\nX-Content-Type-Options: nosniff\r\n" +
                    "Content-Security-Policy: default-src 'self'; style-src 'self' 'unsafe-inline'; object-src 'none'; frame-src 'none'");
            }
            catch (Exception ex)
            {
                if (!ClosedWindow)
                    e.Response = _web.CoreWebView2.Environment.CreateWebResourceResponse(
                        new MemoryStream(Encoding.UTF8.GetBytes(ex.GetBaseException().Message)), 404, "Unavailable", "Content-Type: text/plain; charset=utf-8");
            }
            finally { if (!ClosedWindow) pending.Complete(); }
        }

        private LibraryItem Lookup(string id)
        {
            if (_catalog == null || !_catalog.Items.TryGetValue(id ?? "", out var item))
                throw new InvalidOperationException("资源已变更，请刷新后重试。");
            return item;
        }

        private void Send(object message)
        {
            if (!ClosedWindow) _web.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(message));
        }

        private void SetScale(int percent)
        {
            if (percent != 60 && percent != 75 && percent != 85 && percent != 100) return;
            double zoom = percent / 100.0;
            double scale = FormUiKit.GetLayoutScale(this) * zoom;
            var work = Screen.FromControl(this).WorkingArea;
            int width = Math.Min(work.Width, (int)Math.Round(1480 * scale));
            int height = Math.Min(work.Height, (int)Math.Round(920 * scale));
            var bounds = Bounds;
            int left = Math.Max(work.Left, Math.Min(work.Right - width, bounds.Left + (bounds.Width - width) / 2));
            int top = Math.Max(work.Top, Math.Min(work.Bottom - height, bounds.Top + (bounds.Height - height) / 2));
            MinimumSize = new Size(Math.Min(width, (int)(1000 * scale)), Math.Min(height, (int)(667 * scale)));
            if (WindowState == FormWindowState.Normal) Bounds = new Rectangle(left, top, width, height);
            _web.ZoomFactor = zoom;
        }

        private async void Dispatch(string json)
        {
            if (ClosedWindow) return;
            try
            {
                var message = JObject.Parse(json);
                string action = (string)message["action"];
                if (action == "cancelPreview")
                {
                    if (_previewId == (string)message["id"]) _preview?.Cancel();
                    return;
                }
                if (_busy) return;
                switch (action)
                {
                    case "ready":
                        SetScale((int?)message["percent"] ?? 60);
                        string last = (string)message["kind"];
                        await Scan(IsLibrary(last) ? last : "project");
                        if (_configWarning != null) Send(new { action = "notice", text = _configWarning });
                        break;
                    case "scale": SetScale((int)message["percent"]); break;
                    case "refresh": await Scan(_kind); break;
                    case "switch": await Scan((string)message["kind"]); break;
                    case "stations": ListStations(); break;
                    case "captureStation":
                    case "forgetStation":
                    case "place":
                    case "coverage":
                        SceneTool(action, (string)message["id"]);
                        break;
                    case "supplierSave":
                    case "supplierRemove":
                    case "link":
                    case "unlink":
                        await EditSuppliers(action, message);
                        break;
                    case "reveal":
                        var path = Lookup((string)message["id"]).Source;
                        if (string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path)))
                            throw new IOException("资源已移动或不可用，请刷新索引。");
                        Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
                        break;
                    case "configure":
                        string kind = (string)message["kind"];
                        if (kind != "personal" && kind != "shared") return;
                        using (var dialog = new FolderBrowserDialog { Description = "选择模型资源目录" })
                        {
                            if (_roots.TryGetValue(kind, out var current)) dialog.SelectedPath = current;
                            if (dialog.ShowDialog(this) != DialogResult.OK) return;
                            var updated = JsonSettingsFile.Update(Config, data =>
                            {
                                data.ToObject<Dictionary<string, string>>(); // Validate before publishing.
                                data[kind] = dialog.SelectedPath;
                            });
                            _roots = updated.ToObject<Dictionary<string, string>>();
                        }
                        await Scan(kind);
                        break;
                    case "drawing":
                        var drawing = Lookup((string)message["id"]).Drawing;
                        if (!File.Exists(drawing)) throw new FileNotFoundException("找不到该型号的 DWG 图纸。");
                        Process.Start(new ProcessStartInfo(drawing) { UseShellExecute = true });
                        break;
                    case "import":
                        _busy = true;
                        try { Import(message["ids"].Values<string>().Distinct().Select(Lookup).ToArray()); }
                        finally { _busy = false; }
                        break;
                    case "capture":
                        if (!_roots.TryGetValue("personal", out string target) || !Directory.Exists(target))
                            throw new InvalidOperationException("请先在库管理中设置个人资源库，再从当前工程入库。");
                        EnsureProject();
                        var picker = new CaptureForm(target);
                        picker.FormClosed += async (s, e) =>
                        {
                            if (picker.Saved && !ClosedWindow)
                            {
                                if (_kind == "personal") await Scan(_kind);
                                else Send(new { action = "notice", text = "已保存至个人资源库。" });
                            }
                        };
                        picker.Show(this);
                        break;
                }
            }
            catch (Exception ex) { Send(new { action = "error", text = ex.GetBaseException().Message }); }
        }

        private async Task Scan(string kind)
        {
            if (!IsLibrary(kind)) return;
            _scan?.Cancel();
            _preview?.Cancel();
            _catalog = null;
            _kind = kind;
            using (var scan = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
            {
                _scan = scan;
                try
                {
                    _generation = SceneUndoScope.DocumentGeneration;
                    _document = TxApplication.ActiveDocument;
                    _projectRoot = _document?.PhysicalRoot == null ? null : TxApplication.SystemRootDirectory;
                    string study = _document?.CurrentStudy?.Name;
                    _roots.TryGetValue(kind, out string root);
                    var profile = _suppliers.Find(p => p.Id == kind);
                    if (profile != null) root = profile.Path;
                    if (kind == "project") root = _projectRoot;
                    Send(new { action = "loading", kind, root, study, project = _projectRoot, roots = _roots,
                        suppliers = _suppliers.Select(p => new { p.Id, p.Name, p.Category, p.Path, p.Fst, p.Csv }) });
                    if (string.IsNullOrEmpty(root))
                    {
                        Send(new { action = "empty", kind });
                        return;
                    }
                    var result = await Task.Run(() =>
                    {
                        var catalog = Catalog.Read(root, profile?.Fst == true ? "supplier" : profile == null ? kind : "folder", scan.Token);
                        if (profile?.Csv == true) catalog.ReadParameters(root);
                        if (profile != null) catalog.AttachVersions(profile.Versions.Where(v => ResourceImportSession.SamePath(v.Root, root)));
                        return catalog;
                    }, scan.Token);
                    scan.Token.ThrowIfCancellationRequested();
                    if (kind == "project") await ResolveProjectTypes(result, scan.Token);
                    scan.Token.ThrowIfCancellationRequested();
                    _catalog = result;
                    // Serialize one batch at a time off the PS thread. A new scan cancels the previous stream.
                    using (var messages = result.Messages().GetEnumerator())
                    {
                        while (await Task.Run(messages.MoveNext, scan.Token))
                        {
                            scan.Token.ThrowIfCancellationRequested();
                            _web.CoreWebView2.PostWebMessageAsJson(messages.Current);
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!scan.IsCancellationRequested)
                    {
                        _catalog = null;
                        Send(new { action = "failed", text = ex.GetBaseException().Message });
                    }
                }
                finally { if (_scan == scan) _scan = null; }
            }
        }

        private async Task ResolveProjectTypes(Catalog catalog, CancellationToken cancel)
        {
            // The PS lookup is project-aware and must run on the host thread.
            // Only consult it for conflicting definitions, yielding between batches.
            var watch = Stopwatch.StartNew();
            TxTunePmDocumentManager manager = null;
            foreach (var item in catalog.Items.Values.Where(i => i.Prototypes?.Length > 1))
            {
                if (watch.ElapsedMilliseconds >= 30)
                {
                    await Task.Delay(1, cancel);
                    watch.Restart();
                }
                cancel.ThrowIfCancellationRequested();
                EnsureProject();
                try
                {
                    if (manager == null) manager = new TxTunePmDocumentManager();
                    var current = manager.LoadPrototypeDataFromDocument(item.Source);
                    var match = item.Prototypes.FirstOrDefault(p => p.Type == current?.Type && p.Family == current?.Family);
                    if (match != null) item.Prototypes = new[] { match };
                }
                catch (TxException) { /* No usable project record. Keep the distinct XML definitions. */ }
            }
        }

        private void EnsureProject()
        {
            if (_document == null || _generation != SceneUndoScope.DocumentGeneration || !Equals(_document, TxApplication.ActiveDocument)
                || string.IsNullOrEmpty(_projectRoot) || !string.Equals(_projectRoot, TxApplication.SystemRootDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请打开目标 PS 离线工程并刷新资源库，核对当前工程后再执行。");
        }

        private void Import(LibraryItem[] items)
        {
            EnsureProject();
            if (items.Length == 0 || items.Any(i => !i.CanImport))
                throw new InvalidOperationException("请选择支持导入且模型与索引完整的资源。");
            var session = new ResourceImportSession();
            if (items.Any(i => i.Format == "COJT" && i.Kind == "project"))
            {
                if (items.Any(i => i.Format != "COJT")) throw new InvalidOperationException("请将项目内已有 COJT 与待转换文件分批导入。");
                foreach (var item in items)
                {
                    LibraryInsertion.CheckDestination(item.Source, session.Library, true);
                    if (!Directory.Exists(item.Source)) throw new DirectoryNotFoundException(item.Source);
                }
                if (MessageBox.Show(this, $"在「{_document.CurrentStudy.Name}」场景根节点插入 {items.Length} 个已有项目库实例？\n" +
                    string.Join("\n", items.Take(8).Select(i => i.Model)), Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
                session.EnsureDocument();
                using (var undo = SceneUndoScope.Begin(_document, "资源库 · 插入已有组件"))
                {
                    var paths = items.Select(i => i.Source).ToArray();
                    var loaded = ComponentIO.LoadCojts(paths, session.Library, i => undo.EnsureDocument(), allowRoot: true);
                    var errors = new List<string>();
                    for (int i = 0; i < paths.Length; i++)
                    {
                        try { ComponentIO.VerifyLoadedCojt(loaded[i], paths[i], session.Library); }
                        catch (Exception ex) { errors.Add(items[i].Model + " · " + ex.GetBaseException().Message); }
                    }
                    if (errors.Count != 0) throw new InvalidOperationException("部分实例可能已插入，请核对场景。\n" + string.Join("\n", errors));
                }
                Send(new { action = "notice", text = $"已插入 {items.Length} 个实例。" });
                return;
            }

            if (items.Any(i => i.Format == "COJT") && MessageBox.Show(this,
                "外部 COJT 将只提取独立主 JT，保留 JT 原始字节，并在目标库重新指定原型。其他附件和外部依赖不会复制。需要完整依赖时请使用跨环境传输。继续？",
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            var files = items.Select(i => i.Format == "COJT" ? JtDirectBridge.ResolveFile(i.Source) : i.Source).ToArray();
            if (files.Any(f => !File.Exists(f) || !ResourceConversion.Supports(f)))
                throw new IOException("有模型已失效，请刷新后核对。");
            session.EnsureDocument();
            ResourceImporterDrop.ShowOffline(new ResourceImporterForm(session, files,
                suggestGun: items.All(i => i.Kind == "supplier"), pickParent: true));
        }
    }
}
