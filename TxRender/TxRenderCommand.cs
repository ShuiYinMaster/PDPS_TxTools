using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Media.Media3D;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.Ui;
using TxTools.Common;

namespace TxTools.TxRender
{
    /// <summary>Opens the live two-resource mesh inspection view for the active PS study.</summary>
    public sealed class TxRenderCommand : TxButtonCommand
    {
        public override string Name => "三维干涉视窗";
        public override string Category => "TxTools";
        public override string Bitmap => "image.Small.AutoRecorder.bmp";
        public override string LargeBitmap => "image.AutoRecorder.png";
        public override string Tooltip => "选中两个资源，实时查看相交三角面";
        private static RenderForm window;

        public override void Execute(object cmdParams)
        {
            try
            {
                if (window == null || window.IsDisposed)
                {
                    window = new RenderForm();
                    window.FormClosed += (s, e) => window = null;
                    window.Show();
                }
                else window.Activate();
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "TxRender"); }
        }
    }

    internal sealed class RenderForm : TxForm
    {
        private readonly WebView2 view = new WebView2 { Dock = DockStyle.Fill };
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 33 };
        private readonly Size design = new Size(1060, 720);
        private bool scaled, busy, paused, reloadPending;
        private PsScene scene;
        private CancellationTokenSource lifetime;
        private Matrix3D[] displayed;
        private int revision;

        internal RenderForm()
        {
            FormUiKit.InitStandardForm(this, "TxRender  ·  三维干涉视窗", design, new Size(680, 480));
            SemiModal = false;
            Controls.Add(view);
            timer.Tick += (s,e) => RefreshScene(false);
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FormUiKit.ApplyDpiScaling(this, ref scaled, design);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            try
            {
                var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TxTools", "WebView2", "TxRender");
                var env = await CoreWebView2Environment.CreateAsync(null, cache);
                if (IsDisposed || Disposing) return;
                await view.EnsureCoreWebView2Async(env);
                if (IsDisposed || Disposing) return;
                view.AllowExternalDrop = false;
                var core = view.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.NewWindowRequested += (s,args) => args.Handled = true;
                bool first = true;
                core.NavigationStarting += (s,args) =>
                {
                    args.Cancel = !first || (args.Uri != "about:blank" &&
                        !args.Uri.StartsWith("data:text/html;", StringComparison.Ordinal));
                    first = false;
                };
                core.WebMessageReceived += MessageReceived;
                using (var stream = typeof(RenderForm).Assembly.GetManifestResourceStream("TxTools.TxRender.View.html"))
                using (var reader = new StreamReader(stream))
                    core.NavigateToString(PluginUiPolicy.PrepareWebDocument(reader.ReadToEnd()));
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing) { MessageBox.Show(ex.Message, "TxRender"); Close(); }
            }
        }

        private void MessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                string message = e.TryGetWebMessageAsString();
                if (message == "load")
                {
                    if (busy)
                    {
                        reloadPending = true;
                        lifetime?.Cancel();
                    }
                    else RefreshScene(true);
                }
                else if (message == "stop") Stop();
                else if (message == "pause" && scene != null)
                {
                    paused = !paused;
                    Send(new { type = "pause", paused });
                }
                else if (message.StartsWith("select:", StringComparison.Ordinal))
                {
                    var fields = message.Split(':');
                    if (fields.Length == 3 && int.TryParse(fields[1], out int id) && id == revision &&
                        int.TryParse(fields[2], out int face)) scene?.Select(face);
                }
            }
            catch (Exception ex) { Fail(ex); }
        }

        private void Send(object data) => view.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(data));

        private async void RefreshScene(bool reload)
        {
            if (busy || IsDisposed || Disposing) return;
            busy = true;
            try
            {
                if (reload)
                {
                    Stop();
                    lifetime = new CancellationTokenSource();
                    paused = false;
                    Send(new { type = "reset", text = "正在读取 PS 选择…" });
                    scene = new PsScene();
                    scene.ReadSelection();
                    var meshes = scene.Meshes.ToArray();
                    var buildToken = lifetime.Token;
                    Send(new { type = "scene", revision, names = scene.Names, meshes = scene.Metadata,
                        count = scene.FaceCount, skipped = scene.Skipped });
                    await Task.Run(() =>
                    {
                        foreach (var mesh in meshes) mesh.Build(buildToken);
                    }, buildToken);
                    buildToken.ThrowIfCancellationRequested();
                    int offset = 0;
                    foreach (var chunk in Chunks(meshes))
                    {
                        scene.CheckDocument();
                        Send(new { type = "vertices", offset, bytes = Convert.ToBase64String(chunk) });
                        offset += chunk.Length;
                        await Task.Yield();
                        buildToken.ThrowIfCancellationRequested();
                    }
                    timer.Start();
                }
                if (scene == null) return;
                scene.CheckDocument();
                if (paused) return;
                var poses = scene.Poses();
                if (displayed != null && poses.SequenceEqual(displayed)) return;
                var surfaces = scene.Meshes.ToArray();
                var token = lifetime.Token;
                // One outstanding calculation. Never combine highlights with a newer pose.
                var frame = await Task.Run(() => Frame(surfaces, poses, token), token);
                token.ThrowIfCancellationRequested();
                scene.CheckDocument();
                if (paused) return;
                view.CoreWebView2.PostWebMessageAsJson(frame);
                displayed = poses;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Fail(ex); }
            finally
            {
                busy = false;
                if (reloadPending && !IsDisposed && !Disposing)
                {
                    reloadPending = false;
                    BeginInvoke(new Action(() => RefreshScene(true)));
                }
            }
        }

        private static IEnumerable<byte[]> Chunks(SurfaceMesh[] meshes)
        {
            var buffer = new float[9 * 16384];
            int n = 0;
            foreach (var mesh in meshes)
                foreach (int index in mesh.Indices)
                {
                    var p = mesh.Points[index];
                    buffer[n++] = (float)p.X;
                    buffer[n++] = (float)p.Y;
                    buffer[n++] = (float)p.Z;
                    if (n != buffer.Length) continue;
                    var bytes = new byte[n * sizeof(float)];
                    Buffer.BlockCopy(buffer, 0, bytes, 0, bytes.Length);
                    yield return bytes;
                    n = 0;
                }
            if (n == 0) yield break;
            var tail = new byte[n * sizeof(float)];
            Buffer.BlockCopy(buffer, 0, tail, 0, tail.Length);
            yield return tail;
        }

        private static string Frame(SurfaceMesh[] meshes, Matrix3D[] poses, CancellationToken token)
        {
            var hits = SurfaceMesh.Contacts(meshes, poses, token);
            var transforms = poses.Select(m => new[] { m.M11, m.M12, m.M13, m.M21, m.M22, m.M23,
                m.M31, m.M32, m.M33, m.OffsetX, m.OffsetY, m.OffsetZ });
            return JsonConvert.SerializeObject(new { type = "frame", transforms, hits });
        }

        private void Stop()
        {
            timer.Stop();
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
            scene = null;
            displayed = null;
            revision++;
        }

        private void Fail(Exception ex)
        {
            if (IsDisposed || Disposing) return;
            Stop();
            try { Send(new { type = "reset", text = ex.Message }); }
            catch (Exception) { Close(); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Stop();
                timer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
