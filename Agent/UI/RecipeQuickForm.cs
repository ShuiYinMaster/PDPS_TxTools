using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TxTools.Agent.Core;

namespace TxTools.Agent.UI
{
    /// <summary>A lightweight recipe surface; opening it does not create an Agent conversation.</summary>
    internal sealed class RecipeQuickForm : Form
    {
        private readonly WebView2 _web = new WebView2 { Dock = DockStyle.Fill };
        private readonly Label _loading = new Label { Dock = DockStyle.Fill, Text = "正在加载快捷配方…", TextAlign = ContentAlignment.MiddleCenter };
        private readonly Timer _studyTimer = new Timer { Interval = 800 };
        private readonly Action _manage;
        private JObject _anchor;
        private string _study;
        private bool _ready;
        private bool _loadingHtml;
        private bool _foregroundInvalidated;

        protected override bool ShowWithoutActivation => true;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UpdateRoundedRegion();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateRoundedRegion();
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            UpdateRoundedRegion();
        }

        private void UpdateRoundedRegion()
        {
            if (IsDisposed || Width <= 0 || Height <= 0) return;
            int diameter = Math.Min(Math.Min(Width, Height), Math.Max(2, (int)Math.Round(24.0 * DeviceDpi / 96.0)));
            using (var path = new GraphicsPath())
            {
                path.AddArc(0, 0, diameter, diameter, 180, 90);
                path.AddArc(Width - diameter, 0, diameter, diameter, 270, 90);
                path.AddArc(Width - diameter, Height - diameter, diameter, diameter, 0, 90);
                path.AddArc(0, Height - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                var previous = Region;
                Region = new Region(path);
                previous?.Dispose();
            }
        }

        public RecipeQuickForm(Action manage)
        {
            TxTools.Common.PluginUiPolicy.Attach(this);
            _manage = manage;
            Text = "鲸鱼娘 · 快捷配方";
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.None;
            // The shared form policy restores dialog chrome during Load.
            // Apply the popup exception after that handler has completed.
            Load += (s, e) => FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(340, 510);
            Controls.Add(_web);
            Controls.Add(_loading);
            Shown += (s, e) => { PositionNearPet(); InitializeWeb(); };
            FormClosing += (s, e) =>
            {
                if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            };
            RecipeStore.RecipesChanged += NotifyChanged;
            RecipeUiActions.Changed += NotifyChanged;
            Application.ApplicationExit += OnExit;
            _studyTimer.Tick += (s, e) =>
            {
                if (!Visible) return;
                if (DesktopPetSession.ValidateSelf() != null)
                {
                    InvalidateForegroundTarget();
                    Hide();
                    return;
                }
                string study = RecipeUiActions.CurrentStudyKey();
                if (!string.Equals(study, _study, StringComparison.Ordinal))
                {
                    _study = study;
                    Send(0, new JObject { ["type"] = "recipe.studyChanged", ["study"] = study });
                }
            };
            _studyTimer.Start();
        }

        public void Toggle(JObject anchor, IWin32Window owner)
        {
            if (Visible) { Hide(); return; }
            string error = DesktopPetSession.ValidateSelf();
            if (error != null) throw new InvalidOperationException(error);
            _anchor = anchor;
            PositionNearPet();
            if (owner != null) Show(owner); else Show();
            PositionNearPet();
            if (_foregroundInvalidated) InvalidateForegroundTarget();
            if (_ready) { _foregroundInvalidated = false; Send(0, new JObject { ["type"] = "quick.refresh" }); }
        }

        private void InvalidateForegroundTarget()
        {
            _foregroundInvalidated = true;
            Send(0, new JObject { ["type"] = "quick.targetChanged" });
        }

        private void PositionNearPet()
        {
            var screens = Screen.AllScreens.OrderBy(s => s.Bounds.X).ThenBy(s => s.Bounds.Y).ToArray();
            int index = (int?)_anchor?["screenIndex"] ?? Array.FindIndex(screens, s => s.Primary);
            var screen = screens[Math.Max(0, Math.Min(index, screens.Length - 1))];
            var area = screen.WorkingArea;
            double rx = (double?)_anchor?["rx"] ?? 0.9;
            double ry = (double?)_anchor?["ry"] ?? 0.85;
            double rw = (double?)_anchor?["rw"] ?? 0.08;
            double rh = (double?)_anchor?["rh"] ?? 0.1;
            if (!new[] { rx, ry, rw, rh }.All(v => !double.IsNaN(v) && !double.IsInfinity(v))) return;
            var pet = new Rectangle(area.Left + (int)(rx * area.Width), area.Top + (int)(ry * area.Height),
                Math.Max(1, (int)(rw * area.Width)), Math.Max(1, (int)(rh * area.Height)));
            var target = RecipeQuickPlacement.Place(area, pet, Size);
            Bounds = target;
        }

        private async void InitializeWeb()
        {
            try
            {
                string cache = TxToolsTemp.DirectoryFor("Agent", "RecipeQuickWebView", System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
                var env = await CoreWebView2Environment.CreateAsync(null, cache);
                if (IsDisposed) return;
                await _web.EnsureCoreWebView2Async(env);
                if (IsDisposed) return;
                try { _web.AllowExternalDrop = true; }
                catch (InvalidOperationException) { }
                _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _web.CoreWebView2.NewWindowRequested += (s, e) => e.Handled = true;
                _web.CoreWebView2.WebMessageReceived += (s, e) =>
                {
                    JObject msg;
                    try { msg = JObject.Parse(e.WebMessageAsJson); }
                    catch { return; }
                    string[] dropped = null;
                    try
                    {
                        if (e.AdditionalObjects != null && e.AdditionalObjects.Count > 0)
                        {
                            var paths = e.AdditionalObjects.OfType<CoreWebView2File>().Select(f => f.Path).Where(x => !string.IsNullOrEmpty(x)).ToArray();
                            if (paths.Length > 0) dropped = paths;
                        }
                    }
                    catch (InvalidOperationException) { }
                    HandleMessage(msg, dropped);
                };
                _web.CoreWebView2.NavigationStarting += (s, e) =>
                {
                    // SDK versions represent NavigateToString as about:blank or a data URL.
                    // Permit the one embedded-document navigation, then block other pages.
                    if (e.Uri == "about:blank") return;
                    if (_loadingHtml && e.Uri.StartsWith("data:text/html;", StringComparison.Ordinal))
                    { _loadingHtml = false; return; }
                    e.Cancel = true;
                };
                var assembly = typeof(RecipeQuickForm).Assembly;
                var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("recipe-quick.html", StringComparison.Ordinal));
                // NavigateToString has no relative resource base. Inline the sidebar's embedded stylesheet.
                var cssResource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("recipe-sidebar.css", StringComparison.Ordinal));
                using (var stream = assembly.GetManifestResourceStream(resource))
                using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8))
                using (var cssReader = new StreamReader(assembly.GetManifestResourceStream(cssResource), System.Text.Encoding.UTF8))
                {
                    var html = reader.ReadToEnd().Replace("<link rel=\"stylesheet\" href=\"recipe-sidebar.css\">",
                        "<style>" + cssReader.ReadToEnd() + "</style>");
                    _loadingHtml = true;
                    _web.CoreWebView2.NavigateToString(TxTools.Common.PluginUiPolicy.PrepareWebDocument(html));
                }
            }
            catch (Exception ex) { _loading.Text = "快捷配方界面加载失败：\n" + ex.Message; }
        }

        private void HandleMessage(JObject msg, string[] dropped = null)
        {
            int seq = (int?)msg["seq"] ?? 0;
            try
            {
                string type = (string)msg["type"];
                if (type == "recipe.pickSelection" || type == "recipe.objectTypes" || type == "recipe.run")
                {
                    string error = DesktopPetSession.ValidateSelf();
                    if (error != null)
                    {
                        InvalidateForegroundTarget();
                        string resultType = type == "recipe.pickSelection" ? "recipe.pick.result" : type + ".result";
                        Send(seq, RecipeUiActions.Error(resultType, error, (string)msg["recipeId"]));
                        return;
                    }
                }
                switch ((string)msg["type"])
                {
                    case "quick.ready":
                        _loadingHtml = false;
                        _ready = true;
                        _loading.Visible = false;
                        _web.BringToFront();
                        if (_foregroundInvalidated) { InvalidateForegroundTarget(); _foregroundInvalidated = false; }
                        SendList(seq);
                        break;
                    case "recipe.list": SendList(seq); break;
                    case "recipe.drop":
                        // The page cannot read local paths; the host supplies them from the
                        // dropped CoreWebView2File objects.
                        Send(seq, new JObject
                        {
                            ["type"] = "recipe.dropped",
                            ["ok"] = dropped != null && dropped.Length > 0,
                            ["path"] = dropped != null && dropped.Length > 0 ? dropped[0] : null,
                            ["recipeId"] = (string)msg["recipeId"],
                            ["param"] = (string)msg["param"]
                        });
                        break;
                    case "recipe.objectTypes": Send(seq, Visible ? RecipeUiActions.ObjectTypes(msg) : RecipeUiActions.Error("recipe.objectTypes.result", "请先打开快捷配方。")); break;
                    case "recipe.pickSelection": Send(seq, RecipeUiActions.PickSelection(msg)); break;
                    case "recipe.favorite":
                        string id = (string)msg["recipeId"];
                        if (RecipeStore.Get(id) == null) throw new InvalidOperationException("配方不存在。");
                        UserPrefsStore.UpdateRecipeFavorite(id, (bool?)msg["favorite"] == true);
                        SendList(seq);
                        break;
                    case "recipe.run": RecipeUiActions.Run(seq, msg, Send, DesktopPetSession.ValidateSelf); break;
                    case "recipe.detail":
                        var recipe = RecipeStore.Get((string)msg["recipeId"]);
                        if (recipe == null) throw new InvalidOperationException("配方不存在。");
                        Send(seq, new JObject { ["type"] = "recipe.detail.result", ["ok"] = true, ["code"] = recipe.Code });
                        break;
                    case "quick.openLink":
                        Uri link;
                        if (!Uri.TryCreate((string)msg["url"], UriKind.Absolute, out link)
                            || (link.Scheme != Uri.UriSchemeHttps && link.Scheme != Uri.UriSchemeHttp))
                            throw new InvalidOperationException("仅支持打开 HTTP / HTTPS 链接。");
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
                        break;
                    case "quick.manage": Hide(); _manage(); break;
                    case "quick.close": Hide(); break;
                }
            }
            catch (Exception ex) { Send(seq, RecipeUiActions.Error("quick.error", ex.Message)); }
        }

        private void SendList(int seq)
        {
            _study = RecipeUiActions.CurrentStudyKey();
            var data = RecipeUiActions.List();
            data["targetPid"] = PsInstanceRegistry.SelfPid;
            Send(seq, data);
        }

        private void NotifyChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) { try { BeginInvoke(new Action(NotifyChanged)); } catch (InvalidOperationException) { } return; }
            if (Visible) Send(0, new JObject { ["type"] = "quick.refresh" });
        }

        private void Send(int seq, JObject data)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) { try { BeginInvoke(new Action(() => Send(seq, data))); } catch (InvalidOperationException) { } return; }
            if (!_ready || _web.CoreWebView2 == null) return;
            data["seq"] = seq;
            try { _web.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(data)); } catch { }
        }

        private void OnExit(object sender, EventArgs e) { Dispose(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                RecipeStore.RecipesChanged -= NotifyChanged;
                RecipeUiActions.Changed -= NotifyChanged;
                Application.ApplicationExit -= OnExit;
                _studyTimer.Dispose();
                var previous = Region;
                Region = null;
                previous?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal static class RecipeQuickPlacement
    {
        public static Rectangle Place(Rectangle area, Rectangle pet, Size requested)
        {
            int width = Math.Min(requested.Width, Math.Max(1, area.Width - 16));
            int height = Math.Min(requested.Height, Math.Max(1, area.Height - 16));
            int x = pet.Left - width - 12;
            if (x < area.Left + 8) x = pet.Right + 12;
            x = Math.Max(area.Left + 8, Math.Min(x, area.Right - width - 8));
            int y = Math.Max(area.Top + 8, Math.Min(pet.Bottom - height, area.Bottom - height - 8));
            return new Rectangle(x, y, width, height);
        }
    }
}
