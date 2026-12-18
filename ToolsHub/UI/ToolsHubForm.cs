// TxTools.ToolsHub / UI / ToolsHubForm.cs
//
// 小工具集合（独立窗口 / PS 可停靠 Viewer 共用内容控件）。
// 页面加载嵌入资源 ToolsHub/UI/tools-hub.html，通过 WebView2 消息桥驱动配方页面，
// 与 Agent 聊天完全解耦；不创建对话，不依赖模型。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Agent;
using TxTools.Agent.Core;
using TxTools.Common;

namespace TxTools.ToolsHub.UI
{
    /// <summary>小工具集合内容控件。独立窗口与 PS 停靠 Viewer 共用同一套 WebView2 生命周期。</summary>
    public sealed class ToolsHubControl : UserControl
    {
        private static readonly System.Drawing.Size DesignSize = new System.Drawing.Size(480, 700);
        private const string PageHost = "https://toolshub/";
        private const string PageFile = "tools-hub.html";

        private WebView2 _webView;
        private bool _webViewReady;
        private bool _sessionStarted;
        private volatile bool _sessionClosed;
        private bool _profileCleaned;

        private System.Windows.Forms.Panel _loadingOverlay;
        private System.Windows.Forms.Label _loadingLabel;
        private Button _retryWebView;
        private System.Windows.Forms.Timer _loadingTimer;
        private int _loadingDotCount;
        private System.Diagnostics.Stopwatch _webViewStartup;
        private string _webViewStartupStage;
        private bool _webViewLoadFailed;
        private static readonly TimeSpan WebViewStartupTimeout = TimeSpan.FromSeconds(30);

        // study 切换发生在 PS 主界面，只能靠轮询通知页面作废对象绑定。
        private System.Windows.Forms.Timer _studyTimer;
        private string _lastStudyKey;
        private bool _studyPollPrimed;

        public ToolsHubControl()
        {
            AutoScaleMode = AutoScaleMode.None;
            Size = DesignSize;
            Margin = Padding.Empty;

            _webView = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(_webView);

            _loadingOverlay = new System.Windows.Forms.Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.White
            };
            _loadingLabel = new System.Windows.Forms.Label
            {
                Text = "正在加载小工具集合",
                AutoSize = false,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = FormUiKit.TitleFont,
                ForeColor = FormUiKit.Theme.TextFaint,
                BackColor = Color.Transparent
            };
            _retryWebView = new Button { Dock = DockStyle.Bottom, Height = 32, Text = "重试加载", Visible = false };
            _retryWebView.Click += (s, e) => RetryWebView();
            _loadingOverlay.Controls.Add(_loadingLabel);
            _loadingOverlay.Controls.Add(_retryWebView);
            Controls.Add(_loadingOverlay);
            _loadingOverlay.BringToFront();

            _loadingTimer = new System.Windows.Forms.Timer { Interval = 400 };
            _loadingTimer.Tick += (s, e) => OnLoadingTick();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (_sessionStarted || _sessionClosed) return;
            _sessionStarted = true;
            try { PsContext.CaptureFromMainThread(); } catch { }
            _loadingTimer.Start();

            RecipeStore.RecipesChanged += OnRecipesChanged;
            RecipeUiActions.Changed += OnRecipesChanged;

            _studyTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            _studyTimer.Tick += (s, ev) => PollStudyChange();
            _studyTimer.Start();
        }

        private void OnLoadingTick()
        {
            if (_sessionClosed || _webViewReady || _webViewLoadFailed || Disposing || IsDisposed) return;
            if (_webViewStartup == null)
            {
                // PS 恢复布局时会在 Viewer 嵌入原生宿主前触发 OnLoad；等可见且有消息循环后再建控制器。
                if (!Visible || !IsHandleCreated) return;
                _webViewStartup = System.Diagnostics.Stopwatch.StartNew();
                var previousContext = SynchronizationContext.Current;
                try
                {
                    if (!(previousContext is WindowsFormsSynchronizationContext))
                        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                    InitWebViewAsync(_webView);
                }
                finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
            }
            else if (_webViewStartup.Elapsed >= WebViewStartupTimeout)
            {
                ShowWebViewLoadError("小工具集合加载超时（" + _webViewStartupStage + "）。");
                return;
            }

            if (_webViewReady || _webViewLoadFailed) return;
            _loadingDotCount = (_loadingDotCount + 1) % 4;
            _loadingLabel.Text = "正在加载小工具集合 " + new string('.', _loadingDotCount);
        }

        private void RetryWebView()
        {
            if (!_webViewLoadFailed || _sessionClosed) return;
            var oldView = _webView;
            var replacement = new WebView2 { Dock = DockStyle.Fill };
            oldView.Dispose();
            _webView = replacement;
            Controls.Add(_webView);
            Controls.SetChildIndex(_webView, 0);
            _loadingOverlay.BringToFront();
            _retryWebView.Visible = false;
            _loadingLabel.Text = "正在加载小工具集合";
            _webViewStartup = null;
            _webViewLoadFailed = false;
            _loadingTimer.Start();
        }

        protected override void Dispose(bool disposing)
        {
            bool cleanupProfile = disposing && !_profileCleaned;
            if (cleanupProfile) _profileCleaned = true;
            if (disposing)
            {
                ShutdownSession();
                _loadingTimer?.Stop();
                _loadingTimer?.Dispose();
                _loadingTimer = null;
            }
            base.Dispose(disposing);
            if (cleanupProfile) CleanupWebViewProfile();
        }

        // ─────────────────────────────────────────────────────
        //  WebView2 初始化 + 页面加载
        // ─────────────────────────────────────────────────────

        private static string CacheDirectory()
        {
            return TxToolsTemp.DirectoryFor("ToolsHub", "WebView", System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
        }

        /// <summary>关窗时清掉本进程的 WebView2 缓存目录，避免 %TEMP% 越堆越多。</summary>
        private static void CleanupWebViewProfile()
        {
            try
            {
                var dir = CacheDirectory();
                if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
            }
            catch { }
        }

        private static string ReadEmbeddedResource(string fileName)
        {
            var asm = typeof(ToolsHubControl).Assembly;
            string resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(resName)) return null;
            using (var stream = asm.GetManifestResourceStream(resName))
            {
                if (stream == null) return null;
                using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true))
                    return reader.ReadToEnd();
            }
        }

        private bool IsCurrentWebViewLoad(WebView2 webView)
        {
            return ReferenceEquals(webView, _webView) && !_webViewReady && !_webViewLoadFailed
                && !_sessionClosed && !IsDisposed && !Disposing;
        }

        private async void InitWebViewAsync(WebView2 webView)
        {
            try
            {
                _webViewStartupStage = "创建 WebView2 环境";
                var env = await CoreWebView2Environment.CreateAsync(null, CacheDirectory());
                if (!IsCurrentWebViewLoad(webView)) return;
                _webViewStartupStage = "初始化 WebView2 控件";
                await webView.EnsureCoreWebView2Async(env);
                if (!IsCurrentWebViewLoad(webView)) return;
                var core = webView.CoreWebView2;
                try { core.Settings.AreDevToolsEnabled = true; } catch { }
                try { core.Settings.AreDefaultContextMenusEnabled = true; } catch { }
                try { core.Settings.IsWebMessageEnabled = true; } catch { }

                core.WebMessageReceived += (s, e) =>
                {
                    if (ReferenceEquals(webView, _webView) && !_webViewLoadFailed)
                        OnWebMessageReceived(s, e);
                };
                core.NavigationCompleted += (s, e) =>
                {
                    if (!IsCurrentWebViewLoad(webView)) return;
                    if (!e.IsSuccess)
                    {
                        ShowWebViewLoadError("小工具集合界面加载失败（" + e.WebErrorStatus + "）。");
                        return;
                    }
                    _webViewReady = true;
                    try
                    {
                        _loadingTimer?.Stop();
                        _loadingOverlay.Visible = false;
                    }
                    catch { }
                };

                string html = PluginUiPolicy.PrepareWebDocument(ReadEmbeddedResource(PageFile));
                if (string.IsNullOrEmpty(html))
                {
                    ShowWebViewLoadError("找不到嵌入资源 tools-hub.html。请检查 TxTools.dll 的部署版本。");
                    return;
                }
                var htmlBytes = System.Text.Encoding.UTF8.GetBytes(html);

                core.AddWebResourceRequestedFilter(PageHost + "*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += (s, ev) =>
                {
                    try
                    {
                        var uri = ev.Request.Uri ?? "";
                        if (uri.EndsWith("/" + PageFile, StringComparison.OrdinalIgnoreCase)
                            || uri.EndsWith("toolshub/", StringComparison.OrdinalIgnoreCase))
                        {
                            ev.Response = core.Environment.CreateWebResourceResponse(
                                new MemoryStream(htmlBytes), 200, "OK",
                                "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
                        }
                        else if (uri.EndsWith("/recipe-sidebar.css", StringComparison.OrdinalIgnoreCase))
                        {
                            var css = ReadEmbeddedResource("recipe-sidebar.css");
                            ev.Response = css == null
                                ? core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "")
                                : core.Environment.CreateWebResourceResponse(
                                    new MemoryStream(System.Text.Encoding.UTF8.GetBytes(css)), 200, "OK",
                                    "Content-Type: text/css; charset=utf-8\r\nCache-Control: no-store");
                        }
                        else if (uri.EndsWith("/recipe-sidebar.js", StringComparison.OrdinalIgnoreCase))
                        {
                            var js = ReadEmbeddedResource("recipe-sidebar.js");
                            ev.Response = js == null
                                ? core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "")
                                : core.Environment.CreateWebResourceResponse(
                                    new MemoryStream(System.Text.Encoding.UTF8.GetBytes(js)), 200, "OK",
                                    "Content-Type: application/javascript; charset=utf-8\r\nCache-Control: no-store");
                        }
                        else
                        {
                            ev.Response = core.Environment.CreateWebResourceResponse(null, 204, "No Content", "");
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine("[ToolsHub] WebResourceRequested err: " + ex.Message);
                    }
                };

                _webViewStartupStage = "等待小工具页面就绪";
                core.Navigate(PageHost + PageFile);
            }
            catch (Exception ex)
            {
                if (!IsCurrentWebViewLoad(webView)) return;
                ShowWebViewLoadError("小工具集合加载失败（" + _webViewStartupStage + "）" + Environment.NewLine + ex.Message);
            }
        }

        private void ShowWebViewLoadError(string message)
        {
            _webViewLoadFailed = true;
            _loadingTimer.Stop();
            _loadingLabel.Text = message;
            _retryWebView.Visible = true;
        }

        // ─────────────────────────────────────────────────────
        //  页面消息处理（recipe.* 协议与配方页共享）
        // ─────────────────────────────────────────────────────

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_sessionClosed) return;
            string raw = null;
            try { raw = e.TryGetWebMessageAsString(); }
            catch
            {
                try { raw = e.WebMessageAsJson; } catch { }
            }
            if (string.IsNullOrEmpty(raw)) return;

            JObject msg;
            try { msg = JObject.Parse(raw); }
            catch { return; }

            var type = (string)msg["type"] ?? "";
            if (!type.StartsWith("recipe.", StringComparison.Ordinal)) return;
            try { HandleRecipeMessage(msg); }
            catch (Exception ex)
            {
                try { AuditLog.Write("[warn] [ToolsHub] 处理配方消息失败: " + ex.Message); } catch { }
                ReplyToWeb((int?)msg["seq"] ?? 0, new JObject
                {
                    ["type"] = type + ".result",
                    ["ok"] = false,
                    ["error"] = "配方操作失败: " + ex.Message
                });
            }
        }

        private void HandleRecipeMessage(JObject msg)
        {
            var type = (string)msg["type"] ?? "";
            int seq = (int?)msg["seq"] ?? 0;
            switch (type)
            {
                case "recipe.list":          HandleRecipeList(seq); break;
                case "recipe.objectTypes":   ReplyToWeb(seq, RecipeUiActions.ObjectTypes(msg)); break;
                case "recipe.pickSelection": ReplyToWeb(seq, RecipeUiActions.PickSelection(msg)); break;
                case "recipe.run":           RecipeUiActions.Run(seq, msg, ReplyToWeb); break;
                case "recipe.reveal":        HandleRecipeReveal(seq, msg); break;
                case "recipe.promote":       HandleRecipePromote(seq, msg); break;
                case "recipe.import":        HandleRecipeImport(seq); break;
                case "recipe.export":        HandleRecipeExport(seq, msg); break;
                case "recipe.delete":        ReplyToWeb(seq, RecipeUiActions.Delete((string)msg["recipeId"])); break;
            }
        }

        private void ReplyToWeb(int seq, JObject payload)
        {
            payload["seq"] = seq;
            // PostWebMessageAsJson 只能在创建 WebView2 的 UI 线程调用；执行回包来自后台线程。
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)(() => ReplyToWeb(seq, payload))); } catch { }
                return;
            }
            try
            {
                if (_sessionClosed || _webView?.CoreWebView2 == null) return;
                _webView.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(payload));
            }
            catch (Exception ex)
            {
                try { AuditLog.Write("[warn] [ToolsHub] 回包失败(页面可能已关闭): " + ex.Message); } catch { }
            }
        }

        /// <summary>宿主主动推送（无 seq，页面按 type 分派）。</summary>
        private void PostToWeb(JObject payload)
        {
            if (_sessionClosed || IsDisposed || Disposing) return;
            try
            {
                if (_webView == null || _webView.CoreWebView2 == null) return;
                if (InvokeRequired) { BeginInvoke((Action)(() => PostToWeb(payload))); return; }
                _webView.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(payload));
            }
            catch { }
        }

        private void OnRecipesChanged()
        {
            PostToWeb(new JObject { ["type"] = "recipe.changed" });
        }

        private void PollStudyChange()
        {
            var k = RecipeUiActions.CurrentStudyKey();
            if (_studyPollPrimed && string.Equals(k, _lastStudyKey, StringComparison.Ordinal)) return;
            _lastStudyKey = k;
            if (!_studyPollPrimed) { _studyPollPrimed = true; return; }
            PostToWeb(new JObject { ["type"] = "recipe.studyChanged", ["study"] = k ?? "" });
        }

        private void HandleRecipeList(int seq)
        {
            var result = RecipeUiActions.List();
            var cands = new JArray();
            foreach (var s in RecipeStore.PromotionCandidates())
            {
                var code = s.Code ?? "";
                var preview = string.Join("\n", code.Replace("\r\n", "\n").Split('\n').Take(24));
                if (preview.Length > 1800) preview = preview.Substring(0, 1800);
                cands.Add(new JObject
                {
                    ["name"] = s.Name,
                    ["description"] = RecipeStore.CandidateDescription(s),
                    ["tags"] = new JArray(s.Tags ?? new List<string>()),
                    ["lang"] = SnippetStore.NormalizeLang(s.Lang),
                    ["codePreview"] = preview,
                    ["previewTruncated"] = preview.Length < code.Replace("\r\n", "\n").Length,
                    ["successCount"] = s.SuccessCount,
                    ["failureCount"] = s.FailureCount
                });
            }

            var studyKey = RecipeUiActions.CurrentStudyKey();
            _lastStudyKey = studyKey;
            result["candidates"] = cands;
            result["study"] = studyKey;
            result["type"] = "recipe.list.result";
            ReplyToWeb(seq, result);
        }

        private void HandleRecipeReveal(int seq, JObject msg)
        {
            var snippetName = (string)msg["snippetName"];
            if (!string.IsNullOrWhiteSpace(snippetName))
            {
                var s = SnippetStore.Get(snippetName);
                if (s == null)
                {
                    ReplyToWeb(seq, new JObject { ["type"] = "recipe.reveal.result", ["ok"] = false, ["error"] = "片段不存在。" });
                    return;
                }
                var fence = RecipeStore.CodeFence(s.Code);
                var text = "## 待固化片段：" + s.Name.Replace("\r", " ").Replace("\n", " ") + "\n\n"
                    + RecipeStore.CandidateDescription(s).Trim()
                    + "\n\n语言：" + SnippetStore.NormalizeLang(s.Lang)
                    + "\n\n" + fence + SnippetStore.NormalizeLang(s.Lang) + "\n" + (s.Code ?? "").TrimEnd() + "\n" + fence;
                ReplyToWeb(seq, new JObject { ["type"] = "recipe.reveal.result", ["ok"] = true,
                    ["title"] = s.Name, ["document"] = text });
                return;
            }

            var id = (string)msg["recipeId"];
            var r = RecipeStore.Get(id);
            if (r == null)
            {
                ReplyToWeb(seq, new JObject { ["type"] = "recipe.reveal.result", ["ok"] = false, ["error"] = "配方不存在。" });
                return;
            }
            ReplyToWeb(seq, new JObject { ["type"] = "recipe.reveal.result", ["ok"] = true,
                ["title"] = r.Name, ["document"] = RecipeStore.DisplayMarkdown(r) });
        }

        private void HandleRecipeExport(int seq, JObject msg)
        {
            var r = RecipeStore.Get((string)msg["recipeId"]);
            if (r == null)
            {
                ReplyToWeb(seq, new JObject { ["type"] = "recipe.export.result", ["ok"] = false, ["error"] = "配方不存在。" });
                return;
            }
            using (var dialog = new SaveFileDialog
            {
                Title = "导出配方以分享",
                Filter = "配方 Markdown (*.md)|*.md",
                FileName = MarkdownDoc.Slug(r.Name) + ".md",
                DefaultExt = "md",
                AddExtension = true,
                OverwritePrompt = true,
                RestoreDirectory = true
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    ReplyToWeb(seq, new JObject { ["type"] = "recipe.export.result", ["ok"] = true, ["cancelled"] = true });
                    return;
                }
                File.WriteAllText(dialog.FileName, RecipeStore.ExportMarkdown(r), new System.Text.UTF8Encoding(false));
                ReplyToWeb(seq, new JObject { ["type"] = "recipe.export.result", ["ok"] = true,
                    ["text"] = "已导出配方：" + dialog.FileName });
            }
        }

        private string ChooseRecipeImportTarget(Recipe definition, Recipe[] matches, out bool cancelled)
        {
            cancelled = false;
            using (var dialog = new Form
            {
                Text = "导入同名配方",
                Font = Font,
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                AutoScaleMode = AutoScaleMode.Dpi,
                AutoScaleDimensions = new System.Drawing.SizeF(96F, 96F),
                ClientSize = new System.Drawing.Size(500, 185)
            })
            {
                var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 3 };
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
                layout.Controls.Add(new Label { Text = "已有同名配方“" + definition.Name + "”。请选择增加副本，或更新已有配方。", Dock = DockStyle.Fill, AutoSize = false }, 0, 0);
                var targets = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
                for (int i = 0; i < matches.Length; i++)
                    targets.Items.Add((i + 1) + ". " + matches[i].Name + "（成功 " + matches[i].RunCount + " 次，失败 " + matches[i].FailCount + " 次）");
                targets.SelectedIndex = 0;
                layout.Controls.Add(targets, 0, 1);
                var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
                var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
                var update = new Button { Text = "更新已有配方", AutoSize = true, DialogResult = DialogResult.No };
                var add = new Button { Text = "增加配方", AutoSize = true, DialogResult = DialogResult.Yes };
                buttons.Controls.Add(cancel); buttons.Controls.Add(update); buttons.Controls.Add(add);
                layout.Controls.Add(buttons, 0, 2);
                dialog.Controls.Add(layout);
                dialog.AcceptButton = add; dialog.CancelButton = cancel;
                var result = dialog.ShowDialog(this);
                if (result == DialogResult.Yes) return null;
                if (result == DialogResult.No) return matches[targets.SelectedIndex].Id;
                cancelled = true;
                return null;
            }
        }

        private void HandleRecipeImport(int seq)
        {
            if (RecipeUiActions.IsRunning)
            {
                ReplyToWeb(seq, RecipeUiActions.Error("recipe.import.result", "配方正在执行，请完成后再导入。"));
                return;
            }
            try
            {
                using (var dialog = new OpenFileDialog
                {
                    Title = "导入分享的配方",
                    Filter = "配方 Markdown (*.md)|*.md",
                    CheckFileExists = true,
                    Multiselect = false,
                    RestoreDirectory = true
                })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK)
                    {
                        ReplyToWeb(seq, new JObject { ["type"] = "recipe.import.result", ["ok"] = true, ["cancelled"] = true });
                        return;
                    }
                    if (new FileInfo(dialog.FileName).Length > 10 * 1024 * 1024)
                        throw new InvalidDataException("配方文件超过 10 MB，请检查所选文件。");
                    string text = File.ReadAllText(dialog.FileName, System.Text.Encoding.UTF8);
                    Recipe definition;
                    string error;
                    if (!RecipeStore.TryParseImportMarkdown(text, out definition, out error))
                    {
                        ReplyToWeb(seq, RecipeUiActions.Error("recipe.import.result", error));
                        return;
                    }
                    string updateId = null;
                    var matches = RecipeStore.All().Where(r => string.Equals(r.Name.Trim(), definition.Name, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(r => r.LastRunUtc).ThenByDescending(r => r.CreatedUtc).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
                    if (matches.Length > 0)
                    {
                        bool cancelled;
                        updateId = ChooseRecipeImportTarget(definition, matches, out cancelled);
                        if (cancelled)
                        {
                            ReplyToWeb(seq, new JObject { ["type"] = "recipe.import.result", ["ok"] = true, ["cancelled"] = true });
                            return;
                        }
                    }
                    if (RecipeUiActions.IsRunning)
                    {
                        ReplyToWeb(seq, RecipeUiActions.Error("recipe.import.result", "配方正在执行，请完成后再导入。"));
                        return;
                    }
                    Recipe imported;
                    if (!RecipeStore.TryImportMarkdown(text, updateId, out imported, out error))
                    {
                        ReplyToWeb(seq, RecipeUiActions.Error("recipe.import.result", error));
                        return;
                    }
                    ReplyToWeb(seq, new JObject { ["type"] = "recipe.import.result", ["ok"] = true,
                        ["recipeId"] = imported.Id,
                        ["text"] = (updateId == null ? "已增加配方：" : "已更新配方：") + imported.Name });
                }
            }
            catch (Exception ex)
            {
                ReplyToWeb(seq, RecipeUiActions.Error("recipe.import.result", "导入失败：" + ex.Message));
            }
        }

        /// <summary>
        /// recipe.promote：待固化片段仍需模型整理参数与说明，转到 Agent 对话并预填整理指令。
        /// 参数语义由模型读代码后判断，不在无模型的小工具页面里猜测。
        /// </summary>
        private void HandleRecipePromote(int seq, JObject msg)
        {
            var name = (string)msg["snippetName"] ?? (string)msg["snippet"];
            if (string.IsNullOrWhiteSpace(name))
            {
                ReplyToWeb(seq, new JObject { ["type"] = "recipe.promote.result", ["ok"] = false, ["error"] = "缺少 snippetName。" });
                return;
            }

            var hint = "把片段 \"" + name + "\" 固化成易用配方。先用 get_snippet 读取完整代码并用 list_recipes 检查是否已有配方。"
                     + "name 必须是简短中文标题，建议 6–16 字；description 用一句中文说明用途和效果，尽量不超过 50 字，"
                     + "只保留影响使用的必要限制，不写 API 名、类名、实现原理或大段技术说明。"
                     + "只把用户确实需要改变的值做成参数：合法英文变量名、简短中文标签、合理默认值和必要单位。"
                     + "颜色参数用 color 色盘，对象参数可启用 objectFilter 按类型和名称筛选；有限选项用 choices，显示/隐藏等同一功能的常用模式用 actions 提供多个中文执行按钮并覆盖对应标量参数，减少手动输入。"
                     + "不要把当前研究的对象 ID 存为默认值或按钮参数；对象由界面选取。"
                     + "代码直接使用配方自动声明的参数变量，不重复声明同名变量。保留原片段已验证的行为，不增加未经验证的新操作。"
                     + "调用 save_recipe 时填写 source_snippet；更新已有配方时带其 id。完成后只简短告知配方名称和使用方法。";
            TxAgentCommand.OpenAgentWithPrefill(hint);
            ReplyToWeb(seq, new JObject { ["type"] = "recipe.promote.result", ["ok"] = true });
        }

        internal void ShutdownSession()
        {
            if (_sessionClosed) return;
            _sessionClosed = true;
            _webViewReady = false;
            if (_studyTimer != null) { _studyTimer.Stop(); _studyTimer.Dispose(); _studyTimer = null; }
            try { RecipeStore.RecipesChanged -= OnRecipesChanged; } catch { }
            try { RecipeUiActions.Changed -= OnRecipesChanged; } catch { }
        }
    }

    /// <summary>未注册停靠 Viewer 时使用的小工具集合独立窗口，内容与停靠面板共用。</summary>
    public sealed class ToolsHubForm : TxForm
    {
        private static readonly System.Drawing.Size DesignSize = new System.Drawing.Size(480, 700);
        private readonly ToolsHubControl _content;
        private bool _dpiApplied;

        internal ToolsHubForm(ToolsHubControl content)
        {
            FormUiKit.InitStandardForm(this, "小工具集合",
                DesignSize, new System.Drawing.Size(380, 480), sizable: true);
            FormUiKit.TrySetFlatStyle(this, true);
            try { SemiModal = false; } catch { }
            _content = content;
            _content.Dock = DockStyle.Fill;
            Controls.Add(_content);
        }

        public override void OnInitTxForm()
        {
            base.OnInitTxForm();
            try { SemiModal = false; } catch { }
            PsContext.CaptureFromMainThread();
        }

        protected override void OnLoad(EventArgs e)
        {
            FormUiKit.ApplyDpiScaling(this, ref _dpiApplied, DesignSize);
            base.OnLoad(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (!e.Cancel) _content.ShutdownSession();
        }
    }

    /// <summary>由 PS 的 Viewer 配置创建；与 Agent 停靠 Viewer 同款宿主接口，可拖拽停靠与自动隐藏。</summary>
    public sealed class ToolsHubDockViewer : TxViewerUserControl,
        ITxViewerControl, ITxDockingViewerControl, ITxViewerNotifyMessageHandling
    {
        public const string RegisteredName = "ToolsHubDockViewer";
        private ToolsHubControl _content;
        private bool _releasing;

        public string ViewerName { get { return RegisteredName; } }
        public string Description { get { return "小工具集合"; } }
        public ITxViewerMenusCollection Menus { get { return null; } }
        public bool CanAutoHide { get { return true; } }
        public event TxViewerControl_MenuDisplayRequestedEventHandler MenuDisplayRequested { add { } remove { } }
        public bool ShoulHandleKeyDownMessage() { return ContainsFocus; }

        // 构造函数不读文件、不抢锁，PS 扫描 Viewer 配置时不会提前加载页面。
        public ToolsHubDockViewer() { Size = new System.Drawing.Size(480, 700); }

        public void Initialize() { EnsureContent(); }

        internal bool EnsureContent()
        {
            if (_releasing || IsDisposed || Disposing) return false;
            if (_content != null && !_content.IsDisposed) return true;
            var content = TxTools.ToolsHub.ToolsHubCommand.CreateViewerContent();
            if (content == null) return false;
            while (Controls.Count > 0) Controls[0].Dispose();
            _content = content;
            content.Dock = DockStyle.Fill;
            Controls.Add(content);
            return true;
        }

        // 自动隐藏只影响可见性，不结束页面或重建 WebView2。
        public void AfterSlide(bool slideOut) { }
        public void Uninitialize() { ReleaseContent(); }

        private void ReleaseContent()
        {
            if (_releasing) return;
            _releasing = true;
            try
            {
                var content = _content;
                _content = null;
                content?.Dispose();
            }
            finally { _releasing = false; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ReleaseContent();
            base.Dispose(disposing);
        }
    }
}
