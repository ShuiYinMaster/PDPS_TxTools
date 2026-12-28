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
    /// <summary>Opens the live mesh inspection and rendering view for the active PS study.</summary>
    public sealed class TxRenderCommand : TxButtonCommand
    {
        internal const string Summary = "多资源三维检视与渲染：载入 PS 资源与复合资源，按机器人、工具和设备分组实时检查三角面干涉、接触与间隙；同步 PS 关节运动与仿真时间轴，支持连续检查、首次干涉定位、逐对复核和接触报告；提供结构树显隐、原生与自定义干涉集、三角面与边线拾取反选、免检实体过滤；支持逐面材质、布光、地面遮挡、阴影、环境遮蔽、抗锯齿和光线追踪照片；可录制镜头动画并导出 MP4，提供试焊特效、焊点联动和 TCP 可达点云。";
        public override string Name => "渲染器";
        public override string Category => "TxTools";
        public override string Bitmap => "image.Small.TxRender.bmp";
        public override string LargeBitmap => "image.TxRender.png";
        public override string Tooltip => "多资源三维检视、干涉检查与渲染输出";
        public override string Description => Summary;
        private static RenderForm window;

        public override void Execute(object cmdParams)
        {
            try
            {
                var manager = TxApplication.ViewersManager;
                if (manager.IsViewer(TxRenderDockViewer.Id))
                {
                    if (!manager.IsNonOpenWithViewer(TxRenderDockViewer.Id))
                        throw new InvalidOperationException("TxRenderDockViewer 需注册为单实例 Viewer。");
                    var viewer = manager.ShowViewer(TxRenderDockViewer.Id).GetViewerControl() as TxRenderDockViewer;
                    if (viewer == null) throw new InvalidOperationException("请核对 TxRenderDockViewer 注册类型。");
                    viewer.Initialize();
                    viewer.Focus();
                    return;
                }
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

    internal sealed partial class RenderPanel : UserControl
    {
        private readonly WebView2 view = new WebView2 { Dock = DockStyle.Fill };
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 33 };
        internal static RenderPanel Current { get; private set; }
        private bool started, busy, syncPaused;
        private bool paused
        {
            get => syncPaused;
            set
            {
                syncPaused = value;
                breakPath = true;
                if (value) ClearWeldCycles();
                else seeking = null;
            }
        }
        private PsScene scene, requested;
        private bool reread;
        private ResourcePicker picker;
        private CancellationTokenSource lifetime;
        private Matrix3D[] displayed;
        private int revision;

        internal RenderPanel()
        {
            Dock = DockStyle.Fill;
            Controls.Add(view);
            timer.Tick += (s,e) => { PollWelds(); RefreshScene(); };
            VisibleChanged += (s,e) => { if (!Visible) { ClearWeldCycles(); breakPath = true; contactJob?.Cancel(); } };
        }

        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (started) return;
            started = true;
            Current = this;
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
                string Resource(string name)
                {
                    using (var stream = typeof(RenderPanel).Assembly.GetManifestResourceStream("TxTools.TxRender." + name))
                    using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
                }
                string html = Resource("View.html").Replace("/* RENDER_PIPELINE */", Resource("Pipeline.js"))
                    .Replace("/* TIMELINE */", Resource("Timeline.js"))
                    .Replace("/* WORKBENCH */", Resource("Workbench.js"))
                    .Replace("/* ANIMATION */", Resource("Animation.js"))
                    .Replace("/* SCENE_TREE */", Resource("SceneTree.js"))
                    .Replace("/* SCENE_EFFECTS */", Resource("Effects.js"));
                core.NavigateToString(PluginUiPolicy.PrepareWebDocument(html));
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing) { MessageBox.Show(ex.Message, "TxRender"); Dispose(); }
            }
        }

        private void MessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                string message = e.TryGetWebMessageAsString();
                if (message.StartsWith("prefs:",StringComparison.Ordinal)) { SavePreferences(message.Substring(6)); return; }
                if (HandleProduction(message)) return;
                if (message.StartsWith("photo:", StringComparison.Ordinal)) { StartPhoto(message.Substring(6)); return; }
                if (HandleTimeline(message) || HandleSets(message) || HandleEffects(message) || HandleInspection(message)) return;
                if (message == "initial" || message == "load")
                {
                    if (TxApplication.ActiveDocument == null) throw new InvalidOperationException("请先打开工程。");
                    var selection = TxApplication.ActiveSelection.GetItems();
                    if (message=="initial")
                    {
                        LoadPreferences();
                        if (selection==null || selection.Count==0) selection=LastSelection();
                    }
                    if (message == "initial" && selection != null && selection.Count > 0)
                        RequestScene(new PsScene(selection.Cast<ITxObject>()));
                    else if (picker != null && !picker.IsDisposed) picker.Activate();
                    else
                    {
                        if (scene == null)
                        {
                            Send(new { type = "reset", revision, text = "请使用「资源输入」选取模型，或从「干涉集」载入 PS 原生干涉集。" });
                            ReadNativeSets();
                        }
                        picker = new ResourcePicker(RequestResourceInput);
                        picker.Show();
                    }
                }
                else if (message == "stop") Stop();
                else if ((message == "pause" || message == "freeze") && scene != null)
                {
                    paused = message == "freeze" || !paused;
                    if (!paused) gapJob?.Cancel();
                    Send(new { type = "pause", paused });
                }
                else if (message.StartsWith("select:", StringComparison.Ordinal))
                {
                    var fields = message.Split(':');
                    if ((fields.Length == 3 || fields.Length == 4) && int.TryParse(fields[1], out int id) && id == revision &&
                        int.TryParse(fields[2], out int face)) scene?.Select(face,fields.Length==4 ? fields[3] : "mesh");
                }
            }
            catch (Exception ex) { Fail(ex); }
        }

        private void Send(object data) => view.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(data));

        private void RequestScene(PsScene next)
        {
            if (IsDisposed || Disposing) return;
            if (Pending || production!=null) throw new InvalidOperationException("请等待当前输出完成后再读取模型。");
            if (SceneUndoScope.HasActiveTransaction) throw new InvalidOperationException("请等待当前场景事务结束后再读取模型。");
            requested = next;
            reread = false;
            if (busy) lifetime?.Cancel();
            else BeginInvoke(new Action(RefreshScene));
        }

        // Resource input appends to an existing scene; only the new resources are decoded.
        private void RequestResourceInput(List<ITxObject> selected)
        {
            if (IsDisposed || Disposing) return;
            if (selected == null || selected.Count == 0)
                throw new InvalidOperationException("请在当前 PS 工程中选取至少一个资源或复合资源。");
            if (scene == null) { RequestScene(new PsScene(selected)); return; }
            if (Pending || production != null) throw new InvalidOperationException("请等待当前输出完成后再读取模型。");
            if (SceneUndoScope.HasActiveTransaction) throw new InvalidOperationException("请等待当前场景事务结束后再读取模型。");
            if (requested != null) throw new InvalidOperationException("请等待当前模型读取完成。");
            scene.CheckDocument();
            scene.AppendInputs(selected);
            reread = true;
            if (busy) lifetime?.Cancel();
            else BeginInvoke(new Action(RefreshScene));
        }

        private async void RefreshScene()
        {
            if (busy || IsDisposed || Disposing) return;
            busy = true;
            try
            {
                if (requested != null)
                {
                    var nextScene = requested;
                    requested = null;
                    reread = false;
                    Stop();
                    lifetime = new CancellationTokenSource();
                    paused = false;
                    Send(new { type = "reset", text = "正在展开资源并读取详细几何与材质…" });
                    scene = nextScene;
                    await LoadSceneAsync(false, null);
                }
                else if (reread && scene != null)
                {
                    reread = false;
                    timer.Stop();
                    StopEffects();
                    ClearInspection();
                    ResetTrack();
                    var hidden = scope.Key == "all" ? scope.HiddenIndices() : null;
                    scope = SurfaceMesh.ContactScope.Default;
                    revision++;
                    paused = false;
                    displayed = null;
                    ClearWeldCycles();
                    breakPath = true;
                    lifetime?.Cancel();
                    lifetime?.Dispose();
                    lifetime = new CancellationTokenSource();
                    Send(new { type = "reset", revision, text = "正在追加读取详细几何与材质…" });
                    await LoadSceneAsync(true, hidden);
                }
                if (scene == null) return;
                scene.CheckDocument();
                if (Pending && DateTime.UtcNow > deadline) ExportFailed("报告截图超时，请重新导出。");
                var filter = scope;
                bool changed = current == null || current.Scope != filter;
                var seek = seeking;
                if ((paused && !changed && seek == null) || !Visible) return;
                bool frozen = paused && displayed != null;
                var weld = !frozen && weldFrames.Count > 0 ? weldFrames.Peek() : null;
                var poses = seek?.Poses ?? (frozen ? displayed : weld?.Poses ?? scene.Poses());
                var prior = changed ? null : current;
                var before = changed ? null : displayed;
                var previous = history.Last?.Value;
                var next = seek ?? new Sample {
                    Stamp = frozen ? current.Sampled : weld?.Sampled ?? DateTime.Now,
                    Seconds = frozen ? current.Seconds : weld != null ? weld.Seconds : SimulationTime(),
                    Estimated = frozen && current.Estimated, Poses = poses, Welds = weld?.Points
                };
                if (seek == null)
                {
                    if (next.Seconds < previous?.Seconds || changed)
                    {
                        ResetTrack();
                        previous = null;
                    }
                    next.Break = breakPath || previous == null || previous.Poses != before;
                    if (!next.Break && weld == null && poses.SequenceEqual(before))
                    {
                        if (next.Seconds == previous.Seconds) return;
                        next.Poses = before;
                        next.Pairs = current.Pairs.Length;
                        current.Seconds = next.Seconds;
                        current.Sampled = next.Stamp;
                        AppendSamples(new[] { next });
                        return;
                    }
                }
                var surfaces = scene.Meshes.ToArray();
                using var job = contactJob = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var token = job.Token;
                int number = ++sequence;
                bool sweep = continuous && !backwards;
                var result = await Task.Run(() =>
                {
                    var frame = Frame(surfaces,next,number,token,filter,before,prior,seek != null);
                    var rows = seek == null ? InspectInterval(surfaces,previous,next,prior,frame,token,sweep) : null;
                    return (frame,rows);
                }, token);
                token.ThrowIfCancellationRequested();
                scene.CheckDocument();
                if (filter != scope || seeking != seek || (paused && !frozen && current != null)) return;
                if (weld != null && (weldFrames.Count == 0 || weldFrames.Peek() != weld)) return;
                view.CoreWebView2.PostWebMessageAsJson(result.frame.Json);
                if (weld != null) weldFrames.Dequeue();
                current = result.frame;
                displayed = poses;
                if (seek != null) seeking = null;
                else
                {
                    AppendSamples(result.rows);
                    breakPath = frozen;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Fail(ex); }
            finally
            {
                busy = false;
                contactJob = null;
                if ((requested != null || reread || (seeking != null && Visible)) && !IsDisposed && !Disposing)
                    BeginInvoke(new Action(RefreshScene));
            }
        }

        private async System.Threading.Tasks.Task LoadSceneAsync(bool append, int[] preservedHidden)
        {
            var buildToken = lifetime.Token;
            int added = scene.ReadSelection(buildToken);
            var meshes = scene.Meshes.ToArray();
            Newtonsoft.Json.Linq.JToken saved;
            if (append)
            {
                if (preservedHidden != null && preservedHidden.Length != 0)
                {
                    scope = new SurfaceMesh.ContactScope(scope, preservedHidden, meshes.Length);
                    var node = new Newtonsoft.Json.Linq.JObject();
                    node["hidden"] = new Newtonsoft.Json.Linq.JArray(preservedHidden);
                    saved = node;
                }
                else saved = null;
                if (added == 0) Send(new { type = "notice", text = "所选资源已在当前场景中或未提供三角面。" });
            }
            else
            {
                saved = scene.NativeId == null ? ModelSettings() : null;
                if (saved?["hidden"] is Newtonsoft.Json.Linq.JArray hidden)
                    scope = new SurfaceMesh.ContactScope(scope, hidden.ToObject<int[]>(), meshes.Length);
            }
            Send(new
            {
                type = "scene", revision, generation = SceneUndoScope.DocumentGeneration,
                names = scene.Names, meshes = scene.Metadata, tree = scene.Tree,
                robots = scene.Robots.Select(r => new { id = r.Id, name = r.Name }), toolErrors = scene.ToolReadErrors,
                saved,
                count = scene.FaceCount, skipped = scene.Skipped, materialCount = scene.MaterialCount
            });
            ReadNativeSets(scene.NativeId);
            await Task.Run(() =>
            {
                Parallel.ForEach(meshes, new ParallelOptions
                {
                    CancellationToken = buildToken, MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1))
                }, mesh => mesh.Build(buildToken));
            }, buildToken);
            buildToken.ThrowIfCancellationRequested();
            // Keep the whole material palette across appended reads; the JS scene buffer is rebuilt.
            long materialOffset = 0;
            foreach (var colors in scene.Materials)
            {
                for (int start = 0; start < colors.Length; start += 65536)
                {
                    var bytes = new byte[Math.Min(65536, colors.Length - start) * sizeof(uint)];
                    Buffer.BlockCopy(colors, start * sizeof(uint), bytes, 0, bytes.Length);
                    Send(new { type = "materials", offset = materialOffset, bytes = Convert.ToBase64String(bytes) });
                    materialOffset += bytes.Length;
                    await Task.Yield();
                    buildToken.ThrowIfCancellationRequested();
                    scene.CheckDocument();
                }
            }
            long offset = 0;
            foreach (var chunk in Chunks(meshes))
            {
                scene.CheckDocument();
                Send(new { type = "vertices", offset, bytes = Convert.ToBase64String(chunk) });
                offset += chunk.Length;
                await Task.Yield();
                buildToken.ThrowIfCancellationRequested();
            }
            AttachWeldEvents();
            timer.Start();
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

        private static Snapshot Frame(SurfaceMesh[] meshes, Sample sample, int number,
            CancellationToken token, SurfaceMesh.ContactScope filter, Matrix3D[] before, Snapshot prior, bool replay)
        {
            var poses = sample.Poses;
            var pairs = new List<SurfaceMesh.ContactPair>();
            var hits = SurfaceMesh.Contacts(meshes,poses,token,pairs,scope:filter,previous:before,previousPairs:prior?.Pairs);
            var ordered = pairs.OrderByDescending(p => p.Faces.Count).ThenBy(p => p.First).ThenBy(p => p.Second).ToArray();
            int[] changed = before == null ? null : Enumerable.Range(0,poses.Length).Where(i=>poses[i]!=before[i]).ToArray();
            if (changed?.Length > poses.Length/2) changed = null;
            var transforms = (changed == null ? poses : changed.Select(i=>poses[i])).Select(m => new[] { m.M11, m.M12, m.M13, m.M21, m.M22, m.M23,
                m.M31, m.M32, m.M33, m.OffsetX, m.OffsetY, m.OffsetZ });
            var rows = ordered.Select(p => new { a = p.First, b = p.Second, faces = p.Faces });
            var json = JsonConvert.SerializeObject(new { type = "frame", transforms, hits, pairs = rows, number, changed,
                time=sample.Seconds, cut=sample.Break, replayId=replay ? sample.Id : 0, weldPoints=sample.Welds,
                scopeKey = filter.Key, scopeLabel = filter.Label, scopeMask = filter.Mask, checkable = filter.CanCompare(meshes) });
            return new Snapshot { Json = json, Number = number, Sampled = sample.Stamp, Seconds=sample.Seconds, Estimated=sample.Estimated, Pairs = ordered, Count = hits.Count, Scope = filter };
        }

        private void Stop()
        {
            CancelProduction();
            timer.Stop();
            StopEffects();
            ClearInspection();
            ResetTrack();
            scope = SurfaceMesh.ContactScope.Default;
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
            var previous = scene;
            scene = null;
            displayed = null;
            reread = false;
            revision++;
            previous?.Dispose();
        }

        private void Fail(Exception ex)
        {
            if (IsDisposed || Disposing) return;
            string text = ex.Message;
            try { Stop(); }
            catch (Exception restore) { text += " " + restore.Message; }
            try { Send(new { type = "reset", text }); }
            catch (Exception) { Dispose(); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                picker?.Dispose();
                photo?.Dispose();
                picker = null;
                try { Stop(); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "TxRender"); }
                timer.Dispose();
                if (ReferenceEquals(Current, this)) Current = null;
            }
            base.Dispose(disposing);
        }
    }
}
